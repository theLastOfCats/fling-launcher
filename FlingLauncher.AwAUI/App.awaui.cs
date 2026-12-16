using System.ComponentModel;
using System.Diagnostics;
using AwAUI.Platform;
using AwAUI.Themes.Fluent;
using AwAUI.UI;
using FlingLauncher.Linux;
using FlingLauncher.Services;
using FlingLauncher.Windows;
using IOPath = System.IO.Path;

namespace FlingLauncher.AwAUI;

public partial class App
{
    readonly HttpClient _http = TrainerDownload.CreateClient();
    readonly ProcessHost _processHost = new();
    readonly bool _demoMode;

    // UI reactive state
    readonly State<bool> _dark;
    readonly State<string> _langBadge = new(Localization.Current.ShortBadge);
    readonly State<int> _langTick = new(0);
    readonly State<FlowStep> _step;
    readonly State<bool> _busy = new(false);
    readonly State<bool> _working = new(false);

    // Library & rail
    readonly State<List<GameEntry>> _allGames = new([]);
    readonly State<bool> _showHidden = new(false);
    readonly State<GameEntry?> _selected = new((GameEntry?)null);
    readonly State<List<string>> _warnings = new([]);
    readonly State<bool> _warningsDismissed = new(false);

    // Step 1: Trainer search, releases, downloaded
    readonly State<string> _searchQuery = new("");
    readonly State<List<CatalogEntry>> _catalogMatches = new([]);
    readonly State<int> _selectedMatchIndex = new(0);
    readonly State<List<Release>> _releases = new([]);
    readonly State<Release?> _selectedRelease = new((Release?)null);
    readonly State<List<TrainerDownload.DownloadedTrainer>> _downloaded = new([]);
    readonly State<string?> _downloadedTrainerDir = new((string?)null);

    // Step 2 & 3: Prefix & running status
    readonly State<PrefixViewState> _prefix = new(PrefixViewState.Empty);
    readonly State<bool> _selectedRunning = new(false);
    readonly State<bool> _waitingForGame = new(false);

    // Footer status
    readonly State<string> _status = new(Localization.T("status.select_game"));
    readonly State<bool> _statusAttention = new(false);

    // Modals
    readonly State<ConfirmPrompt?> _confirm = new((ConfirmPrompt?)null);
    readonly State<bool> _addGameOpen = new(false);
    readonly State<string> _agExe = new("");
    readonly State<string> _agName = new("");
    readonly State<string> _agRunningExe = new("");
    readonly State<bool> _agAdvancedOpen = new(false);
    readonly State<int> _agProfileIndex = new(0); // 0 = New profile, 1..N = existing _store.Profiles
    readonly State<string> _agProfileLabel = new("");
    readonly State<bool> _agOwnedMode = new(true);
    readonly State<string> _agPrefixRoot = new("");
    readonly State<string> _agProtonDir = new("");
    readonly State<List<(string Name, string Path)>> _agInstalledProtons = new([]);
    readonly State<string> _agError = new("");

    // Non-reactive caches & timers
    LibraryStore _store = new();
    SteamScan? _steamScan;
    IReadOnlyList<SteamGame>? _steamGames;
    FaugusScan? _faugusScan;
    IReadOnlyList<CatalogEntry>? _catalog;
    bool _catalogLoading;
    bool _libraryLoadFailed;
    bool _probingRunning;
    int _requestGeneration;
    CancellationTokenSource? _waitCts;
    Timer? _runningTimer;
    bool _disposed;

    public App() : this(initialDark: UiTheme.Load() != "light", seedDemo: false, initialStep: FlowStep.Trainer, initialModal: null)
    {
    }

    public App(bool initialDark, bool seedDemo, FlowStep initialStep, string? initialModal = null)
    {
        _demoMode = seedDemo;
        _dark = new State<bool>(initialDark);
        _step = new State<FlowStep>(initialStep);
        _processHost.Exited += OnChildExited;

        if (seedDemo)
        {
            LoadDemoData(initialStep, initialModal);
        }
    }

    protected override void OnMount()
    {
        base.OnMount();
        if (Root is { } root)
            FluentTheme.SetVariant(root, _dark.Value ? FluentThemeVariant.Dark : FluentThemeVariant.Light);

        if (!_demoMode)
        {
            _ = RefreshLibraryAsync();
            _runningTimer = new Timer(_ =>
            {
                if (_disposed || _busy.Value || _probingRunning) return;
                if (_selected.Value is { } row)
                    _ = ProbeRunningStateAsync(row, allowAutoAdvance: true);
            }, null, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3));
        }
    }

    protected override void OnUnmount()
    {
        _disposed = true;
        _runningTimer?.Dispose();
        _runningTimer = null;
        CancelGameWait();
        _processHost.Exited -= OnChildExited;
        _http.Dispose();
        base.OnUnmount();
    }

    void OnChildExited(ProcessHost.RunningChild child, int code)
    {
        if (child.Role != "Trainer") return;
        var tail = _processHost.Tail(child, 5);
        RunOnUi(() => SetStatus(
            code == 0 || tail.Length == 0
                ? F("status.trainer_exited", ("code", code))
                : F("status.trainer_exited_tail", ("code", code), ("tail", tail)),
            attention: code != 0));
    }

    void RunOnUi(Action action)
    {
        if (_disposed) return;
        if (Root?.Host?.Dispatcher is { } dispatcher)
            dispatcher.Post(action);
        else
            action();
    }

    // ---- Localization & Styling helpers ----

    string T(string key)
    {
        _ = _langTick.Value;
        return Localization.T(key);
    }

    string F(string key, params (string Name, object? Value)[] args)
    {
        _ = _langTick.Value;
        return Localization.F(key, args);
    }

    string RootClass() => _dark.Value ? "app theme-dark" : "app theme-light";

    List<GameEntry> VisibleGames()
    {
        var all = _allGames.Value;
        if (_showHidden.Value) return all;
        return all.Where(g => !g.Hidden).ToList();
    }

    int HiddenCount() => _allGames.Value.Count(g => g.Hidden);

    bool HasVerifiedTrainer()
    {
        if (_demoMode)
            return _downloadedTrainerDir.Value is not null && _selectedRelease.Value is not null;
        return _selected.Value is { } sel
            && _downloadedTrainerDir.Value is { } dir
            && TrainerDownload.TryReadRunnable(sel.Key, dir, out _, out _, out _);
    }

    bool IsAllReady() =>
        _selected.Value is not null
        && HasVerifiedTrainer()
        && _prefix.Value.Ready
        && _selectedRunning.Value;

    FlowStep RecommendedStep()
    {
        if (_selected.Value is null) return FlowStep.Trainer;
        if (!HasVerifiedTrainer()) return FlowStep.Trainer;
        if (_prefix.Value.NeedsFirstLaunch) return FlowStep.Game;
        if (!_prefix.Value.Ready && _prefix.Value.CanPrepare) return FlowStep.Prefix;
        if (!_selectedRunning.Value) return FlowStep.Game;
        return FlowStep.Launch;
    }

    string RailItemClass(GameEntry g) =>
        _selected.Value?.Key == g.Key ? "rail-item is-selected" : "rail-item";

    string StepTabClass(FlowStep step) =>
        _step.Value == step ? "step-tab is-active" : "step-tab";

    static string StepDotClass(bool ok, bool warn, bool current) =>
        ok ? "step-dot dot-ok" : warn ? "step-dot dot-warn" : current ? "step-dot dot-cur" : "step-dot";

    string ReleaseRowClass(Release rel) =>
        _selectedRelease.Value?.DownloadUrl == rel.DownloadUrl ? "list-row is-selected" : "list-row";

    string DownloadedRowClass(TrainerDownload.DownloadedTrainer dl) =>
        _downloadedTrainerDir.Value == dl.Dir ? "list-row is-selected" : "list-row";

    string StartButtonLabel()
    {
        if (_selectedRunning.Value) return T("game.start.running");
        return _selected.Value?.Id switch
        {
            GameId.Steam => T("game.start.steam"),
            GameId.Faugus => T("game.start.faugus"),
            _ => T("game.start.local"),
        };
    }

    string TrainerStepSub()
    {
        if (_selected.Value is null) return T("step.trainer.sub.select_game");
        if (HasVerifiedTrainer()) return _selectedRelease.Value?.Label ?? T("step.trainer.sub.ready");
        if (_selectedRelease.Value is not null) return T("step.trainer.sub.ready_to_download");
        return T("step.trainer.sub.find_download");
    }

    string GameStepSub()
    {
        if (_selected.Value is null) return T("step.game.sub.not_running");
        if (_selectedRunning.Value) return T("step.game.sub.running");
        if (_waitingForGame.Value) return T("step.game.sub.waiting");
        return T("step.game.sub.not_running");
    }

    string LaunchStepSub()
    {
        if (_selected.Value is null) return T("step.launch.sub.attach");
        if (IsAllReady()) return T("step.launch.sub.ready");
        if (!HasVerifiedTrainer()) return T("step.launch.sub.download");
        if (_prefix.Value.NeedsFirstLaunch) return T("step.launch.sub.launch_once");
        if (!_prefix.Value.Ready) return T("step.launch.sub.prepare");
        return T("step.launch.sub.start_first");
    }

    string GameStepDescription()
    {
        if (_selected.Value is not { } sel) return T("game.desc.select");
        if (_selectedRunning.Value) return F("game.desc.running", ("game", sel.Name));
        if (_waitingForGame.Value) return F("game.desc.waiting", ("game", sel.Name));
        if (_prefix.Value.NeedsFirstLaunch) return F("game.desc.first_launch", ("game", sel.Name));
        return F(OperatingSystem.IsWindows() ? "game.desc.start_windows" : "game.desc.start", ("game", sel.Name));
    }

    void SetStatus(string text, bool attention = false)
    {
        _status.Value = text;
        _statusAttention.Value = attention;
    }

    void RefreshWorking() =>
        _working.Value = _busy.Value || _catalogLoading || _waitingForGame.Value;

    // ---- Topbar actions & keyboard shortcuts ----

    void ToggleTheme()
    {
        _dark.Value = !_dark.Value;
        var theme = _dark.Value ? "dark" : "light";
        if (Root is { } root)
            FluentTheme.SetVariant(root, _dark.Value ? FluentThemeVariant.Dark : FluentThemeVariant.Light);
        if (!_demoMode) UiTheme.Save(theme);
    }

    void ToggleLanguage()
    {
        Localization.Current.CycleLanguage(save: !_demoMode);
        _langBadge.Value = Localization.Current.ShortBadge;
        _langTick.Value++;
        if (_selected.Value is { } sel && !_demoMode)
            _prefix.Value = BuildPrefixState(sel);
    }

    void OnRootKeyDown(KeyEvent e)
    {
        if (e.Key is "Escape")
        {
            if (_confirm.Value is not null)
            {
                ResolveConfirm(false);
                e.PreventDefault();
                return;
            }
            if (_addGameOpen.Value)
            {
                CloseAddGameModal();
                e.PreventDefault();
                return;
            }
            if (!string.IsNullOrEmpty(_searchQuery.Value))
            {
                _searchQuery.Value = "";
                e.PreventDefault();
                return;
            }
            _selectedRelease.Value = null;
            _downloadedTrainerDir.Value = null;
            e.PreventDefault();
        }
        else if ((e.Modifiers & KeyModifiers.Control) != 0 && (e.Key is "f" or "F"))
        {
            if (_confirm.Value is null && !_addGameOpen.Value)
            {
                _step.Value = FlowStep.Trainer;
                e.PreventDefault();
            }
        }
    }

    // ---- Library Discovery & Hide/Unhide ----

    void OnRefreshLibraryClick() => _ = RefreshLibraryAsync();

    async Task RefreshLibraryAsync()
    {
        if (_busy.Value || _demoMode) return;
        SetStatus(T("status.reading_library"));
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
        catch (Library.LibraryReadException ex)
        {
            _libraryLoadFailed = true;
            _store = new LibraryStore();
            libraryError = ex.Message;
        }

        _faugusScan = await faugusTask;
        var scan = await steamTask;
        _steamScan = scan;
        _steamGames = scan.Games;

        RunOnUi(() =>
        {
            RebuildLibraryRows(selectRecommended: true);
            var warnList = new List<string>();
            if (_steamScan?.Warnings is { Count: > 0 } sw) warnList.AddRange(sw);
            if (_faugusScan?.Warnings is { Count: > 0 } fw) warnList.AddRange(fw);
            _warnings.Value = warnList;
            if (warnList.Count > 0) _warningsDismissed.Value = false;

            if (libraryError is not null)
                SetStatus(libraryError, attention: true);
            else
                SetStatus(F("status.games_loaded", ("count", VisibleGames().Count)));
        });
    }

    void RebuildLibraryRows(bool selectRecommended)
    {
        var hidden = (_store.HiddenGameKeys ?? []).ToHashSet(StringComparer.Ordinal);
        var rows = new List<GameEntry>();
        foreach (var game in _store.LocalGames.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ThenBy(g => g.Id))
        {
            var id = new GameId.Local(game.Id);
            rows.Add(new GameEntry(id, game.Name, "Local", hidden.Contains(id.DiskKey)));
        }
        if (_faugusScan is not null)
        {
            foreach (var row in _faugusScan.Rows.Where(r => r.Importable)
                         .OrderBy(r => r.Title, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.GameId))
            {
                var id = new GameId.Faugus(row.GameId!, row.Title!, row.Path!, row.Prefix ?? "", row.DisableUmu);
                rows.Add(new GameEntry(id, row.Title!, "Faugus", hidden.Contains(id.DiskKey)));
            }
        }
        if (_steamGames is not null)
        {
            foreach (var game in _steamGames.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ThenBy(g => g.AppId))
            {
                var id = new GameId.Steam(game.AppId);
                rows.Add(new GameEntry(id, game.Name, "Steam", hidden.Contains(id.DiskKey)));
            }
        }
        _allGames.Value = rows;

        var visible = VisibleGames();
        var prevKey = _selected.Value?.Key;
        var next = (prevKey is null ? null : visible.FirstOrDefault(r => r.Key == prevKey))
            ?? visible.FirstOrDefault();
        ApplySelectedGame(next, selectRecommended);
    }

    void ToggleShowHidden()
    {
        _showHidden.Value = !_showHidden.Value;
        var visible = VisibleGames();
        var prevKey = _selected.Value?.Key;
        var next = (prevKey is null ? null : visible.FirstOrDefault(r => r.Key == prevKey))
            ?? visible.FirstOrDefault();
        ApplySelectedGame(next, selectRecommended: true);
    }

    void ToggleHideRow(GameEntry row, PointerEvent e)
    {
        e.StopPropagation();
        if (_busy.Value || _demoMode) return;
        if (_libraryLoadFailed)
        {
            SetStatus(T("status.malformed_library_hidden"), attention: true);
            return;
        }
        var hide = !row.Hidden;
        var keys = (_store.HiddenGameKeys ?? []).ToList();
        if (hide)
        {
            if (!keys.Contains(row.Key)) keys.Add(row.Key);
        }
        else
        {
            keys.Remove(row.Key);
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
            SetStatus(F("status.save_hidden_failed", ("error", ex.Message)), attention: true);
            return;
        }
        RebuildLibraryRows(selectRecommended: true);
        SetStatus(hide
            ? F("status.game_hidden", ("game", row.Name))
            : F("status.game_unhidden", ("game", row.Name)));
    }

    void SelectGame(GameEntry row)
    {
        if (_selected.Value?.Key == row.Key) return;
        ApplySelectedGame(row, selectRecommended: true);
        SetStatus(F("status.selected_game", ("game", row.Name)));
    }

    void ApplySelectedGame(GameEntry? row, bool selectRecommended)
    {
        CancelGameWait();
        _requestGeneration++;
        _selected.Value = row;
        _searchQuery.Value = "";
        _catalogMatches.Value = [];
        _selectedMatchIndex.Value = 0;
        _releases.Value = [];
        _selectedRelease.Value = null;
        _downloadedTrainerDir.Value = null;
        _selectedRunning.Value = false;

        if (row is not null && !_demoMode)
        {
            var downloads = TrainerDownload.ListDownloaded(row.Key).ToList();
            _downloaded.Value = downloads;
            if (downloads.Count > 0)
            {
                _selectedRelease.Value = downloads[0].Release;
                _downloadedTrainerDir.Value = downloads[0].Dir;
            }
            _prefix.Value = BuildPrefixState(row);
        }
        else if (row is null)
        {
            _downloaded.Value = [];
            _prefix.Value = PrefixViewState.Empty;
        }

        if (selectRecommended)
            _step.Value = RecommendedStep();

        if (row is not null && !_demoMode)
            _ = ProbeRunningStateAsync(row, allowAutoAdvance: selectRecommended);
    }

    // ---- Step 1: Search, Releases, Download, Delete ----

    void OnSearchClick() => _ = SearchFlingAsync(refreshCatalog: false);
    void OnRefreshCatalogClick() => _ = SearchFlingAsync(refreshCatalog: true);

    async Task SearchFlingAsync(bool refreshCatalog)
    {
        if (_busy.Value || _demoMode) return;
        if (_selected.Value is not { } game)
        {
            SetStatus(T("status.select_game_first"), attention: true);
            return;
        }
        var query = string.IsNullOrWhiteSpace(_searchQuery.Value) ? game.Name : _searchQuery.Value.Trim();
        try
        {
            if (_catalog is null || refreshCatalog)
            {
                if (_catalogLoading) return;
                _catalogLoading = true;
                RefreshWorking();
                try
                {
                    SetStatus(T(refreshCatalog ? "status.catalog_refreshing" : "status.catalog_loading"));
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
                    RunOnUi(RefreshWorking);
                }
            }

            var matches = FlingCatalog.Search(_catalog!, query).ToList();
            if (matches.Count == 0)
            {
                RunOnUi(() =>
                {
                    _catalogMatches.Value = [];
                    _selectedMatchIndex.Value = 0;
                    _releases.Value = [];
                    SetStatus(F("status.no_matches", ("query", query)));
                });
                return;
            }

            var gen = ++_requestGeneration;
            RunOnUi(() =>
            {
                _catalogMatches.Value = matches;
                _selectedMatchIndex.Value = 0;
            });
            await LoadReleasesForEntryAsync(game, matches[0], gen);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException
            or FlingCatalog.CatalogFormatException or TrainerDownload.DownloadException or InvalidOperationException)
        {
            RunOnUi(() => SetStatus(F("status.open_fling_manual", ("error", e.Message)), attention: true));
        }
    }

    void SelectCatalogMatch(int idx)
    {
        if (_busy.Value || _demoMode) return;
        var matches = _catalogMatches.Value;
        if (idx < 0 || idx >= matches.Count || idx == _selectedMatchIndex.Value) return;
        if (_selected.Value is not { } game) return;
        _selectedMatchIndex.Value = idx;
        var gen = ++_requestGeneration;
        _ = LoadReleasesForEntryAsync(game, matches[idx], gen);
    }

    async Task LoadReleasesForEntryAsync(GameEntry game, CatalogEntry chosen, int generation)
    {
        _working.Value = true;
        try
        {
            RunOnUi(() => SetStatus(F("status.fetching_releases", ("title", chosen.Title))));
            var body = await Task.Run(async () =>
            {
                var url = new Uri($"https://flingtrainer.com/wp-json/get_trainer_file_list/{chosen.Slug}");
                return await TrainerDownload.FetchTextBoundedAsync(
                    _http, url, TrainerDownload.MaxFileListBytes, TrainerDownload.IsSameFlingOrigin).ConfigureAwait(false);
            });
            var releases = TrainerDownload.BuildReleases(TrainerDownload.ParseFileList(body), chosen.PageUrl).ToList();
            RunOnUi(() =>
            {
                if (_selected.Value?.Key != game.Key || generation != _requestGeneration) return;
                _releases.Value = releases;
                var first = releases.FirstOrDefault();
                _selectedRelease.Value = first;
                if (first is not null)
                {
                    var dir = TrainerDownload.TrainerDir(game.Key, first.DownloadUrl);
                    _downloadedTrainerDir.Value = TrainerDownload.TryReadRunnable(game.Key, dir, out _, out _, out _)
                        ? dir : null;
                }
                else
                {
                    _downloadedTrainerDir.Value = null;
                }
                SetStatus(releases.Count == 0
                    ? F("status.no_standalone_zip_for", ("title", chosen.Title))
                    : F("status.releases_found", ("count", releases.Count), ("title", chosen.Title), ("latest", first?.Label)));
            });
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException
            or TrainerDownload.DownloadException or InvalidOperationException)
        {
            RunOnUi(() => SetStatus(F("status.open_fling_manual", ("error", e.Message)), attention: true));
        }
        finally
        {
            RunOnUi(RefreshWorking);
        }
    }

    void SelectRelease(Release release)
    {
        if (_busy.Value) return;
        if (_selected.Value is not { } game) return;
        _selectedRelease.Value = release;
        if (_demoMode)
        {
            var match = _downloaded.Value.FirstOrDefault(d => d.Release.DownloadUrl == release.DownloadUrl);
            _downloadedTrainerDir.Value = match?.Dir;
            return;
        }
        var dir = TrainerDownload.TrainerDir(game.Key, release.DownloadUrl);
        _downloadedTrainerDir.Value = TrainerDownload.TryReadRunnable(game.Key, dir, out _, out _, out _) ? dir : null;
    }

    void SelectDownloaded(TrainerDownload.DownloadedTrainer download)
    {
        if (_busy.Value) return;
        _selectedRelease.Value = download.Release;
        _downloadedTrainerDir.Value = download.Dir;
    }

    void OnDownloadClick() => _ = DownloadSelectedAsync();

    async Task DownloadSelectedAsync()
    {
        if (_busy.Value || _demoMode) return;
        if (_selected.Value is not { } game || _selectedRelease.Value is not { } release)
        {
            SetStatus(T("status.search_select_first"), attention: true);
            return;
        }
        var existingDir = TrainerDownload.TrainerDir(game.Key, release.DownloadUrl);
        if (TrainerDownload.TryReadRunnable(game.Key, existingDir, out _, out _, out _))
        {
            _downloadedTrainerDir.Value = existingDir;
            SetStatus(F("status.already_downloaded", ("label", release.Label)));
            _step.Value = RecommendedStep();
            return;
        }
        _busy.Value = true;
        RefreshWorking();
        SetStatus(F("status.downloading", ("label", release.Label)));
        try
        {
            var dir = await Task.Run(() => TrainerDownload.DownloadAsync(_http, release, game.Key));
            RunOnUi(() =>
            {
                _downloadedTrainerDir.Value = dir;
                SetStatus(F("status.downloaded", ("label", release.Label)));
                if (_selected.Value?.Key == game.Key)
                {
                    _downloaded.Value = TrainerDownload.ListDownloaded(game.Key).ToList();
                    _step.Value = RecommendedStep();
                }
            });
        }
        catch (Exception e) when (e is TrainerDownload.DownloadException or IOException or InvalidDataException)
        {
            RunOnUi(() => SetStatus(
                e is TrainerDownload.DownloadException { PageUrl: not null }
                    ? F("status.open_fling_manual", ("error", e.Message))
                    : e.Message,
                attention: true));
        }
        finally
        {
            RunOnUi(() =>
            {
                _busy.Value = false;
                RefreshWorking();
            });
        }
    }

    void OnDeleteDownloadedClick(TrainerDownload.DownloadedTrainer download, PointerEvent e)
    {
        e.StopPropagation();
        if (_busy.Value || _demoMode || _selected.Value is not { } game) return;
        _ = DeleteDownloadedAsync(game, download);
    }

    async Task DeleteDownloadedAsync(GameEntry game, TrainerDownload.DownloadedTrainer download)
    {
        if (_busy.Value) return;
        _busy.Value = true;
        try
        {
            var ok = await AskConfirmAsync(
                T("confirm.delete.title"),
                F("confirm.delete.body", ("label", download.Record.Label), ("dir", download.Dir)),
                T("confirm.delete.button"),
                danger: true);
            if (!ok) return;
            if (!TrainerDownload.DeleteDownloaded(game.Key, download.Dir, out var error))
            {
                SetStatus(error, attention: true);
                return;
            }
            if (_selected.Value?.Key != game.Key) return;
            RefreshDownloadedAfterDelete(game);
            SetStatus(F("status.deleted_trainer", ("label", download.Record.Label)));
        }
        finally
        {
            _busy.Value = false;
        }
    }

    void OnDeleteAllDownloadedClick()
    {
        if (_busy.Value || _demoMode || _selected.Value is not { } game) return;
        _ = DeleteAllDownloadedAsync(game);
    }

    async Task DeleteAllDownloadedAsync(GameEntry game)
    {
        var items = _downloaded.Value.ToList();
        if (items.Count == 0) return;
        _busy.Value = true;
        try
        {
            var ok = await AskConfirmAsync(
                T("confirm.delete_all.title"),
                F("confirm.delete_all.body", ("count", items.Count), ("game", game.Name), ("dir", TrainerDownload.TrainersRoot(game.Key))),
                T("confirm.delete_all.button"),
                danger: true);
            if (!ok) return;
            var failed = new List<string>();
            foreach (var d in items)
            {
                if (!TrainerDownload.DeleteDownloaded(game.Key, d.Dir, out var err))
                    failed.Add($"{d.Record.Label}: {err}");
            }
            if (_selected.Value?.Key != game.Key) return;
            RefreshDownloadedAfterDelete(game);
            SetStatus(failed.Count == 0
                    ? F("status.deleted_all_trainers", ("count", items.Count), ("game", game.Name))
                    : F("status.deleted_with_errors", ("errors", string.Join("; ", failed))),
                attention: failed.Count > 0);
        }
        finally
        {
            _busy.Value = false;
        }
    }

    void RefreshDownloadedAfterDelete(GameEntry game)
    {
        var list = TrainerDownload.ListDownloaded(game.Key).ToList();
        _downloaded.Value = list;
        if (_downloadedTrainerDir.Value is not null && list.All(d => d.Dir != _downloadedTrainerDir.Value))
        {
            _downloadedTrainerDir.Value = null;
            _selectedRelease.Value = null;
        }
        if (_downloadedTrainerDir.Value is null && list.Count > 0)
        {
            _selectedRelease.Value = list[0].Release;
            _downloadedTrainerDir.Value = list[0].Dir;
        }
    }

    // ---- Step 2: Prefix diagnostics & Prepare prefix ----

    static string? ResolveFaugusProton(string faugusPrefix) =>
        PrefixPreparer.ProtonDirFromConfigInfo(faugusPrefix)
        ?? PrefixPreparer.ProtonDirFromConfigInfo(IOPath.GetDirectoryName(faugusPrefix.TrimEnd('/')) ?? "");

    PrefixViewState BuildPrefixState(GameEntry sel)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var path = sel.Id switch
                {
                    GameId.Steam appId => _steamGames?.FirstOrDefault(g => g.AppId == appId.AppId)?.InstallDir ?? "—",
                    GameId.Local localId => _store.LocalGames.FirstOrDefault(g => g.Id == localId.Id) is { } lg
                        ? (IOPath.GetDirectoryName(lg.GameExe) ?? lg.GameExe) : "—",
                    _ => "—",
                };
                var win = WindowsPlatform.ReadWindowsRuntimeStatus();
                var diag = !win.Ready && win.Missing.Count > 0
                    ? F("prefix.diag.windows_missing", ("items", string.Join(", ", win.Missing)))
                    : win.Ready ? T("prefix.diag.windows_ready") : (win.UnknownReason ?? T("prefix.diag.registry_unreadable"));
                return FromRuntimeStatus(path, "—", win, diag, needsFirstLaunch: false, canPrepare: false);
            }

            switch (sel.Id)
            {
                case GameId.Local localId:
                {
                    var localGame = _store.LocalGames.FirstOrDefault(g => g.Id == localId.Id);
                    var profile = localGame is null ? null : _store.Profiles.FirstOrDefault(p => p.Id == localGame.ProfileId);
                    if (profile is null)
                    {
                        return PrefixViewState.Empty with
                        {
                            Summary = T("step.prefix.sub.no_profile"),
                            DiagText = T("prefix.diag.no_profile"),
                        };
                    }
                    var proton = profile.ProtonDir.Length > 0 ? profile.ProtonDir : T("prefix.proton.not_set");
                    var rt = ProtonRuntime.ReadRuntimeStatus(profile.PrefixRoot);
                    var hasProton = !string.IsNullOrWhiteSpace(profile.ProtonDir)
                        && File.Exists(IOPath.Combine(profile.ProtonDir, "proton"));
                    if (profile.Owned && !File.Exists(IOPath.Combine(profile.PrefixRoot, "system.reg")))
                    {
                        return FromRuntimeStatus(profile.PrefixRoot, proton, rt,
                            T("prefix.diag.owned_not_init"),
                            needsFirstLaunch: false,
                            canPrepare: hasProton,
                            overrideBadge: T("prefix.badge.needs_init"),
                            overrideSummary: T("step.prefix.sub.needs_init"),
                            overrideWarn: true);
                    }
                    var canPrepare = !rt.Ready && !rt.Unknown && hasProton;
                    var diag = BaseRuntimeDiag(rt) + (canPrepare && !profile.Owned ? T("prefix.diag.external_backup_hint") : "");
                    return FromRuntimeStatus(profile.PrefixRoot, proton, rt, diag, false, canPrepare);
                }
                case GameId.Steam appId:
                {
                    var game = _steamGames?.FirstOrDefault(g => g.AppId == appId.AppId);
                    if (game is null)
                    {
                        return PrefixViewState.Empty with
                        {
                            Summary = T("step.prefix.sub.not_discovered"),
                            DiagText = T("prefix.diag.steam_not_discovered"),
                        };
                    }
                    var proton = PrefixPreparer.ProtonDirFromConfigInfo(game.CompatData) ?? T("prefix.proton.steam_unknown");
                    var rt = ProtonRuntime.ReadRuntimeStatus(game.WinePrefix);
                    if (!Directory.Exists(game.WinePrefix))
                    {
                        return FromRuntimeStatus(game.WinePrefix, proton, rt,
                            T("prefix.diag.steam_launch_once"),
                            needsFirstLaunch: true,
                            canPrepare: false,
                            overrideBadge: T("prefix.badge.not_initialized"),
                            overrideSummary: T("step.prefix.sub.launch_once"),
                            overrideWarn: true);
                    }
                    var canPrepare = !rt.Ready && !rt.Unknown;
                    var diag = BaseRuntimeDiag(rt) + (canPrepare ? T("prefix.diag.steam_close_hint") : "");
                    return FromRuntimeStatus(game.WinePrefix, proton, rt, diag, false, canPrepare);
                }
                case GameId.Faugus faugus:
                {
                    if (faugus.Prefix.Length > 0 && Directory.Exists(faugus.Prefix))
                    {
                        var proton = ResolveFaugusProton(faugus.Prefix);
                        var rt = ProtonRuntime.ReadRuntimeStatus(faugus.Prefix);
                        var canPrepare = !rt.Ready && !rt.Unknown && proton is not null;
                        var diag = rt.Ready
                            ? T("prefix.diag.faugus_ready")
                            : BaseRuntimeDiag(rt) + (canPrepare ? T("prefix.diag.faugus_umu_hint") : "");
                        return FromRuntimeStatus(faugus.Prefix, proton ?? T("prefix.proton.faugus_unknown"), rt, diag, false, canPrepare);
                    }
                    return PrefixViewState.Empty with
                    {
                        BadgeLabel = T("prefix.badge.not_initialized"),
                        BadgeWarn = true,
                        Summary = T("step.prefix.sub.not_initialized"),
                        DiagText = T("prefix.diag.faugus_missing"),
                    };
                }
            }
        }
        catch (Exception ex)
        {
            return PrefixViewState.Empty with
            {
                Summary = T("step.prefix.sub.unknown"),
                DiagText = F("prefix.diag.failed", ("error", ex.Message)),
            };
        }
        return PrefixViewState.Empty;
    }

    string BaseRuntimeDiag(RuntimeStatus status) =>
        status.Missing.Count > 0
            ? F("prefix.diag.missing", ("items", string.Join(", ", status.Missing)))
            : status.Unknown
                ? (status.UnknownReason ?? T("prefix.diag.registry_unreadable"))
                : "";

    PrefixViewState FromRuntimeStatus(
        string prefixPath,
        string protonPath,
        RuntimeStatus rt,
        string diag,
        bool needsFirstLaunch,
        bool canPrepare,
        string? overrideBadge = null,
        string? overrideSummary = null,
        bool overrideWarn = false)
    {
        var dnLabel = T(rt.Unknown ? "prefix.indicator.unknown" : rt.DotNetReady ? "prefix.indicator.present" : "prefix.indicator.missing");
        var vcLabel = T(rt.Unknown ? "prefix.indicator.unknown" : rt.VcReady ? "prefix.indicator.present" : "prefix.indicator.missing");
        var badge = overrideBadge ?? (rt.Ready
            ? T("prefix.badge.ready")
            : rt.Missing.Count > 0 ? T("prefix.badge.missing") : T("prefix.badge.unknown"));
        var summary = overrideSummary ?? (rt.Ready
            ? T("step.prefix.sub.ready")
            : rt.Missing.Count > 0 ? T("step.prefix.sub.missing") : T("step.prefix.sub.unknown"));
        return new PrefixViewState(
            PrefixPath: prefixPath,
            ProtonPath: protonPath,
            DotNetLabel: dnLabel,
            DotNetOk: !rt.Unknown && rt.DotNetReady,
            DotNetWarn: !rt.Unknown && !rt.DotNetReady,
            VcLabel: vcLabel,
            VcOk: !rt.Unknown && rt.VcReady,
            VcWarn: !rt.Unknown && !rt.VcReady,
            BadgeLabel: badge,
            BadgeOk: overrideBadge is null && rt.Ready,
            BadgeWarn: overrideWarn || (overrideBadge is null && rt.Missing.Count > 0),
            Summary: summary,
            DiagText: diag,
            Ready: rt.Ready,
            NeedsFirstLaunch: needsFirstLaunch,
            CanPrepare: canPrepare);
    }

    void OnPreparePrefixClick() => _ = PreparePrefixAsync();

    async Task PreparePrefixAsync()
    {
        if (_busy.Value || _demoMode || OperatingSystem.IsWindows()) return;
        if (_selected.Value is not { } row) return;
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
                    if (steamGame is null) { SetStatus(T("status.steam_not_discovered"), attention: true); return; }
                    prefix = steamGame.WinePrefix;
                    proton = PrefixPreparer.ProtonDirFromConfigInfo(steamGame.CompatData) ?? T("prefix.proton.steam_unknown");
                    backupParent = IOPath.Combine(steamGame.CompatData, ".fling-launcher-backups");
                    break;
                }
                case GameId.Local localId:
                {
                    var game = _store.LocalGames.FirstOrDefault(g => g.Id == localId.Id);
                    profile = game is null ? null : _store.Profiles.FirstOrDefault(p => p.Id == game.ProfileId);
                    if (profile is null) { SetStatus(T("status.no_profile"), attention: true); return; }
                    prefix = profile.PrefixRoot;
                    proton = profile.ProtonDir.Length > 0 ? profile.ProtonDir : T("prefix.proton.not_set");
                    if (!profile.Owned && LinuxProcess.Canonical(prefix) is { } ext)
                        backupParent = PrefixPreparer.ExternalBackupParent(ext);
                    break;
                }
                case GameId.Faugus faugus:
                {
                    var canon = LinuxProcess.Canonical(faugus.Prefix);
                    if (canon is null) { SetStatus(T("status.faugus_prefix_missing"), attention: true); return; }
                    var fp = ResolveFaugusProton(canon);
                    if (fp is null) { SetStatus(T("status.faugus_proton_missing"), attention: true); return; }
                    prefix = canon;
                    proton = fp;
                    backupParent = PrefixPreparer.ExternalBackupParent(canon);
                    profile = new PrefixProfile { Id = Guid.Empty, Label = "Faugus", PrefixRoot = canon, ProtonDir = fp, Owned = false };
                    break;
                }
                default: return;
            }

            var needsInit = profile is { Owned: true } && !File.Exists(IOPath.Combine(prefix, "system.reg"));
            IReadOnlyList<string> missing;
            if (needsInit)
            {
                if (string.IsNullOrWhiteSpace(profile!.ProtonDir) || !File.Exists(IOPath.Combine(profile.ProtonDir, "proton")))
                {
                    SetStatus(T("status.choose_proton_dir"), attention: true);
                    return;
                }
                missing = ["vcrun2022", "dotnet48"];
            }
            else
            {
                var rt = ProtonRuntime.ReadRuntimeStatus(prefix);
                if (rt.Unknown) { SetStatus(rt.UnknownReason ?? T("prefix.diag.registry_unreadable"), attention: true); return; }
                if (rt.Ready)
                {
                    SetStatus(T("status.prefix_already_ready"));
                    _prefix.Value = BuildPrefixState(row);
                    return;
                }
                missing = PrefixPreparer.MissingVerbs(rt);
            }

            var toolNote = T(steamGame is not null ? "confirm.prepare.tool_steam" : "confirm.prepare.tool_umu");
            var body = F("confirm.prepare.body",
                ("game", row.Name),
                ("prefix", prefix),
                ("proton", proton),
                ("initLine", needsInit ? T("confirm.prepare.step_init") : ""),
                ("missing", string.Join(", ", missing)),
                ("backupLine", backupParent is null ? "" : F("confirm.prepare.backup_line", ("path", backupParent))),
                ("toolNote", toolNote));

            if (!await AskConfirmAsync(T("confirm.prepare.title"), body, T("confirm.prepare.button"), danger: false))
                return;

            _busy.Value = true;
            RefreshWorking();
            SetStatus(F("status.preparing_prefix", ("items", string.Join(", ", missing))));
            void Report(string stage) => RunOnUi(() => { if (_selected.Value?.Key == row.Key) SetStatus(stage); });
            var runner = new RealProcessRunner();
            var outcome = steamGame is not null
                ? await PrefixPreparer.PrepareSteamAsync(steamGame, SteamDiscovery.DefaultSteamRoot() ?? steamGame.SteamRoot, runner, Report)
                : await PrefixPreparer.PrepareLocalAsync(profile!, runner, Report);

            RunOnUi(() =>
            {
                SetStatus(outcome.Message + (outcome.BackupPath is null ? "" : F("status.backup_suffix", ("path", outcome.BackupPath))),
                    attention: !outcome.Ok);
                _prefix.Value = BuildPrefixState(row);
                if (outcome.Ok && _selected.Value?.Key == row.Key)
                    _step.Value = RecommendedStep();
            });
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException or PrefixPreparer.PrepareException)
        {
            RunOnUi(() => SetStatus(e.Message, attention: true));
        }
        finally
        {
            RunOnUi(() => { _busy.Value = false; RefreshWorking(); });
        }
    }

    // ---- Step 3: Start game & Live running detection ----

    RowTarget ResolveRowTarget(GameEntry row)
    {
        try
        {
            switch (row.Id)
            {
                case GameId.Steam steamId:
                {
                    var game = _steamGames?.FirstOrDefault(g => g.AppId == steamId.AppId);
                    if (game is null) return new(false, T("status.steam_not_discovered"), null, null, null, null);
                    var target = OperatingSystem.IsWindows()
                        ? RunningTargetResolver.ResolveWindowsSteam(game)
                        : RunningTargetResolver.ResolveSteam(game);
                    return new(true, "", target, game, null, game.InstallDir);
                }
                case GameId.Local localId:
                {
                    var game = _store.LocalGames.FirstOrDefault(g => g.Id == localId.Id);
                    if (game is null) return new(false, T("status.local_not_found"), null, null, null, null);
                    if (OperatingSystem.IsWindows())
                    {
                        var wt = RunningTargetResolver.ResolveWindowsLocal(game);
                        return new(true, "", wt, null, null, IOPath.GetDirectoryName(game.GameExe));
                    }
                    var profile = _store.Profiles.FirstOrDefault(p => p.Id == game.ProfileId);
                    if (profile is null) return new(false, T("status.no_profile"), null, null, null, null);
                    var target = RunningTargetResolver.ResolveLocal(game, profile);
                    return new(true, "", target, null, profile, IOPath.GetDirectoryName(game.GameExe));
                }
                case GameId.Faugus faugus:
                {
                    if (string.IsNullOrWhiteSpace(faugus.Prefix) || !Directory.Exists(faugus.Prefix))
                        return new(false, T("status.faugus_no_prefix"), null, null, null, null);
                    var proton = ResolveFaugusProton(faugus.Prefix) ?? "";
                    if (proton.Length == 0)
                        return new(false, T("status.faugus_no_proton"), null, null, null, null);
                    var game = new LocalGame { Id = Guid.NewGuid(), Name = faugus.Title, GameExe = faugus.Path, ProfileId = Guid.Empty };
                    var profile = new PrefixProfile { Id = Guid.Empty, Label = "Faugus", PrefixRoot = faugus.Prefix, ProtonDir = proton };
                    var target = RunningTargetResolver.ResolveLocal(game, profile);
                    return new(true, "", target, null, profile, IOPath.GetDirectoryName(faugus.Path));
                }
            }
        }
        catch (Exception ex)
        {
            return new(false, ex.Message, null, null, null, null);
        }
        return new(false, T("status.unsupported_game"), null, null, null, null);
    }

    async Task ProbeRunningStateAsync(GameEntry row, bool allowAutoAdvance)
    {
        if (_probingRunning || _demoMode) return;
        _probingRunning = true;
        var key = row.Key;
        try
        {
            var running = await Task.Run(() => ResolveRowTarget(row).Ok);
            RunOnUi(() =>
            {
                if (_selected.Value?.Key != key) return;
                if (_selectedRunning.Value != running)
                {
                    var becameRunning = !_selectedRunning.Value && running;
                    _selectedRunning.Value = running;
                    if (becameRunning && allowAutoAdvance && _step.Value == FlowStep.Game
                        && HasVerifiedTrainer() && _prefix.Value.Ready)
                        _step.Value = FlowStep.Launch;
                }
            });
        }
        catch
        {
            // Read-only probe must never disturb UI.
        }
        finally
        {
            _probingRunning = false;
        }
    }

    void CancelGameWait()
    {
        if (_waitCts is null) return;
        try { _waitCts.Cancel(); } catch { }
        _waitCts.Dispose();
        _waitCts = null;
        _waitingForGame.Value = false;
        RefreshWorking();
    }

    void OnStartGameClick()
    {
        if (_selected.Value is { } row) _ = StartGameAsync(row);
    }

    async Task StartGameAsync(GameEntry row)
    {
        if (_busy.Value || _demoMode) return;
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
                        ?? throw new InvalidOperationException(T("status.local_not_found"));
                    if (OperatingSystem.IsWindows())
                    {
                        if (!File.Exists(game.GameExe))
                            throw new InvalidOperationException(F("status.exe_not_found", ("path", game.GameExe)));
                        spec = GameLaunch.WindowsGameCommand(game);
                        break;
                    }
                    var profile = _store.Profiles.FirstOrDefault(p => p.Id == game.ProfileId)
                        ?? throw new InvalidOperationException(T("status.no_profile"));
                    if (string.IsNullOrWhiteSpace(profile.ProtonDir) || !File.Exists(IOPath.Combine(profile.ProtonDir, "proton")))
                        throw new InvalidOperationException(T("status.no_proton_runner"));
                    if (!Directory.Exists(profile.PrefixRoot))
                        throw new InvalidOperationException(T("status.prefix_not_present"));
                    spec = GameLaunch.LocalGameCommand(game, profile);
                    break;
                }
                case GameId.Faugus faugus:
                    spec = GameLaunch.FaugusOpenCommand(faugus.GameId);
                    break;
                default:
                    throw new InvalidOperationException(T("status.unsupported_game"));
            }

            _processHost.Start(spec, role: "Game");
            CancelGameWait();
            _waitCts = new CancellationTokenSource();
            var token = _waitCts.Token;
            var key = row.Key;
            _waitingForGame.Value = true;
            RefreshWorking();
            SetStatus(F("status.waiting_for_game", ("game", row.Name)));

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
                    ? new RowTarget(false, T("status.stopped_waiting"), null, null, null, null)
                    : new RowTarget(false, T("status.game_timeout"), null, null, null, null);
            });

            RunOnUi(() =>
            {
                _waitingForGame.Value = false;
                RefreshWorking();
                if (_selected.Value?.Key != key) return;
                if (result.Ok)
                {
                    _selectedRunning.Value = true;
                    _prefix.Value = BuildPrefixState(row);
                    SetStatus(F("status.game_running", ("game", row.Name)));
                    if (HasVerifiedTrainer() && _prefix.Value.Ready)
                        _step.Value = FlowStep.Launch;
                }
                else
                {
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

    // ---- Step 4: Run trainer (all safety gates + PrefixLock + dispatch recheck) ----

    void OnPrimaryLaunchClick()
    {
        if (_busy.Value) return;
        if (HasVerifiedTrainer()) _ = RunTrainerAsync();
        else if (_selectedRelease.Value is not null) _ = DownloadSelectedAsync();
        else _ = SearchFlingAsync(refreshCatalog: false);
    }

    async Task RunTrainerAsync()
    {
        if (_busy.Value || _demoMode) return;
        if (_selected.Value is not { } row) return;
        if (_downloadedTrainerDir.Value is not { } trainerDir || _selectedRelease.Value is not { } selectedRelease)
        {
            SetStatus(T("status.download_trainer_first"), attention: true);
            return;
        }
        if (!TrainerDownload.TryReadRunnable(row.Key, trainerDir, out _, out _, out var error))
        {
            SetStatus(error, attention: true);
            return;
        }
        var trainerExe = IOPath.Combine(trainerDir, "trainer.exe");
        _busy.Value = true;
        RefreshWorking();
        try
        {
            var resolved = await Task.Run(() => ResolveRowTarget(row));
            if (!resolved.Ok || resolved.Target is null)
            {
                RunOnUi(() => SetStatus(resolved.Error.Length > 0 ? resolved.Error : T("status.start_game_in_prefix"), attention: true));
                return;
            }
            var runtime = OperatingSystem.IsWindows()
                ? WindowsPlatform.ReadWindowsRuntimeStatus()
                : ProtonRuntime.ReadRuntimeStatus(resolved.Target.PrefixCanonical);
            if (runtime.Unknown)
            {
                RunOnUi(() => SetStatus(runtime.UnknownReason ?? T("status.registry_unreadable"), attention: true));
                return;
            }
            if (!runtime.Ready)
            {
                RunOnUi(() => SetStatus(OperatingSystem.IsWindows()
                        ? F("status.missing_windows", ("items", string.Join(", ", runtime.Missing)))
                        : F("status.missing_prefix", ("items", string.Join(", ", runtime.Missing))),
                    attention: true));
                return;
            }

            var sandboxNote = T(OperatingSystem.IsWindows() ? "confirm.run.sandbox_windows" : "confirm.run.sandbox_linux");
            var targetLabel = T(OperatingSystem.IsWindows() ? "prefix.label.game_folder" : "prefix.label.prefix");
            var confirmed = await AskConfirmAsync(
                T("confirm.run.title"),
                F("confirm.run.body",
                    ("game", row.Name),
                    ("trainer", trainerExe),
                    ("source", selectedRelease.DownloadUrl),
                    ("targetLabel", targetLabel),
                    ("target", resolved.Target.PrefixCanonical),
                    ("sandboxNote", sandboxNote)),
                T("confirm.run.button"),
                danger: false);
            if (!confirmed)
            {
                SetStatus(T("status.trainer_cancelled"));
                return;
            }

            using var prefixLock = OperatingSystem.IsWindows()
                ? null
                : PrefixLock.Acquire(resolved.Target.PrefixCanonical);
            if (!TrainerDownload.TryReadRunnable(row.Key, trainerDir, out _, out _, out var dispatchError))
            {
                RunOnUi(() => SetStatus(dispatchError, attention: true));
                return;
            }
            var rechecked = await Task.Run(() => ResolveRowTarget(row));
            if (!rechecked.Ok || rechecked.Target is null)
            {
                RunOnUi(() => SetStatus(rechecked.Error.Length > 0 ? rechecked.Error : T("status.session_vanished"), attention: true));
                return;
            }
            if (rechecked.Target.PrefixCanonical != resolved.Target.PrefixCanonical
                || rechecked.Target.WineserverPid != resolved.Target.WineserverPid
                || rechecked.Target.ProtonDir != resolved.Target.ProtonDir)
            {
                RunOnUi(() => SetStatus(T("status.session_changed"), attention: true));
                return;
            }
            var recheckedRuntime = OperatingSystem.IsWindows()
                ? WindowsPlatform.ReadWindowsRuntimeStatus()
                : ProtonRuntime.ReadRuntimeStatus(rechecked.Target.PrefixCanonical);
            if (!recheckedRuntime.Ready)
            {
                RunOnUi(() => SetStatus(recheckedRuntime.Unknown
                    ? (recheckedRuntime.UnknownReason ?? T("status.registry_unreadable"))
                    : F("status.missing_runtimes", ("items", string.Join(", ", recheckedRuntime.Missing))),
                    attention: true));
                return;
            }

            ProcessSpec spec;
            if (OperatingSystem.IsWindows())
                spec = GameLaunch.WindowsTrainerCommand(trainerExe, rechecked.GameCwd ?? rechecked.Target.PrefixCanonical);
            else if (rechecked.Steam is { } steam)
                spec = GameLaunch.SteamTrainerCommand(trainerExe, steam, rechecked.Target, SteamDiscovery.DefaultSteamRoot() ?? steam.SteamRoot);
            else
                spec = GameLaunch.LocalTrainerCommand(trainerExe, rechecked.Profile!, rechecked.GameCwd);

            var child = _processHost.Start(spec, role: "Trainer");
            RunOnUi(() => SetStatus(F("status.trainer_started", ("pid", child.Process.Id))));
        }
        catch (Exception e) when (e is RunningTargetResolver.ResolutionException or TrainerDownload.DownloadException
            or InvalidOperationException or Win32Exception or IOException)
        {
            RunOnUi(() => SetStatus(GameLaunch.FormatLaunchError(e), attention: true));
        }
        finally
        {
            RunOnUi(() => { _busy.Value = false; RefreshWorking(); });
        }
    }

    void OpenFlingPage()
    {
        if (_selected.Value is null || _demoMode) return;
        var url = _selectedRelease.Value?.PageUrl.ToString() ?? FlingCatalog.AllTrainersUrl;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !TrainerDownload.IsSameFlingOrigin(uri))
        {
            SetStatus(T("status.refuse_non_fling"), attention: true);
            return;
        }
        try
        {
            var spec = GameLaunch.OpenFlingUrlCommand(uri);
            using var p = Process.Start(spec.ToStartInfo());
        }
        catch (Exception ex)
        {
            SetStatus(F("status.open_page_failed", ("error", ex.Message)), attention: true);
        }
    }

    // ---- Confirm Modal ----

    Task<bool> AskConfirmAsync(string title, string message, string confirmLabel, bool danger)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        RunOnUi(() => _confirm.Value = new ConfirmPrompt(title, message, confirmLabel, danger, tcs));
        return tcs.Task;
    }

    void ResolveConfirm(bool accepted)
    {
        var prompt = _confirm.Value;
        _confirm.Value = null;
        prompt?.Result.TrySetResult(accepted);
    }

    // ---- Add Local Game Modal ----

    void OpenAddGameModal()
    {
        if (_busy.Value) return;
        if (!_demoMode)
        {
            try { _store = Library.Load(); }
            catch (Library.LibraryReadException ex) { SetStatus(ex.Message, attention: true); return; }
        }
        _agExe.Value = "";
        _agName.Value = "";
        _agRunningExe.Value = "";
        _agAdvancedOpen.Value = false;
        _agProfileIndex.Value = 0;
        _agProfileLabel.Value = "";
        _agOwnedMode.Value = true;
        _agPrefixRoot.Value = "";
        _agProtonDir.Value = "";
        _agError.Value = "";
        _agInstalledProtons.Value = OperatingSystem.IsWindows() || _demoMode
            ? [
                ("Proton - Experimental", "/home/deck/.steam/steam/steamapps/common/Proton - Experimental"),
                ("GE-Proton9-25", "/home/deck/.steam/compatibilitytools.d/GE-Proton9-25"),
              ]
            : PrefixPreparer.DiscoverInstalledProtons().ToList();
        _addGameOpen.Value = true;
    }

    void CloseAddGameModal() => _addGameOpen.Value = false;

    PrefixProfile? SelectedExistingProfile()
    {
        var idx = _agProfileIndex.Value - 1;
        return idx >= 0 && idx < _store.Profiles.Count ? _store.Profiles[idx] : null;
    }

    async void BrowseGameExe()
    {
        var path = await PickExeAsync(T("add_game.picker.game_exe"));
        if (path is null) return;
        RunOnUi(() =>
        {
            _agExe.Value = path;
            if (string.IsNullOrWhiteSpace(_agName.Value))
                _agName.Value = LocalGameValidation.SuggestGameName(path);
            if (string.IsNullOrWhiteSpace(_agProfileLabel.Value) && !string.IsNullOrWhiteSpace(_agName.Value))
                _agProfileLabel.Value = _agName.Value.Trim();
            _agError.Value = "";
        });
    }

    async void BrowseRunningExe()
    {
        var path = await PickExeAsync(T("add_game.picker.running_exe"));
        if (path is null) return;
        RunOnUi(() => { _agRunningExe.Value = path; _agError.Value = ""; });
    }

    async void BrowsePrefixFolder()
    {
        var path = await PickFolderAsync(T("add_game.picker.prefix"));
        if (path is null) return;
        RunOnUi(() =>
        {
            if (LocalGameValidation.TryNormalizeExistingPrefix(path, out var canonical, out _))
            {
                _agPrefixRoot.Value = canonical;
                if (string.IsNullOrWhiteSpace(_agProtonDir.Value))
                {
                    var detected = PrefixPreparer.ProtonDirFromConfigInfo(canonical)
                        ?? PrefixPreparer.ProtonDirFromConfigInfo(IOPath.GetDirectoryName(canonical) ?? "");
                    if (detected is not null) _agProtonDir.Value = detected;
                }
            }
            else
            {
                _agPrefixRoot.Value = path;
            }
            _agError.Value = "";
        });
    }

    async void BrowseProtonFolder()
    {
        var path = await PickFolderAsync(T("add_game.picker.proton"));
        if (path is null) return;
        RunOnUi(() => { _agProtonDir.Value = path; _agError.Value = ""; });
    }

    async Task<string?> PickExeAsync(string title)
    {
        var sp = Root?.StorageProvider;
        if (sp is null) return null;
        var filter = new FilePickerFileType(T("add_game.picker.filter_exe"));
        filter.Patterns.Add("*.exe");
        filter.Patterns.Add("*.EXE");
        var options = new FilePickerOptions { Title = title, AllowMultiple = false };
        options.FileTypes.Add(filter);
        var file = await sp.OpenFileAsync(options);
        return string.IsNullOrWhiteSpace(file?.Path) ? null : file.Path;
    }

    async Task<string?> PickFolderAsync(string title)
    {
        var sp = Root?.StorageProvider;
        if (sp is null) return null;
        var folder = await sp.OpenFolderAsync(new FilePickerOptions { Title = title });
        return string.IsNullOrWhiteSpace(folder?.Path) ? null : folder.Path;
    }

    void SaveAddGame()
    {
        try
        {
            _agError.Value = "";
            var name = _agName.Value.Trim();
            if (!LocalGameValidation.TryAbsoluteExe(_agExe.Value, out var exe, out var exeErr))
            {
                _agError.Value = F("add_game.err.game_exe", ("error", exeErr));
                return;
            }
            if (name.Length == 0)
            {
                _agError.Value = T("add_game.err.name_required");
                return;
            }
            var running = "";
            if (!string.IsNullOrWhiteSpace(_agRunningExe.Value))
            {
                if (!LocalGameValidation.TryAbsoluteExe(_agRunningExe.Value, out running, out var runErr))
                {
                    _agError.Value = F("add_game.err.running_exe", ("error", runErr));
                    return;
                }
            }

            if (OperatingSystem.IsWindows())
            {
                _store.LocalGames.Add(new LocalGame { Id = Guid.NewGuid(), Name = name, GameExe = exe, RunningExe = running, ProfileId = Guid.Empty });
                Library.Save(_store);
                _addGameOpen.Value = false;
                _ = RefreshLibraryAsync();
                return;
            }

            PrefixProfile profile;
            if (_agProfileIndex.Value > 0 && _agProfileIndex.Value - 1 < _store.Profiles.Count)
            {
                profile = _store.Profiles[_agProfileIndex.Value - 1];
            }
            else
            {
                var label = _agProfileLabel.Value.Trim();
                if (label.Length == 0) label = name;
                var proton = _agProtonDir.Value.Trim();
                if (proton.Length == 0 || !IOPath.IsPathRooted(proton) || !Directory.Exists(proton)
                    || !File.Exists(IOPath.Combine(proton, "proton")))
                {
                    _agError.Value = T("status.choose_proton_dir");
                    return;
                }
                proton = LinuxProcess.Canonical(proton) ?? IOPath.GetFullPath(proton).TrimEnd('/');
                var owned = _agOwnedMode.Value;
                var id = Guid.NewGuid();
                string prefix;
                if (owned)
                {
                    prefix = Library.OwnedPrefixRoot(id);
                }
                else if (!LocalGameValidation.TryNormalizeExistingPrefix(_agPrefixRoot.Value.Trim(), out prefix, out var pErr))
                {
                    _agError.Value = pErr;
                    return;
                }

                var identity = Library.CanonicalPrefixIdentity(prefix);
                var same = identity is null ? null : _store.Profiles.FirstOrDefault(p => Library.CanonicalPrefixIdentity(p.PrefixRoot) == identity);
                if (same is not null)
                {
                    var sameProton = string.IsNullOrWhiteSpace(same.ProtonDir)
                        ? "" : (LinuxProcess.Canonical(same.ProtonDir) ?? IOPath.GetFullPath(same.ProtonDir).TrimEnd('/'));
                    if (sameProton == proton)
                    {
                        profile = same;
                    }
                    else if (sameProton.Length == 0)
                    {
                        var updated = same with { ProtonDir = proton };
                        var idx = _store.Profiles.FindIndex(p => p.Id == same.Id);
                        if (idx >= 0) _store.Profiles[idx] = updated;
                        profile = updated;
                    }
                    else
                    {
                        _agError.Value = F("add_game.err.proton_conflict", ("proton", same.ProtonDir));
                        return;
                    }
                }
                else
                {
                    profile = new PrefixProfile { Id = id, Label = label, PrefixRoot = prefix, ProtonDir = proton, Owned = owned };
                    _store.Profiles.Add(profile);
                }
            }

            _store.LocalGames.Add(new LocalGame { Id = Guid.NewGuid(), Name = name, GameExe = exe, RunningExe = running, ProfileId = profile.Id });
            Library.Save(_store);
            _addGameOpen.Value = false;
            _ = RefreshLibraryAsync();
        }
        catch (Exception ex)
        {
            _agError.Value = ex.Message;
        }
    }

    // ---- Demo Data for Headless Screenshot Verification ----

    void LoadDemoData(FlowStep initialStep, string? initialModal)
    {
        var g1 = new GameEntry(new GameId.Steam(1332010), "Stray", "Steam");
        var g2 = new GameEntry(new GameId.Steam(1245620), "ELDEN RING", "Steam");
        var g3 = new GameEntry(new GameId.Faugus("cyberpunk", "Cyberpunk 2077", "/games/cp.exe", "/pfx/cp", false), "Cyberpunk 2077", "Faugus");
        var g4 = new GameEntry(new GameId.Local(Guid.NewGuid()), "Hades II", "Local", Hidden: true);

        _allGames.Value = [g1, g2, g3, g4];
        _selected.Value = g1;
        _selectedRunning.Value = true;
        _step.Value = initialStep;

        var rel1 = new Release
        {
            Label = "Stray v1.0-v1.5 Plus 9 Trainer (Update 2024.08.15)",
            PageUrl = new Uri("https://flingtrainer.com/trainer/stray-trainer/"),
            DownloadUrl = new Uri("https://flingtrainer.com/wp-content/uploads/Stray-Trainer.zip"),
        };
        var rel2 = new Release
        {
            Label = "Stray v1.0-v1.3 Plus 9 Trainer",
            PageUrl = new Uri("https://flingtrainer.com/trainer/stray-trainer/"),
            DownloadUrl = new Uri("https://flingtrainer.com/wp-content/uploads/Stray-Trainer-13.zip"),
        };
        _releases.Value = [rel1, rel2];
        _selectedRelease.Value = rel1;
        _downloadedTrainerDir.Value = "/home/deck/.local/share/fling-launcher/trainers/steam-1332010/abc123";
        _downloaded.Value =
        [
            new TrainerDownload.DownloadedTrainer(
                _downloadedTrainerDir.Value,
                new ReleaseRecord
                {
                    GameKey = g1.Key,
                    Label = rel1.Label,
                    PageUrl = rel1.PageUrl.ToString(),
                    DownloadUrl = rel1.DownloadUrl.ToString(),
                    Sha256 = "deadbeef",
                },
                rel1),
        ];
        _prefix.Value = new PrefixViewState(
            PrefixPath: "/home/deck/.steam/steam/steamapps/compatdata/1332010/pfx",
            ProtonPath: "/home/deck/.steam/steam/steamapps/common/Proton - Experimental",
            DotNetLabel: T("prefix.indicator.present"), DotNetOk: true, DotNetWarn: false,
            VcLabel: T("prefix.indicator.present"), VcOk: true, VcWarn: false,
            BadgeLabel: T("prefix.badge.ready"), BadgeOk: true, BadgeWarn: false,
            Summary: T("step.prefix.sub.ready"),
            DiagText: T("prefix.diag.faugus_ready"),
            Ready: true, NeedsFirstLaunch: false, CanPrepare: false);
        _status.Value = F("status.games_loaded", ("count", VisibleGames().Count));

        if (string.Equals(initialModal, "addgame", StringComparison.OrdinalIgnoreCase))
            OpenAddGameModal();
        else if (string.Equals(initialModal, "confirm", StringComparison.OrdinalIgnoreCase))
        {
            _ = AskConfirmAsync(
                T("confirm.run.title"),
                F("confirm.run.body",
                    ("game", g1.Name),
                    ("trainer", $"{_downloadedTrainerDir.Value}/trainer.exe"),
                    ("source", rel1.DownloadUrl),
                    ("targetLabel", T("prefix.label.prefix")),
                    ("target", _prefix.Value.PrefixPath),
                    ("sandboxNote", T("confirm.run.sandbox_linux"))),
                T("confirm.run.button"),
                danger: false);
        }
    }
}
