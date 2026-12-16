//! Port of `FlingLauncher.Core/Services/FaugusImport.cs`: reads
//! `$XDG_DATA_HOME/faugus-launcher/games.json`. Never writes Faugus config; never executes config
//! command strings; presents importable rows for explicit selection and confirmation.

use std::collections::HashSet;
use std::fmt;
use std::path::Path;

use serde::{Deserialize, Serialize};
use serde_json::Value;

/// Error type for fallible operations in this module.
#[derive(Debug)]
pub enum Error {
    Json(String),
}

impl fmt::Display for Error {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Error::Json(msg) => write!(f, "{msg}"),
        }
    }
}

impl std::error::Error for Error {}

/// Row read from faugus-launcher's games.json.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct FaugusRow {
    #[serde(rename = "gameid", default)]
    pub game_id: Option<String>,
    #[serde(rename = "title", default)]
    pub title: Option<String>,
    #[serde(rename = "path", default)]
    pub path: Option<String>,
    #[serde(rename = "prefix", default)]
    pub prefix: Option<String>,
    #[serde(rename = "runner", default)]
    pub runner: Option<String>,
    #[serde(rename = "disable_umu", default)]
    pub disable_umu_raw: Option<Value>,
}

impl Default for FaugusRow {
    fn default() -> Self {
        Self {
            game_id: None,
            title: None,
            path: None,
            prefix: None,
            runner: None,
            disable_umu_raw: None,
        }
    }
}

impl FaugusRow {
    /// Faugus writes false, "false", "" or omits it; only an affirmative value disables UMU.
    pub fn disable_umu(&self) -> bool {
        match self.disable_umu_raw.as_ref() {
            None => false,
            Some(Value::Bool(b)) => *b,
            Some(Value::Null) => false,
            Some(Value::String(s)) => !s.is_empty() && !s.eq_ignore_ascii_case("false"),
            Some(Value::Number(n)) => n.as_i64().map(|v| v != 0).unwrap_or(false),
            _ => false,
        }
    }

    /// A row is importable when it has a safe gameid, names a game, points at a Windows EXE and
    /// doesn't disable UMU.
    pub fn is_importable(&self) -> bool {
        let Some(game_id) = self.game_id.as_deref() else {
            return false;
        };
        if game_id.trim().is_empty() || !is_valid_game_id(game_id) {
            return false;
        }
        let Some(title) = self.title.as_deref() else {
            return false;
        };
        if title.trim().is_empty() {
            return false;
        }
        let Some(path) = self.path.as_deref() else {
            return false;
        };
        if path.trim().is_empty() {
            return false;
        }
        if !path.to_ascii_lowercase().ends_with(".exe") {
            return false;
        }
        !self.disable_umu()
    }
}

/// Import result: valid rows regardless of per-row validity; invalid rows yield warnings.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct FaugusScan {
    pub rows: Vec<FaugusRow>,
    pub warnings: Vec<String>,
}

/// The games.json path for a given XDG_DATA_HOME / home pair (pure helper mirroring the env
/// resolution in [`games_json_file`]).
pub fn games_json_file_for(xdg_data_home: Option<&str>, home: &str) -> String {
    let data_home = match xdg_data_home {
        Some(xdg) if !xdg.trim().is_empty() => xdg.to_string(),
        _ => Path::new(home)
            .join(".local")
            .join("share")
            .to_string_lossy()
            .into_owned(),
    };
    Path::new(&data_home)
        .join("faugus-launcher")
        .join("games.json")
        .to_string_lossy()
        .into_owned()
}

/// The games.json path: $XDG_DATA_HOME/faugus-launcher/games.json (default ~/.local/share).
pub fn games_json_file() -> String {
    let xdg = std::env::var("XDG_DATA_HOME").ok();
    let home = dirs::home_dir()
        .map(|p| p.to_string_lossy().into_owned())
        .unwrap_or_default();
    games_json_file_for(xdg.as_deref(), &home)
}

/// Reads and validates rows. Invalid rows don't discard others; unreadable config explains that
/// manual Add game still works. Returns None when the file is missing entirely.
pub fn read_rows() -> Option<FaugusScan> {
    read_rows_from(Path::new(&games_json_file()))
}

/// Reads and validates rows from an explicit path (the deterministic core of [`read_rows`]).
pub fn read_rows_from(file: &Path) -> Option<FaugusScan> {
    if !file.is_file() {
        return None;
    }
    let file_text = file.to_string_lossy().into_owned();
    let text = match std::fs::read(file) {
        Ok(bytes) => String::from_utf8_lossy(&bytes).into_owned(),
        Err(e) => {
            return Some(FaugusScan {
                rows: Vec::new(),
                warnings: vec![format!("Could not read {file_text}: {e}")],
            })
        }
    };
    let rows: Option<Vec<FaugusRow>> = match serde_json::from_str(&text) {
        Ok(v) => v,
        Err(e) => {
            return Some(FaugusScan {
                rows: Vec::new(),
                warnings: vec![format!("Could not parse {file_text}: {e}")],
            })
        }
    };
    let Some(rows) = rows else {
        return Some(FaugusScan {
            rows: Vec::new(),
            warnings: vec![format!("{file_text} holds no game array.")],
        });
    };
    let mut deduped = Vec::with_capacity(rows.len());
    let mut scan = FaugusScan {
        rows: Vec::new(),
        warnings: Vec::new(),
    };
    let mut seen = HashSet::new();
    for row in rows {
        let game_id = row.game_id.as_deref().unwrap_or("");
        if game_id.trim().is_empty() {
            deduped.push(row);
            continue;
        }
        if !seen.insert(game_id.to_string()) {
            scan.warnings.push(format!(
                "Duplicate Faugus gameid '{game_id}'; later rows ignored."
            ));
            continue;
        }
        deduped.push(row);
    }
    scan.rows = deduped;
    Some(scan)
}

/// Faugus game IDs may hold ASCII alphanumerics, '_' and '-' (first byte alphanumeric).
pub fn is_valid_game_id(id: &str) -> bool {
    let bytes = id.as_bytes();
    if bytes.is_empty() {
        return false;
    }
    if !bytes[0].is_ascii_alphanumeric() {
        return false;
    }
    bytes
        .iter()
        .all(|&b| b.is_ascii_alphanumeric() || b == b'_' || b == b'-')
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::{AtomicU64, Ordering};

    static NEXT: AtomicU64 = AtomicU64::new(0);

    fn temp_file(text: &str) -> std::path::PathBuf {
        let n = NEXT.fetch_add(1, Ordering::Relaxed);
        let dir = std::env::temp_dir().join(format!(
            "flingtests-faugus-{}-{n}",
            std::process::id()
        ));
        std::fs::create_dir_all(&dir).unwrap();
        let file = dir.join("games.json");
        std::fs::write(&file, text).unwrap();
        file
    }

    fn read_faugus(json: &str) -> FaugusScan {
        let file = temp_file(json);
        let scan = read_rows_from(&file).expect("expected a scan for an existing games.json");
        let _ = std::fs::remove_dir_all(file.parent().unwrap());
        scan
    }

    #[test]
    fn reads_trimmed_row_with_existing_prefix_and_ignores_unknown_fields() {
        let scan = read_faugus(
            r#"[
              {
                "gameid": "civ6",
                "title": "Civilization VI",
                "path": "/games/Civ6/Civ6.exe",
                "prefix": "/tmp/flingtests/prefixes/civ6",
                "runner": "Default",
                "disable_umu": false,
                "launch_args": "-dx11 -windowed",
                "hooks": ["pre", "post"],
                "unknown_object": {"a": 1}
              }
            ]"#,
        );
        assert!(scan.warnings.is_empty());
        let row = &scan.rows[0];
        assert_eq!(scan.rows.len(), 1);
        assert_eq!(row.game_id.as_deref(), Some("civ6"));
        assert_eq!(row.title.as_deref(), Some("Civilization VI"));
        assert_eq!(row.path.as_deref(), Some("/games/Civ6/Civ6.exe"));
        assert_eq!(row.prefix.as_deref(), Some("/tmp/flingtests/prefixes/civ6"));
        assert_eq!(row.runner.as_deref(), Some("Default"));
        assert!(!row.disable_umu());
        assert!(row.is_importable());
    }

    #[test]
    fn disable_umu_variants_follow_the_wire_format() {
        let cases = [
            ("false", false, true),
            ("\"false\"", false, true),
            ("\"FALSE\"", false, true),
            ("\"\"", false, true),
            ("null", false, true),
            ("true", true, false),
            ("\"yes\"", true, false),
            ("\"1\"", true, false),
            ("1", true, false),
        ];
        for (raw, disabled, importable) in cases {
            let scan = read_faugus(&format!(
                r#"[{{"gameid":"g1","title":"Game","path":"/games/g.exe","disable_umu":{raw}}}]"#
            ));
            let row = &scan.rows[0];
            assert_eq!(scan.rows.len(), 1);
            assert_eq!(row.disable_umu(), disabled, "raw {raw}");
            assert_eq!(row.is_importable(), importable, "raw {raw}");
        }
    }

    #[test]
    fn missing_disable_umu_means_enabled() {
        let scan = read_faugus(r#"[{"gameid":"g1","title":"Game","path":"/games/g.exe"}]"#);
        let row = &scan.rows[0];
        assert!(!row.disable_umu());
        assert!(row.is_importable());
    }

    #[test]
    fn nonexistent_exe_path_is_surfaced_but_non_exe_is_not() {
        let scan = read_faugus(
            r#"[
              {"gameid": "gone", "title": "Gone", "path": "/nonexistent/missing.exe"},
              {"gameid": "doc", "title": "Doc", "path": "/games/manual.pdf"}
            ]"#,
        );
        assert_eq!(scan.rows.len(), 2);
        assert!(scan.rows[0].is_importable());
        assert_eq!(
            scan.rows[0].path.as_deref(),
            Some("/nonexistent/missing.exe")
        );
        assert!(!scan.rows[1].is_importable());
    }

    #[test]
    fn invalid_rows_do_not_discard_valid_ones() {
        let scan = read_faugus(
            r#"[
              {"title": "No id", "path": "/games/a.exe"},
              {"gameid": "no-title", "path": "/games/b.exe"},
              {"gameid": "no-path", "title": "No path"},
              {"gameid": "wemod", "title": "WeMod entry", "path": "/games/c.exe", "disable_umu": true},
              {"gameid": "good", "title": "Good", "path": "/games/good.exe"}
            ]"#,
        );
        assert_eq!(scan.rows.len(), 5);
        let importable: Vec<&FaugusRow> = scan.rows.iter().filter(|r| r.is_importable()).collect();
        assert_eq!(importable.len(), 1);
        assert_eq!(importable[0].game_id.as_deref(), Some("good"));
    }

    #[test]
    fn duplicate_gameid_warns_and_drops_later_row() {
        let scan = read_faugus(
            r#"[
              {"gameid": "dup", "title": "One", "path": "/games/one.exe"},
              {"gameid": "dup", "title": "Two", "path": "/games/two.exe"}
            ]"#,
        );
        assert!(scan
            .warnings
            .iter()
            .any(|w| w.contains("Duplicate Faugus gameid 'dup'")));
        assert_eq!(scan.rows.len(), 1);
        assert_eq!(scan.rows[0].title.as_deref(), Some("One"));
    }

    #[test]
    fn unsafe_gameid_is_not_importable() {
        let scan = read_faugus(
            r#"[
              {"gameid": "../escape", "title": "Traversal", "path": "/games/a.exe"},
              {"gameid": "--flag", "title": "Flag", "path": "/games/b.exe"},
              {"gameid": "valid_id-1", "title": "Valid", "path": "/games/c.exe"}
            ]"#,
        );
        let importable: Vec<&FaugusRow> = scan.rows.iter().filter(|r| r.is_importable()).collect();
        assert_eq!(importable.len(), 1);
        assert_eq!(importable[0].game_id.as_deref(), Some("valid_id-1"));
    }

    #[test]
    fn missing_file_returns_null() {
        let path = std::env::temp_dir().join(format!(
            "flingtests-faugus-missing-{}",
            std::process::id()
        ));
        let _ = std::fs::remove_dir_all(&path);
        assert!(read_rows_from(&path.join("games.json")).is_none());
    }

    #[test]
    fn invalid_json_is_reported_without_throwing() {
        let scan = read_faugus("{ not an array ]");
        assert!(scan.rows.is_empty());
        assert!(scan.warnings.iter().any(|w| w.contains("Could not parse")));
    }

    #[test]
    fn json_null_root_reports_no_game_array() {
        let scan = read_faugus("null");
        assert!(scan.rows.is_empty());
        assert!(scan
            .warnings
            .iter()
            .any(|w| w.contains("holds no game array")));
    }

    #[test]
    fn game_id_validation_is_ascii_safe() {
        for (id, valid) in [
            ("civ6", true),
            ("Civ_6-1", true),
            ("1abc", true),
            ("", false),
            ("-leading", false),
            ("has space", false),
            ("dot.dot", false),
        ] {
            assert_eq!(is_valid_game_id(id), valid, "id {id}");
        }
    }

    #[test]
    fn games_json_file_resolution_matches_xdg_rules() {
        assert_eq!(
            games_json_file_for(Some("/data/xdg"), "/home/u"),
            "/data/xdg/faugus-launcher/games.json"
        );
        assert_eq!(
            games_json_file_for(None, "/home/u"),
            "/home/u/.local/share/faugus-launcher/games.json"
        );
        assert_eq!(
            games_json_file_for(Some(""), "/home/u"),
            "/home/u/.local/share/faugus-launcher/games.json"
        );
    }
}
