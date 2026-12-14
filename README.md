# FLiNG Launcher

Independent desktop workbench for Linux and Windows for finding, verifying, and running FLiNG standalone trainers alongside offline single-player games. Not affiliated with FLiNG or LaLa.

## Features

- **Mixed library discovery:** installed Steam games (`libraryfolders.vdf` + `appmanifest_*.acf`), Faugus Launcher entries on Linux (`games.json`), and manually registered local `.exe` games with file/folder pickers and installed Proton discovery on Linux.
- **4-step guided flow:** `1. Trainer` → `2. Prefix / Runtimes` → `3. Game` → `4. Run trainer` with clickable step switching, automatic next-step selection, and live running-game detection.
- **Verified FLiNG downloads:** searches `flingtrainer.com`'s public A–Z catalogue and file-list endpoint with strict origin, redirect, size, ZIP-entry (no encryption/traversal/symlinks, single `.exe`), PE-header, and SHA-256 verification before atomic caching.
- **Linux Wine/Proton prefix safety:** reads `system.reg` for .NET 4.8 (`Release >= 528040`) and VC++ 2022 (`Minor >= 30`, x64 + x86), backs up existing prefixes (`pre-setup-*` via `cp -a --reflink=auto`), installs only missing verbs (`vcrun2022`, `dotnet48`) via `protontricks` (Steam) or `umu-run winetricks` (local/Faugus), restores the effective Windows version, and verifies after wineserver exit.
- **Native Windows support:** discovers Steam via registry/Program Files, detects running games via Win32 process paths, verifies Windows `.NET 4.8` and `VC++ 2022` registry keys, and launches trainers directly with clear guidance for Windows Defender / UAC.
- **Dark & Light themes:** persisted theme toggle, keyboard navigation (`Ctrl+F`, `Enter`, `Esc`), and game hiding/restoring.

## Requirements

- **Linux x86_64:** X11 (or XWayland on Wayland); `protontricks` (distro or Flatpak) + `winetricks` + `cabextract` for Steam prefix setup; `umu-run` + `winetricks` for local/Faugus prefixes
- **Windows x64:** Windows 10/11 x64 (no .NET Runtime required for NativeAOT release builds)
- **Building from source:** [.NET 10 SDK](https://dotnet.microsoft.com/)

## Build, Run, and Test

```bash
# Run tests (offline, headless Avalonia — 204 tests)
dotnet test

# Run the desktop app
dotnet run --project FlingLauncher

# Standalone headless JSON CLI (no GUI/X11/Skia dependencies)
dotnet run --project FlingLauncher.Cli -- version
dotnet run --project FlingLauncher.Cli -- games
dotnet run --project FlingLauncher.Cli -- status --appid 1332010
dotnet run --project FlingLauncher.Cli -- search --query "Stray"
dotnet run --project FlingLauncher.Cli -- releases --slug stray-trainer
dotnet run --project FlingLauncher.Cli -- run --appid 1332010 --confirm

# Release build
dotnet build -c Release

# NativeAOT Linux x86_64 desktop GUI (outputs to FlingLauncher/bin/Release/net10.0/linux-x64/publish/)
dotnet publish FlingLauncher/FlingLauncher.csproj -c Release -r linux-x64

# NativeAOT Linux x86_64 standalone CLI — true single-file binary with zero .so dependencies
dotnet publish FlingLauncher.Cli/FlingLauncher.Cli.csproj -c Release -r linux-x64
```

### SteamOS / Steam Deck (Decky Loader)

A thin Quick Access Menu plugin lives in [`decky-plugin/`](decky-plugin/README.md). Prebuilt release archives (`fling-launcher-decky-<version>.zip`) bundle the frontend, `main.py`, and the standalone GUI-less `fling-launcher-cli` NativeAOT binary and can be installed directly via Decky Loader's **Install Plugin from ZIP** option.

### Wayland / XWayland note

Avalonia Desktop on Linux connects via X11/XWayland. If launching from a subshell or `tmux` fails with `Authorization required` / `XOpenDisplay failed`, pass the active `XAUTHORITY` from `$XDG_RUNTIME_DIR`:

```bash
XAUTHORITY=$(ls -t "$XDG_RUNTIME_DIR"/*auth* 2>/dev/null | head -n1) dotnet run --project FlingLauncher
```

## File Locations (XDG)

- Library & theme config: `$XDG_CONFIG_HOME/fling-launcher/{library.json,theme}`
- Cached trainers & app-owned prefixes: `$XDG_DATA_HOME/fling-launcher/{trainers,prefixes}`
- Advisory prefix locks: `$XDG_STATE_HOME/fling-launcher/`
- Prefix backups: `<compatdata>/.fling-launcher-backups/` (Steam) or `<prefix-parent>/.fling-launcher-backups/` (external local / Faugus)

## Scope

Offline single-player games only. FLiNG Launcher never modifies or bypasses anti-cheat or DRM, never runs trainers automatically on download, and reminds users that Proton is not a security sandbox before every trainer launch.

## Release Artifacts

Prebuilt NativeAOT releases are published on [GitHub Releases](https://github.com/theLastOfCats/fling-launcher/releases):
- `FlingLauncher-<version>-x86_64.AppImage` — single-file Linux x86_64 GUI executable (`chmod +x` and run; no .NET Runtime required)
- `fling-launcher-<version>-linux-x64.tar.gz` — portable Linux x86_64 GUI NativeAOT archive
- `fling-launcher-cli-<version>-linux-x64.tar.gz` — standalone headless Linux x86_64 CLI (`fling-launcher-cli`, single binary with zero GUI/`.so` dependencies)
- `fling-launcher-<version>-win-x64.zip` — portable Windows x64 GUI NativeAOT archive (`FlingLauncher.exe`)
- `fling-launcher-cli-<version>-win-x64.zip` — standalone headless Windows x64 CLI (`fling-launcher-cli.exe`, single binary with zero GUI/`.dll` dependencies)
- `fling-launcher-decky-<version>.zip` — ready-to-install SteamOS Decky Loader plugin package (bundles `fling-launcher-cli`)
- `SHA256SUMS.txt` — SHA-256 checksums for all artifacts

## License

[MIT](LICENSE)

