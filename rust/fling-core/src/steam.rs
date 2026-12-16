//! Steam library discovery from `libraryfolders.vdf` and `appmanifest_*.acf`.
//! Hand-rolled VDF reading: quoted strings and integers, no external dependency.

use std::fmt;
use std::fs;
use std::path::{Path, PathBuf};

use crate::model::SteamGame;

/// Result of scanning one Steam installation. Warnings never abort enumeration.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct SteamScan {
    pub games: Vec<SteamGame>,
    pub warnings: Vec<String>,
}

/// Flat key-value node from a VDF/ACF document.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct AcfNode {
    pub value: Option<String>,
    pub children: Vec<(String, AcfNode)>,
}

/// Malformed VDF input.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct VdfError(pub String);

impl fmt::Display for VdfError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(&self.0)
    }
}

impl std::error::Error for VdfError {}

pub type Error = VdfError;

/// Minimal VDF reader: quoted strings, integers, nested braces. Errors on malformed input.
pub struct VdfParser;

impl VdfParser {
    pub fn parse(text: &str) -> Result<AcfNode, VdfError> {
        let chars: Vec<char> = text.chars().collect();
        let mut pos = 0usize;
        skip_whitespace(&chars, &mut pos);
        // Real Valve files wrap the payload in one top-level key: "libraryfolders" { … },
        // "AppState" { … }. Accept both that shape and a bare { … } object.
        if pos < chars.len() && chars[pos] != '{' {
            read_token(&chars, &mut pos)?;
            skip_whitespace(&chars, &mut pos);
            if pos >= chars.len() || chars[pos] != '{' {
                return Err(VdfError(format!("Expected '{{' at offset {pos}.")));
            }
        }
        let root = parse_object(&chars, &mut pos, 0)?;
        if pos != chars.len() {
            skip_whitespace(&chars, &mut pos);
            if pos != chars.len() {
                return Err(VdfError(format!("Trailing content at offset {pos}.")));
            }
        }
        Ok(root)
    }
}

const MAX_VDF_DEPTH: usize = 128;

fn parse_object(chars: &[char], pos: &mut usize, depth: usize) -> Result<AcfNode, VdfError> {
    if depth > MAX_VDF_DEPTH {
        return Err(VdfError("Nesting too deep.".to_string()));
    }
    skip_whitespace(chars, pos);
    if *pos >= chars.len() || chars[*pos] != '{' {
        return Err(VdfError(format!("Expected '{{' at offset {}.", *pos)));
    }
    *pos += 1;
    let mut children = Vec::new();
    loop {
        skip_whitespace(chars, pos);
        if *pos >= chars.len() {
            return Err(VdfError("Unterminated object.".to_string()));
        }
        if chars[*pos] == '}' {
            *pos += 1;
            return Ok(AcfNode {
                value: None,
                children,
            });
        }
        let child_key = read_token(chars, pos)?;
        skip_whitespace(chars, pos);
        if *pos >= chars.len() {
            return Err(VdfError("Unterminated object.".to_string()));
        }
        if chars[*pos] == '{' {
            let child = parse_object(chars, pos, depth + 1)?;
            children.push((child_key, child));
        } else {
            let value = read_token(chars, pos)?;
            children.push((
                child_key,
                AcfNode {
                    value: Some(value),
                    children: Vec::new(),
                },
            ));
        }
    }
}

fn read_token(chars: &[char], pos: &mut usize) -> Result<String, VdfError> {
    skip_whitespace(chars, pos);
    if *pos >= chars.len() {
        return Err(VdfError("Expected a token.".to_string()));
    }
    if chars[*pos] == '"' {
        *pos += 1;
        let mut out = String::new();
        while *pos < chars.len() && chars[*pos] != '"' {
            if chars[*pos] == '\\' && *pos + 1 < chars.len() {
                let c = chars[*pos + 1];
                // VDF escapes: \" \\ \n \t \r
                let decoded = match c {
                    'n' => '\n',
                    't' => '\t',
                    'r' => '\r',
                    _ => c,
                };
                out.push(decoded);
                *pos += 2;
            } else {
                out.push(chars[*pos]);
                *pos += 1;
            }
        }
        if *pos >= chars.len() {
            return Err(VdfError("Unterminated quoted string.".to_string()));
        }
        *pos += 1;
        return Ok(out);
    }
    // Bare token: read until whitespace, quote or brace.
    let start = *pos;
    while *pos < chars.len()
        && !chars[*pos].is_whitespace()
        && chars[*pos] != '"'
        && chars[*pos] != '{'
        && chars[*pos] != '}'
    {
        *pos += 1;
    }
    if *pos == start {
        return Err(VdfError(format!(
            "Unexpected character '{}' at offset {}.",
            chars[*pos], *pos
        )));
    }
    Ok(chars[start..*pos].iter().collect())
}

fn skip_whitespace(chars: &[char], pos: &mut usize) {
    while *pos < chars.len() && chars[*pos].is_whitespace() {
        *pos += 1;
    }
}

/// Canonical Steam client root: `$STEAM_DIR` wins; on Linux checks `$XDG_DATA_HOME/Steam`
/// (`~/.local/share/Steam`) then `~/.steam/steam`.
pub fn default_steam_root() -> Option<String> {
    if let Ok(steam_dir) = std::env::var("STEAM_DIR") {
        if !steam_dir.trim().is_empty() && Path::new(&steam_dir).is_dir() {
            return Some(steam_dir);
        }
    }

    let home = home_dir()?;
    let xdg_data = std::env::var("XDG_DATA_HOME")
        .ok()
        .filter(|s| !s.is_empty())
        .map(PathBuf::from)
        .unwrap_or_else(|| home.join(".local").join("share"));
    let candidates = [xdg_data.join("Steam"), home.join(".steam").join("steam")];
    candidates
        .into_iter()
        .find(|p| p.is_dir())
        .map(|p| p.to_string_lossy().into_owned())
}

fn home_dir() -> Option<PathBuf> {
    std::env::var_os("HOME")
        .filter(|s| !s.is_empty())
        .map(PathBuf::from)
        .or_else(dirs::home_dir)
}

/// Scans a Steam root: its canonical library plus every numeric path in `libraryfolders.vdf`.
/// Invalid explicit root blocks only Steam discovery; broken manifests/duplicates yield warnings.
pub fn discover(root: Option<&str>) -> SteamScan {
    let mut scan = SteamScan::default();
    let Some(root) = root else {
        return scan;
    };
    if !Path::new(root).is_dir() {
        scan.warnings
            .push(format!("Steam root '{root}' does not exist."));
        return scan;
    }
    let mut roots = vec![root.to_string()];
    let vdf_path = Path::new(root)
        .join("steamapps")
        .join("libraryfolders.vdf");
    if vdf_path.is_file() {
        let result = (|| -> Result<(), String> {
            let text = fs::read_to_string(&vdf_path).map_err(|e| e.to_string())?;
            let vdf = VdfParser::parse(&text).map_err(|e| e.to_string())?;
            for (key, value) in &vdf.children {
                // Numeric keys ("0","1",…) hold library objects with a quoted "path" value.
                if key.trim().parse::<u32>().is_err() {
                    continue;
                }
                let path = value
                    .children
                    .iter()
                    .find(|(k, _)| k == "path")
                    .and_then(|(_, node)| node.value.as_deref());
                if let Some(p) = path {
                    if !p.is_empty() && Path::new(p).is_dir() && !roots.iter().any(|r| r == p) {
                        roots.push(p.to_string());
                    }
                }
            }
            Ok(())
        })();
        if let Err(message) = result {
            scan.warnings.push(format!(
                "Could not parse {}: {message}",
                vdf_path.to_string_lossy()
            ));
        }
    }
    // Missing library VDF = root-only scan, no warning.
    for library in &roots {
        scan_library(root, library, &mut scan);
    }
    scan
}

fn scan_library(steam_root: &str, library_root: &str, scan: &mut SteamScan) {
    let steamapps = Path::new(library_root).join("steamapps");
    if !steamapps.is_dir() {
        return;
    }
    let common = steamapps.join("common");
    let entries = match fs::read_dir(&steamapps) {
        Ok(entries) => entries,
        Err(_) => return,
    };
    let mut manifests: Vec<PathBuf> = Vec::new();
    for entry in entries.flatten() {
        let path = entry.path();
        if !path.is_file() {
            continue;
        }
        let Some(name) = path.file_name().and_then(|n| n.to_str()) else {
            continue;
        };
        if name.starts_with("appmanifest_") && name.ends_with(".acf") {
            manifests.push(path);
        }
    }
    // Stable order for deterministic warnings/games within a library.
    manifests.sort();

    for manifest in manifests {
        let manifest_str = manifest.to_string_lossy().into_owned();
        let file_name = manifest
            .file_name()
            .and_then(|n| n.to_str())
            .unwrap_or_default();
        let app_id_text = &file_name["appmanifest_".len()..file_name.len() - ".acf".len()];
        let Ok(file_app_id) = app_id_text.parse::<u32>() else {
            scan.warnings
                .push(format!("Skipping {manifest_str}: unparsable AppID."));
            continue;
        };
        let text = match fs::read_to_string(&manifest) {
            Ok(t) => t,
            Err(e) => {
                scan.warnings
                    .push(format!("Could not read {manifest_str}: {e}"));
                continue;
            }
        };
        let state = match VdfParser::parse(&text) {
            Ok(s) => s,
            Err(e) => {
                scan.warnings
                    .push(format!("Could not parse {manifest_str}: {e}"));
                continue;
            }
        };
        let appid_text = state
            .children
            .iter()
            .find(|(k, _)| k == "appid")
            .and_then(|(_, n)| n.value.as_deref());
        let parsed_appid = appid_text.and_then(|s| s.parse::<u32>().ok());
        if parsed_appid != Some(file_app_id) {
            scan.warnings.push(format!(
                "{manifest_str}: appid mismatch (manifest id {file_app_id}, state {}); skipped.",
                appid_text.unwrap_or("missing")
            ));
            continue;
        }
        let appid = file_app_id;
        let name = state
            .children
            .iter()
            .find(|(k, _)| k == "name")
            .and_then(|(_, n)| n.value.as_deref());
        let installdir = state
            .children
            .iter()
            .find(|(k, _)| k == "installdir")
            .and_then(|(_, n)| n.value.as_deref());
        let (Some(name), Some(installdir)) = (name, installdir) else {
            scan.warnings.push(format!(
                "{manifest_str}: missing name or installdir; skipped."
            ));
            continue;
        };
        if name.is_empty() || installdir.is_empty() {
            scan.warnings.push(format!(
                "{manifest_str}: missing name or installdir; skipped."
            ));
            continue;
        }
        // installdir must be one normal path component: no separators, no dots.
        if installdir.split(['/', '\\']).count() != 1 || installdir == "." || installdir == ".." {
            scan.warnings.push(format!(
                "{manifest_str}: installdir '{installdir}' is not a single path component; skipped."
            ));
            continue;
        }
        if is_tooling(name) {
            continue;
        }
        let install_dir = common.join(installdir);
        if !install_dir.is_dir() {
            scan.warnings.push(format!(
                "{manifest_str}: install directory '{}' missing; skipped.",
                install_dir.to_string_lossy()
            ));
            continue;
        }
        if scan.games.iter().any(|g| g.app_id == appid) {
            scan.warnings.push(format!(
                "Duplicate AppID {appid} across libraries; skipped ambiguous entry."
            ));
            continue;
        }
        scan.games.push(SteamGame {
            app_id: appid,
            name: name.to_string(),
            install_dir: install_dir.to_string_lossy().into_owned(),
            steam_root: steam_root.to_string(),
            compat_data: steamapps
                .join("compatdata")
                .join(appid.to_string())
                .to_string_lossy()
                .into_owned(),
        });
    }
}

/// Known tooling apps that are never games.
fn is_tooling(name: &str) -> bool {
    name.starts_with("Proton ")
        || name.starts_with("Proton-")
        || name.starts_with("Steam Linux Runtime")
        || name.starts_with("Steam Linux Runtime - ")
        || name == "Steamworks Common Redistributables"
        || name == "Steamworks Shared"
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::{AtomicU32, Ordering};

    static COUNTER: AtomicU32 = AtomicU32::new(0);

    fn new_temp_root() -> PathBuf {
        let n = COUNTER.fetch_add(1, Ordering::SeqCst);
        let dir = std::env::temp_dir().join(format!(
            "fling-rust-tests-steam-{}-{n}",
            std::process::id()
        ));
        fs::create_dir_all(&dir).unwrap();
        dir
    }

    fn write_manifest(library_root: &Path, app_id: u32, name: &str, install_dir: &str) {
        let steamapps = library_root.join("steamapps");
        fs::create_dir_all(steamapps.join("common").join(install_dir)).unwrap();
        fs::write(
            steamapps.join(format!("appmanifest_{app_id}.acf")),
            format!(
                "{{\n    \"appid\" \"{app_id}\"\n    \"name\" \"{name}\"\n    \"installdir\" \"{install_dir}\"\n}}\n"
            ),
        )
        .unwrap();
    }

    fn write_library_folders(root: &Path, library_roots: &[&Path]) {
        let steamapps = root.join("steamapps");
        fs::create_dir_all(&steamapps).unwrap();
        let entries = library_roots
            .iter()
            .enumerate()
            .map(|(i, p)| {
                format!(
                    "    \"{i}\"\n    {{\n        \"path\" \"{}\"\n    }}",
                    p.to_string_lossy()
                )
            })
            .collect::<Vec<_>>()
            .join("\n");
        fs::write(
            steamapps.join("libraryfolders.vdf"),
            format!("{{\n{entries}\n}}\n"),
        )
        .unwrap();
    }

    #[test]
    fn discovers_games_across_two_library_roots_with_spaces() {
        let temp = new_temp_root();
        let root = temp.join("Steam Root One");
        let extra = temp.join("Second Library Folder");
        write_manifest(&root, 620, "Portal 2", "Portal 2");
        write_manifest(&extra, 1145360, "Hades", "Hades");
        write_library_folders(&root, &[&root, &extra]);

        let scan = discover(Some(root.to_str().unwrap()));

        assert!(scan.warnings.is_empty());
        assert_eq!(
            scan.games.iter().map(|g| g.app_id).collect::<Vec<_>>(),
            vec![620, 1145360]
        );
        assert_eq!(
            scan.games[1].install_dir,
            extra
                .join("steamapps")
                .join("common")
                .join("Hades")
                .to_string_lossy()
        );
        assert_eq!(scan.games[1].steam_root, root.to_string_lossy());
        assert_eq!(
            scan.games[1].compat_data,
            extra
                .join("steamapps")
                .join("compatdata")
                .join("1145360")
                .to_string_lossy()
        );
        let _ = fs::remove_dir_all(&temp);
    }

    #[test]
    fn vdf_parser_accepts_top_level_quoted_key() {
        let vdf = "\"libraryfolders\"\n{\n \"0\"\n {\n  \"path\" \"/steam\"\n }\n}\n";
        let parsed = VdfParser::parse(vdf).unwrap();
        assert_eq!(parsed.children.len(), 1);
        assert_eq!(parsed.children[0].0, "0");
        let path = parsed.children[0]
            .1
            .children
            .iter()
            .find(|(k, _)| k == "path")
            .unwrap()
            .1
            .value
            .as_deref();
        assert_eq!(path, Some("/steam"));
    }

    #[test]
    fn vdf_parser_rejects_malformed_input_and_reports_offsets() {
        assert!(VdfParser::parse("this is { not a manifest").is_err());
        assert!(VdfParser::parse("\"key\" [ ]").is_err());
    }

    #[test]
    fn broken_manifest_yields_warning_not_crash() {
        let temp = new_temp_root();
        let root = temp.join("Steam");
        write_manifest(&root, 620, "Portal 2", "Portal 2");
        fs::write(root.join("steamapps").join("appmanifest_999.acf"), "this is { not a manifest")
            .unwrap();

        let scan = discover(Some(root.to_str().unwrap()));

        assert_eq!(scan.games.len(), 1);
        assert_eq!(scan.games[0].app_id, 620);
        assert!(scan
            .warnings
            .iter()
            .any(|w| w.contains("Could not parse")));
        let _ = fs::remove_dir_all(&temp);
    }

    #[test]
    fn manifest_appid_mismatch_is_skipped_with_warning() {
        let temp = new_temp_root();
        let root = temp.join("Steam");
        let steamapps = root.join("steamapps");
        fs::create_dir_all(steamapps.join("common").join("Wrong")).unwrap();
        fs::write(
            steamapps.join("appmanifest_777.acf"),
            "{\n    \"appid\" \"778\"\n    \"name\" \"Wrong\"\n    \"installdir\" \"Wrong\"\n}\n",
        )
        .unwrap();

        let scan = discover(Some(root.to_str().unwrap()));

        assert!(scan.games.is_empty());
        assert!(scan.warnings.iter().any(|w| w.contains("appid mismatch")));
        let _ = fs::remove_dir_all(&temp);
    }

    #[test]
    fn duplicate_appid_from_distinct_paths_warns_and_skips() {
        let temp = new_temp_root();
        let root = temp.join("Steam");
        let other = temp.join("Other Library");
        write_manifest(&root, 620, "Portal 2", "Portal 2");
        write_manifest(&other, 620, "Portal 2 Duplicate", "Portal 2 Copy");
        write_library_folders(&root, &[&root, &other]);

        let scan = discover(Some(root.to_str().unwrap()));

        assert_eq!(scan.games.len(), 1);
        assert_eq!(
            scan.games[0].install_dir,
            root.join("steamapps")
                .join("common")
                .join("Portal 2")
                .to_string_lossy()
        );
        assert!(scan
            .warnings
            .iter()
            .any(|w| w.contains("Duplicate AppID 620")));
        let _ = fs::remove_dir_all(&temp);
    }

    #[test]
    fn missing_library_vdf_scans_root_only_without_warning() {
        let temp = new_temp_root();
        let root = temp.join("Steam");
        write_manifest(&root, 620, "Portal 2", "Portal 2");

        let scan = discover(Some(root.to_str().unwrap()));

        assert!(scan.warnings.is_empty());
        assert_eq!(scan.games.len(), 1);
        let _ = fs::remove_dir_all(&temp);
    }

    #[test]
    fn invalid_explicit_root_blocks_only_steam() {
        let temp = new_temp_root();
        let missing = temp.join("nope");

        let scan = discover(Some(missing.to_str().unwrap()));

        assert!(scan.games.is_empty());
        assert!(scan.warnings.iter().any(|w| w.contains("does not exist")));
        let _ = fs::remove_dir_all(&temp);
    }

    #[test]
    fn absent_compatdata_prefix_keeps_standard_expected_path() {
        let temp = new_temp_root();
        let root = temp.join("Steam");
        write_manifest(&root, 620, "Portal 2", "Portal 2");

        let scan = discover(Some(root.to_str().unwrap()));
        let game = &scan.games[0];

        assert_eq!(
            game.compat_data,
            root.join("steamapps")
                .join("compatdata")
                .join("620")
                .to_string_lossy()
        );
        assert!(!Path::new(&game.compat_data).exists());
        let _ = fs::remove_dir_all(&temp);
    }

    #[test]
    fn tooling_entries_and_missing_install_dirs_are_skipped() {
        let temp = new_temp_root();
        let root = temp.join("Steam");
        let steamapps = root.join("steamapps");
        fs::create_dir_all(steamapps.join("common")).unwrap();
        let write = |id: u32, name: &str, dir: &str| {
            fs::write(
                steamapps.join(format!("appmanifest_{id}.acf")),
                format!("{{\n\"appid\" \"{id}\"\n\"name\" \"{name}\"\n\"installdir\" \"{dir}\"\n}}\n"),
            )
            .unwrap();
        };
        fs::create_dir_all(steamapps.join("common").join("Proton 9.0")).unwrap();
        write(1, "Proton 9.0", "Proton 9.0");
        fs::create_dir_all(steamapps.join("common").join("Runtime")).unwrap();
        write(2, "Steam Linux Runtime 3.0", "Runtime");
        write(3, "Missing Game", "Missing Game");

        let scan = discover(Some(root.to_str().unwrap()));

        assert!(scan.games.is_empty());
        assert!(scan.warnings.iter().any(|w| w.contains("install directory")));
        let _ = fs::remove_dir_all(&temp);
    }

    #[test]
    fn installdir_must_be_single_component() {
        let temp = new_temp_root();
        let root = temp.join("Steam");
        let steamapps = root.join("steamapps");
        fs::create_dir_all(steamapps.join("common")).unwrap();
        fs::write(
            steamapps.join("appmanifest_42.acf"),
            "{\n\"appid\" \"42\"\n\"name\" \"Bad\"\n\"installdir\" \"a/b\"\n}\n",
        )
        .unwrap();
        let scan = discover(Some(root.to_str().unwrap()));
        assert!(scan.games.is_empty());
        assert!(scan
            .warnings
            .iter()
            .any(|w| w.contains("not a single path component")));
        let _ = fs::remove_dir_all(&temp);
    }
}
