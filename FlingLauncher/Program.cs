using Avalonia;
using System.Runtime.Versioning;

[assembly: SupportedOSPlatform("linux")]

namespace FlingLauncher;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args) => BuildAvaloniaApp()
        .StartWithClassicDesktopLifetime(args);

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
    .UsePlatformDetect()
    .LogToTrace();
}
