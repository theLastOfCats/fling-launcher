using FlingLauncher.Linux;
using FlingLauncher.Services;

namespace FlingLauncher.Tests;

/// <summary>ResolveLocal must look for the game EXE in the prefix's client processes: the
/// wineserver itself never maps the game executable. Fakes the /proc seam.</summary>
public class RunningTargetTests : IDisposable
{
    readonly string _prefix;
    readonly string _gameExe;
    readonly string _protonDir;

    public RunningTargetTests()
    {
        LinuxProcess.FakeProtonRoot = "";
        var root = Path.Combine(Path.GetTempPath(), "flingtests", Guid.NewGuid().ToString("N"));
        _prefix = Path.Combine(root, "pfx");
        _gameExe = Path.Combine(root, "game", "play.exe");
        _protonDir = Path.Combine(root, "proton");
        Directory.CreateDirectory(_prefix);
        Directory.CreateDirectory(Path.GetDirectoryName(_gameExe)!);
        Directory.CreateDirectory(Path.Combine(_protonDir, "files", "bin"));
        File.WriteAllText(_gameExe, "x");
        File.WriteAllText(Path.Combine(_protonDir, "files", "bin", "wineserver"), "x");
        LinuxProcess.FakeProtonRoot = _protonDir;
    }

    public void Dispose()
    {
        LinuxProcess.FakeProcesses = null;
        LinuxProcess.FakeProtonRoot = "";
        try { Directory.Delete(Path.GetDirectoryName(_prefix)!, true); } catch { }
    }

    LocalGame Game() => new()
    {
        Id = Guid.NewGuid(), Name = "G", GameExe = _gameExe, ProfileId = Guid.NewGuid(),
    };

    PrefixProfile Profile() => new()
    {
        Id = Guid.NewGuid(), Label = "P", PrefixRoot = _prefix, ProtonDir = _protonDir, Owned = true,
    };

    [Fact]
    public void Wineserver_without_exe_mapping_but_client_process_mapping_resolves()
    {
        // The wineserver maps no .exe; the client process maps the game exe exactly.
        LinuxProcess.FakeProcesses =
        [
            new FakeProcEntry(101, "wineserver", _prefix, "", "", []),
            new FakeProcEntry(102, "game.exe", _prefix, "", "", [_gameExe]),
        ];
        var target = RunningTargetResolver.ResolveLocal(Game(), Profile());
        Assert.Equal(101, target.WineserverPid);
        Assert.Equal(_prefix, target.PrefixCanonical);
        Assert.Equal(_protonDir, target.ProtonDir);
    }

    [Fact]
    public void Wineserver_without_exe_and_no_client_mapping_is_rejected()
    {
        LinuxProcess.FakeProcesses =
        [
            new FakeProcEntry(101, "wineserver", _prefix, "", "", []),
            new FakeProcEntry(102, "game.exe", _prefix, "", "", []),
        ];
        var ex = Assert.Throws<RunningTargetResolver.ResolutionException>(
            () => RunningTargetResolver.ResolveLocal(Game(), Profile()));
        Assert.Contains("Start the selected game", ex.Message);
    }

    [Fact]
    public void Client_in_a_different_prefix_does_not_count()
    {
        LinuxProcess.FakeProcesses =
        [
            new FakeProcEntry(101, "wineserver", _prefix, "", "", []),
            new FakeProcEntry(103, "game.exe", "/tmp/other-prefix", "", "", [_gameExe]),
        ];
        Assert.Throws<RunningTargetResolver.ResolutionException>(
            () => RunningTargetResolver.ResolveLocal(Game(), Profile()));
    }

    [Fact]
    public void MapsExecutableUnder_matches_exe_inside_directory_and_exact_match_is_separate()
    {
        var gameDir = Path.GetDirectoryName(_gameExe)!;
        LinuxProcess.FakeProcesses =
        [
            new FakeProcEntry(201, "game.exe", "", "", "", [_gameExe]),
        ];
        Assert.True(LinuxProcess.MapsExecutableUnder(201, gameDir));
        Assert.False(LinuxProcess.MapsExecutableUnder(201, _prefix));
        Assert.True(LinuxProcess.MapsExecutable(201, _gameExe));
        Assert.False(LinuxProcess.MapsExecutable(201, Path.Combine(gameDir, "other.exe")));
    }

    [Fact]
    public void MapsPathName_parses_space_separated_fields_and_path_with_spaces()
    {
        const string line =
            "140000000-140001000 r--p 00000000 00:30 2651117                          /home/u/My Game/Game.exe\n";
        Assert.Equal("/home/u/My Game/Game.exe", LinuxProcess.MapsPathName(line));
    }

    [Fact]
    public void Running_exe_alias_matches_when_set()
    {
        var alias = Path.Combine(Path.GetDirectoryName(_prefix)!, "launcher.exe");
        File.WriteAllText(alias, "x");
        var game = Game();
        game = game with { RunningExe = alias };
        LinuxProcess.FakeProcesses =
        [
            new FakeProcEntry(101, "wineserver", _prefix, "", "", []),
            new FakeProcEntry(102, "launcher.exe", _prefix, "", "", [alias]),
        ];
        var target = RunningTargetResolver.ResolveLocal(game, Profile());
        Assert.Equal(101, target.WineserverPid);
    }

    [Fact]
    public void Client_with_trailing_slash_or_symlinked_prefix_still_resolves()
    {
        var link = Path.Combine(Path.GetDirectoryName(_prefix)!, "pfx-link");
        Directory.CreateSymbolicLink(link, _prefix);
        LinuxProcess.FakeProcesses =
        [
            new FakeProcEntry(101, "wineserver", _prefix + "/", "", "", []),
            new FakeProcEntry(102, "game.exe", link + "/", "", "", [_gameExe]),
        ];

        var target = RunningTargetResolver.ResolveLocal(Game(), Profile());
        Assert.Equal(101, target.WineserverPid);
        Assert.Equal(_prefix, target.PrefixCanonical);
    }
}
