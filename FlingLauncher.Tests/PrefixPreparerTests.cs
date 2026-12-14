using FlingLauncher.Services;

namespace FlingLauncher.Tests;

public class PrefixPreparerTests
{
    const string PrefixRoot = "/tmp/flingtests/prefix root";
    const string ProtonDir = "/tmp/flingtests/GE-Proton 10 25";

    static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "flingtests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void Missing_verbs_truth_table()
    {
        Assert.Equal([], PrefixPreparer.MissingVerbs(new RuntimeStatus { DotNetReady = true, VcReady = true }));
        Assert.Equal(["vcrun2022"], PrefixPreparer.MissingVerbs(new RuntimeStatus { DotNetReady = true, VcReady = false }));
        Assert.Equal(["dotnet48"], PrefixPreparer.MissingVerbs(new RuntimeStatus { DotNetReady = false, VcReady = true }));
        Assert.Equal(["vcrun2022", "dotnet48"],
            PrefixPreparer.MissingVerbs(new RuntimeStatus { DotNetReady = false, VcReady = false }));
    }

    [Fact]
    public void Missing_verbs_reports_nothing_for_a_ready_status()
    {
        Assert.Empty(PrefixPreparer.MissingVerbs(new RuntimeStatus { DotNetReady = true, VcReady = true }));
    }

    [Theory]
    [InlineData("win10", "win10")]
    [InlineData("win11", "win11")]
    [InlineData("winxp", "winxp")]
    [InlineData(" win7\r\n", "win7")]
    public void Version_token_accepts_known_wine_tokens_case_preserved(string raw, string expected)
    {
        Assert.Equal(expected, PrefixPreparer.ValidateVersionToken(raw));
    }

    [Theory]
    [InlineData("windows10")]
    [InlineData("WIN10")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("win10 extra")]
    public void Version_token_rejects_everything_else(string raw)
    {
        Assert.Throws<PrefixPreparer.PrepareException>(() => PrefixPreparer.ValidateVersionToken(raw));
    }

    [Fact]
    public void Umu_init_command_is_exact_argv_without_a_shell()
    {
        var spec = PrefixPreparer.UmuInitCommand(PrefixRoot, ProtonDir);

        Assert.Equal("umu-run", spec.Executable);
        Assert.Equal([""], spec.Arguments);
        Assert.Equal(PrefixRoot, spec.Environment["WINEPREFIX"]);
        Assert.Equal(ProtonDir, spec.Environment["PROTONPATH"]);
        Assert.Equal("umu-default", spec.Environment["GAMEID"]);
        Assert.Equal("none", spec.Environment["STORE"]);
        Assert.Equal(4, spec.Environment.Count);
        Assert.False(spec.Environment.ContainsKey("PROTON_VERB"));

        var psi = spec.ToStartInfo();
        Assert.Equal([""], psi.ArgumentList);
        Assert.False(psi.UseShellExecute);
    }

    [Fact]
    public void Umu_winetricks_orders_only_missing_known_verbs()
    {
        var spec = PrefixPreparer.UmuWinetricksCommand(PrefixRoot, ProtonDir, ["dotnet48", "vcrun2022"]);

        Assert.Equal("umu-run", spec.Executable);
        Assert.Equal(["winetricks", "--force", "vcrun2022", "dotnet48"], spec.Arguments);
        Assert.Equal(PrefixRoot, spec.Environment["WINEPREFIX"]);
        Assert.Equal(ProtonDir, spec.Environment["PROTONPATH"]);
        Assert.Equal("umu-default", spec.Environment["GAMEID"]);
        Assert.Equal("none", spec.Environment["STORE"]);

        var onlyOne = PrefixPreparer.UmuWinetricksCommand(PrefixRoot, ProtonDir, ["dotnet48", "bogus"]);
        Assert.Equal(["winetricks", "--force", "dotnet48"], onlyOne.Arguments);

        var none = PrefixPreparer.UmuWinetricksCommand(PrefixRoot, ProtonDir, []);
        Assert.Equal(["winetricks", "--force"], none.Arguments);
    }

    [Fact]
    public void Umu_winecfg_version_query_and_restore_shapes()
    {
        var query = PrefixPreparer.UmuWinecfgVersion(PrefixRoot, ProtonDir, "win10", query: true);
        Assert.Equal(["winecfg", "/v"], query.Arguments);
        Assert.Equal("runinprefix", query.Environment["PROTON_VERB"]);

        var restore = PrefixPreparer.UmuWinecfgVersion(PrefixRoot, ProtonDir, "win10", query: false);
        Assert.Equal(["winecfg", "-v", "win10"], restore.Arguments);
        Assert.Equal("runinprefix", restore.Environment["PROTON_VERB"]);
    }

    [Fact]
    public void Protontricks_winetricks_starts_with_app_id_and_quiet_flag()
    {
        var spec = PrefixPreparer.ProtontricksWinetricks(289070, ["vcrun2022", "dotnet48"]);

        Assert.Equal("protontricks", spec.Executable);
        Assert.Equal("289070", spec.Arguments[0]);
        Assert.Equal("-q", spec.Arguments[1]);
        Assert.Equal(["289070", "-q", "--force", "vcrun2022", "dotnet48"], spec.Arguments);

        var none = PrefixPreparer.ProtontricksWinetricks(289070, []);
        Assert.Equal(["289070", "-q", "--force"], none.Arguments);
    }

    [Fact]
    public void Proton_dir_from_config_info_resolves_files_share_fonts()
    {
        var root = NewTempDir();
        var protonDir = Path.Combine(root, "GE-Proton 10 25");
        Directory.CreateDirectory(protonDir);
        File.WriteAllText(Path.Combine(protonDir, "proton"), "");
        var prefix = Path.Combine(root, "prefix");
        Directory.CreateDirectory(prefix);
        File.WriteAllText(Path.Combine(prefix, "config_info"),
            "unix\n" + Path.Combine(protonDir, "files", "share", "fonts") + "/\n");

        Assert.Equal(protonDir, PrefixPreparer.ProtonDirFromConfigInfo(prefix));
    }

    [Fact]
    public void Proton_dir_from_config_info_resolves_dist_share_fonts()
    {
        var root = NewTempDir();
        var protonDir = Path.Combine(root, "Proton - Experimental");
        Directory.CreateDirectory(protonDir);
        File.WriteAllText(Path.Combine(protonDir, "proton"), "");
        var prefix = Path.Combine(root, "pfx");
        Directory.CreateDirectory(prefix);
        File.WriteAllText(Path.Combine(prefix, "config_info"),
            "unix\n" + Path.Combine(protonDir, "dist", "share", "fonts") + "/\n");

        Assert.Equal(protonDir, PrefixPreparer.ProtonDirFromConfigInfo(prefix));
    }

    [Fact]
    public void Proton_dir_from_config_info_requires_the_proton_executable()
    {
        var root = NewTempDir();
        var protonDir = Path.Combine(root, "Proton No Binary");
        Directory.CreateDirectory(protonDir);
        var prefix = Path.Combine(root, "prefix");
        Directory.CreateDirectory(prefix);
        File.WriteAllText(Path.Combine(prefix, "config_info"),
            "unix\n" + Path.Combine(protonDir, "files", "share", "fonts") + "/\n");

        Assert.Null(PrefixPreparer.ProtonDirFromConfigInfo(prefix));
    }

    [Fact]
    public void Protontricks_winecfg_rejects_unwhitelisted_version_token()
    {
        Assert.Throws<PrefixPreparer.PrepareException>(() =>
            PrefixPreparer.ProtontricksWinecfg(289070, query: false, token: "win10; rm -rf /"));
    }

    [Fact]
    public void Proton_dir_from_config_info_missing_file_is_null()
    {
        var prefix = NewTempDir();
        Assert.Null(PrefixPreparer.ProtonDirFromConfigInfo(prefix));
        Assert.Null(PrefixPreparer.ProtonDirFromConfigInfo(Path.Combine(prefix, "absent")));
    }
}
