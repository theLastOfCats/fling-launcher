using AwAUI;
using AwAUI.Desktop;
using AwAUI.Desktop.Linux;
using AwAUI.Desktop.Windows;
using AwAUI.Headless;
using AwAUI.Imaging;
using AwAUI.Platform;
using AwAUI.Render;
using AwAUI.Text;
using AwAUI.Themes.Fluent;
using AwAUI.UI;
using FlingLauncher.AwAUI;
using FlingLauncher.Cli;
using FlingLauncher.Services;

if (args.Length > 0 && args[0] == "--cli")
    return CliRunner.Run(args[1..]);

if (Array.IndexOf(args, "--screenshot") is var ssIdx and >= 0 && ssIdx + 1 < args.Length)
    return RenderHeadlessScreenshot(args, args[ssIdx + 1]);

if (OperatingSystem.IsLinux())
    LinuxDesktopBackend.Register();
else if (OperatingSystem.IsWindows())
    WindowsDesktopBackend.Register();

bool preferGpu = Array.IndexOf(args, "--software") < 0;

return AwAppBuilder.Create()
    .UsePlatformDetect()
    .UseGpuRenderer(preferGpu)
    .UseDefaultTextEngine()
    .ConfigureHost((host, ctx) =>
    {
        host.UseFluentTheme();
        // Work around AwAUI.Wayland 0.2.19 deadlock on KWin/Wayland:
        // UIHost renders frame 1 before xdg_surface.configure arrives; then OnXdgSurfaceConfigure
        // arms wl_surface.frame() + commit() with no attached buffer. KWin never fires frame callbacks
        // for an unmapped surface. Kicking a post-configure frame attaches the first buffer so KWin
        // maps the window and unblocks wl_surface.frame callbacks.
        if (OperatingSystem.IsLinux() && ctx.Platform.GetType().Name.Contains("Wayland", StringComparison.Ordinal))
        {
            _ = Task.Run(async () =>
            {
                foreach (var delayMs in new[] { 60, 180, 450 })
                {
                    await Task.Delay(delayMs).ConfigureAwait(false);
                    if (host.LastFrame.Frame >= 3) return;
                    host.Dispatcher?.Post(() =>
                    {
                        if (host.LastFrame.Frame >= 3) return;
                        var sz = host.Window.ClientSize;
                        host.Window.Invalidate(new Rect(0, 0, Math.Max(1, sz.Width), Math.Max(1, sz.Height)));
                        ((IWindowEvents)host).OnFrame(TimeSpan.FromMilliseconds(16));
                    });
                }
            });
        }
    })
    .Run<FlingAwApplication>(args);

static int RenderHeadlessScreenshot(string[] args, string outputPath)
{
    string lang = Option(args, "--lang") ?? "en";
    bool dark = !string.Equals(Option(args, "--theme"), "light", StringComparison.OrdinalIgnoreCase);
    bool seedDemo = Array.IndexOf(args, "--demo") >= 0;
    int stepNum = int.TryParse(Option(args, "--step"), out var s) ? Math.Clamp(s, 0, 3) : 0;
    string? modal = Option(args, "--modal");

    Localization.Current.SetLanguage(lang, save: false);

    var platform = new HeadlessPlatform { DefaultScale = 1.0 };
    var window = (HeadlessWindow)platform.CreateWindow(new WindowOptions
    {
        Title = Localization.T("app.name"),
        Size = new Size(1160, 740),
    });
    using var renderer = new SoftwareRenderBackend();
    var clock = new ManualUIClock();
    int errors = 0;

    var app = new FlingAwApplication(dark, seedDemo, (FlowStep)stepNum, modal);
    var lifetime = new SingleViewApplicationLifetime(window, platform, renderer, CreateTextEngine())
    {
        HostConfiguring = host =>
        {
            host.Root.Clock = clock;
            host.Root.Diagnostic += d =>
            {
                Console.Error.WriteLine($"[AwAUI {d.Severity}] {d}");
                if (d.Severity == DiagnosticSeverity.Error) errors++;
            };
            host.UseFluentTheme();
            FluentTheme.SetVariant(host.Root, dark ? FluentThemeVariant.Dark : FluentThemeVariant.Light);
        },
    };

    using var session = lifetime.Attach(app, args);
    for (int i = 0; i < 16; i++)
    {
        clock.Advance(platform.FrameInterval);
        platform.RunFrame();
    }

    var fb = window.Framebuffer ?? throw new InvalidOperationException("No framebuffer rendered.");
    var full = Path.GetFullPath(outputPath);
    Directory.CreateDirectory(Path.GetDirectoryName(full)!);
    PngCodec.Save(fb, full);
    Console.WriteLine($"Rendered {full} ({fb.Width}x{fb.Height}, lang={lang}, dark={dark}, step={stepNum}, modal={modal ?? "none"}, errors={errors})");
    return errors == 0 ? 0 : 1;
}

static TextEngine CreateTextEngine()
{
    var fonts = new FontCollection { SystemFonts = SystemFonts.Default };
    foreach (var candidate in new[]
    {
        "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf",
        "/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf",
        "/usr/share/fonts/truetype/dejavu/DejaVuSansMono.ttf",
        "/usr/share/fonts/truetype/noto/NotoSans-Regular.ttf",
        "/usr/share/fonts/truetype/liberation/LiberationSans-Regular.ttf",
    })
    {
        if (File.Exists(candidate))
            fonts.RegisterFile(candidate);
    }
    return new DefaultTextEngine(fonts);
}

static string? Option(string[] args, string flag)
{
    var idx = Array.IndexOf(args, flag);
    return idx >= 0 && idx + 1 < args.Length ? args[idx + 1] : null;
}

namespace FlingLauncher.AwAUI
{
    public sealed class FlingAwApplication : Application
    {
        readonly bool _initialDark;
        readonly bool _seedDemo;
        readonly FlowStep _initialStep;
        readonly string? _initialModal;

        public FlingAwApplication()
            : this(UiTheme.Load() != "light", seedDemo: false, initialStep: FlowStep.Trainer, initialModal: null)
        {
        }

        public FlingAwApplication(bool initialDark, bool seedDemo, FlowStep initialStep, string? initialModal = null)
        {
            _initialDark = initialDark;
            _seedDemo = seedDemo;
            _initialStep = initialStep;
            _initialModal = initialModal;
        }

        public override void OnFrameworkInitializationCompleted()
        {
            var view = new App(_initialDark, _seedDemo, _initialStep, _initialModal);
            switch (Lifetime)
            {
                case DesktopApplicationLifetime desktop:
                    desktop.MainWindow = new Window(new WindowOptions
                    {
                        Title = Localization.T("app.name"),
                        Size = new Size(1160, 740),
                        MinWidth = 920,
                        MinHeight = 580,
                        StartupLocation = WindowStartupLocation.CenterScreen,
                    })
                    {
                        Content = view,
                    };
                    break;
                case SingleViewApplicationLifetime singleView:
                    singleView.MainView = view;
                    break;
            }
        }
    }
}
