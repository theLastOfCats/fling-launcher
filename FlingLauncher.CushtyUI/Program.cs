using FlingLauncher.CushtyUI;
using FlingLauncher.Cli;
using FlingLauncher.Services;

if (args.Length > 0 && args[0] == "--cli")
    return CliRunner.Run(args[1..]);

// Demo/headless seeding for screenshot verification, mirroring the AwAUI experiment flags
// (--demo/--step/--modal/--theme/--lang) as environment variables, because CushtyUI owns its
// --headless mode: drive it with e.g.
//   FLING_CUSHTY_DEMO=1 dotnet run -- --headless -c "size 1160 740; check; shot /tmp/shot.png"
if (Environment.GetEnvironmentVariable("FLING_CUSHTY_LANG") is { Length: > 0 } lang)
    Localization.Current.SetLanguage(lang, save: false);

bool demo = Environment.GetEnvironmentVariable("FLING_CUSHTY_DEMO") == "1";
int step = int.TryParse(Environment.GetEnvironmentVariable("FLING_CUSHTY_STEP"), out var s)
    ? Math.Clamp(s, 0, 3) : 0;
string? modal = Environment.GetEnvironmentVariable("FLING_CUSHTY_MODAL");
var app = new FlingApp(
    initialDark: Environment.GetEnvironmentVariable("FLING_CUSHTY_THEME") switch
    {
        "light" => false,
        "dark" => true,
        _ => UiTheme.Load() != "light",
    },
    seedDemo: demo,
    initialStep: (FlowStep)step,
    initialModal: modal);

return DesktopHost.Run(app, new WindowOptions
{
    Title = Localization.T("app.name"),
    Width = 1160,
    Height = 740,
    MinWidth = 920,
    MinHeight = 580,
});
