using Avalonia;
using FlingLauncher.Cli;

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

    public static AppBuilder BuildAvaloniaApp()
    {
        // Software rendering by default on Linux/X11: the workbench UI is
        // static text and lists, while the GL path pulls Mesa + libLLVM
        // (~50 MB RSS) into the process for nothing. FLING_RENDER_MODE=gl
        // restores the GPU path. Measured: 183 -> 114 MB RSS, idle CPU same.
        var gl = string.Equals(
            Environment.GetEnvironmentVariable("FLING_RENDER_MODE"), "gl",
            StringComparison.OrdinalIgnoreCase);
        return AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new X11PlatformOptions
            {
                RenderingMode = gl
                    ? new[] { X11RenderingMode.Glx, X11RenderingMode.Software }
                    : new[] { X11RenderingMode.Software },
            })
            .LogToTrace();
    }
}
