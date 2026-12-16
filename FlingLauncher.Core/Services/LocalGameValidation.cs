using FlingLauncher.Linux;
using IOPath = System.IO.Path;

namespace FlingLauncher.Services;

/// <summary>Shared validation and normalization rules for manual local game entries across UI frontends.</summary>
public static class LocalGameValidation
{
    public static string SuggestGameName(string exePath)
    {
        var stem = IOPath.GetFileNameWithoutExtension(exePath)?.Trim() ?? "";
        var generic = stem.Equals("game", StringComparison.OrdinalIgnoreCase)
            || stem.Equals("launcher", StringComparison.OrdinalIgnoreCase)
            || stem.Equals("start", StringComparison.OrdinalIgnoreCase)
            || stem.Equals("play", StringComparison.OrdinalIgnoreCase);
        if (generic || stem.Length == 0)
        {
            var parent = IOPath.GetFileName(IOPath.GetDirectoryName(exePath) ?? "");
            if (!string.IsNullOrWhiteSpace(parent)) return parent;
        }
        return stem.Replace('_', ' ');
    }

    public static bool TryAbsoluteExe(string? raw, out string path, out string error)
    {
        path = raw?.Trim() ?? "";
        error = "";
        if (path.Length == 0 || !IOPath.IsPathRooted(path) || !File.Exists(path))
        {
            error = Localization.T("add_game.err.exe_abs");
            return false;
        }
        if (!path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            error = Localization.T("add_game.err.exe_ext");
            return false;
        }
        path = IOPath.GetFullPath(path);
        return true;
    }

    /// <summary>Validates an existing prefix directory and normalizes compatdata wrappers to their inner pfx.</summary>
    public static bool TryNormalizeExistingPrefix(string prefix, out string canonical, out string error)
    {
        canonical = "";
        error = "";
        if (string.IsNullOrWhiteSpace(prefix) || !IOPath.IsPathRooted(prefix) || !Directory.Exists(prefix))
        {
            error = Localization.T("add_game.err.prefix_abs");
            return false;
        }
        var rootFull = LinuxProcess.Canonical(prefix);
        if (rootFull is null)
        {
            error = Localization.T("add_game.err.prefix_resolve");
            return false;
        }

        if (Directory.Exists(IOPath.Combine(rootFull, "drive_c"))
            && File.Exists(IOPath.Combine(rootFull, "system.reg")))
        {
            var innerPfx = IOPath.Combine(rootFull, "pfx");
            if (File.Exists(innerPfx) || Directory.Exists(innerPfx))
            {
                var info = Directory.Exists(innerPfx)
                    ? (FileSystemInfo)new DirectoryInfo(innerPfx)
                    : new FileInfo(innerPfx);
                var target = info.LinkTarget is not null
                    ? info.ResolveLinkTarget(returnFinalTarget: true)?.FullName
                    : innerPfx;
                var resolved = target is null ? null : LinuxProcess.Canonical(target);
                if (!string.Equals(resolved, rootFull, StringComparison.Ordinal))
                {
                    error = Localization.T("add_game.err.prefix_inner_pfx");
                    return false;
                }
            }
            canonical = rootFull;
            return true;
        }

        var nestedPfx = IOPath.Combine(rootFull, "pfx");
        var nestedCanonical = LinuxProcess.Canonical(nestedPfx);
        if (nestedCanonical is not null
            && Directory.Exists(IOPath.Combine(nestedCanonical, "drive_c"))
            && File.Exists(IOPath.Combine(nestedCanonical, "system.reg")))
        {
            canonical = nestedCanonical;
            return true;
        }

        error = Localization.T("add_game.err.prefix_missing_files");
        return false;
    }
}
