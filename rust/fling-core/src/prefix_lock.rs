//! Advisory lock registry: one file per canonical prefix (device/inode keyed once present)
//! plus one per app-owned profile GUID. Serialized mutations; per-prefix checks dispatch under lock.

use std::fmt;
use std::fs::{self, File, OpenOptions};
use std::io;
use std::path::{Path, PathBuf};

use crate::proc;

pub use crate::proc::RunningTarget;

/// Lock acquisition failure. `Busy` carries the same message C# surfaces when another
/// operation holds the lock; `PrefixMissing` reports a vanished prefix.
#[derive(Debug)]
pub enum PrefixLockError {
    Busy,
    PrefixMissing(String),
    Io(io::Error),
}

impl fmt::Display for PrefixLockError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            PrefixLockError::Busy => f.write_str(
                "Another operation is already using this prefix; wait for it to finish and retry.",
            ),
            PrefixLockError::PrefixMissing(prefix) => {
                write!(f, "Prefix '{prefix}' no longer exists.")
            }
            PrefixLockError::Io(e) => write!(f, "{e}"),
        }
    }
}

impl std::error::Error for PrefixLockError {
    fn source(&self) -> Option<&(dyn std::error::Error + 'static)> {
        match self {
            PrefixLockError::Io(e) => Some(e),
            _ => None,
        }
    }
}

pub type Error = PrefixLockError;

/// Held advisory lock; releasing the guard (drop) closes the file and unlocks it.
#[derive(Debug)]
pub struct LockGuard {
    file: File,
}

impl Drop for LockGuard {
    fn drop(&mut self) {
        let _ = self.file.unlock();
    }
}

#[cfg(test)]
std::thread_local! {
    static TEST_STATE_DIR: std::cell::RefCell<Option<PathBuf>> =
        const { std::cell::RefCell::new(None) };
}

#[cfg(test)]
pub(crate) fn set_test_state_dir(dir: Option<PathBuf>) {
    TEST_STATE_DIR.with(|cell| *cell.borrow_mut() = dir);
}

fn state_directory() -> Result<PathBuf, PrefixLockError> {
    #[cfg(test)]
    {
        let override_dir = TEST_STATE_DIR.with(|cell| cell.borrow().clone());
        if let Some(dir) = override_dir {
            fs::create_dir_all(&dir).map_err(PrefixLockError::Io)?;
            return Ok(dir);
        }
    }
    let xdg = std::env::var("XDG_STATE_HOME").ok();
    let dir = match xdg {
        Some(xdg) if !xdg.trim().is_empty() => PathBuf::from(xdg).join("fling-launcher"),
        _ => home_dir().join(".local").join("state").join("fling-launcher"),
    };
    fs::create_dir_all(&dir).map_err(PrefixLockError::Io)?;
    Ok(dir)
}

fn home_dir() -> PathBuf {
    std::env::var_os("HOME")
        .filter(|s| !s.is_empty())
        .map(PathBuf::from)
        .or_else(dirs::home_dir)
        .unwrap_or_default()
}

fn prefix_lock_file_in(dir: &Path, identity: (i64, i64)) -> PathBuf {
    dir.join(format!("prefix-{:x}-{:x}.lock", identity.0, identity.1))
}

fn profile_lock_file_in(dir: &Path, profile_id: &str) -> PathBuf {
    // C# formats the GUID with "N": 32 lowercase hex digits, no dashes.
    let normalized = profile_id.replace('-', "").to_ascii_lowercase();
    dir.join(format!("profile-{normalized}.lock"))
}

/// Opens a lock file exclusively: advisory serialization by file identity.
/// The returned handle must be dropped when the mutation finishes.
fn open_exclusive(path: &Path) -> Result<LockGuard, PrefixLockError> {
    let file = match OpenOptions::new()
        .create(true)
        .read(true)
        .write(true)
        .truncate(false)
        .open(path)
    {
        Ok(f) => f,
        Err(e) if e.kind() == io::ErrorKind::PermissionDenied => {
            return Err(PrefixLockError::Io(e));
        }
        Err(_) => return Err(PrefixLockError::Busy),
    };
    match file.try_lock() {
        Ok(()) => Ok(LockGuard { file }),
        Err(_) => Err(PrefixLockError::Busy),
    }
}

/// Opens a lock file exclusively (FileShare.None): advisory serialization by file identity.
/// The returned handle must be dropped when the mutation finishes.
pub fn acquire_prefix(identity: (i64, i64)) -> Result<LockGuard, PrefixLockError> {
    let dir = state_directory()?;
    open_exclusive(&prefix_lock_file_in(&dir, identity))
}

pub fn acquire_profile(profile_id: &str) -> Result<LockGuard, PrefixLockError> {
    let dir = state_directory()?;
    open_exclusive(&profile_lock_file_in(&dir, profile_id))
}

/// Resolves a prefix directory to its identity lock, or errors when the prefix vanished.
pub fn acquire(prefix_canonical: &str) -> Result<LockGuard, PrefixLockError> {
    let id = proc::file_identity(prefix_canonical)
        .ok_or_else(|| PrefixLockError::PrefixMissing(prefix_canonical.to_string()))?;
    acquire_prefix(id)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::{AtomicU32, Ordering};

    static COUNTER: AtomicU32 = AtomicU32::new(0);

    struct DirFixture {
        dir: PathBuf,
    }

    impl DirFixture {
        fn new() -> Self {
            let n = COUNTER.fetch_add(1, Ordering::SeqCst);
            let dir = std::env::temp_dir().join(format!(
                "fling-rust-tests-lock-{}-{n}",
                std::process::id()
            ));
            fs::create_dir_all(&dir).unwrap();
            set_test_state_dir(Some(dir.clone()));
            DirFixture { dir }
        }
    }

    impl Drop for DirFixture {
        fn drop(&mut self) {
            set_test_state_dir(None);
            let _ = fs::remove_dir_all(&self.dir);
        }
    }

    #[test]
    fn lock_file_names_match_csharp_format() {
        let dir = Path::new("/state");
        assert_eq!(
            prefix_lock_file_in(dir, (0x8, 0x1a2b)),
            PathBuf::from("/state/prefix-8-1a2b.lock")
        );
        assert_eq!(
            profile_lock_file_in(dir, "A1B2C3D4-E5F6-4789-9ABC-DEF012345678"),
            PathBuf::from("/state/profile-a1b2c3d4e5f647899abcdef012345678.lock")
        );
    }

    #[test]
    fn second_acquire_is_rejected_until_guard_drops() {
        let _fx = DirFixture::new();
        let first = acquire_prefix((8, 0x1a2b)).unwrap();
        let err = acquire_prefix((8, 0x1a2b)).unwrap_err();
        assert!(matches!(err, PrefixLockError::Busy));
        assert_eq!(
            err.to_string(),
            "Another operation is already using this prefix; wait for it to finish and retry."
        );
        drop(first);
        let _second = acquire_prefix((8, 0x1a2b)).unwrap();
    }

    #[test]
    fn profile_lock_is_independent_of_prefix_locks() {
        let _fx = DirFixture::new();
        let _p = acquire_profile("A1B2C3D4-E5F6-4789-9ABC-DEF012345678").unwrap();
        let err = acquire_profile("a1b2c3d4-e5f6-4789-9abc-def012345678").unwrap_err();
        assert!(matches!(err, PrefixLockError::Busy));
        let _prefix = acquire_prefix((1, 2)).unwrap();
    }

    #[test]
    fn acquire_rejects_missing_prefix() {
        let _fx = DirFixture::new();
        let err = acquire("/definitely/not/here").unwrap_err();
        assert!(matches!(err, PrefixLockError::PrefixMissing(_)));
        assert!(err.to_string().contains("no longer exists"));
    }

    #[test]
    fn acquire_resolves_identity_from_existing_prefix() {
        let fx = DirFixture::new();
        let prefix = fx.dir.join("prefix");
        fs::create_dir_all(&prefix).unwrap();
        let guard = acquire(prefix.to_str().unwrap()).unwrap();
        let id = proc::file_identity(prefix.to_str().unwrap()).unwrap();
        let err = acquire_prefix(id).unwrap_err();
        assert!(matches!(err, PrefixLockError::Busy));
        drop(guard);
    }
}
