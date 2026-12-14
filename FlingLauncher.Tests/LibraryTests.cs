using FlingLauncher.Services;

namespace FlingLauncher.Tests;

public class LibraryTests
{
    static string NewTempRoot()
    {
        var dir = Path.Combine(Path.GetTempPath(), "flingtests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>Writes an appmanifest in the flat shape the VDF reader accepts, plus the install dir.</summary>
    static void WriteManifest(string libraryRoot, uint appId, string name, string installDir)
    {
        var steamapps = Path.Combine(libraryRoot, "steamapps");
        Directory.CreateDirectory(Path.Combine(steamapps, "common", installDir));
        File.WriteAllText(Path.Combine(steamapps, $"appmanifest_{appId}.acf"), $$"""
            {
                "appid" "{{appId}}"
                "name" "{{name}}"
                "installdir" "{{installDir}}"
            }
            """);
    }

    static void WriteLibraryFolders(string root, params string[] libraryRoots)
    {
        var steamapps = Path.Combine(root, "steamapps");
        Directory.CreateDirectory(steamapps);
        var entries = string.Join("\n", libraryRoots.Select((p, i) =>
            $"    \"{i}\"\n    {{\n        \"path\" \"{p}\"\n    }}"));
        File.WriteAllText(Path.Combine(steamapps, "libraryfolders.vdf"), $"{{\n{entries}\n}}\n");
    }

    [Fact]
    public void Discovers_games_across_two_library_roots_with_spaces()
    {
        var temp = NewTempRoot();
        var root = Path.Combine(temp, "Steam Root One");
        var extra = Path.Combine(temp, "Second Library Folder");
        WriteManifest(root, 620, "Portal 2", "Portal 2");
        WriteManifest(extra, 1145360, "Hades", "Hades");
        WriteLibraryFolders(root, root, extra);

        var scan = SteamDiscovery.Discover(root);

        Assert.Empty(scan.Warnings);
        Assert.Equal([620u, 1145360u], scan.Games.Select(g => g.AppId));
        Assert.Equal(Path.Combine(extra, "steamapps", "common", "Hades"), scan.Games[1].InstallDir);
        Assert.Equal(root, scan.Games[1].SteamRoot);
        Assert.Equal(Path.Combine(extra, "steamapps", "compatdata", "1145360"), scan.Games[1].CompatData);
    }

    [Fact]
    public void Broken_manifest_yields_warning_not_crash()
    {
        var root = Path.Combine(NewTempRoot(), "Steam");
        WriteManifest(root, 620, "Portal 2", "Portal 2");
        File.WriteAllText(Path.Combine(root, "steamapps", "appmanifest_999.acf"), "this is { not a manifest");

        var scan = SteamDiscovery.Discover(root);

        Assert.Single(scan.Games);
        Assert.Equal(620u, scan.Games[0].AppId);
        Assert.Contains(scan.Warnings, w => w.Contains("Could not parse", StringComparison.Ordinal));
    }

    [Fact]
    public void Manifest_appid_mismatch_is_skipped_with_warning()
    {
        var root = Path.Combine(NewTempRoot(), "Steam");
        var steamapps = Path.Combine(root, "steamapps");
        Directory.CreateDirectory(Path.Combine(steamapps, "common", "Wrong"));
        File.WriteAllText(Path.Combine(steamapps, "appmanifest_777.acf"), """
            {
                "appid" "778"
                "name" "Wrong"
                "installdir" "Wrong"
            }
            """);

        var scan = SteamDiscovery.Discover(root);

        Assert.Empty(scan.Games);
        Assert.Contains(scan.Warnings, w => w.Contains("appid mismatch", StringComparison.Ordinal));
    }

    [Fact]
    public void Duplicate_appid_from_distinct_paths_warns_and_skips()
    {
        var temp = NewTempRoot();
        var root = Path.Combine(temp, "Steam");
        var other = Path.Combine(temp, "Other Library");
        WriteManifest(root, 620, "Portal 2", "Portal 2");
        WriteManifest(other, 620, "Portal 2 Duplicate", "Portal 2 Copy");
        WriteLibraryFolders(root, root, other);

        var scan = SteamDiscovery.Discover(root);

        var game = Assert.Single(scan.Games);
        Assert.Equal(Path.Combine(root, "steamapps", "common", "Portal 2"), game.InstallDir);
        Assert.Contains(scan.Warnings, w => w.Contains("Duplicate AppID 620", StringComparison.Ordinal));
    }

    [Fact]
    public void Missing_library_vdf_scans_root_only_without_warning()
    {
        var root = Path.Combine(NewTempRoot(), "Steam");
        WriteManifest(root, 620, "Portal 2", "Portal 2");

        var scan = SteamDiscovery.Discover(root);

        Assert.Empty(scan.Warnings);
        Assert.Single(scan.Games);
    }

    [Fact]
    public void Invalid_explicit_root_blocks_only_steam()
    {
        var missing = Path.Combine(NewTempRoot(), "nope");

        var scan = SteamDiscovery.Discover(missing);

        Assert.Empty(scan.Games);
        Assert.Contains(scan.Warnings, w => w.Contains("does not exist", StringComparison.Ordinal));
    }

    [Fact]
    public void Absent_compatdata_prefix_keeps_standard_expected_path()
    {
        var root = Path.Combine(NewTempRoot(), "Steam");
        WriteManifest(root, 620, "Portal 2", "Portal 2");

        var scan = SteamDiscovery.Discover(root);
        var game = Assert.Single(scan.Games);

        Assert.Equal(Path.Combine(root, "steamapps", "compatdata", "620"), game.CompatData);
        Assert.False(Directory.Exists(game.CompatData));
    }

    [Fact]
    public void Local_entries_work_without_steam()
    {
        TestAppBuilder.ResetHome();
        var profileId = Guid.NewGuid();
        var gameId = Guid.NewGuid();
        var store = new LibraryStore
        {
            Profiles =
            [
                new PrefixProfile
                {
                    Id = profileId,
                    Label = "Shared prefix",
                    PrefixRoot = "/tmp/flingtests/prefix",
                    ProtonDir = "/tmp/flingtests/GE-Proton 10 25",
                },
            ],
            LocalGames =
            [
                new LocalGame
                {
                    Id = gameId,
                    Name = "Manual Game",
                    GameExe = "/games/Manual/game.exe",
                    ProfileId = profileId,
                },
            ],
        };

        Library.Save(store);
        var loaded = Library.Load();

        var profile = Assert.Single(loaded.Profiles);
        var game = Assert.Single(loaded.LocalGames);
        Assert.Equal("Shared prefix", profile.Label);
        Assert.Equal(gameId, game.Id);
        Assert.Equal(profileId, game.ProfileId);
        Assert.Equal("", game.RunningExe);
    }

    [Fact]
    public void Missing_file_is_an_empty_library()
    {
        TestAppBuilder.ResetHome();

        var store = Library.Load();

        Assert.False(File.Exists(Library.ConfigFile));
        Assert.Empty(store.Profiles);
        Assert.Empty(store.LocalGames);
        Assert.Equal(1, store.Version);
    }

    [Fact]
    public void Invalid_library_json_is_reported_and_not_modified()
    {
        const string garbage = "{ this is not valid json";
        TestAppBuilder.ResetHome(garbage);
        Assert.True(File.Exists(Library.ConfigFile));

        var error = Assert.Throws<Library.LibraryReadException>(() => Library.Load());

        Assert.Contains("not modified", error.Message, StringComparison.Ordinal);
        Assert.Equal(garbage, File.ReadAllText(Library.ConfigFile));
    }

    [Theory]
    [InlineData("""{"Version":0,"Profiles":[],"LocalGames":[]}""")]
    [InlineData("""{"Version":2,"Profiles":[],"LocalGames":[]}""")]
    [InlineData("""{"Version":99,"Profiles":[],"LocalGames":[]}""")]
    public void Unsupported_library_version_is_rejected(string json)
    {
        TestAppBuilder.ResetHome(json);

        var error = Assert.Throws<Library.LibraryReadException>(() => Library.Load());

        Assert.Contains("Unsupported library version", error.Message, StringComparison.Ordinal);
        Assert.Equal(json, File.ReadAllText(Library.ConfigFile));
    }

    [Fact]
    public void Save_roundtrips_atomically()
    {
        TestAppBuilder.ResetHome();
        var profile = new PrefixProfile
        {
            Id = Guid.NewGuid(),
            Label = "One",
            PrefixRoot = "/tmp/flingtests/prefix",
            ProtonDir = "/tmp/flingtests/proton",
        };

        Library.Save(new LibraryStore { Profiles = [profile] });
        Assert.False(File.Exists(Library.ConfigFile + ".tmp"));
        Assert.Equal("One", Assert.Single(Library.Load().Profiles).Label);

        var renamed = profile with { Label = "Two" };
        Library.Save(new LibraryStore { Profiles = [renamed] });
        Assert.False(File.Exists(Library.ConfigFile + ".tmp"));
        Assert.Equal("Two", Assert.Single(Library.Load().Profiles).Label);
    }

    [Fact]
    public void Two_games_sharing_a_profile_get_separate_download_buckets()
    {
        TestAppBuilder.ResetHome();
        var profileId = Guid.NewGuid();
        var one = new LocalGame { Id = Guid.NewGuid(), Name = "One", GameExe = "/games/one.exe", ProfileId = profileId };
        var two = new LocalGame { Id = Guid.NewGuid(), Name = "Two", GameExe = "/games/two.exe", ProfileId = profileId };
        Library.Save(new LibraryStore
        {
            Profiles =
            [
                new PrefixProfile
                {
                    Id = profileId,
                    Label = "Shared",
                    PrefixRoot = "/tmp/flingtests/prefix",
                    ProtonDir = "/tmp/flingtests/proton",
                },
            ],
            LocalGames = [one, two],
        });
        var loaded = Library.Load();
        Assert.All(loaded.LocalGames, g => Assert.Equal(profileId, g.ProfileId));

        var url = new Uri("https://flingtrainer.com/wp-content/uploads/2024/06/shared-trainer.zip");
        var first = TrainerDownload.TrainerDir(new GameId.Local(one.Id).DiskKey, url);
        var second = TrainerDownload.TrainerDir(new GameId.Local(two.Id).DiskKey, url);

        Assert.NotEqual(first, second);
        Assert.Equal(first, TrainerDownload.TrainerDir(new GameId.Local(one.Id).DiskKey, url));
        Assert.StartsWith(Path.GetFullPath(Library.DataDir), Path.GetFullPath(first));
    }

    [Fact]
    public void Disk_keys_follow_the_documented_shape()
    {
        Assert.Equal("steam-289070", new GameId.Steam(289070).DiskKey);
        Assert.Equal("local-" + Guid.Empty, new GameId.Local(Guid.Empty).DiskKey);
        Assert.Equal("faugus-civ", new GameId.Faugus("civ", "Civilization VI", "/g.exe", "/p", false).DiskKey);
    }

    // ---- Faugus import (trimmed games.json) ----

    static FaugusScan ReadFaugus(string json)
    {
        TestAppBuilder.ResetHome();
        var file = FaugusImport.GamesJsonFile();
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, json);
        return FaugusImport.ReadRows() ?? throw new InvalidOperationException("Expected a scan for an existing games.json.");
    }

    [Fact]
    public void Faugus_reads_trimmed_row_with_existing_prefix_and_ignores_unknown_fields()
    {
        var scan = ReadFaugus("""
            [
              {
                "gameid": "civ6",
                "title": "Civilization VI",
                "path": "/games/Civ6/Civ6.exe",
                "prefix": "/tmp/flingtests/prefixes/civ6",
                "runner": "Default",
                "disable_umu": false,
                "launch_args": "-dx11 -windowed",
                "hooks": ["pre", "post"],
                "unknown_object": {"a": 1}
              }
            ]
            """);

        Assert.Empty(scan.Warnings);
        var row = Assert.Single(scan.Rows);
        Assert.Equal("civ6", row.GameId);
        Assert.Equal("Civilization VI", row.Title);
        Assert.Equal("/games/Civ6/Civ6.exe", row.Path);
        Assert.Equal("/tmp/flingtests/prefixes/civ6", row.Prefix);
        Assert.Equal("Default", row.Runner);
        Assert.False(row.DisableUmu);
        Assert.True(row.Importable);
    }

    [Theory]
    [InlineData("false", false, true)]
    [InlineData("\"false\"", false, true)]
    [InlineData("\"FALSE\"", false, true)]
    [InlineData("\"\"", false, true)]
    [InlineData("null", false, true)]
    [InlineData("true", true, false)]
    [InlineData("\"yes\"", true, false)]
    [InlineData("\"1\"", true, false)]
    [InlineData("1", true, false)]
    public void Faugus_disable_umu_variants_follow_the_wire_format(string raw, bool disabled, bool importable)
    {
        var scan = ReadFaugus($$"""
            [{"gameid":"g1","title":"Game","path":"/games/g.exe","disable_umu":{{raw}}}]
            """);

        var row = Assert.Single(scan.Rows);
        Assert.Equal(disabled, row.DisableUmu);
        Assert.Equal(importable, row.Importable);
    }

    [Fact]
    public void Faugus_missing_disable_umu_means_enabled()
    {
        var row = Assert.Single(ReadFaugus("""
            [{"gameid":"g1","title":"Game","path":"/games/g.exe"}]
            """).Rows);

        Assert.False(row.DisableUmu);
        Assert.True(row.Importable);
    }

    [Fact]
    public void Faugus_nonexistent_exe_path_is_surfaced_but_non_exe_is_not()
    {
        var scan = ReadFaugus("""
            [
              {"gameid": "gone", "title": "Gone", "path": "/nonexistent/missing.exe"},
              {"gameid": "doc", "title": "Doc", "path": "/games/manual.pdf"}
            ]
            """);

        Assert.Equal(2, scan.Rows.Count);
        Assert.True(scan.Rows[0].Importable);
        Assert.Equal("/nonexistent/missing.exe", scan.Rows[0].Path);
        Assert.False(scan.Rows[1].Importable);
    }

    [Fact]
    public void Faugus_invalid_rows_do_not_discard_valid_ones()
    {
        var scan = ReadFaugus("""
            [
              {"title": "No id", "path": "/games/a.exe"},
              {"gameid": "no-title", "path": "/games/b.exe"},
              {"gameid": "no-path", "title": "No path"},
              {"gameid": "wemod", "title": "WeMod entry", "path": "/games/c.exe", "disable_umu": true},
              {"gameid": "good", "title": "Good", "path": "/games/good.exe"}
            ]
            """);

        Assert.Equal(5, scan.Rows.Count);
        var importable = scan.Rows.Where(r => r.Importable).ToList();
        Assert.Equal("good", Assert.Single(importable).GameId);
    }

    [Fact]
    public void Faugus_duplicate_gameid_warns_and_drops_later_row()
    {
        var scan = ReadFaugus("""
            [
              {"gameid": "dup", "title": "One", "path": "/games/one.exe"},
              {"gameid": "dup", "title": "Two", "path": "/games/two.exe"}
            ]
            """);

        Assert.Contains(scan.Warnings, w => w.Contains("Duplicate Faugus gameid 'dup'", StringComparison.Ordinal));
        var only = Assert.Single(scan.Rows);
        Assert.Equal("One", only.Title);
    }

    [Fact]
    public void Faugus_unsafe_gameid_is_not_importable()
    {
        var scan = ReadFaugus("""
            [
              {"gameid": "../escape", "title": "Traversal", "path": "/games/a.exe"},
              {"gameid": "--flag", "title": "Flag", "path": "/games/b.exe"},
              {"gameid": "valid_id-1", "title": "Valid", "path": "/games/c.exe"}
            ]
            """);

        var importable = scan.Rows.Where(r => r.Importable).ToList();
        Assert.Equal("valid_id-1", Assert.Single(importable).GameId);
    }

    [Fact]
    public void Faugus_missing_file_returns_null()
    {
        TestAppBuilder.ResetHome();
        Assert.False(File.Exists(FaugusImport.GamesJsonFile()));
        Assert.Null(FaugusImport.ReadRows());
    }

    [Fact]
    public void Faugus_invalid_json_is_reported_without_throwing()
    {
        var scan = ReadFaugus("{ not an array ]");

        Assert.Empty(scan.Rows);
        Assert.Contains(scan.Warnings, w => w.Contains("Could not parse", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("civ6", true)]
    [InlineData("Civ_6-1", true)]
    [InlineData("1abc", true)]
    [InlineData("", false)]
    [InlineData("-leading", false)]
    [InlineData("has space", false)]
    [InlineData("dot.dot", false)]
    public void Faugus_game_id_validation_is_ascii_safe(string id, bool valid)
    {
        Assert.Equal(valid, FaugusImport.IsValidGameId(id));
    }
}
