using System.Text;
using FlingLauncher.Linux;

namespace FlingLauncher.Services;

/// <summary>Runtime readiness verdict for a Wine prefix.</summary>
public sealed record RuntimeStatus
{
    public bool DotNetReady { get; init; }
    public bool VcReady { get; init; }
    public IReadOnlyList<string> Missing { get; init; } = [];
    /// <summary>Unreadable/unsupported registry or absent prefix: unknown, never "permission to install".</summary>
    public bool Unknown { get; init; }
    public string? UnknownReason { get; init; }

    public bool Ready => !Unknown && DotNetReady && VcReady;
}

/// <summary>Reads Wine registry readiness from system.reg: .NET Framework 4.8+ and VC++ 2022
/// redistributables (x64 native + x86 under Wow6432Node). Read-only; never installs.</summary>
public static partial class ProtonRuntime
{
    const uint MinDotNetRelease = 528040; // .NET 4.8

    /// <summary>Streams system.reg once and evaluates runtime keys. Rejects unreadable/unsupported
    /// registries as Unknown rather than implying anything is installed.</summary>
    public static RuntimeStatus ReadRuntimeStatus(string pfx)
    {
        var canonical = LinuxProcess.Canonical(pfx);
        var systemReg = canonical is null ? null : Path.Combine(canonical, "system.reg");
        if (canonical is null || systemReg is null || !File.Exists(systemReg))
            return new RuntimeStatus { Unknown = true, UnknownReason = $"No system.reg under '{pfx}'." };
        // A local prefix carries pfx -> . (resolving to itself); a Steam compatdata prefix IS the
        // pfx directory itself with no inner entry. Any inner pfx that does not resolve back to
        // this directory means the argument is not the canonical prefix.
        var innerPfx = Path.Combine(canonical, "pfx");
        if (File.Exists(innerPfx) || Directory.Exists(innerPfx))
        {
            // Resolve symlinks (a local prefix's pfx -> .) before comparing canonical paths.
            var info = new FileInfo(innerPfx);
            var target = info.ResolveLinkTarget(returnFinalTarget: true);
            var resolved = LinuxProcess.Canonical(target?.FullName ?? innerPfx);
            if (!string.Equals(resolved, canonical, StringComparison.Ordinal))
                return new RuntimeStatus { Unknown = true, UnknownReason = $"'{pfx}' is not the canonical prefix (inner pfx points elsewhere)." };
        }
        try
        {
            using var stream = File.OpenRead(systemReg);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return EvaluateRegistry(reader);
        }
        catch (Exception e)
        {
            return new RuntimeStatus { Unknown = true, UnknownReason = $"Cannot read {systemReg}: {e.Message}" };
        }
    }

    public static RuntimeStatus EvaluateRegistry(TextReader reader)
    {
        var first = reader.ReadLine();
        if (first is null || !first.StartsWith("WINE REGISTRY Version 2", StringComparison.Ordinal))
            return new RuntimeStatus { Unknown = true, UnknownReason = "Not a Wine v2 registry file." };
        // #arch line: win64 required. Tolerates missing (older Wine omitted it) only when version line says win64.
        var arch = "";
        var line = reader.ReadLine();
        if (line is not null && line.StartsWith("#arch=", StringComparison.Ordinal))
            arch = line["#arch=".Length..];
        if (arch is not ("win64" or "")) return new RuntimeStatus { Unknown = true, UnknownReason = $"Registry arch '{arch}' is not win64." };

        // The exact sections whose quoted dword values we need, keyed case-insensitively.
        var wanted = new Dictionary<string, RegSection>(StringComparer.OrdinalIgnoreCase);
        void Want(string path) => wanted[path] = new RegSection(path);
        Want(@"Software\Microsoft\NET Framework Setup\NDP\v4\Full");
        Want(@"Software\Wow6432Node\Microsoft\NET Framework Setup\NDP\v4\Full");
        Want(@"Software\Microsoft\VisualStudio\14.0\VC\Runtimes\x64");
        Want(@"Software\Wow6432Node\Microsoft\VisualStudio\14.0\VC\Runtimes\x86");

        string? current = null;
        while ((line = reader.ReadLine()) is not null)
        {
            if (line.Length == 0) continue;
            if (line.StartsWith('['))
            {
                var end = line.IndexOf(']');
                if (end < 0) { current = null; continue; }
                // The optional "#time"/timestamp suffix sits AFTER the ']' in Wine's format, so the
                // bracketed section itself needs no trimming.
                var key = UnescapeRegPath(line[1..end]);
                current = wanted.TryGetValue(key, out var w) ? key : null;
                continue;
            }
            if (current is null) continue;
            // Only quoted "Name"=dword:XXXXXXXX values matter.
            if (line.StartsWith('"'))
            {
                var quote = line.IndexOf('"', 1);
                if (quote < 0) continue;
                var name = line[1..quote];
                var rest = line[(quote + 1)..].TrimStart();
                if (!rest.StartsWith("=dword:", StringComparison.Ordinal)) continue;
                var hex = rest["=dword:".Length..].Trim();
                if (!uint.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out var value)) continue;
                wanted[current].Values[name] = value;
            }
        }

        var missing = new List<string>();
        var netNative = wanted[@"Software\Microsoft\NET Framework Setup\NDP\v4\Full"];
        var netWow = wanted[@"Software\Wow6432Node\Microsoft\NET Framework Setup\NDP\v4\Full"];
        if (!netNative.Has("Install", 1) || !netNative.AtLeast("Release", MinDotNetRelease)) missing.Add(".NET 4.8");
        if (!netWow.Has("Install", 1) || !netWow.AtLeast("Release", MinDotNetRelease)) missing.Add(".NET 4.8 (32-bit)");

        var vcX64 = wanted[@"Software\Microsoft\VisualStudio\14.0\VC\Runtimes\x64"];
        var vcX86 = wanted[@"Software\Wow6432Node\Microsoft\VisualStudio\14.0\VC\Runtimes\x86"];
        if (!vcX64.Has("Installed", 1) || !vcX64.AtLeast("Minor", 30)) missing.Add("VC++ 2022 x64");
        if (!vcX86.Has("Installed", 1) || !vcX86.AtLeast("Minor", 30)) missing.Add("VC++ 2022 x86");

        return new RuntimeStatus { DotNetReady = !missing.Any(m => m.StartsWith(".NET")), VcReady = !missing.Any(m => m.StartsWith("VC")), Missing = missing };
    }

    /// <summary>Wine escapes backslashes in section paths; the section text holds literal `\\` per Wine's escaping.</summary>
    static string UnescapeRegPath(string section)
    {
        var sb = new StringBuilder(section.Length);
        for (var i = 0; i < section.Length; i++)
        {
            var c = section[i];
            if (c == '\\' && i + 1 < section.Length && section[i + 1] == '\\') { sb.Append('\\'); i++; }
            else sb.Append(c);
        }
        return sb.ToString();
    }

    sealed class RegSection(string path)
    {
        public string Path { get; } = path;
        public Dictionary<string, uint> Values { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool Has(string name, uint value) => Values.TryGetValue(name, out var v) && v == value;
        public bool AtLeast(string name, uint value) => Values.TryGetValue(name, out var v) && v >= value;
    }
}
