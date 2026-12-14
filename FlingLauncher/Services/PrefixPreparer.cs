using FlingLauncher.Linux;

namespace FlingLauncher.Services;

/// <summary>Builds and runs prefix preparation commands. Process transport is injectable so tests
/// assert exact command shapes instead of running real installers.</summary>
public static class PrefixPreparer
{
    public sealed class PrepareException : Exception
    {
        public PrepareException(string message) : base(message) { }
    }

    /// <summary>Lists installed local Proton directories (holding a `proton` executable) from standard
    /// Steam and compatibilitytools.d locations. Read-only; never downloads or auto-selects.</summary>
    public static IReadOnlyList<(string Name, string Path)> DiscoverInstalledProtons()
    {
        var candidates = new List<string>();
        var protonPathEnv = Environment.GetEnvironmentVariable("PROTONPATH");
        if (!string.IsNullOrWhiteSpace(protonPathEnv)) candidates.Add(protonPathEnv);

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var xdgData = Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } x
            ? x
            : Path.Combine(home, ".local", "share");

        var compatToolParents = new List<string>
        {
            Path.Combine(xdgData, "Steam", "compatibilitytools.d"),
            Path.Combine(home, ".steam", "root", "compatibilitytools.d"),
            Path.Combine(home, ".steam", "steam", "compatibilitytools.d"),
            "/usr/share/steam/compatibilitytools.d",
        };
        var steamRoot = SteamDiscovery.DefaultSteamRoot();
        if (steamRoot is not null)
        {
            compatToolParents.Add(Path.Combine(steamRoot, "compatibilitytools.d"));
            compatToolParents.Add(Path.Combine(steamRoot, "steamapps", "common"));
        }

        foreach (var parent in compatToolParents)
        {
            if (!Directory.Exists(parent)) continue;
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(parent))
                    candidates.Add(dir);
            }
            catch { }
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<(string Name, string Path)>();
        foreach (var dir in candidates)
        {
            var canonical = LinuxProcess.Canonical(dir);
            if (canonical is null) continue;
            if (!File.Exists(Path.Combine(canonical, "proton"))) continue;
            if (!seen.Add(canonical)) continue;
            result.Add((Path.GetFileName(canonical), canonical));
        }
        result.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        return result;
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
            // --force: the registry (not winetricks.log) is the source of truth for missing verbs.
            Arguments = ["winetricks", "--force", .. ordered],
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
        // --force: re-run installers when the registry still lacks keys (stale winetricks.log
        // after an interrupted earlier attempt would otherwise make winetricks skip).
        Arguments = [appId.ToString(), "-q", "--force", .. VerbOrder.Where(verbs.Contains)],
    };

    public static ProcessSpec ProtontricksWinecfg(uint appId, bool query, string? token = null)
    {
        var command = query
            ? "wine winecfg /v"
            : $"wine winecfg -v {ValidateVersionToken(token ?? "")}";
        return new ProcessSpec
        {
            Executable = "protontricks",
            Arguments = ["-c", command, appId.ToString()],
        };
    }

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

    public sealed record PrepareOutcome(bool Ok, string Message, string? BackupPath = null);

    const string FlatpakProtontricksId = "com.github.Matoking.protontricks";

    public static bool ProtontricksOnPath
    {
        get
        {
            var path = Environment.GetEnvironmentVariable("PATH") ?? "";
            return path.Split(Path.PathSeparator)
                .Any(dir => dir.Length > 0 && File.Exists(Path.Combine(dir, "protontricks")));
        }
    }

    static bool FlatpakProtontricksInstalled
    {
        get
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Directory.Exists(Path.Combine("/var/lib/flatpak/app", FlatpakProtontricksId))
                || Directory.Exists(Path.Combine(home, ".local", "share", "flatpak", "app", FlatpakProtontricksId));
        }
    }

    /// <summary>True when a same-user wineserver claims this canonical prefix (occupied).</summary>
    public static bool IsPrefixInUse(string prefixRoot)
    {
        var canonical = LinuxProcess.Canonical(prefixRoot);
        if (canonical is null) return false;
        var id = LinuxProcess.FileIdentity(canonical);
        if (id is null) return false;
        foreach (var (pid, _) in LinuxProcess.ListWineServers())
        {
            var env = LinuxProcess.ReadWineEnv(pid);
            if (env is null) continue;
            var (winePrefix, compat, _) = env.Value;
            var claimed = compat.Length > 0
                ? LinuxProcess.Canonical(Path.Combine(compat, "pfx"))
                : LinuxProcess.Canonical(winePrefix);
            if (claimed is null) continue;
            if (LinuxProcess.FileIdentity(claimed) == id) return true;
        }
        return false;
    }

    static string Tail(string text, int limit = 1200) =>
        text.Length <= limit ? text : text[^limit..];

    /// <summary>Waits for any wineserver claiming the prefix to exit (optional runner-based wait first,
    /// then polling IsPrefixInUse up to ~15 s) so the registry is flushed before verification.</summary>
    static async Task<bool> WaitForPrefixIdleAsync(string prefixCanonical, IProcessRunner? runner = null,
        ProcessSpec? waitSpec = null, int timeoutMs = 15000, CancellationToken ct = default)
    {
        if (runner is not null && waitSpec is not null)
        {
            try { await runner.RunAsync(waitSpec, ct).ConfigureAwait(false); } catch { /* best effort */ }
        }
        var deadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (!IsPrefixInUse(prefixCanonical)) return true;
            await Task.Delay(200, ct).ConfigureAwait(false);
        }
        return !IsPrefixInUse(prefixCanonical);
    }

    /// <summary>Effective Windows version from `winecfg /v`: the last nonempty output line must be a
    /// whitelisted token after trimming CR/outer whitespace. Wine/Proton warnings may precede it; an
    /// unrecognized last line fails before installing.</summary>
    public static string ParseWindowsVersionOutput(string output)
    {
        var lines = output.Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .ToList();
        if (lines.Count == 0)
            throw new PrepareException($"Could not read the effective Windows version (output: '{Tail(output, 120)}').");
        return ValidateVersionToken(lines[^1]);
    }

    /// <summary>Backup parent directory for a non-Steam prefix (placed beside the prefix so cp never recurses).</summary>
    public static string ExternalBackupParent(string prefixCanonical)
    {
        var parent = Path.GetDirectoryName(prefixCanonical.TrimEnd(Path.DirectorySeparatorChar))
            ?? prefixCanonical;
        return Path.Combine(parent, ".fling-launcher-backups");
    }

    /// <summary>Local/external profile setup via UMU + winetricks: app-owned profiles initialize if
    /// missing; existing external/Faugus prefixes are backed up before installing only the missing
    /// verbs in order, saving/restoring the effective Windows version around the installers.</summary>
    public static async Task<PrepareOutcome> PrepareLocalAsync(PrefixProfile profile, IProcessRunner runner,
        Action<string>? progress = null, CancellationToken ct = default)
    {
        IDisposable? profileLock = null;
        IDisposable? prefixLock = null;
        string? backupTarget = null;
        try
        {
            progress?.Invoke("Checking prefix and Proton runner…");
            if (string.IsNullOrWhiteSpace(profile.ProtonDir) || !Directory.Exists(profile.ProtonDir)
                || !File.Exists(Path.Combine(profile.ProtonDir, "proton")))
                return new PrepareOutcome(false, "Choose an installed Proton directory containing the `proton` executable.");
            var existing = LinuxProcess.Canonical(profile.PrefixRoot);
            if (!profile.Owned)
            {
                if (existing is null)
                    return new PrepareOutcome(false, "This prefix is not present on disk; initialize it first or create an app-owned profile.");
                if (new DirectoryInfo(existing).LinkTarget is not null)
                    return new PrepareOutcome(false, "Prefix is a symlink; refusing to operate on it.");
            }
            if (profile.Id != Guid.Empty)
                profileLock = PrefixLock.AcquireProfile(profile.Id);
            if (existing is not null) prefixLock = PrefixLock.Acquire(existing);
            if (existing is not null && IsPrefixInUse(existing))
                return new PrepareOutcome(false, "This prefix is in use by a running game or trainer; close it first.");
            var hasSystemReg = existing is not null && File.Exists(Path.Combine(existing, "system.reg"));
            if (!hasSystemReg)
            {
                if (!profile.Owned)
                    return new PrepareOutcome(false, $"No system.reg under '{profile.PrefixRoot}'; launch the game once to initialize this prefix.");
                progress?.Invoke("Initializing new prefix with UMU…");
                var (irc, iout) = await runner.RunAsync(UmuInitCommand(profile.PrefixRoot, profile.ProtonDir), ct)
                    .ConfigureAwait(false);
                if (!Directory.Exists(profile.PrefixRoot) || !File.Exists(Path.Combine(profile.PrefixRoot, "system.reg")))
                    return new PrepareOutcome(false, $"Prefix initialization failed (exit {irc}): {Tail(iout)}");
            }
            var canonical = LinuxProcess.Canonical(profile.PrefixRoot);
            if (canonical is null) return new PrepareOutcome(false, "Prefix directory is missing after initialization.");
            prefixLock ??= PrefixLock.Acquire(canonical);
            progress?.Invoke("Reading runtime registry…");
            var status = ProtonRuntime.ReadRuntimeStatus(canonical);
            if (status.Unknown) return new PrepareOutcome(false, status.UnknownReason ?? "Registry unreadable.");
            var missing = MissingVerbs(status);
            if (missing.Count == 0) return new PrepareOutcome(true, "Prefix already has .NET 4.8 and VC++ 2022.");

            if (!profile.Owned)
            {
                progress?.Invoke("Backing up external prefix…");
                var backupParent = ExternalBackupParent(canonical);
                Directory.CreateDirectory(backupParent);
                var prefixName = Path.GetFileName(canonical.TrimEnd(Path.DirectorySeparatorChar));
                var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6];
                var candidateBackup = Path.Combine(backupParent, $"{prefixName}-pre-setup-{stamp}");
                var stage = Path.Combine(backupParent, ".stage-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(stage);
                var copy = new ProcessSpec
                {
                    Executable = "cp",
                    Arguments = ["-a", "--reflink=auto", "--", canonical, Path.Combine(stage, "pfx")],
                };
                var (crc, cout) = await runner.RunAsync(copy, ct).ConfigureAwait(false);
                if (crc != 0 || !Directory.Exists(Path.Combine(stage, "pfx")))
                {
                    try { Directory.Delete(stage, recursive: true); } catch { }
                    return new PrepareOutcome(false, $"Backup failed; nothing was installed. {Tail(cout)}");
                }
                if (Directory.Exists(candidateBackup))
                {
                    try { Directory.Delete(stage, recursive: true); } catch { }
                    return new PrepareOutcome(false, "Backup target already exists; nothing was installed.");
                }
                Directory.Move(stage, candidateBackup);
                backupTarget = candidateBackup;
                if (IsPrefixInUse(canonical))
                    return new PrepareOutcome(false,
                        "A wineserver appeared during backup; nothing was installed.", backupTarget);
            }

            progress?.Invoke("Reading effective Windows version…");
            var (qrc, qstdout, qstderr) = await runner.RunSplitAsync(
                    UmuWinecfgVersion(canonical, profile.ProtonDir, "", query: true), ct)
                .ConfigureAwait(false);
            if (qrc != 0)
                return new PrepareOutcome(false,
                    $"Could not read effective Windows version (exit {qrc}): {Tail(qstdout + qstderr)}", backupTarget);
            string version;
            try { version = ParseWindowsVersionOutput(qstdout); }
            catch (PrepareException e) { return new PrepareOutcome(false, e.Message, backupTarget); }

            progress?.Invoke($"Installing missing runtimes ({string.Join(", ", missing)})…");
            var (wrc, wout) = await runner.RunAsync(UmuWinetricksCommand(canonical, profile.ProtonDir, missing), ct)
                .ConfigureAwait(false);
            progress?.Invoke($"Restoring Windows version '{version}'…");
            var (rrc, rout) = await runner.RunAsync(UmuWinecfgVersion(canonical, profile.ProtonDir, version, query: false), ct)
                .ConfigureAwait(false);
            if (wrc != 0)
                return new PrepareOutcome(false,
                    $"Installer failed (exit {wrc}){(rrc != 0 ? $"; restoring Windows version also failed (exit {rrc}): {Tail(rout)}" : "")}: {Tail(wout)}",
                    backupTarget);
            if (rrc != 0)
                return new PrepareOutcome(false,
                    $"Installer succeeded but restoring Windows version '{version}' failed (exit {rrc}): {Tail(rout)}",
                    backupTarget);
            progress?.Invoke("Waiting for wineserver to exit…");
            if (!await WaitForPrefixIdleAsync(canonical, ct: ct).ConfigureAwait(false))
                return new PrepareOutcome(false,
                    "A wineserver is still running on this prefix; close it and verify again.", backupTarget);
            progress?.Invoke("Verifying runtimes…");
            var after = ProtonRuntime.ReadRuntimeStatus(canonical);
            if (!after.Ready)
                return new PrepareOutcome(false,
                    $"Runtimes still missing after setup: {string.Join(", ", after.Missing)}.", backupTarget);
            return new PrepareOutcome(true, "Prefix prepared: .NET 4.8 and VC++ 2022 ready.", backupTarget);
        }
        catch (Exception e) when (e is PrepareException or System.ComponentModel.Win32Exception
            or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return new PrepareOutcome(false, e.Message, backupTarget);
        }
        finally
        {
            prefixLock?.Dispose();
            profileLock?.Dispose();
        }
    }

    /// <summary>Steam profile setup through native protontricks: verify the exact prefix/Proton and
    /// no active wineserver, back up pfx, install only missing verbs, restore the Windows version.</summary>
    public static async Task<PrepareOutcome> PrepareSteamAsync(SteamGame game, string steamRoot,
        IProcessRunner runner, Action<string>? progress = null, CancellationToken ct = default)
    {
        IDisposable? prefixLock = null;
        string? backupTarget = null;
        try
        {
            progress?.Invoke("Checking prefix, Steam state and protontricks…");
            if (!Directory.Exists(game.CompatData))
                return new PrepareOutcome(false,
                    "Launch this game with Proton in Steam first; the compatdata prefix is not initialized.");
            var pfx = LinuxProcess.Canonical(game.WinePrefix);
            if (pfx is null)
                return new PrepareOutcome(false, "This game's Proton prefix (pfx) is missing on disk.");
            if (new DirectoryInfo(pfx).LinkTarget is not null)
                return new PrepareOutcome(false, "Prefix is a symlink; refusing to operate on it.");
            prefixLock = PrefixLock.Acquire(pfx);
            if (IsPrefixInUse(pfx))
                return new PrepareOutcome(false, "This prefix is in use; close the game first.");
            if (LinuxProcess.ListProcesses().Any(p => p.Name is "steam" or "steamwebhelper"))
                return new PrepareOutcome(false, "Close Steam completely before preparing a Steam prefix.");

            ProcessSpec Scoped(ProcessSpec spec)
            {
                var env = new Dictionary<string, string>(spec.Environment) { ["STEAM_DIR"] = steamRoot };
                // Prefer native `protontricks` on PATH; fall back to the Flatpak export of the same tool.
                if (!ProtontricksOnPath && FlatpakProtontricksInstalled)
                {
                    return new ProcessSpec
                    {
                        Executable = "flatpak",
                        Arguments = ["run", "--command=protontricks", FlatpakProtontricksId, .. spec.Arguments],
                        WorkingDirectory = spec.WorkingDirectory,
                        Environment = env,
                    };
                }
                return new ProcessSpec
                {
                    Executable = spec.Executable,
                    Arguments = spec.Arguments,
                    WorkingDirectory = spec.WorkingDirectory,
                    Environment = env,
                };
            }

            progress?.Invoke("Querying protontricks prefix and Proton…");
            var (qrc, qstdout, qstderr) = await runner.RunSplitAsync(Scoped(ProtontricksEnvQuery(game.AppId, steamRoot)), ct)
                .ConfigureAwait(false);
            if (qrc != 0)
                return new PrepareOutcome(false,
                    $"protontricks could not query AppID {game.AppId} (exit {qrc}); is protontricks installed? {Tail(qstdout + qstderr)}");
            var parts = qstdout.Split('\0');
            var reportedPrefix = LinuxProcess.Canonical(parts[0].Trim()) ?? Path.GetFullPath(parts[0].Trim());
            var reportedProton = LinuxProcess.Canonical(parts.Length > 1 ? parts[1].Trim() : "")
                ?? (parts.Length > 1 ? parts[1].Trim() : "").TrimEnd('/');
            var expectedProtonRaw = ProtonDirFromConfigInfo(game.CompatData);
            var expectedProton = expectedProtonRaw is null ? null : LinuxProcess.Canonical(expectedProtonRaw) ?? expectedProtonRaw.TrimEnd('/');
            if (expectedProton is null || reportedPrefix != pfx || reportedProton != expectedProton)
                return new PrepareOutcome(false, "Start this game once with its selected Proton, then refresh.");

            progress?.Invoke("Reading runtime registry…");
            var status = ProtonRuntime.ReadRuntimeStatus(pfx);
            if (status.Unknown) return new PrepareOutcome(false, status.UnknownReason ?? "Registry unreadable.");
            var missing = MissingVerbs(status);
            if (missing.Count == 0) return new PrepareOutcome(true, "Prefix already has .NET 4.8 and VC++ 2022.");

            progress?.Invoke("Waiting for any wineserver to exit…");
            await runner.RunAsync(Scoped(ProtontricksWaitWineserver(game.AppId)), ct).ConfigureAwait(false);
            if (IsPrefixInUse(pfx))
                return new PrepareOutcome(false,
                    "An active wineserver is still using this prefix; close the game and any Wine process.");
            if (LinuxProcess.ListProcesses().Any(p => p.Name is "steam" or "steamwebhelper"))
                return new PrepareOutcome(false, "Steam was reopened; close it before preparing the prefix.");

            progress?.Invoke("Backing up prefix…");
            var backupParent = Path.Combine(game.CompatData, ".fling-launcher-backups");
            Directory.CreateDirectory(backupParent);
            var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6];
            var candidateBackup = Path.Combine(backupParent, "pre-setup-" + stamp);
            var stage = Path.Combine(backupParent, ".stage-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            var copy = new ProcessSpec
            {
                Executable = "cp",
                Arguments = ["-a", "--reflink=auto", "--", pfx, Path.Combine(stage, "pfx")],
            };
            var (crc, cout) = await runner.RunAsync(copy, ct).ConfigureAwait(false);
            if (crc != 0 || !Directory.Exists(Path.Combine(stage, "pfx")))
            {
                try { Directory.Delete(stage, recursive: true); } catch { }
                return new PrepareOutcome(false, $"Backup failed; nothing was installed. {Tail(cout)}");
            }
            if (Directory.Exists(candidateBackup))
            {
                try { Directory.Delete(stage, recursive: true); } catch { }
                return new PrepareOutcome(false, "Backup target already exists; nothing was installed.");
            }
            Directory.Move(stage, candidateBackup);
            backupTarget = candidateBackup;
            if (IsPrefixInUse(pfx))
                return new PrepareOutcome(false,
                    "A wineserver appeared during backup; nothing was installed.", backupTarget);

            progress?.Invoke("Reading effective Windows version…");
            var (vqrc, vqstdout, vqstderr) = await runner.RunSplitAsync(
                    Scoped(ProtontricksWinecfg(game.AppId, query: true)), ct)
                .ConfigureAwait(false);
            if (vqrc != 0)
                return new PrepareOutcome(false,
                    $"Could not read effective Windows version (exit {vqrc}): {Tail(vqstdout + vqstderr)}", backupTarget);
            string version;
            try { version = ParseWindowsVersionOutput(vqstdout); }
            catch (PrepareException e)
            {
                return new PrepareOutcome(false, e.Message, backupTarget);
            }

            progress?.Invoke($"Installing missing runtimes ({string.Join(", ", missing)}) via protontricks…");
            var (wrc, wout) = await runner.RunAsync(Scoped(ProtontricksWinetricks(game.AppId, missing)), ct)
                .ConfigureAwait(false);
            progress?.Invoke($"Restoring Windows version '{version}'…");
            var (rrc, rout) = await runner.RunAsync(Scoped(ProtontricksWinecfg(game.AppId, query: false, version)), ct)
                .ConfigureAwait(false);
            if (wrc != 0)
                return new PrepareOutcome(false,
                    $"Installer failed (exit {wrc}){(rrc != 0 ? $"; restoring Windows version also failed (exit {rrc}): {Tail(rout)}" : "")}: {Tail(wout)}",
                    backupTarget);
            if (rrc != 0)
                return new PrepareOutcome(false,
                    $"Installer succeeded but restoring Windows version '{version}' failed (exit {rrc}): {Tail(rout)}",
                    backupTarget);
            progress?.Invoke("Waiting for wineserver to exit…");
            if (!await WaitForPrefixIdleAsync(pfx, runner, Scoped(ProtontricksWaitWineserver(game.AppId)),
                    ct: ct).ConfigureAwait(false))
                return new PrepareOutcome(false,
                    "A wineserver is still running on this prefix; close it and verify again.", backupTarget);
            progress?.Invoke("Verifying runtimes…");
            var after = ProtonRuntime.ReadRuntimeStatus(pfx);
            if (!after.Ready)
                return new PrepareOutcome(false,
                    $"Runtimes still missing after setup: {string.Join(", ", after.Missing)}",
                    backupTarget);
            return new PrepareOutcome(true, "Prefix prepared: .NET 4.8 and VC++ 2022 ready.", backupTarget);
        }
        catch (Exception e) when (e is PrepareException or System.ComponentModel.Win32Exception
            or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return new PrepareOutcome(false,
                e is System.ComponentModel.Win32Exception
                    ? "protontricks is not installed; install the distro package 'protontricks' (with winetricks and cabextract), then retry."
                    : e.Message,
                backupTarget);
        }
        finally
        {
            prefixLock?.Dispose();
        }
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
    /// <summary>True only for OS URL handlers (steam://, https://) on Windows; never for executables.</summary>
    public bool UseShellExecute { get; init; }

    public System.Diagnostics.ProcessStartInfo ToStartInfo(string? cwdOverride = null,
        params (string Key, string Value)[] extraEnv)
    {
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = Executable,
            UseShellExecute = UseShellExecute,
            WorkingDirectory = cwdOverride ?? WorkingDirectory ?? "",
        };
        if (!UseShellExecute)
        {
            foreach (var arg in Arguments) psi.ArgumentList.Add(arg);
            // Never inherit conflicting Wine/Steam/UMU selectors; explicit Environment entries below
            // re-add the ones this command needs.
            foreach (var key in GameLaunch.InheritedKeysToStrip) psi.Environment.Remove(key);
            foreach (var (k, v) in Environment) psi.Environment[k] = v;
            foreach (var (k, v) in extraEnv) psi.Environment[k] = v;
        }
        return psi;
    }
}

/// <summary>Runs ProcessSpecs; injectable for tests. Captures output; bounded tail kept by the caller.</summary>
public interface IProcessRunner
{
    Task<(int ExitCode, string Output)> RunAsync(ProcessSpec spec, CancellationToken cancellation = default);

    async Task<(int ExitCode, string Stdout, string Stderr)> RunSplitAsync(ProcessSpec spec,
        CancellationToken cancellation = default)
    {
        var (rc, output) = await RunAsync(spec, cancellation).ConfigureAwait(false);
        return (rc, output, "");
    }
}

/// <summary>Production transport: real child processes. Never a shell.</summary>
public sealed class RealProcessRunner : IProcessRunner
{
    public async Task<(int ExitCode, string Output)> RunAsync(ProcessSpec spec, CancellationToken cancellation = default)
    {
        var (rc, stdout, stderr) = await RunSplitAsync(spec, cancellation).ConfigureAwait(false);
        return (rc, stdout + stderr);
    }

    public async Task<(int ExitCode, string Stdout, string Stderr)> RunSplitAsync(ProcessSpec spec,
        CancellationToken cancellation = default)
    {
        var psi = spec.ToStartInfo();
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        using var process = System.Diagnostics.Process.Start(psi)
            ?? throw new PrefixPreparer.PrepareException($"Could not start '{spec.Executable}'.");
        var output = process.StandardOutput.ReadToEndAsync(cancellation);
        var error = process.StandardError.ReadToEndAsync(cancellation);
        await process.WaitForExitAsync(cancellation).ConfigureAwait(false);
        return (process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
    }
}
