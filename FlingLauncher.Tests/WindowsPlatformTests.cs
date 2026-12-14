using FlingLauncher.Linux;
using FlingLauncher.Services;
using FlingLauncher.Windows;

namespace FlingLauncher.Tests;

public class WindowsPlatformTests : IDisposable
{
    public void Dispose()
    {
        WindowsPlatform.FakeProcesses = null;
        WindowsPlatform.FakeRuntimeStatus = null;
    }

    [Fact]
    public void Resolve_windows_steam_matches_case_insensitively_under_install_dir()
    {
        WindowsPlatform.FakeProcesses =
        [
            (1100, @"C:\Windows\System32\notepad.exe"),
            (2244, @"c:\steamlibrary\steamapps\common\Stray\Binaries\Win64\Stray-Win64-Shipping.exe"),
        ];
        var game = new SteamGame
        {
            AppId = 1332010,
            Name = "Stray",
            InstallDir = @"C:\SteamLibrary\steamapps\common\Stray",
            SteamRoot = @"C:\Program Files (x86)\Steam",
            CompatData = "",
        };

        var target = RunningTargetResolver.ResolveWindowsSteam(game);
        Assert.Equal(2244, target.WineserverPid);
        Assert.Equal(1332010u, target.SteamAppId);
    }

    [Fact]
    public void Resolve_windows_steam_rejects_when_no_game_process_running()
    {
        WindowsPlatform.FakeProcesses = [(1100, @"C:\Windows\explorer.exe")];
        var game = new SteamGame
        {
            AppId = 1332010,
            Name = "Stray",
            InstallDir = @"C:\SteamLibrary\steamapps\common\Stray",
            SteamRoot = @"C:\Program Files (x86)\Steam",
            CompatData = "",
        };

        Assert.Throws<RunningTargetResolver.ResolutionException>(() =>
            RunningTargetResolver.ResolveWindowsSteam(game));
    }

    [Fact]
    public void Resolve_windows_local_matches_game_exe_or_running_alias()
    {
        WindowsPlatform.FakeProcesses = [(3311, @"D:\Games\Hollow Knight\hollow_knight.exe")];
        var game = new LocalGame
        {
            Id = Guid.NewGuid(),
            Name = "Hollow Knight",
            GameExe = @"D:\Games\Hollow Knight\launcher.exe",
            RunningExe = @"d:\games\hollow knight\hollow_knight.exe",
            ProfileId = Guid.Empty,
        };

        var target = RunningTargetResolver.ResolveWindowsLocal(game);
        Assert.Equal(3311, target.WineserverPid);
    }

    [Fact]
    public void Windows_game_and_trainer_commands_run_directly_without_shell()
    {
        var game = new LocalGame
        {
            Id = Guid.NewGuid(),
            Name = "Demo",
            GameExe = @"D:\Games\Demo\demo.exe",
            ProfileId = Guid.Empty,
        };
        var gameSpec = GameLaunch.WindowsGameCommand(game);
        Assert.Equal(@"D:\Games\Demo\demo.exe", gameSpec.Executable);
        Assert.Empty(gameSpec.Arguments);
        Assert.False(gameSpec.UseShellExecute);

        var trainerSpec = GameLaunch.WindowsTrainerCommand(@"C:\Trainers\trainer.exe", @"D:\Games\Demo");
        Assert.Equal(@"C:\Trainers\trainer.exe", trainerSpec.Executable);
        Assert.Equal(@"D:\Games\Demo", trainerSpec.WorkingDirectory);
        Assert.False(trainerSpec.UseShellExecute);
    }
}
