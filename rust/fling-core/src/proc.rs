//! Canonical prefix identity (device/inode) and Wine process scanning. No fallbacks:
//! ambiguous or vanished servers are rejected, never guessed. Raw /proc contents are never logged.

use std::fmt;
use std::fs;
use std::os::unix::fs::MetadataExt;
use std::path::Path;

use crate::model::{LocalGame, PrefixProfile, SteamGame};

/// A same-user wineserver matched to a canonical prefix and a concrete Proton directory.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct RunningTarget {
    pub prefix_canonical: String,
    pub proton_dir: String,
    pub wineserver_pid: i32,
    /// Steam AppID when the wineserver runs under a Steam compatdata (env SteamAppId).
    pub steam_app_id: Option<u32>,
}

/// Process snapshot seam for tests: (pid, comm, WINEPREFIX, STEAM_COMPAT_DATA_PATH,
/// SteamAppId, exe-mappings). When set, /proc scans read this instead of the real process list.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct FakeProcEntry {
    pub pid: i32,
    pub comm: String,
    pub wine_prefix: String,
    pub steam_compat_data: String,
    pub steam_app_id: String,
    pub exe_mappings: Vec<String>,
}

/// Resolution failure with the exact user-facing message.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ResolveError(pub String);

impl fmt::Display for ResolveError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(&self.0)
    }
}

impl std::error::Error for ResolveError {}

pub type Error = ResolveError;

#[cfg(test)]
pub(crate) mod fake {
    use super::FakeProcEntry;
    use std::cell::RefCell;
    use std::sync::{Mutex, MutexGuard};

    // Per-thread so parallel tests in the crate cannot disturb each other's snapshot.
    std::thread_local! {
        static FAKE_PROCESSES: RefCell<Option<Vec<FakeProcEntry>>> = const { RefCell::new(None) };
        static FAKE_PROTON_ROOT: RefCell<String> = const { RefCell::new(String::new()) };
    }

    static TEST_LOCK: Mutex<()> = Mutex::new(());

    pub(crate) fn set_fake_processes(entries: Vec<FakeProcEntry>) {
        FAKE_PROCESSES.with(|cell| *cell.borrow_mut() = Some(entries));
    }

    pub(crate) fn clear_fake_processes() {
        FAKE_PROCESSES.with(|cell| *cell.borrow_mut() = None);
    }

    pub(crate) fn set_fake_proton_root(root: &str) {
        FAKE_PROTON_ROOT.with(|cell| *cell.borrow_mut() = root.to_string());
    }

    pub(crate) fn clear_fake_proton_root() {
        FAKE_PROTON_ROOT.with(|cell| cell.borrow_mut().clear());
    }

    /// Serializes tests that mutate fake /proc state (kept for peer tests using the seam).
    pub(crate) fn fake_test_lock() -> MutexGuard<'static, ()> {
        TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner())
    }

    pub(crate) fn fake_processes() -> Option<Vec<FakeProcEntry>> {
        FAKE_PROCESSES.with(|cell| cell.borrow().clone())
    }

    pub(crate) fn fake_proton_root() -> String {
        FAKE_PROTON_ROOT.with(|cell| cell.borrow().clone())
    }
}

#[cfg(test)]
#[allow(unused_imports)]
pub(crate) use fake::{
    clear_fake_processes, clear_fake_proton_root, fake_test_lock, set_fake_processes,
    set_fake_proton_root,
};

#[cfg(not(test))]
mod fake {
    use super::FakeProcEntry;

    pub(crate) fn fake_processes() -> Option<Vec<FakeProcEntry>> {
        None
    }

    pub(crate) fn fake_proton_root() -> String {
        String::new()
    }
}

/// device:inode of a path, or None when absent.
pub fn file_identity(path: &str) -> Option<(i64, i64)> {
    let meta = fs::metadata(path).ok()?;
    Some((meta.dev() as i64, meta.ino() as i64))
}

fn file_uid(path: &str) -> Option<u32> {
    fs::metadata(path).ok().map(|m| m.uid())
}

/// Canonical (realpath-resolved, trailing-slash-trimmed, existing) directory string, or None.
pub fn canonical(path: &str) -> Option<String> {
    if path.trim().is_empty() {
        return None;
    }
    let p = Path::new(path);
    if !p.is_dir() {
        return None;
    }
    let resolved = fs::canonicalize(p).ok()?;
    Some(trim_trailing_separator(&resolved.to_string_lossy()))
}

fn trim_trailing_separator(path: &str) -> String {
    if path.len() <= 1 {
        return path.to_string();
    }
    path.trim_end_matches('/').to_string()
}

/// Normalized absolute path without resolving symlinks (C# `Path.GetFullPath`).
pub fn full_path(path: &str) -> String {
    std::path::absolute(path)
        .map(|p| p.to_string_lossy().into_owned())
        .unwrap_or_else(|_| path.to_string())
}

fn canonical_directory(directory: &str) -> String {
    let full = full_path(directory);
    if full.len() > 1 {
        full.trim_end_matches('/').to_string()
    } else {
        full
    }
}

pub fn current_uid() -> u32 {
    file_uid("/proc/self").unwrap_or(0)
}

pub fn list_processes() -> Vec<(i32, String)> {
    if let Some(fakes) = fake::fake_processes() {
        return fakes.into_iter().map(|f| (f.pid, f.comm)).collect();
    }
    let mut result = Vec::new();
    let Ok(entries) = fs::read_dir("/proc") else {
        return result;
    };
    for entry in entries.flatten() {
        let name = entry.file_name();
        let Some(name) = name.to_str() else {
            continue;
        };
        let Ok(pid) = name.parse::<i32>() else {
            continue;
        };
        let comm_path = entry.path().join("comm");
        if let Ok(comm) = fs::read_to_string(comm_path) {
            result.push((pid, comm.trim_end_matches('\n').to_string()));
        }
    }
    result
}

/// Reads `/proc/<pid>/environ`; returns only WINEPREFIX, STEAM_COMPAT_DATA_PATH, SteamAppId.
pub fn read_wine_env(pid: i32) -> Option<(String, String, String)> {
    if let Some(fakes) = fake::fake_processes() {
        if let Some(f) = fakes.iter().find(|f| f.pid == pid) {
            return Some((
                f.wine_prefix.clone(),
                f.steam_compat_data.clone(),
                f.steam_app_id.clone(),
            ));
        }
    }
    let bytes = fs::read(format!("/proc/{pid}/environ")).ok()?;
    let text = String::from_utf8_lossy(&bytes);
    let (mut wine_prefix, mut compat, mut app_id) = (None, None, None);
    for entry in text.split('\0') {
        let Some(eq) = entry.find('=') else {
            continue;
        };
        if eq == 0 {
            continue;
        }
        let key = &entry[..eq];
        let value = &entry[eq + 1..];
        match key {
            "WINEPREFIX" => wine_prefix = Some(value.to_string()),
            "STEAM_COMPAT_DATA_PATH" => compat = Some(value.to_string()),
            "SteamAppId" => app_id = Some(value.to_string()),
            _ => {}
        }
    }
    Some((
        wine_prefix.unwrap_or_default(),
        compat.unwrap_or_default(),
        app_id.unwrap_or_default(),
    ))
}

/// Same-user wineservers: `/proc/<pid>/exe` link target. Only names `wineserver`.
pub fn list_wine_servers() -> Vec<(i32, String)> {
    if let Some(fakes) = fake::fake_processes() {
        return fakes
            .into_iter()
            .filter(|f| f.comm == "wineserver")
            .map(|f| (f.pid, format!("/proc/{}/exe", f.pid)))
            .collect();
    }
    let uid = current_uid();
    let mut servers = Vec::new();
    for (pid, name) in list_processes() {
        if name != "wineserver" {
            continue;
        }
        if file_uid(&format!("/proc/{pid}")) != Some(uid) {
            continue;
        }
        if let Ok(target) = fs::read_link(format!("/proc/{pid}/exe")) {
            let target = target.to_string_lossy().into_owned();
            if !target.is_empty() {
                servers.push((pid, target));
            }
        }
    }
    servers
}

/// `/proc/<pid>/exe` identity for the wineserver executable check.
pub fn exe_identity(pid: i32) -> Option<(i64, i64)> {
    if let Some(fakes) = fake::fake_processes() {
        if fakes.iter().any(|f| f.pid == pid) {
            let root = fake::fake_proton_root();
            return file_identity(&format!("{root}/files/bin/wineserver"));
        }
    }
    file_identity(&format!("/proc/{pid}/exe"))
}

/// The wineserver socket the process sees inside its namespace:
/// `/proc/<pid>/root/tmp/.wine-<uid>/server-<dev:x>-<ino:x>/socket`. Returns the host path when it exists.
pub fn wineserver_socket_path(pid: i32, prefix_canonical: &str) -> Option<String> {
    let (dev, ino) = file_identity(prefix_canonical)?;
    Some(wineserver_socket_path_for(pid, dev, ino, current_uid()))
        .filter(|p| exists_non_directory(Path::new(p)))
}

/// Mirrors .NET `File.Exists` on Unix: stat succeeds and the path is not a directory
/// (true for regular files, symlinks to non-directories, and Unix domain sockets).
fn exists_non_directory(path: &Path) -> bool {
    fs::metadata(path)
        .map(|m| !m.is_dir())
        .unwrap_or(false)
}

pub(crate) fn wineserver_socket_path_for(pid: i32, dev: i64, ino: i64, uid: u32) -> String {
    format!("/proc/{pid}/root/tmp/.wine-{uid}/server-{dev:x}-{ino:x}/socket")
}

/// Whether `/proc/<pid>/maps` maps a Windows EXE from inside `directory` (canonical path under it).
pub fn maps_executable_under(pid: i32, directory: &str) -> bool {
    let canonical = canonical(directory).unwrap_or_else(|| canonical_directory(directory));
    let prefix = format!("{canonical}/");
    maps_exe(pid, |path| full_path(path).starts_with(&prefix))
}

/// Whether `/proc/<pid>/maps` maps a Windows EXE at exactly `exe_path` (canonical path match).
pub fn maps_executable(pid: i32, exe_path: &str) -> bool {
    let canonical = full_path(exe_path);
    maps_exe(pid, |path| full_path(path) == canonical)
}

/// Pathname field of a `/proc/<pid>/maps` line (fields are space-separated; the
/// pathname itself may contain spaces). None when the line has no pathname.
pub fn maps_path_name(line: &str) -> Option<String> {
    let chars: Vec<char> = line.chars().collect();
    let mut idx = 0usize;
    for _ in 0..5 {
        while idx < chars.len() && !chars[idx].is_whitespace() {
            idx += 1;
        }
        if idx >= chars.len() {
            return None;
        }
        while idx < chars.len() && chars[idx].is_whitespace() {
            idx += 1;
        }
    }
    if idx < chars.len() {
        let rest: String = chars[idx..].iter().collect();
        Some(rest.trim_end().to_string())
    } else {
        None
    }
}

fn maps_exe(pid: i32, predicate: impl Fn(&str) -> bool) -> bool {
    if let Some(fakes) = fake::fake_processes() {
        if let Some(f) = fakes.iter().find(|f| f.pid == pid) {
            return f.exe_mappings.iter().any(|m| {
                m.to_ascii_lowercase().ends_with(".exe") && predicate(m)
            });
        }
    }
    let Ok(content) = fs::read_to_string(format!("/proc/{pid}/maps")) else {
        return false;
    };
    for line in content.lines() {
        let Some(path) = maps_path_name(line) else {
            continue;
        };
        if path.is_empty() || !path.starts_with('/') {
            continue;
        }
        if !path.to_ascii_lowercase().ends_with(".exe") {
            continue;
        }
        if predicate(&path) {
            return true;
        }
    }
    false
}

/// Resolves a live native Windows Steam game by checking for a running process inside its install directory.
pub fn resolve_windows_steam(game: &SteamGame) -> Result<RunningTarget, ResolveError> {
    let pid = crate::winproc::find_running_process_under(&game.install_dir).ok_or_else(|| {
        ResolveError(format!(
            "Start {} in Steam first: no running game process found in its install directory.",
            game.name
        ))
    })?;
    Ok(RunningTarget {
        prefix_canonical: game.install_dir.clone(),
        proton_dir: String::new(),
        wineserver_pid: pid,
        steam_app_id: Some(game.app_id),
    })
}

/// Resolves a live native Windows local game by matching its executable (or running alias).
pub fn resolve_windows_local(game: &LocalGame) -> Result<RunningTarget, ResolveError> {
    let exes: Vec<&str> = if game.running_exe.trim().is_empty() {
        vec![game.game_exe.as_str()]
    } else {
        vec![game.running_exe.as_str(), game.game_exe.as_str()]
    };
    let pid = crate::winproc::find_running_exe(exes).ok_or_else(|| {
        ResolveError(format!(
            "Start {} first: its executable is not currently running.",
            game.name
        ))
    })?;
    let prefix = Path::new(&game.game_exe)
        .parent()
        .map(|p| p.to_string_lossy().into_owned())
        .unwrap_or_default();
    Ok(RunningTarget {
        prefix_canonical: prefix,
        proton_dir: String::new(),
        wineserver_pid: pid,
        steam_app_id: None,
    })
}

/// Resolves the running target for a Steam game: exact AppID, standard compatdata prefix,
/// matching Proton runner executable identity, a same-prefix Wine process with an .exe mapped
/// from the game's install directory, and the socket the wineserver sees matching the host prefix.
pub fn resolve_steam(game: &SteamGame) -> Result<RunningTarget, ResolveError> {
    let pfx = Path::new(&game.compat_data).join("pfx");
    let prefix_canonical = canonical(&pfx.to_string_lossy())
        .ok_or_else(|| ResolveError("Steam compatdata prefix is not present on disk.".to_string()))?;
    let expected_proton = crate::prefix::proton_dir_from_config_info(&game.compat_data)
        .ok_or_else(|| {
            ResolveError(
                "Could not determine the active Proton build from config_info; launch the game once with Proton, then refresh."
                    .to_string(),
            )
        })?;
    resolve(
        &prefix_canonical,
        Some(&game.app_id.to_string()),
        Some(&game.install_dir),
        None,
        Some(&expected_proton),
    )
}

/// Resolves the running target for a local game: profile prefix identity, matching runner,
/// and a Windows process for the selected executable (or running EXE) in that prefix.
pub fn resolve_local(
    game: &LocalGame,
    profile: &PrefixProfile,
) -> Result<RunningTarget, ResolveError> {
    let prefix_canonical = canonical(&profile.prefix_root).ok_or_else(|| {
        ResolveError("The profile's prefix is not present on disk.".to_string())
    })?;
    let running_exe = if game.running_exe.trim().is_empty() {
        game.game_exe.clone()
    } else {
        game.running_exe.clone()
    };
    let exes = [running_exe, game.game_exe.clone()];
    resolve(
        &prefix_canonical,
        None,
        None,
        Some(&exes),
        Some(&profile.proton_dir),
    )
}

fn resolve(
    prefix_canonical: &str,
    steam_app_id: Option<&str>,
    install_dir: Option<&str>,
    local_exes: Option<&[String]>,
    proton_dir: Option<&str>,
) -> Result<RunningTarget, ResolveError> {
    let prefix_identity = file_identity(prefix_canonical)
        .ok_or_else(|| ResolveError("Prefix vanished while resolving.".to_string()))?;
    let servers = list_wine_servers();
    if servers.is_empty() {
        return Err(ResolveError(
            "Start the selected game in this prefix: no wineserver is running.".to_string(),
        ));
    }
    let mut candidates: Vec<RunningTarget> = Vec::new();
    for (pid, _) in servers {
        let Some((wine_prefix, compat, app_id)) = read_wine_env(pid) else {
            continue; // raced away
        };
        // Canonical prefix match through either WINEPREFIX or STEAM_COMPAT_DATA_PATH/pfx.
        let claimed_prefix = if !compat.is_empty() {
            canonical(&Path::new(&compat).join("pfx").to_string_lossy())
        } else {
            canonical(&wine_prefix)
        };
        let Some(claimed_prefix) = claimed_prefix else {
            continue;
        };
        if file_identity(&claimed_prefix) != Some(prefix_identity) {
            continue;
        }
        // Server identity: same device/inode as the host wineserver binary the profile expects.
        if !wineserver_matches_host(pid, proton_dir) {
            continue;
        }
        if let Some(expected_app_id) = steam_app_id {
            // Native Steam: exact AppID and the same socket the wineserver sees.
            if app_id != expected_app_id {
                continue;
            }
            if let Some(dir) = install_dir {
                if !prefix_runs_game_exe(prefix_identity, dir) {
                    continue;
                }
            }
            if wineserver_socket_path(pid, &claimed_prefix).is_none() {
                continue; // namespace/socket mismatch
            }
        }
        if let Some(exes) = local_exes {
            // Local: a Windows process for one of the selected executables in that prefix.
            // The wineserver itself never maps the game EXE (that lives in its client
            // processes), so scan the prefix's processes, not the server pid.
            if !prefix_runs_any_exe(prefix_identity, exes) {
                continue;
            }
        }
        let resolved_proton = match proton_dir {
            Some(dir) if !dir.trim().is_empty() => dir.to_string(),
            _ => proton_dir_from_env(&wine_prefix, &compat),
        };
        if resolved_proton.trim().is_empty() {
            continue;
        }
        let parsed_app_id = if !app_id.is_empty() {
            app_id.parse::<u32>().ok()
        } else {
            None
        };
        candidates.push(RunningTarget {
            prefix_canonical: claimed_prefix,
            proton_dir: resolved_proton,
            wineserver_pid: pid,
            steam_app_id: parsed_app_id,
        });
    }
    if candidates.is_empty() {
        // Occupied-prefix diagnosis: another program may be using it.
        return Err(ResolveError(
            "Start the selected game in this prefix.".to_string(),
        ));
    }
    if candidates.len() > 1 {
        return Err(ResolveError(
            "Ambiguous wineserver for this prefix; close others and retry.".to_string(),
        ));
    }
    Ok(candidates.remove(0))
}

fn wineserver_matches_host(pid: i32, proton_dir: Option<&str>) -> bool {
    let Some(proton_dir) = proton_dir else {
        return false;
    };
    if proton_dir.trim().is_empty() {
        return false;
    }
    let Some(server_identity) = exe_identity(pid) else {
        return false;
    };
    for candidate in proton_wineserver_candidates(proton_dir) {
        if file_identity(&candidate) == Some(server_identity) {
            return true;
        }
    }
    false
}

/// Wine server binary path expected inside an installed Proton directory.
pub fn proton_wineserver_path(proton_dir: &str) -> String {
    Path::new(proton_dir)
        .join("files")
        .join("bin")
        .join("wineserver")
        .to_string_lossy()
        .into_owned()
}

fn proton_wineserver_candidates(proton_dir: &str) -> [String; 2] {
    [
        proton_wineserver_path(proton_dir),
        Path::new(proton_dir)
            .join("dist")
            .join("bin")
            .join("wineserver")
            .to_string_lossy()
            .into_owned(),
    ]
}

fn proton_dir_from_env(wine_prefix: &str, compat: &str) -> String {
    // The concrete runner comes from the prefix's config_info line 2, not from a moving `latest` token.
    let root = if !compat.is_empty() {
        compat
    } else {
        wine_prefix
    };
    crate::prefix::proton_dir_from_config_info(root).unwrap_or_default()
}

/// Whether any process claiming this prefix (by device/inode) maps one of the selected executables exactly.
fn prefix_runs_any_exe(prefix_identity: (i64, i64), local_exes: &[String]) -> bool {
    let canonicals: Vec<String> = local_exes
        .iter()
        .filter(|e| !e.trim().is_empty())
        .map(|e| full_path(e.trim()))
        .collect();
    for (other_pid, _) in list_processes() {
        if !process_claims_prefix(other_pid, prefix_identity) {
            continue;
        }
        for exe in &canonicals {
            if maps_executable(other_pid, exe) {
                return true;
            }
        }
    }
    false
}

fn process_claims_prefix(pid: i32, prefix_identity: (i64, i64)) -> bool {
    let Some((wine_prefix, compat, _)) = read_wine_env(pid) else {
        return false;
    };
    let claimed = if !compat.is_empty() {
        canonical(&Path::new(&compat).join("pfx").to_string_lossy())
    } else {
        canonical(&wine_prefix)
    };
    claimed
        .and_then(|p| file_identity(&p))
        .map(|id| id == prefix_identity)
        .unwrap_or(false)
}

/// Whether any process claiming the prefix of this wineserver maps an .exe from the
/// game's install directory (game processes are the server's clients, not the server itself).
fn prefix_runs_game_exe(prefix_identity: (i64, i64), install_dir: &str) -> bool {
    for (other_pid, _) in list_processes() {
        if !process_claims_prefix(other_pid, prefix_identity) {
            continue;
        }
        if maps_executable_under(other_pid, install_dir) {
            return true;
        }
    }
    false
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::path::PathBuf;
    use std::sync::atomic::{AtomicU32, Ordering};

    static COUNTER: AtomicU32 = AtomicU32::new(0);

    struct TestFixture {
        root: PathBuf,
        prefix: PathBuf,
        game_exe: PathBuf,
        proton_dir: PathBuf,
        _guard: std::sync::MutexGuard<'static, ()>,
    }

    impl TestFixture {
        fn new() -> Self {
            let guard = fake::fake_test_lock();
            fake::clear_fake_processes();
            fake::clear_fake_proton_root();
            let n = COUNTER.fetch_add(1, Ordering::SeqCst);
            let root = std::env::temp_dir().join(format!(
                "fling-rust-tests-proc-{}-{n}",
                std::process::id()
            ));
            let prefix = root.join("pfx");
            let game_exe = root.join("game").join("play.exe");
            let proton_dir = root.join("proton");
            fs::create_dir_all(&prefix).unwrap();
            fs::create_dir_all(game_exe.parent().unwrap()).unwrap();
            fs::create_dir_all(proton_dir.join("files").join("bin")).unwrap();
            fs::write(&game_exe, "x").unwrap();
            fs::write(proton_dir.join("files").join("bin").join("wineserver"), "x").unwrap();
            fake::set_fake_proton_root(proton_dir.to_str().unwrap());
            TestFixture {
                root,
                prefix,
                game_exe,
                proton_dir,
                _guard: guard,
            }
        }

        fn game(&self) -> LocalGame {
            LocalGame {
                id: "game-id".to_string(),
                name: "G".to_string(),
                game_exe: self.game_exe.to_string_lossy().into_owned(),
                running_exe: String::new(),
                profile_id: "profile-id".to_string(),
            }
        }

        fn profile(&self) -> PrefixProfile {
            PrefixProfile {
                id: "profile-id".to_string(),
                label: "P".to_string(),
                prefix_root: self.prefix.to_string_lossy().into_owned(),
                proton_dir: self.proton_dir.to_string_lossy().into_owned(),
                owned: true,
            }
        }
    }

    impl Drop for TestFixture {
        fn drop(&mut self) {
            fake::clear_fake_processes();
            fake::clear_fake_proton_root();
            let _ = fs::remove_dir_all(&self.root);
        }
    }

    fn entry(
        pid: i32,
        comm: &str,
        wine_prefix: &Path,
        exe_mappings: Vec<String>,
    ) -> FakeProcEntry {
        FakeProcEntry {
            pid,
            comm: comm.to_string(),
            wine_prefix: wine_prefix.to_string_lossy().into_owned(),
            steam_compat_data: String::new(),
            steam_app_id: String::new(),
            exe_mappings,
        }
    }

    #[test]
    fn wineserver_without_exe_mapping_but_client_process_mapping_resolves() {
        let fx = TestFixture::new();
        fake::set_fake_processes(vec![
            entry(101, "wineserver", &fx.prefix, vec![]),
            entry(
                102,
                "game.exe",
                &fx.prefix,
                vec![fx.game_exe.to_string_lossy().into_owned()],
            ),
        ]);
        let target = resolve_local(&fx.game(), &fx.profile()).unwrap();
        assert_eq!(target.wineserver_pid, 101);
        assert_eq!(target.prefix_canonical, fx.prefix.to_string_lossy());
        assert_eq!(target.proton_dir, fx.proton_dir.to_string_lossy());
    }

    #[test]
    fn wineserver_without_exe_and_no_client_mapping_is_rejected() {
        let fx = TestFixture::new();
        fake::set_fake_processes(vec![
            entry(101, "wineserver", &fx.prefix, vec![]),
            entry(102, "game.exe", &fx.prefix, vec![]),
        ]);
        let err = resolve_local(&fx.game(), &fx.profile()).unwrap_err();
        assert!(err.to_string().contains("Start the selected game"));
    }

    #[test]
    fn client_in_a_different_prefix_does_not_count() {
        let fx = TestFixture::new();
        fake::set_fake_processes(vec![
            entry(101, "wineserver", &fx.prefix, vec![]),
            entry(
                103,
                "game.exe",
                Path::new("/tmp/other-prefix"),
                vec![fx.game_exe.to_string_lossy().into_owned()],
            ),
        ]);
        assert!(resolve_local(&fx.game(), &fx.profile()).is_err());
    }

    #[test]
    fn maps_executable_under_matches_exe_inside_directory_and_exact_match_is_separate() {
        let fx = TestFixture::new();
        let game_dir = fx.game_exe.parent().unwrap();
        fake::set_fake_processes(vec![entry(
            201,
            "game.exe",
            Path::new(""),
            vec![fx.game_exe.to_string_lossy().into_owned()],
        )]);
        assert!(maps_executable_under(201, game_dir.to_str().unwrap()));
        assert!(!maps_executable_under(201, fx.prefix.to_str().unwrap()));
        assert!(maps_executable(201, fx.game_exe.to_str().unwrap()));
        assert!(!maps_executable(
            201,
            game_dir.join("other.exe").to_str().unwrap()
        ));
    }

    #[test]
    fn maps_path_name_parses_space_separated_fields_and_path_with_spaces() {
        let line = "140000000-140001000 r--p 00000000 00:30 2651117                          /home/u/My Game/Game.exe\n";
        assert_eq!(
            maps_path_name(line).as_deref(),
            Some("/home/u/My Game/Game.exe")
        );
    }

    #[test]
    fn running_exe_alias_matches_when_set() {
        let fx = TestFixture::new();
        let alias = fx.prefix.parent().unwrap().join("launcher.exe");
        fs::write(&alias, "x").unwrap();
        let game = LocalGame {
            running_exe: alias.to_string_lossy().into_owned(),
            ..fx.game()
        };
        fake::set_fake_processes(vec![
            entry(101, "wineserver", &fx.prefix, vec![]),
            entry(
                102,
                "launcher.exe",
                &fx.prefix,
                vec![alias.to_string_lossy().into_owned()],
            ),
        ]);
        let target = resolve_local(&game, &fx.profile()).unwrap();
        assert_eq!(target.wineserver_pid, 101);
    }

    #[test]
    fn client_with_trailing_slash_or_symlinked_prefix_still_resolves() {
        let fx = TestFixture::new();
        let link = fx.prefix.parent().unwrap().join("pfx-link");
        std::os::unix::fs::symlink(&fx.prefix, &link).unwrap();
        let trailing = format!("{}/", fx.prefix.to_string_lossy());
        let link_trailing = format!("{}/", link.to_string_lossy());
        let mut server = entry(101, "wineserver", &fx.prefix, vec![]);
        server.wine_prefix = trailing;
        let mut client = entry(
            102,
            "game.exe",
            Path::new(""),
            vec![fx.game_exe.to_string_lossy().into_owned()],
        );
        client.wine_prefix = link_trailing;
        fake::set_fake_processes(vec![server, client]);

        let target = resolve_local(&fx.game(), &fx.profile()).unwrap();
        assert_eq!(target.wineserver_pid, 101);
        assert_eq!(target.prefix_canonical, fx.prefix.to_string_lossy());
    }

    #[test]
    fn complimentary_client_compatdata_prefix_matches() {
        let fx = TestFixture::new();
        let compat = fx.prefix.parent().unwrap();
        let mut server = entry(101, "wineserver", &fx.prefix, vec![]);
        server.steam_compat_data = compat.to_string_lossy().into_owned();
        let mut client = entry(
            102,
            "game.exe",
            Path::new(""),
            vec![fx.game_exe.to_string_lossy().into_owned()],
        );
        client.steam_compat_data = compat.to_string_lossy().into_owned();
        fake::set_fake_processes(vec![server, client]);

        let target = resolve_local(&fx.game(), &fx.profile()).unwrap();
        assert_eq!(target.prefix_canonical, fx.prefix.to_string_lossy());
    }

    #[test]
    fn ambiguous_wineservers_are_rejected() {
        let fx = TestFixture::new();
        fake::set_fake_processes(vec![
            entry(101, "wineserver", &fx.prefix, vec![]),
            entry(104, "wineserver", &fx.prefix, vec![]),
            entry(
                102,
                "game.exe",
                &fx.prefix,
                vec![fx.game_exe.to_string_lossy().into_owned()],
            ),
        ]);
        let err = resolve_local(&fx.game(), &fx.profile()).unwrap_err();
        assert!(err.to_string().contains("Ambiguous wineserver"));
    }

    #[test]
    fn vanished_prefix_is_rejected() {
        let fx = TestFixture::new();
        let mut profile = fx.profile();
        profile.prefix_root = fx.root.join("missing").to_string_lossy().into_owned();
        let err = resolve_local(&fx.game(), &profile).unwrap_err();
        assert!(err.to_string().contains("not present on disk"));
    }

    #[test]
    fn wineserver_socket_path_formula_is_exact() {
        let path = wineserver_socket_path_for(4242, 0x8, 0x1a2b, 1000);
        assert_eq!(
            path,
            "/proc/4242/root/tmp/.wine-1000/server-8-1a2b/socket"
        );
    }

    #[test]
    fn exists_non_directory_accepts_unix_sockets_and_rejects_directories() {
        let fx = TestFixture::new();
        let socket_path = fx.root.join("socket");
        let _listener = std::os::unix::net::UnixListener::bind(&socket_path).unwrap();
        assert!(exists_non_directory(&socket_path));
        assert!(exists_non_directory(&fx.game_exe));
        assert!(!exists_non_directory(&fx.root));
        assert!(!exists_non_directory(&fx.root.join("missing")));
    }

    #[test]
    fn read_wine_env_and_process_listing_use_fake_snapshot() {
        let fx = TestFixture::new();
        let mut e = entry(55, "wineserver", &fx.prefix, vec![]);
        e.steam_compat_data = "/compat/data".to_string();
        e.steam_app_id = "1332010".to_string();
        fake::set_fake_processes(vec![e]);
        assert_eq!(list_processes(), vec![(55, "wineserver".to_string())]);
        assert_eq!(list_wine_servers(), vec![(55, "/proc/55/exe".to_string())]);
        assert_eq!(
            read_wine_env(55),
            Some((
                fx.prefix.to_string_lossy().into_owned(),
                "/compat/data".to_string(),
                "1332010".to_string()
            ))
        );
    }

    #[test]
    fn canonical_trims_trailing_separator_and_rejects_missing() {
        let fx = TestFixture::new();
        assert_eq!(
            canonical(&format!("{}/", fx.prefix.to_string_lossy())).as_deref(),
            Some(fx.prefix.to_string_lossy().as_ref())
        );
        assert!(canonical(&fx.root.join("nope").to_string_lossy()).is_none());
        assert!(canonical("   ").is_none());
    }

    #[test]
    fn resolve_steam_rejects_missing_compatdata_prefix() {
        let fx = TestFixture::new();
        let game = SteamGame {
            app_id: 1332010,
            name: "Stray".to_string(),
            install_dir: "/steamapps/common/Stray".to_string(),
            steam_root: "/steam".to_string(),
            compat_data: fx.root.join("missing-compat").to_string_lossy().into_owned(),
        };
        let err = resolve_steam(&game).unwrap_err();
        assert_eq!(err.to_string(), "Steam compatdata prefix is not present on disk.");
    }
}
