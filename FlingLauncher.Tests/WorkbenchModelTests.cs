using FlingLauncher.Services;
using FlingLauncher.Views;

namespace FlingLauncher.Tests;

public class WorkbenchModelTests
{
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
        var model = new WorkbenchModel();

        model.ApplyLibrary(
            Store(Local("zeta local"), Local("Alpha local")),
            new FaugusScan { Rows = [Faugus("g", "Middle faugus")] },
            new SteamScan { Games = [Steam(10, "Beta steam")] });

        Assert.Equal(["Alpha local", "zeta local", "Middle faugus", "Beta steam"],
            model.Rows.Select(r => r.Name));
        Assert.Equal(["Local", "Local", "Faugus", "Steam"], model.Rows.Select(r => r.Kind));
        Assert.Equal("Alpha local", model.Selected!.Name);
    }

    [Fact]
    public void Apply_library_keeps_the_current_selection_by_game_id()
    {
        var model = new WorkbenchModel();
        var store = Store(Local("Alpha"), Local("Beta"));
        model.ApplyLibrary(store, null, new SteamScan());
        var beta = model.Rows[1];
        model.Select(beta);

        model.ApplyLibrary(Store(store.LocalGames.ToArray()), null, new SteamScan());

        Assert.NotNull(model.Selected);
        Assert.Equal(beta.Key, model.Selected!.Key);
        Assert.Equal("Beta", model.Selected.Name);
    }

    [Fact]
    public void Apply_library_falls_back_to_first_row_when_selection_vanished()
    {
        var model = new WorkbenchModel();
        model.ApplyLibrary(Store(Local("Alpha")), null, new SteamScan());
        model.Select(model.Rows[0]);

        model.ApplyLibrary(Store(Local("Gamma")), null, new SteamScan());

        Assert.Equal("Gamma", model.Selected!.Name);
        Assert.Single(model.Rows);
    }

    [Fact]
    public void Apply_library_with_no_games_reports_add_a_game()
    {
        var model = new WorkbenchModel();

        model.ApplyLibrary(Store(), null, new SteamScan());

        Assert.Empty(model.Rows);
        Assert.Null(model.Selected);
        Assert.Equal("Add a game to begin.", model.StatusLine);
    }

    [Fact]
    public void Select_clears_releases_of_the_previous_game()
    {
        var model = new WorkbenchModel();
        model.ApplyLibrary(Store(Local("Alpha"), Local("Beta")), null, new SteamScan());
        model.Releases.Add(Release("old"));
        Assert.Single(model.Releases);

        model.Select(model.Rows[1]);

        Assert.Empty(model.Releases);
        Assert.Equal("Beta", model.Selected!.Name);
        Assert.False(model.StatusAttention);
    }

    [Fact]
    public void Apply_releases_accepts_the_current_generation()
    {
        var model = new WorkbenchModel();
        model.ApplyLibrary(Store(Local("Alpha")), null, new SteamScan());
        var row = model.Selected!;
        var generation = model.NextGeneration();

        model.ApplyReleases(row, generation, [Release("v1"), Release("v2")], "");

        Assert.Equal(["v1", "v2"], model.Releases.Select(r => r.Label));
        Assert.Equal("2 releases for Alpha.", model.StatusLine);
        Assert.False(model.StatusAttention);
    }

    [Fact]
    public void Apply_releases_drops_stale_generations()
    {
        var model = new WorkbenchModel();
        model.ApplyLibrary(Store(Local("Alpha")), null, new SteamScan());
        var row = model.Selected!;
        var generation = model.NextGeneration();
        model.ApplyReleases(row, generation, [Release("current")], "");

        model.ApplyReleases(row, generation - 1, [Release("stale")], "stale error");

        var only = Assert.Single(model.Releases);
        Assert.Equal("current", only.Label);
        Assert.NotEqual("stale error", model.StatusLine);
    }

    [Fact]
    public void Apply_releases_drops_results_for_another_game()
    {
        var model = new WorkbenchModel();
        model.ApplyLibrary(Store(Local("Alpha"), Local("Beta")), null, new SteamScan());
        var selected = model.Selected!;
        var other = model.Rows.First(r => r.Key != selected.Key);
        var generation = model.NextGeneration();

        model.ApplyReleases(other, generation, [Release("wrong game")], "");

        Assert.Empty(model.Releases);
    }

    [Fact]
    public void Apply_releases_error_clears_rows_and_raises_attention()
    {
        var model = new WorkbenchModel();
        model.ApplyLibrary(Store(Local("Alpha")), null, new SteamScan());
        var row = model.Selected!;
        var generation = model.NextGeneration();
        model.ApplyReleases(row, generation, [Release("v1")], "");

        model.ApplyReleases(row, generation, null, "Site refused the search.");

        Assert.Empty(model.Releases);
        Assert.Equal("Site refused the search.", model.StatusLine);
        Assert.True(model.StatusAttention);
    }

    [Fact]
    public void Apply_releases_without_matches_is_an_empty_state()
    {
        var model = new WorkbenchModel();
        model.ApplyLibrary(Store(Local("Alpha")), null, new SteamScan());
        var row = model.Selected!;
        var generation = model.NextGeneration();

        model.ApplyReleases(row, generation, [], "");

        Assert.Empty(model.Releases);
        Assert.Equal("No standalone ZIP found.", model.StatusLine);
        Assert.False(model.StatusAttention);
    }

    [Fact]
    public void Hidden_games_are_collapsed_until_show_hidden_is_enabled()
    {
        var model = new WorkbenchModel();
        var alpha = Local("Alpha");
        var beta = Local("Beta");
        var hiddenKey = new GameId.Local(beta.Id).DiskKey;
        var store = new LibraryStore
        {
            LocalGames = [alpha, beta],
            Profiles = [],
            HiddenGameKeys = [hiddenKey],
        };

        model.ApplyLibrary(store, null, new SteamScan());

        Assert.Equal(["Alpha"], model.RailRows.Select(r => r.Name));
        Assert.Equal(["Alpha", "Beta"], model.Rows.Select(r => r.Name));
        Assert.Equal("Alpha", model.Selected!.Name);
        Assert.True(model.Rows.Single(r => r.Name == "Beta").Hidden);

        model.SetShowHidden(true);

        Assert.Equal(["Alpha", "Beta"], model.RailRows.Select(r => r.Name));
        Assert.True(model.ShowHidden);
    }

    [Fact]
    public void Hiding_every_game_leaves_no_rail_selection_and_reports_all_hidden()
    {
        var model = new WorkbenchModel();
        var alpha = Local("Alpha");
        var store = new LibraryStore
        {
            LocalGames = [alpha],
            Profiles = [],
            HiddenGameKeys = [new GameId.Local(alpha.Id).DiskKey],
        };

        model.ApplyLibrary(store, null, new SteamScan());

        Assert.Empty(model.RailRows);
        Assert.Null(model.Selected);
        Assert.Contains("All games are hidden", model.StatusLine, StringComparison.Ordinal);
    }

    [Fact]
    public void Selection_after_refresh_keeps_the_game_id()
    {
        var model = new WorkbenchModel();
        model.ApplyLibrary(Store(Local("Alpha"), Local("Beta")), null, new SteamScan());
        var second = model.Rows[1].Id;

        model.SelectionAfterRefresh(second);

        Assert.Equal(second.DiskKey, model.Selected!.Key);
    }

    [Fact]
    public void Apply_downloaded_is_scoped_to_the_selected_game_and_cleared_on_select()
    {
        var model = new WorkbenchModel();
        model.ApplyLibrary(Store(Local("Alpha"), Local("Beta")), null, new SteamScan());
        var row = model.Selected!;
        var release = Release("cached");
        var record = new ReleaseRecord
        {
            Label = "cached", PageUrl = release.PageUrl.ToString(),
            DownloadUrl = release.DownloadUrl.ToString(), GameKey = row.Key, Sha256 = new string('a', 64),
        };
        var download = new TrainerDownload.DownloadedTrainer("/tmp/cached", record, release);

        model.ApplyDownloaded(row, [download]);
        Assert.Single(model.Downloaded);

        model.ApplyDownloaded(model.Rows[1], [download]);
        Assert.Single(model.Downloaded);

        model.Select(model.Rows[1]);
        Assert.Empty(model.Downloaded);
    }

    [Fact]
    public void Selection_after_refresh_falls_back_to_the_first_row()
    {
        var model = new WorkbenchModel();
        model.ApplyLibrary(Store(Local("Alpha"), Local("Beta")), null, new SteamScan());

        model.SelectionAfterRefresh(new GameId.Local(Guid.NewGuid()));

        Assert.Equal(model.Rows[0].Key, model.Selected!.Key);
    }
}
