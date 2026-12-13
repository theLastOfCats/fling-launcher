using System.Diagnostics;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using FlingLauncher.Services;

namespace FlingLauncher.Views;

public partial class MainWindow : Window
{
    readonly HttpClient _http = TrainerDownload.CreateClient();
    IReadOnlyList<CatalogEntry>? _catalog;
    bool _catalogLoading;
    Release? _selectedRelease;
    string? _downloadedTrainerDir;
    IReadOnlyList<SteamGame>? _steamGames;

    public WorkbenchModel Model { get; } = new();

    public MainWindow()
    {
        InitializeComponent();
        DataContext = Model;
        Loaded += async (_, _) => await RefreshLibraryAsync();
        KeyDown += OnKeyDown;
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
            Model.ApplyLibrary(await store, await faugus, await steam);
            _steamGames = (await steam).Games;
        }
        catch (Library.LibraryReadException e)
        {
            SetFooter(e.Message, attention: true);
        }
        UpdateDetailPane();
        SetFooter($"{Model.Rows.Count} games loaded.");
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
                _selectedRelease = releases.FirstOrDefault();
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
        SetStatus($"Downloading {release.Label}…");
        try
        {
            _downloadedTrainerDir = await Task.Run(() => TrainerDownload.DownloadAsync(_http, release, game.Key));
            SetStatus($"Downloaded {release.Label}. Run trainer when the game is running.");
            UpdatePrimaryAction();
        }
        catch (TrainerDownload.DownloadException e)
        {
            SetStatus($"{e.Message}{(e.PageUrl is null ? "" : " Open the FLiNG page to download manually.")}",
                attention: true);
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
            : $"{sel.Kind} entry — choose a release or launch below.";
        SignatureLine.Text = sel is null
            ? "Choose a game, search FLiNG, pick a release."
            : $"Release for {sel.Name}: none selected.";
        PrimaryActionButton.Content = "Search";
        PrimaryActionButton.IsEnabled = sel is not null;
        _selectedRelease = null;
        _downloadedTrainerDir = null;
        PopulatePrefixDetails(sel);
        UpdatePrimaryAction();
    }

    /// <summary>Read-only prefix diagnostics for the selected row. Never installs, never writes.</summary>
    void PopulatePrefixDetails(GameRow? sel)
    {
        PrefixPath.Text = "—";
        ProtonPath.Text = "—";
        DotNetIndicator.Text = "—";
        VcIndicator.Text = "—";
        PrefixDiag.Text = "";
        if (sel is null) return;
        try
        {
            // Local rows: profile prefix + named runner. Steam rows: standard compatdata/pfx + config_info runner.
            switch (sel.Id)
            {
                case GameId.Local localId:
                {
                    var profile = Model.Profiles.FirstOrDefault(p => p.Id == localId.Id);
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
        DotNetIndicator.Text = status.Unknown ? "unknown" : status.DotNetReady ? "present" : "missing";
        VcIndicator.Text = status.Unknown ? "unknown" : status.VcReady ? "present" : "missing";
        if (status.Missing.Count > 0)
            PrefixDiag.Text = $"Missing: {string.Join(", ", status.Missing)}.";
        else if (status.Unknown)
            PrefixDiag.Text = status.UnknownReason ?? "Registry unreadable.";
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
        if (Model.Selected is null)
        {
            PrimaryActionButton.Content = "Search";
            return;
        }
        if (_selectedRelease is null)
        {
            PrimaryActionButton.Content = "Search";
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
    }

    void SetStatus(string text, bool attention = false) => SetFooter(text, attention);

    void SetFooter(string text, bool attention = false)
    {
        FooterStatus.Text = text;
        FooterStatus.Classes.Set("attention", attention);
        StatusLine.Text = text;
        StatusLine.Classes.Set("attention", attention);
    }

    // ---- Input handlers ----

    void OnKeyDown(object? sender, Avalonia.Input.KeyEventArgs e)
    {
        if (e.Key == Avalonia.Input.Key.Enter && ReferenceEquals(e.Source, SearchBox))
        {
            _ = SearchFlingAsync(refreshCatalog: false);
            e.Handled = true;
        }
        else if (e.Key == Avalonia.Input.Key.Escape)
        {
            // Escape cancels the pending selection, keeping every cached choice available.
            _selectedRelease = null;
            UpdateReleaseSelection();
            e.Handled = true;
        }
    }

    private void OnRefreshLibrary(object sender, RoutedEventArgs e) => _ = RefreshLibraryAsync();

    private void OnSearch(object sender, RoutedEventArgs e) => _ = SearchFlingAsync(refreshCatalog: false);

    private void OnRefreshCatalog(object sender, RoutedEventArgs e) => _ = SearchFlingAsync(refreshCatalog: true);

    private void OnPrimaryAction(object sender, RoutedEventArgs e)
    {
        if (PrimaryActionButton.Content is "Run trainer")
        {
            // Run trainer is gated on a live game target; this slice only reports readiness.
            SetStatus("Run trainer requires the game running in the prefix; start the game first.");
        }
        else
        {
            _ = DownloadSelectedAsync();
        }
    }

    private void OnOpenFlingPage(object sender, RoutedEventArgs e) => OpenFlingPage();
}
