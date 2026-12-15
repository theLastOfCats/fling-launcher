using System.Diagnostics;
using AwAUI.Themes.Fluent;
using AwAUI.UI;
using FlingLauncher.Services;

namespace FlingLauncher.AwAUI;

public sealed record GameCard(
    string Key,
    string Name,
    string Kind,
    string PrefixPath,
    string ProtonPath,
    bool DotNetReady,
    bool VcReady,
    bool Running,
    string PrefixDiag,
    IReadOnlyList<string> Downloaded)
{
    public bool PrefixReady => DotNetReady && VcReady;
    public bool AllReady => PrefixReady && Running && Downloaded.Count > 0;
}

public partial class App
{
    readonly HttpClient _http = TrainerDownload.CreateClient();
    readonly State<bool> _dark;
    readonly State<string> _langBadge = new(Localization.Current.ShortBadge);
    readonly State<int> _langTick = new(0);
    readonly State<int> _step;
    readonly State<List<GameCard>> _games = new([]);
    readonly State<GameCard?> _selected = new((GameCard?)null);
    readonly State<string> _searchQuery = new("");
    readonly State<List<Release>> _releases = new([]);
    readonly State<string> _status = new("");

    IReadOnlyList<CatalogEntry>? _catalog;

    public App() : this(initialDark: true, seedDemo: false, initialStep: 0)
    {
    }

    public App(bool initialDark, bool seedDemo, int initialStep)
    {
        _dark = new State<bool>(initialDark);
        _step = new State<int>(Math.Clamp(initialStep, 0, 3));
        if (seedDemo)
            LoadDemoData();
        else
            RefreshLibrary();
    }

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

    string RailItemClass(GameCard g) =>
        _selected.Value?.Key == g.Key ? "rail-item is-selected" : "rail-item";

    string StepTabClass(int idx) =>
        _step.Value == idx ? "step-tab is-active" : "step-tab";

    static string StepDotClass(bool ok, bool warn, bool current) =>
        ok ? "step-dot dot-ok" : warn ? "step-dot dot-warn" : current ? "step-dot dot-cur" : "step-dot";

    void ToggleTheme()
    {
        _dark.Value = !_dark.Value;
        if (Root is { } root)
            FluentTheme.SetVariant(root, _dark.Value ? FluentThemeVariant.Dark : FluentThemeVariant.Light);
    }

    void ToggleLanguage()
    {
        Localization.Current.CycleLanguage(save: true);
        _langBadge.Value = Localization.Current.ShortBadge;
        _langTick.Value++;
    }

    void LoadDemoData()
    {
        var demo = new List<GameCard>
        {
            new("steam-1332010", "Stray", "Steam",
                "/home/deck/.steam/steam/steamapps/compatdata/1332010/pfx",
                "/home/deck/.steam/steam/steamapps/common/Proton - Experimental",
                DotNetReady: true, VcReady: true, Running: true,
                PrefixDiag: Localization.T("prefix.diag.faugus_ready"),
                Downloaded: ["Stray v1.0-v1.5 Plus 9 Trainer (FLiNG)"]),
            new("steam-1245620", "ELDEN RING", "Steam",
                "/home/deck/.steam/steam/steamapps/compatdata/1245620/pfx",
                "/home/deck/.steam/steam/steamapps/common/Proton 9.0",
                DotNetReady: false, VcReady: true, Running: false,
                PrefixDiag: Localization.F("prefix.diag.missing", ("items", ".NET 4.8")),
                Downloaded: []),
            new("faugus-cyber", "Cyberpunk 2077", "Faugus",
                "/home/deck/Games/faugus/cyberpunk2077",
                "/home/deck/.steam/compatibilitytools.d/GE-Proton9-25",
                DotNetReady: true, VcReady: true, Running: false,
                PrefixDiag: Localization.T("prefix.diag.faugus_ready"),
                Downloaded: ["Cyberpunk 2077 v2.0-v2.21 Plus 44 Trainer"]),
            new("local-hades2", "Hades II", "Local",
                "/home/deck/.local/share/fling-launcher/prefixes/hades2",
                "/home/deck/.steam/steam/steamapps/common/Proton - Experimental",
                DotNetReady: true, VcReady: false, Running: false,
                PrefixDiag: Localization.F("prefix.diag.missing", ("items", "VC++ 2022")),
                Downloaded: []),
        };
        _games.Value = demo;
        _selected.Value = demo[0];
        _releases.Value =
        [
            new Release
            {
                Label = "Stray v1.0-v1.5 Plus 9 Trainer (Update 2024.08.15)",
                PageUrl = new Uri("https://flingtrainer.com/trainer/stray-trainer/"),
                DownloadUrl = new Uri("https://flingtrainer.com/wp-content/uploads/Stray-Trainer.zip"),
            },
            new Release
            {
                Label = "Stray v1.0-v1.3 Plus 9 Trainer",
                PageUrl = new Uri("https://flingtrainer.com/trainer/stray-trainer/"),
                DownloadUrl = new Uri("https://flingtrainer.com/wp-content/uploads/Stray-Trainer-13.zip"),
            },
        ];
        _status.Value = Localization.F("status.games_loaded", ("count", demo.Count));
    }

    void RefreshLibrary()
    {
        var list = new List<GameCard>();
        try
        {
            var store = Library.Load();
            foreach (var local in store.LocalGames.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase))
            {
                var profile = store.Profiles.FirstOrDefault(p => p.Id == local.ProfileId);
                var prefix = profile?.PrefixRoot ?? "";
                var rt = string.IsNullOrWhiteSpace(prefix)
                    ? new RuntimeStatus { Unknown = true, UnknownReason = "No profile" }
                    : ProtonRuntime.ReadRuntimeStatus(prefix);
                var key = new GameId.Local(local.Id).DiskKey;
                var dl = TrainerDownload.ListDownloaded(key).Select(d => d.Record.Label).ToList();
                list.Add(new GameCard(key, local.Name, "Local",
                    prefix.Length > 0 ? prefix : "—",
                    profile?.ProtonDir is { Length: > 0 } pd ? pd : "—",
                    rt.DotNetReady, rt.VcReady, false,
                    rt.Unknown ? (rt.UnknownReason ?? "") : rt.Ready ? T("prefix.badge.ready") : F("prefix.diag.missing", ("items", string.Join(", ", rt.Missing))),
                    dl));
            }
            var steamRoot = SteamDiscovery.DefaultSteamRoot();
            var steam = SteamDiscovery.Discover(steamRoot);
            foreach (var sg in steam.Games.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase))
            {
                var key = new GameId.Steam(sg.AppId).DiskKey;
                var rt = OperatingSystem.IsWindows()
                    ? FlingLauncher.Windows.WindowsPlatform.ReadWindowsRuntimeStatus()
                    : ProtonRuntime.ReadRuntimeStatus(sg.WinePrefix);
                var proton = PrefixPreparer.ProtonDirFromConfigInfo(sg.CompatData) ?? "—";
                var dl = TrainerDownload.ListDownloaded(key).Select(d => d.Record.Label).ToList();
                list.Add(new GameCard(key, sg.Name, "Steam", sg.WinePrefix, proton,
                    rt.DotNetReady, rt.VcReady, false,
                    rt.Unknown ? (rt.UnknownReason ?? "") : rt.Ready ? T("prefix.badge.ready") : F("prefix.diag.missing", ("items", string.Join(", ", rt.Missing))),
                    dl));
            }
            var faugus = FaugusImport.ReadRows();
            if (faugus is not null)
            {
                foreach (var fg in faugus.Rows.Where(r => r.Importable).OrderBy(r => r.Title, StringComparer.OrdinalIgnoreCase))
                {
                    var key = new GameId.Faugus(fg.GameId!, fg.Title!, fg.Path!, fg.Prefix ?? "", fg.DisableUmu).DiskKey;
                    var rt = string.IsNullOrWhiteSpace(fg.Prefix)
                        ? new RuntimeStatus { Unknown = true, UnknownReason = "Missing prefix" }
                        : ProtonRuntime.ReadRuntimeStatus(fg.Prefix);
                    var dl = TrainerDownload.ListDownloaded(key).Select(d => d.Record.Label).ToList();
                    list.Add(new GameCard(key, fg.Title!, "Faugus", fg.Prefix ?? "—", "—",
                        rt.DotNetReady, rt.VcReady, false,
                        rt.Unknown ? (rt.UnknownReason ?? "") : rt.Ready ? T("prefix.badge.ready") : F("prefix.diag.missing", ("items", string.Join(", ", rt.Missing))),
                        dl));
                }
            }
        }
        catch (Exception ex)
        {
            _status.Value = ex.Message;
        }

        _games.Value = list;
        _selected.Value = list.FirstOrDefault();
        _status.Value = Localization.F("status.games_loaded", ("count", list.Count));
    }

    void SelectGame(GameCard card)
    {
        _selected.Value = card;
        _searchQuery.Value = "";
        _releases.Value = [];
        _status.Value = Localization.F("status.selected_game", ("game", card.Name));
    }

    void OpenFlingPage()
    {
        try
        {
            var spec = GameLaunch.OpenFlingUrlCommand(new Uri(FlingCatalog.AllTrainersUrl));
            using var p = Process.Start(spec.ToStartInfo());
        }
        catch (Exception ex)
        {
            _status.Value = ex.Message;
        }
    }

    async void SearchFling()
    {
        if (_selected.Value is not { } sel) return;
        var query = string.IsNullOrWhiteSpace(_searchQuery.Value) ? sel.Name : _searchQuery.Value;
        _status.Value = T("status.catalog_loading");
        try
        {
            if (_catalog is null)
            {
                var html = await TrainerDownload.FetchTextBoundedAsync(
                    _http, new Uri(FlingCatalog.AllTrainersUrl),
                    FlingCatalog.MaxHtmlBytes, TrainerDownload.IsSameFlingOrigin);
                _catalog = FlingCatalog.ParseIndex(html);
            }
            var matches = FlingCatalog.Search(_catalog, query);
            if (matches.Count == 0)
            {
                _releases.Value = [];
                _status.Value = F("status.no_matches", ("query", query));
                return;
            }
            var chosen = matches[0];
            _status.Value = F("status.fetching_releases", ("title", chosen.Title));
            var json = await TrainerDownload.FetchTextBoundedAsync(
                _http, new Uri($"https://flingtrainer.com/wp-json/get_trainer_file_list/{chosen.Slug}"),
                TrainerDownload.MaxFileListBytes, TrainerDownload.IsSameFlingOrigin);
            var releases = TrainerDownload.BuildReleases(TrainerDownload.ParseFileList(json), chosen.PageUrl).ToList();
            _releases.Value = releases;
            _status.Value = releases.Count == 0
                ? F("status.no_standalone_zip_for", ("title", chosen.Title))
                : F("status.releases_found", ("count", releases.Count), ("title", chosen.Title), ("latest", releases[0].Label));
        }
        catch (Exception ex)
        {
            _status.Value = ex.Message;
        }
    }
}
