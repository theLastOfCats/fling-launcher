//! Persisted UI theme preference (light/dark) under the launcher config directory.
//!
//! Mirrors `FlingLauncher.Core/Services/UiTheme.cs`: preference persistence is best-effort,
//! missing or unrecognized files resolve to dark.

use crate::library;
use std::fs;
use std::path::{Path, PathBuf};

/// Path of the persisted theme file under the launcher config directory.
pub fn file_path() -> PathBuf {
    library::config_dir().join("theme")
}

/// Loads the persisted theme, returning `"light"` or `"dark"`. Defaults to `"dark"`.
pub fn load() -> String {
    load_from(&file_path())
}

/// Loads the theme from an explicit file path.
pub fn load_from(path: &Path) -> String {
    match fs::read_to_string(path) {
        Ok(raw) => {
            let value = raw.trim().to_lowercase();
            if value == "light" || value == "dark" {
                value
            } else {
                "dark".to_string()
            }
        }
        Err(_) => "dark".to_string(),
    }
}

/// Saves the theme preference (`"light"` or otherwise `"dark"`), best-effort.
pub fn save(theme: &str) {
    save_to(&file_path(), theme);
}

/// Saves the theme preference to an explicit file path, creating parent directories.
pub fn save_to(path: &Path, theme: &str) {
    let value = if theme == "light" { "light" } else { "dark" };
    if let Some(parent) = path.parent() {
        if !parent.as_os_str().is_empty() && fs::create_dir_all(parent).is_err() {
            return;
        }
    }
    let _ = fs::write(path, value);
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::{AtomicU64, Ordering};

    static COUNTER: AtomicU64 = AtomicU64::new(0);

    struct TempDir(PathBuf);

    impl TempDir {
        fn new(tag: &str) -> Self {
            let n = COUNTER.fetch_add(1, Ordering::Relaxed);
            let dir = std::env::temp_dir().join(format!(
                "fling-core-theme-{tag}-{}-{n}",
                std::process::id()
            ));
            fs::create_dir_all(&dir).unwrap();
            TempDir(dir)
        }

        fn path(&self) -> &Path {
            &self.0
        }
    }

    impl Drop for TempDir {
        fn drop(&mut self) {
            let _ = fs::remove_dir_all(&self.0);
        }
    }

    #[test]
    fn missing_theme_defaults_to_dark() {
        let dir = TempDir::new("missing");
        assert_eq!(load_from(&dir.path().join("theme")), "dark");
    }

    #[test]
    fn theme_load_trims_and_normalizes_valid_values() {
        let dir = TempDir::new("load");
        let path = dir.path().join("theme");

        fs::write(&path, "  LIGHT \n").unwrap();
        assert_eq!(load_from(&path), "light");

        fs::write(&path, "dark").unwrap();
        assert_eq!(load_from(&path), "dark");

        fs::write(&path, "purple").unwrap();
        assert_eq!(load_from(&path), "dark");

        fs::write(&path, "").unwrap();
        assert_eq!(load_from(&path), "dark");
    }

    #[test]
    fn save_writes_canonical_theme_and_creates_directories() {
        let dir = TempDir::new("save");
        let path = dir.path().join("nested").join("theme");

        save_to(&path, "light");
        assert_eq!(fs::read_to_string(&path).unwrap(), "light");
        assert_eq!(load_from(&path), "light");

        save_to(&path, "dark");
        assert_eq!(fs::read_to_string(&path).unwrap(), "dark");

        save_to(&path, "anything-else");
        assert_eq!(fs::read_to_string(&path).unwrap(), "dark");
    }
}
