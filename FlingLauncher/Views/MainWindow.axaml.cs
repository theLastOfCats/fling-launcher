using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using FlingLauncher.Linux;
using FlingLauncher.Services;
using FlingLauncher.Windows;
using IOPath = System.IO.Path;

namespace FlingLauncher.Views;

public partial class MainWindow : Window
{
    enum FlowStep { Trainer, Prefix, Game, Launch }
    enum PrimaryActionKind { Search, Download, RunTrainer }

    readonly HttpClient _http = TrainerDownload.CreateClient();
    readonly ProcessHost _processHost = new();
    readonly DispatcherTimer _runningTimer;
    IReadOnlyList<CatalogEntry>? _catalog;
    bool _catalogLoading;
    Release? _selectedRelease;
    string? _downloadedTrainerDir;
    IReadOnlyList<SteamGame>? _steamGames;
    SteamScan? _steamScan;
    LibraryStore _store = new();
    FaugusScan? _faugusScan;
    bool _libraryLoadFailed;
    bool _syncingRail;
    bool _syncingDownloaded;
    bool _syncingReleases;
    bool _syncingMatches;
    bool _busy;
    bool _waitingForGame;
    bool _selectedRunning;
    bool _probingRunning;
    bool _prefixReady;
    bool _prefixNeedsFirstLaunch;
    bool _prefixCanPrepare;
    string _prefixSummary = Localization.T("step.prefix.sub.check");
    FlowStep _activeStep = FlowStep.Trainer;
    PrimaryActionKind _primaryActionKind = PrimaryActionKind.Search;
    string _theme = "dark";
    CancellationTokenSource? _waitCts;

    sealed record RowTarget(bool Ok, string Error, RunningTarget? Target, SteamGame? Steam,
        PrefixProfile? Profile, string? GameCwd);

    public WorkbenchModel Model { get; } = new();

    public MainWindow()
    {
        InitializeComponent();
        DataContext = Model;
        if (OperatingSystem.IsWindows())
        {
            ProtonPathLabel.IsVisible = false;
            ProtonPath.IsVisible = false;
            PreparePrefixButton.IsVisible = false;
        }
        ApplyStaticLocalization();
        Localization.Current.LanguageChanged += OnLanguageChanged;
        ApplyTheme(UiTheme.Load(), save: false);
        Loaded += async (_, _) => await RefreshLibraryAsync();
        KeyDown += OnKeyDown;
        GameRail.SelectionChanged += (_, _) => OnRailSelectionChanged();
        Model.Releases.CollectionChanged += (_, _) => UpdateSectionHints();
        Model.Downloaded.CollectionChanged += (_, _) => UpdateSectionHints();
        _processHost.Exited += (child, code) =>
        {
            if (child.Role != "Trainer") return;
            var tail = _processHost.Tail(child, 5);
            Dispatcher.UIThread.Post(() => SetStatus(
                code == 0 || tail.Length == 0
                    ? Localization.F("status.trainer_exited", ("code", code))
                    : Localization.F("status.trainer_exited_tail", ("code", code), ("tail", tail)),
                attention: code != 0));
        };
        _runningTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _runningTimer.Tick += (_, _) =>
        {
            if (!_busy && !_probingRunning && Model.Selected is { } row)
                _ = ProbeRunningStateAsync(row, allowAutoAdvance: true);
        };
        _runningTimer.Start();
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        Localization.Current.LanguageChanged -= OnLanguageChanged;
        _runningTimer.Stop();
        CancelGameWait();
        _http.Dispose();
    }

    void ApplyStaticLocalization()
    {
        var isWin = OperatingSystem.IsWindows();
        AppSubtitle.Text = Localization.T(isWin ? "app.subtitle.windows" : "app.subtitle.linux");

        var nextLang = Localization.Current.NextLanguage;
        LanguageToggleButton.Content = Localization.Current.ShortBadge;
        var langTip = Localization.F("topbar.language.tooltip", ("next", nextLang.NativeName));
        ToolTip.SetTip(LanguageToggleButton, langTip);
        AutomationProperties.SetName(LanguageToggleButton, langTip);

        var themeTip = Localization.T(_theme == "light" ? "topbar.theme.tooltip_dark" : "topbar.theme.tooltip_light");
        ToolTip.SetTip(ThemeToggleButton, themeTip);
        AutomationProperties.SetName(ThemeToggleButton, themeTip);

        RefreshLibraryButton.Content = Localization.T("topbar.refresh_library");
        AddGameButton.Content = Localization.T("topbar.add_game");

        RailGamesHeading.Text = Localization.T("rail.games");
        DiscoveryWarningsTitle.Text = Localization.T("warnings.title");
        DismissWarningsButton.Content = Localization.T("warnings.dismiss");

        FlingPageLabel.Text = Localization.T("header.fling_page");
        var flingTip = Localization.T("header.fling_page.tooltip");
        ToolTip.SetTip(SecondaryActionButton, flingTip);
        AutomationProperties.SetName(SecondaryActionButton, flingTip);

        StepTrainerTitle.Text = Localization.T("step.trainer.title");
        AutomationProperties.SetName(StepTrainerButton, Localization.T("step.trainer.a11y"));
        StepPrefixTitle.Text = Localization.T(isWin ? "step.prefix.title_windows" : "step.prefix.title");
        AutomationProperties.SetName(StepPrefixButton, Localization.T(isWin ? "step.prefix.a11y_windows" : "step.prefix.a11y"));
        StepGameTitle.Text = Localization.T("step.game.title");
        AutomationProperties.SetName(StepGameButton, Localization.T("step.game.a11y"));
        StepLaunchTitle.Text = Localization.T("step.launch.title");
        AutomationProperties.SetName(StepLaunchButton, Localization.T("step.launch.a11y"));

        TrainerHeading.Text = Localization.T("trainer.heading");
        RefreshCatalogLabel.Text = Localization.T("trainer.refresh_catalog");
        ToolTip.SetTip(RefreshCatalogButton, Localization.T("trainer.refresh_catalog.tooltip"));
        SearchButton.Content = Localization.T("trainer.search.button");
        MatchedPageLabel.Text = Localization.T("trainer.matched_page");
        ReleasesEmpty.Text = Localization.T("trainer.releases.empty");
        SelectedReleaseLabel.Text = Localization.T("trainer.selected_release");
        DownloadStepButton.Content = Localization.T("trainer.download_button");
        DownloadedHeading.Text = Localization.T("trainer.downloaded.heading");
        DeleteAllDownloadedButton.Content = Localization.T("trainer.downloaded.delete_all");
        DownloadedEmpty.Text = Localization.T("trainer.downloaded.empty");

        PrefixSectionHeading.Text = Localization.T(isWin ? "prefix.heading_windows" : "prefix.heading");
        PrefixPathLabel.Text = Localization.T(isWin ? "prefix.label.game_folder" : "prefix.label.prefix");
        ProtonPathLabel.Text = Localization.T("prefix.label.proton");
        PreparePrefixButton.Content = Localization.T(_busy ? "prefix.preparing_button" : "prefix.prepare_button");
        PrefixNextStepButton.Content = Localization.T("prefix.continue_to_game");

        GameSessionHeading.Text = Localization.T("game.heading");
        RunningBadgeText.Text = Localization.T("game.running_badge");
        CancelWaitButton.Content = Localization.T("game.cancel_wait");
        GameNextStepButton.Content = Localization.T("game.continue_to_launch");

        LaunchHeading.Text = Localization.T("launch.heading");
        LaunchFixTrainer.Content = Localization.T("launch.fix.trainer");
        LaunchFixPrefix.Content = Localization.T(isWin ? "launch.fix.prefix_windows" : "launch.fix.prefix");
        LaunchFixGame.Content = Localization.T("launch.fix.game");

        FooterShortcuts.Text = Localization.T("footer.shortcuts");
    }

    void OnToggleLanguage(object? sender, RoutedEventArgs e) =>
        Localization.Current.CycleLanguage(save: true);

    void OnLanguageChanged(string _)
    {
        Dispatcher.UIThread.Post(() =>
        {
            ApplyStaticLocalization();
            UpdateRailHeader();
            UpdateDiscoveryWarnings();
            var sel = Model.Selected;
            GameHeading.Text = sel?.Name ?? Localization.T("header.library");
            GameSubheading.Text = sel is null
                ? Localization.T("header.empty_subtitle")
                : Localization.F(sel.Hidden ? "header.entry_subtitle_hidden" : "header.entry_subtitle", ("kind", sel.Kind));
            SearchBox.PlaceholderText = sel is null
                ? Localization.T("trainer.search.placeholder_empty")
                : Localization.F("trainer.search.placeholder_game", ("game", sel.Name));
            PopulatePrefixDetails(sel);
            UpdateReleaseSelection();
            // Refresh rail item templates so hidden badges and hide tooltips update immediately.
            var keepSelected = Model.Selected;
            _syncingRail = true;
            Model.SetShowHidden(Model.ShowHidden);
            GameRail.SelectedItem = keepSelected;
            _syncingRail = false;
        });
    }

    async Task RefreshLibraryAsync()
    {
        if (_busy) return;
        SetFooter(Localization.T("status.reading_library"));
        var faugusTask = Task.Run(() => FaugusImport.ReadRows());
        var steamRoot = SteamDiscovery.DefaultSteamRoot();
        var steamTask = Task.Run(() => SteamDiscovery.Discover(steamRoot));
        var storeTask = Task.Run(() => Library.Load());

        string? libraryError = null;
        try
        {
            _store = await storeTask;
            _libraryLoadFailed = false;
        }
        catch (Library.LibraryReadException e)
        {
            _libraryLoadFailed = true;
            _store = new LibraryStore();
            libraryError = e.Message;
        }

        _faugusScan = await faugusTask;
        var scan = await steamTask;
        _steamScan = scan;
        _steamGames = scan.Games;
        Model.ApplyLibrary(_store, _faugusScan, scan);

        _syncingRail = true;
        ShowHiddenToggle.IsChecked = Model.ShowHidden;
        GameRail.SelectedItem = Model.Selected;
        _syncingRail = false;
        UpdateRailHeader();
        UpdateDiscoveryWarnings();
        UpdateDetailPane(selectRecommendedStep: true);

        if (libraryError is not null)
            SetFooter(libraryError, attention: true);
        else
            SetFooter(Localization.F("status.games_loaded", ("count", Model.RailRows.Count)));
    }

    void UpdateDiscoveryWarnings()
    {
        var warnings = new List<string>();
        if (_steamScan?.Warnings is { Count: > 0 } sw) warnings.AddRange(sw);
        if (_faugusScan?.Warnings is { Count: > 0 } fw) warnings.AddRange(fw);
        if (warnings.Count == 0)
        {
            DiscoveryWarningsBanner.IsVisible = false;
            DiscoveryWarningsText.Text = "";
        }
        else
        {
            DiscoveryWarningsText.Text = string.Join("\n", warnings.Take(6))
                + (warnings.Count > 6 ? "\n" + Localization.F("warnings.more", ("count", warnings.Count - 6)) : "");
            DiscoveryWarningsBanner.IsVisible = true;
        }
    }

    void OnRailSelectionChanged()
    {
        if (_syncingRail) return;
        if (GameRail.SelectedItem is GameRow row)
        {
            if (Model.Selected?.Key != row.Key)
            {
                CancelGameWait();
                Model.Select(row);
                SearchBox.Text = Model.SearchText;
                CatalogMatchRow.IsVisible = false;
            }
            UpdateDetailPane(selectRecommendedStep: true);
        }
    }

    // ---- Flow navigation ----

    bool HasVerifiedTrainer() =>
        Model.Selected is { } sel
        && _downloadedTrainerDir is not null
        && TrainerDownload.TryReadRunnable(sel.Key, _downloadedTrainerDir, out _, out _, out _);

    FlowStep RecommendedStep()
    {
        if (Model.Selected is null) return FlowStep.Trainer;
        if (!HasVerifiedTrainer()) return FlowStep.Trainer;
        if (_prefixNeedsFirstLaunch) return FlowStep.Game;
        if (!_prefixReady && _prefixCanPrepare) return FlowStep.Prefix;
        if (!_selectedRunning) return FlowStep.Game;
        return FlowStep.Launch;
    }

    void SetActiveStep(FlowStep step)
    {
        _activeStep = step;
        StepTrainerPanel.IsVisible = step == FlowStep.Trainer;
        PrefixDetails.IsVisible = step == FlowStep.Prefix;
        StepGamePanel.IsVisible = step == FlowStep.Game;
        StepLaunchPanel.IsVisible = step == FlowStep.Launch;

        StepTrainerButton.Classes.Set("active", step == FlowStep.Trainer);
        StepPrefixButton.Classes.Set("active", step == FlowStep.Prefix);
        StepGameButton.Classes.Set("active", step == FlowStep.Game);
        StepLaunchButton.Classes.Set("active", step == FlowStep.Launch);

        if (step == FlowStep.Prefix && Model.Selected is { } sel)
            PopulatePrefixDetails(sel);
        UpdateFlowUi();
    }

    static void SetStepDot(Border dot, TextBlock num, Avalonia.Controls.Shapes.Path check, bool ok, bool attention, bool current)
    {
        dot.Classes.Set("ok", ok);
        dot.Classes.Set("attention", !ok && attention);
        dot.Classes.Set("current", !ok && !attention && current);
        check.IsVisible = ok;
        num.IsVisible = !ok;
    }

    void UpdateFlowUi()
    {
        var sel = Model.Selected;
        var hasTrainer = HasVerifiedTrainer();
        var allReady = sel is not null && hasTrainer && _prefixReady && _selectedRunning;

        // Step 1: Trainer
        SetStepDot(StepTrainerDot, StepTrainerNum, StepTrainerCheck,
            ok: hasTrainer,
            attention: false,
            current: _activeStep == FlowStep.Trainer);
        StepTrainerSub.Text = sel is null
            ? Localization.T("step.trainer.sub.select_game")
            : hasTrainer
                ? (_selectedRelease?.Label ?? Localization.T("step.trainer.sub.ready"))
                : _selectedRelease is not null
                    ? Localization.T("step.trainer.sub.ready_to_download")
                    : Localization.T("step.trainer.sub.find_download");

        // Step 2: Prefix
        SetStepDot(StepPrefixDot, StepPrefixNum, StepPrefixCheck,
            ok: _prefixReady,
            attention: sel is not null && !_prefixReady,
            current: _activeStep == FlowStep.Prefix);
        StepPrefixSub.Text = sel is null ? Localization.T("step.prefix.sub.check") : _prefixSummary;

        // Step 3: Game
        SetStepDot(StepGameDot, StepGameNum, StepGameCheck,
            ok: _selectedRunning,
            attention: false,
            current: _activeStep == FlowStep.Game || _waitingForGame);
        StepGameSub.Text = sel is null
            ? Localization.T("step.game.sub.not_running")
            : _selectedRunning
                ? Localization.T("step.game.sub.running")
                : _waitingForGame
                    ? Localization.T("step.game.sub.waiting")
                    : Localization.T("step.game.sub.not_running");

        // Step 4: Run trainer
        SetStepDot(StepLaunchDot, StepLaunchNum, StepLaunchCheck,
            ok: allReady,
            attention: false,
            current: _activeStep == FlowStep.Launch);
        StepLaunchSub.Text = sel is null
            ? Localization.T("step.launch.sub.attach")
            : allReady
                ? Localization.T("step.launch.sub.ready")
                : !hasTrainer
                    ? Localization.T("step.launch.sub.download")
                    : _prefixNeedsFirstLaunch
                        ? Localization.T("step.launch.sub.launch_once")
                        : !_prefixReady
                            ? Localization.T("step.launch.sub.prepare")
                            : Localization.T("step.launch.sub.start_first");

        // Step 1 inline download bar
        DownloadBar.IsVisible = sel is not null && _selectedRelease is not null && !hasTrainer;
        DownloadBarLabel.Text = _selectedRelease?.Label ?? "";
        DownloadStepButton.IsEnabled = !_busy && _selectedRelease is not null;

        // Step 2 controls
        PrefixNextStepButton.IsVisible = sel is not null && _prefixReady;

        // Step 3 controls
        RunningBadge.IsVisible = _selectedRunning;
        GameNextStepButton.IsVisible = sel is not null && _selectedRunning && hasTrainer && _prefixReady;
        GameStepDescription.Text = sel is null
            ? Localization.T("game.desc.select")
            : _selectedRunning
                ? Localization.F("game.desc.running", ("game", sel.Name))
                : _waitingForGame
                    ? Localization.F("game.desc.waiting", ("game", sel.Name))
                    : _prefixNeedsFirstLaunch
                        ? Localization.F("game.desc.first_launch", ("game", sel.Name))
                        : Localization.F(OperatingSystem.IsWindows() ? "game.desc.start_windows" : "game.desc.start", ("game", sel.Name));

        // Step 4 readiness checklist
        LaunchCheckTrainer.Text = hasTrainer
            ? Localization.F("launch.check.trainer_ready", ("label", _selectedRelease?.Label))
            : _selectedRelease is not null
                ? Localization.F("launch.check.trainer_not_downloaded", ("label", _selectedRelease.Label))
                : Localization.T("launch.check.trainer_none");
        LaunchCheckTrainer.Classes.Set("ok", hasTrainer);
        LaunchCheckTrainer.Classes.Set("muted", !hasTrainer);
        LaunchFixTrainer.IsVisible = sel is not null && !hasTrainer;

        LaunchCheckPrefix.Text = _prefixReady
            ? Localization.T(OperatingSystem.IsWindows() ? "launch.check.prefix_ready_windows" : "launch.check.prefix_ready")
            : Localization.F("launch.check.prefix_not_ready", ("summary", _prefixSummary));
        LaunchCheckPrefix.Classes.Set("ok", _prefixReady);
        LaunchCheckPrefix.Classes.Set("attention", sel is not null && !_prefixReady);
        LaunchCheckPrefix.Classes.Set("muted", sel is null);
        LaunchFixPrefix.IsVisible = sel is not null && !_prefixReady;

        LaunchCheckGame.Text = _selectedRunning
            ? Localization.F(OperatingSystem.IsWindows() ? "launch.check.game_running_windows" : "launch.check.game_running", ("game", sel?.Name ?? Localization.T("step.game.title")))
            : _waitingForGame
                ? Localization.F("launch.check.game_waiting", ("game", sel?.Name ?? Localization.T("step.game.title")))
                : Localization.T(OperatingSystem.IsWindows() ? "launch.check.game_not_running_windows" : "launch.check.game_not_running");
        LaunchCheckGame.Classes.Set("ok", _selectedRunning);
        LaunchCheckGame.Classes.Set("muted", !_selectedRunning);
        LaunchFixGame.IsVisible = sel is not null && !_selectedRunning;

        // Contextual single primary button per panel
        SearchButton.Classes.Set("primary", sel is not null && !hasTrainer && _selectedRelease is null);
        PreparePrefixButton.Classes.Set("primary", sel is not null && !_prefixReady && _prefixCanPrepare && !_selectedRunning);
        StartButton.Classes.Set("primary", sel is not null && !_selectedRunning && ((hasTrainer && _prefixReady) || _prefixNeedsFirstLaunch));
        PrimaryActionButton.Classes.Set("primary", allReady || (sel is not null && _selectedRelease is not null && !hasTrainer));
    }

    // ---- Search & Download ----

    /// <summary>Search FLiNG: the query is seeded from the game title when the box is empty.
    /// Catalog index loads once per session; refresh only via the explicit refresh button.</summary>
    async Task SearchFlingAsync(bool refreshCatalog)
    {
        if (_busy) return;
        if (Model.Selected is not { } game)
        {
            SetStatus(Localization.T("status.select_game_first"), attention: true);
            return;
        }
        var query = string.IsNullOrWhiteSpace(Model.SearchText) ? game.Name : Model.SearchText;
        try
        {
            if (_catalog is null || refreshCatalog)
            {
                if (_catalogLoading) return; // coalesce concurrent requests
                _catalogLoading = true;
                WorkProgress.IsVisible = true;
                try
                {
                    SetStatus(Localization.T(refreshCatalog ? "status.catalog_refreshing" : "status.catalog_loading"));
                    _catalog = await Task.Run(async () =>
                    {
                        var html = await TrainerDownload.FetchTextBoundedAsync(
                            _http,
                            new Uri(FlingCatalog.AllTrainersUrl),
                            FlingCatalog.MaxHtmlBytes,
                            TrainerDownload.IsSameFlingOrigin).ConfigureAwait(false);
                        return FlingCatalog.ParseIndex(html);
                    });
                }
                finally
                {
                    _catalogLoading = false;
                    if (!_busy && !_waitingForGame) WorkProgress.IsVisible = false;
                }
            }
            var entries = _catalog!;
            var matches = FlingCatalog.Search(entries, query);
            if (matches.Count == 0)
            {
                Model.CatalogMatches.Clear();
                CatalogMatchRow.IsVisible = false;
                SetStatus(Localization.F("status.no_matches", ("query", query)));
                return;
            }
            var generation = Model.NextGeneration();
            Model.ApplyCatalogMatches(game, generation, matches);
            _syncingMatches = true;
            CatalogMatchPicker.SelectedItem = matches[0];
            CatalogMatchRow.IsVisible = matches.Count > 1;
            _syncingMatches = false;
            await LoadReleasesForEntryAsync(game, matches[0], generation);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException
            or FlingCatalog.CatalogFormatException or TrainerDownload.DownloadException or InvalidOperationException)
        {
            SetStatus(Localization.F("status.open_fling_manual", ("error", e.Message)), attention: true);
        }
    }

    async Task LoadReleasesForEntryAsync(GameRow game, CatalogEntry chosen, int generation)
    {
        WorkProgress.IsVisible = true;
        try
        {
            SetStatus(Localization.F("status.fetching_releases", ("title", chosen.Title)));
            var pageUrl = chosen.PageUrl;
            var body = await Task.Run(async () =>
            {
                var url = new Uri($"https://flingtrainer.com/wp-json/get_trainer_file_list/{chosen.Slug}");
                return await TrainerDownload.FetchTextBoundedAsync(
                    _http,
                    url,
                    TrainerDownload.MaxFileListBytes,
                    TrainerDownload.IsSameFlingOrigin).ConfigureAwait(false);
            });
            var releases = TrainerDownload.BuildReleases(TrainerDownload.ParseFileList(body), pageUrl);
            Dispatcher.UIThread.Post(() =>
            {
                Model.ApplyReleases(game, generation, releases, "");
                if (Model.Selected?.Key != game.Key) return;
                _selectedRelease = releases.FirstOrDefault();
                _downloadedTrainerDir = null;
                if (_selectedRelease is not null)
                {
                    var dir = TrainerDownload.TrainerDir(game.Key, _selectedRelease.DownloadUrl);
                    if (TrainerDownload.TryReadRunnable(game.Key, dir, out _, out _, out _))
                        _downloadedTrainerDir = dir;
                }
                _syncingReleases = true;
                ReleaseList.SelectedItem = _selectedRelease;
                _syncingReleases = false;
                UpdateSectionHints();
                UpdateReleaseSelection();
                SetStatus(releases.Count == 0
                    ? Localization.F("status.no_standalone_zip_for", ("title", chosen.Title))
                    : Localization.F("status.releases_found", ("count", releases.Count), ("title", chosen.Title), ("latest", _selectedRelease?.Label)));
            });
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException
            or TrainerDownload.DownloadException or InvalidOperationException)
        {
            SetStatus(Localization.F("status.open_fling_manual", ("error", e.Message)), attention: true);
        }
        finally
        {
            if (!_busy && !_catalogLoading && !_waitingForGame) WorkProgress.IsVisible = false;
        }
    }

    async Task DownloadSelectedAsync()
    {
        if (_busy) return;
        if (Model.Selected is not { } game || _selectedRelease is not { } release)
        {
            SetStatus(Localization.T("status.search_select_first"), attention: true);
            return;
        }
        var dir = TrainerDownload.TrainerDir(game.Key, release.DownloadUrl);
        if (TrainerDownload.TryReadRunnable(game.Key, dir, out _, out _, out _))
        {
            _downloadedTrainerDir = dir;
            SetStatus(Localization.F("status.already_downloaded", ("label", release.Label)));
            UpdatePrimaryAction();
            SetActiveStep(RecommendedStep());
            return;
        }
        _busy = true;
        WorkProgress.IsVisible = true;
        UpdateActionButtons();
        SetStatus(Localization.F("status.downloading", ("label", release.Label)));
        try
        {
            _downloadedTrainerDir = await Task.Run(() => TrainerDownload.DownloadAsync(_http, release, game.Key));
            SetStatus(Localization.F("status.downloaded", ("label", release.Label)));
            if (Model.Selected?.Key == game.Key)
            {
                _syncingDownloaded = true;
                Model.ApplyDownloaded(game, TrainerDownload.ListDownloaded(game.Key));
                var match = Model.Downloaded.FirstOrDefault(d => d.Dir == _downloadedTrainerDir);
                DownloadedList.SelectedItem = match;
                _syncingDownloaded = false;
                UpdateSectionHints();
                UpdatePrimaryAction();
                SetActiveStep(RecommendedStep());
            }
        }
        catch (Exception e) when (e is TrainerDownload.DownloadException or IOException or InvalidDataException)
        {
            SetStatus(e is TrainerDownload.DownloadException de && de.PageUrl is not null
                ? Localization.F("status.open_fling_manual", ("error", e.Message))
                : e.Message, attention: true);
        }
        finally
        {
            _busy = false;
            if (!_waitingForGame && !_catalogLoading) WorkProgress.IsVisible = false;
            UpdateActionButtons();
            UpdateFlowUi();
        }
    }

    // ---- Run trainer ----

    async Task RunTrainerAsync()
    {
        if (_busy) return;
        if (Model.Selected is not { } row) return;
        if (_downloadedTrainerDir is null || _selectedRelease is null)
        {
            SetStatus(Localization.T("status.download_trainer_first"), attention: true);
            return;
        }
        var trainerDir = _downloadedTrainerDir;
        var selectedRelease = _selectedRelease;
        if (!TrainerDownload.TryReadRunnable(row.Key, trainerDir, out _, out _, out var error))
        {
            SetStatus(error, attention: true);
            return;
        }
        var trainerExe = IOPath.Combine(trainerDir, "trainer.exe");
        _busy = true;
        UpdateActionButtons();
        try
        {
            var resolved = await Task.Run(() => ResolveRowTarget(row));
            if (!resolved.Ok || resolved.Target is null)
            {
                SetStatus(resolved.Error.Length > 0 ? resolved.Error : Localization.T("status.start_game_in_prefix"),
                    attention: true);
                return;
            }
            var runtime = OperatingSystem.IsWindows()
                ? WindowsPlatform.ReadWindowsRuntimeStatus()
                : ProtonRuntime.ReadRuntimeStatus(resolved.Target.PrefixCanonical);
            if (runtime.Unknown)
            {
                SetStatus(runtime.UnknownReason ?? Localization.T("status.registry_unreadable"), attention: true);
                return;
            }
            if (!runtime.Ready)
            {
                SetStatus(OperatingSystem.IsWindows()
                        ? Localization.F("status.missing_windows", ("items", string.Join(", ", runtime.Missing)))
                        : Localization.F("status.missing_prefix", ("items", string.Join(", ", runtime.Missing))),
                    attention: true);
                return;
            }
            var sandboxNote = Localization.T(OperatingSystem.IsWindows()
                ? "confirm.run.sandbox_windows"
                : "confirm.run.sandbox_linux");
            var targetLabel = Localization.T(OperatingSystem.IsWindows()
                ? "prefix.label.game_folder"
                : "prefix.label.prefix");
            var confirmed = await ConfirmDialog.AskAsync(this,
                Localization.T("confirm.run.title"),
                Localization.F("confirm.run.body",
                    ("game", row.Name),
                    ("trainer", trainerExe),
                    ("source", selectedRelease.DownloadUrl),
                    ("targetLabel", targetLabel),
                    ("target", resolved.Target.PrefixCanonical),
                    ("sandboxNote", sandboxNote)),
                Localization.T("confirm.run.button"));
            if (!confirmed)
            {
                SetStatus(Localization.T("status.trainer_cancelled"));
                return;
            }

            // Recheck cached trainer, live target, and runtimes at dispatch (under advisory prefix lock on Linux).
            using var prefixLock = OperatingSystem.IsWindows()
                ? null
                : PrefixLock.Acquire(resolved.Target.PrefixCanonical);
            if (!TrainerDownload.TryReadRunnable(row.Key, trainerDir, out _, out _, out var dispatchError))
            {
                SetStatus(dispatchError, attention: true);
                return;
            }
            var rechecked = await Task.Run(() => ResolveRowTarget(row));
            if (!rechecked.Ok || rechecked.Target is null)
            {
                SetStatus(rechecked.Error.Length > 0 ? rechecked.Error : Localization.T("status.session_vanished"),
                    attention: true);
                return;
            }
            if (rechecked.Target.PrefixCanonical != resolved.Target.PrefixCanonical
                || rechecked.Target.WineserverPid != resolved.Target.WineserverPid
                || rechecked.Target.ProtonDir != resolved.Target.ProtonDir)
            {
                SetStatus(Localization.T("status.session_changed"),
                    attention: true);
                return;
            }
            var recheckedRuntime = OperatingSystem.IsWindows()
                ? WindowsPlatform.ReadWindowsRuntimeStatus()
                : ProtonRuntime.ReadRuntimeStatus(rechecked.Target.PrefixCanonical);
            if (!recheckedRuntime.Ready)
            {
                SetStatus(recheckedRuntime.Unknown
                    ? (recheckedRuntime.UnknownReason ?? Localization.T("status.registry_unreadable"))
                    : Localization.F("status.missing_runtimes", ("items", string.Join(", ", recheckedRuntime.Missing))),
                    attention: true);
                return;
            }

            ProcessSpec spec;
            if (OperatingSystem.IsWindows())
            {
                spec = GameLaunch.WindowsTrainerCommand(trainerExe, rechecked.GameCwd ?? rechecked.Target.PrefixCanonical);
            }
            else if (rechecked.Steam is { } steam)
            {
                var root = SteamDiscovery.DefaultSteamRoot() ?? steam.SteamRoot;
                spec = GameLaunch.SteamTrainerCommand(trainerExe, steam, rechecked.Target, root);
            }
            else
            {
                spec = GameLaunch.LocalTrainerCommand(trainerExe, rechecked.Profile!, rechecked.GameCwd);
            }
            var child = _processHost.Start(spec, role: "Trainer");
            SetStatus(Localization.F("status.trainer_started", ("pid", child.Process.Id)));
        }
        catch (Exception e) when (e is RunningTargetResolver.ResolutionException or TrainerDownload.DownloadException
            or InvalidOperationException or Win32Exception or IOException)
        {
            SetStatus(GameLaunch.FormatLaunchError(e), attention: true);
        }
        finally
        {
            _busy = false;
            UpdateActionButtons();
            UpdateFlowUi();
        }
    }

    static string? ResolveFaugusProton(string faugusPrefix) =>
        PrefixPreparer.ProtonDirFromConfigInfo(faugusPrefix)
        ?? PrefixPreparer.ProtonDirFromConfigInfo(IOPath.GetDirectoryName(faugusPrefix.TrimEnd('/')) ?? "");

    RowTarget ResolveRowTarget(GameRow row)
    {
        try
        {
            switch (row.Id)
            {
                case GameId.Steam steamId:
                {
                    var game = _steamGames?.FirstOrDefault(g => g.AppId == steamId.AppId);
                    if (game is null)
                        return new(false, Localization.T("status.steam_not_discovered"), null, null, null, null);
                    var target = OperatingSystem.IsWindows()
                        ? RunningTargetResolver.ResolveWindowsSteam(game)
                        : RunningTargetResolver.ResolveSteam(game);
                    return new(true, "", target, game, null, game.InstallDir);
                }
                case GameId.Local localId:
                {
                    var game = _store.LocalGames.FirstOrDefault(g => g.Id == localId.Id);
                    if (game is null)
                        return new(false, Localization.T("status.local_not_found"), null, null, null, null);
                    if (OperatingSystem.IsWindows())
                    {
                        var winTarget = RunningTargetResolver.ResolveWindowsLocal(game);
                        return new(true, "", winTarget, null, null, IOPath.GetDirectoryName(game.GameExe));
                    }
                    var profile = _store.Profiles.FirstOrDefault(p => p.Id == game.ProfileId);
                    if (profile is null)
                        return new(false, Localization.T("status.no_profile"), null, null, null, null);
                    var target = RunningTargetResolver.ResolveLocal(game, profile);
                    return new(true, "", target, null, profile, IOPath.GetDirectoryName(game.GameExe));
                }
                case GameId.Faugus faugus:
                {
                    if (string.IsNullOrWhiteSpace(faugus.Prefix) || !Directory.Exists(faugus.Prefix))
                        return new(false, Localization.T("status.faugus_no_prefix"), null, null, null, null);
                    var proton = ResolveFaugusProton(faugus.Prefix) ?? "";
                    if (proton.Length == 0)
                        return new(false, Localization.T("status.faugus_no_proton"), null, null, null, null);
                    var game = new LocalGame
                    {
                        Id = Guid.NewGuid(), Name = faugus.Title, GameExe = faugus.Path, ProfileId = Guid.Empty,
                    };
                    var profile = new PrefixProfile
                    {
                        Id = Guid.Empty, Label = "Faugus", PrefixRoot = faugus.Prefix, ProtonDir = proton,
                    };
                    var target = RunningTargetResolver.ResolveLocal(game, profile);
                    return new(true, "", target, null, profile, IOPath.GetDirectoryName(faugus.Path));
                }
            }
        }
        catch (RunningTargetResolver.ResolutionException e)
        {
            return new(false, e.Message, null, null, null, null);
        }
        catch (Exception e)
        {
            return new(false, e.Message, null, null, null, null);
        }
        return new(false, Localization.T("status.unsupported_game"), null, null, null, null);
    }

    // ---- Start game ----

    void CancelGameWait()
    {
        if (_waitCts is null) return;
        try { _waitCts.Cancel(); } catch { }
        _waitCts.Dispose();
        _waitCts = null;
        _waitingForGame = false;
        CancelWaitButton.IsVisible = false;
        if (!_busy && !_catalogLoading) WorkProgress.IsVisible = false;
        UpdateFlowUi();
    }

    async Task StartGameAsync(GameRow row)
    {
        if (_busy) return;
        try
        {
            ProcessSpec spec;
            switch (row.Id)
            {
                case GameId.Steam steamId:
                    spec = GameLaunch.SteamOpenCommand(steamId.AppId);
                    break;
                case GameId.Local localId:
                {
                    var game = _store.LocalGames.FirstOrDefault(g => g.Id == localId.Id)
                        ?? throw new InvalidOperationException(Localization.T("status.local_not_found"));
                    if (OperatingSystem.IsWindows())
                    {
                        if (!File.Exists(game.GameExe))
                            throw new InvalidOperationException(Localization.F("status.exe_not_found", ("path", game.GameExe)));
                        spec = GameLaunch.WindowsGameCommand(game);
                        break;
                    }
                    var profile = _store.Profiles.FirstOrDefault(p => p.Id == game.ProfileId)
                        ?? throw new InvalidOperationException(Localization.T("status.no_profile"));
                    if (string.IsNullOrWhiteSpace(profile.ProtonDir)
                        || !File.Exists(IOPath.Combine(profile.ProtonDir, "proton")))
                        throw new InvalidOperationException(Localization.T("status.no_proton_runner"));
                    if (!Directory.Exists(profile.PrefixRoot))
                        throw new InvalidOperationException(Localization.T("status.prefix_not_present"));
                    spec = GameLaunch.LocalGameCommand(game, profile);
                    break;
                }
                case GameId.Faugus faugus:
                    spec = GameLaunch.FaugusOpenCommand(faugus.GameId);
                    break;
                default:
                    throw new InvalidOperationException(Localization.T("status.unsupported_game"));
            }
            _processHost.Start(spec, role: "Game");
            CancelGameWait();
            _waitCts = new CancellationTokenSource();
            var token = _waitCts.Token;
            var key = row.Key;
            _waitingForGame = true;
            CancelWaitButton.IsVisible = true;
            WorkProgress.IsVisible = true;
            UpdateFlowUi();
            SetStatus(Localization.F("status.waiting_for_game", ("game", row.Name)));

            var result = await Task.Run(async () =>
            {
                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(120);
                while (DateTime.UtcNow < deadline && !token.IsCancellationRequested)
                {
                    var probe = ResolveRowTarget(row);
                    if (probe.Ok) return probe;
                    try { await Task.Delay(2000, token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
                return token.IsCancellationRequested
                    ? new RowTarget(false, Localization.T("status.stopped_waiting"), null, null, null, null)
                    : new RowTarget(false, Localization.T("status.game_timeout"), null, null, null, null);
            });

            Dispatcher.UIThread.Post(() =>
            {
                _waitingForGame = false;
                CancelWaitButton.IsVisible = false;
                if (!_busy && !_catalogLoading) WorkProgress.IsVisible = false;
                if (Model.Selected?.Key != key) return;
                if (result.Ok)
                {
                    _selectedRunning = true;
                    PopulatePrefixDetails(row);
                    SetStatus(Localization.F("status.game_running", ("game", row.Name)));
                    UpdatePrimaryAction();
                    if (HasVerifiedTrainer() && _prefixReady)
                        SetActiveStep(FlowStep.Launch);
                }
                else
                {
                    UpdateFlowUi();
                    SetStatus(result.Error, attention: !token.IsCancellationRequested);
                }
            });
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or Win32Exception)
        {
            CancelGameWait();
            SetStatus(GameLaunch.FormatLaunchError(e), attention: true);
        }
    }

    // ---- Prepare prefix ----

    async Task PreparePrefixAsync()
    {
        if (_busy) return;
        if (Model.Selected is not { } row) return;
        try
        {
            string prefix;
            string proton;
            SteamGame? steamGame = null;
            PrefixProfile? profile = null;
            string? backupParent = null;
            switch (row.Id)
            {
                case GameId.Steam steamId:
                {
                    steamGame = _steamGames?.FirstOrDefault(g => g.AppId == steamId.AppId);
                    if (steamGame is null)
                    {
                        SetStatus(Localization.T("status.steam_not_discovered"), attention: true);
                        return;
                    }
                    prefix = steamGame.WinePrefix;
                    proton = PrefixPreparer.ProtonDirFromConfigInfo(steamGame.CompatData)
                        ?? Localization.T("prefix.proton.steam_unknown");
                    backupParent = IOPath.Combine(steamGame.CompatData, ".fling-launcher-backups");
                    break;
                }
                case GameId.Local localId:
                {
                    var game = _store.LocalGames.FirstOrDefault(g => g.Id == localId.Id);
                    profile = game is null ? null : _store.Profiles.FirstOrDefault(p => p.Id == game.ProfileId);
                    if (profile is null)
                    {
                        SetStatus(Localization.T("status.no_profile"), attention: true);
                        return;
                    }
                    prefix = profile.PrefixRoot;
                    proton = profile.ProtonDir.Length > 0 ? profile.ProtonDir : Localization.T("prefix.proton.not_set");
                    if (!profile.Owned && LinuxProcess.Canonical(prefix) is { } extCanonical)
                        backupParent = PrefixPreparer.ExternalBackupParent(extCanonical);
                    break;
                }
                case GameId.Faugus faugus:
                {
                    var faugusCanonical = LinuxProcess.Canonical(faugus.Prefix);
                    if (faugusCanonical is null)
                    {
                        SetStatus(Localization.T("status.faugus_prefix_missing"), attention: true);
                        return;
                    }
                    var faugusProton = ResolveFaugusProton(faugusCanonical);
                    if (faugusProton is null)
                    {
                        SetStatus(Localization.T("status.faugus_proton_missing"), attention: true);
                        return;
                    }
                    prefix = faugusCanonical;
                    proton = faugusProton;
                    backupParent = PrefixPreparer.ExternalBackupParent(faugusCanonical);
                    profile = new PrefixProfile
                    {
                        Id = Guid.Empty,
                        Label = "Faugus",
                        PrefixRoot = faugusCanonical,
                        ProtonDir = faugusProton,
                        Owned = false,
                    };
                    break;
                }
                default:
                    return;
            }

            // App-owned local prefixes that do not exist yet will be initialized by PrepareLocalAsync.
            var needsInit = profile is { Owned: true } && !File.Exists(IOPath.Combine(prefix, "system.reg"));
            IReadOnlyList<string> missing;
            if (needsInit)
            {
                if (string.IsNullOrWhiteSpace(profile!.ProtonDir) || !File.Exists(IOPath.Combine(profile.ProtonDir, "proton")))
                {
                    SetStatus(Localization.T("status.choose_proton_dir"), attention: true);
                    return;
                }
                missing = ["vcrun2022", "dotnet48"];
            }
            else
            {
                var status = ProtonRuntime.ReadRuntimeStatus(prefix);
                if (status.Unknown)
                {
                    SetStatus(status.UnknownReason ?? Localization.T("prefix.diag.registry_unreadable"), attention: true);
                    return;
                }
                if (status.Ready)
                {
                    SetStatus(Localization.T("status.prefix_already_ready"));
                    PopulatePrefixDetails(row);
                    UpdateFlowUi();
                    return;
                }
                missing = PrefixPreparer.MissingVerbs(status);
            }

            var toolNote = Localization.T(steamGame is not null
                ? "confirm.prepare.tool_steam"
                : "confirm.prepare.tool_umu");
            var summary = Localization.F("confirm.prepare.body",
                ("game", row.Name),
                ("prefix", prefix),
                ("proton", proton),
                ("initLine", needsInit ? Localization.T("confirm.prepare.step_init") : ""),
                ("missing", string.Join(", ", missing)),
                ("backupLine", backupParent is null ? "" : Localization.F("confirm.prepare.backup_line", ("path", backupParent))),
                ("toolNote", toolNote));
            if (!await ConfirmDialog.AskAsync(this,
                    Localization.T("confirm.prepare.title"),
                    summary,
                    Localization.T("confirm.prepare.button")))
                return;
            _busy = true;
            WorkProgress.IsVisible = true;
            PreparePrefixButton.Content = Localization.T("prefix.preparing_button");
            UpdateActionButtons();
            SetStatus(Localization.F("status.preparing_prefix", ("items", string.Join(", ", missing))));
            void Report(string stage)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (Model.Selected?.Key == row.Key)
                        SetStatus(stage);
                });
            }
            var runner = new RealProcessRunner();
            PrefixPreparer.PrepareOutcome outcome = steamGame is not null
                ? await PrefixPreparer.PrepareSteamAsync(steamGame,
                    SteamDiscovery.DefaultSteamRoot() ?? steamGame.SteamRoot, runner, Report)
                : await PrefixPreparer.PrepareLocalAsync(profile!, runner, Report);
            SetStatus(outcome.Message + (outcome.BackupPath is null ? "" : Localization.F("status.backup_suffix", ("path", outcome.BackupPath))),
                attention: !outcome.Ok);
            PopulatePrefixDetails(row);
            if (outcome.Ok && Model.Selected?.Key == row.Key)
                SetActiveStep(RecommendedStep());
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException
            or PrefixPreparer.PrepareException)
        {
            SetStatus(e.Message, attention: true);
        }
        finally
        {
            _busy = false;
            if (!_waitingForGame && !_catalogLoading) WorkProgress.IsVisible = false;
            PreparePrefixButton.Content = Localization.T("prefix.prepare_button");
            UpdateActionButtons();
            UpdateFlowUi();
        }
    }

    void OpenFlingPage()
    {
        if (Model.Selected is not { } _) return;
        var url = _selectedRelease?.PageUrl.ToString() ?? FlingCatalog.AllTrainersUrl;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !TrainerDownload.IsSameFlingOrigin(uri))
        {
            SetStatus(Localization.T("status.refuse_non_fling"), attention: true);
            return;
        }
        try
        {
            var spec = GameLaunch.OpenFlingUrlCommand(uri);
            using var p = Process.Start(spec.ToStartInfo());
        }
        catch (Exception e)
        {
            SetStatus(Localization.F("status.open_page_failed", ("error", e.Message)), attention: true);
        }
    }

    // ---- Detail pane state ----

    void UpdateDetailPane(bool selectRecommendedStep = false)
    {
        var sel = Model.Selected;
        GameHeading.Text = sel?.Name ?? Localization.T("header.library");
        GameKindBadge.IsVisible = sel is not null;
        GameKindText.Text = sel?.Kind ?? "";
        GameSubheading.Text = sel is null
            ? Localization.T("header.empty_subtitle")
            : Localization.F(sel.Hidden ? "header.entry_subtitle_hidden" : "header.entry_subtitle", ("kind", sel.Kind));
        SearchBox.PlaceholderText = sel is null
            ? Localization.T("trainer.search.placeholder_empty")
            : Localization.F("trainer.search.placeholder_game", ("game", sel.Name));
        SignatureLine.Text = sel is null
            ? Localization.T("launch.signature.empty")
            : Localization.F("launch.signature.none", ("game", sel.Name));
        _selectedRelease = null;
        _downloadedTrainerDir = null;
        _syncingDownloaded = true;
        Model.Downloaded.Clear();
        DownloadedList.SelectedItem = null;
        _syncingReleases = true;
        ReleaseList.SelectedItem = null;
        if (sel is not null)
        {
            var downloads = TrainerDownload.ListDownloaded(sel.Key);
            Model.ApplyDownloaded(sel, downloads);
            if (downloads.Count > 0)
            {
                DownloadedList.SelectedItem = downloads[0];
                _selectedRelease = downloads[0].Release;
                _downloadedTrainerDir = downloads[0].Dir;
                ReleaseList.SelectedItem = Model.Releases.FirstOrDefault(r =>
                    r.DownloadUrl == downloads[0].Release.DownloadUrl);
            }
        }
        _syncingReleases = false;
        _syncingDownloaded = false;
        _primaryActionKind = PrimaryActionKind.Search;
        PrimaryActionButton.Content = Localization.T("launch.action.search");
        _selectedRunning = false;
        RunningBadge.IsVisible = false;
        PopulatePrefixDetails(sel);
        UpdateSectionHints();
        UpdateReleaseSelection();
        UpdateActionButtons();
        if (selectRecommendedStep)
            SetActiveStep(RecommendedStep());
        else
            UpdateFlowUi();
        if (sel is not null) _ = ProbeRunningStateAsync(sel, allowAutoAdvance: selectRecommendedStep);
    }

    async Task ProbeRunningStateAsync(GameRow row, bool allowAutoAdvance)
    {
        if (_probingRunning) return;
        _probingRunning = true;
        var key = row.Key;
        try
        {
            var running = await Task.Run(() => ResolveRowTarget(row).Ok);
            if (Model.Selected?.Key != key) return;
            var changed = _selectedRunning != running || RunningBadge.IsVisible != running;
            if (changed)
            {
                var becameRunning = !_selectedRunning && running;
                _selectedRunning = running;
                RunningBadge.IsVisible = running;
                UpdateActionButtons();
                if (becameRunning && allowAutoAdvance && _activeStep == FlowStep.Game
                    && HasVerifiedTrainer() && _prefixReady)
                    SetActiveStep(FlowStep.Launch);
                else
                    UpdateFlowUi();
            }
        }
        catch
        {
            // Read-only probe must never disturb the UI.
        }
        finally
        {
            _probingRunning = false;
            if (Model.Selected is { } current && current.Key != key && !_busy)
                _ = ProbeRunningStateAsync(current, allowAutoAdvance: true);
        }
    }

    void UpdateSectionHints()
    {
        ReleasesEmpty.IsVisible = Model.Releases.Count == 0;
        ReleasesCountBadge.IsVisible = Model.Releases.Count > 0;
        ReleasesCountText.Text = Model.Releases.Count.ToString();
        DownloadedEmpty.IsVisible = Model.Downloaded.Count == 0;
        DeleteAllDownloadedButton.IsVisible = Model.Downloaded.Count > 0;
        DeleteAllDownloadedButton.IsEnabled = !_busy && Model.Downloaded.Count > 0;
    }

    /// <summary>Read-only prefix diagnostics for the selected row. Never installs, never writes.</summary>
    void PopulatePrefixDetails(GameRow? sel)
    {
        PrefixPath.Text = "—";
        ProtonPath.Text = "—";
        SetIndicator(DotNetPill, DotNetIndicator, "—", isOk: false, isAttention: false);
        SetIndicator(VcPill, VcIndicator, "—", isOk: false, isAttention: false);
        SetReadinessBadge(null);
        PrefixDiag.Text = "";
        _prefixReady = false;
        _prefixNeedsFirstLaunch = false;
        _prefixCanPrepare = false;
        _prefixSummary = Localization.T("step.prefix.sub.check");
        if (sel is null) return;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                PrefixPath.Text = sel.Id switch
                {
                    GameId.Steam appId => _steamGames?.FirstOrDefault(g => g.AppId == appId.AppId)?.InstallDir ?? "—",
                    GameId.Local localId => _store.LocalGames.FirstOrDefault(g => g.Id == localId.Id) is { } lg
                        ? (IOPath.GetDirectoryName(lg.GameExe) ?? lg.GameExe)
                        : "—",
                    _ => "—",
                };
                var winStatus = WindowsPlatform.ReadWindowsRuntimeStatus();
                ApplyRuntimeStatus(winStatus);
                _prefixCanPrepare = false;
                if (!winStatus.Ready && winStatus.Missing.Count > 0)
                    PrefixDiag.Text = Localization.F("prefix.diag.windows_missing", ("items", string.Join(", ", winStatus.Missing)));
                else if (winStatus.Ready)
                    PrefixDiag.Text = Localization.T("prefix.diag.windows_ready");
                return;
            }
            switch (sel.Id)
            {
                case GameId.Local localId:
                {
                    var localGame = _store.LocalGames.FirstOrDefault(g => g.Id == localId.Id);
                    var profile = localGame is null
                        ? null
                        : _store.Profiles.FirstOrDefault(p => p.Id == localGame.ProfileId);
                    if (profile is null)
                    {
                        PrefixDiag.Text = Localization.T("prefix.diag.no_profile");
                        _prefixSummary = Localization.T("step.prefix.sub.no_profile");
                        return;
                    }
                    PrefixPath.Text = profile.PrefixRoot;
                    ProtonPath.Text = profile.ProtonDir.Length > 0 ? profile.ProtonDir : Localization.T("prefix.proton.not_set");
                    var status = ProtonRuntime.ReadRuntimeStatus(profile.PrefixRoot);
                    ApplyRuntimeStatus(status);
                    var hasProton = !string.IsNullOrWhiteSpace(profile.ProtonDir)
                        && File.Exists(IOPath.Combine(profile.ProtonDir, "proton"));
                    if (profile.Owned && !File.Exists(IOPath.Combine(profile.PrefixRoot, "system.reg")))
                    {
                        PrefixDiag.Text = Localization.T("prefix.diag.owned_not_init");
                        SetReadinessBadge(Localization.T("prefix.badge.needs_init"), ok: false, attention: true);
                        _prefixSummary = Localization.T("step.prefix.sub.needs_init");
                        _prefixCanPrepare = hasProton;
                    }
                    else
                    {
                        _prefixCanPrepare = !status.Ready && !status.Unknown && hasProton;
                        if (!status.Ready && !status.Unknown && !profile.Owned)
                            PrefixDiag.Text += Localization.T("prefix.diag.external_backup_hint");
                    }
                    break;
                }
                case GameId.Steam appId:
                {
                    var game = _steamGames?.FirstOrDefault(g => g.AppId == appId.AppId);
                    if (game is null)
                    {
                        PrefixDiag.Text = Localization.T("prefix.diag.steam_not_discovered");
                        _prefixSummary = Localization.T("step.prefix.sub.not_discovered");
                        return;
                    }
                    PrefixPath.Text = game.WinePrefix;
                    var proton = PrefixPreparer.ProtonDirFromConfigInfo(game.CompatData);
                    ProtonPath.Text = proton ?? Localization.T("prefix.proton.steam_unknown");
                    var status = ProtonRuntime.ReadRuntimeStatus(game.WinePrefix);
                    ApplyRuntimeStatus(status);
                    if (!Directory.Exists(game.WinePrefix))
                    {
                        PrefixDiag.Text = Localization.T("prefix.diag.steam_launch_once");
                        SetReadinessBadge(Localization.T("prefix.badge.not_initialized"), ok: false, attention: true);
                        _prefixNeedsFirstLaunch = true;
                        _prefixCanPrepare = false;
                        _prefixSummary = Localization.T("step.prefix.sub.launch_once");
                    }
                    else
                    {
                        _prefixCanPrepare = !status.Ready && !status.Unknown;
                        if (_prefixCanPrepare)
                            PrefixDiag.Text += Localization.T("prefix.diag.steam_close_hint");
                    }
                    break;
                }
                case GameId.Faugus faugus:
                {
                    if (faugus.Prefix.Length > 0 && Directory.Exists(faugus.Prefix))
                    {
                        PrefixPath.Text = faugus.Prefix;
                        var proton = ResolveFaugusProton(faugus.Prefix);
                        ProtonPath.Text = proton ?? Localization.T("prefix.proton.faugus_unknown");
                        var status = ProtonRuntime.ReadRuntimeStatus(faugus.Prefix);
                        ApplyRuntimeStatus(status);
                        _prefixCanPrepare = !status.Ready && !status.Unknown && proton is not null;
                        if (_prefixCanPrepare)
                            PrefixDiag.Text += Localization.T("prefix.diag.faugus_umu_hint");
                        else if (status.Ready)
                            PrefixDiag.Text = Localization.T("prefix.diag.faugus_ready");
                    }
                    else
                    {
                        PrefixDiag.Text = Localization.T("prefix.diag.faugus_missing");
                        SetReadinessBadge(Localization.T("prefix.badge.not_initialized"), ok: false, attention: true);
                        _prefixSummary = Localization.T("step.prefix.sub.not_initialized");
                    }
                    break;
                }
            }
        }
        catch (Exception e)
        {
            PrefixDiag.Text = Localization.F("prefix.diag.failed", ("error", e.Message));
            _prefixSummary = Localization.T("step.prefix.sub.unknown");
        }
    }

    void ApplyRuntimeStatus(RuntimeStatus status)
    {
        SetIndicator(DotNetPill, DotNetIndicator,
            Localization.T(status.Unknown ? "prefix.indicator.unknown" : status.DotNetReady ? "prefix.indicator.present" : "prefix.indicator.missing"),
            isOk: !status.Unknown && status.DotNetReady,
            isAttention: !status.Unknown && !status.DotNetReady);
        SetIndicator(VcPill, VcIndicator,
            Localization.T(status.Unknown ? "prefix.indicator.unknown" : status.VcReady ? "prefix.indicator.present" : "prefix.indicator.missing"),
            isOk: !status.Unknown && status.VcReady,
            isAttention: !status.Unknown && !status.VcReady);
        _prefixReady = status.Ready;
        if (status.Ready)
        {
            SetReadinessBadge(Localization.T("prefix.badge.ready"), ok: true, attention: false);
            _prefixSummary = Localization.T("step.prefix.sub.ready");
        }
        else if (status.Missing.Count > 0)
        {
            SetReadinessBadge(Localization.T("prefix.badge.missing"), ok: false, attention: true);
            _prefixSummary = Localization.T("step.prefix.sub.missing");
        }
        else if (status.Unknown)
        {
            SetReadinessBadge(Localization.T("prefix.badge.unknown"), ok: false, attention: false);
            _prefixSummary = Localization.T("step.prefix.sub.unknown");
        }

        if (status.Missing.Count > 0)
            PrefixDiag.Text = Localization.F("prefix.diag.missing", ("items", string.Join(", ", status.Missing)));
        else if (status.Unknown)
            PrefixDiag.Text = status.UnknownReason ?? Localization.T("prefix.diag.registry_unreadable");
    }

    void SetReadinessBadge(string? label, bool ok = false, bool attention = false)
    {
        if (label is null)
        {
            PrefixReadinessBadge.IsVisible = false;
            return;
        }
        PrefixReadinessBadge.IsVisible = true;
        PrefixReadinessText.Text = label;
        PrefixReadinessBadge.Classes.Set("ok", ok);
        PrefixReadinessBadge.Classes.Set("attention", attention);
        PrefixReadinessText.Classes.Set("ok", ok);
        PrefixReadinessText.Classes.Set("attention", attention);
        PrefixReadinessText.Classes.Set("muted", !ok && !attention);
    }

    static void SetIndicator(Border pill, TextBlock indicator, string text, bool isOk, bool isAttention)
    {
        indicator.Text = text;
        pill.Classes.Set("ok", isOk);
        pill.Classes.Set("attention", isAttention);
        indicator.Classes.Set("ok", isOk);
        indicator.Classes.Set("attention", isAttention);
        indicator.Classes.Set("muted", !isOk && !isAttention);
    }

    void UpdateReleaseSelection()
    {
        var sel = Model.Selected;
        SignatureLine.Text = sel is null
            ? Localization.T("launch.signature.empty")
            : _selectedRelease is { } release
                ? $"{sel.Name} — {release.Label}"
                : Localization.F("launch.signature.none", ("game", sel.Name));
        UpdatePrimaryAction();
    }

    /// <summary>Updates PrimaryActionButton (Download / Run trainer) and refreshes the 4-step flow UI.</summary>
    void UpdatePrimaryAction()
    {
        PrimaryActionButton.IsEnabled = !_busy && Model.Selected is not null;
        if (Model.Selected is null || _selectedRelease is null)
        {
            _primaryActionKind = PrimaryActionKind.Search;
            PrimaryActionButton.Content = Localization.T("launch.action.search");
            PrimaryActionButton.IsVisible = false;
            UpdateActionButtons();
            UpdateFlowUi();
            return;
        }
        if (HasVerifiedTrainer())
        {
            _primaryActionKind = PrimaryActionKind.RunTrainer;
            PrimaryActionButton.Content = Localization.T("launch.action.run");
        }
        else
        {
            _primaryActionKind = PrimaryActionKind.Download;
            PrimaryActionButton.Content = Localization.T("launch.action.download");
        }
        PrimaryActionButton.IsVisible = true;
        UpdateActionButtons();
        UpdateFlowUi();
    }

    void UpdateActionButtons()
    {
        var sel = Model.Selected;
        StartButton.IsEnabled = sel is not null && !_busy && !_selectedRunning;
        StartButton.Content = _selectedRunning
            ? Localization.T("game.start.running")
            : sel?.Id switch
            {
                GameId.Steam => Localization.T("game.start.steam"),
                GameId.Faugus => Localization.T("game.start.faugus"),
                GameId.Local => Localization.T("game.start.local"),
                _ => Localization.T("game.start.local"),
            };
        PreparePrefixButton.IsEnabled = sel is not null && !_busy && !_selectedRunning && !_prefixReady;
        ToolTip.SetTip(PreparePrefixButton,
            _selectedRunning
                ? Localization.T("prefix.tooltip.close_game")
                : _prefixReady
                    ? Localization.T("prefix.tooltip.already_ready")
                    : null);
        SecondaryActionButton.IsEnabled = sel is not null;
        PrimaryActionButton.IsEnabled = !_busy && sel is not null;
        SearchBox.IsEnabled = sel is not null && !_busy;
        SearchButton.IsEnabled = sel is not null && !_busy;
        RefreshCatalogButton.IsEnabled = sel is not null && !_busy;
        DeleteAllDownloadedButton.IsEnabled = !_busy && Model.Downloaded.Count > 0;
        RefreshLibraryButton.IsEnabled = !_busy;
        AddGameButton.IsEnabled = !_busy;
    }

    void UpdateRailHeader()
    {
        var hiddenCount = Model.Rows.Count(r => r.Hidden);
        ShowHiddenToggle.Content = hiddenCount > 0
            ? Localization.F("rail.show_hidden_count", ("count", hiddenCount))
            : Localization.T("rail.show_hidden");
        RailCountText.Text = Model.RailRows.Count.ToString();
    }

    void ApplyTheme(string theme, bool save)
    {
        _theme = theme == "light" ? "light" : "dark";
        if (Application.Current is { } app)
            app.RequestedThemeVariant = _theme == "light" ? ThemeVariant.Light : ThemeVariant.Dark;
        var showMoon = _theme == "light"; // in light theme offer switching to dark
        MoonIcon.IsVisible = showMoon;
        SunIcon.IsVisible = !showMoon;
        var themeTip = Localization.T(_theme == "light" ? "topbar.theme.tooltip_dark" : "topbar.theme.tooltip_light");
        ToolTip.SetTip(ThemeToggleButton, themeTip);
        AutomationProperties.SetName(ThemeToggleButton, themeTip);
        if (save) UiTheme.Save(_theme);
    }

    void OnToggleTheme(object? sender, RoutedEventArgs e) =>
        ApplyTheme(_theme == "light" ? "dark" : "light", save: true);

    void FocusSearch()
    {
        SetActiveStep(FlowStep.Trainer);
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    void OnShowHiddenToggle(object? sender, RoutedEventArgs e)
    {
        var show = ShowHiddenToggle.IsChecked == true;
        Model.SetShowHidden(show);
        _syncingRail = true;
        GameRail.SelectedItem = Model.Selected;
        _syncingRail = false;
        UpdateDetailPane(selectRecommendedStep: true);
        UpdateRailHeader();
    }

    void OnHideRowClick(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (sender is Button { DataContext: GameRow row }) SetHidden(row, !row.Hidden);
    }

    void SetHidden(GameRow row, bool hide)
    {
        if (_busy) return;
        if (_libraryLoadFailed)
        {
            SetStatus(Localization.T("status.malformed_library_hidden"), attention: true);
            return;
        }
        var key = row.Key;
        var keys = (_store.HiddenGameKeys ?? []).ToList();
        if (hide)
        {
            if (!keys.Contains(key)) keys.Add(key);
        }
        else
        {
            keys.Remove(key);
        }
        _store = new LibraryStore
        {
            Version = _store.Version,
            Profiles = _store.Profiles,
            LocalGames = _store.LocalGames,
            HiddenGameKeys = keys,
        };
        try
        {
            Library.Save(_store);
        }
        catch (Exception ex)
        {
            SetStatus(Localization.F("status.save_hidden_failed", ("error", ex.Message)), attention: true);
            return;
        }
        Model.ApplyLibrary(_store, _faugusScan, _steamScan ?? new SteamScan());
        _syncingRail = true;
        GameRail.SelectedItem = Model.Selected;
        _syncingRail = false;
        UpdateRailHeader();
        UpdateDetailPane(selectRecommendedStep: true);
        SetStatus(hide
            ? Localization.F("status.game_hidden", ("game", row.Name))
            : Localization.F("status.game_unhidden", ("game", row.Name)));
    }

    private void OnDeleteDownloadedClick(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (sender is Button { DataContext: TrainerDownload.DownloadedTrainer download }
            && Model.Selected is { } game)
            _ = DeleteDownloadedAsync(game, download);
    }

    private void OnDeleteAllDownloaded(object? sender, RoutedEventArgs e)
    {
        if (_busy || Model.Selected is not { } game) return;
        _ = DeleteAllDownloadedAsync(game);
    }

    async Task DeleteDownloadedAsync(GameRow game, TrainerDownload.DownloadedTrainer download)
    {
        if (_busy) return;
        _busy = true;
        UpdateActionButtons();
        try
        {
            if (!await ConfirmDialog.AskAsync(this,
                    Localization.T("confirm.delete.title"),
                    Localization.F("confirm.delete.body", ("label", download.Record.Label), ("dir", download.Dir)),
                    Localization.T("confirm.delete.button")))
                return;
            if (!TrainerDownload.DeleteDownloaded(game.Key, download.Dir, out var error))
            {
                SetStatus(error, attention: true);
                return;
            }
            if (Model.Selected?.Key != game.Key) return;
            RefreshDownloadedUi(game);
            SetStatus(Localization.F("status.deleted_trainer", ("label", download.Record.Label)));
        }
        finally
        {
            _busy = false;
            UpdateActionButtons();
            UpdateFlowUi();
        }
    }

    async Task DeleteAllDownloadedAsync(GameRow game)
    {
        if (_busy) return;
        var downloads = Model.Downloaded.ToList();
        if (downloads.Count == 0) return;
        _busy = true;
        UpdateActionButtons();
        try
        {
            if (!await ConfirmDialog.AskAsync(this,
                    Localization.T("confirm.delete_all.title"),
                    Localization.F("confirm.delete_all.body",
                        ("count", downloads.Count),
                        ("game", game.Name),
                        ("dir", TrainerDownload.TrainersRoot(game.Key))),
                    Localization.T("confirm.delete_all.button")))
                return;
            var failed = new List<string>();
            foreach (var download in downloads)
            {
                if (!TrainerDownload.DeleteDownloaded(game.Key, download.Dir, out var error))
                    failed.Add($"{download.Record.Label}: {error}");
            }
            if (Model.Selected?.Key != game.Key) return;
            RefreshDownloadedUi(game);
            SetStatus(failed.Count == 0
                    ? Localization.F("status.deleted_all_trainers", ("count", downloads.Count), ("game", game.Name))
                    : Localization.F("status.deleted_with_errors", ("errors", string.Join("; ", failed))),
                attention: failed.Count > 0);
        }
        finally
        {
            _busy = false;
            UpdateActionButtons();
            UpdateFlowUi();
        }
    }

    void RefreshDownloadedUi(GameRow game)
    {
        _syncingDownloaded = true;
        Model.ApplyDownloaded(game, TrainerDownload.ListDownloaded(game.Key));
        if (_downloadedTrainerDir is not null && Model.Downloaded.All(d => d.Dir != _downloadedTrainerDir))
        {
            _downloadedTrainerDir = null;
            _selectedRelease = null;
            _syncingReleases = true;
            ReleaseList.SelectedItem = null;
            _syncingReleases = false;
        }
        if (_downloadedTrainerDir is null && Model.Downloaded.Count > 0)
        {
            var first = Model.Downloaded[0];
            _selectedRelease = first.Release;
            _downloadedTrainerDir = first.Dir;
            _syncingReleases = true;
            ReleaseList.SelectedItem = Model.Releases.FirstOrDefault(r =>
                r.DownloadUrl == first.Release.DownloadUrl);
            _syncingReleases = false;
        }
        DownloadedList.SelectedItem = _downloadedTrainerDir is null
            ? null
            : Model.Downloaded.FirstOrDefault(d => d.Dir == _downloadedTrainerDir);
        _syncingDownloaded = false;
        UpdateSectionHints();
        UpdateReleaseSelection();
    }

    void SetStatus(string text, bool attention = false) => SetFooter(text, attention);

    void SetFooter(string text, bool attention = false)
    {
        FooterStatus.Text = text;
        FooterStatus.Classes.Set("attention", attention);
        var key = attention ? "ThemeAttentionBrush" : "ThemeMutedBrush";
        if (Application.Current is { } app && app.TryFindResource(key, ActualThemeVariant, out var res) && res is IBrush brush)
            FooterDot.Background = brush;
    }

    // ---- Input & Step handlers ----

    void OnKeyDown(object? sender, Avalonia.Input.KeyEventArgs e)
    {
        if (e.Key == Avalonia.Input.Key.F && e.KeyModifiers == Avalonia.Input.KeyModifiers.Control)
        {
            FocusSearch();
            e.Handled = true;
        }
        else if (e.Key == Avalonia.Input.Key.Enter && (ReferenceEquals(e.Source, SearchBox) || SearchBox.IsFocused))
        {
            _ = SearchFlingAsync(refreshCatalog: false);
            e.Handled = true;
        }
        else if (e.Key == Avalonia.Input.Key.Escape && SearchBox.IsFocused && !string.IsNullOrEmpty(SearchBox.Text))
        {
            SearchBox.Text = "";
            Model.SearchText = "";
            e.Handled = true;
        }
        else if (e.Key == Avalonia.Input.Key.Escape)
        {
            // Escape cancels the pending selection, keeping every cached choice available.
            _selectedRelease = null;
            _downloadedTrainerDir = null;
            _syncingReleases = true;
            ReleaseList.SelectedItem = null;
            _syncingReleases = false;
            _syncingDownloaded = true;
            DownloadedList.SelectedItem = null;
            _syncingDownloaded = false;
            UpdateReleaseSelection();
            e.Handled = true;
        }
    }

    private void OnSelectStepTrainer(object? sender, RoutedEventArgs e) => SetActiveStep(FlowStep.Trainer);

    private void OnSelectStepPrefix(object? sender, RoutedEventArgs e) => SetActiveStep(FlowStep.Prefix);

    private void OnSelectStepGame(object? sender, RoutedEventArgs e) => SetActiveStep(FlowStep.Game);

    private void OnSelectStepLaunch(object? sender, RoutedEventArgs e) => SetActiveStep(FlowStep.Launch);

    private void OnRefreshLibrary(object sender, RoutedEventArgs e) => _ = RefreshLibraryAsync();

    private void OnAddGame(object sender, RoutedEventArgs e) => _ = AddGameAsync();

    private void OnSearch(object sender, RoutedEventArgs e) => _ = SearchFlingAsync(refreshCatalog: false);

    private void OnRefreshCatalog(object sender, RoutedEventArgs e) => _ = SearchFlingAsync(refreshCatalog: true);

    private void OnDownloadStepClick(object? sender, RoutedEventArgs e) => _ = DownloadSelectedAsync();

    private void OnCatalogMatchChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncingMatches || _busy) return;
        if (Model.Selected is not { } game) return;
        if (CatalogMatchPicker.SelectedItem is not CatalogEntry chosen) return;
        var generation = Model.NextGeneration();
        _ = LoadReleasesForEntryAsync(game, chosen, generation);
    }

    private void OnCancelWait(object? sender, RoutedEventArgs e) => CancelGameWait();

    private void OnDismissWarnings(object? sender, RoutedEventArgs e) =>
        DiscoveryWarningsBanner.IsVisible = false;

    private void OnPrimaryAction(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        switch (_primaryActionKind)
        {
            case PrimaryActionKind.RunTrainer:
                _ = RunTrainerAsync();
                break;
            case PrimaryActionKind.Download:
                _ = DownloadSelectedAsync();
                break;
            default:
                _ = SearchFlingAsync(refreshCatalog: false);
                break;
        }
    }

    private void OnStartGame(object sender, RoutedEventArgs e)
    {
        if (Model.Selected is { } row) _ = StartGameAsync(row);
    }

    private void OnPreparePrefix(object sender, RoutedEventArgs e) => _ = PreparePrefixAsync();

    private void OnDownloadedSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncingDownloaded) return;
        if (DownloadedList.SelectedItem is TrainerDownload.DownloadedTrainer download)
        {
            _selectedRelease = download.Release;
            _downloadedTrainerDir = download.Dir;
            _syncingReleases = true;
            ReleaseList.SelectedItem = Model.Releases.FirstOrDefault(r =>
                r.DownloadUrl == download.Release.DownloadUrl);
            _syncingReleases = false;
            UpdateReleaseSelection();
        }
    }

    private void OnReleaseSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncingReleases || _busy) return;
        if (Model.Selected is not { } game) return;
        if (ReleaseList.SelectedItem is not Release release) return;
        _selectedRelease = release;
        var dir = TrainerDownload.TrainerDir(game.Key, release.DownloadUrl);
        _downloadedTrainerDir = TrainerDownload.TryReadRunnable(game.Key, dir, out _, out _, out _) ? dir : null;
        _syncingDownloaded = true;
        DownloadedList.SelectedItem = Model.Downloaded.FirstOrDefault(d =>
            d.Release.DownloadUrl == release.DownloadUrl);
        _syncingDownloaded = false;
        UpdateReleaseSelection();
    }

    private void OnOpenFlingPage(object sender, RoutedEventArgs e) => OpenFlingPage();

    async Task AddGameAsync()
    {
        if (_busy) return;
        try
        {
            var store = Library.Load();
            var dialog = new AddGameDialog(store);
            if (await dialog.ShowDialog<LibraryStore?>(this) is { } saved)
            {
                Library.Save(saved);
                await RefreshLibraryAsync();
            }
        }
        catch (Library.LibraryReadException e)
        {
            SetStatus(e.Message, attention: true);
        }
    }
}
