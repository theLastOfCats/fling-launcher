using FlingLauncher.Linux;

namespace FlingLauncher.Services;

/// <summary>What a prefix needs before a trainer can run.</summary>
public sealed record PreparePlan
{
    public required string PrefixCanonical { get; init; }
    public required IReadOnlyList<string> MissingVerbs { get; init; }
    /// <summary>Effective Windows version to restore if installers change it (from winecfg /v).</summary>
    public string? WindowsVersion { get; init; }
}

/// <summary>Builds and runs prefix preparation commands. Process transport is injectable so tests
/// assert exact command shapes instead of running real installers.</summary>
public static class PrefixPreparer
{
    public sealed class PrepareException : Exception
    {
        public PrepareException(string message) : base(message) { }
    }

    /// <summary>Effective runner directory from a prefix's config_info line 2:
    /// `…/{files,dist}/share/fonts/` maps to the installed Proton root. Null when unreadable.</summary>
    public static string? ProtonDirFromConfigInfo(string prefixDir)
    {
        try
        {
            var lines = File.ReadAllLines(Path.Combine(prefixDir, "config_info"));
            if (lines.Length < 2 || lines[1] is not { Length: > 0 } fonts) return null;
            var idx = fonts.IndexOf("/share/fonts/", StringComparison.Ordinal);
            if (idx <= 0) return null;
            var root = fonts[..idx];
            var slash = root.LastIndexOf('/');
            var protonDir = slash > 0 ? root[..slash] : root;
            // `proton` is an executable file, not a directory.
            return File.Exists(Path.Combine(protonDir, "proton")) ? protonDir : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Winetricks verb whitelist: exactly what this launcher installs, in this order.</summary>
    static readonly string[] VerbOrder = ["vcrun2022", "dotnet48"];

    public static IReadOnlyList<string> MissingVerbs(RuntimeStatus status) =>
        status.Ready
            ? []
            : [
                .. (status.VcReady ? [] : (IReadOnlyList<string>)["vcrun2022"]),
                .. (status.DotNetReady ? [] : (IReadOnlyList<string>)["dotnet48"]),
              ];

    // ---- Local (UMU) commands ----

    /// <summary>UMU initialization command: `umu-run ""` with the profile's env. Never a shell.</summary>
    public static ProcessSpec UmuInitCommand(string prefixRoot, string protonDir) => new()
    {
        Executable = "umu-run",
        Arguments = [""],
        Environment =
        {
            ["WINEPREFIX"] = prefixRoot,
            ["PROTONPATH"] = protonDir,
            ["GAMEID"] = "umu-default",
            ["STORE"] = "none",
        },
    };

    /// <summary>UMU winetricks verb install, only missing verbs, in canonical order. Version
    /// save/restore around the install is the caller's orchestration, not this command's.</summary>
    public static ProcessSpec UmuWinetricksCommand(string prefixRoot, string protonDir,
        IReadOnlyList<string> verbs)
    {
        var ordered = VerbOrder.Where(verbs.Contains).ToList();
        return new ProcessSpec
        {
            Executable = "umu-run",
            Arguments = ["winetricks", .. ordered],
            Environment =
            {
                ["WINEPREFIX"] = prefixRoot,
                ["PROTONPATH"] = protonDir,
                ["GAMEID"] = "umu-default",
                ["STORE"] = "none",
            },
        };
    }

    /// <summary>Restore the effective Windows version with PROTON_VERB=runinprefix winecfg.</summary>
    public static ProcessSpec UmuWinecfgVersion(string prefixRoot, string protonDir, string token, bool query) => new()
    {
        Executable = "umu-run",
        Arguments = query ? ["winecfg", "/v"] : ["winecfg", "-v", token],
        Environment =
        {
            ["WINEPREFIX"] = prefixRoot,
            ["PROTONPATH"] = protonDir,
            ["GAMEID"] = "umu-default",
            ["STORE"] = "none",
            ["PROTON_VERB"] = "runinprefix",
        },
    };

    // ---- Steam (protontricks) commands ----

    public static ProcessSpec ProtontricksEnvQuery(uint appId, string steamDir) => new()
    {
        Executable = "protontricks",
        Arguments = ["-c", "printf \"%s\\\\0%s\\\\0\" \"$WINEPREFIX\" \"$PROTON_PATH\"", appId.ToString()],
        Environment = { ["STEAM_DIR"] = steamDir },
    };

    public static ProcessSpec ProtontricksWinetricks(uint appId, IReadOnlyList<string> verbs) => new()
    {
        Executable = "protontricks",
        Arguments = [appId.ToString(), "-q", .. VerbOrder.Where(verbs.Contains)],
    };

    public static ProcessSpec ProtontricksWinecfg(uint appId, bool query, string? token = null) => new()
    {
        Executable = "protontricks",
        Arguments = ["-c", query ? "wine winecfg /v" : $"wine winecfg -v {token}", appId.ToString()],
    };

    public static ProcessSpec ProtontricksWaitWineserver(uint appId) => new()
    {
        Executable = "protontricks",
        Arguments = ["-c", "timeout 5s \"$WINESERVER\" -w", appId.ToString()],
    };

    // ---- Version whitelist ----

    /// <summary>Wine win_versions tokens accepted for version save/restore; anything else fails before install.</summary>
    public static readonly IReadOnlySet<string> KnownWindowsVersions = new HashSet<string>
    {
        "win11", "win10", "win81", "win8", "win7", "win2008r2", "win2008", "vista", "win2003", "winxp",
        "win2k", "winnt", "winme", "win98", "win95",
    };

    public static string ValidateVersionToken(string raw)
    {
        var token = raw.Trim().TrimEnd('\r');
        if (token.Length == 0 || !KnownWindowsVersions.Contains(token))
            throw new PrepareException($"Unrecognized Windows version '{raw}'; refusing to change anything.");
        return token;
    }
}

/// <summary>A concrete child process the app may start: argv list and explicit env. Never a shell,
/// never Arguments string concatenation. The runner resolves the executable against PATH once.</summary>
public sealed class ProcessSpec
{
    public required string Executable { get; init; }
    public required IReadOnlyList<string> Arguments { get; init; }
    public Dictionary<string, string> Environment { get; init; } = [];
    public string? WorkingDirectory { get; init; }

    public System.Diagnostics.ProcessStartInfo ToStartInfo(string? cwdOverride = null,
        params (string Key, string Value)[] extraEnv)
    {
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = Executable,
            UseShellExecute = false,
            WorkingDirectory = cwdOverride ?? WorkingDirectory ?? "",
        };
        foreach (var arg in Arguments) psi.ArgumentList.Add(arg);
        foreach (var (k, v) in Environment) psi.Environment[k] = v;
        foreach (var (k, v) in extraEnv) psi.Environment[k] = v;
        return psi;
    }
}

/// <summary>Runs ProcessSpecs; injectable for tests. Captures output; bounded tail kept by the caller.</summary>
public interface IProcessRunner
{
    Task<(int ExitCode, string Output)> RunAsync(ProcessSpec spec, CancellationToken cancellation = default);
}

/// <summary>Production transport: real child processes. Never a shell.</summary>
public sealed class RealProcessRunner : IProcessRunner
{
    public async Task<(int ExitCode, string Output)> RunAsync(ProcessSpec spec, CancellationToken cancellation = default)
    {
        var psi = spec.ToStartInfo();
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        using var process = System.Diagnostics.Process.Start(psi)
            ?? throw new PrefixPreparer.PrepareException($"Could not start '{spec.Executable}'.");
        var output = process.StandardOutput.ReadToEndAsync(cancellation);
        var error = process.StandardError.ReadToEndAsync(cancellation);
        await process.WaitForExitAsync(cancellation).ConfigureAwait(false);
        var text = (await output.ConfigureAwait(false)) + (await error.ConfigureAwait(false));
        return (process.ExitCode, text);
    }
}
