# FLiNG Launcher — Decky Loader Plugin (SteamOS)

Thin Quick Access Menu (`…`) plugin for Steam Deck Gaming Mode. All discovery, FLiNG download verification (ZIP/PE/SHA-256), prefix runtime checks, and Proton session targeting are delegated to the `FlingLauncher` NativeAOT binary via `--cli`.

## How it works

1. `main.py` runs as the Steam Deck user (`flags: []`) and executes `FlingLauncher --cli <cmd> ...` with strict `argv` lists (no shell).
2. `src/index.tsx` detects the currently running Steam game (`Router.MainRunningApp`), shows prefix readiness and cached trainers, lets you search/download FLiNG standalone ZIPs, and launches a verified trainer inside the live game session after explicit confirmation.
3. Because Steam must be closed to run `protontricks`, missing prefix runtimes (`.NET 4.8` / `VC++ 2022`) are reported clearly and should be prepared once in Desktop Mode with `FlingLauncher.AppImage`.

## Build & Install

```bash
# 1. Build the Decky frontend bundle
cd decky-plugin
pnpm install
pnpm run build

# 2. Bundle the Linux x86_64 NativeAOT binary (from GitHub Releases or dotnet publish)
mkdir -p bin
cp ../FlingLauncher/bin/Release/net10.0/linux-x64/publish/FlingLauncher bin/
cp ../FlingLauncher/bin/Release/net10.0/linux-x64/publish/lib*.so bin/
chmod +x bin/FlingLauncher

# 3. Install into Decky plugins directory on Steam Deck
mkdir -p ~/homebrew/plugins/FLiNG-Launcher
cp -r plugin.json package.json main.py dist bin ~/homebrew/plugins/FLiNG-Launcher/
```

Alternatively, place the `FlingLauncher` binary at `~/Applications/FlingLauncher` (or anywhere on `PATH`) and `main.py` will find it automatically.
