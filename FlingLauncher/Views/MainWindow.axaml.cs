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

/// <summary>Thin Avalonia adapter over <see cref="Workbench"/> (Core): renders workbench state into
/// the controls and forwards user actions to it. All orchestration — library discovery, search,
/// download, prefix preparation, live detection, dispatch gates — lives in the workbench module.</summary>
public partial class MainWindow : Window
{
    readonly HttpClient _http = TrainerDownload.CreateClient();
    readonly DispatcherTimer _runningTimer;
    bool _syncingRail;
    bool _syncingDownloaded;
    bool _syncingReleases;
    bool _syncingMatches;
    bool _refreshQueued;
    string _theme = "dark";

    public Workbench Model { get; }

    public MainWindow()
    {
        Model = new Workbench(
            _http,
            new ProcessHost(),
            req => ConfirmDialog.AskAsync(this, req.Title, req.Message, req.ConfirmLabel),
            postedStatus: (text, attention) => Dispatcher.UIThread.Post(() => ApplyPostedStatus(text, attention)));
        Model.Changed += PostRefreshUi;
        InitializeComponent();
        DataContext = Model;
        if (OperatingSystem.IsWindows())
        {
            ProtonPathLabel.IsVisible = false;
            PreparePrefixButton.IsVisible = false;
        }
        ApplyStaticLocalization();
        Localization.Current.LanguageChanged += OnLanguageChanged;
        ApplyTheme(UiTheme.Load(), save: false);
        Loaded += async (_, _) => await Model.RefreshLibraryAsync();
        KeyDown += OnKeyDown;
        GameRail.SelectionChanged += (_, _) => OnRailSelectionChanged();
        SearchBox.TextChanged += (_, _) => Model.SearchText = SearchBox.Text ?? "";
        _runningTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _runningTimer.Tick += (_, _) => _ = Model.ProbeTickAsync();
        _runningTimer.Start();
        RefreshUi();
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        Localization.Current.LanguageChanged -= OnLanguageChanged;
        _runningTimer.Stop();
        Model.Changed -= PostRefreshUi;
        Model.Dispose();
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
        PreparePrefixButton.Content = Localization.T(Model.Busy ? "prefix.preparing_button" : "prefix.prepare_button");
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
            Model.RefreshPrefixState();
            // Refresh rail item templates so hidden badges and hide tooltips update immediately.
            Model.SetShowHidden(Model.ShowHidden);
            RefreshUi();
        });
    }

    void OnRailSelectionChanged()
    {
        if (_syncingRail) return;
        if (GameRail.SelectedItem is GameRow row && Model.Selected?.Key != row.Key)
        {
            Model.Select(row, announceSelection: true);
            RefreshUi();
        }
    }

    // ---- Flow navigation ----

    void SetActiveStep(FlowStep step)
    {
        Model.Step = step;
        if (step == FlowStep.Prefix)
            Model.RefreshPrefixState();
        RefreshUi();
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
        var hasTrainer = Model.HasVerifiedTrainer();
        var prefix = Model.Prefix;
        var allReady = sel is not null && hasTrainer && prefix.Ready && Model.SelectedRunning;

        // Step 1: Trainer
        SetStepDot(StepTrainerDot, StepTrainerNum, StepTrainerCheck,
            ok: hasTrainer,
            attention: false,
            current: Model.Step == FlowStep.Trainer);
        StepTrainerSub.Text = sel is null
            ? Localization.T("step.trainer.sub.select_game")
            : hasTrainer
                ? (Model.SelectedRelease?.Label ?? Localization.T("step.trainer.sub.ready"))
                : Model.SelectedRelease is not null
                    ? Localization.T("step.trainer.sub.ready_to_download")
                    : Localization.T("step.trainer.sub.find_download");

        // Step 2: Prefix
        SetStepDot(StepPrefixDot, StepPrefixNum, StepPrefixCheck,
            ok: prefix.Ready,
            attention: sel is not null && !prefix.Ready,
            current: Model.Step == FlowStep.Prefix);
        StepPrefixSub.Text = sel is null ? Localization.T("step.prefix.sub.check") : prefix.Summary;

        // Step 3: Game
        SetStepDot(StepGameDot, StepGameNum, StepGameCheck,
            ok: Model.SelectedRunning,
            attention: false,
            current: Model.Step == FlowStep.Game || Model.WaitingForGame);
        StepGameSub.Text = sel is null
            ? Localization.T("step.game.sub.not_running")
            : Model.SelectedRunning
                ? Localization.T("step.game.sub.running")
                : Model.WaitingForGame
                    ? Localization.T("step.game.sub.waiting")
                    : Localization.T("step.game.sub.not_running");

        // Step 4: Run trainer
        SetStepDot(StepLaunchDot, StepLaunchNum, StepLaunchCheck,
            ok: allReady,
            attention: false,
            current: Model.Step == FlowStep.Launch);
        StepLaunchSub.Text = sel is null
            ? Localization.T("step.launch.sub.attach")
            : allReady
                ? Localization.T("step.launch.sub.ready")
                : !hasTrainer
                    ? Localization.T("step.launch.sub.download")
                    : prefix.NeedsFirstLaunch
                        ? Localization.T("step.launch.sub.launch_once")
                        : !prefix.Ready
                            ? Localization.T("step.launch.sub.prepare")
                            : Localization.T("step.launch.sub.start_first");

        // Step 1 inline download bar
        DownloadBar.IsVisible = sel is not null && Model.SelectedRelease is not null && !hasTrainer;
        DownloadBarLabel.Text = Model.SelectedRelease?.Label ?? "";
        DownloadStepButton.IsEnabled = !Model.Busy && Model.SelectedRelease is not null;

        // Step 2 controls
        PrefixNextStepButton.IsVisible = sel is not null && prefix.Ready;

        // Step 3 controls
        RunningBadge.IsVisible = Model.SelectedRunning;
        GameNextStepButton.IsVisible = sel is not null && Model.SelectedRunning && hasTrainer && prefix.Ready;
        GameStepDescription.Text = sel is null
            ? Localization.T("game.desc.select")
            : Model.SelectedRunning
                ? Localization.F("game.desc.running", ("game", sel.Name))
                : Model.WaitingForGame
                    ? Localization.F("game.desc.waiting", ("game", sel.Name))
                    : prefix.NeedsFirstLaunch
                        ? Localization.F("game.desc.first_launch", ("game", sel.Name))
                        : Localization.F(OperatingSystem.IsWindows() ? "game.desc.start_windows" : "game.desc.start", ("game", sel.Name));

        // Step 4 readiness checklist
        LaunchCheckTrainer.Text = hasTrainer
            ? Localization.F("launch.check.trainer_ready", ("label", Model.SelectedRelease?.Label))
            : Model.SelectedRelease is not null
                ? Localization.F("launch.check.trainer_not_downloaded", ("label", Model.SelectedRelease.Label))
                : Localization.T("launch.check.trainer_none");
        LaunchCheckTrainer.Classes.Set("ok", hasTrainer);
        LaunchCheckTrainer.Classes.Set("muted", !hasTrainer);
        LaunchFixTrainer.IsVisible = sel is not null && !hasTrainer;

        LaunchCheckPrefix.Text = prefix.Ready
            ? Localization.T(OperatingSystem.IsWindows() ? "launch.check.prefix_ready_windows" : "launch.check.prefix_ready")
            : Localization.F("launch.check.prefix_not_ready", ("summary", prefix.Summary));
        LaunchCheckPrefix.Classes.Set("ok", prefix.Ready);
        LaunchCheckPrefix.Classes.Set("attention", sel is not null && !prefix.Ready);
        LaunchCheckPrefix.Classes.Set("muted", sel is null);
        LaunchFixPrefix.IsVisible = sel is not null && !prefix.Ready;

        LaunchCheckGame.Text = Model.SelectedRunning
            ? Localization.F(OperatingSystem.IsWindows() ? "launch.check.game_running_windows" : "launch.check.game_running", ("game", sel?.Name ?? Localization.T("step.game.title")))
            : Model.WaitingForGame
                ? Localization.F("launch.check.game_waiting", ("game", sel?.Name ?? Localization.T("step.game.title")))
                : Localization.T(OperatingSystem.IsWindows() ? "launch.check.game_not_running_windows" : "launch.check.game_not_running");
        LaunchCheckGame.Classes.Set("ok", Model.SelectedRunning);
        LaunchCheckGame.Classes.Set("muted", !Model.SelectedRunning);
        LaunchFixGame.IsVisible = sel is not null && !Model.SelectedRunning;

        // Contextual single primary button per panel
        SearchButton.Classes.Set("primary", sel is not null && !hasTrainer && Model.SelectedRelease is null);
        PreparePrefixButton.Classes.Set("primary", sel is not null && !prefix.Ready && prefix.CanPrepare && !Model.SelectedRunning);
        StartButton.Classes.Set("primary", sel is not null && !Model.SelectedRunning && ((hasTrainer && prefix.Ready) || prefix.NeedsFirstLaunch));
        PrimaryActionButton.Classes.Set("primary", allReady || (sel is not null && Model.SelectedRelease is not null && !hasTrainer));
    }

    void UpdateSectionHints()
    {
        ReleasesEmpty.IsVisible = Model.Releases.Count == 0;
        ReleasesCountBadge.IsVisible = Model.Releases.Count > 0;
        ReleasesCountText.Text = Model.Releases.Count.ToString();
        DownloadedEmpty.IsVisible = Model.Downloaded.Count == 0;
        DeleteAllDownloadedButton.IsVisible = Model.Downloaded.Count > 0;
        DeleteAllDownloadedButton.IsEnabled = !Model.Busy && Model.Downloaded.Count > 0;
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

    // ---- Rendering sync: the only place controls are written from workbench state ----

    void ApplyPostedStatus(string text, bool attention) => Model.ApplyPostedStatus(text, attention);

    void PostRefreshUi()
    {
        if (_refreshQueued) return;
        _refreshQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _refreshQueued = false;
            RefreshUi();
        });
    }

    void RefreshUi()
    {
        var wb = Model;
        var sel = wb.Selected;

        UpdateRailHeader();
        _syncingRail = true;
        GameRail.SelectedItem = sel;
        _syncingRail = false;
        if (ShowHiddenToggle.IsChecked != wb.ShowHidden)
            ShowHiddenToggle.IsChecked = wb.ShowHidden;

        if (wb.Warnings.Count == 0 || wb.WarningsDismissed)
        {
            DiscoveryWarningsBanner.IsVisible = false;
            DiscoveryWarningsText.Text = "";
        }
        else
        {
            DiscoveryWarningsText.Text = string.Join("\n", wb.Warnings.Take(6))
                + (wb.Warnings.Count > 6 ? "\n" + Localization.F("warnings.more", ("count", wb.Warnings.Count - 6)) : "");
            DiscoveryWarningsBanner.IsVisible = true;
        }

        GameHeading.Text = sel?.Name ?? Localization.T("header.library");
        GameKindBadge.IsVisible = sel is not null;
        GameKindText.Text = sel?.Kind ?? "";
        GameSubheading.Text = sel is null
            ? Localization.T("header.empty_subtitle")
            : Localization.F(sel.Hidden ? "header.entry_subtitle_hidden" : "header.entry_subtitle", ("kind", sel.Kind));
        SearchBox.PlaceholderText = sel is null
            ? Localization.T("trainer.search.placeholder_empty")
            : Localization.F("trainer.search.placeholder_game", ("game", sel.Name));
        if (SearchBox.Text != wb.SearchText)
            SearchBox.Text = wb.SearchText;

        _syncingMatches = true;
        CatalogMatchPicker.SelectedItem = wb.CatalogMatches.ElementAtOrDefault(wb.SelectedMatchIndex);
        _syncingMatches = false;
        CatalogMatchRow.IsVisible = wb.CatalogMatches.Count > 1;

        _syncingReleases = true;
        ReleaseList.SelectedItem = wb.SelectedRelease;
        _syncingReleases = false;
        _syncingDownloaded = true;
        DownloadedList.SelectedItem = wb.Downloaded.FirstOrDefault(d => d.Dir == wb.DownloadedTrainerDir);
        _syncingDownloaded = false;

        StepTrainerPanel.IsVisible = wb.Step == FlowStep.Trainer;
        PrefixDetails.IsVisible = wb.Step == FlowStep.Prefix;
        StepGamePanel.IsVisible = wb.Step == FlowStep.Game;
        StepLaunchPanel.IsVisible = wb.Step == FlowStep.Launch;
        StepTrainerButton.Classes.Set("active", wb.Step == FlowStep.Trainer);
        StepPrefixButton.Classes.Set("active", wb.Step == FlowStep.Prefix);
        StepGameButton.Classes.Set("active", wb.Step == FlowStep.Game);
        StepLaunchButton.Classes.Set("active", wb.Step == FlowStep.Launch);

        var prefix = wb.Prefix;
        PrefixPath.Text = prefix.PrefixPath;
        ProtonPath.Text = prefix.ProtonPath;
        SetIndicator(DotNetPill, DotNetIndicator, prefix.DotNetLabel, prefix.DotNetOk, prefix.DotNetWarn);
        SetIndicator(VcPill, VcIndicator, prefix.VcLabel, prefix.VcOk, prefix.VcWarn);
        if (prefix.BadgeLabel is null)
        {
            PrefixReadinessBadge.IsVisible = false;
        }
        else
        {
            PrefixReadinessBadge.IsVisible = true;
            PrefixReadinessText.Text = prefix.BadgeLabel;
            PrefixReadinessBadge.Classes.Set("ok", prefix.BadgeOk);
            PrefixReadinessBadge.Classes.Set("attention", prefix.BadgeWarn);
            PrefixReadinessText.Classes.Set("ok", prefix.BadgeOk);
            PrefixReadinessText.Classes.Set("attention", prefix.BadgeWarn);
            PrefixReadinessText.Classes.Set("muted", !prefix.BadgeOk && !prefix.BadgeWarn);
        }
        PrefixDiag.Text = prefix.DiagText;

        WorkProgress.IsVisible = wb.Working;
        CancelWaitButton.IsVisible = wb.WaitingForGame;

        UpdateFlowUi();
        UpdateSectionHints();
        UpdateReleaseSelection();
        UpdateActionButtons();
        SetFooter(wb.StatusLine, wb.StatusAttention);
    }

    void UpdateReleaseSelection()
    {
        var sel = Model.Selected;
        SignatureLine.Text = sel is null
            ? Localization.T("launch.signature.empty")
            : Model.SelectedRelease is { } release
                ? $"{sel.Name} — {release.Label}"
                : Localization.F("launch.signature.none", ("game", sel.Name));
        var action = Model.PrimaryAction();
        PrimaryActionButton.IsVisible = sel is not null && Model.SelectedRelease is not null;
        PrimaryActionButton.Content = action switch
        {
            PrimaryActionKind.RunTrainer => Localization.T("launch.action.run"),
            PrimaryActionKind.Download => Localization.T("launch.action.download"),
            _ => Localization.T("launch.action.search"),
        };
    }

    void UpdateActionButtons()
    {
        var sel = Model.Selected;
        var prefix = Model.Prefix;
        StartButton.IsEnabled = sel is not null && !Model.Busy && !Model.SelectedRunning;
        StartButton.Content = Model.SelectedRunning
            ? Localization.T("game.start.running")
            : sel?.Id switch
            {
                GameId.Steam => Localization.T("game.start.steam"),
                GameId.Faugus => Localization.T("game.start.faugus"),
                GameId.Local => Localization.T("game.start.local"),
                _ => Localization.T("game.start.local"),
            };
        PreparePrefixButton.IsEnabled = sel is not null && !Model.Busy && !Model.SelectedRunning && !prefix.Ready;
        ToolTip.SetTip(PreparePrefixButton,
            Model.SelectedRunning
                ? Localization.T("prefix.tooltip.close_game")
                : prefix.Ready
                    ? Localization.T("prefix.tooltip.already_ready")
                    : null);
        PreparePrefixButton.Content = Localization.T(Model.Busy ? "prefix.preparing_button" : "prefix.prepare_button");
        SecondaryActionButton.IsEnabled = sel is not null;
        PrimaryActionButton.IsEnabled = !Model.Busy && sel is not null;
        SearchBox.IsEnabled = sel is not null && !Model.Busy;
        SearchButton.IsEnabled = sel is not null && !Model.Busy;
        RefreshCatalogButton.IsEnabled = sel is not null && !Model.Busy;
        DeleteAllDownloadedButton.IsEnabled = !Model.Busy && Model.Downloaded.Count > 0;
        RefreshLibraryButton.IsEnabled = !Model.Busy;
        AddGameButton.IsEnabled = !Model.Busy;
    }

    void UpdateRailHeader()
    {
        var hiddenCount = Model.Rows.Count(r => r.Hidden);
        ShowHiddenToggle.Content = hiddenCount > 0
            ? Localization.F("rail.show_hidden_count", ("count", hiddenCount))
            : Localization.T("rail.show_hidden");
        RailCountText.Text = Model.RailRows.Count.ToString();
    }

    void SetFooter(string text, bool attention = false)
    {
        FooterStatus.Text = text;
        FooterStatus.Classes.Set("attention", attention);
        var key = attention ? "ThemeAttentionBrush" : "ThemeMutedBrush";
        if (Application.Current is { } app && app.TryFindResource(key, ActualThemeVariant, out var res) && res is IBrush brush)
            FooterDot.Background = brush;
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
        Model.SetShowHidden(ShowHiddenToggle.IsChecked == true);
        RefreshUi();
    }

    void OnHideRowClick(object? sender, RoutedEventArgs e)
    {
        if (Model.Busy) return;
        if (sender is Button { DataContext: GameRow row })
        {
            Model.SetHidden(row, !row.Hidden);
            RefreshUi();
        }
    }

    private void OnDeleteDownloadedClick(object? sender, RoutedEventArgs e)
    {
        if (Model.Busy) return;
        if (sender is Button { DataContext: TrainerDownload.DownloadedTrainer download })
            _ = Model.DeleteDownloadedAsync(download);
    }

    private void OnDeleteAllDownloaded(object? sender, RoutedEventArgs e)
    {
        if (Model.Busy) return;
        _ = Model.DeleteAllDownloadedAsync();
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
            _ = Model.SearchAsync(refreshCatalog: false);
            e.Handled = true;
        }
        else if (e.Key == Avalonia.Input.Key.Escape && SearchBox.IsFocused && !string.IsNullOrEmpty(SearchBox.Text))
        {
            Model.ClearSearch();
            e.Handled = true;
        }
        else if (e.Key == Avalonia.Input.Key.Escape)
        {
            // Escape cancels the pending selection, keeping every cached choice available.
            Model.ClearSelection();
            e.Handled = true;
        }
    }

    private void OnSelectStepTrainer(object? sender, RoutedEventArgs e) => SetActiveStep(FlowStep.Trainer);

    private void OnSelectStepPrefix(object? sender, RoutedEventArgs e) => SetActiveStep(FlowStep.Prefix);

    private void OnSelectStepGame(object? sender, RoutedEventArgs e) => SetActiveStep(FlowStep.Game);

    private void OnSelectStepLaunch(object? sender, RoutedEventArgs e) => SetActiveStep(FlowStep.Launch);

    private void OnRefreshLibrary(object sender, RoutedEventArgs e) => _ = Model.RefreshLibraryAsync();

    private void OnAddGame(object sender, RoutedEventArgs e) => _ = AddGameAsync();

    private void OnSearch(object sender, RoutedEventArgs e) => _ = Model.SearchAsync(refreshCatalog: false);

    private void OnRefreshCatalog(object sender, RoutedEventArgs e) => _ = Model.SearchAsync(refreshCatalog: true);

    private void OnDownloadStepClick(object? sender, RoutedEventArgs e) => _ = Model.DownloadAsync();

    private void OnCatalogMatchChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncingMatches || Model.Busy) return;
        if (CatalogMatchPicker.SelectedItem is CatalogEntry chosen)
        {
            var idx = Model.CatalogMatches.IndexOf(chosen);
            if (idx >= 0) Model.SelectCatalogMatch(idx);
        }
    }

    private void OnCancelWait(object? sender, RoutedEventArgs e) => Model.CancelGameWait();

    private void OnDismissWarnings(object? sender, RoutedEventArgs e) => Model.DismissWarnings();

    private void OnPrimaryAction(object sender, RoutedEventArgs e) => _ = Model.PrimaryLaunchAsync();

    private void OnStartGame(object sender, RoutedEventArgs e) => _ = Model.StartGameAsync();

    private void OnPreparePrefix(object sender, RoutedEventArgs e) => _ = Model.PreparePrefixAsync();

    private void OnDownloadedSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncingDownloaded) return;
        if (DownloadedList.SelectedItem is TrainerDownload.DownloadedTrainer download)
            Model.SelectDownloaded(download);
    }

    private void OnReleaseSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncingReleases || Model.Busy) return;
        if (ReleaseList.SelectedItem is Release release)
            Model.SelectRelease(release);
    }

    private void OnOpenFlingPage(object sender, RoutedEventArgs e) => Model.OpenFlingPage();

    async Task AddGameAsync()
    {
        if (Model.Busy) return;
        if (!Model.ReloadStore()) return;
        AddLocalGameRequest? initial = null;
        string? error = null;
        while (true)
        {
            var dialog = new AddGameDialog(Model.Profiles, initial, error);
            var request = await dialog.ShowDialog<AddLocalGameRequest?>(this);
            if (request is null) return;
            var result = await Model.AddLocalGameAsync(request);
            if (result.Ok) return;
            initial = request;
            error = result.Error;
        }
    }
}
