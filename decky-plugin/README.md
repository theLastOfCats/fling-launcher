# FLiNG Launcher — Decky Loader Plugin (SteamOS)

Thin Quick Access Menu (`…`) plugin for Steam Deck Gaming Mode. All discovery, FLiNG download verification (ZIP/PE/SHA-256), prefix runtime checks, and Proton session targeting are delegated to the standalone headless `fling-launcher-cli` NativeAOT binary (zero GUI/Skia/`.so` dependencies).

## Quick Install (Prebuilt ZIP)

1. Download `fling-launcher-decky-<version>.zip` from [GitHub Releases](https://github.com/theLastOfCats/fling-launcher/releases).
2. On Steam Deck, open **Decky Loader → Settings → Developer → Install Plugin from ZIP** and select the downloaded archive (or extract its `FLiNG-Launcher/` folder into `~/homebrew/plugins/`).

## How it works

1. `main.py` runs as the Steam Deck user (`flags: []`) and executes `bin/fling-launcher-cli --cli <cmd> ...` with strict `argv` lists (no shell).
2. `src/index.tsx` detects the currently running Steam game (`Router.MainRunningApp`), shows prefix readiness and cached trainers, lets you search/download FLiNG standalone ZIPs, and launches a verified trainer inside the live game session after explicit confirmation.
3. Because Steam must be closed to run `protontricks`, missing prefix runtimes (`.NET 4.8` / `VC++ 2022`) are reported clearly and should be prepared once in Desktop Mode with `FlingLauncher.AppImage`.

## Build from source

```bash
# 1. Build the Decky frontend bundle
cd decky-plugin
npm ci
npm run typecheck
npm run build

# 2. Publish the standalone headless Linux x86_64 NativeAOT CLI
cd ..
dotnet publish FlingLauncher.Cli/FlingLauncher.Cli.csproj -c Release -r linux-x64

# 3. Bundle into ~/homebrew/plugins/FLiNG-Launcher
mkdir -p ~/homebrew/plugins/FLiNG-Launcher/bin
cp decky-plugin/plugin.json decky-plugin/package.json decky-plugin/main.py LICENSE ~/homebrew/plugins/FLiNG-Launcher/
cp -r decky-plugin/dist ~/homebrew/plugins/FLiNG-Launcher/
cp FlingLauncher.Cli/bin/Release/net10.0/linux-x64/publish/fling-launcher-cli ~/homebrew/plugins/FLiNG-Launcher/bin/
chmod +x ~/homebrew/plugins/FLiNG-Launcher/bin/fling-launcher-cli
```

Alternatively, place `fling-launcher-cli` (or `FlingLauncher`) at `~/Applications/` or anywhere on `PATH` and `main.py` will find it automatically.
