using FlingLauncher.Services;

namespace FlingLauncher.Tests;

/// <summary>Workbench (Core) state machine pinned through its interface: library assembly,
/// selection/generation guards, hidden filtering, demo seeding, Escape semantics. The internal
/// Apply* seams are the generation-guard test surface the Avalonia adapter used to expose.</summary>
public class WorkbenchTests
{
    static Workbench NewWorkbench() =>
        new(new HttpClient(), new ProcessHost(), _ => Task.FromResult(true));

    static LocalGame Local(string name, Guid? id = null) => new()
    {
        Id = id ?? Guid.NewGuid(),
        Name = name,
        GameExe = $"/games/{name}.exe",
        ProfileId = Guid.NewGuid(),
    };

    static FaugusRow Faugus(string id, string title) => new()
    {
        GameId = id,
        Title = title,
        Path = $"/games/{id}.exe",
        Prefix = "/tmp/flingtests/prefix",
    };

    static SteamGame Steam(uint appId, string name) => new()
    {
        AppId = appId,
        Name = name,
        InstallDir = $"/steam/common/{name}",
        SteamRoot = "/steam",
        CompatData = $"/steam/compatdata/{appId}",
    };

    static Release Release(string label) => new()
    {
        Label = label,
        PageUrl = new Uri("https://flingtrainer.com/trainer/x-trainer/"),
        DownloadUrl = new Uri("https://flingtrainer.com/wp-content/uploads/2024/06/x.zip"),
    };

    static LibraryStore Store(params LocalGame[] games) => new() { LocalGames = [.. games], Profiles = [] };

    [Fact]
    public void Apply_library_sorts_local_then_faugus_then_steam_by_name()
    {
        var wb = NewWorkbench();

        wb.ApplyLibrary(
            Store(Local("zeta local"), Local("Alpha local")),
            new FaugusScan { Rows = [Faugus("g", "Middle faugus")] },
            new SteamScan { Games = [Steam(10, "Beta steam")] });

        Assert.Equal(["Alpha local", "zeta local", "Middle faugus", "Beta steam"],
            wb.Rows.Select(r => r.Name));
        Assert.Equal(["Local", "Local", "Faugus", "Steam"], wb.Rows.Select(r => r.Kind));
        Assert.Equal("Alpha local", wb.Selected!.Name);
    }

    [Fact]
    public void Apply_library_keeps_the_current_selection_by_game_id()
    {
        var wb = NewWorkbench();
        var store = Store(Local("Alpha"), Local("Beta"));
        wb.ApplyLibrary(store, null, new SteamScan());
        var beta = wb.Rows[1];
        wb.Select(beta);

        wb.ApplyLibrary(Store(store.LocalGames.ToArray()), null, new SteamScan());

        Assert.NotNull(wb.Selected);
        Assert.Equal(beta.Key, wb.Selected!.Key);
        Assert.Equal("Beta", wb.Selected.Name);
    }

    [Fact]
    public void Apply_library_falls_back_to_first_row_when_selection_vanished()
    {
        var wb = NewWorkbench();
        wb.ApplyLibrary(Store(Local("Alpha")), null, new SteamScan());
        wb.Select(wb.Rows[0]);

        wb.ApplyLibrary(Store(Local("Gamma")), null, new SteamScan());

        Assert.Equal("Gamma", wb.Selected!.Name);
        Assert.Single(wb.Rows);
    }

    [Fact]
    public void Apply_library_with_no_games_reports_add_a_game()
    {
        var wb = NewWorkbench();

        wb.ApplyLibrary(Store(), null, new SteamScan());

        Assert.Empty(wb.Rows);
        Assert.Null(wb.Selected);
        Assert.Equal("Add a game to begin.", wb.StatusLine);
    }

    [Fact]
    public void Select_clears_releases_of_the_previous_game()
    {
        var wb = NewWorkbench();
        wb.ApplyLibrary(Store(Local("Alpha"), Local("Beta")), null, new SteamScan());
        wb.Releases.Add(Release("old"));
        Assert.Single(wb.Releases);

        wb.Select(wb.Rows[1]);

        Assert.Empty(wb.Releases);
        Assert.Equal("Beta", wb.Selected!.Name);
        Assert.False(wb.StatusAttention);
    }

    [Fact]
    public void Apply_releases_accepts_the_current_generation()
    {
        var wb = NewWorkbench();
        wb.ApplyLibrary(Store(Local("Alpha")), null, new SteamScan());
        var row = wb.Selected!;
        var generation = wb.NextGeneration();

        wb.ApplyReleases(row, generation, [Release("v1"), Release("v2")], "");

        Assert.Equal(["v1", "v2"], wb.Releases.Select(r => r.Label));
        Assert.Equal("2 releases for Alpha.", wb.StatusLine);
        Assert.False(wb.StatusAttention);
    }

    [Fact]
    public void Apply_releases_drops_stale_generations()
    {
        var wb = NewWorkbench();
        wb.ApplyLibrary(Store(Local("Alpha")), null, new SteamScan());
        var row = wb.Selected!;
        var generation = wb.NextGeneration();
        wb.ApplyReleases(row, generation, [Release("current")], "");

        wb.ApplyReleases(row, generation - 1, [Release("stale")], "stale error");

        var only = Assert.Single(wb.Releases);
        Assert.Equal("current", only.Label);
        Assert.NotEqual("stale error", wb.StatusLine);
    }

    [Fact]
    public void Apply_releases_drops_results_for_another_game()
    {
        var wb = NewWorkbench();
        wb.ApplyLibrary(Store(Local("Alpha"), Local("Beta")), null, new SteamScan());
        var selected = wb.Selected!;
        var other = wb.Rows.First(r => r.Key != selected.Key);
        var generation = wb.NextGeneration();

        wb.ApplyReleases(other, generation, [Release("wrong game")], "");

        Assert.Empty(wb.Releases);
    }

    [Fact]
    public void Apply_releases_error_clears_rows_and_raises_attention()
    {
        var wb = NewWorkbench();
        wb.ApplyLibrary(Store(Local("Alpha")), null, new SteamScan());
        var row = wb.Selected!;
        var generation = wb.NextGeneration();
        wb.ApplyReleases(row, generation, [Release("v1")], "");

        wb.ApplyReleases(row, generation, null, "Site refused the search.");

        Assert.Empty(wb.Releases);
        Assert.Equal("Site refused the search.", wb.StatusLine);
        Assert.True(wb.StatusAttention);
    }

    [Fact]
    public void Apply_releases_without_matches_is_an_empty_state()
    {
        var wb = NewWorkbench();
        wb.ApplyLibrary(Store(Local("Alpha")), null, new SteamScan());
        var row = wb.Selected!;
        var generation = wb.NextGeneration();

        wb.ApplyReleases(row, generation, [], "");

        Assert.Empty(wb.Releases);
        Assert.Equal("No standalone ZIP found.", wb.StatusLine);
        Assert.False(wb.StatusAttention);
    }

    [Fact]
    public void Hidden_games_are_collapsed_until_show_hidden_is_enabled()
    {
        var wb = NewWorkbench();
        var alpha = Local("Alpha");
        var beta = Local("Beta");
        var hiddenKey = new GameId.Local(beta.Id).DiskKey;
        var store = new LibraryStore
        {
            LocalGames = [alpha, beta],
            Profiles = [],
            HiddenGameKeys = [hiddenKey],
        };

        wb.ApplyLibrary(store, null, new SteamScan());

        Assert.Equal(["Alpha"], wb.RailRows.Select(r => r.Name));
        Assert.Equal(["Alpha", "Beta"], wb.Rows.Select(r => r.Name));
        Assert.Equal("Alpha", wb.Selected!.Name);
        Assert.True(wb.Rows.Single(r => r.Name == "Beta").Hidden);

        wb.SetShowHidden(true);

        Assert.Equal(["Alpha", "Beta"], wb.RailRows.Select(r => r.Name));
        Assert.True(wb.ShowHidden);
    }

    [Fact]
    public void Hiding_every_game_leaves_no_rail_selection_and_reports_all_hidden()
    {
        var wb = NewWorkbench();
        var alpha = Local("Alpha");
        var store = new LibraryStore
        {
            LocalGames = [alpha],
            Profiles = [],
            HiddenGameKeys = [new GameId.Local(alpha.Id).DiskKey],
        };

        wb.ApplyLibrary(store, null, new SteamScan());

        Assert.Empty(wb.RailRows);
        Assert.Null(wb.Selected);
        Assert.Contains("All games are hidden", wb.StatusLine, StringComparison.Ordinal);
    }

    [Fact]
    public void Apply_downloaded_is_scoped_to_the_selected_game_and_cleared_on_select()
    {
        var wb = NewWorkbench();
        wb.ApplyLibrary(Store(Local("Alpha"), Local("Beta")), null, new SteamScan());
        var row = wb.Selected!;
        var release = Release("cached");
        var record = new ReleaseRecord
        {
            Label = "cached", PageUrl = release.PageUrl.ToString(),
            DownloadUrl = release.DownloadUrl.ToString(), GameKey = row.Key, Sha256 = new string('a', 64),
        };
        var download = new TrainerDownload.DownloadedTrainer("/tmp/cached", record, release);

        wb.ApplyDownloaded(row, [download]);
        Assert.Single(wb.Downloaded);

        wb.ApplyDownloaded(wb.Rows[1], [download]);
        Assert.Single(wb.Downloaded);

        wb.Select(wb.Rows[1]);
        Assert.Empty(wb.Downloaded);
    }

    [Fact]
    public void Demo_seed_is_all_ready_and_recommends_launch()
    {
        var wb = NewWorkbench();

        wb.SeedDemoData(FlowStep.Trainer);

        Assert.Equal("Stray", wb.Selected!.Name);
        Assert.Equal(3, wb.RailRows.Count);
        Assert.Equal(4, wb.Rows.Count);
        Assert.True(wb.HasVerifiedTrainer());
        Assert.True(wb.IsAllReady());
        Assert.Equal(FlowStep.Launch, wb.RecommendedStep());
        Assert.Equal(FlowStep.Trainer, wb.Step);
    }

    [Fact]
    public void Escape_clears_search_first_then_pending_selection()
    {
        var wb = NewWorkbench();
        wb.SeedDemoData(FlowStep.Trainer);
        wb.SearchText = "stray";

        wb.Escape();
        Assert.Equal("", wb.SearchText);
        Assert.NotNull(wb.SelectedRelease);

        wb.Escape();
        Assert.Null(wb.SelectedRelease);
        Assert.Null(wb.DownloadedTrainerDir);
    }

    [Fact]
    public void Primary_action_follows_verification_state()
    {
        var wb = NewWorkbench();
        wb.SeedDemoData(FlowStep.Launch);
        Assert.Equal(PrimaryActionKind.RunTrainer, wb.PrimaryAction());

        wb.ClearSelection();
        Assert.Equal(PrimaryActionKind.Search, wb.PrimaryAction());
    }
}
