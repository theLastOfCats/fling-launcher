//! Local game exe/prefix validation (port of `AddGameDialog.TryAbsoluteExe` and
//! `TryNormalizeExistingPrefix`).

use std::fmt;
use std::path::Path;

use crate::proc;

/// Validation failure for a local game executable or existing prefix.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ValidationError {
    ExeAbs,
    ExeExt,
    PrefixAbs,
    PrefixResolve,
    PrefixInnerPfx,
    PrefixMissingFiles,
}

impl ValidationError {
    /// Localization key for this message (matches the C# `add_game.err.*` keys).
    pub fn message_key(self) -> &'static str {
        match self {
            ValidationError::ExeAbs => "add_game.err.exe_abs",
            ValidationError::ExeExt => "add_game.err.exe_ext",
            ValidationError::PrefixAbs => "add_game.err.prefix_abs",
            ValidationError::PrefixResolve => "add_game.err.prefix_resolve",
            ValidationError::PrefixInnerPfx => "add_game.err.prefix_inner_pfx",
            ValidationError::PrefixMissingFiles => "add_game.err.prefix_missing_files",
        }
    }
}

impl fmt::Display for ValidationError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(match self {
            ValidationError::ExeAbs => "must be an existing absolute file path.",
            ValidationError::ExeExt => "must point to a Windows .exe file.",
            ValidationError::PrefixAbs => "Existing prefix must be an existing absolute directory.",
            ValidationError::PrefixResolve => "Existing prefix directory could not be resolved.",
            ValidationError::PrefixInnerPfx => {
                "Prefix contains an inner pfx pointing elsewhere; select the actual pfx directory."
            }
            ValidationError::PrefixMissingFiles => {
                "Existing prefix must contain drive_c and system.reg (or a pfx subdirectory with them)."
            }
        })
    }
}

impl std::error::Error for ValidationError {}

pub type Error = ValidationError;

/// Suggests a game name from an executable path: the trimmed file stem (with `_` replaced by
/// spaces), or the parent directory name when the stem is generic (`game`, `launcher`,
/// `start`, `play`) or empty.
pub fn suggest_game_name(exe_path: &str) -> String {
    let path = Path::new(exe_path);
    let stem = path
        .file_stem()
        .map(|s| s.to_string_lossy().trim().to_string())
        .unwrap_or_default();
    let generic = stem.eq_ignore_ascii_case("game")
        || stem.eq_ignore_ascii_case("launcher")
        || stem.eq_ignore_ascii_case("start")
        || stem.eq_ignore_ascii_case("play");
    if generic || stem.is_empty() {
        let parent = path
            .parent()
            .and_then(|p| p.file_name())
            .map(|s| s.to_string_lossy().into_owned())
            .unwrap_or_default();
        if !parent.trim().is_empty() {
            return parent;
        }
    }
    stem.replace('_', " ")
}

/// Validates a game/Running EXE path: existing absolute file ending in `.exe` (case-insensitive).
/// Returns the normalized full path.
pub fn try_absolute_exe(raw: &str) -> Result<String, ValidationError> {
    let trimmed = raw.trim();
    if trimmed.is_empty()
        || !Path::new(trimmed).is_absolute()
        || !Path::new(trimmed).is_file()
    {
        return Err(ValidationError::ExeAbs);
    }
    let is_exe = trimmed
        .get(trimmed.len().saturating_sub(4)..)
        .is_some_and(|tail| tail.eq_ignore_ascii_case(".exe"));
    if !is_exe {
        return Err(ValidationError::ExeExt);
    }
    Ok(proc::full_path(trimmed))
}

/// Validates an existing prefix directory and normalizes compatdata wrappers to their inner pfx.
/// Accepts standard Wine/Proton prefixes (drive_c + system.reg, with or without an inner
/// pfx -> . symlink) as well as Steam/UMU compatdata folders holding pfx/drive_c + pfx/system.reg.
pub fn try_normalize_existing_prefix(prefix: &str) -> Result<String, ValidationError> {
    if prefix.trim().is_empty()
        || !Path::new(prefix).is_absolute()
        || !Path::new(prefix).is_dir()
    {
        return Err(ValidationError::PrefixAbs);
    }
    let root_full = proc::canonical(prefix).ok_or(ValidationError::PrefixResolve)?;

    // Case 1: direct Wine/Proton prefix (drive_c + system.reg)
    let root_path = Path::new(&root_full);
    if root_path.join("drive_c").is_dir() && root_path.join("system.reg").is_file() {
        let inner_pfx = root_path.join("pfx");
        if inner_pfx.exists() {
            let resolved = proc::canonical(&inner_pfx.to_string_lossy());
            if resolved.as_deref() != Some(root_full.as_str()) {
                return Err(ValidationError::PrefixInnerPfx);
            }
        }
        return Ok(root_full);
    }

    // Case 2: compatdata wrapper containing pfx/{drive_c, system.reg}
    let nested_pfx = root_path.join("pfx");
    if let Some(nested_canonical) = proc::canonical(&nested_pfx.to_string_lossy()) {
        let nested = Path::new(&nested_canonical);
        if nested.join("drive_c").is_dir() && nested.join("system.reg").is_file() {
            return Ok(nested_canonical);
        }
    }

    Err(ValidationError::PrefixMissingFiles)
}

pub fn is_valid_existing_prefix(prefix: &str) -> bool {
    try_normalize_existing_prefix(prefix).is_ok()
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::fs;
    use std::path::PathBuf;
    use std::sync::atomic::{AtomicU32, Ordering};

    static COUNTER: AtomicU32 = AtomicU32::new(0);

    fn new_temp_root() -> PathBuf {
        let n = COUNTER.fetch_add(1, Ordering::SeqCst);
        let root = std::env::temp_dir().join(format!(
            "fling-rust-tests-validation-{}-{n}",
            std::process::id()
        ));
        fs::create_dir_all(&root).unwrap();
        root
    }

    #[test]
    fn prefix_validation_accepts_wine_umu_and_compatdata_layouts() {
        let root = new_temp_root();
        // 1. Standard Wine/Lutris prefix (no inner pfx symlink)
        let wine_pfx = root.join("wine-pfx");
        fs::create_dir_all(wine_pfx.join("drive_c")).unwrap();
        fs::write(wine_pfx.join("system.reg"), "WINE REGISTRY Version 2\n").unwrap();
        assert_eq!(
            try_normalize_existing_prefix(&format!("{}/", wine_pfx.to_string_lossy())).unwrap(),
            wine_pfx.to_string_lossy()
        );

        // 2. UMU prefix (inner pfx -> .)
        let umu_pfx = root.join("umu-pfx");
        fs::create_dir_all(umu_pfx.join("drive_c")).unwrap();
        fs::write(umu_pfx.join("system.reg"), "WINE REGISTRY Version 2\n").unwrap();
        std::os::unix::fs::symlink(".", umu_pfx.join("pfx")).unwrap();
        assert_eq!(
            try_normalize_existing_prefix(&umu_pfx.to_string_lossy()).unwrap(),
            umu_pfx.to_string_lossy()
        );

        // 3. Compatdata wrapper -> normalized to inner pfx
        let compat = root.join("compatdata");
        let inner_pfx = compat.join("pfx");
        fs::create_dir_all(inner_pfx.join("drive_c")).unwrap();
        fs::write(inner_pfx.join("system.reg"), "WINE REGISTRY Version 2\n").unwrap();
        assert_eq!(
            try_normalize_existing_prefix(&compat.to_string_lossy()).unwrap(),
            inner_pfx.to_string_lossy()
        );

        // 4. Empty folder rejected
        let empty = root.join("empty");
        fs::create_dir_all(&empty).unwrap();
        let err = try_normalize_existing_prefix(&empty.to_string_lossy()).unwrap_err();
        assert!(err.to_string().contains("drive_c"));

        // 5. Non-exe file rejected
        let txt = root.join("readme.txt");
        fs::write(&txt, "hi").unwrap();
        let exe_err = try_absolute_exe(&txt.to_string_lossy()).unwrap_err();
        assert!(exe_err.to_string().contains(".exe"));

        let _ = fs::remove_dir_all(&root);
    }

    #[test]
    fn inner_pfx_pointing_elsewhere_is_rejected() {
        let root = new_temp_root();
        let pfx = root.join("pfx");
        fs::create_dir_all(pfx.join("drive_c")).unwrap();
        fs::write(pfx.join("system.reg"), "x").unwrap();
        fs::create_dir_all(pfx.join("pfx")).unwrap();
        let err = try_normalize_existing_prefix(&pfx.to_string_lossy()).unwrap_err();
        assert_eq!(err, ValidationError::PrefixInnerPfx);
        assert!(!is_valid_existing_prefix(&pfx.to_string_lossy()));
        let _ = fs::remove_dir_all(&root);
    }

    #[test]
    fn suggest_game_name_uses_parent_for_generic_stems_and_cleans_underscores() {
        assert_eq!(
            suggest_game_name("/games/Hollow Knight/game.exe"),
            "Hollow Knight"
        );
        assert_eq!(
            suggest_game_name("/games/Celeste/launcher.exe"),
            "Celeste"
        );
        assert_eq!(
            suggest_game_name("/games/My_Cool_Game/play.exe"),
            "My_Cool_Game"
        );
        assert_eq!(
            suggest_game_name("/games/Title/foo_bar.exe"),
            "foo bar"
        );
    }

    #[test]
    fn exe_validation_accepts_uppercase_extension_and_normalizes_path() {
        let root = new_temp_root();
        let exe = root.join("Game.EXE");
        fs::write(&exe, "MZ").unwrap();
        let normalized = try_absolute_exe(&format!("  {}  ", exe.to_string_lossy())).unwrap();
        assert_eq!(normalized, exe.to_string_lossy());
        assert_eq!(
            try_absolute_exe("relative.exe"),
            Err(ValidationError::ExeAbs)
        );
        assert_eq!(
            try_absolute_exe(&root.join("missing.exe").to_string_lossy()),
            Err(ValidationError::ExeAbs)
        );
        let dir = root.join("dir.exe");
        fs::create_dir_all(&dir).unwrap();
        assert_eq!(
            try_absolute_exe(&dir.to_string_lossy()),
            Err(ValidationError::ExeAbs)
        );
        let _ = fs::remove_dir_all(&root);
    }

    #[test]
    fn prefix_validation_rejects_non_absolute_and_missing_paths() {
        assert_eq!(
            try_normalize_existing_prefix("relative/pfx"),
            Err(ValidationError::PrefixAbs)
        );
        assert_eq!(
            try_normalize_existing_prefix(""),
            Err(ValidationError::PrefixAbs)
        );
        assert_eq!(
            try_normalize_existing_prefix("/definitely/not/here/fling"),
            Err(ValidationError::PrefixAbs)
        );
    }
}
