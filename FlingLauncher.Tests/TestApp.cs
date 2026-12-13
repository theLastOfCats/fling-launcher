using Avalonia;
using Avalonia.Headless;
using FlingLauncher.Tests;

[assembly: AvaloniaTestApplication(typeof(TestAppBuilder))]
// Tests drive Linux process/file surfaces directly.
[assembly: System.Runtime.Versioning.SupportedOSPlatform("linux")]
// Tests share the scratch home and library file, so they run one at a time.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace FlingLauncher.Tests;

/// <summary>
/// Points HOME and XDG_*_HOME at the scratch folder before any test resolves paths:
/// the test host sets XDG_DATA_HOME itself, which runsettings cannot override.
/// </summary>
internal static class TestEnvironment
{
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void Init()
    {
        Environment.SetEnvironmentVariable("HOME", TestAppBuilder.Home);
        Environment.SetEnvironmentVariable("XDG_DATA_HOME", Path.Combine(TestAppBuilder.Home, ".local", "share"));
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", Path.Combine(TestAppBuilder.Home, ".config"));
        Environment.SetEnvironmentVariable("XDG_STATE_HOME", Path.Combine(TestAppBuilder.Home, ".local", "state"));
        foreach (var dir in new[]
                 {
                     Path.Combine(TestAppBuilder.Home, ".local", "share"),
                     Path.Combine(TestAppBuilder.Home, ".config"),
                     Path.Combine(TestAppBuilder.Home, ".local", "state"),
                 })
        {
            Directory.CreateDirectory(dir);
        }
    }
}

public static class TestAppBuilder
{
    /// <summary>The scratch home. Every XDG location the app uses resolves under it.</summary>
    public const string Home = "/tmp/flinglauncher-tests-home";

    public static string DataDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "fling-launcher");

    public static string ConfigDir => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)
        is string cfg && cfg != "" ? Path.Combine(cfg, "fling-launcher") : "";

    /// <summary>Wipes the scratch home; optionally seeds the library JSON.</summary>
    public static void ResetHome(string? libraryJson = null)
    {
        if (Directory.Exists(Home)) Directory.Delete(Home, recursive: true);
        foreach (var dir in new[]
                 {
                     Path.Combine(Home, ".local", "share"),
                     Path.Combine(Home, ".config"),
                     Path.Combine(Home, ".local", "state"),
                 })
        {
            Directory.CreateDirectory(dir);
        }
        if (libraryJson == null) return;
        var configDir = ConfigDir;
        Directory.CreateDirectory(configDir);
        File.WriteAllText(Path.Combine(configDir, "library.json"), libraryJson);
    }

    public static AppBuilder BuildAvaloniaApp()
    {
        ResetHome();
        if (!Path.GetFullPath(DataDir).StartsWith(Path.GetFullPath(Home) + "/", StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"Launcher data resolves to '{DataDir}', not under {Home}: run tests with the scratch-home module initializer active.");
        // No test reaches the internet: every HttpClient goes through a proxy that refuses connections.
        System.Net.Http.HttpClient.DefaultProxy = new System.Net.WebProxy("http://127.0.0.1:9");
        return AppBuilder.Configure<FlingLauncher.App>().UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
    }
}
