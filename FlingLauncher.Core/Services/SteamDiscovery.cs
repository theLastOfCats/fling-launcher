using System.Text;

namespace FlingLauncher.Services;

/// <summary>Result of scanning one Steam installation. Warnings never abort enumeration.</summary>
public sealed record SteamScan
{
    public List<SteamGame> Games { get; init; } = [];
    public List<string> Warnings { get; init; } = [];
}

/// <summary>Discovers installed Steam games from libraryfolders.vdf and appmanifest_*.acf.
/// Hand-rolled VDF reading: quoted strings and integers, no external dependency.</summary>
public static class SteamDiscovery
{
    /// <summary>Canonical Steam client root: $STEAM_DIR wins; on Windows checks registry + Program Files;
    /// on Linux checks $XDG_DATA_HOME/Steam (~/.local/share/Steam) then ~/.steam/steam.</summary>
    public static string? DefaultSteamRoot()
    {
        var steamDir = Environment.GetEnvironmentVariable("STEAM_DIR");
        if (!string.IsNullOrWhiteSpace(steamDir) && Directory.Exists(steamDir)) return steamDir;

        if (OperatingSystem.IsWindows())
        {
            var regPath = FlingLauncher.Windows.WindowsPlatform.ReadSteamPathFromRegistry();
            if (!string.IsNullOrWhiteSpace(regPath) && Directory.Exists(regPath)) return regPath;
            var winCandidates = new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Steam"),
            };
            return winCandidates.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) && Directory.Exists(p));
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var candidates = new[]
        {
            Path.Combine(Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } xdg
                ? xdg : Path.Combine(home, ".local", "share"), "Steam"),
            Path.Combine(home, ".steam", "steam"),
        };
        return candidates.FirstOrDefault(Directory.Exists);
    }

    /// <summary>Scans a Steam root: its canonical library plus every numeric path in libraryfolders.vdf.
    /// Invalid explicit root blocks only Steam discovery; broken manifests/duplicates yield warnings.</summary>
    public static SteamScan Discover(string? root)
    {
        var scan = new SteamScan();
        if (root is null || !Directory.Exists(root))
        {
            if (root is not null) scan.Warnings.Add($"Steam root '{root}' does not exist.");
            return scan;
        }
        var roots = new List<string> { root };
        var vdfPath = Path.Combine(root, "steamapps", "libraryfolders.vdf");
        if (File.Exists(vdfPath))
        {
            try
            {
                var text = File.ReadAllText(vdfPath);
                var vdf = VdfParser.Parse(text);
                foreach (var (key, value) in vdf.Children)
                {
                    // Numeric keys ("0","1",…) hold library objects with a quoted "path" value.
                    if (!uint.TryParse(key, out _)) continue;
                    var path = value.Children.FirstOrDefault(c => c.Key == "path").Node.Value;
                    if (path is { Length: > 0 } p && Directory.Exists(p) && !roots.Contains(p))
                        roots.Add(p);
                }
            }
            catch (Exception e)
            {
                scan.Warnings.Add($"Could not parse {vdfPath}: {e.Message}");
            }
        }
        // Missing library VDF = root-only scan, no warning.
        foreach (var library in roots) ScanLibrary(root, library, scan);
        return scan;
    }

    static void ScanLibrary(string steamRoot, string libraryRoot, SteamScan scan)
    {
        var steamapps = Path.Combine(libraryRoot, "steamapps");
        if (!Directory.Exists(steamapps)) return;
        var common = Path.Combine(steamapps, "common");
        foreach (var manifest in Directory.GetFiles(steamapps, "appmanifest_*.acf"))
        {
            var appIdText = Path.GetFileNameWithoutExtension(manifest)["appmanifest_".Length..];
            if (!uint.TryParse(appIdText, out var fileAppId))
            {
                scan.Warnings.Add($"Skipping {manifest}: unparsable AppID.");
                continue;
            }
            string text;
            try { text = File.ReadAllText(manifest); }
            catch (Exception e)
            {
                scan.Warnings.Add($"Could not read {manifest}: {e.Message}");
                continue;
            }
            AcfNode state;
            try { state = VdfParser.Parse(text); }
            catch (Exception e)
            {
                scan.Warnings.Add($"Could not parse {manifest}: {e.Message}");
                continue;
            }
            var appidText = state.Children.FirstOrDefault(c => c.Key == "appid").Node.Value;
            if (appidText is null || !uint.TryParse(appidText, out var appid) || appid != fileAppId)
            {
                scan.Warnings.Add($"{manifest}: appid mismatch (manifest id {fileAppId}, state {appidText ?? "missing"}); skipped.");
                continue;
            }
            var name = state.Children.FirstOrDefault(c => c.Key == "name").Node.Value;
            var installdir = state.Children.FirstOrDefault(c => c.Key == "installdir").Node.Value;
            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(installdir))
            {
                scan.Warnings.Add($"{manifest}: missing name or installdir; skipped.");
                continue;
            }
            // installdir must be one normal path component: no separators, no dots.
            if (installdir.Split('/', '\\').Length != 1 || installdir is "." or "..")
            {
                scan.Warnings.Add($"{manifest}: installdir '{installdir}' is not a single path component; skipped.");
                continue;
            }
            if (IsTooling(name))
            {
                continue;
            }
            var installDir = Path.Combine(common, installdir);
            if (!Directory.Exists(installDir))
            {
                scan.Warnings.Add($"{manifest}: install directory '{installDir}' missing; skipped.");
                continue;
            }
            if (scan.Games.Any(g => g.AppId == appid))
            {
                scan.Warnings.Add($"Duplicate AppID {appid} across libraries; skipped ambiguous entry.");
                continue;
            }
            scan.Games.Add(new SteamGame
            {
                AppId = appid,
                Name = name,
                InstallDir = installDir,
                SteamRoot = steamRoot,
                CompatData = Path.Combine(steamapps, "compatdata", appid.ToString()),
            });
        }
    }

    /// <summary>Known tooling apps that are never games.</summary>
    static bool IsTooling(string name) =>
        name.StartsWith("Proton ", StringComparison.Ordinal)
        || name.StartsWith("Proton-", StringComparison.Ordinal)
        || name.StartsWith("Steam Linux Runtime", StringComparison.Ordinal)
        || name.StartsWith("Steam Linux Runtime - ", StringComparison.Ordinal)
        || name == "Steamworks Common Redistributables"
        || name == "Steamworks Shared";
}

/// <summary>Flat key-value node from a VDF/ACF document.</summary>
public sealed class AcfNode
{
    public string? Value { get; init; }
    public List<(string Key, AcfNode Node)> Children { get; init; } = [];
}

/// <summary>Minimal VDF reader: quoted strings, integers, nested braces. Throws on malformed input.</summary>
public static class VdfParser
{
    public static AcfNode Parse(string text)
    {
        int pos = 0;
        SkipWhitespace(text, ref pos);
        // Real Valve files wrap the payload in one top-level key: "libraryfolders" { … },
        // "AppState" { … }. Accept both that shape and a bare { … } object.
        if (pos < text.Length && text[pos] != '{')
        {
            ReadToken(text, ref pos);
            SkipWhitespace(text, ref pos);
            if (pos >= text.Length || text[pos] != '{')
                throw new FormatException($"Expected '{{' at offset {pos}.");
        }
        var root = ParseNode(text, ref pos, expectObject: true, out var dummy);
        if (pos != text.Length)
        {
            SkipWhitespace(text, ref pos);
            if (pos != text.Length) throw new FormatException($"Trailing content at offset {pos}.");
        }
        return root;
    }

    static AcfNode ParseNode(string t, ref int pos, bool expectObject, out string? key)
    {
        key = null;
        SkipWhitespace(t, ref pos);
        if (expectObject)
        {
            if (pos >= t.Length || t[pos] != '{') throw new FormatException($"Expected '{{' at offset {pos}.");
            pos++;
            var children = new List<(string, AcfNode)>();
            while (true)
            {
                SkipWhitespace(t, ref pos);
                if (pos >= t.Length) throw new FormatException("Unterminated object.");
                if (t[pos] == '}') { pos++; return new AcfNode { Children = children }; }
                var childKey = ReadToken(t, ref pos);
                SkipWhitespace(t, ref pos);
                if (pos >= t.Length) throw new FormatException("Unterminated object.");
                if (t[pos] == '{')
                {
                    children.Add((childKey, ParseNode(t, ref pos, expectObject: true, out _)));
                }
                else
                {
                    var value = ReadToken(t, ref pos);
                    children.Add((childKey, new AcfNode { Value = value }));
                }
            }
        }
        throw new FormatException("Unreachable.");
    }

    static string ReadToken(string t, ref int pos)
    {
        SkipWhitespace(t, ref pos);
        if (pos >= t.Length) throw new FormatException("Expected a token.");
        if (t[pos] == '"')
        {
            pos++;
            var sb = new StringBuilder();
            while (pos < t.Length && t[pos] != '"')
            {
                if (t[pos] == '\\' && pos + 1 < t.Length)
                {
                    var c = t[pos + 1];
                    // VDF escapes: \" \\ \n \t \r
                    var decoded = c switch { 'n' => '\n', 't' => '\t', 'r' => '\r', _ => c };
                    sb.Append(decoded);
                    pos += 2;
                }
                else sb.Append(t[pos++]);
            }
            if (pos >= t.Length) throw new FormatException("Unterminated quoted string.");
            pos++;
            return sb.ToString();
        }
        // Bare token: read until whitespace, quote or brace.
        int start = pos;
        while (pos < t.Length && !char.IsWhiteSpace(t[pos]) && t[pos] != '"' && t[pos] != '{' && t[pos] != '}') pos++;
        if (pos == start) throw new FormatException($"Unexpected character '{t[pos]}' at offset {pos}.");
        return t[start..pos];
    }

    static void SkipWhitespace(string t, ref int pos)
    {
        while (pos < t.Length && char.IsWhiteSpace(t[pos])) pos++;
    }
}
