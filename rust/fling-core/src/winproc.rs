//! Port of `FlingLauncher.Core/Windows/WindowsProcess.cs`: native Windows process inspection and
//! registry reads, plus test seams so the path/runtime decision logic is deterministic without
//! Win32. Never invoked for Linux runtime queries.

use std::sync::{Mutex, MutexGuard};

use crate::proton::RuntimeStatus;

#[cfg(windows)]
const MIN_DOTNET_RELEASE: u32 = 528040; // .NET Framework 4.8

#[cfg(test)]
static TEST_LOCK: Mutex<()> = Mutex::new(());

/// Serializes tests that touch the Windows platform seams.
#[cfg(test)]
pub(crate) fn test_lock() -> MutexGuard<'static, ()> {
    TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner())
}

fn lock_unpoison<T>(m: &Mutex<T>) -> MutexGuard<'_, T> {
    m.lock().unwrap_or_else(|e| e.into_inner())
}

/// Test seams for process/runtime queries, compiled only into tests: release builds carry
/// no fake hooks (mirrors proc::fake).
#[cfg(test)]
pub(crate) mod fake {
    use super::{lock_unpoison, RuntimeStatus};
    use std::sync::Mutex;

    static FAKE_PROCESSES: Mutex<Option<Vec<(i32, String)>>> = Mutex::new(None);
    static FAKE_RUNTIME_STATUS: Mutex<Option<RuntimeStatus>> = Mutex::new(None);

    pub(crate) fn set_fake_processes(processes: Vec<(i32, String)>) {
        *lock_unpoison(&FAKE_PROCESSES) = Some(processes);
    }

    pub(crate) fn clear_fake_processes() {
        *lock_unpoison(&FAKE_PROCESSES) = None;
    }

    pub(crate) fn fake_processes() -> Option<Vec<(i32, String)>> {
        lock_unpoison(&FAKE_PROCESSES).clone()
    }

    pub(crate) fn set_fake_runtime_status(status: RuntimeStatus) {
        *lock_unpoison(&FAKE_RUNTIME_STATUS) = Some(status);
    }

    pub(crate) fn clear_fake_runtime_status() {
        *lock_unpoison(&FAKE_RUNTIME_STATUS) = None;
    }

    pub(crate) fn fake_runtime_status() -> Option<RuntimeStatus> {
        lock_unpoison(&FAKE_RUNTIME_STATUS).clone()
    }
}

/// Finds a running Windows process whose executable resides inside `install_dir`.
pub fn find_running_process_under(install_dir: &str) -> Option<i32> {
    let dir = normalize_win_dir(install_dir);
    if dir.is_empty() {
        return None;
    }
    let sep = std::path::MAIN_SEPARATOR;
    let prefix = if dir.ends_with(sep) {
        dir
    } else {
        format!("{dir}{sep}")
    };
    let prefix_lower = lowercase(&prefix);
    for (pid, exe_path) in enumerate_process_paths() {
        let normalized = normalize_win_path(&exe_path);
        if !lowercase(&normalized).ends_with(".exe") {
            continue;
        }
        if lowercase(&normalized).starts_with(&prefix_lower) {
            return Some(pid);
        }
    }
    None
}

/// Finds a running Windows process matching any of the given executable paths.
pub fn find_running_exe<I, S>(exe_paths: I) -> Option<i32>
where
    I: IntoIterator<Item = S>,
    S: AsRef<str>,
{
    let mut targets = std::collections::HashSet::new();
    for exe in exe_paths {
        let exe = exe.as_ref();
        if exe.trim().is_empty() {
            continue;
        }
        targets.insert(lowercase(&normalize_win_path(exe)));
    }
    if targets.is_empty() {
        return None;
    }
    for (pid, exe_path) in enumerate_process_paths() {
        if targets.contains(&lowercase(&normalize_win_path(&exe_path))) {
            return Some(pid);
        }
    }
    None
}

fn enumerate_process_paths() -> Vec<(i32, String)> {
    #[cfg(test)]
    if let Some(fakes) = fake::fake_processes() {
        return fakes;
    }
    #[cfg(windows)]
    {
        real_process_paths()
    }
    #[cfg(not(windows))]
    {
        Vec::new()
    }
}

/// Reads Steam installation directory from HKCU\Software\Valve\Steam\SteamPath on Windows.
pub fn read_steam_path_from_registry() -> Option<String> {
    #[cfg(not(windows))]
    {
        None
    }
    #[cfg(windows)]
    {
        const HKEY_CURRENT_USER: usize = 0x8000_0001;
        const KEY_READ: u32 = 0x0002_0019;
        let raw = read_reg_string(
            HKEY_CURRENT_USER,
            r"Software\Valve\Steam",
            "SteamPath",
            KEY_READ,
        )?;
        if raw.trim().is_empty() {
            return None;
        }
        Some(
            raw.chars()
                .map(|c| {
                    if c == '/' {
                        std::path::MAIN_SEPARATOR
                    } else {
                        c
                    }
                })
                .collect(),
        )
    }
}

/// Evaluates native Windows .NET Framework 4.8 and VC++ 2022 redistributable keys (read-only).
pub fn read_windows_runtime_status() -> RuntimeStatus {
    #[cfg(test)]
    if let Some(fake) = fake::fake_runtime_status() {
        return fake;
    }
    #[cfg(not(windows))]
    {
        RuntimeStatus {
            unknown: true,
            unknown_reason: Some("Not running on Windows.".to_string()),
            ..RuntimeStatus::default()
        }
    }
    #[cfg(windows)]
    {
        const HKEY_LOCAL_MACHINE: usize = 0x8000_0002;
        const KEY_READ: u32 = 0x0002_0019;
        const KEY_WOW64_64KEY: u32 = 0x0100;
        const KEY_WOW64_32KEY: u32 = 0x0200;
        let mut missing: Vec<String> = Vec::new();

        let net_key = r"SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full";
        let net64_install = read_reg_dword(
            HKEY_LOCAL_MACHINE,
            net_key,
            "Install",
            KEY_READ | KEY_WOW64_64KEY,
        );
        let net64_release = read_reg_dword(
            HKEY_LOCAL_MACHINE,
            net_key,
            "Release",
            KEY_READ | KEY_WOW64_64KEY,
        );
        if net64_install != Some(1) || net64_release.unwrap_or(0) < MIN_DOTNET_RELEASE {
            missing.push(".NET 4.8".to_string());
        }

        let net32_install = read_reg_dword(
            HKEY_LOCAL_MACHINE,
            net_key,
            "Install",
            KEY_READ | KEY_WOW64_32KEY,
        );
        let net32_release = read_reg_dword(
            HKEY_LOCAL_MACHINE,
            net_key,
            "Release",
            KEY_READ | KEY_WOW64_32KEY,
        );
        if net32_install != Some(1) || net32_release.unwrap_or(0) < MIN_DOTNET_RELEASE {
            missing.push(".NET 4.8 (32-bit)".to_string());
        }

        let vc64_key = r"SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64";
        let vc64_installed = read_reg_dword(
            HKEY_LOCAL_MACHINE,
            vc64_key,
            "Installed",
            KEY_READ | KEY_WOW64_64KEY,
        );
        let vc64_minor = read_reg_dword(
            HKEY_LOCAL_MACHINE,
            vc64_key,
            "Minor",
            KEY_READ | KEY_WOW64_64KEY,
        );
        if vc64_installed != Some(1) || vc64_minor.unwrap_or(0) < 30 {
            missing.push("VC++ 2022 x64".to_string());
        }

        let vc32_key = r"SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x86";
        let vc32_installed = read_reg_dword(
            HKEY_LOCAL_MACHINE,
            vc32_key,
            "Installed",
            KEY_READ | KEY_WOW64_32KEY,
        );
        let vc32_minor = read_reg_dword(
            HKEY_LOCAL_MACHINE,
            vc32_key,
            "Minor",
            KEY_READ | KEY_WOW64_32KEY,
        );
        if vc32_installed != Some(1) || vc32_minor.unwrap_or(0) < 30 {
            missing.push("VC++ 2022 x86".to_string());
        }

        let dotnet_ready = !missing.iter().any(|m| m.starts_with(".NET"));
        let vc_ready = !missing.iter().any(|m| m.starts_with("VC"));
        RuntimeStatus {
            dotnet_ready,
            vc_ready,
            missing,
            unknown: false,
            unknown_reason: None,
        }
    }
}

fn normalize_win_path(path: &str) -> String {
    let sep = std::path::MAIN_SEPARATOR;
    path.trim()
        .chars()
        .map(|c| if c == '/' || c == '\\' { sep } else { c })
        .collect()
}

fn normalize_win_dir(path: &str) -> String {
    let p = normalize_win_path(path);
    if p.chars().count() > 3 {
        p.trim_end_matches(std::path::MAIN_SEPARATOR).to_string()
    } else {
        p
    }
}

fn lowercase(s: &str) -> String {
    s.to_lowercase()
}

#[cfg(windows)]
mod ffi {
    use std::ffi::c_void;

    #[repr(C)]
    pub struct PROCESSENTRY32W {
        pub dw_size: u32,
        pub cnt_usage: u32,
        pub th32_process_id: u32,
        pub th32_default_heap_id: usize,
        pub th32_module_id: u32,
        pub cnt_threads: u32,
        pub th32_parent_process_id: u32,
        pub pc_pri_class_base: i32,
        pub dw_flags: u32,
        pub sz_exe_file: [u16; 260],
    }

    pub const TH32CS_SNAPPROCESS: u32 = 0x0000_0002;
    pub const PROCESS_QUERY_LIMITED_INFORMATION: u32 = 0x1000;

    pub fn invalid_handle_value() -> *mut c_void {
        !0usize as *mut c_void
    }

    pub fn wide(s: &str) -> Vec<u16> {
        use std::os::windows::ffi::OsStrExt;
        std::ffi::OsStr::new(s)
            .encode_wide()
            .chain(std::iter::once(0))
            .collect()
    }

    #[link(name = "kernel32")]
    unsafe extern "system" {
        pub fn CreateToolhelp32Snapshot(dw_flags: u32, th32_process_id: u32) -> *mut c_void;
        pub fn Process32FirstW(snapshot: *mut c_void, entry: *mut PROCESSENTRY32W) -> i32;
        pub fn Process32NextW(snapshot: *mut c_void, entry: *mut PROCESSENTRY32W) -> i32;
        pub fn OpenProcess(access: u32, inherit: i32, pid: u32) -> *mut c_void;
        pub fn CloseHandle(handle: *mut c_void) -> i32;
        pub fn QueryFullProcessImageNameW(
            handle: *mut c_void,
            flags: u32,
            name: *mut u16,
            size: *mut u32,
        ) -> i32;
    }

    #[link(name = "advapi32")]
    unsafe extern "system" {
        pub fn RegOpenKeyExW(
            key: usize,
            sub_key: *const u16,
            options: u32,
            sam: u32,
            result: *mut usize,
        ) -> i32;
        pub fn RegCloseKey(key: usize) -> i32;
        pub fn RegQueryValueExW(
            key: usize,
            value_name: *const u16,
            reserved: *mut u32,
            ty: *mut u32,
            data: *mut u8,
            size: *mut u32,
        ) -> i32;
    }
}

#[cfg(windows)]
fn real_process_paths() -> Vec<(i32, String)> {
    use ffi::*;
    let mut out = Vec::new();
    unsafe {
        let snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if snapshot.is_null() || snapshot == invalid_handle_value() {
            return out;
        }
        let mut entry: PROCESSENTRY32W = std::mem::zeroed();
        entry.dw_size = std::mem::size_of::<PROCESSENTRY32W>() as u32;
        let mut ok = Process32FirstW(snapshot, &mut entry) != 0;
        while ok {
            let pid = entry.th32_process_id as i32;
            if let Some(path) = try_get_process_image_path(pid) {
                out.push((pid, path));
            }
            ok = Process32NextW(snapshot, &mut entry) != 0;
        }
        CloseHandle(snapshot);
    }
    out
}

#[cfg(windows)]
fn try_get_process_image_path(pid: i32) -> Option<String> {
    use ffi::*;
    unsafe {
        let handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid as u32);
        if handle.is_null() {
            return None;
        }
        let mut buffer = [0u16; 1024];
        let mut size = buffer.len() as u32;
        let ok = QueryFullProcessImageNameW(handle, 0, buffer.as_mut_ptr(), &mut size) != 0;
        CloseHandle(handle);
        if !ok || size == 0 {
            return None;
        }
        Some(String::from_utf16_lossy(&buffer[..size as usize]))
    }
}

#[cfg(windows)]
fn read_reg_dword(root: usize, sub_key: &str, value_name: &str, sam: u32) -> Option<u32> {
    use ffi::*;
    unsafe {
        let sub_key_w = wide(sub_key);
        let value_w = wide(value_name);
        let mut key: usize = 0;
        if RegOpenKeyExW(root, sub_key_w.as_ptr(), 0, sam, &mut key) != 0 {
            return None;
        }
        let mut value: u32 = 0;
        let mut size = std::mem::size_of::<u32>() as u32;
        let mut ty: u32 = 0;
        let status = RegQueryValueExW(
            key,
            value_w.as_ptr(),
            std::ptr::null_mut(),
            &mut ty,
            (&mut value as *mut u32).cast::<u8>(),
            &mut size,
        );
        RegCloseKey(key);
        if status != 0 || ty != 4 {
            return None;
        }
        Some(value)
    }
}

#[cfg(windows)]
fn read_reg_string(root: usize, sub_key: &str, value_name: &str, sam: u32) -> Option<String> {
    use ffi::*;
    unsafe {
        let sub_key_w = wide(sub_key);
        let value_w = wide(value_name);
        let mut key: usize = 0;
        if RegOpenKeyExW(root, sub_key_w.as_ptr(), 0, sam, &mut key) != 0 {
            return None;
        }
        let mut size: u32 = 0;
        let mut ty: u32 = 0;
        let status = RegQueryValueExW(
            key,
            value_w.as_ptr(),
            std::ptr::null_mut(),
            &mut ty,
            std::ptr::null_mut(),
            &mut size,
        );
        if status != 0 || (ty != 1 && ty != 2) || size == 0 || size > 16384 {
            RegCloseKey(key);
            return None;
        }
        let mut buf = vec![0u8; size as usize];
        let status = RegQueryValueExW(
            key,
            value_w.as_ptr(),
            std::ptr::null_mut(),
            &mut ty,
            buf.as_mut_ptr(),
            &mut size,
        );
        RegCloseKey(key);
        if status != 0 {
            return None;
        }
        let units: Vec<u16> = buf[..size as usize]
            .chunks_exact(2)
            .map(|c| u16::from_le_bytes([c[0], c[1]]))
            .collect();
        let text = String::from_utf16_lossy(&units);
        Some(text.trim_end_matches('\0').to_string())
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    struct Cleanup;

    impl Drop for Cleanup {
        fn drop(&mut self) {
            fake::clear_fake_processes();
            fake::clear_fake_runtime_status();
        }
    }

    #[test]
    fn resolve_windows_steam_matches_case_insensitively_under_install_dir() {
        let _g = test_lock();
        let _c = Cleanup;
        fake::set_fake_processes(vec![
            (1100, r"C:\Windows\System32\notepad.exe".to_string()),
            (
                2244,
                r"c:\steamlibrary\steamapps\common\Stray\Binaries\Win64\Stray-Win64-Shipping.exe"
                    .to_string(),
            ),
        ]);
        let pid = find_running_process_under(r"C:\SteamLibrary\steamapps\common\Stray");
        assert_eq!(pid, Some(2244));
    }

    #[test]
    fn find_running_process_under_rejects_nonexistent_directory_and_non_exe() {
        let _g = test_lock();
        let _c = Cleanup;
        fake::set_fake_processes(vec![
            (1100, r"C:\Games\Demo\readme.txt".to_string()),
            (1101, r"C:\Games\Demo\demo.exe".to_string()),
        ]);
        assert_eq!(find_running_process_under(r"C:\Games\Demo"), Some(1101));
        assert_eq!(find_running_process_under(r"C:\Games\Other"), None);
        assert_eq!(find_running_process_under("  "), None);
    }

    #[test]
    fn resolve_windows_local_matches_game_exe_or_running_alias() {
        let _g = test_lock();
        let _c = Cleanup;
        fake::set_fake_processes(vec![(
            3311,
            r"D:\Games\Hollow Knight\hollow_knight.exe".to_string(),
        )]);
        let pid = find_running_exe([
            r"d:\games\hollow knight\hollow_knight.exe",
            r"D:\Games\Hollow Knight\launcher.exe",
        ]);
        assert_eq!(pid, Some(3311));
        assert_eq!(
            find_running_exe([r"D:\Games\Hollow Knight\missing.exe"]),
            None
        );
        assert_eq!(find_running_exe(Vec::<String>::new()), None);
    }

    #[test]
    fn windows_runtime_status_honors_test_seam_and_reports_unknown_off_windows() {
        let _g = test_lock();
        let _c = Cleanup;
        fake::clear_fake_runtime_status();
        let status = read_windows_runtime_status();
        if cfg!(windows) {
            assert!(!status.unknown || status.unknown_reason.is_some());
        } else {
            assert!(status.unknown);
            assert_eq!(status.unknown_reason.as_deref(), Some("Not running on Windows."));
        }

        fake::set_fake_runtime_status(RuntimeStatus {
            dotnet_ready: true,
            vc_ready: true,
            missing: Vec::new(),
            unknown: false,
            unknown_reason: None,
        });
        assert!(read_windows_runtime_status().ready());
    }
}
