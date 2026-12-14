using FlingLauncher.Linux;
using FlingLauncher.Services;

namespace FlingLauncher.Tests;

public class PrefixOrchestrationTests : IDisposable
{
    const string EmptyReg = "WINE REGISTRY Version 2\n#arch=win64\n";
    const string ReadyReg =
        "WINE REGISTRY Version 2\n#arch=win64\n" +
        "[Software\\\\Microsoft\\\\NET Framework Setup\\\\NDP\\\\v4\\\\Full] 1\n" +
        "\"Install\"=dword:00000001\n\"Release\"=dword:00081f60\n" +
        "[Software\\\\Wow6432Node\\\\Microsoft\\\\NET Framework Setup\\\\NDP\\\\v4\\\\Full] 1\n" +
        "\"Install\"=dword:00000001\n\"Release\"=dword:00081f60\n" +
        "[Software\\\\Microsoft\\\\VisualStudio\\\\14.0\\\\VC\\\\Runtimes\\\\x64] 1\n" +
        "\"Installed\"=dword:00000001\n\"Major\"=dword:0000000e\n\"Minor\"=dword:0000002e\n" +
        "[Software\\\\Wow6432Node\\\\Microsoft\\\\VisualStudio\\\\14.0\\\\VC\\\\Runtimes\\\\x86] 1\n" +
        "\"Installed\"=dword:00000001\n\"Major\"=dword:0000000e\n\"Minor\"=dword:0000002e\n";

    sealed class FakeRunner : IProcessRunner
    {
        public List<ProcessSpec> Calls { get; } = [];
        public Func<ProcessSpec, (int Exit, string Output)> Handler { get; set; } = _ => (0, "");

        public Task<(int ExitCode, string Output)> RunAsync(ProcessSpec spec, CancellationToken cancellation = default)
        {
            Calls.Add(spec);
            return Task.FromResult(Handler(spec));
        }
    }

    static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "flingtests", "orchestration", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    public PrefixOrchestrationTests()
    {
        LinuxProcess.FakeProcesses = [];
    }

    public void Dispose()
    {
        LinuxProcess.FakeProcesses = null;
    }

    static string ProtonDir(string root)
    {
        var dir = Path.Combine(root, "Proton 10");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "proton"), "");
        return dir;
    }

    [Fact]
    public async Task Prepare_local_initializes_installs_missing_verbs_and_restores_windows_version()
    {
        var root = NewTempDir();
        var proton = ProtonDir(root);
        var prefix = Path.Combine(root, "owned prefix");
        var profile = new PrefixProfile
        {
            Id = Guid.NewGuid(), Label = "Owned", PrefixRoot = prefix, ProtonDir = proton, Owned = true,
        };
        var runner = new FakeRunner();
        runner.Handler = spec =>
        {
            if (spec.Executable == "umu-run" && spec.Arguments.Count == 1 && spec.Arguments[0] == "")
            {
                Directory.CreateDirectory(prefix);
                File.WriteAllText(Path.Combine(prefix, "system.reg"), EmptyReg);
                Directory.CreateSymbolicLink(Path.Combine(prefix, "pfx"), ".");
                return (0, "initialized");
            }
            var joined = string.Join(' ', spec.Arguments);
            if (joined == "winecfg /v") return (0, "win10\n");
            if (joined.StartsWith("winetricks "))
            {
                Assert.Contains("vcrun2022", joined);
                Assert.Contains("dotnet48", joined);
                File.WriteAllText(Path.Combine(prefix, "system.reg"), ReadyReg);
                return (0, "installed");
            }
            if (joined == "winecfg -v win10") return (0, "");
            return (0, "");
        };

        var stages = new List<string>();
        var outcome = await PrefixPreparer.PrepareLocalAsync(profile, runner, stages.Add, TestContext.Current.CancellationToken);

        Assert.True(outcome.Ok, outcome.Message);
        var installStage = "Installing missing runtimes (vcrun2022, dotnet48)…";
        var restoreStage = "Restoring Windows version 'win10'…";
        Assert.Contains(installStage, stages);
        Assert.Contains(restoreStage, stages);
        Assert.True(stages.IndexOf(installStage) < stages.IndexOf(restoreStage));
        var waitStage = "Waiting for wineserver to exit…";
        var verifyStage = "Verifying runtimes…";
        Assert.Contains(waitStage, stages);
        Assert.Contains(verifyStage, stages);
        Assert.True(stages.IndexOf(restoreStage) < stages.IndexOf(waitStage));
        Assert.True(stages.IndexOf(waitStage) < stages.IndexOf(verifyStage));
        var verbs = runner.Calls.Select(c => string.Join(' ', c.Arguments)).ToList();
        Assert.Contains("", verbs); // umu-run init
        Assert.Contains("winecfg /v", verbs);
        Assert.Contains("winetricks --force vcrun2022 dotnet48", verbs);
        Assert.Contains("winecfg -v win10", verbs);
        Assert.True(verbs.IndexOf("winetricks --force vcrun2022 dotnet48") < verbs.IndexOf("winecfg -v win10"));
    }

    [Fact]
    public async Task Prepare_local_restores_windows_version_when_installer_fails()
    {
        var root = NewTempDir();
        var proton = ProtonDir(root);
        var prefix = Path.Combine(root, "owned prefix");
        Directory.CreateDirectory(prefix);
        File.WriteAllText(Path.Combine(prefix, "system.reg"), EmptyReg);
        Directory.CreateSymbolicLink(Path.Combine(prefix, "pfx"), ".");
        var profile = new PrefixProfile
        {
            Id = Guid.NewGuid(), Label = "Owned", PrefixRoot = prefix, ProtonDir = proton, Owned = true,
        };
        var runner = new FakeRunner();
        runner.Handler = spec =>
        {
            var joined = string.Join(' ', spec.Arguments);
            if (joined == "winecfg /v") return (0, "win7\r\n");
            if (joined.StartsWith("winetricks ")) return (1, "installer failed hard");
            if (joined == "winecfg -v win7") return (0, "");
            return (0, "");
        };

        var outcome = await PrefixPreparer.PrepareLocalAsync(profile, runner, ct: TestContext.Current.CancellationToken);

        Assert.False(outcome.Ok);
        Assert.Contains("Installer failed", outcome.Message, StringComparison.Ordinal);
        Assert.Contains("installer failed hard", outcome.Message, StringComparison.Ordinal);
        Assert.Contains(runner.Calls, c => string.Join(' ', c.Arguments) == "winecfg -v win7");
    }

    [Fact]
    public async Task Prepare_local_backs_up_existing_external_prefix_before_installing_missing_verbs()
    {
        var root = NewTempDir();
        var proton = ProtonDir(root);
        var prefix = Path.Combine(root, "external-prefix");
        Directory.CreateDirectory(prefix);
        File.WriteAllText(Path.Combine(prefix, "system.reg"), EmptyReg);
        Directory.CreateSymbolicLink(Path.Combine(prefix, "pfx"), ".");
        var profile = new PrefixProfile
        {
            Id = Guid.NewGuid(), Label = "External", PrefixRoot = prefix, ProtonDir = proton, Owned = false,
        };
        var runner = new FakeRunner();
        runner.Handler = spec =>
        {
            if (spec.Executable == "cp")
            {
                var dest = spec.Arguments[^1];
                Directory.CreateDirectory(dest);
                File.WriteAllText(Path.Combine(dest, "system.reg"), EmptyReg);
                return (0, "");
            }
            var joined = string.Join(' ', spec.Arguments);
            if (joined == "winecfg /v") return (0, "win10\n");
            if (joined.StartsWith("winetricks "))
            {
                File.WriteAllText(Path.Combine(prefix, "system.reg"), ReadyReg);
                return (0, "installed");
            }
            if (joined == "winecfg -v win10") return (0, "");
            return (0, "");
        };

        var outcome = await PrefixPreparer.PrepareLocalAsync(profile, runner, ct: TestContext.Current.CancellationToken);

        Assert.True(outcome.Ok, outcome.Message);
        Assert.NotNull(outcome.BackupPath);
        Assert.True(Directory.Exists(Path.Combine(outcome.BackupPath!, "pfx")));
        var backupIndex = runner.Calls.FindIndex(c => c.Executable == "cp");
        var installIndex = runner.Calls.FindIndex(c => string.Join(' ', c.Arguments).StartsWith("winetricks "));
        Assert.True(backupIndex >= 0 && backupIndex < installIndex);
    }

    [Fact]
    public async Task Prepare_steam_backs_up_then_installs_only_missing_verbs_and_restores_version()
    {
        var root = NewTempDir();
        var proton = ProtonDir(root);
        var compat = Path.Combine(root, "compatdata", "289070");
        var pfx = Path.Combine(compat, "pfx");
        Directory.CreateDirectory(pfx);
        File.WriteAllText(Path.Combine(pfx, "system.reg"), EmptyReg);
        File.WriteAllText(Path.Combine(compat, "config_info"),
            "unix\n" + Path.Combine(proton, "files", "share", "fonts") + "/\n");
        var game = new SteamGame
        {
            AppId = 289070, Name = "Civ VI", InstallDir = Path.Combine(root, "game"),
            SteamRoot = Path.Combine(root, "steam"), CompatData = compat,
        };
        var runner = new FakeRunner();
        runner.Handler = spec =>
        {
            var joined = string.Join(' ', spec.Arguments);
            if (spec.Executable == "cp")
            {
                var dest = spec.Arguments[^1];
                Directory.CreateDirectory(dest);
                File.WriteAllText(Path.Combine(dest, "system.reg"), EmptyReg);
                return (0, "");
            }
            if (joined.Contains("printf", StringComparison.Ordinal))
                return (0, pfx + "\0" + proton + "\0");
            if (joined.Contains("timeout 5s", StringComparison.Ordinal)) return (0, "");
            if (joined.Contains("wine winecfg /v", StringComparison.Ordinal)) return (0, "win10\n");
            if (joined.Contains(" -q ", StringComparison.Ordinal))
            {
                File.WriteAllText(Path.Combine(pfx, "system.reg"), ReadyReg);
                return (0, "installed");
            }
            if (joined.Contains("wine winecfg -v win10", StringComparison.Ordinal)) return (0, "");
            return (0, "");
        };

        var stages = new List<string>();
        var outcome = await PrefixPreparer.PrepareSteamAsync(game, game.SteamRoot, runner, stages.Add, TestContext.Current.CancellationToken);

        Assert.True(outcome.Ok, outcome.Message);
        var backupStage = "Backing up prefix…";
        var installStage = "Installing missing runtimes (vcrun2022, dotnet48) via protontricks…";
        var restoreStage = "Restoring Windows version 'win10'…";
        Assert.Contains(backupStage, stages);
        Assert.Contains(installStage, stages);
        Assert.Contains(restoreStage, stages);
        Assert.True(stages.IndexOf(backupStage) < stages.IndexOf(installStage));
        Assert.True(stages.IndexOf(installStage) < stages.IndexOf(restoreStage));
        var waitStage = "Waiting for wineserver to exit…";
        var verifyStage = "Verifying runtimes…";
        Assert.Contains(waitStage, stages);
        Assert.Contains(verifyStage, stages);
        Assert.True(stages.IndexOf(restoreStage) < stages.IndexOf(waitStage));
        Assert.True(stages.IndexOf(waitStage) < stages.IndexOf(verifyStage));
        Assert.NotNull(outcome.BackupPath);
        Assert.True(Directory.Exists(Path.Combine(outcome.BackupPath!, "pfx")));
        var joinedCalls = runner.Calls.Select(c => string.Join(' ', c.Arguments)).ToList();
        var backupIndex = runner.Calls.FindIndex(c => c.Executable == "cp");
        Assert.True(backupIndex >= 0);
        var queryIndex = joinedCalls.FindIndex(a => a.Contains("wine winecfg /v", StringComparison.Ordinal));
        var installIndex = joinedCalls.FindIndex(a => a.Contains(" -q ", StringComparison.Ordinal));
        var restoreIndex = joinedCalls.FindIndex(a => a.Contains("wine winecfg -v win10", StringComparison.Ordinal));
        Assert.True(backupIndex < queryIndex && queryIndex < installIndex && installIndex < restoreIndex);
        Assert.Contains("vcrun2022", joinedCalls[installIndex]);
        Assert.Contains("dotnet48", joinedCalls[installIndex]);
    }

    [Fact]
    public async Task Prepare_steam_aborts_before_install_when_prefix_or_proton_disagrees()
    {
        var root = NewTempDir();
        var proton = ProtonDir(root);
        var compat = Path.Combine(root, "compatdata", "289070");
        var pfx = Path.Combine(compat, "pfx");
        Directory.CreateDirectory(pfx);
        File.WriteAllText(Path.Combine(pfx, "system.reg"), EmptyReg);
        File.WriteAllText(Path.Combine(compat, "config_info"),
            "unix\n" + Path.Combine(proton, "files", "share", "fonts") + "/\n");
        var game = new SteamGame
        {
            AppId = 289070, Name = "Civ VI", InstallDir = Path.Combine(root, "game"),
            SteamRoot = Path.Combine(root, "steam"), CompatData = compat,
        };
        var runner = new FakeRunner();
        runner.Handler = spec =>
        {
            var joined = string.Join(' ', spec.Arguments);
            if (joined.Contains("printf", StringComparison.Ordinal))
                return (0, pfx + "\0" + Path.Combine(root, "Other Proton") + "\0");
            return (0, "");
        };

        var outcome = await PrefixPreparer.PrepareSteamAsync(game, game.SteamRoot, runner, ct: TestContext.Current.CancellationToken);

        Assert.False(outcome.Ok);
        Assert.Contains("Start this game once with its selected Proton", outcome.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(runner.Calls, c => c.Executable == "cp");
        Assert.DoesNotContain(runner.Calls, c => string.Join(' ', c.Arguments).Contains(" -q ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("win10\n", "win10")]
    [InlineData(" win7\r\n", "win7")]
    [InlineData("lease don't report bugs to winehq.org.\nWARNING: radv is not a conformant Vulkan implementation, testing use only.\nwin11\n", "win11")]
    public void Parse_windows_version_accepts_known_last_line_ignoring_leading_warnings(string raw, string expected)
    {
        Assert.Equal(expected, PrefixPreparer.ParseWindowsVersionOutput(raw));
    }

    [Theory]
    [InlineData("")]
    [InlineData("bogus\n")]
    [InlineData("win10\nextra\n")]
    [InlineData("WINDOWS 10\n")]
    public void Parse_windows_version_rejects_everything_else(string raw)
    {
        Assert.Throws<PrefixPreparer.PrepareException>(() => PrefixPreparer.ParseWindowsVersionOutput(raw));
    }
}
