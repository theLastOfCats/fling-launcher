using FlingLauncher.Linux;
using FlingLauncher.Services;

namespace FlingLauncher.Tests;

public class GameLaunchTests
{
    static readonly PrefixProfile Profile = new()
    {
        Id = Guid.NewGuid(),
        Label = "Shared prefix",
        PrefixRoot = "/tmp/flingtests/prefix root",
        ProtonDir = "/tmp/flingtests/GE-Proton 10 25",
    };

    const string GameExe = "/tmp/flingtests/Game Dir/Game.exe";
    const string TrainerExe = "/tmp/flingtests/trainer dir/trainer.exe";

    static LocalGame Game() => new()
    {
        Id = Guid.NewGuid(),
        Name = "Game Dir",
        GameExe = GameExe,
        ProfileId = Profile.Id,
    };

    static SteamGame SteamFixture() => new()
    {
        AppId = 289070,
        Name = "Sid Meier's Civilization VI",
        InstallDir = "/home/player/SteamLibrary/steamapps/common/Sid Meier's Civilization VI",
        SteamRoot = "/home/player/.local/share/Steam",
        CompatData = "/home/player/SteamLibrary/steamapps/compatdata/289070",
    };

    static RunningTarget Target() => new()
    {
        PrefixCanonical = "/home/player/SteamLibrary/steamapps/compatdata/289070/pfx",
        ProtonDir = "/home/player/.local/share/Steam/compatibilitytools.d/Proton - Experimental",
        WineserverPid = 4242,
        SteamAppId = 289070,
    };

    [Fact]
    public void Local_game_command_uses_absolute_exe_and_its_parent_directory()
    {
        var spec = GameLaunch.LocalGameCommand(Game(), Profile);

        Assert.Equal("umu-run", spec.Executable);
        Assert.Equal([GameExe], spec.Arguments);
        Assert.Equal("/tmp/flingtests/Game Dir", spec.WorkingDirectory);
        Assert.Equal("waitforexitandrun", spec.Environment["PROTON_VERB"]);
        Assert.Equal(Profile.PrefixRoot, spec.Environment["WINEPREFIX"]);
        Assert.Equal(Profile.ProtonDir, spec.Environment["PROTONPATH"]);
        Assert.Equal("umu-default", spec.Environment["GAMEID"]);
        Assert.Equal("none", spec.Environment["STORE"]);

        var psi = spec.ToStartInfo();
        Assert.Equal([GameExe], psi.ArgumentList);
        Assert.Equal("/tmp/flingtests/Game Dir", psi.WorkingDirectory);
        Assert.False(psi.UseShellExecute);
    }

    [Fact]
    public void Local_trainer_command_joins_the_prefix_with_runinprefix()
    {
        var spec = GameLaunch.LocalTrainerCommand(TrainerExe, Profile, "/tmp/flingtests/Game Dir");

        Assert.Equal("umu-run", spec.Executable);
        Assert.Equal([TrainerExe], spec.Arguments);
        Assert.Equal("/tmp/flingtests/Game Dir", spec.WorkingDirectory);
        Assert.Equal("runinprefix", spec.Environment["PROTON_VERB"]);
        Assert.Equal(Profile.PrefixRoot, spec.Environment["WINEPREFIX"]);
        Assert.Equal(Profile.ProtonDir, spec.Environment["PROTONPATH"]);
    }

    [Fact]
    public void Steam_trainer_command_uses_the_active_proton_and_app_id_env()
    {
        var game = SteamFixture();
        var target = Target();

        var spec = GameLaunch.SteamTrainerCommand(TrainerExe, game, target, game.SteamRoot);

        Assert.Equal(Path.Combine(target.ProtonDir, "proton"), spec.Executable);
        Assert.Equal(["runinprefix", TrainerExe], spec.Arguments);
        Assert.Equal("/home/player/.local/share/Steam", spec.Environment["STEAM_COMPAT_CLIENT_INSTALL_PATH"]);
        Assert.Equal(game.CompatData, spec.Environment["STEAM_COMPAT_DATA_PATH"]);
        Assert.Equal("289070", spec.Environment["SteamAppId"]);
        Assert.Equal("289070", spec.Environment["SteamGameId"]);
        Assert.Equal(target.PrefixCanonical, spec.Environment["WINEPREFIX"]);
    }

    [Fact]
    public void Faugus_open_command_passes_the_game_id_as_argv()
    {
        var spec = GameLaunch.FaugusOpenCommand("civ6");

        Assert.Equal("faugus-launcher", spec.Executable);
        Assert.Equal(["--game", "civ6"], spec.Arguments);
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("--flag")]
    [InlineData("has space")]
    [InlineData("")]
    public void Faugus_open_command_rejects_invalid_game_id(string badId)
    {
        Assert.Throws<ArgumentException>(() => GameLaunch.FaugusOpenCommand(badId));
    }

    [Fact]
    public void Steam_open_command_uses_steam_url()
    {
        var spec = GameLaunch.SteamOpenCommand(289070);

        Assert.Equal("xdg-open", spec.Executable);
        Assert.Equal(["steam://rungameid/289070"], spec.Arguments);
    }
}
