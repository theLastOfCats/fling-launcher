using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using FlingLauncher.Linux;
using FlingLauncher.Windows;
using IOPath = System.IO.Path;

namespace FlingLauncher.Services;

/// <summary>What a shell collected in its add-game form. Validation and persistence live in
/// <see cref="Workbench.AddLocalGameAsync"/>; the shell only gathers fields and shows the error.</summary>
public sealed record AddLocalGameRequest(
    string ExePath,
    string Name,
    string RunningExe,
    int ExistingProfileIndex,
    string ProfileLabel,
    bool OwnedMode,
    string ExistingPrefix,
    string ProtonDir);

public sealed record AddLocalGameResult(bool Ok, string? Error);

/// <summary>Which action the step-4 primary button performs for the current state.</summary>
public enum PrimaryActionKind { Search, Download, RunTrainer }

/// <summary>The 4-step workbench orchestration behind one interface for every front-end shell:
/// library discovery, rail selection (generation-guarded), FLiNG search/releases/download, prefix
/// diagnostics and preparation, live running detection, and the trainer-dispatch safety gates.
/// Shells are adapters: they render this state, forward user actions, answer
/// <see cref="ConfirmRequest"/>s with their own modal mechanics, and marshal worker-thread status
/// posts through the posted-status callback. Disk/network work runs off the caller's thread and
/// completions apply only when the selected game and request generation still match.</summary>
public sealed class Workbench : INotifyPropertyChanged, IDisposable
{
    readonly HttpClient _http;
    readonly ProcessHost _processHost;
    readonly Func<ConfirmRequest, Task<bool>> _confirmAsync;
    readonly Action<string, bool>? _postedStatus;
    bool _demo;

    // Library & rail
    LibraryStore _store = new();
    SteamScan? _steamScan;
    IReadOnlyList<SteamGame>? _steamGames;
    FaugusScan? _faugusScan;
    bool _libraryLoadFailed;
    int _requestGeneration;

    // Step 1: Trainer search, releases, downloaded
    IReadOnlyList<CatalogEntry>? _catalog;
    bool _catalogLoading;

    // Step 3: game wait
    CancellationTokenSource? _waitCts;
    bool _probingRunning;
    string? _prepareRowKey;

    public Workbench(HttpClient http, ProcessHost processHost,
        Func<ConfirmRequest, Task<bool>> confirmAsync,
        Action<string, bool>? postedStatus = null)
    {
        _http = http;
        _processHost = processHost;
        _confirmAsync = confirmAsync;
        _postedStatus = postedStatus;
        _processHost.Exited += OnChildExited;
    }

    public void Dispose()
    {
        _processHost.Exited -= OnChildExited;
        CancelGameWait();
    }

    // ---- Observable state (shells render from this; INotifyPropertyChanged for binding shells) ----

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Raised after every state mutation batch. Non-binding shells re-render from it.</summary>
    public event Action? Changed;

    void RaiseChanged()
    {
        Changed?.Invoke();
    }

    void Notify(string property)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
        RaiseChanged();
    }

    public ObservableCollection<GameRow> Rows { get; } = [];
    public ObservableCollection<GameRow> RailRows { get; } = [];
    public ObservableCollection<CatalogEntry> CatalogMatches { get; } = [];
    public ObservableCollection<Release> Releases { get; } = [];
    public ObservableCollection<TrainerDownload.DownloadedTrainer> Downloaded { get; } = [];

    GameRow? _selected;
    public GameRow? Selected
    {
        get => _selected;
        private set { if (_selected != value) { _selected = value; Notify(nameof(Selected)); } }
    }

    bool _showHidden;
    public bool ShowHidden
    {
        get => _showHidden;
        private set { if (_showHidden != value) { _showHidden = value; Notify(nameof(ShowHidden)); } }
    }

    string _searchText = "";
    public string SearchText
    {
        get => _searchText;
        set { if (_searchText != value) { _searchText = value; Notify(nameof(SearchText)); } }
    }

    string _statusLine = Localization.T("status.select_game");
    public string StatusLine
    {
        get => _statusLine;
        private set { if (_statusLine != value) { _statusLine = value; Notify(nameof(StatusLine)); } }
    }

    bool _statusAttention;
    public bool StatusAttention
    {
        get => _statusAttention;
        private set { if (_statusAttention != value) { _statusAttention = value; Notify(nameof(StatusAttention)); } }
    }

    FlowStep _step = FlowStep.Trainer;
    public FlowStep Step
    {
        get => _step;
        set { if (_step != value) { _step = value; Notify(nameof(Step)); } }
    }

    bool _busy;
    public bool Busy
    {
        get => _busy;
        private set
        {
            if (_busy == value) return;
            _busy = value;
            Notify(nameof(Busy));
            Notify(nameof(Working));
        }
    }

    public bool Working => _busy || _catalogLoading || _waitingForGame;

    bool _waitingForGame;
    public bool WaitingForGame
    {
        get => _waitingForGame;
        private set
        {
            if (_waitingForGame == value) return;
            _waitingForGame = value;
            Notify(nameof(WaitingForGame));
            Notify(nameof(Working));
        }
    }

    bool _selectedRunning;
    public bool SelectedRunning
    {
        get => _selectedRunning;
        private set { if (_selectedRunning != value) { _selectedRunning = value; Notify(nameof(SelectedRunning)); } }
    }

    PrefixViewState _prefix = PrefixViewState.Empty;
    public PrefixViewState Prefix
    {
        get => _prefix;
        private set { if (!ReferenceEquals(_prefix, value)) { _prefix = value; Notify(nameof(Prefix)); } }
    }

    Release? _selectedRelease;
    public Release? SelectedRelease
    {
        get => _selectedRelease;
        private set { if (_selectedRelease != value) { _selectedRelease = value; Notify(nameof(SelectedRelease)); } }
    }

    string? _downloadedTrainerDir;
    public string? DownloadedTrainerDir
    {
        get => _downloadedTrainerDir;
        private set { if (_downloadedTrainerDir != value) { _downloadedTrainerDir = value; Notify(nameof(DownloadedTrainerDir)); } }
    }

    int _selectedMatchIndex;
    public int SelectedMatchIndex
    {
        get => _selectedMatchIndex;
        private set { if (_selectedMatchIndex != value) { _selectedMatchIndex = value; Notify(nameof(SelectedMatchIndex)); } }
    }

    public IReadOnlyList<PrefixProfile> Profiles => _store.Profiles;
    public LibraryStore Store => _store;
    public List<string> Warnings { get; private set; } = [];

    bool _warningsDismissed;
    public bool WarningsDismissed => _warningsDismissed;

    public void DismissWarnings()
    {
        if (_warningsDismissed) return;
        _warningsDismissed = true;
        RaiseChanged();
    }

    void SetStatus(string text, bool attention = false)
    {
        StatusLine = text;
        StatusAttention = attention;
    }

    /// <summary>Applies a status delivered through the posted-status callback on the shell's UI
    /// thread (process-exit and prepare-progress posts).</summary>
    public void ApplyPostedStatus(string text, bool attention = false)
    {
        SetStatus(text, attention);
        RaiseChanged();
    }

    /// <summary>Status arriving from a worker thread (process exit, prepare progress): marshaled
    /// through the shell's posted-status callback when one is set, applied directly otherwise.
    /// Prepare progress is dropped when the selected game moved on.</summary>
    void PostStatus(string text, bool attention = false, bool prepareProgress = false)
    {
        if (prepareProgress && (_prepareRowKey is null || _selected?.Key != _prepareRowKey)) return;
        if (_postedStatus is { } post)
            post(text, attention);
        else
            SetStatus(text, attention);
    }

    void OnChildExited(ProcessHost.RunningChild child, int code)
    {
        if (child.Role != "Trainer") return;
        var tail = _processHost.Tail(child, 5);
        PostStatus(
            code == 0 || tail.Length == 0
                ? Localization.F("status.trainer_exited", ("code", code))
                : Localization.F("status.trainer_exited_tail", ("code", code), ("tail", tail)),
            attention: code != 0);
    }

    static string T(string key) => Localization.T(key);

    static string F(string key, params (string Name, object? Value)[] args) =>
        Localization.F(key, args);

    // ---- Derived state ----

    public bool HasVerifiedTrainer()
    {
        if (_demo)
            return DownloadedTrainerDir is not null && SelectedRelease is not null;
        return _selected is { } sel
            && DownloadedTrainerDir is { } dir
            && TrainerDownload.TryReadRunnable(sel.Key, dir, out _, out _, out _);
    }

    public bool IsAllReady() =>
        _selected is not null
        && HasVerifiedTrainer()
        && Prefix.Ready
        && SelectedRunning;

    public FlowStep RecommendedStep()
    {
        if (_selected is null) return FlowStep.Trainer;
        if (!HasVerifiedTrainer()) return FlowStep.Trainer;
        if (Prefix.NeedsFirstLaunch) return FlowStep.Game;
        if (!Prefix.Ready && Prefix.CanPrepare) return FlowStep.Prefix;
        if (!SelectedRunning) return FlowStep.Game;
        return FlowStep.Launch;
    }

    public PrimaryActionKind PrimaryAction() =>
        HasVerifiedTrainer() ? PrimaryActionKind.RunTrainer
        : SelectedRelease is not null ? PrimaryActionKind.Download
        : PrimaryActionKind.Search;

    public int HiddenCount() => Rows.Count(g => g.Hidden);

    // ---- Library discovery ----

    public async Task RefreshLibraryAsync()
    {
        if (Busy || _demo) return;
        SetStatus(T("status.reading_library"));
        var faugusTask = Task.Run(() => FaugusImport.ReadRows());
        var steamRoot = SteamDiscovery.DefaultSteamRoot();
        var steamTask = Task.Run(() => SteamDiscovery.Discover(steamRoot));
        var storeTask = Task.Run(() => Library.Load());

        string? libraryError = null;
        try
        {
            _store = await storeTask.ConfigureAwait(false);
            _libraryLoadFailed = false;
        }
        catch (Library.LibraryReadException ex)
        {
            _libraryLoadFailed = true;
            _store = new LibraryStore();
            libraryError = ex.Message;
        }

        var faugus = await faugusTask.ConfigureAwait(false);
        var scan = await steamTask.ConfigureAwait(false);

        ApplyLibrary(_store, faugus, scan, selectRecommended: true);
        var warnList = new List<string>();
        if (_steamScan?.Warnings is { Count: > 0 } sw) warnList.AddRange(sw);
        if (_faugusScan?.Warnings is { Count: > 0 } fw) warnList.AddRange(fw);
        Warnings = warnList;
        if (warnList.Count > 0) _warningsDismissed = false;

        if (libraryError is not null)
            SetStatus(libraryError, attention: true);
        else
            SetStatus(F("status.games_loaded", ("count", RailRows.Count)));
        RaiseChanged();
    }

    /// <summary>Rebuilds rows from local games, Faugus imports and the Steam scan (each section
    /// sorted case-insensitively by name then ID), keeping selection by GameId; a vanished
    /// selection falls back to the first visible row. Internal seam for tests.</summary>
    internal void ApplyLibrary(LibraryStore store, FaugusScan? faugus, SteamScan steam, bool selectRecommended = true)
    {
        _store = store;
        _faugusScan = faugus;
        _steamScan = steam;
        _steamGames = steam.Games;
        var previousKey = Selected?.Key;
        var hidden = (_store.HiddenGameKeys ?? []).ToHashSet(StringComparer.Ordinal);
        var rows = new List<GameRow>();
        foreach (var game in _store.LocalGames.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ThenBy(g => g.Id))
        {
            var id = new GameId.Local(game.Id);
            rows.Add(new GameRow(id, game.Name, "Local", "", hidden.Contains(id.DiskKey)));
        }
        if (_faugusScan is not null)
        {
            foreach (var row in _faugusScan.Rows.Where(r => r.Importable)
                         .OrderBy(r => r.Title, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.GameId))
            {
                var id = new GameId.Faugus(row.GameId!, row.Title!, row.Path!, row.Prefix ?? "", row.DisableUmu);
                rows.Add(new GameRow(id, row.Title!, "Faugus", "", hidden.Contains(id.DiskKey)));
            }
        }
        if (_steamGames is not null)
        {
            foreach (var game in _steamGames.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ThenBy(g => g.AppId))
            {
                var id = new GameId.Steam(game.AppId);
                rows.Add(new GameRow(id, game.Name, "Steam", "", hidden.Contains(id.DiskKey)));
            }
        }
        Rows.Clear();
        foreach (var row in rows) Rows.Add(row);
        RebuildRailRows();
        var next = (previousKey is null ? null : RailRows.FirstOrDefault(r => r.Key == previousKey))
            ?? RailRows.FirstOrDefault();
        ApplySelectedGame(next, selectRecommended);
        if (next is null)
        {
            SetStatus(Rows.Count > 0 && !ShowHidden
                ? T("status.all_hidden")
                : T("status.add_game_to_begin"));
        }
        else if (previousKey != next.Key)
        {
            SetStatus(F("status.selected_game", ("game", next.Name)));
        }
    }

    void RebuildRailRows()
    {
        RailRows.Clear();
        foreach (var row in Rows)
            if (ShowHidden || !row.Hidden) RailRows.Add(row);
    }

    public void SetShowHidden(bool show)
    {
        ShowHidden = show;
        RebuildRailRows();
        var prevKey = _selected?.Key;
        var next = (prevKey is null ? null : RailRows.FirstOrDefault(r => r.Key == prevKey))
            ?? RailRows.FirstOrDefault();
        ApplySelectedGame(next, selectRecommended: true);
        RaiseChanged();
    }

    public void SetHidden(GameRow row, bool hide)
    {
        if (Busy || _demo) return;
        if (_libraryLoadFailed)
        {
            SetStatus(T("status.malformed_library_hidden"), attention: true);
            return;
        }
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
        ApplyLibrary(_store, _faugusScan, _steamScan ?? new SteamScan(), selectRecommended: true);
        SetStatus(hide
            ? F("status.game_hidden", ("game", row.Name))
            : F("status.game_unhidden", ("game", row.Name)));
        RaiseChanged();
    }

    // ---- Selection ----

    /// <summary>Reloads the library store from disk (add-game dialogs edit against it). Returns false
    /// with an attention status when the file is malformed — it is left untouched, never overwritten.</summary>
    public bool ReloadStore()
    {
        try
        {
            _store = Library.Load();
            _libraryLoadFailed = false;
            RaiseChanged();
            return true;
        }
        catch (Library.LibraryReadException ex)
        {
            _libraryLoadFailed = true;
            SetStatus(ex.Message, attention: true);
            return false;
        }
    }

    /// <summary>Selects a rail row: cancels any game wait, bumps the request generation (stale
    /// search/release/download results for the previous game are dropped), resets search state,
    /// loads cached downloads and prefix diagnostics, and probes running state.</summary>
    public void Select(GameRow? row, bool selectRecommended = true, bool announceSelection = false)
    {
        var previousKey = Selected?.Key;
        CancelGameWait();
        _requestGeneration++;
        Selected = row;
        if (announceSelection && row is not null && previousKey != row.Key)
            SetStatus(F("status.selected_game", ("game", row.Name)));
        SearchText = "";
        CatalogMatches.Clear();
        SelectedMatchIndex = 0;
        Releases.Clear();
        SelectedRelease = null;
        DownloadedTrainerDir = null;
        SelectedRunning = false;

        if (row is not null && !_demo)
        {
            var downloads = TrainerDownload.ListDownloaded(row.Key).ToList();
            ApplyDownloaded(row, downloads);
            if (downloads.Count > 0)
            {
                SelectedRelease = downloads[0].Release;
                DownloadedTrainerDir = downloads[0].Dir;
            }
            Prefix = BuildPrefixState(row);
        }
        else if (row is null)
        {
            Downloaded.Clear();
            Prefix = PrefixViewState.Empty;
        }

        if (selectRecommended)
            Step = RecommendedStep();

        if (row is not null && !_demo)
            _ = ProbeRunningAsync(row, allowAutoAdvance: selectRecommended);
        RaiseChanged();
    }

    void ApplySelectedGame(GameRow? row, bool selectRecommended) => Select(row, selectRecommended);

    /// <summary>Applies the selected game's cached trainers; results for another game are dropped.
    /// Internal seam for tests (generation/key guard pinning).</summary>
    internal void ApplyDownloaded(GameRow forRow, IReadOnlyList<TrainerDownload.DownloadedTrainer> downloads)
    {
        if (Selected?.Key != forRow.Key) return;
        Downloaded.Clear();
        foreach (var download in downloads) Downloaded.Add(download);
    }

    internal void ApplyCatalogMatches(GameRow forRow, int generation, IReadOnlyList<CatalogEntry> matches)
    {
        if (Selected?.Key != forRow.Key || generation != _requestGeneration) return;
        CatalogMatches.Clear();
        foreach (var match in matches) CatalogMatches.Add(match);
    }

    internal void ApplyReleases(GameRow forRow, int generation, IReadOnlyList<Release>? found, string error)
    {
        if (Selected?.Key != forRow.Key || generation != _requestGeneration) return;
        Releases.Clear();
        if (error.Length > 0)
        {
            SetStatus(error, attention: true);
        }
        else
        {
            foreach (var release in found ?? []) Releases.Add(release);
            SetStatus(found is { Count: > 0 }
                ? F("status.releases_for", ("count", found.Count), ("game", forRow.Name))
                : T("status.no_standalone_zip"));
        }
        RaiseChanged();
    }

    internal int NextGeneration() => ++_requestGeneration;

    public void ClearSearch()
    {
        SearchText = "";
        RaiseChanged();
    }

    /// <summary>Cancels the pending release/downloaded selection, keeping cached lists available.</summary>
    public void ClearSelection()
    {
        SelectedRelease = null;
        DownloadedTrainerDir = null;
        RaiseChanged();
    }

    /// <summary>Escape semantics shared by shells: clear a non-empty search first, otherwise cancel
    /// the pending release/downloaded selection (cached lists stay available).</summary>
    public void Escape()
    {
        if (SearchText.Length > 0)
        {
            SearchText = "";
        }
        else
        {
            SelectedRelease = null;
            DownloadedTrainerDir = null;
        }
        RaiseChanged();
    }

    public void SelectRelease(Release? release)
    {
        if (Busy) return;
        if (_selected is not { } game || release is null) return;
        SelectedRelease = release;
        var dir = TrainerDownload.TrainerDir(game.Key, release.DownloadUrl);
        DownloadedTrainerDir = TrainerDownload.TryReadRunnable(game.Key, dir, out _, out _, out _) ? dir : null;
        RaiseChanged();
    }

    public void SelectDownloaded(TrainerDownload.DownloadedTrainer download)
    {
        if (Busy) return;
        SelectedRelease = download.Release;
        DownloadedTrainerDir = download.Dir;
        RaiseChanged();
    }

    // ---- Step 1: Search, releases, download, delete ----

    public async Task SearchAsync(bool refreshCatalog)
    {
        if (Busy || _demo) return;
        if (_selected is not { } game)
        {
            SetStatus(T("status.select_game_first"), attention: true);
            return;
        }
        var query = string.IsNullOrWhiteSpace(SearchText) ? game.Name : SearchText;
        try
        {
            if (_catalog is null || refreshCatalog)
            {
                if (_catalogLoading) return;
                _catalogLoading = true;
                Notify(nameof(Working));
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
                    }).ConfigureAwait(false);
                }
                finally
                {
                    _catalogLoading = false;
                    Notify(nameof(Working));
                }
            }

            var matches = FlingCatalog.Search(_catalog!, query).ToList();
            if (matches.Count == 0)
            {
                CatalogMatches.Clear();
                SelectedMatchIndex = 0;
                Releases.Clear();
                SetStatus(F("status.no_matches", ("query", query)));
                RaiseChanged();
                return;
            }

            var generation = NextGeneration();
            ApplyCatalogMatches(game, generation, matches);
            SelectedMatchIndex = 0;
            await LoadReleasesForEntryAsync(game, matches[0], generation).ConfigureAwait(false);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException
            or FlingCatalog.CatalogFormatException or TrainerDownload.DownloadException or InvalidOperationException)
        {
            SetStatus(F("status.open_fling_manual", ("error", e.Message)), attention: true);
        }
    }

    public void SelectCatalogMatch(int idx)
    {
        if (Busy || _demo) return;
        if (idx < 0 || idx >= CatalogMatches.Count || idx == SelectedMatchIndex) return;
        if (_selected is not { } game) return;
        SelectedMatchIndex = idx;
        var generation = NextGeneration();
        _ = LoadReleasesForEntryAsync(game, CatalogMatches[idx], generation);
    }

    async Task LoadReleasesForEntryAsync(GameRow game, CatalogEntry chosen, int generation)
    {
        Notify(nameof(Working));
        try
        {
            SetStatus(F("status.fetching_releases", ("title", chosen.Title)));
            var body = await Task.Run(async () =>
            {
                var url = new Uri($"https://flingtrainer.com/wp-json/get_trainer_file_list/{chosen.Slug}");
                return await TrainerDownload.FetchTextBoundedAsync(
                    _http, url, TrainerDownload.MaxFileListBytes, TrainerDownload.IsSameFlingOrigin).ConfigureAwait(false);
            }).ConfigureAwait(false);
            var releases = TrainerDownload.BuildReleases(TrainerDownload.ParseFileList(body), chosen.PageUrl).ToList();
            if (_selected?.Key != game.Key || generation != _requestGeneration) return;
            ApplyReleases(game, generation, releases, "");
            SelectedRelease = releases.FirstOrDefault();
            DownloadedTrainerDir = null;
            if (SelectedRelease is not null)
            {
                var dir = TrainerDownload.TrainerDir(game.Key, SelectedRelease.DownloadUrl);
                if (TrainerDownload.TryReadRunnable(game.Key, dir, out _, out _, out _))
                    DownloadedTrainerDir = dir;
            }
            SetStatus(releases.Count == 0
                ? F("status.no_standalone_zip_for", ("title", chosen.Title))
                : F("status.releases_found", ("count", releases.Count), ("title", chosen.Title), ("latest", SelectedRelease?.Label)));
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException
            or TrainerDownload.DownloadException or InvalidOperationException)
        {
            if (_selected?.Key == game.Key && generation == _requestGeneration)
                SetStatus(F("status.open_fling_manual", ("error", e.Message)), attention: true);
        }
        finally
        {
            Notify(nameof(Working));
            RaiseChanged();
        }
    }

    public async Task DownloadAsync()
    {
        if (Busy || _demo) return;
        if (_selected is not { } game || SelectedRelease is not { } release)
        {
            SetStatus(T("status.search_select_first"), attention: true);
            return;
        }
        var existingDir = TrainerDownload.TrainerDir(game.Key, release.DownloadUrl);
        if (TrainerDownload.TryReadRunnable(game.Key, existingDir, out _, out _, out _))
        {
            DownloadedTrainerDir = existingDir;
            SetStatus(F("status.already_downloaded", ("label", release.Label)));
            Step = RecommendedStep();
            RaiseChanged();
            return;
        }
        Busy = true;
        SetStatus(F("status.downloading", ("label", release.Label)));
        try
        {
            var dir = await Task.Run(() => TrainerDownload.DownloadAsync(_http, release, game.Key)).ConfigureAwait(false);
            if (_selected?.Key == game.Key)
            {
                DownloadedTrainerDir = dir;
                ApplyDownloaded(game, TrainerDownload.ListDownloaded(game.Key));
                SetStatus(F("status.downloaded", ("label", release.Label)));
                Step = RecommendedStep();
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
            Busy = false;
            RaiseChanged();
        }
    }

    public async Task DeleteDownloadedAsync(TrainerDownload.DownloadedTrainer download)
    {
        if (Busy || _demo || _selected is not { } game) return;
        Busy = true;
        try
        {
            if (!await _confirmAsync(new ConfirmRequest(
                    T("confirm.delete.title"),
                    F("confirm.delete.body", ("label", download.Record.Label), ("dir", download.Dir)),
                    T("confirm.delete.button"),
                    Danger: true)).ConfigureAwait(false))
                return;
            if (!TrainerDownload.DeleteDownloaded(game.Key, download.Dir, out var error))
            {
                SetStatus(error, attention: true);
                return;
            }
            if (_selected?.Key != game.Key) return;
            RefreshDownloadedAfterDelete(game);
            SetStatus(F("status.deleted_trainer", ("label", download.Record.Label)));
        }
        finally
        {
            Busy = false;
            RaiseChanged();
        }
    }

    public async Task DeleteAllDownloadedAsync()
    {
        if (Busy || _demo || _selected is not { } game) return;
        var items = Downloaded.ToList();
        if (items.Count == 0) return;
        Busy = true;
        try
        {
            if (!await _confirmAsync(new ConfirmRequest(
                    T("confirm.delete_all.title"),
                    F("confirm.delete_all.body", ("count", items.Count), ("game", game.Name), ("dir", TrainerDownload.TrainersRoot(game.Key))),
                    T("confirm.delete_all.button"),
                    Danger: true)).ConfigureAwait(false))
                return;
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
        }
        finally
        {
            Busy = false;
            RaiseChanged();
        }
    }

    void RefreshDownloadedAfterDelete(GameRow game)
    {
        var list = TrainerDownload.ListDownloaded(game.Key).ToList();
        ApplyDownloaded(game, list);
        if (DownloadedTrainerDir is not null && list.All(d => d.Dir != DownloadedTrainerDir))
        {
            DownloadedTrainerDir = null;
            SelectedRelease = null;
        }
        if (DownloadedTrainerDir is null && list.Count > 0)
        {
            SelectedRelease = list[0].Release;
            DownloadedTrainerDir = list[0].Dir;
        }
        RaiseChanged();
    }

    // ---- Step 2: Prefix diagnostics & prepare ----

    static string? ResolveFaugusProton(string faugusPrefix) =>
        PrefixPreparer.ProtonDirFromConfigInfo(faugusPrefix)
        ?? PrefixPreparer.ProtonDirFromConfigInfo(IOPath.GetDirectoryName(faugusPrefix.TrimEnd('/')) ?? "");

    public PrefixViewState BuildPrefixState(GameRow sel)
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

    /// <summary>Rebuilds prefix diagnostics for the current selection (e.g. after a language switch).</summary>
    public void RefreshPrefixState()
    {
        if (_selected is { } sel && !_demo)
            Prefix = BuildPrefixState(sel);
        RaiseChanged();
    }

    public async Task PreparePrefixAsync()
    {
        if (Busy || _demo || OperatingSystem.IsWindows()) return;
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
                    Prefix = BuildPrefixState(row);
                    RaiseChanged();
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

            if (!await _confirmAsync(new ConfirmRequest(
                    T("confirm.prepare.title"), body, T("confirm.prepare.button"), Danger: false))
                    .ConfigureAwait(false))
                return;

            Busy = true;
            _prepareRowKey = row.Key;
            SetStatus(F("status.preparing_prefix", ("items", string.Join(", ", missing))));
            void Report(string stage) => PostStatus(stage, prepareProgress: true);
            try
            {
                var runner = new RealProcessRunner();
                var outcome = steamGame is not null
                    ? await PrefixPreparer.PrepareSteamAsync(steamGame,
                        SteamDiscovery.DefaultSteamRoot() ?? steamGame.SteamRoot, runner, Report).ConfigureAwait(false)
                    : await PrefixPreparer.PrepareLocalAsync(profile!, runner, Report).ConfigureAwait(false);

                SetStatus(outcome.Message + (outcome.BackupPath is null ? "" : F("status.backup_suffix", ("path", outcome.BackupPath))),
                    attention: !outcome.Ok);
                Prefix = BuildPrefixState(row);
                if (outcome.Ok && _selected?.Key == row.Key)
                    Step = RecommendedStep();
            }
            finally
            {
                Busy = false;
                _prepareRowKey = null;
                RaiseChanged();
            }
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException
            or PrefixPreparer.PrepareException)
        {
            SetStatus(e.Message, attention: true);
        }
    }

    // ---- Step 3: Start game & live running detection ----

    public RowTarget ResolveRowTarget(GameRow row)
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

    /// <summary>One live-running probe for the selected row (coalesced; re-probes a row selected
    /// while a probe was in flight, matching the Avalonia shell).</summary>
    public async Task ProbeRunningAsync(GameRow row, bool allowAutoAdvance)
    {
        if (_probingRunning || _demo) return;
        _probingRunning = true;
        var key = row.Key;
        try
        {
            var running = await Task.Run(() => ResolveRowTarget(row).Ok).ConfigureAwait(false);
            if (_selected?.Key != key) return;
            if (SelectedRunning != running)
            {
                var becameRunning = !SelectedRunning && running;
                SelectedRunning = running;
                if (becameRunning && allowAutoAdvance && Step == FlowStep.Game
                    && HasVerifiedTrainer() && Prefix.Ready)
                    Step = FlowStep.Launch;
            }
        }
        catch
        {
            // Read-only probe must never disturb UI.
        }
        finally
        {
            _probingRunning = false;
            if (_selected is { } cur && cur.Key != key && !Busy)
                _ = ProbeRunningAsync(cur, allowAutoAdvance: true);
        }
    }

    /// <summary>Timer tick entry point: probes the selected row when idle.</summary>
    public async Task ProbeTickAsync()
    {
        if (_probingRunning || _demo || Busy) return;
        if (_selected is { } row)
            await ProbeRunningAsync(row, allowAutoAdvance: true).ConfigureAwait(false);
    }

    public void CancelGameWait()
    {
        if (_waitCts is null) return;
        try { _waitCts.Cancel(); } catch { }
        _waitCts.Dispose();
        _waitCts = null;
        WaitingForGame = false;
        RaiseChanged();
    }

    public async Task StartGameAsync()
    {
        if (Busy || _demo) return;
        if (_selected is not { } row) return;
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
            WaitingForGame = true;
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
            }).ConfigureAwait(false);

            WaitingForGame = false;
            if (_selected?.Key != key) { RaiseChanged(); return; }
            if (result.Ok)
            {
                SelectedRunning = true;
                Prefix = BuildPrefixState(row);
                SetStatus(F("status.game_running", ("game", row.Name)));
                if (HasVerifiedTrainer() && Prefix.Ready)
                    Step = FlowStep.Launch;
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
        RaiseChanged();
    }

    // ---- Step 4: Run trainer ----

    public async Task PrimaryLaunchAsync()
    {
        if (Busy) return;
        switch (PrimaryAction())
        {
            case PrimaryActionKind.RunTrainer:
                await RunTrainerAsync().ConfigureAwait(false);
                break;
            case PrimaryActionKind.Download:
                await DownloadAsync().ConfigureAwait(false);
                break;
            default:
                await SearchAsync(refreshCatalog: false).ConfigureAwait(false);
                break;
        }
    }

    public async Task RunTrainerAsync()
    {
        if (Busy || _demo) return;
        if (_selected is not { } row) return;
        if (DownloadedTrainerDir is not { } trainerDir || SelectedRelease is not { } selectedRelease)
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
        Busy = true;
        try
        {
            var (prepared, beginFailure) = await Task.Run(
                () => TrainerDispatch.Begin(row.Key, trainerDir, () => ResolveRowTarget(row)))
                .ConfigureAwait(false);
            if (beginFailure is not null)
            {
                SetDispatchFailure(beginFailure, isCommit: false);
                return;
            }

            var sandboxNote = T(OperatingSystem.IsWindows() ? "confirm.run.sandbox_windows" : "confirm.run.sandbox_linux");
            var targetLabel = T(OperatingSystem.IsWindows() ? "prefix.label.game_folder" : "prefix.label.prefix");
            var confirmed = await _confirmAsync(new ConfirmRequest(
                T("confirm.run.title"),
                F("confirm.run.body",
                    ("game", row.Name),
                    ("trainer", trainerExe),
                    ("source", selectedRelease.DownloadUrl),
                    ("targetLabel", targetLabel),
                    ("target", prepared!.Resolved.Target!.PrefixCanonical),
                    ("sandboxNote", sandboxNote)),
                T("confirm.run.button"),
                Danger: false)).ConfigureAwait(false);
            if (!confirmed)
            {
                SetStatus(T("status.trainer_cancelled"));
                return;
            }

            var outcome = await Task.Run(() => TrainerDispatch.Commit(
                prepared!,
                () => ResolveRowTarget(row),
                rechecked => BuildTrainerSpec(trainerExe, rechecked),
                spec => _processHost.Start(spec, role: "Trainer").Process.Id))
                .ConfigureAwait(false);
            if (!outcome.Ok)
            {
                SetDispatchFailure(outcome, isCommit: true);
                return;
            }
            SetStatus(F("status.trainer_started", ("pid", outcome.ProcessId)));
        }
        catch (Exception e) when (e is RunningTargetResolver.ResolutionException or TrainerDownload.DownloadException
            or InvalidOperationException or Win32Exception or IOException)
        {
            SetStatus(GameLaunch.FormatLaunchError(e), attention: true);
        }
        finally
        {
            Busy = false;
            RaiseChanged();
        }
    }

    void SetDispatchFailure(DispatchOutcome failure, bool isCommit)
    {
        switch (failure.Kind)
        {
            case DispatchFailure.TrainerNotRunnable:
                SetStatus(failure.Detail ?? "", attention: true);
                break;
            case DispatchFailure.ResolveFailed:
                SetStatus(
                    string.IsNullOrEmpty(failure.Detail)
                        ? T(isCommit ? "status.session_vanished" : "status.start_game_in_prefix")
                        : failure.Detail!,
                    attention: true);
                break;
            case DispatchFailure.RuntimeUnknown:
                SetStatus(failure.Detail ?? T("status.registry_unreadable"), attention: true);
                break;
            case DispatchFailure.RuntimeMissing:
                var items = string.Join(", ", failure.Missing ?? []);
                SetStatus(
                    isCommit
                        ? F("status.missing_runtimes", ("items", items))
                        : OperatingSystem.IsWindows()
                            ? F("status.missing_windows", ("items", items))
                            : F("status.missing_prefix", ("items", items)),
                    attention: true);
                break;
            case DispatchFailure.SessionChanged:
                SetStatus(T("status.session_changed"), attention: true);
                break;
            default:
                SetStatus(failure.Detail ?? "", attention: true);
                break;
        }
    }

    ProcessSpec BuildTrainerSpec(string trainerExe, RowTarget rechecked)
    {
        if (OperatingSystem.IsWindows())
            return GameLaunch.WindowsTrainerCommand(trainerExe,
                rechecked.GameCwd ?? rechecked.Target!.PrefixCanonical);
        if (rechecked.Steam is { } steam)
            return GameLaunch.SteamTrainerCommand(trainerExe, steam, rechecked.Target!,
                SteamDiscovery.DefaultSteamRoot() ?? steam.SteamRoot);
        return GameLaunch.LocalTrainerCommand(trainerExe, rechecked.Profile!, rechecked.GameCwd);
    }

    public void OpenFlingPage()
    {
        if (_selected is null || _demo) return;
        var url = SelectedRelease?.PageUrl.ToString() ?? FlingCatalog.AllTrainersUrl;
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

    // ---- Add local game ----

    /// <summary>Validates and persists a manually added local game (profile dedup by canonical
    /// prefix identity, owned-prefix allocation), then refreshes the library. Returns the first
    /// validation error for the shell to display; the store is saved only on success.</summary>
    public async Task<AddLocalGameResult> AddLocalGameAsync(AddLocalGameRequest req)
    {
        try
        {
            var name = req.Name.Trim();
            if (!LocalGameValidation.TryAbsoluteExe(req.ExePath, out var exe, out var exeErr))
                return new AddLocalGameResult(false, F("add_game.err.game_exe", ("error", exeErr)));
            if (name.Length == 0)
                return new AddLocalGameResult(false, T("add_game.err.name_required"));
            var running = "";
            if (!string.IsNullOrWhiteSpace(req.RunningExe)
                && !LocalGameValidation.TryAbsoluteExe(req.RunningExe, out running, out var runErr))
                return new AddLocalGameResult(false, F("add_game.err.running_exe", ("error", runErr)));

            var store = _store;
            if (OperatingSystem.IsWindows())
            {
                store.LocalGames.Add(new LocalGame
                {
                    Id = Guid.NewGuid(), Name = name, GameExe = exe, RunningExe = running, ProfileId = Guid.Empty,
                });
                Library.Save(store);
                await RefreshLibraryAsync().ConfigureAwait(false);
                return new AddLocalGameResult(true, null);
            }

            PrefixProfile profile;
            if (req.ExistingProfileIndex > 0 && req.ExistingProfileIndex - 1 < store.Profiles.Count)
            {
                profile = store.Profiles[req.ExistingProfileIndex - 1];
            }
            else
            {
                var label = req.ProfileLabel.Trim();
                if (label.Length == 0) label = name;
                var proton = req.ProtonDir.Trim();
                if (proton.Length == 0 || !IOPath.IsPathRooted(proton) || !Directory.Exists(proton)
                    || !File.Exists(IOPath.Combine(proton, "proton")))
                    return new AddLocalGameResult(false, T("status.choose_proton_dir"));
                proton = LinuxProcess.Canonical(proton) ?? IOPath.GetFullPath(proton).TrimEnd('/');
                var owned = req.OwnedMode;
                var id = Guid.NewGuid();
                string prefix;
                if (owned)
                {
                    prefix = Library.OwnedPrefixRoot(id);
                }
                else if (!LocalGameValidation.TryNormalizeExistingPrefix(req.ExistingPrefix.Trim(), out prefix, out var pErr))
                {
                    return new AddLocalGameResult(false, pErr);
                }

                var identity = Library.CanonicalPrefixIdentity(prefix);
                var same = identity is null ? null
                    : store.Profiles.FirstOrDefault(p => Library.CanonicalPrefixIdentity(p.PrefixRoot) == identity);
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
                        var idx = store.Profiles.FindIndex(p => p.Id == same.Id);
                        if (idx >= 0) store.Profiles[idx] = updated;
                        profile = updated;
                    }
                    else
                    {
                        return new AddLocalGameResult(false, F("add_game.err.proton_conflict", ("proton", same.ProtonDir)));
                    }
                }
                else
                {
                    profile = new PrefixProfile
                    {
                        Id = id, Label = label, PrefixRoot = prefix, ProtonDir = proton, Owned = owned,
                    };
                    store.Profiles.Add(profile);
                }
            }

            store.LocalGames.Add(new LocalGame
            {
                Id = Guid.NewGuid(), Name = name, GameExe = exe, RunningExe = running, ProfileId = profile.Id,
            });
            Library.Save(store);
            await RefreshLibraryAsync().ConfigureAwait(false);
            return new AddLocalGameResult(true, null);
        }
        catch (Exception ex)
        {
            return new AddLocalGameResult(false, ex.Message);
        }
    }

    // ---- Demo seeding (screenshot verification shells) ----

    /// <summary>Seeds the fake library used by headless screenshot verification and puts the
    /// workbench into demo mode, where every action is a no-op (mirrors the experiment shells).</summary>
    public void SeedDemoData(FlowStep initialStep)
    {
        _demo = true;
        var g1 = new GameRow(new GameId.Steam(1332010), "Stray", "Steam", "");
        var g2 = new GameRow(new GameId.Steam(1245620), "ELDEN RING", "Steam", "");
        var g3 = new GameRow(new GameId.Faugus("cyberpunk", "Cyberpunk 2077", "/games/cp.exe", "/pfx/cp", false), "Cyberpunk 2077", "Faugus", "");
        var g4 = new GameRow(new GameId.Local(Guid.NewGuid()), "Hades II", "Local", "", Hidden: true);

        Rows.Clear();
        foreach (var row in new[] { g1, g2, g3, g4 }) Rows.Add(row);
        RebuildRailRows();
        _selected = g1;
        Notify(nameof(Selected));
        SelectedRunning = true;
        Step = initialStep;

        var rel1 = new Release
        {
            Label = "Stray v1.0-v1.5 Plus 9 Trainer (Update 2024.08.15)",
            PageUrl = new Uri("https://flingtrainer.com/trainer/stray-trainer/"),
            DownloadUrl = new Uri("https://flingtrainer.com/wp-content/uploads/Stray-Trainer.zip"),
        };
        var rel2 = new Release
        {
            Label = "Stray v1.0-v1.5 Plus 9 Trainer",
            PageUrl = new Uri("https://flingtrainer.com/trainer/stray-trainer/"),
            DownloadUrl = new Uri("https://flingtrainer.com/wp-content/uploads/Stray-Trainer-13.zip"),
        };
        Releases.Clear();
        Releases.Add(rel1);
        Releases.Add(rel2);
        SelectedRelease = rel1;
        DownloadedTrainerDir = "/home/deck/.local/share/fling-launcher/trainers/steam-1332010/abc123";
        Downloaded.Clear();
        Downloaded.Add(new TrainerDownload.DownloadedTrainer(
            DownloadedTrainerDir,
            new ReleaseRecord
            {
                GameKey = g1.Key,
                Label = rel1.Label,
                PageUrl = rel1.PageUrl.ToString(),
                DownloadUrl = rel1.DownloadUrl.ToString(),
                Sha256 = "deadbeef",
            },
            rel1));
        Prefix = new PrefixViewState(
            PrefixPath: "/home/deck/.steam/steam/steamapps/compatdata/1332010/pfx",
            ProtonPath: "/home/deck/.steam/steam/steamapps/common/Proton - Experimental",
            DotNetLabel: T("prefix.indicator.present"), DotNetOk: true, DotNetWarn: false,
            VcLabel: T("prefix.indicator.present"), VcOk: true, VcWarn: false,
            BadgeLabel: T("prefix.badge.ready"), BadgeOk: true, BadgeWarn: false,
            Summary: T("step.prefix.sub.ready"),
            DiagText: T("prefix.diag.faugus_ready"),
            Ready: true, NeedsFirstLaunch: false, CanPrepare: false);
        SetStatus(F("status.games_loaded", ("count", RailRows.Count)));
        RaiseChanged();
    }
}
