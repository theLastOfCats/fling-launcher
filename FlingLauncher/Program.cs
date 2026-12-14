using Avalonia;
using System.Runtime.Versioning;
using FlingLauncher.Cli;

[assembly: SupportedOSPlatform("linux")]

namespace FlingLauncher;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--cli")
            return CliRunner.Run(args[1..]);

        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UsePlatformDetect()
        .LogToTrace();
}
