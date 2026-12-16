//! `library.json` load/save under `$XDG_CONFIG_HOME/fling-launcher`.
//!
//! Mirrors `FlingLauncher.Core/Services/Library.cs`: missing file = empty library, malformed or
//! unsupported versions surface as a visible error and the file is never silently replaced.

use crate::model::LibraryStore;
use std::fmt;
use std::fs;
use std::path::{Path, PathBuf};

/// Errors surfaced by library reads and saves.
#[derive(Debug)]
pub enum Error {
    Read {
        path: PathBuf,
        source: std::io::Error,
    },
    Malformed {
        path: PathBuf,
        message: String,
    },
    UnsupportedVersion {
        version: i32,
        path: PathBuf,
    },
    Write {
        path: PathBuf,
        source: std::io::Error,
    },
}

impl fmt::Display for Error {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Error::Read { path, source } => {
                write!(f, "Cannot read {}: {source}", path.display())
            }
            Error::Malformed { path, message } => write!(
                f,
                "Malformed library file {}: {message} — fix or remove it; it was not modified.",
                path.display()
            ),
            Error::UnsupportedVersion { version, path } => write!(
                f,
                "Unsupported library version {version} in {} — fix or remove it; it was not modified.",
                path.display()
            ),
            Error::Write { path, source } => {
                write!(f, "Cannot write {}: {source}", path.display())
            }
        }
    }
}

impl std::error::Error for Error {
    fn source(&self) -> Option<&(dyn std::error::Error + 'static)> {
        match self {
            Error::Read { source, .. } | Error::Write { source, .. } => Some(source),
            _ => None,
        }
    }
}

/// Result alias for this module, defaulting to this module's error.
pub type Result<T, E = Error> = std::result::Result<T, E>;

fn resolve_xdg_root(
    env_value: Option<&str>,
    home: Option<&Path>,
    home_subdir: &str,
) -> PathBuf {
    if let Some(xdg) = env_value.filter(|v| !v.trim().is_empty()) {
        return PathBuf::from(xdg);
    }
    let base = home.map(Path::to_path_buf).unwrap_or_default();
    base.join(home_subdir)
}

fn env_non_empty(name: &str) -> Option<String> {
    std::env::var(name).ok().filter(|v| !v.is_empty())
}

/// XDG root for config files, honoring `$XDG_CONFIG_HOME` then the home fallback.
fn config_home() -> PathBuf {
    let xdg = std::env::var("XDG_CONFIG_HOME").ok();
    let home = env_non_empty("HOME").map(PathBuf::from);
    resolve_xdg_root(xdg.as_deref(), home.as_deref(), ".config")
}

/// XDG root for data files, honoring `$XDG_DATA_HOME` then the home fallback.
fn data_home() -> PathBuf {
    let xdg = std::env::var("XDG_DATA_HOME").ok();
    let home = env_non_empty("HOME").map(PathBuf::from);
    resolve_xdg_root(xdg.as_deref(), home.as_deref(), ".local/share")
}

/// Launcher config directory: `$XDG_CONFIG_HOME/fling-launcher`.
pub fn config_dir() -> PathBuf {
    config_home().join("fling-launcher")
}

/// Launcher data directory: `$XDG_DATA_HOME/fling-launcher`.
pub fn data_dir() -> PathBuf {
    data_home().join("fling-launcher")
}

/// Path of the persisted library file: `<config dir>/library.json`.
pub fn config_file() -> PathBuf {
    config_dir().join("library.json")
}

/// Exact app-owned prefix root for a profile; never a user-selected outside path.
pub fn owned_prefix_root_in(data_dir: &Path, profile_id: &str) -> PathBuf {
    data_dir.join("prefixes").join(profile_id)
}

/// Exact app-owned prefix root for a profile under the current data directory.
pub fn owned_prefix_root(profile_id: &str) -> PathBuf {
    owned_prefix_root_in(&data_dir(), profile_id)
}

/// The canonical identity used to dedup profiles: a real prefix directory resolves to itself.
///
/// Mirrors `LinuxProcess.Canonical`: whitespace/empty or missing directory resolves to `None`,
/// otherwise the realpath-resolved directory string with trailing separators trimmed.
pub fn canonical_prefix_identity(prefix_root: &str) -> Option<String> {
    if prefix_root.trim().is_empty() {
        return None;
    }
    let path = Path::new(prefix_root);
    if !path.is_dir() {
        return None;
    }
    let resolved = match fs::canonicalize(path) {
        Ok(resolved) => resolved,
        Err(_) => std::path::absolute(path).ok()?,
    };
    let text = resolved.to_string_lossy().into_owned();
    Some(trim_trailing_separators(&text))
}

fn trim_trailing_separators(path: &str) -> String {
    if path.len() <= 1 {
        return path.to_string();
    }
    path.trim_end_matches('/').to_string()
}

/// Loads the persisted library. Missing file = empty library; malformed/unsupported = error.
pub fn load() -> Result<LibraryStore> {
    load_from(&config_file())
}

/// Loads the persisted library from an explicit path.
pub fn load_from(path: &Path) -> Result<LibraryStore> {
    if !path.is_file() {
        return Ok(LibraryStore::default());
    }
    let text = fs::read_to_string(path).map_err(|source| Error::Read {
        path: path.to_path_buf(),
        source,
    })?;
    let store: Option<LibraryStore> =
        serde_json::from_str(&text).map_err(|e| Error::Malformed {
            path: path.to_path_buf(),
            message: e.to_string(),
        })?;
    let Some(store) = store else {
        return Err(Error::Malformed {
            path: path.to_path_buf(),
            message: "empty JSON document".into(),
        });
    };
    if store.version < 1 || store.version > 1 {
        return Err(Error::UnsupportedVersion {
            version: store.version,
            path: path.to_path_buf(),
        });
    }
    Ok(store)
}

/// Atomic save: write `.tmp` beside the target, then rename over the target.
pub fn save(store: &LibraryStore) -> Result<()> {
    save_to(&config_file(), store)
}

/// Atomic save to an explicit path; parent directories are created as needed.
pub fn save_to(path: &Path, store: &LibraryStore) -> Result<()> {
    if let Some(parent) = path.parent() {
        if !parent.as_os_str().is_empty() {
            fs::create_dir_all(parent).map_err(|source| Error::Write {
                path: parent.to_path_buf(),
                source,
            })?;
        }
    }
    let text = serde_json::to_string_pretty(store).map_err(|e| Error::Write {
        path: path.to_path_buf(),
        source: std::io::Error::other(e),
    })?;
    let mut tmp_os = path.as_os_str().to_os_string();
    tmp_os.push(".tmp");
    let tmp = PathBuf::from(tmp_os);
    fs::write(&tmp, text).map_err(|source| Error::Write {
        path: tmp.clone(),
        source,
    })?;
    fs::rename(&tmp, path).map_err(|source| Error::Write {
        path: path.to_path_buf(),
        source,
    })?;
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::model::{LocalGame, PrefixProfile};
    use std::sync::atomic::{AtomicU64, Ordering};

    static COUNTER: AtomicU64 = AtomicU64::new(0);

    struct TempDir(PathBuf);

    impl TempDir {
        fn new(tag: &str) -> Self {
            let n = COUNTER.fetch_add(1, Ordering::Relaxed);
            let dir = std::env::temp_dir().join(format!(
                "fling-core-{tag}-{}-{n}",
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
    fn missing_file_is_an_empty_library() {
        let dir = TempDir::new("missing");
        let path = dir.path().join("library.json");
        let store = load_from(&path).unwrap();
        assert!(!path.exists());
        assert!(store.profiles.is_empty());
        assert!(store.local_games.is_empty());
        assert_eq!(store.version, 1);
    }

    #[test]
    fn invalid_library_json_is_reported_and_not_modified() {
        let dir = TempDir::new("invalid");
        let path = dir.path().join("library.json");
        const GARBAGE: &str = "{ this is not valid json";
        fs::write(&path, GARBAGE).unwrap();

        let err = load_from(&path).unwrap_err();
        assert!(err.to_string().contains("not modified"), "{err}");
        assert!(matches!(err, Error::Malformed { .. }));
        assert_eq!(fs::read_to_string(&path).unwrap(), GARBAGE);
    }

    #[test]
    fn null_library_json_is_an_empty_document_error_and_not_modified() {
        let dir = TempDir::new("null");
        let path = dir.path().join("library.json");
        fs::write(&path, "null").unwrap();

        let err = load_from(&path).unwrap_err();
        assert!(err.to_string().contains("empty JSON document"), "{err}");
        assert!(err.to_string().contains("not modified"), "{err}");
        assert_eq!(fs::read_to_string(&path).unwrap(), "null");
    }

    #[test]
    fn unsupported_library_versions_are_rejected() {
        for version in [0, 2, 99] {
            let dir = TempDir::new("version");
            let path = dir.path().join("library.json");
            let json = format!(
                r#"{{"Version":{version},"Profiles":[],"LocalGames":[]}}"#
            );
            fs::write(&path, &json).unwrap();

            let err = load_from(&path).unwrap_err();
            assert!(
                err.to_string().contains("Unsupported library version"),
                "{err}"
            );
            assert!(matches!(
                err,
                Error::UnsupportedVersion { version: v, .. } if v == version
            ));
            assert_eq!(fs::read_to_string(&path).unwrap(), json);
        }
    }

    #[test]
    fn local_entries_roundtrip_with_default_running_exe() {
        let dir = TempDir::new("local");
        let path = dir.path().join("library.json");
        let store = LibraryStore {
            profiles: vec![PrefixProfile {
                id: "profile-id".into(),
                label: "Shared prefix".into(),
                prefix_root: "/tmp/flingtests/prefix".into(),
                proton_dir: "/tmp/flingtests/GE-Proton 10 25".into(),
                owned: false,
            }],
            local_games: vec![LocalGame {
                id: "game-id".into(),
                name: "Manual Game".into(),
                game_exe: "/games/Manual/game.exe".into(),
                running_exe: String::new(),
                profile_id: "profile-id".into(),
            }],
            ..LibraryStore::default()
        };

        save_to(&path, &store).unwrap();
        let loaded = load_from(&path).unwrap();

        let profile = &loaded.profiles[0];
        let game = &loaded.local_games[0];
        assert_eq!(profile.label, "Shared prefix");
        assert_eq!(game.id, "game-id");
        assert_eq!(game.profile_id, "profile-id");
        assert_eq!(game.running_exe, "");
        assert_eq!(loaded, store);
    }

    #[test]
    fn save_roundtrips_atomically_and_overwrites() {
        let dir = TempDir::new("save");
        let path = dir.path().join("library.json");
        let profile = PrefixProfile {
            id: "p".into(),
            label: "One".into(),
            prefix_root: "/tmp/flingtests/prefix".into(),
            proton_dir: "/tmp/flingtests/proton".into(),
            owned: false,
        };
        let store = LibraryStore {
            profiles: vec![profile.clone()],
            ..LibraryStore::default()
        };
        save_to(&path, &store).unwrap();
        assert!(!PathBuf::from(format!("{}.tmp", path.display())).exists());
        assert_eq!(load_from(&path).unwrap().profiles[0].label, "One");

        let renamed = LibraryStore {
            profiles: vec![PrefixProfile {
                label: "Two".into(),
                ..profile
            }],
            ..LibraryStore::default()
        };
        save_to(&path, &renamed).unwrap();
        assert!(!PathBuf::from(format!("{}.tmp", path.display())).exists());
        assert_eq!(load_from(&path).unwrap().profiles[0].label, "Two");
    }

    #[test]
    fn save_creates_missing_parent_directories() {
        let dir = TempDir::new("parents");
        let path = dir.path().join("nested").join("config").join("library.json");
        save_to(&path, &LibraryStore::default()).unwrap();
        assert!(path.is_file());
        assert_eq!(load_from(&path).unwrap(), LibraryStore::default());
    }

    #[test]
    fn xdg_resolution_prefers_non_whitespace_env_then_home() {
        assert_eq!(
            resolve_xdg_root(Some("/xdg"), Some(Path::new("/home/u")), ".config"),
            PathBuf::from("/xdg")
        );
        assert_eq!(
            resolve_xdg_root(Some("   "), Some(Path::new("/home/u")), ".config"),
            PathBuf::from("/home/u/.config")
        );
        assert_eq!(
            resolve_xdg_root(None, Some(Path::new("/home/u")), ".local/share"),
            PathBuf::from("/home/u/.local/share")
        );
    }

    #[test]
    fn owned_prefix_root_is_under_data_dir_with_profile_id() {
        let id = "00000000-0000-0000-0000-000000000000";
        assert_eq!(
            owned_prefix_root_in(Path::new("/data/fling-launcher"), id),
            PathBuf::from("/data/fling-launcher/prefixes").join(id)
        );
    }

    #[test]
    fn canonical_prefix_identity_resolves_existing_dirs_only() {
        let dir = TempDir::new("canonical");
        let real = dir.path().join("prefix");
        fs::create_dir_all(&real).unwrap();
        let link = dir.path().join("link");
        std::os::unix::fs::symlink(&real, &link).unwrap();

        let expected = fs::canonicalize(&real).unwrap().to_string_lossy().into_owned();
        assert_eq!(
            canonical_prefix_identity(&real.to_string_lossy()),
            Some(expected.clone())
        );
        assert_eq!(
            canonical_prefix_identity(&link.to_string_lossy()),
            Some(expected)
        );
        assert_eq!(
            canonical_prefix_identity(&format!("{}/", real.to_string_lossy())),
            Some(fs::canonicalize(&real).unwrap().to_string_lossy().into_owned())
        );
        assert_eq!(
            canonical_prefix_identity(dir.path().join("missing").to_string_lossy().as_ref()),
            None
        );
        assert_eq!(canonical_prefix_identity("   "), None);
        assert_eq!(canonical_prefix_identity(""), None);
    }
}
