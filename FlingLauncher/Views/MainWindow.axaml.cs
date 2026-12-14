using System.ComponentModel;
using System.Diagnostics;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
using FlingLauncher.Linux;
using FlingLauncher.Services;

namespace FlingLauncher.Views;

public partial class MainWindow : Window
{
    readonly HttpClient _http = TrainerDownload.CreateClient();
    readonly ProcessHost _processHost = new();
    IReadOnlyList<CatalogEntry>? _catalog;
    bool _catalogLoading;
    Release? _selectedRelease;
    string? _downloadedTrainerDir;
    IReadOnlyList<SteamGame>? _steamGames;
    SteamScan? _steamScan;
    LibraryStore _store = new();
    FaugusScan? _faugusScan;
    bool _syncingRail;
    bool _syncingDownloaded;
    bool _busy;
    bool _syncingReleases;
    string _theme = "dark";
    CancellationTokenSource? _waitCts;

    sealed record RowTarget(bool Ok, string Error, RunningTarget? Target, SteamGame? Steam,
        PrefixProfile? Profile, string? GameCwd);

    public WorkbenchModel Model { get; } = new();

    public MainWindow()
    {
        InitializeComponent();
        DataContext = Model;
        ApplyTheme(UiTheme.Load(), save: false);
        Loaded += async (_, _) => await RefreshLibraryAsync();
        KeyDown += OnKeyDown;
        GameRail.SelectionChanged += (_, _) => OnRailSelectionChanged();
        _processHost.Exited += (child, code) =>
        {
            var tail = _processHost.Tail(child, 5);
            Dispatcher.UIThread.Post(() => SetStatus(
                $"Trainer exited with code {code}." + (code == 0 || tail.Length == 0 ? "" : $" Log tail: {tail}"),
                attention: code != 0));
        };
    }

    async Task RefreshLibraryAsync()
    {
        SetFooter("Reading library…");
        var store = Task.Run(() => Library.Load());
        var faugus = Task.Run(() => FaugusImport.ReadRows());
        var steamRoot = SteamDiscovery.DefaultSteamRoot();
        var steam = Task.Run(() => SteamDiscovery.Discover(steamRoot));
        await Task.WhenAll(store, faugus, steam);
        try
        {
            _store = await store;
            _faugusScan = await faugus;
            var scan = await steam;
            _steamScan = scan;
            Model.ApplyLibrary(_store, _faugusScan, scan);
            _steamGames = scan.Games;
        }
        catch (Library.LibraryReadException e)
        {
            SetFooter(e.Message, attention: true);
        }
        _syncingRail = true;
        ShowHiddenToggle.IsChecked = Model.ShowHidden;
        GameRail.SelectedItem = Model.Selected;
        _syncingRail = false;
        UpdateRailHeader();
        UpdateDetailPane();
        SetFooter($"{Model.RailRows.Count} games loaded.");
    }

    void OnRailSelectionChanged()
    {
        if (_syncingRail) return;
        if (GameRail.SelectedItem is GameRow row)
        {
            if (Model.Selected?.Key != row.Key)
            {
                _waitCts?.Cancel();
                Model.Select(row);
            }
            UpdateDetailPane();
        }
    }

    /// <summary>Search FLiNG: the query is seeded from the game title when the box is empty.
    /// Catalog index loads once per session; refresh only via the explicit refresh button.</summary>
    async Task SearchFlingAsync(bool refreshCatalog)
    {
        if (Model.Selected is not { } game)
        {
            SetStatus("Select a game first.", attention: true);
            return;
        }
        var query = string.IsNullOrWhiteSpace(Model.SearchText) ? game.Name : Model.SearchText;
        try
        {
            if (_catalog is null || refreshCatalog)
            {
                if (_catalogLoading) return; // coalesce concurrent requests
                _catalogLoading = true;
                try
                {
                    SetStatus(refreshCatalog ? "Refreshing FLiNG catalogue…" : "Loading FLiNG catalogue…");
                    _catalog = await Task.Run(async () =>
                    {
                        using var request = new HttpRequestMessage(HttpMethod.Get, FlingCatalog.AllTrainersUrl);
                        request.Headers.UserAgent.ParseAdd(TrainerDownload.UserAgent);
                        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
                        response.EnsureSuccessStatusCode();
                        var bytes = await response.Content.ReadAsByteArrayAsync();
                        if (bytes.LongLength > FlingCatalog.MaxHtmlBytes)
                            throw new FlingCatalog.CatalogFormatException(
                                $"A–Z page larger than {FlingCatalog.MaxHtmlBytes:N0} bytes.");
                        var html = System.Text.Encoding.UTF8.GetString(bytes);
                        return FlingCatalog.ParseIndex(html);
                    });
                }
                finally { _catalogLoading = false; }
            }
            var entries = _catalog!;
            var matches = FlingCatalog.Search(entries, query);
            if (matches.Count == 0)
            {
                SetStatus($"No FLiNG trainer matches “{query}”. Refine the search or open the FLiNG page.");
                return;
            }
            var chosen = matches[0];
            var generation = Model.NextGeneration();
            SetStatus($"Fetching releases for {chosen.Title}…");
            // File list: newline-separated absolute URLs despite the JSON content type.
            var pageUrl = chosen.PageUrl;
            var body = await Task.Run(async () =>
            {
                var url = new Uri($"https://flingtrainer.com/wp-json/get_trainer_file_list/{chosen.Slug}");
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.UserAgent.ParseAdd(TrainerDownload.UserAgent);
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
                response.EnsureSuccessStatusCode();
                var bytes = await response.Content.ReadAsByteArrayAsync();
                if (bytes.LongLength > TrainerDownload.MaxFileListBytes)
                    throw new TrainerDownload.DownloadException(
                        $"File list larger than {TrainerDownload.MaxFileListBytes:N0} bytes.");
                return System.Text.Encoding.UTF8.GetString(bytes);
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
                    if (TrainerDownload.IsCachedComplete(dir)) _downloadedTrainerDir = dir;
                }
                _syncingReleases = true;
                ReleaseList.SelectedItem = _selectedRelease;
                _syncingReleases = false;
                UpdateSectionHints();
                UpdateReleaseSelection();
                SetStatus(releases.Count == 0
                    ? $"No standalone ZIP found for {chosen.Title}. Open the FLiNG page for other formats."
                    : $"{releases.Count} releases for {chosen.Title}; latest: {_selectedRelease?.Label}.");
            });
        }
        catch (Exception e) when (e is HttpRequestException or FlingCatalog.CatalogFormatException
            or TrainerDownload.DownloadException or InvalidOperationException)
        {
            SetStatus($"{e.Message} Open the FLiNG page to download manually.", attention: true);
        }
    }

    async Task DownloadSelectedAsync()
    {
        if (Model.Selected is not { } game || _selectedRelease is not { } release)
        {
            SetStatus("Search and select a release first.", attention: true);
            return;
        }
        var dir = TrainerDownload.TrainerDir(game.Key, release.DownloadUrl);
        if (TrainerDownload.IsCachedComplete(dir))
        {
            _downloadedTrainerDir = dir;
            SetStatus($"Already downloaded: {release.Label}.");
            UpdatePrimaryAction();
            return;
        }
        _busy = true;
        UpdateActionButtons();
        SetStatus($"Downloading {release.Label}…");
        try
        {
            _downloadedTrainerDir = await Task.Run(() => TrainerDownload.DownloadAsync(_http, release, game.Key));
            SetStatus($"Downloaded {release.Label}. Run trainer when the game is running.");
            if (Model.Selected?.Key == game.Key)
            {
                _syncingDownloaded = true;
                Model.ApplyDownloaded(game, TrainerDownload.ListDownloaded(game.Key));
                var match = Model.Downloaded.FirstOrDefault(d => d.Dir == _downloadedTrainerDir);
                DownloadedList.SelectedItem = match;
                _syncingDownloaded = false;
                UpdateSectionHints();
            }
            UpdatePrimaryAction();
        }
        catch (TrainerDownload.DownloadException e)
        {
            SetStatus($"{e.Message}{(e.PageUrl is null ? "" : " Open the FLiNG page to download manually.")}",
                attention: true);
        }
        finally
        {
            _busy = false;
            UpdateActionButtons();
        }
    }

    // ---- Primary action + targeting ----

    async Task RunTrainerAsync()
    {
        if (_busy) return;
        if (Model.Selected is not { } row) return;
        if (_downloadedTrainerDir is null || _selectedRelease is null)
        {
            SetStatus("Download a trainer first.", attention: true);
            return;
        }
        if (!TrainerDownload.TryReadRunnable(row.Key, _downloadedTrainerDir, out _, out _, out var error))
        {
            SetStatus(error, attention: true);
            return;
        }
        var trainerExe = Path.Combine(_downloadedTrainerDir, "trainer.exe");
        _busy = true;
        UpdateActionButtons();
        try
        {
            var resolved = await Task.Run(() => ResolveRowTarget(row));
            if (!resolved.Ok || resolved.Target is null)
            {
                SetStatus(resolved.Error.Length > 0 ? resolved.Error : "Start the selected game in this prefix.",
                    attention: true);
                return;
            }
            var runtime = ProtonRuntime.ReadRuntimeStatus(resolved.Target.PrefixCanonical);
            if (runtime.Unknown)
            {
                SetStatus(runtime.UnknownReason ?? "Registry unreadable; cannot verify runtimes.", attention: true);
                return;
            }
            if (!runtime.Ready)
            {
                SetStatus($"Prefix is missing {string.Join(", ", runtime.Missing)}. Use Prepare prefix first.",
                    attention: true);
                return;
            }
            var confirmed = await ConfirmDialog.AskAsync(this, "Run trainer",
                $"Game: {row.Name}\nTrainer: {trainerExe}\nSource: {_selectedRelease.DownloadUrl}\n" +
                $"Prefix: {resolved.Target.PrefixCanonical}\n\nProton is not a security sandbox. Run this trainer?",
                "Run trainer");
            if (!confirmed)
            {
                SetStatus("Trainer launch cancelled.");
                return;
            }
            ProcessSpec spec;
            if (resolved.Steam is { } steam)
            {
                var root = SteamDiscovery.DefaultSteamRoot() ?? steam.SteamRoot;
                spec = GameLaunch.SteamTrainerCommand(trainerExe, steam, resolved.Target, root);
            }
            else
            {
                spec = GameLaunch.LocalTrainerCommand(trainerExe, resolved.Profile!, resolved.GameCwd);
            }
            var child = _processHost.Start(spec);
            SetStatus($"Trainer process started (pid {child.Process.Id}).");
        }
        catch (Exception e) when (e is RunningTargetResolver.ResolutionException or TrainerDownload.DownloadException
            or InvalidOperationException or Win32Exception)
        {
            SetStatus(e.Message, attention: true);
        }
        finally
        {
            _busy = false;
            UpdateActionButtons();
        }
    }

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
                        return new(false, "Steam entry no longer discovered; refresh the library.", null, null, null, null);
                    var target = RunningTargetResolver.ResolveSteam(game);
                    return new(true, "", target, game, null, null);
                }
                case GameId.Local localId:
                {
                    var game = _store.LocalGames.FirstOrDefault(g => g.Id == localId.Id);
                    if (game is null)
                        return new(false, "Local game entry not found; refresh the library.", null, null, null, null);
                    var profile = _store.Profiles.FirstOrDefault(p => p.Id == game.ProfileId);
                    if (profile is null)
                        return new(false, "No runtime profile assigned; choose one under Add game.", null, null, null, null);
                    var target = RunningTargetResolver.ResolveLocal(game, profile);
                    return new(true, "", target, null, profile, Path.GetDirectoryName(game.GameExe));
                }
                case GameId.Faugus faugus:
                {
                    if (string.IsNullOrWhiteSpace(faugus.Prefix) || !Directory.Exists(faugus.Prefix))
                        return new(false, "Faugus entry has no usable prefix; check Faugus settings.", null, null, null, null);
                    var proton = PrefixPreparer.ProtonDirFromConfigInfo(faugus.Prefix) ?? "";
                    var game = new LocalGame
                    {
                        Id = Guid.NewGuid(), Name = faugus.Title, GameExe = faugus.Path, ProfileId = Guid.Empty,
                    };
                    var profile = new PrefixProfile
                    {
                        Id = Guid.Empty, Label = "Faugus", PrefixRoot = faugus.Prefix, ProtonDir = proton,
                    };
                    var target = RunningTargetResolver.ResolveLocal(game, profile);
                    return new(true, "", target, null, profile, Path.GetDirectoryName(faugus.Path));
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
        return new(false, "Unsupported game entry.", null, null, null, null);
    }

    // ---- Start game ----

    async Task StartGameAsync(GameRow row)
    {
        if (_busy) return;
        _busy = true;
        UpdateActionButtons();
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
                        ?? throw new InvalidOperationException("Local game entry not found; refresh the library.");
                    var profile = _store.Profiles.FirstOrDefault(p => p.Id == game.ProfileId)
                        ?? throw new InvalidOperationException("No runtime profile assigned; choose one under Add game.");
                    if (string.IsNullOrWhiteSpace(profile.ProtonDir)
                        || !File.Exists(Path.Combine(profile.ProtonDir, "proton")))
                        throw new InvalidOperationException("The game's profile has no installed Proton runner; edit the profile under Add game.");
                    if (!Directory.Exists(profile.PrefixRoot))
                        throw new InvalidOperationException("The game's prefix is not present; use Prepare prefix first.");
                    spec = GameLaunch.LocalGameCommand(game, profile);
                    break;
                }
                case GameId.Faugus faugus:
                    spec = GameLaunch.FaugusOpenCommand(faugus.GameId);
                    break;
                default:
                    throw new InvalidOperationException("Unsupported game entry.");
            }
            _processHost.Start(spec);
            SetStatus("Waiting for the game…");
            _waitCts?.Cancel();
            _waitCts = new CancellationTokenSource();
            var token = _waitCts.Token;
            var key = row.Key;
            var result = await Task.Run(() =>
            {
                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(120);
                while (DateTime.UtcNow < deadline && !token.IsCancellationRequested)
                {
                    var probe = ResolveRowTarget(row);
                    if (probe.Ok) return probe;
                    Thread.Sleep(2000);
                }
                return token.IsCancellationRequested
                    ? new RowTarget(false, "Waiting cancelled.", null, null, null, null)
                    : new RowTarget(false, "The game did not appear in this prefix within 120 seconds.", null, null, null, null);
            });
            Dispatcher.UIThread.Post(() =>
            {
                if (Model.Selected?.Key != key) return;
                if (result.Ok)
                {
                    SetStatus($"{row.Name} is running in its prefix.");
                    UpdatePrimaryAction();
                }
                else
                {
                    SetStatus(result.Error, attention: true);
                }
            });
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception)
        {
            SetStatus(e.Message, attention: true);
        }
        finally
        {
            _busy = false;
            UpdateActionButtons();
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
            switch (row.Id)
            {
                case GameId.Steam steamId:
                {
                    steamGame = _steamGames?.FirstOrDefault(g => g.AppId == steamId.AppId);
                    if (steamGame is null)
                    {
                        SetStatus("Steam entry no longer discovered; refresh the library.", attention: true);
                        return;
                    }
                    prefix = steamGame.WinePrefix;
                    proton = PrefixPreparer.ProtonDirFromConfigInfo(steamGame.CompatData)
                        ?? "unknown — start the game once with its selected Proton, then refresh";
                    break;
                }
                case GameId.Local localId:
                {
                    var game = _store.LocalGames.FirstOrDefault(g => g.Id == localId.Id);
                    profile = game is null ? null : _store.Profiles.FirstOrDefault(p => p.Id == game.ProfileId);
                    if (profile is null)
                    {
                        SetStatus("No runtime profile assigned; choose one under Add game.", attention: true);
                        return;
                    }
                    prefix = profile.PrefixRoot;
                    proton = profile.ProtonDir.Length > 0 ? profile.ProtonDir : "not set";
                    break;
                }
                case GameId.Faugus:
                    SetStatus("Faugus manages this prefix; prepare it through Faugus.", attention: true);
                    return;
                default:
                    return;
            }
            var status = ProtonRuntime.ReadRuntimeStatus(prefix);
            if (status.Unknown)
            {
                SetStatus(status.UnknownReason ?? "Registry unreadable.", attention: true);
                return;
            }
            if (status.Ready)
            {
                SetStatus("Prefix already has .NET 4.8 and VC++ 2022.");
                PopulatePrefixDetails(row);
                return;
            }
            var missing = PrefixPreparer.MissingVerbs(status);
            var backupParent = steamGame is null
                ? null
                : Path.Combine(steamGame.CompatData, ".fling-launcher-backups");
            var summary =
                $"Game: {row.Name}\nPrefix: {prefix}\nProton: {proton}\nMissing: {string.Join(", ", missing)}" +
                (backupParent is null ? "" : $"\nBackup parent: {backupParent}") +
                (steamGame is null ? "" : "\n\nSteam must be closed and no wineserver may be using this prefix.") +
                "\n\nInstall the missing runtimes now?";
            if (!await ConfirmDialog.AskAsync(this, "Prepare prefix", summary, "Install"))
                return;
            _busy = true;
            WorkProgress.IsVisible = true;
            PreparePrefixButton.Content = "Preparing…";
            UpdateActionButtons();
            SetStatus($"Preparing prefix ({string.Join(", ", missing)})…");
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
            SetStatus(outcome.Message + (outcome.BackupPath is null ? "" : $" Backup: {outcome.BackupPath}"),
                attention: !outcome.Ok);
            PopulatePrefixDetails(row);
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException
            or PrefixPreparer.PrepareException)
        {
            SetStatus(e.Message, attention: true);
        }
        finally
        {
            _busy = false;
            WorkProgress.IsVisible = false;
            PreparePrefixButton.Content = "Prepare prefix";
            UpdateActionButtons();
        }
    }

    void OpenFlingPage()
    {
        if (Model.Selected is not { } game) return;
        var url = _selectedRelease?.PageUrl.ToString() ?? FlingCatalog.AllTrainersUrl;
        try
        {
            Process.Start(new ProcessStartInfo { FileName = "xdg-open", Arguments = url, UseShellExecute = false });
        }
        catch (Exception e)
        {
            SetStatus($"Could not open the FLiNG page: {e.Message}", attention: true);
        }
    }

    // ---- Detail pane state ----

    void UpdateDetailPane()
    {
        var sel = Model.Selected;
        GameHeading.Text = sel?.Name ?? "Library";
        GameSubheading.Text = sel is null
            ? "Add a local game or import from Faugus."
            : $"{sel.Kind} entry{(sel.Hidden ? " — hidden" : "")} — choose a release or launch below.";
        SignatureLine.Text = sel is null
            ? "Choose a game, search FLiNG, pick a release."
            : $"Release for {sel.Name}: none selected.";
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
        PrimaryActionButton.Content = "Search";
        PopulatePrefixDetails(sel);
        UpdateSectionHints();
        UpdateReleaseSelection();
        UpdateActionButtons();
    }

    void UpdateSectionHints()
    {
        ReleasesEmpty.IsVisible = Model.Releases.Count == 0;
        DownloadedEmpty.IsVisible = Model.Downloaded.Count == 0;
        DeleteAllDownloadedButton.IsVisible = Model.Downloaded.Count > 0;
        DeleteAllDownloadedButton.IsEnabled = !_busy && Model.Downloaded.Count > 0;
    }

    /// <summary>Read-only prefix diagnostics for the selected row. Never installs, never writes.</summary>
    void PopulatePrefixDetails(GameRow? sel)
    {
        PrefixPath.Text = "—";
        ProtonPath.Text = "—";
        SetIndicator(DotNetIndicator, "—");
        SetIndicator(VcIndicator, "—");
        PrefixDiag.Text = "";
        if (sel is null) return;
        try
        {
            // Local rows: profile prefix + named runner. Steam rows: standard compatdata/pfx + config_info runner.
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
                        PrefixDiag.Text = "No runtime profile assigned; choose one under Add game.";
                        return;
                    }
                    PrefixPath.Text = profile.PrefixRoot;
                    ProtonPath.Text = profile.ProtonDir.Length > 0 ? profile.ProtonDir : "not set";
                    ApplyRuntimeStatus(ProtonRuntime.ReadRuntimeStatus(profile.PrefixRoot));
                    break;
                }
                case GameId.Steam appId:
                {
                    var game = _steamGames?.FirstOrDefault(g => g.AppId == appId.AppId);
                    if (game is null)
                    {
                        PrefixDiag.Text = "Steam entry no longer discovered; refresh the library.";
                        return;
                    }
                    PrefixPath.Text = game.WinePrefix;
                    var proton = PrefixPreparer.ProtonDirFromConfigInfo(game.CompatData);
                    ProtonPath.Text = proton ?? "unknown — start the game once with its selected Proton, then refresh";
                    var status = ProtonRuntime.ReadRuntimeStatus(game.WinePrefix);
                    ApplyRuntimeStatus(status);
                    if (!Directory.Exists(game.WinePrefix))
                        PrefixDiag.Text = "Launch this game with Proton in Steam first; the prefix is not initialized.";
                    break;
                }
                case GameId.Faugus faugus:
                    PrefixDiag.Text = "Faugus manages this prefix; Start in Faugus delegates to faugus-launcher.";
                    if (faugus.Prefix.Length > 0 && Directory.Exists(faugus.Prefix))
                    {
                        PrefixPath.Text = faugus.Prefix;
                        var proton = PrefixPreparer.ProtonDirFromConfigInfo(faugus.Prefix);
                        ProtonPath.Text = proton ?? "runner per Faugus config";
                        ApplyRuntimeStatus(ProtonRuntime.ReadRuntimeStatus(faugus.Prefix));
                    }
                    break;
            }
        }
        catch (Exception e)
        {
            PrefixDiag.Text = $"Read-only diagnosis failed: {e.Message}";
        }
    }

    void ApplyRuntimeStatus(RuntimeStatus status)
    {
        SetIndicator(DotNetIndicator, status.Unknown ? "unknown" : status.DotNetReady ? "present" : "missing");
        SetIndicator(VcIndicator, status.Unknown ? "unknown" : status.VcReady ? "present" : "missing");
        if (status.Missing.Count > 0)
            PrefixDiag.Text = $"Missing: {string.Join(", ", status.Missing)}.";
        else if (status.Unknown)
            PrefixDiag.Text = status.UnknownReason ?? "Registry unreadable.";
    }

    static void SetIndicator(TextBlock indicator, string text)
    {
        indicator.Text = text;
        indicator.Classes.Set("ok", text == "present");
        indicator.Classes.Set("attention", text == "missing");
    }

    void UpdateReleaseSelection()
    {
        var sel = Model.Selected;
        SignatureLine.Text = sel is null
            ? "Choose a game, search FLiNG, pick a release."
            : _selectedRelease is { } release
                ? $"{sel.Name} — {release.Label}"
                : $"Release for {sel.Name}: none selected.";
        UpdatePrimaryAction();
    }

    /// <summary>The strip exposes exactly one primary next action, never chained automatically.</summary>
    void UpdatePrimaryAction()
    {
        PrimaryActionButton.IsEnabled = !_busy && Model.Selected is not null;
        if (Model.Selected is null || _selectedRelease is null)
        {
            // Search lives in the toolbar; the detail primary appears only for Download / Run trainer.
            PrimaryActionButton.Content = "Search";
            PrimaryActionButton.IsVisible = false;
            return;
        }
        if (_downloadedTrainerDir is not null && TrainerDownload.IsCachedComplete(_downloadedTrainerDir))
        {
            PrimaryActionButton.Content = "Run trainer";
        }
        else
        {
            PrimaryActionButton.Content = "Download";
        }
        PrimaryActionButton.IsVisible = true;
        UpdateActionButtons();
    }

    void UpdateActionButtons()
    {
        var sel = Model.Selected;
        StartButton.IsEnabled = sel is not null && !_busy;
        StartButton.Content = sel?.Id switch
        {
            GameId.Steam => "Start in Steam",
            GameId.Faugus => "Start in Faugus",
            GameId.Local => "Start game",
            _ => "Start game",
        };
        PreparePrefixButton.IsEnabled = sel is not null && !_busy;
        ToggleHideButton.IsEnabled = sel is not null && !_busy;
        ToggleHideButton.Content = sel?.Hidden == true ? "Unhide game" : "Hide game";
        SecondaryActionButton.IsEnabled = sel is not null;
        PrimaryActionButton.IsEnabled = !_busy && sel is not null;
    }

    void UpdateRailHeader()
    {
        var hiddenCount = Model.Rows.Count(r => r.Hidden);
        ShowHiddenToggle.Content = hiddenCount > 0 ? $"Show hidden ({hiddenCount})" : "Show hidden";
    }

    void ApplyTheme(string theme, bool save)
    {
        _theme = theme == "light" ? "light" : "dark";
        if (Application.Current is { } app)
            app.RequestedThemeVariant = _theme == "light" ? ThemeVariant.Light : ThemeVariant.Dark;
        var showMoon = _theme == "light"; // in light theme offer switching to dark
        MoonIcon.IsVisible = showMoon;
        SunIcon.IsVisible = !showMoon;
        ToolTip.SetTip(ThemeToggleButton,
            _theme == "light" ? "Switch to dark theme" : "Switch to light theme");
        if (save) UiTheme.Save(_theme);
    }

    void OnToggleTheme(object? sender, RoutedEventArgs e) =>
        ApplyTheme(_theme == "light" ? "dark" : "light", save: true);

    void OnToggleSearch(object? sender, RoutedEventArgs e) => ToggleSearch();

    void ToggleSearch(bool? open = null)
    {
        var show = open ?? !SearchPanel.IsVisible;
        SearchPanel.IsVisible = show;
        SearchToggleButton.Classes.Set("active", show);
        ToolTip.SetTip(SearchToggleButton, show ? "Close search" : "Open search");
        if (show) SearchBox.Focus();
    }

    void OnShowHiddenToggle(object? sender, RoutedEventArgs e)
    {
        var show = ShowHiddenToggle.IsChecked == true;
        Model.SetShowHidden(show);
        _syncingRail = true;
        GameRail.SelectedItem = Model.Selected;
        _syncingRail = false;
        UpdateDetailPane();
        UpdateRailHeader();
    }

    void OnToggleHide(object? sender, RoutedEventArgs e)
    {
        if (Model.Selected is { } row) SetHidden(row, !row.Hidden);
    }

    void OnHideRowClick(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (sender is Button { DataContext: GameRow row }) SetHidden(row, !row.Hidden);
    }

    void SetHidden(GameRow row, bool hide)
    {
        if (_busy) return;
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
            SetStatus($"Could not save hidden games: {ex.Message}", attention: true);
            return;
        }
        Model.ApplyLibrary(_store, _faugusScan, _steamScan ?? new SteamScan());
        _syncingRail = true;
        GameRail.SelectedItem = Model.Selected;
        _syncingRail = false;
        UpdateRailHeader();
        UpdateDetailPane();
        SetStatus(hide
            ? $"Hidden {row.Name}. Turn on Show hidden to restore it."
            : $"Unhidden {row.Name}.");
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
        if (!await ConfirmDialog.AskAsync(this, "Delete trainer",
                $"Delete {download.Record.Label}?\n{download.Dir}\n\nThe cached trainer files will be removed from disk.",
                "Delete"))
            return;
        if (!TrainerDownload.DeleteDownloaded(game.Key, download.Dir, out var error))
        {
            SetStatus(error, attention: true);
            return;
        }
        if (Model.Selected?.Key != game.Key) return;
        RefreshDownloadedUi(game);
        SetStatus($"Deleted {download.Record.Label}.");
    }

    async Task DeleteAllDownloadedAsync(GameRow game)
    {
        var downloads = Model.Downloaded.ToList();
        if (downloads.Count == 0) return;
        if (!await ConfirmDialog.AskAsync(this, "Delete all trainers",
                $"Delete all {downloads.Count} downloaded trainer(s) for {game.Name}?\n{TrainerDownload.TrainersRoot(game.Key)}",
                "Delete all"))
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
                ? $"Deleted all {downloads.Count} downloaded trainer(s) for {game.Name}."
                : $"Deleted with errors: {string.Join("; ", failed)}",
            attention: failed.Count > 0);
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
    }

    // ---- Input handlers ----

    void OnKeyDown(object? sender, Avalonia.Input.KeyEventArgs e)
    {
        if (e.Key == Avalonia.Input.Key.F && e.KeyModifiers == Avalonia.Input.KeyModifiers.Control)
        {
            ToggleSearch(open: true);
            e.Handled = true;
        }
        else if (e.Key == Avalonia.Input.Key.Enter && ReferenceEquals(e.Source, SearchBox))
        {
            _ = SearchFlingAsync(refreshCatalog: false);
            e.Handled = true;
        }
        else if (e.Key == Avalonia.Input.Key.Escape && SearchBox.IsFocused && SearchPanel.IsVisible)
        {
            ToggleSearch(open: false);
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

    private void OnRefreshLibrary(object sender, RoutedEventArgs e) => _ = RefreshLibraryAsync();

    private void OnAddGame(object sender, RoutedEventArgs e) => _ = AddGameAsync();

    private void OnSearch(object sender, RoutedEventArgs e) => _ = SearchFlingAsync(refreshCatalog: false);

    private void OnRefreshCatalog(object sender, RoutedEventArgs e) => _ = SearchFlingAsync(refreshCatalog: true);

    private void OnPrimaryAction(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var content = PrimaryActionButton.Content?.ToString();
        if (content is "Run trainer") _ = RunTrainerAsync();
        else if (content is "Download") _ = DownloadSelectedAsync();
        else _ = SearchFlingAsync(refreshCatalog: false);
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
        _downloadedTrainerDir = TrainerDownload.IsCachedComplete(dir) ? dir : null;
        _syncingDownloaded = true;
        DownloadedList.SelectedItem = Model.Downloaded.FirstOrDefault(d =>
            d.Release.DownloadUrl == release.DownloadUrl);
        _syncingDownloaded = false;
        UpdateReleaseSelection();
    }

    private void OnTogglePrefixDetails(object? sender, RoutedEventArgs e)
    {
        PrefixDetailsBody.IsVisible = !PrefixDetailsBody.IsVisible;
        PrefixDetailsToggle.Content = PrefixDetailsBody.IsVisible ? "Hide prefix details" : "Prefix details";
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
