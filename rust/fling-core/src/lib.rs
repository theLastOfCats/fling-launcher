//! FLiNG Launcher core (Rust port of `FlingLauncher.Core`).
//!
//! Module-per-service mirroring the C# layout:
//! - `model`    — `GameId`, `PrefixProfile`, `LocalGame`, `SteamGame`, `LibraryStore`
//! - `library`  — `library.json` load/save under `$XDG_CONFIG_HOME/fling-launcher`
//! - `localization` — embedded EN/RU JSON locales (`include_str!` of `../../locales`)
//! - `steam`    — Steam library discovery (libraryfolders.vdf + appmanifest_*.acf)
//! - `catalog`  — flingtrainer.com A–Z catalogue scrape
//! - `download` — trainer download with URL/ZIP/PE safety gates
//! - `launch`   — game/trainer launch command assembly
//! - `proton`   — Proton runner resolution
//! - `prefix`   — prefix preparation (verbs, backups, runtime keys)
//! - `faugus`   — Faugus games.json import
//! - `validation` — local game exe/prefix validation
//! - `proc`     — /proc + wineserver socket discovery (Linux)
//! - `prefix_lock` — advisory prefix lock
//! - `winproc`  — Windows-side process utilities
//! - `theme`    — UI theme palette

pub mod model;
pub mod library;
pub mod localization;
pub mod steam;
pub mod catalog;
pub mod download;
pub mod launch;
pub mod proton;
pub mod prefix;
pub mod faugus;
pub mod validation;
pub mod proc;
pub mod prefix_lock;
pub mod winproc;
pub mod theme;
