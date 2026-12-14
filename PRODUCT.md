# Product

<!-- impeccable:product-schema 1 -->

## Platform

native desktop — Linux x86_64, Avalonia on net10.0 (X11; headless tests use Avalonia.Headless). The launcher is one window; it does not wrap a webview, embed Flutter, or reuse LaLa code or its `api.aironheart.com` backend. Scope: the `FlingLauncher` desktop application, its local library, Steam/Faugus discovery, FLiNG catalogue and trainer download, and prefix setup/launch. The test project is out of scope.

## Users

- **Primary: a Linux desktop player with a mixed library.** They run Steam games through Proton, games imported into Faugus or added manually, and offline single-player sessions in a Wine/Proton prefix. They want a FLiNG standalone trainer for a game without switching to Windows, copying a LaLa binary, or running an online trainer service.

## Product Purpose

FlingLauncher is an independent trainer workbench for Linux: it shows Steam, Faugus and manually added local games, finds and downloads public FLiNG standalone trainer ZIPs, verifies the trainer and checks or prepares the game's Wine/Proton prefix (.NET 4.8 and VC++ 2022), then joins the trainer to the game's live Wine session. Success means the user can select a game, fetch a verified trainer, and launch it alongside an offline single-player session with clear feedback about every gate.

## Positioning

Local, transparent, no account: the catalogue and downloads come directly from flingtrainer.com's public pages and file-list endpoint; the launcher never bypasses anti-cheat or DRM and never claims spawn alone proves the game was detected. It is a deliberate standalone replacement, not a fork of LaLa.

## Operating Context

- One Avalonia window opened on a Linux desktop; work is done in a game rail (local games, Faugus entries, Steam entries) and a detail pane with an action strip, FLiNG search, Releases and Downloaded lists, and prefix details.
- Steam games use the game's standard compatdata prefix and the active Proton runner (`proton runinprefix`); local and Faugus entries use a named prefix profile and UMU/Proton (`umu-run` with `PROTON_VERB=runinprefix` / `waitforexitandrun`).
- Files live under XDG paths: `$XDG_CONFIG_HOME/fling-launcher/library.json`, `$XDG_DATA_HOME/fling-launcher/{prefixes,trainers}`, `$XDG_STATE_HOME/fling-launcher` (locks). Missing library means an empty library; malformed JSON is surfaced and left untouched.
- Offline trainer use after download; network is needed only for FLiNG catalogue search and download.

## Capabilities and Constraints

Hard constraints future work must preserve:

1. **Correct session identity.** A trainer joins only the same-user wineserver whose canonical prefix device/inode, runner executable identity, and client-process game EXE mapping match (Steam also requires exact AppID and the wineserver socket the host sees). Never guess from server presence alone; ambiguous or vanished targets are rejected.
2. **Safe downloads only.** Accept exact-origin `https://flingtrainer.com` URLs, one `/trainer/<slug>/` page, and queryless `/wp-content/uploads/YYYY/MM/<filename>.zip` archives; caps HTML 4 MiB, file-list 256 KiB, payload 64 MiB, 30 s timeout, 5 redirects. ZIP gate: ≤128 entries, no encryption, no traversal/rooted/backslash names, no symlinks/specials, exactly one `.exe`; validate PE signature/executable image/x86-x64. Publish `trainer.exe` + `release.json` atomically after SHA-256 verification. Never run on download or setup.
3. **Prefix safety.** Run trainer requires ready runtime keys (.NET 4.8 Release ≥ 528040 and VC++ 2022 Minor ≥ 30 x64+x86), the cached trainer bound to that GameId with a matching SHA-256, and a live matching target rechecked at dispatch. Steam setup uses native `protontricks` (or the installed Flatpak export of the same tool), requires Steam closed and no active wineserver, creates a `pre-setup-*` backup of `pfx`, installs only missing verbs in order (`vcrun2022`, `dotnet48`), restores the effective Windows version around installs, and waits for wineserver exit before verifying. Existing external local prefixes are read-only; app-owned local prefixes are initialized with UMU.
4. **Never execute untrusted config.** Faugus `games.json` is read for gameid/title/path/prefix/runner/disable_umu only; Faugus launch delegates to `faugus-launcher --game <validated id>`. No shell strings, no arbitrary hooks. Launch commands use `ProcessStartInfo.ArgumentList` and never `Arguments`.
5. **Explicit user consent and honesty.** Show exact game, trainer path, source URL, prefix and the note that Proton is not a security sandbox before running a trainer; show exact target, missing verbs and backup parent before preparing a prefix. Status distinguishes process started from game detected and never claims success from a spawn alone. Do not stop the game or blanket-kill on app close.
6. **Offline single-player only.** Never change anti-cheat or DRM; do not substitute online games for live smoke.
7. **UI contract.** Ink/steel palette: surfaces `#17222E` / `#223344`, text `#DDE9F2` / muted `#AABDD0`, action `#79BFFF`, attention `#FFCD8A`. Fira Sans/system sans at 14 px, 26 px game heading, 8 px spacing rhythm; native Avalonia theming, no WebView, no custom renderer, no decorative motion. Status and error text must be selectable. Keyboard: Enter searches, Tab reaches controls, Escape cancels pending selections/confirmations; visible textual states, never color alone.
8. **Platform.** Linux x86_64 only. UMU manages its own runtime; never auto-download/select a Proton build or use system Wine for Steam preparation. No new global tool installs required by the app.

Other facts:

- Steam library roots come from `$STEAM_DIR` or `$XDG_DATA_HOME/Steam`/`~/.steam/steam` plus numeric `libraryfolders.vdf` paths; only installed apps with valid `appmanifest_<appid>.acf` and an existing `steamapps/common/<installdir>` are shown; Proton/runtime/redistributable tooling entries are omitted.
- Steam preparation resolves `config_info` line 2 (`…/{files,dist}/share/fonts/`) to the concrete Proton root and matches it and the canonical `compatdata/<appid>/pfx` against protontricks before changing anything.

## Brand Commitments

- Name: **FLiNG Launcher** (`fling-launcher`); independent tool, not affiliated with FLiNG or LaLa.
- Voice: plain, factual, sentence case; errors name the problem and the recovery step. No marketing claims, no emoji as icons or decoration.
- Palette and typography pinned above are the visual identity until a deliberate redesign replaces them.

## Evidence on Hand

- Automated tests: `dotnet test` — 172 passing at this record's creation (resolver/prefix/download/catalogue/UI model tests, headless Avalonia UI tests).
- Live verified on this workstation: FLiNG A–Z catalogue (771 entries), Stray file-list download (2 releases) and cached `steam-1332010` trainer; live Steam Stray attach (AppID 1332010) with resolver gate rework and `sample-probe.exe` exit 0; real FLiNG Stray trainer stayed alive 12 s while the game remained running; local UMU scratch-prefix named-event probe.
- No user counts, testimonials, logos, or performance benchmarks exist. Do not fabricate them.

## Product Principles

1. **Truth over optimism.** Show what is verified (prefix identity, SHA-256, runtime keys, live target) and what is not.
2. **One clear next action.** The action strip names the selected game and release and exposes one primary next step; nothing chains silently.
3. **Protected prefixes.** Never mutate a prefix without an explicit confirmation and backup; never touch an occupied prefix.
4. **Safe-by-construction downloads.** Strict URL/ZIP/PE gates and atomic publication, no arbitrary extraction.
5. **Quiet, durable workbench.** Dense, readable product UI; feedback for every long operation; keyboard and error text work for copy/paste.

## Accessibility & Inclusion

- All interactive controls are reachable and operable from the keyboard with visible focus; Escape cancels pending selections and confirmations.
- Text meets contrast against the dark surfaces; state indicators pair color with words (`present` / `missing`, attention text).
- Status/error/details use selectable text blocks so users can copy diagnostic output.
- Window supports 1120×720 default with a 860×580 minimum; panes scroll independently rather than clipping content.
