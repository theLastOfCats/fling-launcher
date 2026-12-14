using FlingLauncher.Services;

namespace FlingLauncher.Linux;

/// <summary>Advisory lock registry: one file per canonical prefix (device/inode keyed once present)
/// plus one per app-owned profile GUID. Serialized mutations; per-prefix checks dispatch under lock.</summary>
public static class PrefixLock
{
    static string StateDirectory()
    {
        var xdg = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
        string dir;
        if (!string.IsNullOrWhiteSpace(xdg))
            dir = Path.Combine(xdg, "fling-launcher");
        else if (OperatingSystem.IsWindows())
            dir = Path.Combine(Library.DataDir, "state");
        else
            dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "state", "fling-launcher");
        Directory.CreateDirectory(dir);
        return dir;
    }

    static string PrefixLockFile((long Dev, long Ino) id) =>
        Path.Combine(StateDirectory(), $"prefix-{id.Dev:x}-{id.Ino:x}.lock");

    static string ProfileLockFile(Guid profileId) =>
        Path.Combine(StateDirectory(), $"profile-{profileId:N}.lock");

    /// <summary>Opens a lock file exclusively (FileShare.None): advisory serialization by file identity.
    /// The returned handle must be disposed when the mutation finishes.</summary>
    public static IDisposable AcquirePrefix((long Dev, long Ino) identity) =>
        OpenExclusive(PrefixLockFile(identity));

    public static IDisposable AcquireProfile(Guid profileId) =>
        OpenExclusive(ProfileLockFile(profileId));

    static IDisposable OpenExclusive(string path)
    {
        try
        {
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException e)
        {
            throw new InvalidOperationException(
                "Another operation is already using this prefix; wait for it to finish and retry.", e);
        }
    }

    /// <summary>Resolves a prefix directory to its identity lock, or throws when the prefix vanished.</summary>
    public static IDisposable Acquire(string prefixCanonical)
    {
        if (LinuxProcess.FileIdentity(prefixCanonical) is not { } id)
            throw new InvalidOperationException($"Prefix '{prefixCanonical}' no longer exists.");
        return AcquirePrefix(id);
    }
}

/// <summary>Resolves the live Wine session a game should join. Identity is same-user canonical prefix
/// device/inode plus the wineserver executable identity bound to the profile's Proton directory.</summary>
public static class RunningTargetResolver
{
    public sealed class ResolutionException : Exception
    {
        public ResolutionException(string message) : base(message) { }
    }

    /// <summary>Wine server binary path expected inside an installed Proton directory.</summary>
    public static string ProtonWineserverPath(string protonDir) =>
        Path.Combine(protonDir, "files", "bin", "wineserver");

    static IEnumerable<string> ProtonWineserverCandidates(string protonDir)
    {
        yield return Path.Combine(protonDir, "files", "bin", "wineserver");
        yield return Path.Combine(protonDir, "dist", "bin", "wineserver");
    }

    /// <summary>Resolves a live native Windows Steam game by checking for a running process inside its install directory.</summary>
    public static RunningTarget ResolveWindowsSteam(SteamGame game)
    {
        var pid = FlingLauncher.Windows.WindowsPlatform.FindRunningProcessUnder(game.InstallDir)
            ?? throw new ResolutionException($"Start {game.Name} in Steam first: no running game process found in its install directory.");
        return new RunningTarget
        {
            PrefixCanonical = game.InstallDir,
            ProtonDir = "",
            WineserverPid = pid,
            SteamAppId = game.AppId,
        };
    }

    /// <summary>Resolves a live native Windows local game by matching its executable (or running alias).</summary>
    public static RunningTarget ResolveWindowsLocal(LocalGame game)
    {
        var exes = string.IsNullOrWhiteSpace(game.RunningExe)
            ? new[] { game.GameExe }
            : new[] { game.RunningExe, game.GameExe };
        var pid = FlingLauncher.Windows.WindowsPlatform.FindRunningExe(exes)
            ?? throw new ResolutionException($"Start {game.Name} first: its executable is not currently running.");
        return new RunningTarget
        {
            PrefixCanonical = Path.GetDirectoryName(game.GameExe) ?? "",
            ProtonDir = "",
            WineserverPid = pid,
        };
    }

    /// <summary>Resolves the running target for a Steam game: exact AppID, standard compatdata prefix,
    /// matching Proton runner executable identity, a same-prefix Wine process with an .exe mapped
    /// from the game's install directory, and the socket the wineserver sees matching the host prefix.</summary>
    public static RunningTarget ResolveSteam(SteamGame game)
    {
        // The Wine prefix for a Steam game is <compatdata>/pfx; the compatdata root holds
        // config_info and Steam's bookkeeping, not the registry.
        var prefixCanonical = LinuxProcess.Canonical(Path.Combine(game.CompatData, "pfx"))
            ?? throw new ResolutionException("Steam compatdata prefix is not present on disk.");
        var expectedProton = PrefixPreparer.ProtonDirFromConfigInfo(game.CompatData)
            ?? throw new ResolutionException(
                "Could not determine the active Proton build from config_info; launch the game once with Proton, then refresh.");
        return Resolve(prefixCanonical, game.AppId.ToString(), game.InstallDir, null, protonDir: expectedProton);
    }

    /// <summary>Resolves the running target for a local game: profile prefix identity, matching runner,
    /// and a Windows process for the selected executable (or running EXE) in that prefix.</summary>
    public static RunningTarget ResolveLocal(LocalGame game, PrefixProfile profile)
    {
        var prefixCanonical = LinuxProcess.Canonical(profile.PrefixRoot)
            ?? throw new ResolutionException("The profile's prefix is not present on disk.");
        var runningExe = string.IsNullOrWhiteSpace(game.RunningExe) ? game.GameExe : game.RunningExe;
        return Resolve(prefixCanonical, steamAppId: null, installDir: null, localExes: [runningExe, game.GameExe], protonDir: profile.ProtonDir);
    }

    static RunningTarget Resolve(string prefixCanonical, string? steamAppId, string? installDir,
        string[]? localExes, string? protonDir = null)
    {
        var prefixIdentity = LinuxProcess.FileIdentity(prefixCanonical)
            ?? throw new ResolutionException("Prefix vanished while resolving.");
        var servers = LinuxProcess.ListWineServers();
        if (servers.Count == 0)
            throw new ResolutionException("Start the selected game in this prefix: no wineserver is running.");
        var candidates = new List<RunningTarget>();
        foreach (var (pid, _) in servers)
        {
            var env = LinuxProcess.ReadWineEnv(pid);
            if (env is null) continue; // raced away
            var (winePrefix, compat, appId) = env.Value;
            // Canonical prefix match through either WINEPREFIX or STEAM_COMPAT_DATA_PATH/pfx.
            var claimedPrefix = compat.Length > 0
                ? LinuxProcess.Canonical(Path.Combine(compat, "pfx"))
                : LinuxProcess.Canonical(winePrefix);
            if (claimedPrefix == null || LinuxProcess.FileIdentity(claimedPrefix) != prefixIdentity) continue;
            // Server identity: same device/inode as the host wineserver binary the profile expects.
            if (!WineserverMatchesHost(pid, protonDir))
                continue;
            if (steamAppId is not null)
            {
                // Native Steam: exact AppID and the same socket the wineserver sees.
                if (appId != steamAppId) continue;
                if (installDir is not null && !PrefixRunsGameExe(prefixIdentity, installDir))
                    continue;
                var socket = LinuxProcess.WineserverSocketPath(pid, claimedPrefix);
                if (socket is null) continue; // namespace/socket mismatch
            }
            if (localExes is not null)
            {
                // Local: a Windows process for one of the selected executables in that prefix.
                // The wineserver itself never maps the game EXE (that lives in its client
                // processes), so scan the prefix's processes, not the server pid.
                if (!PrefixRunsAnyExe(prefixIdentity, localExes))
                    continue;
            }
            var resolvedProton = !string.IsNullOrWhiteSpace(protonDir) ? protonDir : ProtonDirFromEnv(env.Value);
            if (string.IsNullOrWhiteSpace(resolvedProton))
                continue;
            candidates.Add(new RunningTarget
            {
                PrefixCanonical = claimedPrefix,
                ProtonDir = resolvedProton,
                WineserverPid = pid,
                SteamAppId = appId is { Length: > 0 } && uint.TryParse(appId, out var id) ? id : null,
            });
        }
        if (candidates.Count == 0)
        {
            // Occupied-prefix diagnosis: another program may be using it.
            throw new ResolutionException("Start the selected game in this prefix.");
        }
        if (candidates.Count > 1)
            throw new ResolutionException("Ambiguous wineserver for this prefix; close others and retry.");
        return candidates[0];
    }

    static bool WineserverMatchesHost(int pid, string? protonDir)
    {
        if (string.IsNullOrWhiteSpace(protonDir)) return false;
        var serverIdentity = LinuxProcess.ExeIdentity(pid);
        if (serverIdentity is null) return false;
        foreach (var candidate in ProtonWineserverCandidates(protonDir))
        {
            var expected = LinuxProcess.FileIdentity(candidate);
            if (expected is not null && expected == serverIdentity) return true;
        }
        return false;
    }

    static string ProtonDirFromEnv((string WinePrefix, string SteamCompatData, string SteamAppId) env)
    {
        // The concrete runner comes from the prefix's config_info line 2, not from a moving `latest` token.
        var root = env.SteamCompatData.Length > 0 ? env.SteamCompatData : env.WinePrefix;
        return PrefixPreparer.ProtonDirFromConfigInfo(root) ?? "";
    }

    /// <summary>Whether any process claiming this prefix (by device/inode) maps one of the selected executables exactly.</summary>
    static bool PrefixRunsAnyExe((long Dev, long Ino) prefixIdentity, string[] localExes)
    {
        var canonicals = localExes
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Select(e => Path.GetFullPath(e.Trim()))
            .ToHashSet(StringComparer.Ordinal);
        foreach (var (otherPid, _) in LinuxProcess.ListProcesses())
        {
            if (!ProcessClaimsPrefix(otherPid, prefixIdentity)) continue;
            foreach (var exe in canonicals)
                if (LinuxProcess.MapsExecutable(otherPid, exe)) return true;
        }
        return false;
    }

    static bool ProcessClaimsPrefix(int pid, (long Dev, long Ino) prefixIdentity)
    {
        var env = LinuxProcess.ReadWineEnv(pid);
        if (env is null) return false;
        var (winePrefix, compat, _) = env.Value;
        var claimed = compat.Length > 0
            ? LinuxProcess.Canonical(Path.Combine(compat, "pfx"))
            : LinuxProcess.Canonical(winePrefix);
        return claimed is not null && LinuxProcess.FileIdentity(claimed) == prefixIdentity;
    }

    /// <summary>Whether any process claiming the prefix of this wineserver maps an .exe from the
    /// game's install directory (game processes are the server's clients, not the server itself).</summary>
    static bool PrefixRunsGameExe((long Dev, long Ino) prefixIdentity, string installDir)
    {
        foreach (var (otherPid, _) in LinuxProcess.ListProcesses())
        {
            if (!ProcessClaimsPrefix(otherPid, prefixIdentity)) continue;
            if (LinuxProcess.MapsExecutableUnder(otherPid, installDir)) return true;
        }
        return false;
    }
}
