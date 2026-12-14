using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using FlingLauncher.Services;

namespace FlingLauncher.Windows;

/// <summary>Native Windows process inspection and registry reads (100% NativeAOT-safe P/Invoke,
/// zero extra NuGet packages, never invoked on Linux).</summary>
public static unsafe class WindowsPlatform
{
    /// <summary>Test seam: when non-null, process queries read this list instead of Win32 Process APIs.</summary>
    internal static List<(int Pid, string ExePath)>? FakeProcesses;

    /// <summary>Test seam: when non-null, runtime registry queries return this status.</summary>
    internal static RuntimeStatus? FakeRuntimeStatus;

    const uint ProcessQueryLimitedInformation = 0x1000;
    const uint HkeyCurrentUser = 0x80000001u;
    const uint HkeyLocalMachine = 0x80000002u;
    const uint KeyRead = 0x20019u;
    const uint KeyWow6464Key = 0x0100u;
    const uint KeyWow6432Key = 0x0200u;
    const uint RegDword = 4u;
    const uint RegSz = 1u;
    const uint RegExpandSz = 2u;
    const uint MinDotNetRelease = 528040; // .NET Framework 4.8

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern nint OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(nint hObject);

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool QueryFullProcessImageNameW(nint hProcess, uint dwFlags, char* lpExeName, ref uint lpdwSize);

    [SupportedOSPlatform("windows")]
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    static extern int RegOpenKeyExW(nuint hKey, string lpSubKey, uint ulOptions, uint samDesired, out nuint phkResult);

    [SupportedOSPlatform("windows")]
    [DllImport("advapi32.dll")]
    static extern int RegCloseKey(nuint hKey);

    [SupportedOSPlatform("windows")]
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    static extern int RegQueryValueExW(nuint hKey, string lpValueName, nint lpReserved, out uint lpType, byte* lpData, ref uint lpcbData);

    /// <summary>Finds a running Windows process whose executable resides inside `installDir`.</summary>
    public static int? FindRunningProcessUnder(string installDir)
    {
        var dir = NormalizeWinDir(installDir);
        if (dir.Length == 0) return null;
        var prefix = dir.EndsWith(Path.DirectorySeparatorChar) ? dir : dir + Path.DirectorySeparatorChar;
        foreach (var (pid, exePath) in EnumerateProcessPaths())
        {
            var normalized = NormalizeWinPath(exePath);
            if (!normalized.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
            if (normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return pid;
        }
        return null;
    }

    /// <summary>Finds a running Windows process matching any of the given executable paths.</summary>
    public static int? FindRunningExe(IEnumerable<string> exePaths)
    {
        var targets = exePaths
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Select(NormalizeWinPath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (targets.Count == 0) return null;
        foreach (var (pid, exePath) in EnumerateProcessPaths())
        {
            if (targets.Contains(NormalizeWinPath(exePath)))
                return pid;
        }
        return null;
    }

    static IEnumerable<(int Pid, string ExePath)> EnumerateProcessPaths()
    {
        if (FakeProcesses is { } fakes) return fakes;
        if (!OperatingSystem.IsWindows()) return [];

        var list = new List<(int, string)>();
        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                var path = TryGetProcessImagePath(proc.Id);
                if (!string.IsNullOrEmpty(path)) list.Add((proc.Id, path));
            }
            catch { }
            finally { proc.Dispose(); }
        }
        return list;
    }

    [SupportedOSPlatform("windows")]
    static string? TryGetProcessImagePath(int pid)
    {
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == 0) return null;
        try
        {
            uint size = 1024;
            Span<char> buffer = stackalloc char[(int)size];
            fixed (char* ptr = buffer)
            {
                if (!QueryFullProcessImageNameW(handle, 0, ptr, ref size) || size == 0)
                    return null;
                return new string(buffer[..(int)size]);
            }
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    /// <summary>Reads Steam installation directory from HKCU\Software\Valve\Steam\SteamPath on Windows.</summary>
    public static string? ReadSteamPathFromRegistry()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var raw = ReadRegString(HkeyCurrentUser, @"Software\Valve\Steam", "SteamPath", KeyRead);
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return raw.Replace('/', Path.DirectorySeparatorChar);
    }

    /// <summary>Evaluates native Windows .NET Framework 4.8 and VC++ 2022 redistributable keys (read-only).</summary>
    public static RuntimeStatus ReadWindowsRuntimeStatus()
    {
        if (FakeRuntimeStatus is { } fake) return fake;
        if (!OperatingSystem.IsWindows())
            return new RuntimeStatus { Unknown = true, UnknownReason = "Not running on Windows." };

        var missing = new List<string>();
        var net64Install = ReadRegDword(HkeyLocalMachine, @"SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full", "Install", KeyRead | KeyWow6464Key);
        var net64Release = ReadRegDword(HkeyLocalMachine, @"SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full", "Release", KeyRead | KeyWow6464Key);
        if (net64Install != 1 || (net64Release ?? 0) < MinDotNetRelease) missing.Add(".NET 4.8");

        var net32Install = ReadRegDword(HkeyLocalMachine, @"SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full", "Install", KeyRead | KeyWow6432Key);
        var net32Release = ReadRegDword(HkeyLocalMachine, @"SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full", "Release", KeyRead | KeyWow6432Key);
        if (net32Install != 1 || (net32Release ?? 0) < MinDotNetRelease) missing.Add(".NET 4.8 (32-bit)");

        var vc64Installed = ReadRegDword(HkeyLocalMachine, @"SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64", "Installed", KeyRead | KeyWow6464Key);
        var vc64Minor = ReadRegDword(HkeyLocalMachine, @"SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64", "Minor", KeyRead | KeyWow6464Key);
        if (vc64Installed != 1 || (vc64Minor ?? 0) < 30) missing.Add("VC++ 2022 x64");

        var vc32Installed = ReadRegDword(HkeyLocalMachine, @"SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x86", "Installed", KeyRead | KeyWow6432Key);
        var vc32Minor = ReadRegDword(HkeyLocalMachine, @"SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x86", "Minor", KeyRead | KeyWow6432Key);
        if (vc32Installed != 1 || (vc32Minor ?? 0) < 30) missing.Add("VC++ 2022 x86");

        return new RuntimeStatus
        {
            DotNetReady = !missing.Any(m => m.StartsWith(".NET", StringComparison.Ordinal)),
            VcReady = !missing.Any(m => m.StartsWith("VC", StringComparison.Ordinal)),
            Missing = missing,
        };
    }

    [SupportedOSPlatform("windows")]
    static uint? ReadRegDword(uint root, string subKey, string valueName, uint sam)
    {
        if (RegOpenKeyExW(root, subKey, 0, sam, out var key) != 0) return null;
        try
        {
            uint value = 0;
            uint size = sizeof(uint);
            if (RegQueryValueExW(key, valueName, 0, out var type, (byte*)&value, ref size) != 0)
                return null;
            return type == RegDword ? value : null;
        }
        finally
        {
            RegCloseKey(key);
        }
    }

    [SupportedOSPlatform("windows")]
    static string? ReadRegString(uint root, string subKey, string valueName, uint sam)
    {
        if (RegOpenKeyExW(root, subKey, 0, sam, out var key) != 0) return null;
        try
        {
            uint size = 0;
            if (RegQueryValueExW(key, valueName, 0, out var type, null, ref size) != 0
                || (type != RegSz && type != RegExpandSz) || size == 0 || size > 16384)
                return null;
            var buf = new byte[size];
            fixed (byte* ptr = buf)
            {
                if (RegQueryValueExW(key, valueName, 0, out _, ptr, ref size) != 0)
                    return null;
            }
            var text = System.Text.Encoding.Unicode.GetString(buf, 0, (int)size);
            return text.TrimEnd('\0');
        }
        finally
        {
            RegCloseKey(key);
        }
    }

    static string NormalizeWinPath(string path) =>
        path.Trim().Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);

    static string NormalizeWinDir(string path)
    {
        var p = NormalizeWinPath(path);
        return p.Length > 3 ? p.TrimEnd(Path.DirectorySeparatorChar) : p;
    }
}
