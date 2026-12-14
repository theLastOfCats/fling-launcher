# Product

<!-- impeccable:product-schema 1 -->

## Platform

adaptive

## Users

- **Primary: a single local Linux desktop player with a mixed library.** They run Steam games through Proton, games imported into Faugus or added manually, and offline single-player sessions in Wine/Proton prefixes. They want to find and launch a FLiNG standalone trainer for a selected game without switching to Windows, using LaLa, or relying on an online trainer service.

## Product Purpose

FlingLauncher is an independent trainer workbench for Linux: it discovers installed Steam games, imported Faugus entries and manually registered local games, finds and downloads public FLiNG standalone trainer ZIPs, verifies the trainer and checks or prepares the game's Wine/Proton prefix (.NET 4.8 and VC++ 2022), then joins the trainer to the game's live Wine session. Success means a user can go from selecting a game to running a verified trainer alongside an offline single-player session, with every gate and failure state reported honestly.

## Positioning

Local, transparent, account-free: the catalogue and downloads come directly from flingtrainer.com's public pages and file-list endpoint, and the launcher never bypasses anti-cheat or DRM, never claims a spawn alone proves the game was detected, and never silently changes a game prefix. It is a standalone replacement for LaLa, not a fork.

## Operating Context

- One native Avalonia window on a Linux desktop; the user selects a game from the library (Steam, Faugus, or a manually added local entry) and follows a 4-step interactive flow (`1. Trainer` → `2. Prefix` → `3. Game` → `4. Run trainer`) with live running-game detection, or clicks any step directly.
- Steam games use the game's standard compatdata prefix and the active Proton runner (`proton runinprefix`); local and Faugus entries use a named prefix profile and UMU/Proton (`umu-run` with `PROTON_VERB=runinprefix` / `waitforexitandrun`).
- Files live under XDG paths: `$XDG_CONFIG_HOME/fling-launcher/library.json`, `$XDG_DATA_HOME/fling-launcher/{prefixes,trainers}`, `$XDG_STATE_HOME/fling-launcher` (locks). Missing library means an empty library; malformed JSON is surfaced and left untouched.
- Trainer use works offline after download; network access is needed only for FLiNG catalogue search and archive download.

## Capabilities and Constraints

Hard constraints future work must preserve:

1. **Correct session identity.** A trainer joins only the same-user wineserver whose canonical prefix device/inode, runner executable identity, and client-process game EXE mapping match (Steam also requires exact AppID and the wineserver socket the host sees). Never guess from server presence alone; ambiguous or vanished targets are rejected.
2. **Safe downloads only.** Accept exact-origin `https://flingtrainer.com` URLs, one `/trainer/<slug>/` page, and queryless `/wp-content/uploads/YYYY/MM/<filename>.zip` archives; caps HTML 4 MiB, file-list 256 KiB, payload 64 MiB, 30 s timeout, 5 redirects. ZIP gate: ≤128 entries, no encryption, no traversal/rooted/backslash names, no symlinks/specials, exactly one `.exe`; validate PE signature/executable image/x86-x64. Publish `trainer.exe` + `release.json` atomically after SHA-256 verification. Never run on download or setup.
3. **Prefix safety.** Running a trainer requires ready runtime keys (.NET 4.8 Release ≥ 528040 and VC++ 2022 Minor ≥ 30 x64+x86), the cached trainer bound to that GameId with matching SHA-256, and a live matching target rechecked at dispatch under an advisory prefix lock. Steam setup uses native `protontricks` (or the installed Flatpak export of the same tool), requires Steam closed and no active wineserver, creates a `pre-setup-*` backup of `pfx`, installs only missing verbs in order (`vcrun2022`, `dotnet48`), restores the effective Windows version around installs, and waits for wineserver exit before verifying. App-owned local prefixes are initialized and prepared with UMU; existing external local and Faugus prefixes are also backed up (`pre-setup-*`) before installing missing verbs via UMU winetricks.
4. **Never execute untrusted config.** Faugus `games.json` is read for gameid/title/path/prefix/runner/disable_umu only; Faugus launch delegates to `faugus-launcher --game <validated id>`. No shell strings, no arbitrary hooks. Launch commands use `ProcessStartInfo.ArgumentList` and never `Arguments`.
5. **Explicit consent and honesty.** Show exact game, trainer path, source URL, prefix and the note that Proton is not a security sandbox before running a trainer; show exact target, missing verbs and backup parent before preparing a prefix. Status distinguishes process started from game detected and never claims success from a spawn alone. Do not stop the game or blanket-kill on app close.
6. **Offline single-player only.** Never change anti-cheat or DRM; do not substitute online games for live smoke.
7. **Platform.** Linux x86_64 only via Avalonia/net10.0 and X11. UMU manages its own runtime; never auto-download/select a Proton build or use system Wine for Steam preparation. No new global tool installs required by the app.

Other facts:

- Steam library roots come from `$STEAM_DIR` or `$XDG_DATA_HOME/Steam`/`~/.steam/steam` plus numeric `libraryfolders.vdf` paths; only installed apps with a valid `appmanifest_<appid>.acf` and an existing `steamapps/common/<installdir>` are shown; Proton/runtime/redistributable tooling entries are omitted.
- Steam preparation resolves `config_info` line 2 (`…/{files,dist}/share/fonts/`) to the concrete Proton root and matches it and the canonical `compatdata/<appid>/pfx` against protontricks before changing anything.
- Platform note: the codebase is a native Linux desktop Avalonia app; `adaptive` is the closest value allowed by the impeccable PRODUCT.md schema for a native product adapting per-OS conventions, and Linux-only is the current product scope.

## Brand Commitments

- Name: **FLiNG Launcher** (`fling-launcher`); independent tool, not affiliated with FLiNG or LaLa.
- Voice: plain, factual, sentence case; errors name the problem and the recovery step; no marketing claims.

## Evidence on Hand

- Automated tests: `dotnet test` — 195 passing (resolver/prefix/download/catalogue/dialog/UI model tests and headless Avalonia UI tests), zero compiler/analyzer warnings.
- Live verified on this workstation: FLiNG A–Z catalogue (771 entries), Stray file-list download (2 releases) and cached `steam-1332010` trainer; live Steam Stray attach (AppID 1332010) with resolver gate rework and `sample-probe.exe` exit 0; real FLiNG Stray trainer stayed alive 12 s while the game remained running; local UMU scratch-prefix named-event probe.
- No user counts, testimonials, logos, or performance benchmarks exist. Do not fabricate them.

## Product Principles

1. **Truth over optimism.** Show what is verified (prefix identity, SHA-256, runtime keys, live target) and what is not.
2. **Explicit consent before effects.** Prefix changes and trainer launches require a confirmation showing exact targets.
3. **Protected prefixes.** Never mutate a prefix without a backup; never touch an occupied prefix.
4. **Safe-by-construction downloads.** Strict URL/ZIP/PE gates and atomic publication, no arbitrary extraction.
5. **Offline single-player only.** Online games, anti-cheat and DRM stay outside scope.
