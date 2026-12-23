# FLiNG Launcher

Independent desktop workbench and headless CLI for Linux, SteamOS, and Windows for finding, verifying, and running FLiNG standalone trainers alongside offline single-player games. Not affiliated with FLiNG or LaLa.

## Screenshots

![FLiNG Launcher workbench — dark theme](docs/screenshots/workbench-dark.png)

![FLiNG Launcher workbench — light theme](docs/screenshots/workbench-light.png)

## Features

- **Mixed library discovery:** installed Steam games (`libraryfolders.vdf` + `appmanifest_*.acf`), Faugus Launcher entries on Linux (`games.json`), and manually registered local `.exe` games with file/folder pickers and installed Proton discovery on Linux.
- **4-step guided flow:** `1. Trainer` → `2. Prefix / Runtimes` → `3. Game` → `4. Run trainer` with clickable step switching, automatic next-step selection, and live running-game detection.
- **Verified FLiNG downloads:** searches `flingtrainer.com`'s public A–Z catalogue and file-list endpoint with strict origin, redirect, size, ZIP-entry (no encryption/traversal/symlinks, single `.exe`), PE-header, and SHA-256 verification before atomic caching.
- **Linux Wine/Proton prefix safety:** reads `system.reg` for .NET 4.8 (`Release >= 528040`) and VC++ 2022 (`Minor >= 30`, x64 + x86), backs up existing prefixes (`pre-setup-*` via `cp -a --reflink=auto`), installs only missing verbs (`vcrun2022`, `dotnet48`) via `protontricks` (Steam) or `umu-run winetricks` (local/Faugus), restores the effective Windows version, and verifies after wineserver exit.
- **Native Windows support:** discovers Steam via registry/Program Files, detects running games via Win32 process paths, verifies Windows `.NET 4.8` and `VC++ 2022` registry keys, and launches trainers directly with clear guidance for Windows Defender / UAC.
- **Standalone headless CLI & SteamOS Decky plugin:** zero-GUI single-file NativeAOT CLI (`fling-launcher-cli`) for scripting and Steam Deck Gaming Mode integration.
- **Dark & Light themes:** persisted theme toggle, keyboard navigation (`Ctrl+F`, `Enter`, `Esc`), and game hiding/restoring.

## Installation

All prebuilt binaries are NativeAOT — **no .NET Runtime is required**. Download the archive for your platform from [GitHub Releases](https://github.com/theLastOfCats/fling-launcher/releases).

### Linux (Desktop GUI)

**Option A — AppImage (recommended, single file):**

```bash
chmod +x FlingLauncher-*-x86_64.AppImage
./FlingLauncher-*-x86_64.AppImage
```

> Tip: move the AppImage to `~/Applications/` or integrate it with [AppManager](https://github.com/kem-a/AppManager) or Gear Lever if you want a desktop menu icon.

**Option B — Portable tarball (`.tar.gz`):**

```bash
tar -xzf fling-launcher-*-linux-x64.tar.gz
cd fling-launcher-*-linux-x64
./FlingLauncher
```

Keep `libSkiaSharp.so` and `libHarfBuzzSharp.so` in the same folder as `FlingLauncher`.

**Linux runtime tools (for Step 2 — Prefix setup):**
- Steam prefixes: install `protontricks` (distro package or Flatpak), `winetricks`, and `cabextract`.
- Local / Faugus prefixes: install `umu-run` (`umu-launcher`) and `winetricks`.
- Display server: X11 or XWayland. If launching from `tmux` or a subshell fails with `Authorization required` / `XOpenDisplay failed`, pass your active `XAUTHORITY`:
  ```bash
  XAUTHORITY=$(ls -t "$XDG_RUNTIME_DIR"/*auth* 2>/dev/null | head -n1) ./FlingLauncher-*-x86_64.AppImage
  ```

### Linux (Standalone CLI — no GUI / no X11)

Single self-contained binary with zero GUI or `.so` dependencies:

```bash
tar -xzf fling-launcher-cli-*-linux-x64.tar.gz
install -Dm755 fling-launcher-cli-*-linux-x64/fling-launcher-cli ~/.local/bin/fling-launcher-cli
fling-launcher-cli --help
```

Make sure `~/.local/bin` is in your `PATH`.

### Windows (x64)

**Desktop GUI:**
1. Download `fling-launcher-<version>-win-x64.zip` from [GitHub Releases](https://github.com/theLastOfCats/fling-launcher/releases).
2. Extract the archive to any folder (keep the `.dll` files next to `FlingLauncher.exe`).
3. Run `FlingLauncher.exe`.

**Standalone CLI (no GUI / zero DLLs):**
1. Download `fling-launcher-cli-<version>-win-x64.zip`.
2. Extract `fling-launcher-cli.exe` into any folder on your `PATH` (for example `%LOCALAPPDATA%\Programs\fling-launcher-cli\`).
3. Run `fling-launcher-cli --help` in PowerShell or Command Prompt.

> Note: unsigned release binaries may trigger Windows SmartScreen (**More info → Run anyway**). If Windows Defender flags a downloaded trainer, review it in Windows Security; some trainers also require Administrator privileges if the game runs elevated.

### SteamOS / Steam Deck (Decky Loader)

1. Download `fling-launcher-decky-<version>.zip` from [GitHub Releases](https://github.com/theLastOfCats/fling-launcher/releases). It bundles the Quick Access Menu frontend, `main.py`, and the standalone headless `fling-launcher-cli` binary.
2. Open **Decky Loader → Settings → Developer → Install Plugin from ZIP** and select the downloaded archive (or extract its `FLiNG-Launcher/` folder into `~/homebrew/plugins/`).
3. If a game's Proton prefix is missing `.NET 4.8` or `VC++ 2022`, run `FlingLauncher-*-x86_64.AppImage` once in **Desktop Mode** (with Steam closed) to prepare the prefix.

See [`decky-plugin/README.md`](decky-plugin/README.md) for Decky plugin details and building the plugin from source.

### Verify Downloads (SHA-256)

Every release includes `SHA256SUMS.txt`:

```bash
# Linux
sha256sum -c --ignore-missing SHA256SUMS.txt
```

```powershell
# Windows (PowerShell)
Get-FileHash .\fling-launcher-*-win-x64.zip -Algorithm SHA256
```

## CLI Usage

Both `fling-launcher-cli` and `FlingLauncher --cli` emit machine-readable JSON on stdout:

```bash
fling-launcher-cli version
fling-launcher-cli games
fling-launcher-cli status --appid 1332010
fling-launcher-cli search --query "Stray"
fling-launcher-cli releases --slug stray-trainer
fling-launcher-cli download --appid 1332010 --url <fling-zip-url> --page <fling-page-url> --label "<name>"
fling-launcher-cli run --appid 1332010 --confirm
fling-launcher-cli delete --appid 1332010 --dir <trainer-dir>
```

## Building from Source

Requires [.NET 10 SDK](https://dotnet.microsoft.com/) (and `clang` + `zlib1g-dev` on Linux, or Visual Studio C++ Build Tools on Windows, for NativeAOT publishing):

```bash
# Run offline unit and headless UI tests
dotnet test

# Run the desktop app
dotnet run --project FlingLauncher

# Run the standalone CLI
dotnet run --project FlingLauncher.Cli -- games

# Publish NativeAOT desktop GUI (linux-x64 or win-x64)
dotnet publish FlingLauncher/FlingLauncher.csproj -c Release -r linux-x64

# Publish NativeAOT standalone CLI (single binary, zero GUI/.so/.dll dependencies)
dotnet publish FlingLauncher.Cli/FlingLauncher.Cli.csproj -c Release -r linux-x64
```

## Translations (i18n)

UI strings for both the desktop app and the SteamOS Decky plugin live in shared flat JSON files under [`locales/`](locales/) (`locales/en.json` is the source language, `locales/ru.json` is Russian). JSON files are embedded into `FlingLauncher.Core` at compile time (100% NativeAOT, zero satellite DLLs) and imported directly by `decky-plugin`.

To add or update a translation:
- **Via GitHub PR:** copy `locales/en.json` to `locales/<code>.json` (e.g. `locales/de.json` or `locales/zh-cn.json`), translate the values while preserving `{placeholder}` tokens, and run `dotnet test` (the test suite verifies key parity and placeholder integrity across all locales).
- **Via Hosted Weblate / Crowdin:** point the project at `locales/*.json` with base file `locales/en.json` (JSON format).

## File Locations

- **Linux (XDG):**
  - Library & theme config: `$XDG_CONFIG_HOME/fling-launcher/{library.json,theme}`
  - Cached trainers & app-owned prefixes: `$XDG_DATA_HOME/fling-launcher/{trainers,prefixes}`
  - Advisory prefix locks: `$XDG_STATE_HOME/fling-launcher/`
  - Prefix backups: `<compatdata>/.fling-launcher-backups/` (Steam) or `<prefix-parent>/.fling-launcher-backups/` (external local / Faugus)
- **Windows:**
  - Config & theme: `%APPDATA%\fling-launcher\`
  - Cached trainers: `%LOCALAPPDATA%\fling-launcher\trainers\`

## Scope

Offline single-player games only. FLiNG Launcher never modifies or bypasses anti-cheat or DRM, never runs trainers automatically on download, and reminds users that Proton is not a security sandbox before every trainer launch.

## License

[MIT](LICENSE)
