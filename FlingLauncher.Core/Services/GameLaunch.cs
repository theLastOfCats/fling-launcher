using System.Text;
using FlingLauncher.Linux;

namespace FlingLauncher.Services;

/// <summary>Launch commands for local games and trainers, both backends. Command builders are pure
/// and tested; execution goes through Process.Start with ArgumentList only, never a shell.</summary>
public static class GameLaunch
{
    /// <summary>Environment keys a child must not inherit when the launcher sets explicit selectors.</summary>
    public static readonly string[] InheritedKeysToStrip =
    [
        "PROTON_VERSION", "WINE", "WINEPREFIX", "WINESERVER", "WINELOADER", "WINEARCH",
        "WINETRICKS", "WINEDLLOVERRIDES", "STEAM_RUNTIME",
        "STEAM_COMPAT_CLIENT_INSTALL_PATH", "STEAM_COMPAT_DATA_PATH", "SteamAppId", "SteamGameId",
        "PROTON_VERB", "PROTONPATH", "GAMEID", "STORE",
    ];

    /// <summary>Local game launch: umu-run <absolute game.exe>, PROTON_VERB=waitforexitandrun,
    /// profile prefix/Proton env, cwd the game executable's parent.</summary>
    public static ProcessSpec LocalGameCommand(LocalGame game, PrefixProfile profile, Guid _ = default)
    {
        var protonDir = profile.ProtonDir;
        var spec = new ProcessSpec
        {
            Executable = "umu-run",
            Arguments = [game.GameExe],
            WorkingDirectory = Path.GetDirectoryName(game.GameExe),
            Environment =
            {
                ["WINEPREFIX"] = profile.PrefixRoot,
                ["PROTONPATH"] = protonDir,
                ["GAMEID"] = "umu-default",
                ["STORE"] = "none",
                ["PROTON_VERB"] = "waitforexitandrun",
            },
        };
        return spec;
    }

    /// <summary>Local trainer join: umu-run <trainer.exe> with PROTON_VERB=runinprefix and the same
    /// profile/runner env; working directory inherited from the game profile (the game's cwd), no shell.</summary>
    public static ProcessSpec LocalTrainerCommand(string trainerExe, PrefixProfile profile, string? gameCwd)
    {
        var spec = new ProcessSpec
        {
            Executable = "umu-run",
            Arguments = [trainerExe],
            WorkingDirectory = gameCwd,
            Environment =
            {
                ["WINEPREFIX"] = profile.PrefixRoot,
                ["PROTONPATH"] = profile.ProtonDir,
                ["GAMEID"] = "umu-default",
                ["STORE"] = "none",
                ["PROTON_VERB"] = "runinprefix",
            },
        };
        return spec;
    }

    /// <summary>Native Steam trainer join against the LIVE session's runner: `<active proton>/proton
    /// runinprefix <trainer.exe>` with STEAM_COMPAT_* and Steam AppID env from the resolved target.</summary>
    public static ProcessSpec SteamTrainerCommand(string trainerExe, SteamGame game,
        RunningTarget target, string steamRoot)
    {
        var protonExecutable = Path.Combine(target.ProtonDir, "proton");
        var spec = new ProcessSpec
        {
            Executable = protonExecutable,
            Arguments = ["runinprefix", trainerExe],
            WorkingDirectory = target.PrefixCanonical,
            Environment =
            {
                ["STEAM_COMPAT_CLIENT_INSTALL_PATH"] = steamRoot,
                ["STEAM_COMPAT_DATA_PATH"] = game.CompatData,
                ["SteamAppId"] = game.AppId.ToString(),
                ["SteamGameId"] = game.AppId.ToString(),
                ["WINEPREFIX"] = target.PrefixCanonical,
            },
        };
        return spec;
    }

    /// <summary>Steam game open via steam:// URL. Steam owns every launch setting.</summary>
    public static ProcessSpec SteamOpenCommand(uint appId) =>
        OperatingSystem.IsWindows()
            ? new ProcessSpec { Executable = $"steam://rungameid/{appId}", Arguments = [], UseShellExecute = true }
            : new ProcessSpec { Executable = "xdg-open", Arguments = [$"steam://rungameid/{appId}"] };

    /// <summary>Opens a verified FLiNG https:// URL in the default browser.</summary>
    public static ProcessSpec OpenFlingUrlCommand(Uri uri)
    {
        if (!TrainerDownload.IsSameFlingOrigin(uri))
            throw new ArgumentException($"Refusing to open a non-FLiNG URL: {uri}", nameof(uri));
        return OperatingSystem.IsWindows()
            ? new ProcessSpec { Executable = uri.ToString(), Arguments = [], UseShellExecute = true }
            : new ProcessSpec { Executable = "xdg-open", Arguments = [uri.ToString()] };
    }

    /// <summary>Native Windows game launch: direct executable, no shell.</summary>
    public static ProcessSpec WindowsGameCommand(LocalGame game) => new()
    {
        Executable = game.GameExe,
        Arguments = [],
        WorkingDirectory = Path.GetDirectoryName(game.GameExe),
    };

    /// <summary>Native Windows trainer launch: direct executable, no shell.</summary>
    public static ProcessSpec WindowsTrainerCommand(string trainerExe, string? workingDir = null) => new()
    {
        Executable = trainerExe,
        Arguments = [],
        WorkingDirectory = workingDir ?? Path.GetDirectoryName(trainerExe),
    };

    /// <summary>Turns Windows Defender / UAC Win32 errors into actionable guidance.</summary>
    public static string FormatLaunchError(Exception ex)
    {
        if (OperatingSystem.IsWindows() && ex is System.ComponentModel.Win32Exception w32)
        {
            return w32.NativeErrorCode switch
            {
                225 => "Windows Defender blocked this executable (detected as potentially unwanted). Restore or allow it in Windows Security if you trust the download.",
                740 => "This executable requires Administrator privileges (UAC). Run FLiNG Launcher as Administrator or launch the trainer elevated.",
                5 => "Access denied starting the executable (antivirus quarantine or permissions).",
                _ => w32.Message,
            };
        }
        return ex.Message;
    }

    /// <summary>Delegated Faugus launch (Linux): faugus-launcher --game <validated id>.</summary>
    public static ProcessSpec FaugusOpenCommand(string faugusGameId)
    {
        if (!FaugusImport.IsValidGameId(faugusGameId))
            throw new ArgumentException($"Invalid Faugus gameid '{faugusGameId}'.", nameof(faugusGameId));
        return new ProcessSpec
        {
            Executable = "faugus-launcher",
            Arguments = ["--game", faugusGameId],
        };
    }
}

/// <summary>Launches and reaps child processes, keeping a bounded log tail. Distinguishes started vs
/// exited; never claims the game was detected from a spawn alone.</summary>
public sealed class ProcessHost
{
    public sealed record RunningChild(System.Diagnostics.Process Process, StringBuilder Log, string Role = "Process");

    readonly object _gate = new();
    public List<RunningChild> Children { get; } = [];

    public event Action<RunningChild>? Started;
    public event Action<RunningChild, int>? Exited;

    public RunningChild Start(ProcessSpec spec, string role = "Process", params (string Key, string Value)[] extraEnv)
    {
        var psi = spec.ToStartInfo(extraEnv: extraEnv);
        if (!spec.UseShellExecute)
        {
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
        }
        var log = new StringBuilder();
        var process = System.Diagnostics.Process.Start(psi)
            ?? throw new InvalidOperationException($"Could not start '{spec.Executable}'.");
        var child = new RunningChild(process, log, role);
        lock (_gate) Children.Add(child);
        void Append(string text)
        {
            lock (log)
            {
                log.AppendLine(text);
                if (log.Length > 64 * 1024)
                {
                    // Keep the tail only.
                    var tail = log.ToString(Math.Max(0, log.Length - 16 * 1024), 16 * 1024);
                    log.Clear();
                    log.Append(tail);
                }
            }
        }
        if (!spec.UseShellExecute)
        {
            process.OutputDataReceived += (_, e) => { if (e.Data is not null) Append(e.Data); };
            process.ErrorDataReceived += (_, e) => { if (e.Data is not null) Append(e.Data); };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }
        process.Exited += (_, _) =>
        {
            int code;
            try { code = process.ExitCode; } catch { code = -1; }
            // Drain buffered output (bounded) before subscribers read the tail: disposing the
            // process first can drop async reader callbacks for fast-exiting children.
            try { process.WaitForExit(1000); } catch { }
            lock (_gate) Children.Remove(child);
            try { Exited?.Invoke(child, code); }
            finally { try { process.Dispose(); } catch { } }
        };
        process.EnableRaisingEvents = true;
        Started?.Invoke(child);
        return child;
    }

    /// <summary>The bounded log tail; never raw /proc contents, only this child's output.</summary>
    public string Tail(RunningChild child, int lines = 30)
    {
        lock (child.Log)
        {
            var all = child.Log.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            return string.Join('\n', all.TakeLast(lines));
        }
    }
}
