# FlingLauncher.CushtyUI (experiment)

Third UI front-end experiment for FLiNG Launcher, next to Avalonia (shipping, `FlingLauncher/` on
`master`), AwAUI (`experiment/awaui`) and the Rust/GPUI rewrite (`experiment/gpui-rewrite`).
Branch: `experiment/cushtyui`, based on `master`.

[CushtyUI](https://github.com/Geevo/CushtyUI) 0.2.0 (NuGet `CushtyUI`, net10.0) is a GPU-drawn,
NativeAOT-first C# UI framework: code-only `Render()`, `[Command]` methods, no XAML/bindings.
This project is a shell over the shared `FlingLauncher.Core` — the same seam as Avalonia and AwAUI:
discovery, catalogue, download verification, prefix preparation and the trainer-launch safety gates
all stay in Core; `FlingApp.cs` owns state/commands and `FlingApp.Render.cs` describes the window.

## Build and run

```bash
dotnet build FlingLauncher.CushtyUI/FlingLauncher.CushtyUI.csproj
dotnet run --project FlingLauncher.CushtyUI        # live window
dotnet publish FlingLauncher.CushtyUI -r linux-x64 # NativeAOT single file
dotnet run --project FlingLauncher.CushtyUI -- --cli games   # Core CLI passthrough
```

## Headless verification

CushtyUI owns `--headless`; demo seeding uses environment variables (the AwAUI `--demo/--step/--modal`
flags as env vars, because the host parses its own arguments):

```bash
FLING_CUSHTY_DEMO=1 dotnet run --project FlingLauncher.CushtyUI -- \
  --headless -c "size 1160 740; theme dark; check; shot /tmp/cushty-dark.png"
FLING_CUSHTY_DEMO=1 FLING_CUSHTY_STEP=3 dotnet run -- ... --headless -c "theme light; lang ru; shot /tmp/cushty-ru.png"
FLING_CUSHTY_DEMO=1 FLING_CUSHTY_MODAL=addgame dotnet run -- ... --headless -c "shot /tmp/cushty-addgame.png"
```

`FLING_CUSHTY_THEME=light|dark`, `FLING_CUSHTY_LANG=<code>` seed the initial theme/language.
In headless scripts, `theme`/`lang` commands also work live (`lang` mirrors into Core localization).

## Known divergences from the Avalonia/AwAUI shells

- Stock CushtyUI light/dark themes (no Avalonia palette port yet); icons are stock CushtyUI/text,
  not the Avalonia SVG set. Theme toggle is a text glyph button with tooltip.
- Enter in the search field does not submit (CushtyUI fields have no submit event); use the Search
  button, Step-4 primary action, or Ctrl+F to focus search, Esc to clear.
- Confirm dialogs are CushtyUI's native modal `Confirm`/`Dialog` instead of separate windows;
  flows split at the confirmation point (state + action) instead of awaiting a dialog result.
- Live running detection uses CushtyUI `At(Now+3)` timer requests instead of a dispatcher timer;
  probe re-entry after a selection change follows the Avalonia behavior.
- Headless `theme`/`lang` script commands: `theme` is refused because the app keeps its own saved
  theme (CushtyUI only switches themes for `Theme.System` apps); seed the theme with
  `FLING_CUSHTY_THEME` instead. `lang` works and mirrors into Core localization.
- Verified live on this workstation (2026-12-28): headless shots on RX 9070 XT (RADV Vulkan),
  a live KWin/Wayland window, NativeAOT `linux-x64` publish (14.8 MB single file, `--cli` and
  headless smoke pass), and zero `check` problems at 1160x740 in EN/RU, dark/light, all steps
  and both dialogs. Upstream lists AMD GPUs as not yet tested on Linux, so re-verify the live
  GPU path after CushtyUI upgrades.
