using System.ComponentModel;
using System.Diagnostics;
using FlingLauncher.Linux;
using FlingLauncher.Services;
using FlingLauncher.Windows;
using IOPath = System.IO.Path;

namespace FlingLauncher.CushtyUI;

/// <summary>CushtyUI shell over FlingLauncher.Core, mirroring the AwAUI experiment: all discovery, download,
/// prefix and launch logic stays in Core; this class owns only CushtyUI state and commands. The window renders
/// again after every command; work off the app thread returns through awaits (commands) or <c>Post</c>.</summary>
public sealed partial class FlingApp : App
{
    readonly HttpClient _http = TrainerDownload.CreateClient();
    readonly ProcessHost _processHost = new();
    readonly bool _demoMode;

    // Text editors are CushtyUI's two-way field state; commands read .Value when they need the text.
    readonly TextEditor _search = new("");
    readonly TextEditor _agExe = new("");
    readonly TextEditor _agName = new("");
    readonly TextEditor _agRunningExe = new("");
    readonly TextEditor _agProfileLabel = new("");
    readonly TextEditor _agPrefixRoot = new("");
    readonly TextEditor _agProtonDir = new("");

    bool _dark;
    FlowStep _step;
    bool _busy;
    bool Working => _busy || _catalogLoading || _waitingForGame;

    // Library & rail
    List<GameEntry> _allGames = [];
    bool _showHidden;
    GameEntry? _selected;
    List<string> _warnings = [];
    bool _warningsDismissed;

    // Step 1: Trainer search, releases, downloaded
    string _searchQuery = "";
    List<CatalogEntry> _catalogMatches = [];
    int _selectedMatchIndex;
    List<Release> _releases = [];
    Release? _selectedRelease;
    List<TrainerDownload.DownloadedTrainer> _downloaded = [];
    string? _downloadedTrainerDir;

    // Step 2 & 3: Prefix & running status
    PrefixViewState _prefix = PrefixViewState.Empty;
    bool _selectedRunning;
    bool _waitingForGame;

    // Footer status
    string _status = Localization.T("status.select_game");
    bool _statusAttention;

    // Dialogs (state-driven; CushtyUI renders them while the flag is set)
    ConfirmState? _confirm;
    bool _addGameOpen;
    bool _agAdvancedOpen;
    int _agProfileIndex; // 0 = New profile, 1..N = existing _store.Profiles
    bool _agOwnedMode = true;
    List<(string Name, string Path)> _agInstalledProtons = [];
    string _agError = "";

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
    double _nextProbeAt = double.PositiveInfinity;
    string? _prepareRowKey;
    bool _disposed;

    public FlingApp()
        : this(initialDark: UiTheme.Load() != "light", seedDemo: false, initialStep: FlowStep.Trainer, initialModal: null)
    {
    }

    public FlingApp(bool initialDark, bool seedDemo, FlowStep initialStep, string? initialModal = null)
    {
        _demoMode = seedDemo;
        _dark = initialDark;
        Theme = initialDark ? Theme.Dark : Theme.Light;
        _step = initialStep;
        _processHost.Exited += OnChildExited;

        if (seedDemo)
            LoadDemoData(initialStep, initialModal);
    }

    protected override async void Started(UiContext ui)
    {
        _nextProbeAt = Now + 3;
        if (!_demoMode)
            await RefreshLibraryAsync();
    }

    public override void OnClosed(UiContext ui)
    {
        _disposed = true;
        CancelGameWait();
        _processHost.Exited -= OnChildExited;
        _http.Dispose();
        base.OnClosed(ui);
    }

    void OnChildExited(ProcessHost.RunningChild child, int code)
    {
        if (child.Role != "Trainer" || _disposed) return;
        var tail = _processHost.Tail(child, 5);
        Post(TrainerExitedCommand(code, tail));
    }

    [Command]
    void TrainerExited(int code, string tail)
    {
        if (_disposed) return;
        SetStatus(
            code == 0 || tail.Length == 0
                ? F("status.trainer_exited", ("code", code))
                : F("status.trainer_exited_tail", ("code", code), ("tail", tail)),
            attention: code != 0);
    }

    [Command]
    void ShowStatus(string text)
    {
        if (_disposed) return;
        if (_prepareRowKey is not null && _selected?.Key != _prepareRowKey) return;
        SetStatus(text);
    }

    // ---- Localization helpers (Core owns the catalogs; CushtyUI Strings are not used) ----

    static string T(string key) => Localization.T(key);

    static string F(string key, params (string Name, object? Value)[] args) =>
        Localization.F(key, args);

    List<GameEntry> VisibleGames()
    {
        if (_showHidden) return _allGames;
        return _allGames.Where(g => !g.Hidden).ToList();
    }

    int HiddenCount() => _allGames.Count(g => g.Hidden);

    bool HasVerifiedTrainer()
    {
        if (_demoMode)
            return _downloadedTrainerDir is not null && _selectedRelease is not null;
        return _selected is { } sel
            && _downloadedTrainerDir is { } dir
            && TrainerDownload.TryReadRunnable(sel.Key, dir, out _, out _, out _);
    }

    bool IsAllReady() =>
        _selected is not null
        && HasVerifiedTrainer()
        && _prefix.Ready
        && _selectedRunning;

    FlowStep RecommendedStep()
    {
        if (_selected is null) return FlowStep.Trainer;
        if (!HasVerifiedTrainer()) return FlowStep.Trainer;
        if (_prefix.NeedsFirstLaunch) return FlowStep.Game;
        if (!_prefix.Ready && _prefix.CanPrepare) return FlowStep.Prefix;
        if (!_selectedRunning) return FlowStep.Game;
        return FlowStep.Launch;
    }

    string StartButtonLabel()
    {
        if (_selectedRunning) return T("game.start.running");
        return _selected?.Id switch
        {
            GameId.Steam => T("game.start.steam"),
            GameId.Faugus => T("game.start.faugus"),
            _ => T("game.start.local"),
        };
    }

    string TrainerStepSub()
    {
        if (_selected is null) return T("step.trainer.sub.select_game");
        if (HasVerifiedTrainer()) return _selectedRelease?.Label ?? T("step.trainer.sub.ready");
        if (_selectedRelease is not null) return T("step.trainer.sub.ready_to_download");
        return T("step.trainer.sub.find_download");
    }

    string GameStepSub()
    {
        if (_selected is null) return T("step.game.sub.not_running");
        if (_selectedRunning) return T("step.game.sub.running");
        if (_waitingForGame) return T("step.game.sub.waiting");
        return T("step.game.sub.not_running");
    }

    string LaunchStepSub()
    {
        if (_selected is null) return T("step.launch.sub.attach");
        if (IsAllReady()) return T("step.launch.sub.ready");
        if (!HasVerifiedTrainer()) return T("step.launch.sub.download");
        if (_prefix.NeedsFirstLaunch) return T("step.launch.sub.launch_once");
        if (!_prefix.Ready) return T("step.launch.sub.prepare");
        return T("step.launch.sub.start_first");
    }

    string GameStepDescription()
    {
        if (_selected is not { } sel) return T("game.desc.select");
        if (_selectedRunning) return F("game.desc.running", ("game", sel.Name));
        if (_waitingForGame) return F("game.desc.waiting", ("game", sel.Name));
        if (_prefix.NeedsFirstLaunch) return F("game.desc.first_launch", ("game", sel.Name));
        return F(OperatingSystem.IsWindows() ? "game.desc.start_windows" : "game.desc.start", ("game", sel.Name));
    }

    void SetStatus(string text, bool attention = false)
    {
        _status = text;
        _statusAttention = attention;
    }

    // ---- Topbar actions & keyboard shortcuts ----

    [Command]
    void ToggleTheme()
    {
        _dark = !_dark;
        Theme = _dark ? Theme.Dark : Theme.Light;
        if (!_demoMode) UiTheme.Save(_dark ? "dark" : "light");
    }

    [Command]
    void ToggleLanguage()
    {
        Localization.Current.CycleLanguage(save: !_demoMode);
        if (_selected is { } sel && !_demoMode)
            _prefix = BuildPrefixState(sel);
    }

    [Command]
    void FocusSearch()
    {
        if (_confirm is not null || _addGameOpen) return;
        _step = FlowStep.Trainer;
        Focus("search");
    }

    [Command]
    void Escape()
    {
        if (_confirm is not null)
        {
            var prompt = _confirm;
            _confirm = null;
            prompt.Cancelled?.Invoke();
            return;
        }
        if (_addGameOpen)
        {
            _addGameOpen = false;
            return;
        }
        if (_searchQuery.Length > 0)
        {
            _searchQuery = "";
            _search.Value = "";
            return;
        }
        _selectedRelease = null;
        _downloadedTrainerDir = null;
    }

    [Command]
    void SearchChanged() => _searchQuery = _search.Value;

    // ---- Library discovery & hide/unhide ----

    [Command]
    async void RefreshLibrary() => await RefreshLibraryAsync();

    async Task RefreshLibraryAsync()
    {
        if (_busy || _demoMode) return;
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

        RebuildLibraryRows(selectRecommended: true);
        var warnList = new List<string>();
        if (_steamScan?.Warnings is { Count: > 0 } sw) warnList.AddRange(sw);
        if (_faugusScan?.Warnings is { Count: > 0 } fw) warnList.AddRange(fw);
        _warnings = warnList;
        if (warnList.Count > 0) _warningsDismissed = false;

        if (libraryError is not null)
            SetStatus(libraryError, attention: true);
        else
            SetStatus(F("status.games_loaded", ("count", VisibleGames().Count)));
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
        _allGames = rows;

        var visible = VisibleGames();
        var prevKey = _selected?.Key;
        var next = (prevKey is null ? null : visible.FirstOrDefault(r => r.Key == prevKey))
            ?? visible.FirstOrDefault();
        ApplySelectedGame(next, selectRecommended);
    }

    [Command]
    void ToggleShowHidden()
    {
        _showHidden = !_showHidden;
        var visible = VisibleGames();
        var prevKey = _selected?.Key;
        var next = (prevKey is null ? null : visible.FirstOrDefault(r => r.Key == prevKey))
            ?? visible.FirstOrDefault();
        ApplySelectedGame(next, selectRecommended: true);
    }

    [Command]
    void ToggleHide(string key)
    {
        if (_busy || _demoMode) return;
        var row = _allGames.FirstOrDefault(g => g.Key == key);
        if (row is null) return;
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

    [Command]
    void SelectGame(string key)
    {
        var row = VisibleGames().FirstOrDefault(g => g.Key == key);
        if (row is null || _selected?.Key == row.Key) return;
        ApplySelectedGame(row, selectRecommended: true);
        SetStatus(F("status.selected_game", ("game", row.Name)));
    }

    void ApplySelectedGame(GameEntry? row, bool selectRecommended)
    {
        CancelGameWait();
        _requestGeneration++;
        _selected = row;
        _searchQuery = "";
        _search.Value = "";
        _catalogMatches = [];
        _selectedMatchIndex = 0;
        _releases = [];
        _selectedRelease = null;
        _downloadedTrainerDir = null;
        _selectedRunning = false;

        if (row is not null && !_demoMode)
        {
            var downloads = TrainerDownload.ListDownloaded(row.Key).ToList();
            _downloaded = downloads;
            if (downloads.Count > 0)
            {
                _selectedRelease = downloads[0].Release;
                _downloadedTrainerDir = downloads[0].Dir;
            }
            _prefix = BuildPrefixState(row);
        }
        else if (row is null)
        {
            _downloaded = [];
            _prefix = PrefixViewState.Empty;
        }

        if (selectRecommended)
            _step = RecommendedStep();

        if (row is not null && !_demoMode)
            _ = ProbeRowAsync(row, allowAutoAdvance: selectRecommended);
    }

    [Command]
    void SelectStep(int step) => _step = (FlowStep)Math.Clamp(step, 0, 3);

    [Command]
    void DismissWarnings() => _warningsDismissed = true;

    // ---- Step 1: Search, releases, download, delete ----

    [Command]
    async void Search() => await SearchFlingAsync(refreshCatalog: false);

    [Command]
    async void RefreshCatalog() => await SearchFlingAsync(refreshCatalog: true);

    async Task SearchFlingAsync(bool refreshCatalog)
    {
        if (_busy || _demoMode) return;
        if (_selected is not { } game)
        {
            SetStatus(T("status.select_game_first"), attention: true);
            return;
        }
        var query = string.IsNullOrWhiteSpace(_searchQuery) ? game.Name : _searchQuery.Trim();
        try
        {
            if (_catalog is null || refreshCatalog)
            {
                if (_catalogLoading) return;
                _catalogLoading = true;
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
                }
            }

            var matches = FlingCatalog.Search(_catalog!, query).ToList();
            if (matches.Count == 0)
            {
                _catalogMatches = [];
                _selectedMatchIndex = 0;
                _releases = [];
                SetStatus(F("status.no_matches", ("query", query)));
                return;
            }

            var gen = ++_requestGeneration;
            _catalogMatches = matches;
            _selectedMatchIndex = 0;
            await LoadReleasesForEntryAsync(game, matches[0], gen);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException
            or FlingCatalog.CatalogFormatException or TrainerDownload.DownloadException or InvalidOperationException)
        {
            SetStatus(F("status.open_fling_manual", ("error", e.Message)), attention: true);
        }
    }

    [Command]
    void SelectCatalogMatch(int idx)
    {
        if (_busy || _demoMode) return;
        if (idx < 0 || idx >= _catalogMatches.Count || idx == _selectedMatchIndex) return;
        if (_selected is not { } game) return;
        _selectedMatchIndex = idx;
        var gen = ++_requestGeneration;
        _ = LoadReleasesForEntryAsync(game, _catalogMatches[idx], gen);
    }

    async Task LoadReleasesForEntryAsync(GameEntry game, CatalogEntry chosen, int generation)
    {
        SetStatus(F("status.fetching_releases", ("title", chosen.Title)));
        try
        {
            var body = await Task.Run(async () =>
            {
                var url = new Uri($"https://flingtrainer.com/wp-json/get_trainer_file_list/{chosen.Slug}");
                return await TrainerDownload.FetchTextBoundedAsync(
                    _http, url, TrainerDownload.MaxFileListBytes, TrainerDownload.IsSameFlingOrigin).ConfigureAwait(false);
            });
            var releases = TrainerDownload.BuildReleases(TrainerDownload.ParseFileList(body), chosen.PageUrl).ToList();
            if (_selected?.Key != game.Key || generation != _requestGeneration) return;
            _releases = releases;
            var first = releases.FirstOrDefault();
            _selectedRelease = first;
            if (first is not null)
            {
                var dir = TrainerDownload.TrainerDir(game.Key, first.DownloadUrl);
                _downloadedTrainerDir = TrainerDownload.TryReadRunnable(game.Key, dir, out _, out _, out _)
                    ? dir : null;
            }
            else
            {
                _downloadedTrainerDir = null;
            }
            SetStatus(releases.Count == 0
                ? F("status.no_standalone_zip_for", ("title", chosen.Title))
                : F("status.releases_found", ("count", releases.Count), ("title", chosen.Title), ("latest", first?.Label)));
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException
            or TrainerDownload.DownloadException or InvalidOperationException)
        {
            if (_selected?.Key == game.Key && generation == _requestGeneration)
                SetStatus(F("status.open_fling_manual", ("error", e.Message)), attention: true);
        }
    }

    [Command]
    void SelectRelease(int idx)
    {
        if (_busy || idx < 0 || idx >= _releases.Count) return;
        if (_selected is not { } game) return;
        var release = _releases[idx];
        _selectedRelease = release;
        var dir = TrainerDownload.TrainerDir(game.Key, release.DownloadUrl);
        _downloadedTrainerDir = TrainerDownload.TryReadRunnable(game.Key, dir, out _, out _, out _) ? dir : null;
    }

    [Command]
    void SelectDownloaded(int idx)
    {
        if (_busy || idx < 0 || idx >= _downloaded.Count) return;
        _selectedRelease = _downloaded[idx].Release;
        _downloadedTrainerDir = _downloaded[idx].Dir;
    }

    [Command]
    async void Download() => await DownloadSelectedAsync();

    async Task DownloadSelectedAsync()
    {
        if (_busy || _demoMode) return;
        if (_selected is not { } game || _selectedRelease is not { } release)
        {
            SetStatus(T("status.search_select_first"), attention: true);
            return;
        }
        var existingDir = TrainerDownload.TrainerDir(game.Key, release.DownloadUrl);
        if (TrainerDownload.TryReadRunnable(game.Key, existingDir, out _, out _, out _))
        {
            _downloadedTrainerDir = existingDir;
            SetStatus(F("status.already_downloaded", ("label", release.Label)));
            _step = RecommendedStep();
            return;
        }
        _busy = true;
        SetStatus(F("status.downloading", ("label", release.Label)));
        try
        {
            var dir = await Task.Run(() => TrainerDownload.DownloadAsync(_http, release, game.Key));
            if (_selected?.Key == game.Key)
            {
                _downloadedTrainerDir = dir;
                _downloaded = TrainerDownload.ListDownloaded(game.Key).ToList();
                SetStatus(F("status.downloaded", ("label", release.Label)));
                _step = RecommendedStep();
            }
        }
        catch (Exception e) when (e is TrainerDownload.DownloadException or IOException or InvalidDataException)
        {
            SetStatus(
                e is TrainerDownload.DownloadException { PageUrl: not null }
                    ? F("status.open_fling_manual", ("error", e.Message))
                    : e.Message,
                attention: true);
        }
        finally
        {
            _busy = false;
        }
    }

    [Command]
    void DeleteDownloaded(int idx)
    {
        if (_busy || _demoMode || _selected is not { } game) return;
        if (idx < 0 || idx >= _downloaded.Count) return;
        var download = _downloaded[idx];
        _confirm = new ConfirmState(
            T("confirm.delete.title"),
            F("confirm.delete.body", ("label", download.Record.Label), ("dir", download.Dir)),
            T("confirm.delete.button"),
            danger: true,
            confirmed: () =>
            {
                if (!TrainerDownload.DeleteDownloaded(game.Key, download.Dir, out var error))
                {
                    SetStatus(error, attention: true);
                    return;
                }
                if (_selected?.Key != game.Key) return;
                RefreshDownloadedAfterDelete(game);
                SetStatus(F("status.deleted_trainer", ("label", download.Record.Label)));
            });
    }

    [Command]
    void DeleteAllDownloaded()
    {
        if (_busy || _demoMode || _selected is not { } game) return;
        var items = _downloaded.ToList();
        if (items.Count == 0) return;
        _confirm = new ConfirmState(
            T("confirm.delete_all.title"),
            F("confirm.delete_all.body", ("count", items.Count), ("game", game.Name), ("dir", TrainerDownload.TrainersRoot(game.Key))),
            T("confirm.delete_all.button"),
            danger: true,
            confirmed: () =>
            {
                var failed = new List<string>();
                foreach (var d in items)
                {
                    if (!TrainerDownload.DeleteDownloaded(game.Key, d.Dir, out var err))
                        failed.Add($"{d.Record.Label}: {err}");
                }
                if (_selected?.Key != game.Key) return;
                RefreshDownloadedAfterDelete(game);
                SetStatus(failed.Count == 0
                        ? F("status.deleted_all_trainers", ("count", items.Count), ("game", game.Name))
                        : F("status.deleted_with_errors", ("errors", string.Join("; ", failed))),
                    attention: failed.Count > 0);
            });
    }

    void RefreshDownloadedAfterDelete(GameEntry game)
    {
        var list = TrainerDownload.ListDownloaded(game.Key).ToList();
        _downloaded = list;
        if (_downloadedTrainerDir is not null && list.All(d => d.Dir != _downloadedTrainerDir))
        {
            _downloadedTrainerDir = null;
            _selectedRelease = null;
        }
        if (_downloadedTrainerDir is null && list.Count > 0)
        {
            _selectedRelease = list[0].Release;
            _downloadedTrainerDir = list[0].Dir;
        }
    }

    // ---- Step 2: Prefix diagnostics & prepare prefix ----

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

    [Command]
    void PreparePrefix()
    {
        if (_busy || _demoMode || OperatingSystem.IsWindows()) return;
        if (_selected is not { } row) return;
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
                    _prefix = BuildPrefixState(row);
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

            var steam = steamGame;
            var prof = profile;
            var items = string.Join(", ", missing);
            _confirm = new ConfirmState(
                T("confirm.prepare.title"), body, T("confirm.prepare.button"), danger: false,
                confirmed: () => _ = PreparePrefixConfirmedAsync(row, steam, prof, items));
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException or PrefixPreparer.PrepareException)
        {
            SetStatus(e.Message, attention: true);
        }
    }

    async Task PreparePrefixConfirmedAsync(GameEntry row, SteamGame? steamGame, PrefixProfile? profile, string items)
    {
        _busy = true;
        _prepareRowKey = row.Key;
        SetStatus(F("status.preparing_prefix", ("items", items)));
        void Report(string stage) { if (!_disposed) Post(ShowStatusCommand(stage)); }
        try
        {
            var runner = new RealProcessRunner();
            var outcome = steamGame is not null
                ? await PrefixPreparer.PrepareSteamAsync(steamGame, SteamDiscovery.DefaultSteamRoot() ?? steamGame.SteamRoot, runner, Report)
                : await PrefixPreparer.PrepareLocalAsync(profile!, runner, Report);

            SetStatus(outcome.Message + (outcome.BackupPath is null ? "" : F("status.backup_suffix", ("path", outcome.BackupPath))),
                attention: !outcome.Ok);
            _prefix = BuildPrefixState(row);
            if (outcome.Ok && _selected?.Key == row.Key)
                _step = RecommendedStep();
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException or PrefixPreparer.PrepareException)
        {
            SetStatus(e.Message, attention: true);
        }
        finally
        {
            _busy = false;
            _prepareRowKey = null;
        }
    }

    // ---- Step 3: Start game & live running detection ----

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

    [Command]
    async void Probe()
    {
        _nextProbeAt = Now + 3;
        if (_probingRunning || _demoMode || _busy) return;
        if (_selected is { } row)
            await ProbeRowAsync(row, allowAutoAdvance: true);
    }

    async Task ProbeRowAsync(GameEntry row, bool allowAutoAdvance)
    {
        if (_probingRunning || _demoMode) return;
        _probingRunning = true;
        var key = row.Key;
        try
        {
            var running = await Task.Run(() => ResolveRowTarget(row).Ok);
            if (_selected?.Key == key && _selectedRunning != running)
            {
                var becameRunning = !_selectedRunning && running;
                _selectedRunning = running;
                if (becameRunning && allowAutoAdvance && _step == FlowStep.Game
                    && HasVerifiedTrainer() && _prefix.Ready)
                    _step = FlowStep.Launch;
            }
        }
        catch
        {
            // Read-only probe must never disturb UI.
        }
        finally
        {
            _probingRunning = false;
            // Selection moved on while probing: probe the new row now (master behavior).
            if (_selected is { } cur && cur.Key != key)
                _ = ProbeRowAsync(cur, allowAutoAdvance: true);
        }
    }

    void CancelGameWait()
    {
        if (_waitCts is null) return;
        try { _waitCts.Cancel(); } catch { }
        _waitCts.Dispose();
        _waitCts = null;
        _waitingForGame = false;
    }

    [Command]
    void CancelWait() => CancelGameWait();

    [Command]
    async void StartGame()
    {
        if (_selected is { } row)
            await StartGameAsync(row);
    }

    async Task StartGameAsync(GameEntry row)
    {
        if (_busy || _demoMode) return;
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
            _waitingForGame = true;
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

            _waitingForGame = false;
            if (_selected?.Key != key) return;
            if (result.Ok)
            {
                _selectedRunning = true;
                _prefix = BuildPrefixState(row);
                SetStatus(F("status.game_running", ("game", row.Name)));
                if (HasVerifiedTrainer() && _prefix.Ready)
                    _step = FlowStep.Launch;
            }
            else
            {
                SetStatus(result.Error, attention: !token.IsCancellationRequested);
            }
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or Win32Exception)
        {
            CancelGameWait();
            SetStatus(GameLaunch.FormatLaunchError(e), attention: true);
        }
    }

    // ---- Step 4: Run trainer (all safety gates + PrefixLock + dispatch recheck) ----

    [Command]
    async void PrimaryLaunch()
    {
        if (_busy) return;
        if (HasVerifiedTrainer()) await RunTrainerAsync();
        else if (_selectedRelease is not null) await DownloadSelectedAsync();
        else await SearchFlingAsync(refreshCatalog: false);
    }

    async Task RunTrainerAsync()
    {
        if (_busy || _demoMode) return;
        if (_selected is not { } row) return;
        if (_downloadedTrainerDir is not { } trainerDir || _selectedRelease is not { } selectedRelease)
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
        _busy = true;
        try
        {
            var resolved = await Task.Run(() => ResolveRowTarget(row));
            if (!resolved.Ok || resolved.Target is null)
            {
                SetStatus(resolved.Error.Length > 0 ? resolved.Error : T("status.start_game_in_prefix"), attention: true);
                return;
            }
            var runtime = OperatingSystem.IsWindows()
                ? WindowsPlatform.ReadWindowsRuntimeStatus()
                : ProtonRuntime.ReadRuntimeStatus(resolved.Target.PrefixCanonical);
            if (runtime.Unknown)
            {
                SetStatus(runtime.UnknownReason ?? T("status.registry_unreadable"), attention: true);
                return;
            }
            if (!runtime.Ready)
            {
                SetStatus(OperatingSystem.IsWindows()
                        ? F("status.missing_windows", ("items", string.Join(", ", runtime.Missing)))
                        : F("status.missing_prefix", ("items", string.Join(", ", runtime.Missing))),
                    attention: true);
                return;
            }

            var sandboxNote = T(OperatingSystem.IsWindows() ? "confirm.run.sandbox_windows" : "confirm.run.sandbox_linux");
            var targetLabel = T(OperatingSystem.IsWindows() ? "prefix.label.game_folder" : "prefix.label.prefix");
            _confirm = new ConfirmState(
                T("confirm.run.title"),
                F("confirm.run.body",
                    ("game", row.Name),
                    ("trainer", trainerExe),
                    ("source", selectedRelease.DownloadUrl),
                    ("targetLabel", targetLabel),
                    ("target", resolved.Target.PrefixCanonical),
                    ("sandboxNote", sandboxNote)),
                T("confirm.run.button"),
                danger: false,
                confirmed: () => _ = DispatchTrainerAsync(row, trainerDir, resolved),
                cancelled: () => SetStatus(T("status.trainer_cancelled")));
        }
        catch (Exception e) when (e is RunningTargetResolver.ResolutionException or TrainerDownload.DownloadException
            or InvalidOperationException or Win32Exception or IOException)
        {
            SetStatus(GameLaunch.FormatLaunchError(e), attention: true);
        }
        finally
        {
            _busy = false;
        }
    }

    async Task DispatchTrainerAsync(GameEntry row, string trainerDir, RowTarget resolved)
    {
        if (resolved.Target is null) return;
        var trainerExe = IOPath.Combine(trainerDir, "trainer.exe");
        _busy = true;
        try
        {
            using var prefixLock = OperatingSystem.IsWindows()
                ? null
                : PrefixLock.Acquire(resolved.Target!.PrefixCanonical);
            if (!TrainerDownload.TryReadRunnable(row.Key, trainerDir, out _, out _, out var dispatchError))
            {
                SetStatus(dispatchError, attention: true);
                return;
            }
            var rechecked = await Task.Run(() => ResolveRowTarget(row));
            if (!rechecked.Ok || rechecked.Target is null)
            {
                SetStatus(rechecked.Error.Length > 0 ? rechecked.Error : T("status.session_vanished"), attention: true);
                return;
            }
            if (rechecked.Target.PrefixCanonical != resolved.Target.PrefixCanonical
                || rechecked.Target.WineserverPid != resolved.Target.WineserverPid
                || rechecked.Target.ProtonDir != resolved.Target.ProtonDir)
            {
                SetStatus(T("status.session_changed"), attention: true);
                return;
            }
            var recheckedRuntime = OperatingSystem.IsWindows()
                ? WindowsPlatform.ReadWindowsRuntimeStatus()
                : ProtonRuntime.ReadRuntimeStatus(rechecked.Target.PrefixCanonical);
            if (!recheckedRuntime.Ready)
            {
                SetStatus(recheckedRuntime.Unknown
                    ? (recheckedRuntime.UnknownReason ?? T("status.registry_unreadable"))
                    : F("status.missing_runtimes", ("items", string.Join(", ", recheckedRuntime.Missing))),
                    attention: true);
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
            SetStatus(F("status.trainer_started", ("pid", child.Process.Id)));
        }
        catch (Exception e) when (e is RunningTargetResolver.ResolutionException or TrainerDownload.DownloadException
            or InvalidOperationException or Win32Exception or IOException)
        {
            SetStatus(GameLaunch.FormatLaunchError(e), attention: true);
        }
        finally
        {
            _busy = false;
        }
    }

    [Command]
    void OpenFlingPage()
    {
        if (_selected is null || _demoMode) return;
        var url = _selectedRelease?.PageUrl.ToString() ?? FlingCatalog.AllTrainersUrl;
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

    // ---- Confirm answers ----

    [Command]
    void ConfirmYes()
    {
        var prompt = _confirm;
        _confirm = null;
        prompt?.Confirmed?.Invoke();
    }

    [Command]
    void ConfirmNo()
    {
        var cancelled = _confirm?.Cancelled;
        _confirm = null;
        cancelled?.Invoke();
    }

    // ---- Add local game dialog ----

    [Command]
    void OpenAddGame()
    {
        if (_busy) return;
        if (!_demoMode)
        {
            try { _store = Library.Load(); }
            catch (Library.LibraryReadException ex) { SetStatus(ex.Message, attention: true); return; }
        }
        _agExe.Value = "";
        _agName.Value = "";
        _agRunningExe.Value = "";
        _agAdvancedOpen = false;
        _agProfileIndex = 0;
        _agProfileLabel.Value = "";
        _agOwnedMode = true;
        _agPrefixRoot.Value = "";
        _agProtonDir.Value = "";
        _agError = "";
        _agInstalledProtons = OperatingSystem.IsWindows() || _demoMode
            ? [
                ("Proton - Experimental", "/home/deck/.steam/steam/steamapps/common/Proton - Experimental"),
                ("GE-Proton9-25", "/home/deck/.steam/compatibilitytools.d/GE-Proton9-25"),
              ]
            : PrefixPreparer.DiscoverInstalledProtons().ToList();
        _addGameOpen = true;
    }

    [Command]
    void CloseAddGame() => _addGameOpen = false;

    [Command]
    void AddGameEdited() => _agError = "";

    PrefixProfile? SelectedExistingProfile()
    {
        var idx = _agProfileIndex - 1;
        return idx >= 0 && idx < _store.Profiles.Count ? _store.Profiles[idx] : null;
    }

    [Command]
    void SelectProfile(int idx) => _agProfileIndex = idx;

    [Command]
    void SetOwned(bool owned) => _agOwnedMode = owned;

    [Command]
    void PickProton(string path) => _agProtonDir.Value = path;

    [Command]
    void ToggleAdvanced() => _agAdvancedOpen = !_agAdvancedOpen;

    [Command]
    async void BrowseGameExe()
    {
        var path = await PickExeAsync(T("add_game.picker.game_exe"));
        if (path is null) return;
        _agExe.Value = path;
        if (string.IsNullOrWhiteSpace(_agName.Value))
            _agName.Value = LocalGameValidation.SuggestGameName(path);
        if (string.IsNullOrWhiteSpace(_agProfileLabel.Value) && !string.IsNullOrWhiteSpace(_agName.Value))
            _agProfileLabel.Value = _agName.Value.Trim();
        _agError = "";
    }

    [Command]
    async void BrowseRunningExe()
    {
        var path = await PickExeAsync(T("add_game.picker.running_exe"));
        if (path is null) return;
        _agRunningExe.Value = path;
        _agError = "";
    }

    [Command]
    async void BrowsePrefixFolder()
    {
        var path = await PickFolderAsync(T("add_game.picker.prefix"));
        if (path is null) return;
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
        _agError = "";
    }

    [Command]
    async void BrowseProtonFolder()
    {
        var path = await PickFolderAsync(T("add_game.picker.proton"));
        if (path is null) return;
        _agProtonDir.Value = path;
        _agError = "";
    }

    async Task<string?> PickExeAsync(string title)
    {
        var answer = await ShowFileDialog(new FileDialog
        {
            Kind = FileDialogKind.Open,
            Title = title,
            Filters = [new FileFilter(T("add_game.picker.filter_exe"), "exe;EXE")],
        });
        return answer.Path;
    }

    async Task<string?> PickFolderAsync(string title)
    {
        var answer = await ShowFileDialog(new FileDialog
        {
            Kind = FileDialogKind.Folder,
            Title = title,
        });
        return answer.Path;
    }

    [Command]
    async void SaveAddGame()
    {
        try
        {
            _agError = "";
            var name = _agName.Value.Trim();
            if (!LocalGameValidation.TryAbsoluteExe(_agExe.Value, out var exe, out var exeErr))
            {
                _agError = F("add_game.err.game_exe", ("error", exeErr));
                return;
            }
            if (name.Length == 0)
            {
                _agError = T("add_game.err.name_required");
                return;
            }
            var running = "";
            if (!string.IsNullOrWhiteSpace(_agRunningExe.Value))
            {
                if (!LocalGameValidation.TryAbsoluteExe(_agRunningExe.Value, out running, out var runErr))
                {
                    _agError = F("add_game.err.running_exe", ("error", runErr));
                    return;
                }
            }

            if (OperatingSystem.IsWindows())
            {
                _store.LocalGames.Add(new LocalGame { Id = Guid.NewGuid(), Name = name, GameExe = exe, RunningExe = running, ProfileId = Guid.Empty });
                Library.Save(_store);
                _addGameOpen = false;
                await RefreshLibraryAsync();
                return;
            }

            PrefixProfile profile;
            if (_agProfileIndex > 0 && _agProfileIndex - 1 < _store.Profiles.Count)
            {
                profile = _store.Profiles[_agProfileIndex - 1];
            }
            else
            {
                var label = _agProfileLabel.Value.Trim();
                if (label.Length == 0) label = name;
                var proton = _agProtonDir.Value.Trim();
                if (proton.Length == 0 || !IOPath.IsPathRooted(proton) || !Directory.Exists(proton)
                    || !File.Exists(IOPath.Combine(proton, "proton")))
                {
                    _agError = T("status.choose_proton_dir");
                    return;
                }
                proton = LinuxProcess.Canonical(proton) ?? IOPath.GetFullPath(proton).TrimEnd('/');
                var owned = _agOwnedMode;
                var id = Guid.NewGuid();
                string prefix;
                if (owned)
                {
                    prefix = Library.OwnedPrefixRoot(id);
                }
                else if (!LocalGameValidation.TryNormalizeExistingPrefix(_agPrefixRoot.Value.Trim(), out prefix, out var pErr))
                {
                    _agError = pErr;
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
                        _agError = F("add_game.err.proton_conflict", ("proton", same.ProtonDir));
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
            _addGameOpen = false;
            await RefreshLibraryAsync();
        }
        catch (Exception ex)
        {
            _agError = ex.Message;
        }
    }

    // ---- Demo data for headless screenshot verification ----

    void LoadDemoData(FlowStep initialStep, string? initialModal)
    {
        var g1 = new GameEntry(new GameId.Steam(1332010), "Stray", "Steam");
        var g2 = new GameEntry(new GameId.Steam(1245620), "ELDEN RING", "Steam");
        var g3 = new GameEntry(new GameId.Faugus("cyberpunk", "Cyberpunk 2077", "/games/cp.exe", "/pfx/cp", false), "Cyberpunk 2077", "Faugus");
        var g4 = new GameEntry(new GameId.Local(Guid.NewGuid()), "Hades II", "Local", Hidden: true);

        _allGames = [g1, g2, g3, g4];
        _selected = g1;
        _selectedRunning = true;
        _step = initialStep;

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
        _releases = [rel1, rel2];
        _selectedRelease = rel1;
        _downloadedTrainerDir = "/home/deck/.local/share/fling-launcher/trainers/steam-1332010/abc123";
        _downloaded =
        [
            new TrainerDownload.DownloadedTrainer(
                _downloadedTrainerDir,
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
        _prefix = new PrefixViewState(
            PrefixPath: "/home/deck/.steam/steam/steamapps/compatdata/1332010/pfx",
            ProtonPath: "/home/deck/.steam/steam/steamapps/common/Proton - Experimental",
            DotNetLabel: T("prefix.indicator.present"), DotNetOk: true, DotNetWarn: false,
            VcLabel: T("prefix.indicator.present"), VcOk: true, VcWarn: false,
            BadgeLabel: T("prefix.badge.ready"), BadgeOk: true, BadgeWarn: false,
            Summary: T("step.prefix.sub.ready"),
            DiagText: T("prefix.diag.faugus_ready"),
            Ready: true, NeedsFirstLaunch: false, CanPrepare: false);
        _status = F("status.games_loaded", ("count", VisibleGames().Count));

        if (string.Equals(initialModal, "addgame", StringComparison.OrdinalIgnoreCase))
            OpenAddGame();
        else if (string.Equals(initialModal, "confirm", StringComparison.OrdinalIgnoreCase))
        {
            _confirm = new ConfirmState(
                T("confirm.run.title"),
                F("confirm.run.body",
                    ("game", g1.Name),
                    ("trainer", $"{_downloadedTrainerDir}/trainer.exe"),
                    ("source", rel1.DownloadUrl),
                    ("targetLabel", T("prefix.label.prefix")),
                    ("target", _prefix.PrefixPath),
                    ("sandboxNote", T("confirm.run.sandbox_linux"))),
                T("confirm.run.button"),
                danger: false,
                confirmed: null,
                cancelled: null);
        }
    }
}
