using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace FlingLauncher.Linux;

/// <summary>A same-user wineserver matched to a canonical prefix and a concrete Proton directory.</summary>
public sealed record RunningTarget
{
    public required string PrefixCanonical { get; init; }
    public required string ProtonDir { get; init; }
    public required int WineserverPid { get; init; }
    /// <summary>Steam AppID when the wineserver runs under a Steam compatdata (env SteamAppId).</summary>
    public uint? SteamAppId { get; init; }
}

/// <summary>Process snapshot seam for tests: (pid, comm, WINEPREFIX, STEAM_COMPAT_DATA_PATH,
/// SteamAppId, exe-mappings). When set, /proc scans read this instead of the real process list.</summary>
internal sealed record FakeProcEntry(int Pid, string Comm, string WinePrefix, string SteamCompatData,
    string SteamAppId, string[] ExeMappings);

/// <summary>Canonical prefix identity (device/inode) and Wine process scanning. No fallbacks:
/// ambiguous or vanished servers are rejected, never guessed. Raw /proc contents are never logged.</summary>
public static unsafe class LinuxProcess
{
    /// <summary>Test seam; null = real /proc.</summary>
    internal static List<FakeProcEntry>? FakeProcesses;

    [StructLayout(LayoutKind.Sequential)]
    struct Stat
    {
        public ulong StDev;
        public ulong StIno;
        public ulong StNlink;
        public uint StMode;
        public uint StUid;
        public uint StGid;
        public int __Pad0;
        public ulong StRdev;
        public long StSize;
        public long StBlksize;
        public long StBlocks;
        public long StAtime, StAtimeNs, StMtime, StMtimeNs, StCtime, StCtimeNs;
        public long __Unused0, __Unused1, __Unused2;
    }

    [SupportedOSPlatform("linux")]
    [DllImport("libc", SetLastError = true)]
    static extern int stat(string pathname, Stat* buf);

    [SupportedOSPlatform("linux")]
    [DllImport("libc")]
    static extern uint getuid();

    [SupportedOSPlatform("linux")]
    [DllImport("libc", SetLastError = true)]
    static extern byte* realpath(string path, byte* resolvedPath);

    /// <summary>device:inode of a path, or null when absent (Linux only).</summary>
    public static (long Dev, long Ino)? FileIdentity(string path)
    {
        if (!OperatingSystem.IsLinux()) return null;
        Stat st;
        var ptr = &st;
        if (stat(path, ptr) != 0) return null;
        return ((long)st.StDev, (long)st.StIno);
    }

    [SupportedOSPlatform("linux")]
    static uint? FileUid(string path)
    {
        Stat st;
        var ptr = &st;
        return stat(path, ptr) == 0 ? st.StUid : null;
    }

    /// <summary>Canonical (realpath-resolved on Linux, trailing-slash-trimmed, existing) directory string, or null.</summary>
    public static string? Canonical(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            if (!Directory.Exists(path)) return null;
            if (OperatingSystem.IsLinux())
            {
                Span<byte> buf = stackalloc byte[4096];
                fixed (byte* ptr = buf)
                {
                    var res = realpath(path, ptr);
                    if (res != null)
                    {
                        var len = 0;
                        while (len < buf.Length && res[len] != 0) len++;
                        var resolved = Encoding.UTF8.GetString(buf[..len]);
                        return TrimTrailingSeparator(resolved);
                    }
                }
            }
            return TrimTrailingSeparator(Path.GetFullPath(path));
        }
        catch
        {
            return null;
        }
    }

    static string TrimTrailingSeparator(string path)
    {
        if (path.Length <= 1) return path;
        if (OperatingSystem.IsWindows() && path.Length == 3 && path[1] == ':' && (path[2] == '\\' || path[2] == '/'))
            return path;
        return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    public static int CurrentUid() => OperatingSystem.IsLinux() ? (int)getuid() : 0;

    public static List<(int Pid, string Name)> ListProcesses()
    {
        if (FakeProcesses is { } fakes)
            return fakes.Select(f => (f.Pid, f.Comm)).ToList();
        if (!OperatingSystem.IsLinux()) return [];
        var result = new List<(int, string)>();
        foreach (var dir in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(dir), out var pid)) continue;
            try
            {
                var comm = File.ReadAllText(Path.Combine(dir, "comm")).TrimEnd('\n');
                result.Add((pid, comm));
            }
            catch { /* raced away */ }
        }
        return result;
    }

    /// <summary>Reads /proc/&lt;pid&gt;/environ; returns only WINEPREFIX, STEAM_COMPAT_DATA_PATH, SteamAppId.</summary>
    public static (string WinePrefix, string SteamCompatData, string SteamAppId)? ReadWineEnv(int pid)
    {
        if (FakeProcesses is { } fakes && fakes.FirstOrDefault(f => f.Pid == pid) is { } fake)
            return (fake.WinePrefix, fake.SteamCompatData, fake.SteamAppId);
        if (!OperatingSystem.IsLinux()) return null;
        string? winePrefix = null, compat = null, appId = null;
        try
        {
            var bytes = File.ReadAllBytes($"/proc/{pid}/environ");
            var text = Encoding.UTF8.GetString(bytes);
            foreach (var entry in text.Split('\0'))
            {
                var eq = entry.IndexOf('=');
                if (eq <= 0) continue;
                var key = entry[..eq];
                var value = entry[(eq + 1)..];
                switch (key)
                {
                    case "WINEPREFIX": winePrefix = value; break;
                    case "STEAM_COMPAT_DATA_PATH": compat = value; break;
                    case "SteamAppId": appId = value; break;
                }
            }
        }
        catch
        {
            return null; // raced away or unreadable
        }
        return (winePrefix ?? "", compat ?? "", appId ?? "");
    }

    /// <summary>Same-user wineservers: /proc/&lt;pid&gt;/exe link target. Only names `wineserver`.</summary>
    public static List<(int Pid, string ExePath)> ListWineServers()
    {
        if (FakeProcesses is { } fakes)
            return fakes.Where(f => f.Comm == "wineserver")
                .Select(f => (f.Pid, $"/proc/{f.Pid}/exe")).ToList();
        if (!OperatingSystem.IsLinux()) return [];
        var uid = getuid();
        var servers = new List<(int, string)>();
        foreach (var (pid, name) in ListProcesses())
        {
            if (name != "wineserver") continue;
            try
            {
                if (FileUid($"/proc/{pid}") != uid) continue;
                var target = ReadLink($"/proc/{pid}/exe");
                if (target is { Length: > 0 }) servers.Add((pid, target));
            }
            catch { }
        }
        return servers;
    }

    /// <summary>/proc/&lt;pid&gt;/exe identity for the wineserver executable check.</summary>
    public static (long Dev, long Ino)? ExeIdentity(int pid)
    {
        if (FakeProcesses is { } fakes && fakes.FirstOrDefault(f => f.Pid == pid) is { } fake)
            return FileIdentity($"/proc/{fake.Pid}/exe") is { } real && real.Dev != 0
                ? real
                : FileIdentity(Path.Combine(FakeProtonRoot, "files", "bin", "wineserver"));
        return FileIdentity($"/proc/{pid}/exe");
    }

    /// <summary>Test seam: the Proton root that fake wineservers are treated as running from.</summary>
    internal static string FakeProtonRoot = "";

    [SupportedOSPlatform("linux")]
    [DllImport("libc", SetLastError = true)]
    static extern nint readlink(string pathname, byte* buf, nuint bufsiz);

    /// <summary>Resolves a symlink target through readlink(2).</summary>
    [SupportedOSPlatform("linux")]
    static string? ReadLink(string path)
    {
        Span<byte> buf = stackalloc byte[4096];
        fixed (byte* p = buf)
        {
            var n = readlink(path, p, (nuint)buf.Length);
            if (n < 0) return null;
            return Encoding.UTF8.GetString(buf[..(int)n]);
        }
    }

    /// <summary>The wineserver socket the process sees inside its namespace:
    /// /proc/&lt;pid&gt;/root/tmp/.wine-&lt;uid&gt;/server-&lt;dev:x&gt;-&lt;ino:x&gt;/socket. Returns the host path when it exists.</summary>
    public static string? WineserverSocketPath(int pid, string prefixCanonical)
    {
        try
        {
            if (FileIdentity(prefixCanonical) is not (var dev, var ino)) return null;
            var uid = CurrentUid();
            var socketPath = $"/proc/{pid}/root/tmp/.wine-{uid}/server-{dev:x}-{ino:x}/socket";
            return File.Exists(socketPath) ? socketPath : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Whether /proc/&lt;pid&gt;/maps maps a Windows EXE from inside `directory` (canonical path under it).</summary>
    public static bool MapsExecutableUnder(int pid, string directory)
    {
        var canonical = Canonical(directory) ?? CanonicalDirectory(directory);
        return MapsExe(pid, path =>
        {
            var full = Path.GetFullPath(path);
            return full.StartsWith(canonical + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        });
    }

    /// <summary>Whether /proc/&lt;pid&gt;/maps maps a Windows EXE at exactly `exePath` (canonical path match).</summary>
    public static bool MapsExecutable(int pid, string exePath)
    {
        var canonical = Path.GetFullPath(exePath);
        return MapsExe(pid, path => Path.GetFullPath(path).Equals(canonical, StringComparison.Ordinal));
    }

    static string CanonicalDirectory(string directory)
    {
        var full = Path.GetFullPath(directory);
        return full.Length > 1 ? full.TrimEnd(Path.DirectorySeparatorChar) : full;
    }

    /// <summary>Pathname field of a /proc/&lt;pid&gt;/maps line (fields are space-separated; the
    /// pathname itself may contain spaces). Null when the line has no pathname.</summary>
    internal static string? MapsPathName(string line)
    {
        var idx = 0;
        for (var field = 0; field < 5; field++)
        {
            while (idx < line.Length && !char.IsWhiteSpace(line[idx])) idx++;
            if (idx >= line.Length) return null;
            while (idx < line.Length && char.IsWhiteSpace(line[idx])) idx++;
        }
        return idx < line.Length ? line[idx..].TrimEnd() : null;
    }

    static bool MapsExe(int pid, Func<string, bool> predicate)
    {
        if (FakeProcesses is { } fakes && fakes.FirstOrDefault(f => f.Pid == pid) is { } fake)
        {
            return fake.ExeMappings.Any(m =>
                m.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && predicate(m));
        }
        try
        {
            foreach (var line in File.ReadLines($"/proc/{pid}/maps"))
            {
                var path = MapsPathName(line);
                if (path is null || path.Length == 0 || !path.StartsWith('/')) continue;
                if (!path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
                if (predicate(path)) return true;
            }
        }
        catch { }
        return false;
    }
}
