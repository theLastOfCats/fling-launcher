using FlingLauncher.Services;

namespace FlingLauncher.Tests;

public class FaugusImportTests
{
    static FaugusScan ReadFaugus(string json)
    {
        TestAppBuilder.ResetHome();
        File.WriteAllText(FaugusImport.GamesJsonFile(), json);
        return FaugusImport.ReadRows() ?? throw new InvalidOperationException("Expected a scan for an existing games.json.");
    }

    [Fact]
    public void Reads_trimmed_row_with_existing_prefix_and_ignores_unknown_fields()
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
    public void Disable_umu_variants_follow_the_faugus_wire_format(string raw, bool disabled, bool importable)
    {
        var scan = ReadFaugus($$"""
            [{"gameid":"g1","title":"Game","path":"/games/g.exe","disable_umu":{{raw}}}]
            """);

        var row = Assert.Single(scan.Rows);
        Assert.Equal(disabled, row.DisableUmu);
        Assert.Equal(importable, row.Importable);
    }

    [Fact]
    public void Missing_disable_umu_means_enabled()
    {
        var row = Assert.Single(ReadFaugus("""
            [{"gameid":"g1","title":"Game","path":"/games/g.exe"}]
            """).Rows);

        Assert.False(row.DisableUmu);
        Assert.True(row.Importable);
    }

    [Fact]
    public void Nonexistent_exe_path_is_still_surfaced_but_non_exe_is_not()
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
    public void Invalid_rows_do_not_discard_valid_ones()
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
    public void Duplicate_faugus_gameid_warns()
    {
        var scan = ReadFaugus("""
            [
              {"gameid": "dup", "title": "One", "path": "/games/one.exe"},
              {"gameid": "dup", "title": "Two", "path": "/games/two.exe"}
            ]
            """);

        Assert.Contains(scan.Warnings, w => w.Contains("Duplicate Faugus gameid 'dup'", StringComparison.Ordinal));
    }

    [Fact]
    public void Missing_file_returns_null()
    {
        TestAppBuilder.ResetHome();
        Assert.False(File.Exists(FaugusImport.GamesJsonFile()));
        Assert.Null(FaugusImport.ReadRows());
    }

    [Fact]
    public void Invalid_json_is_reported_without_throwing()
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
    public void Game_id_validation_is_ascii_safe(string id, bool valid)
    {
        Assert.Equal(valid, FaugusImport.IsValidGameId(id));
    }
}
