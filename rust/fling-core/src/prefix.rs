//! Port of `FlingLauncher.Core/Services/PrefixPreparer.cs`: builds and runs prefix preparation
//! commands. Process transport is injectable so tests assert exact command shapes instead of
//! running real installers.

use std::collections::HashMap;
use std::fmt;
use std::io::Read;
use std::path::{Component, Path, PathBuf};
use std::process::{Command, Stdio};
use std::sync::atomic::{AtomicU64, Ordering};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

use crate::launch::INHERITED_KEYS_TO_STRIP;
use crate::model::{is_empty_guid, PrefixProfile, SteamGame};
use crate::prefix_lock;
use crate::proc;
use crate::proton::{self, RuntimeStatus};
use crate::steam;

/// Error type for fallible prefix operations.
#[derive(Debug)]
pub enum Error {
    /// Port of `PrefixPreparer.PrepareException`.
    Prepare(String),
    Io(std::io::Error),
    /// Process start failure (C# `Win32Exception`/missing executable).
    Spawn {
        executable: String,
        message: String,
    },
    /// Advisory prefix lock contention or resolution failure.
    Lock(String),
}

impl fmt::Display for Error {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Error::Prepare(msg) => write!(f, "{msg}"),
            Error::Io(e) => write!(f, "{e}"),
            Error::Spawn { message, .. } => write!(f, "{message}"),
            Error::Lock(msg) => write!(f, "{msg}"),
        }
    }
}

impl std::error::Error for Error {}

impl From<std::io::Error> for Error {
    fn from(value: std::io::Error) -> Self {
        Error::Io(value)
    }
}

/// A concrete child process the app may start: argv list and explicit env. Never a shell, never
/// Arguments string concatenation. The runner resolves the executable against PATH once.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct ProcessSpec {
    pub executable: String,
    pub arguments: Vec<String>,
    pub environment: HashMap<String, String>,
    pub working_directory: Option<String>,
    /// True only for OS URL handlers (steam://, https://) on Windows; never for executables.
    pub use_shell_execute: bool,
}

impl ProcessSpec {
    pub fn new(executable: impl Into<String>, arguments: Vec<String>) -> Self {
        Self {
            executable: executable.into(),
            arguments,
            environment: HashMap::new(),
            working_directory: None,
            use_shell_execute: false,
        }
    }

    pub fn env(mut self, key: impl Into<String>, value: impl Into<String>) -> Self {
        self.environment.insert(key.into(), value.into());
        self
    }

    pub fn with_working_directory(mut self, directory: Option<String>) -> Self {
        self.working_directory = directory;
        self
    }

    /// Builds a `std::process::Command` with argv entries and explicit env. Never a shell: each
    /// argument is added with `Command::arg`. Conflicting inherited Wine/Steam/UMU selectors are
    /// removed unless re-added by this spec or `extra_env`.
    pub fn to_command(&self, cwd_override: Option<&str>, extra_env: &[(&str, &str)]) -> Command {
        let mut cmd = Command::new(&self.executable);
        let cwd = cwd_override.or(self.working_directory.as_deref());
        if let Some(dir) = cwd {
            if !dir.is_empty() {
                cmd.current_dir(dir);
            }
        }
        if !self.use_shell_execute {
            for arg in &self.arguments {
                cmd.arg(arg);
            }
            for key in INHERITED_KEYS_TO_STRIP {
                cmd.env_remove(key);
            }
            for (key, value) in &self.environment {
                cmd.env(key, value);
            }
            for (key, value) in extra_env {
                cmd.env(key, value);
            }
        }
        cmd
    }
}

/// Result of a combined-output process run.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct RunOutput {
    pub exit_code: i32,
    pub output: String,
}

/// Result of a split-stream process run.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SplitOutput {
    pub exit_code: i32,
    pub stdout: String,
    pub stderr: String,
}

/// Runs ProcessSpecs; injectable for tests. Captures output; bounded tail kept by the caller.
pub trait ProcessRunner {
    fn run(&mut self, spec: &ProcessSpec) -> Result<RunOutput, Error>;

    fn run_split(&mut self, spec: &ProcessSpec) -> Result<SplitOutput, Error> {
        let out = self.run(spec)?;
        Ok(SplitOutput {
            exit_code: out.exit_code,
            stdout: out.output,
            stderr: String::new(),
        })
    }
}

/// Production transport: real child processes. Never a shell.
#[derive(Debug, Default, Clone, Copy)]
pub struct RealProcessRunner;

impl ProcessRunner for RealProcessRunner {
    fn run(&mut self, spec: &ProcessSpec) -> Result<RunOutput, Error> {
        let split = self.run_split(spec)?;
        Ok(RunOutput {
            exit_code: split.exit_code,
            output: format!("{}{}", split.stdout, split.stderr),
        })
    }

    fn run_split(&mut self, spec: &ProcessSpec) -> Result<SplitOutput, Error> {
        let mut cmd = spec.to_command(None, &[]);
        cmd.stdout(Stdio::piped());
        cmd.stderr(Stdio::piped());
        let output = cmd.output().map_err(|e| Error::Spawn {
            executable: spec.executable.clone(),
            message: e.to_string(),
        })?;
        let exit_code = output.status.code().unwrap_or(-1);
        Ok(SplitOutput {
            exit_code,
            stdout: String::from_utf8_lossy(&output.stdout).into_owned(),
            stderr: String::from_utf8_lossy(&output.stderr).into_owned(),
        })
    }
}

/// Winetricks verb whitelist: exactly what this launcher installs, in this order.
const VERB_ORDER: [&str; 2] = ["vcrun2022", "dotnet48"];

/// Wine win_versions tokens accepted for version save/restore; anything else fails before install.
pub const KNOWN_WINDOWS_VERSIONS: [&str; 15] = [
    "win11", "win10", "win81", "win8", "win7", "win2008r2", "win2008", "vista", "win2003", "winxp",
    "win2k", "winnt", "winme", "win98", "win95",
];

const FLATPAK_PROTONTRICKS_ID: &str = "com.github.Matoking.protontricks";

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct PrepareOutcome {
    pub ok: bool,
    pub message: String,
    pub backup_path: Option<String>,
}

impl PrepareOutcome {
    fn ok(message: impl Into<String>, backup_path: Option<String>) -> Self {
        Self {
            ok: true,
            message: message.into(),
            backup_path,
        }
    }

    fn fail(message: impl Into<String>, backup_path: Option<String>) -> Self {
        Self {
            ok: false,
            message: message.into(),
            backup_path,
        }
    }
}

fn umu_env(prefix_root: &str, proton_dir: &str) -> HashMap<String, String> {
    HashMap::from([
        ("WINEPREFIX".to_string(), prefix_root.to_string()),
        ("PROTONPATH".to_string(), proton_dir.to_string()),
        ("GAMEID".to_string(), "umu-default".to_string()),
        ("STORE".to_string(), "none".to_string()),
    ])
}

/// UMU initialization command: `umu-run ""` with the profile's env. Never a shell.
pub fn umu_init_command(prefix_root: &str, proton_dir: &str) -> ProcessSpec {
    ProcessSpec {
        executable: "umu-run".to_string(),
        arguments: vec![String::new()],
        environment: umu_env(prefix_root, proton_dir),
        working_directory: None,
        use_shell_execute: false,
    }
}

/// UMU winetricks verb install, only missing verbs, in canonical order.
pub fn umu_winetricks_command<V: AsRef<str>>(
    prefix_root: &str,
    proton_dir: &str,
    verbs: &[V],
) -> ProcessSpec {
    let mut ordered = Vec::new();
    for verb in VERB_ORDER {
        if verbs.iter().any(|v| v.as_ref() == verb) {
            ordered.push(verb.to_string());
        }
    }
    let mut arguments = vec!["winetricks".to_string(), "--force".to_string()];
    arguments.extend(ordered);
    ProcessSpec {
        executable: "umu-run".to_string(),
        arguments,
        environment: umu_env(prefix_root, proton_dir),
        working_directory: None,
        use_shell_execute: false,
    }
}

/// Restore the effective Windows version with PROTON_VERB=runinprefix winecfg.
pub fn umu_winecfg_version(
    prefix_root: &str,
    proton_dir: &str,
    token: &str,
    query: bool,
) -> ProcessSpec {
    let arguments = if query {
        vec!["winecfg".to_string(), "/v".to_string()]
    } else {
        vec![
            "winecfg".to_string(),
            "-v".to_string(),
            token.to_string(),
        ]
    };
    ProcessSpec {
        executable: "umu-run".to_string(),
        arguments,
        environment: umu_env(prefix_root, proton_dir)
            .into_iter()
            .chain(std::iter::once((
                "PROTON_VERB".to_string(),
                "runinprefix".to_string(),
            )))
            .collect(),
        working_directory: None,
        use_shell_execute: false,
    }
}

pub fn protontricks_env_query(app_id: u32, steam_dir: &str) -> ProcessSpec {
    ProcessSpec {
        executable: "protontricks".to_string(),
        arguments: vec![
            "-c".to_string(),
            "printf \"%s\\\\0%s\\\\0\" \"$WINEPREFIX\" \"$PROTON_PATH\"".to_string(),
            app_id.to_string(),
        ],
        environment: HashMap::from([("STEAM_DIR".to_string(), steam_dir.to_string())]),
        working_directory: None,
        use_shell_execute: false,
    }
}

pub fn protontricks_winetricks<V: AsRef<str>>(app_id: u32, verbs: &[V]) -> ProcessSpec {
    let mut ordered = Vec::new();
    for verb in VERB_ORDER {
        if verbs.iter().any(|v| v.as_ref() == verb) {
            ordered.push(verb.to_string());
        }
    }
    let mut arguments = vec![
        app_id.to_string(),
        "-q".to_string(),
        "--force".to_string(),
    ];
    arguments.extend(ordered);
    ProcessSpec {
        executable: "protontricks".to_string(),
        arguments,
        environment: HashMap::new(),
        working_directory: None,
        use_shell_execute: false,
    }
}

pub fn protontricks_winecfg(
    app_id: u32,
    query: bool,
    token: Option<&str>,
) -> Result<ProcessSpec, Error> {
    let command = if query {
        "wine winecfg /v".to_string()
    } else {
        let token = validate_version_token(token.unwrap_or(""))?;
        format!("wine winecfg -v {token}")
    };
    Ok(ProcessSpec {
        executable: "protontricks".to_string(),
        arguments: vec!["-c".to_string(), command, app_id.to_string()],
        environment: HashMap::new(),
        working_directory: None,
        use_shell_execute: false,
    })
}

pub fn protontricks_wait_wineserver(app_id: u32) -> ProcessSpec {
    ProcessSpec {
        executable: "protontricks".to_string(),
        arguments: vec![
            "-c".to_string(),
            "timeout 5s \"$WINESERVER\" -w".to_string(),
            app_id.to_string(),
        ],
        environment: HashMap::new(),
        working_directory: None,
        use_shell_execute: false,
    }
}

pub fn validate_version_token(raw: &str) -> Result<String, Error> {
    let token = raw.trim().trim_end_matches('\r');
    if token.is_empty() || !KNOWN_WINDOWS_VERSIONS.contains(&token) {
        return Err(Error::Prepare(format!(
            "Unrecognized Windows version '{raw}'; refusing to change anything."
        )));
    }
    Ok(token.to_string())
}

pub fn missing_verbs(status: &RuntimeStatus) -> Vec<String> {
    if status.ready() {
        return Vec::new();
    }
    let mut verbs = Vec::new();
    if !status.vc_ready {
        verbs.push("vcrun2022".to_string());
    }
    if !status.dotnet_ready {
        verbs.push("dotnet48".to_string());
    }
    verbs
}

/// Effective runner directory from a prefix's config_info line 2:
/// `…/{files,dist}/share/fonts/` maps to the installed Proton root. Null when unreadable.
pub fn proton_dir_from_config_info(prefix_dir: &str) -> Option<String> {
    let text = std::fs::read(Path::new(prefix_dir).join("config_info")).ok()?;
    let text = String::from_utf8_lossy(&text);
    let text = text.strip_prefix('\u{feff}').unwrap_or(&text);
    let lines: Vec<&str> = text.lines().collect();
    if lines.len() < 2 {
        return None;
    }
    let fonts = lines[1];
    if fonts.is_empty() {
        return None;
    }
    let idx = fonts.find("/share/fonts/")?;
    if idx == 0 {
        return None;
    }
    let root = &fonts[..idx];
    let slash = root.rfind('/');
    let proton_dir = match slash {
        Some(s) if s > 0 => &root[..s],
        _ => root,
    };
    // `proton` is an executable file, not a directory.
    if Path::new(proton_dir).join("proton").is_file() {
        Some(proton_dir.to_string())
    } else {
        None
    }
}

/// Lists installed local Proton directories (holding a `proton` executable) from standard Steam
/// and compatibilitytools.d locations. Read-only; never downloads or auto-selects.
pub fn discover_installed_protons() -> Vec<(String, String)> {
    let mut candidates: Vec<String> = Vec::new();
    if let Ok(proton_path_env) = std::env::var("PROTONPATH") {
        if !proton_path_env.trim().is_empty() {
            candidates.push(proton_path_env);
        }
    }

    let home = home_dir();
    let xdg_data = match std::env::var("XDG_DATA_HOME") {
        Ok(x) if !x.is_empty() => x,
        _ => Path::new(&home)
            .join(".local")
            .join("share")
            .to_string_lossy()
            .into_owned(),
    };

    let mut compat_tool_parents = vec![
        Path::new(&xdg_data)
            .join("Steam")
            .join("compatibilitytools.d")
            .to_string_lossy()
            .into_owned(),
        Path::new(&home)
            .join(".steam")
            .join("root")
            .join("compatibilitytools.d")
            .to_string_lossy()
            .into_owned(),
        Path::new(&home)
            .join(".steam")
            .join("steam")
            .join("compatibilitytools.d")
            .to_string_lossy()
            .into_owned(),
        "/usr/share/steam/compatibilitytools.d".to_string(),
    ];
    if let Some(steam_root) = steam::default_steam_root() {
        compat_tool_parents.push(
            Path::new(&steam_root)
                .join("compatibilitytools.d")
                .to_string_lossy()
                .into_owned(),
        );
        compat_tool_parents.push(
            Path::new(&steam_root)
                .join("steamapps")
                .join("common")
                .to_string_lossy()
                .into_owned(),
        );
    }

    for parent in &compat_tool_parents {
        let parent_path = Path::new(parent);
        if !parent_path.is_dir() {
            continue;
        }
        if let Ok(entries) = std::fs::read_dir(parent_path) {
            for entry in entries.flatten() {
                let path = entry.path();
                if path.is_dir() {
                    candidates.push(path.to_string_lossy().into_owned());
                }
            }
        }
    }

    let mut seen = std::collections::HashSet::new();
    let mut result: Vec<(String, String)> = Vec::new();
    for dir in candidates {
        let Some(canonical) = proc::canonical(&dir) else {
            continue;
        };
        if !Path::new(&canonical).join("proton").is_file() {
            continue;
        }
        if !seen.insert(canonical.clone()) {
            continue;
        }
        let name = Path::new(&canonical)
            .file_name()
            .map(|n| n.to_string_lossy().into_owned())
            .unwrap_or_default();
        result.push((name, canonical));
    }
    result.sort_by(|a, b| {
        a.0.to_lowercase()
            .cmp(&b.0.to_lowercase())
            .then_with(|| a.0.cmp(&b.0))
    });
    result
}

/// True when native `protontricks` is present on PATH.
pub fn protontricks_on_path() -> bool {
    let path = std::env::var("PATH").unwrap_or_default();
    let sep = if cfg!(windows) { ';' } else { ':' };
    path.split(sep)
        .any(|dir| !dir.is_empty() && Path::new(dir).join("protontricks").is_file())
}

fn flatpak_protontricks_installed() -> bool {
    let home = home_dir();
    Path::new("/var/lib/flatpak/app")
        .join(FLATPAK_PROTONTRICKS_ID)
        .is_dir()
        || Path::new(&home)
            .join(".local")
            .join("share")
            .join("flatpak")
            .join("app")
            .join(FLATPAK_PROTONTRICKS_ID)
            .is_dir()
}

/// True when a same-user wineserver claims this canonical prefix (occupied).
pub fn is_prefix_in_use(prefix_root: &str) -> bool {
    let Some(canonical) = proc::canonical(prefix_root) else {
        return false;
    };
    let Some(id) = proc::file_identity(&canonical) else {
        return false;
    };
    for (pid, _) in proc::list_wine_servers() {
        let Some((wine_prefix, compat, _)) = proc::read_wine_env(pid) else {
            continue;
        };
        let claimed = if !compat.is_empty() {
            proc::canonical(&Path::new(&compat).join("pfx").to_string_lossy())
        } else {
            proc::canonical(&wine_prefix)
        };
        let Some(claimed) = claimed else { continue };
        if proc::file_identity(&claimed) == Some(id) {
            return true;
        }
    }
    false
}

fn tail(text: &str, limit: usize) -> String {
    let chars: Vec<char> = text.chars().collect();
    if chars.len() <= limit {
        text.to_string()
    } else {
        chars[chars.len() - limit..].iter().collect()
    }
}

/// Waits for any wineserver claiming the prefix to exit (optional runner-based wait first, then
/// polling IsPrefixInUse up to ~15 s) so the registry is flushed before verification.
fn wait_for_prefix_idle(
    prefix_canonical: &str,
    runner: Option<&mut dyn ProcessRunner>,
    wait_spec: Option<&ProcessSpec>,
    timeout_ms: u64,
) -> bool {
    if let (Some(runner), Some(spec)) = (runner, wait_spec) {
        let _ = runner.run(spec);
    }
    let deadline = Instant::now() + Duration::from_millis(timeout_ms);
    while Instant::now() < deadline {
        if !is_prefix_in_use(prefix_canonical) {
            return true;
        }
        std::thread::sleep(Duration::from_millis(200));
    }
    !is_prefix_in_use(prefix_canonical)
}

/// Effective Windows version from `winecfg /v`: the last nonempty output line must be a
/// whitelisted token after trimming CR/outer whitespace. Wine/Proton warnings may precede it; an
/// unrecognized last line fails before installing.
pub fn parse_windows_version_output(output: &str) -> Result<String, Error> {
    let last = output
        .split('\n')
        .map(|l| l.trim())
        .filter(|l| !l.is_empty())
        .last();
    match last {
        None => Err(Error::Prepare(format!(
            "Could not read the effective Windows version (output: '{}').",
            tail(output, 120)
        ))),
        Some(token) => validate_version_token(token),
    }
}

/// Backup parent directory for a non-Steam prefix (placed beside the prefix so cp never recurses).
pub fn external_backup_parent(prefix_canonical: &str) -> String {
    let trimmed = prefix_canonical.trim_end_matches(std::path::MAIN_SEPARATOR);
    let parent = Path::new(trimmed)
        .parent()
        .map(|p| p.to_string_lossy().into_owned())
        .unwrap_or_else(|| prefix_canonical.to_string());
    Path::new(&parent)
        .join(".fling-launcher-backups")
        .to_string_lossy()
        .into_owned()
}

fn backup_dir_name(prefix_name: Option<&str>, stamp: &str) -> String {
    match prefix_name {
        Some(name) => format!("{name}-pre-setup-{stamp}"),
        None => format!("pre-setup-{stamp}"),
    }
}

fn home_dir() -> String {
    dirs::home_dir()
        .map(|p| p.to_string_lossy().into_owned())
        .unwrap_or_default()
}

fn is_symlink(path: &str) -> bool {
    std::fs::symlink_metadata(path)
        .map(|m| m.file_type().is_symlink())
        .unwrap_or(false)
}

fn steam_is_running() -> bool {
    proc::list_processes()
        .iter()
        .any(|(_, name)| name == "steam" || name == "steamwebhelper")
}

fn scoped(spec: ProcessSpec, steam_root: &str) -> ProcessSpec {
    let mut environment = spec.environment;
    environment.insert("STEAM_DIR".to_string(), steam_root.to_string());
    // Prefer native `protontricks` on PATH; fall back to the Flatpak export of the same tool.
    if !protontricks_on_path() && flatpak_protontricks_installed() {
        let mut arguments = vec![
            "run".to_string(),
            "--command=protontricks".to_string(),
            FLATPAK_PROTONTRICKS_ID.to_string(),
        ];
        arguments.extend(spec.arguments);
        ProcessSpec {
            executable: "flatpak".to_string(),
            arguments,
            environment,
            working_directory: spec.working_directory,
            use_shell_execute: false,
        }
    } else {
        ProcessSpec {
            executable: spec.executable,
            arguments: spec.arguments,
            environment,
            working_directory: spec.working_directory,
            use_shell_execute: false,
        }
    }
}

fn emit(progress: &mut Option<&mut dyn FnMut(&str)>, message: &str) {
    if let Some(cb) = progress.as_mut() {
        (**cb)(message);
    }
}

fn absolute_path(path: &str) -> String {
    let path = Path::new(path);
    let joined = if path.is_absolute() {
        path.to_path_buf()
    } else if let Ok(cwd) = std::env::current_dir() {
        cwd.join(path)
    } else {
        path.to_path_buf()
    };
    let mut out = PathBuf::new();
    for component in joined.components() {
        match component {
            Component::CurDir => {}
            Component::ParentDir => {
                if !out.pop() {
                    out.push(Component::ParentDir.as_os_str());
                }
            }
            other => out.push(other.as_os_str()),
        }
    }
    out.to_string_lossy().into_owned()
}

fn random_hex(chars: usize) -> String {
    let bytes_len = chars.div_ceil(2);
    let mut buf = vec![0u8; bytes_len];
    if let Ok(mut file) = std::fs::File::open("/dev/urandom") {
        if file.read_exact(&mut buf).is_ok() {
            return hex::encode(buf)[..chars].to_string();
        }
    }
    use std::collections::hash_map::DefaultHasher;
    use std::hash::{Hash, Hasher};
    static COUNTER: AtomicU64 = AtomicU64::new(0);
    let mut hasher = DefaultHasher::new();
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_nanos()
        .hash(&mut hasher);
    std::process::id().hash(&mut hasher);
    COUNTER.fetch_add(1, Ordering::Relaxed).hash(&mut hasher);
    let mut text = String::new();
    while text.len() < chars {
        let word = hasher.finish();
        word.hash(&mut hasher);
        text.push_str(&format!("{word:016x}"));
    }
    text[..chars].to_string()
}

fn utc_timestamp(seconds: u64) -> String {
    let days = (seconds / 86_400) as i64;
    let rem = seconds % 86_400;
    let (hour, minute, second) = (rem / 3600, (rem % 3600) / 60, rem % 60);
    let z = days + 719_468;
    let era = if z >= 0 { z } else { z - 146_096 } / 146_097;
    let doe = z - era * 146_097;
    let yoe = (doe - doe / 1460 + doe / 36524 - doe / 146_096) / 365;
    let year = yoe + era * 400;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let day = doy - (153 * mp + 2) / 5 + 1;
    let month = if mp < 10 { mp + 3 } else { mp - 9 };
    let year = if month <= 2 { year + 1 } else { year };
    format!("{year:04}{month:02}{day:02}-{hour:02}{minute:02}{second:02}")
}

fn utc_stamp_now() -> String {
    let seconds = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_secs())
        .unwrap_or(0);
    format!("{}-{}", utc_timestamp(seconds), random_hex(6))
}

fn compat_wine_prefix(compat_data: &str) -> String {
    Path::new(compat_data)
        .join("pfx")
        .to_string_lossy()
        .into_owned()
}

/// Local/external profile setup via UMU + winetricks: app-owned profiles initialize if missing;
/// existing external/Faugus prefixes are backed up before installing only the missing verbs in
/// order, saving/restoring the effective Windows version around the installers.
pub fn prepare_local(
    profile: &PrefixProfile,
    runner: &mut dyn ProcessRunner,
    progress: Option<&mut dyn FnMut(&str)>,
) -> PrepareOutcome {
    let mut backup_target: Option<String> = None;
    let mut progress = progress;
    match prepare_local_inner(profile, runner, &mut progress, &mut backup_target) {
        Ok(outcome) => outcome,
        Err(e) => PrepareOutcome::fail(e.to_string(), backup_target),
    }
}

fn prepare_local_inner(
    profile: &PrefixProfile,
    runner: &mut dyn ProcessRunner,
    progress: &mut Option<&mut dyn FnMut(&str)>,
    backup_target: &mut Option<String>,
) -> Result<PrepareOutcome, Error> {
    emit(progress, "Checking prefix and Proton runner…");
    let proton_dir = Path::new(&profile.proton_dir);
    if profile.proton_dir.trim().is_empty()
        || !proton_dir.is_dir()
        || !proton_dir.join("proton").is_file()
    {
        return Ok(PrepareOutcome::fail(
            "Choose an installed Proton directory containing the `proton` executable.",
            backup_target.clone(),
        ));
    }
    let existing = proc::canonical(&profile.prefix_root);
    if !profile.owned {
        let Some(existing_dir) = existing.as_deref() else {
            return Ok(PrepareOutcome::fail(
                "This prefix is not present on disk; initialize it first or create an app-owned profile.",
                backup_target.clone(),
            ));
        };
        if is_symlink(existing_dir) {
            return Ok(PrepareOutcome::fail(
                "Prefix is a symlink; refusing to operate on it.",
                backup_target.clone(),
            ));
        }
    }
    let mut _locks: Vec<prefix_lock::LockGuard> = Vec::new();
    if !is_empty_guid(&profile.id) {
        let guard = prefix_lock::acquire_profile(&profile.id)
            .map_err(|e| Error::Lock(e.to_string()))?;
        _locks.push(guard);
    }
    let mut prefix_locked = false;
    if let Some(existing_dir) = existing.as_deref() {
        let guard =
            prefix_lock::acquire(existing_dir).map_err(|e| Error::Lock(e.to_string()))?;
        _locks.push(guard);
        prefix_locked = true;
    }
    if let Some(existing_dir) = existing.as_deref() {
        if is_prefix_in_use(existing_dir) {
            return Ok(PrepareOutcome::fail(
                "This prefix is in use by a running game or trainer; close it first.",
                backup_target.clone(),
            ));
        }
    }
    let has_system_reg = existing
        .as_deref()
        .map(|dir| Path::new(dir).join("system.reg").is_file())
        .unwrap_or(false);
    if !has_system_reg {
        if !profile.owned {
            return Ok(PrepareOutcome::fail(
                format!(
                    "No system.reg under '{}'; launch the game once to initialize this prefix.",
                    profile.prefix_root
                ),
                backup_target.clone(),
            ));
        }
        emit(progress, "Initializing new prefix with UMU…");
        let init = umu_init_command(&profile.prefix_root, &profile.proton_dir);
        let init_out = runner.run(&init)?;
        let prefix_dir = Path::new(&profile.prefix_root);
        if !prefix_dir.is_dir() || !prefix_dir.join("system.reg").is_file() {
            return Ok(PrepareOutcome::fail(
                format!(
                    "Prefix initialization failed (exit {}): {}",
                    init_out.exit_code,
                    tail(&init_out.output, 1200)
                ),
                backup_target.clone(),
            ));
        }
    }
    let Some(canonical) = proc::canonical(&profile.prefix_root) else {
        return Ok(PrepareOutcome::fail(
            "Prefix directory is missing after initialization.",
            backup_target.clone(),
        ));
    };
    if !prefix_locked {
        let guard = prefix_lock::acquire(&canonical).map_err(|e| Error::Lock(e.to_string()))?;
        _locks.push(guard);
    }

    emit(progress, "Reading runtime registry…");
    let status = proton::read_runtime_status(&canonical);
    if status.unknown {
        return Ok(PrepareOutcome::fail(
            status
                .unknown_reason
                .unwrap_or_else(|| "Registry unreadable.".to_string()),
            backup_target.clone(),
        ));
    }
    let missing = missing_verbs(&status);
    if missing.is_empty() {
        return Ok(PrepareOutcome::ok(
            "Prefix already has .NET 4.8 and VC++ 2022.",
            backup_target.clone(),
        ));
    }

    if !profile.owned {
        emit(progress, "Backing up external prefix…");
        let backup_parent = external_backup_parent(&canonical);
        std::fs::create_dir_all(&backup_parent)?;
        let prefix_name = Path::new(canonical.trim_end_matches(std::path::MAIN_SEPARATOR))
            .file_name()
            .map(|n| n.to_string_lossy().into_owned())
            .unwrap_or_default();
        let stamp = utc_stamp_now();
        let candidate_backup = Path::new(&backup_parent)
            .join(backup_dir_name(Some(&prefix_name), &stamp))
            .to_string_lossy()
            .into_owned();
        let stage = Path::new(&backup_parent)
            .join(format!(".stage-{}", random_hex(32)))
            .to_string_lossy()
            .into_owned();
        std::fs::create_dir_all(&stage)?;
        let copy = ProcessSpec::new(
            "cp",
            vec![
                "-a".to_string(),
                "--reflink=auto".to_string(),
                "--".to_string(),
                canonical.clone(),
                Path::new(&stage)
                    .join("pfx")
                    .to_string_lossy()
                    .into_owned(),
            ],
        );
        let copy_out = runner.run(&copy)?;
        if copy_out.exit_code != 0 || !Path::new(&stage).join("pfx").is_dir() {
            let _ = std::fs::remove_dir_all(&stage);
            return Ok(PrepareOutcome::fail(
                format!(
                    "Backup failed; nothing was installed. {}",
                    tail(&copy_out.output, 1200)
                ),
                backup_target.clone(),
            ));
        }
        if Path::new(&candidate_backup).exists() {
            let _ = std::fs::remove_dir_all(&stage);
            return Ok(PrepareOutcome::fail(
                "Backup target already exists; nothing was installed.",
                backup_target.clone(),
            ));
        }
        std::fs::rename(&stage, &candidate_backup)?;
        *backup_target = Some(candidate_backup);
        if is_prefix_in_use(&canonical) {
            return Ok(PrepareOutcome::fail(
                "A wineserver appeared during backup; nothing was installed.",
                backup_target.clone(),
            ));
        }
    }

    emit(progress, "Reading effective Windows version…");
    let query_spec = umu_winecfg_version(&canonical, &profile.proton_dir, "", true);
    let query = runner.run_split(&query_spec)?;
    if query.exit_code != 0 {
        return Ok(PrepareOutcome::fail(
            format!(
                "Could not read effective Windows version (exit {}): {}",
                query.exit_code,
                tail(&format!("{}{}", query.stdout, query.stderr), 1200)
            ),
            backup_target.clone(),
        ));
    }
    let version = match parse_windows_version_output(&query.stdout) {
        Ok(version) => version,
        Err(Error::Prepare(message)) => {
            return Ok(PrepareOutcome::fail(message, backup_target.clone()))
        }
        Err(e) => return Err(e),
    };

    emit(
        progress,
        &format!(
            "Installing missing runtimes ({})…",
            missing.join(", ")
        ),
    );
    let install_spec = umu_winetricks_command(&canonical, &profile.proton_dir, &missing);
    let install = runner.run(&install_spec)?;
    emit(progress, &format!("Restoring Windows version '{version}'…"));
    let restore_spec = umu_winecfg_version(&canonical, &profile.proton_dir, &version, false);
    let restore = runner.run(&restore_spec)?;
    if install.exit_code != 0 {
        let restore_part = if restore.exit_code != 0 {
            format!(
                "; restoring Windows version also failed (exit {}): {}",
                restore.exit_code,
                tail(&restore.output, 1200)
            )
        } else {
            String::new()
        };
        return Ok(PrepareOutcome::fail(
            format!(
                "Installer failed (exit {}){}: {}",
                install.exit_code,
                restore_part,
                tail(&install.output, 1200)
            ),
            backup_target.clone(),
        ));
    }
    if restore.exit_code != 0 {
        return Ok(PrepareOutcome::fail(
            format!(
                "Installer succeeded but restoring Windows version '{version}' failed (exit {}): {}",
                restore.exit_code,
                tail(&restore.output, 1200)
            ),
            backup_target.clone(),
        ));
    }

    emit(progress, "Waiting for wineserver to exit…");
    if !wait_for_prefix_idle(&canonical, None, None, 15_000) {
        return Ok(PrepareOutcome::fail(
            "A wineserver is still running on this prefix; close it and verify again.",
            backup_target.clone(),
        ));
    }
    emit(progress, "Verifying runtimes…");
    let after = proton::read_runtime_status(&canonical);
    if !after.ready() {
        return Ok(PrepareOutcome::fail(
            format!(
                "Runtimes still missing after setup: {}.",
                after.missing.join(", ")
            ),
            backup_target.clone(),
        ));
    }
    Ok(PrepareOutcome::ok(
        "Prefix prepared: .NET 4.8 and VC++ 2022 ready.",
        backup_target.clone(),
    ))
}

/// Steam profile setup through native protontricks: verify the exact prefix/Proton and no active
/// wineserver, back up pfx, install only missing verbs, restore the Windows version.
pub fn prepare_steam(
    game: &SteamGame,
    steam_root: &str,
    runner: &mut dyn ProcessRunner,
    progress: Option<&mut dyn FnMut(&str)>,
) -> PrepareOutcome {
    let mut backup_target: Option<String> = None;
    let mut progress = progress;
    match prepare_steam_inner(game, steam_root, runner, &mut progress, &mut backup_target) {
        Ok(outcome) => outcome,
        Err(e) => {
            let message = match e {
                Error::Spawn { .. } => "protontricks is not installed; install the distro package 'protontricks' (with winetricks and cabextract), then retry.".to_string(),
                other => other.to_string(),
            };
            PrepareOutcome::fail(message, backup_target)
        }
    }
}

fn prepare_steam_inner(
    game: &SteamGame,
    steam_root: &str,
    runner: &mut dyn ProcessRunner,
    progress: &mut Option<&mut dyn FnMut(&str)>,
    backup_target: &mut Option<String>,
) -> Result<PrepareOutcome, Error> {
    emit(progress, "Checking prefix, Steam state and protontricks…");
    if !Path::new(&game.compat_data).is_dir() {
        return Ok(PrepareOutcome::fail(
            "Launch this game with Proton in Steam first; the compatdata prefix is not initialized.",
            backup_target.clone(),
        ));
    }
    let Some(pfx) = proc::canonical(&compat_wine_prefix(&game.compat_data)) else {
        return Ok(PrepareOutcome::fail(
            "This game's Proton prefix (pfx) is missing on disk.",
            backup_target.clone(),
        ));
    };
    if is_symlink(&pfx) {
        return Ok(PrepareOutcome::fail(
            "Prefix is a symlink; refusing to operate on it.",
            backup_target.clone(),
        ));
    }
    let _prefix_lock =
        prefix_lock::acquire(&pfx).map_err(|e| Error::Lock(e.to_string()))?;
    if is_prefix_in_use(&pfx) {
        return Ok(PrepareOutcome::fail(
            "This prefix is in use; close the game first.",
            backup_target.clone(),
        ));
    }
    if steam_is_running() {
        return Ok(PrepareOutcome::fail(
            "Close Steam completely before preparing a Steam prefix.",
            backup_target.clone(),
        ));
    }

    emit(progress, "Querying protontricks prefix and Proton…");
    let query_spec = scoped(
        protontricks_env_query(game.app_id, steam_root),
        steam_root,
    );
    let query = runner.run_split(&query_spec)?;
    if query.exit_code != 0 {
        return Ok(PrepareOutcome::fail(
            format!(
                "protontricks could not query AppID {} (exit {}); is protontricks installed? {}",
                game.app_id,
                query.exit_code,
                tail(&format!("{}{}", query.stdout, query.stderr), 1200)
            ),
            backup_target.clone(),
        ));
    }
    let mut parts = query.stdout.split('\0');
    let raw_prefix = parts.next().unwrap_or("").trim();
    let raw_proton = parts.next().unwrap_or("").trim();
    let reported_prefix =
        proc::canonical(raw_prefix).unwrap_or_else(|| absolute_path(raw_prefix));
    let reported_proton = proc::canonical(raw_proton)
        .unwrap_or_else(|| raw_proton.trim_end_matches('/').to_string());
    let expected_proton = proton_dir_from_config_info(&game.compat_data).map(|raw| {
        proc::canonical(&raw).unwrap_or_else(|| raw.trim_end_matches('/').to_string())
    });
    if expected_proton.is_none() || reported_prefix != pfx || Some(reported_proton) != expected_proton
    {
        return Ok(PrepareOutcome::fail(
            "Start this game once with its selected Proton, then refresh.",
            backup_target.clone(),
        ));
    }

    emit(progress, "Reading runtime registry…");
    let status = proton::read_runtime_status(&pfx);
    if status.unknown {
        return Ok(PrepareOutcome::fail(
            status
                .unknown_reason
                .unwrap_or_else(|| "Registry unreadable.".to_string()),
            backup_target.clone(),
        ));
    }
    let missing = missing_verbs(&status);
    if missing.is_empty() {
        return Ok(PrepareOutcome::ok(
            "Prefix already has .NET 4.8 and VC++ 2022.",
            backup_target.clone(),
        ));
    }

    emit(progress, "Waiting for any wineserver to exit…");
    let wait_spec = scoped(protontricks_wait_wineserver(game.app_id), steam_root);
    runner.run(&wait_spec)?;
    if is_prefix_in_use(&pfx) {
        return Ok(PrepareOutcome::fail(
            "An active wineserver is still using this prefix; close the game and any Wine process.",
            backup_target.clone(),
        ));
    }
    if steam_is_running() {
        return Ok(PrepareOutcome::fail(
            "Steam was reopened; close it before preparing the prefix.",
            backup_target.clone(),
        ));
    }

    emit(progress, "Backing up prefix…");
    let backup_parent = Path::new(&game.compat_data).join(".fling-launcher-backups");
    std::fs::create_dir_all(&backup_parent)?;
    let stamp = utc_stamp_now();
    let candidate_backup = backup_parent
        .join(backup_dir_name(None, &stamp))
        .to_string_lossy()
        .into_owned();
    let stage = backup_parent
        .join(format!(".stage-{}", random_hex(32)))
        .to_string_lossy()
        .into_owned();
    std::fs::create_dir_all(&stage)?;
    let copy = ProcessSpec::new(
        "cp",
        vec![
            "-a".to_string(),
            "--reflink=auto".to_string(),
            "--".to_string(),
            pfx.clone(),
            Path::new(&stage)
                .join("pfx")
                .to_string_lossy()
                .into_owned(),
        ],
    );
    let copy_out = runner.run(&copy)?;
    if copy_out.exit_code != 0 || !Path::new(&stage).join("pfx").is_dir() {
        let _ = std::fs::remove_dir_all(&stage);
        return Ok(PrepareOutcome::fail(
            format!(
                "Backup failed; nothing was installed. {}",
                tail(&copy_out.output, 1200)
            ),
            backup_target.clone(),
        ));
    }
    if Path::new(&candidate_backup).exists() {
        let _ = std::fs::remove_dir_all(&stage);
        return Ok(PrepareOutcome::fail(
            "Backup target already exists; nothing was installed.",
            backup_target.clone(),
        ));
    }
    std::fs::rename(&stage, &candidate_backup)?;
    *backup_target = Some(candidate_backup);
    if is_prefix_in_use(&pfx) {
        return Ok(PrepareOutcome::fail(
            "A wineserver appeared during backup; nothing was installed.",
            backup_target.clone(),
        ));
    }

    emit(progress, "Reading effective Windows version…");
    let version_query_spec = scoped(
        protontricks_winecfg(game.app_id, true, None)?,
        steam_root,
    );
    let version_query = runner.run_split(&version_query_spec)?;
    if version_query.exit_code != 0 {
        return Ok(PrepareOutcome::fail(
            format!(
                "Could not read effective Windows version (exit {}): {}",
                version_query.exit_code,
                tail(
                    &format!("{}{}", version_query.stdout, version_query.stderr),
                    1200
                )
            ),
            backup_target.clone(),
        ));
    }
    let version = match parse_windows_version_output(&version_query.stdout) {
        Ok(version) => version,
        Err(Error::Prepare(message)) => {
            return Ok(PrepareOutcome::fail(message, backup_target.clone()))
        }
        Err(e) => return Err(e),
    };

    emit(
        progress,
        &format!(
            "Installing missing runtimes ({}) via protontricks…",
            missing.join(", ")
        ),
    );
    let install_spec = scoped(
        protontricks_winetricks(game.app_id, &missing),
        steam_root,
    );
    let install = runner.run(&install_spec)?;
    emit(progress, &format!("Restoring Windows version '{version}'…"));
    let restore_spec = scoped(
        protontricks_winecfg(game.app_id, false, Some(&version))?,
        steam_root,
    );
    let restore = runner.run(&restore_spec)?;
    if install.exit_code != 0 {
        let restore_part = if restore.exit_code != 0 {
            format!(
                "; restoring Windows version also failed (exit {}): {}",
                restore.exit_code,
                tail(&restore.output, 1200)
            )
        } else {
            String::new()
        };
        return Ok(PrepareOutcome::fail(
            format!(
                "Installer failed (exit {}){}: {}",
                install.exit_code,
                restore_part,
                tail(&install.output, 1200)
            ),
            backup_target.clone(),
        ));
    }
    if restore.exit_code != 0 {
        return Ok(PrepareOutcome::fail(
            format!(
                "Installer succeeded but restoring Windows version '{version}' failed (exit {}): {}",
                restore.exit_code,
                tail(&restore.output, 1200)
            ),
            backup_target.clone(),
        ));
    }

    emit(progress, "Waiting for wineserver to exit…");
    let idle_wait_spec = scoped(protontricks_wait_wineserver(game.app_id), steam_root);
    if !wait_for_prefix_idle(
        &pfx,
        Some(&mut *runner),
        Some(&idle_wait_spec),
        15_000,
    ) {
        return Ok(PrepareOutcome::fail(
            "A wineserver is still running on this prefix; close it and verify again.",
            backup_target.clone(),
        ));
    }
    emit(progress, "Verifying runtimes…");
    let after = proton::read_runtime_status(&pfx);
    if !after.ready() {
        return Ok(PrepareOutcome::fail(
            format!(
                "Runtimes still missing after setup: {}",
                after.missing.join(", ")
            ),
            backup_target.clone(),
        ));
    }
    Ok(PrepareOutcome::ok(
        "Prefix prepared: .NET 4.8 and VC++ 2022 ready.",
        backup_target.clone(),
    ))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{prefix_lock, proc};

    const PREFIX_ROOT: &str = "/tmp/flingtests/prefix root";
    const PROTON_DIR: &str = "/tmp/flingtests/GE-Proton 10 25";

    const EMPTY_REG: &str = "WINE REGISTRY Version 2\n#arch=win64\n";
    const READY_REG: &str = r#"WINE REGISTRY Version 2
#arch=win64
[Software\\Microsoft\\NET Framework Setup\\NDP\\v4\\Full] 1
"Install"=dword:00000001
"Release"=dword:00081f60
[Software\\Wow6432Node\\Microsoft\\NET Framework Setup\\NDP\\v4\\Full] 1
"Install"=dword:00000001
"Release"=dword:00081f60
[Software\\Microsoft\\VisualStudio\\14.0\\VC\\Runtimes\\x64] 1
"Installed"=dword:00000001
"Major"=dword:0000000e
"Minor"=dword:0000002e
[Software\\Wow6432Node\\Microsoft\\VisualStudio\\14.0\\VC\\Runtimes\\x86] 1
"Installed"=dword:00000001
"Major"=dword:0000000e
"Minor"=dword:0000002e
"#;

    static NEXT_TEMP: AtomicU64 = AtomicU64::new(0);

    fn new_temp_dir() -> PathBuf {
        let n = NEXT_TEMP.fetch_add(1, Ordering::Relaxed);
        let dir = std::env::temp_dir().join(format!(
            "flingtests-prep-{}-{n}",
            std::process::id()
        ));
        std::fs::create_dir_all(&dir).unwrap();
        std::fs::canonicalize(&dir).unwrap()
    }

    struct FakeRunner {
        calls: Vec<ProcessSpec>,
        handler: Box<dyn FnMut(&ProcessSpec) -> (i32, String)>,
    }

    impl FakeRunner {
        fn new<F: FnMut(&ProcessSpec) -> (i32, String) + 'static>(handler: F) -> Self {
            Self {
                calls: Vec::new(),
                handler: Box::new(handler),
            }
        }
    }

    impl ProcessRunner for FakeRunner {
        fn run(&mut self, spec: &ProcessSpec) -> Result<RunOutput, Error> {
            self.calls.push(spec.clone());
            let (exit_code, output) = (self.handler)(spec);
            Ok(RunOutput { exit_code, output })
        }
    }

    fn proton_dir(root: &Path) -> String {
        let dir = root.join("Proton 10");
        std::fs::create_dir_all(&dir).unwrap();
        std::fs::write(dir.join("proton"), "").unwrap();
        dir.to_string_lossy().into_owned()
    }

    #[cfg(unix)]
    fn link_pfx_to_self(prefix: &Path) {
        std::os::unix::fs::symlink(".", prefix.join("pfx")).unwrap();
    }

    fn start_test_env(root: &Path) {
        proc::set_fake_processes(Vec::new());
        prefix_lock::set_test_state_dir(Some(root.join("state")));
    }

    fn end_test_env() {
        proc::clear_fake_processes();
        prefix_lock::set_test_state_dir(None);
    }

    fn args(spec: &ProcessSpec) -> Vec<&str> {
        spec.arguments.iter().map(String::as_str).collect()
    }

    #[test]
    fn missing_verbs_truth_table() {
        assert!(missing_verbs(&RuntimeStatus {
            dotnet_ready: true,
            vc_ready: true,
            ..Default::default()
        })
        .is_empty());
        assert_eq!(
            missing_verbs(&RuntimeStatus {
                dotnet_ready: true,
                vc_ready: false,
                ..Default::default()
            }),
            vec!["vcrun2022"]
        );
        assert_eq!(
            missing_verbs(&RuntimeStatus {
                dotnet_ready: false,
                vc_ready: true,
                ..Default::default()
            }),
            vec!["dotnet48"]
        );
        assert_eq!(
            missing_verbs(&RuntimeStatus {
                dotnet_ready: false,
                vc_ready: false,
                ..Default::default()
            }),
            vec!["vcrun2022", "dotnet48"]
        );
    }

    #[test]
    fn missing_verbs_reports_nothing_for_a_ready_status() {
        let status = RuntimeStatus {
            dotnet_ready: true,
            vc_ready: true,
            ..Default::default()
        };
        assert!(missing_verbs(&status).is_empty());
    }

    #[test]
    fn version_token_accepts_known_wine_tokens_case_preserved() {
        for (raw, expected) in [
            ("win10", "win10"),
            ("win11", "win11"),
            ("winxp", "winxp"),
            (" win7\r\n", "win7"),
        ] {
            assert_eq!(validate_version_token(raw).unwrap(), expected);
        }
    }

    #[test]
    fn version_token_rejects_everything_else() {
        for raw in ["windows10", "WIN10", "", "   ", "win10 extra"] {
            assert!(matches!(
                validate_version_token(raw),
                Err(Error::Prepare(_))
            ));
        }
    }

    #[test]
    fn umu_init_command_is_exact_argv_without_a_shell() {
        let spec = umu_init_command(PREFIX_ROOT, PROTON_DIR);
        assert_eq!(spec.executable, "umu-run");
        assert_eq!(args(&spec), vec![""]);
        assert_eq!(spec.environment["WINEPREFIX"], PREFIX_ROOT);
        assert_eq!(spec.environment["PROTONPATH"], PROTON_DIR);
        assert_eq!(spec.environment["GAMEID"], "umu-default");
        assert_eq!(spec.environment["STORE"], "none");
        assert_eq!(spec.environment.len(), 4);
        assert!(!spec.environment.contains_key("PROTON_VERB"));
        let command = spec.to_command(None, &[]);
        assert_eq!(
            command.get_args().collect::<Vec<_>>(),
            vec![std::ffi::OsStr::new("")]
        );
    }

    #[test]
    fn umu_winetricks_orders_only_missing_known_verbs() {
        let spec = umu_winetricks_command(PREFIX_ROOT, PROTON_DIR, &["dotnet48", "vcrun2022"]);
        assert_eq!(spec.executable, "umu-run");
        assert_eq!(
            args(&spec),
            vec!["winetricks", "--force", "vcrun2022", "dotnet48"]
        );
        assert_eq!(spec.environment["WINEPREFIX"], PREFIX_ROOT);
        assert_eq!(spec.environment["PROTONPATH"], PROTON_DIR);
        assert_eq!(spec.environment["GAMEID"], "umu-default");
        assert_eq!(spec.environment["STORE"], "none");

        let only_one = umu_winetricks_command(PREFIX_ROOT, PROTON_DIR, &["dotnet48", "bogus"]);
        assert_eq!(
            args(&only_one),
            vec!["winetricks", "--force", "dotnet48"]
        );

        let none: Vec<&str> = Vec::new();
        let none = umu_winetricks_command(PREFIX_ROOT, PROTON_DIR, &none);
        assert_eq!(args(&none), vec!["winetricks", "--force"]);
    }

    #[test]
    fn umu_winecfg_version_query_and_restore_shapes() {
        let query = umu_winecfg_version(PREFIX_ROOT, PROTON_DIR, "win10", true);
        assert_eq!(args(&query), vec!["winecfg", "/v"]);
        assert_eq!(query.environment["PROTON_VERB"], "runinprefix");

        let restore = umu_winecfg_version(PREFIX_ROOT, PROTON_DIR, "win10", false);
        assert_eq!(args(&restore), vec!["winecfg", "-v", "win10"]);
        assert_eq!(restore.environment["PROTON_VERB"], "runinprefix");
    }

    #[test]
    fn protontricks_winetricks_starts_with_app_id_and_quiet_flag() {
        let spec = protontricks_winetricks(289070, &["vcrun2022", "dotnet48"]);
        assert_eq!(spec.executable, "protontricks");
        assert_eq!(spec.arguments[0], "289070");
        assert_eq!(spec.arguments[1], "-q");
        assert_eq!(
            args(&spec),
            vec!["289070", "-q", "--force", "vcrun2022", "dotnet48"]
        );

        let none: Vec<&str> = Vec::new();
        let none = protontricks_winetricks(289070, &none);
        assert_eq!(args(&none), vec!["289070", "-q", "--force"]);
    }

    #[test]
    fn protontricks_env_query_and_helpers_have_exact_argv() {
        let query = protontricks_env_query(289070, "/steam");
        assert_eq!(query.executable, "protontricks");
        assert_eq!(
            args(&query),
            vec![
                "-c",
                "printf \"%s\\\\0%s\\\\0\" \"$WINEPREFIX\" \"$PROTON_PATH\"",
                "289070"
            ]
        );
        assert_eq!(query.environment["STEAM_DIR"], "/steam");

        let wait = protontricks_wait_wineserver(289070);
        assert_eq!(
            args(&wait),
            vec!["-c", "timeout 5s \"$WINESERVER\" -w", "289070"]
        );
    }

    #[test]
    fn proton_dir_from_config_info_resolves_files_share_fonts() {
        let root = new_temp_dir();
        let proton_dir = root.join("GE-Proton 10 25");
        std::fs::create_dir_all(&proton_dir).unwrap();
        std::fs::write(proton_dir.join("proton"), "").unwrap();
        let prefix = root.join("prefix");
        std::fs::create_dir_all(&prefix).unwrap();
        std::fs::write(
            prefix.join("config_info"),
            format!(
                "unix\n{}/\n",
                proton_dir.join("files").join("share").join("fonts").to_string_lossy()
            ),
        )
        .unwrap();
        assert_eq!(
            proton_dir_from_config_info(&prefix.to_string_lossy()),
            Some(proton_dir.to_string_lossy().into_owned())
        );
        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn proton_dir_from_config_info_resolves_dist_share_fonts() {
        let root = new_temp_dir();
        let proton_dir = root.join("Proton - Experimental");
        std::fs::create_dir_all(&proton_dir).unwrap();
        std::fs::write(proton_dir.join("proton"), "").unwrap();
        let prefix = root.join("pfx");
        std::fs::create_dir_all(&prefix).unwrap();
        std::fs::write(
            prefix.join("config_info"),
            format!(
                "unix\n{}/\n",
                proton_dir.join("dist").join("share").join("fonts").to_string_lossy()
            ),
        )
        .unwrap();
        assert_eq!(
            proton_dir_from_config_info(&prefix.to_string_lossy()),
            Some(proton_dir.to_string_lossy().into_owned())
        );
        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn proton_dir_from_config_info_requires_the_proton_executable() {
        let root = new_temp_dir();
        let proton_dir = root.join("Proton No Binary");
        std::fs::create_dir_all(&proton_dir).unwrap();
        let prefix = root.join("prefix");
        std::fs::create_dir_all(&prefix).unwrap();
        std::fs::write(
            prefix.join("config_info"),
            format!(
                "unix\n{}/\n",
                proton_dir.join("files").join("share").join("fonts").to_string_lossy()
            ),
        )
        .unwrap();
        assert_eq!(proton_dir_from_config_info(&prefix.to_string_lossy()), None);
        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn proton_dir_from_config_info_missing_file_is_null() {
        let prefix = new_temp_dir();
        assert_eq!(proton_dir_from_config_info(&prefix.to_string_lossy()), None);
        let absent = prefix.join("absent");
        assert_eq!(proton_dir_from_config_info(&absent.to_string_lossy()), None);
        let _ = std::fs::remove_dir_all(&prefix);
    }

    #[test]
    fn protontricks_winecfg_query_restore_and_version_whitelist() {
        let query = protontricks_winecfg(289070, true, None).unwrap();
        assert_eq!(args(&query), vec!["-c", "wine winecfg /v", "289070"]);

        let restore = protontricks_winecfg(289070, false, Some("win10")).unwrap();
        assert_eq!(
            args(&restore),
            vec!["-c", "wine winecfg -v win10", "289070"]
        );

        assert!(matches!(
            protontricks_winecfg(289070, false, Some("win10; rm -rf /")),
            Err(Error::Prepare(_))
        ));
    }

    #[test]
    fn parse_windows_version_accepts_known_last_line_ignoring_leading_warnings() {
        for (raw, expected) in [
            ("win10\n", "win10"),
            (" win7\r\n", "win7"),
            (
                "lease don't report bugs to winehq.org.\nWARNING: radv is not a conformant Vulkan implementation, testing use only.\nwin11\n",
                "win11",
            ),
        ] {
            assert_eq!(parse_windows_version_output(raw).unwrap(), expected);
        }
    }

    #[test]
    fn parse_windows_version_rejects_everything_else() {
        for raw in ["", "bogus\n", "win10\nextra\n", "WINDOWS 10\n"] {
            assert!(matches!(
                parse_windows_version_output(raw),
                Err(Error::Prepare(_))
            ));
        }
    }

    #[test]
    fn external_backup_parent_and_backup_naming() {
        assert_eq!(
            external_backup_parent("/tmp/flingtests/prefix root"),
            "/tmp/flingtests/.fling-launcher-backups"
        );
        assert_eq!(
            external_backup_parent("/tmp/flingtests/prefix/"),
            "/tmp/flingtests/.fling-launcher-backups"
        );
        let stamp = "20261216-213000-abcdef";
        assert_eq!(
            backup_dir_name(Some("external-prefix"), stamp),
            "external-prefix-pre-setup-20261216-213000-abcdef"
        );
        assert_eq!(
            backup_dir_name(None, stamp),
            "pre-setup-20261216-213000-abcdef"
        );
    }

    #[test]
    fn utc_timestamp_formats_expected_shape() {
        assert_eq!(utc_timestamp(0), "19700101-000000");
        assert_eq!(utc_timestamp(1_700_000_000), "20231114-221320");
    }

    #[test]
    #[cfg(unix)]
    fn prepare_local_initializes_installs_missing_verbs_and_restores_windows_version() {
        let root = new_temp_dir();
        start_test_env(&root);
        let proton = proton_dir(&root);
        let prefix = root.join("owned prefix");
        let profile = PrefixProfile {
            id: "11111111-1111-1111-1111-111111111111".to_string(),
            label: "Owned".to_string(),
            prefix_root: prefix.to_string_lossy().into_owned(),
            proton_dir: proton,
            owned: true,
        };
        let prefix_for_runner = prefix.clone();
        let mut runner = FakeRunner::new(move |spec| {
            if spec.executable == "umu-run"
                && spec.arguments.len() == 1
                && spec.arguments[0].is_empty()
            {
                std::fs::create_dir_all(&prefix_for_runner).unwrap();
                std::fs::write(prefix_for_runner.join("system.reg"), EMPTY_REG).unwrap();
                std::os::unix::fs::symlink(".", prefix_for_runner.join("pfx")).unwrap();
                return (0, "initialized".to_string());
            }
            let joined = spec.arguments.join(" ");
            if joined == "winecfg /v" {
                return (0, "win10\n".to_string());
            }
            if joined.starts_with("winetricks ") {
                assert!(joined.contains("vcrun2022"));
                assert!(joined.contains("dotnet48"));
                std::fs::write(prefix_for_runner.join("system.reg"), READY_REG).unwrap();
                return (0, "installed".to_string());
            }
            if joined == "winecfg -v win10" {
                return (0, String::new());
            }
            (0, String::new())
        });

        let mut stages: Vec<String> = Vec::new();
        let outcome = {
            let mut progress = |stage: &str| stages.push(stage.to_string());
            prepare_local(
                &profile,
                &mut runner,
                Some(&mut progress as &mut dyn FnMut(&str)),
            )
        };
        end_test_env();

        assert!(outcome.ok, "{}", outcome.message);
        let install_stage = "Installing missing runtimes (vcrun2022, dotnet48)…";
        let restore_stage = "Restoring Windows version 'win10'…";
        assert!(stages.iter().any(|s| s == install_stage));
        assert!(stages.iter().any(|s| s == restore_stage));
        let install_pos = stages.iter().position(|s| s == install_stage).unwrap();
        let restore_pos = stages.iter().position(|s| s == restore_stage).unwrap();
        let wait_stage = "Waiting for wineserver to exit…";
        let verify_stage = "Verifying runtimes…";
        let wait_pos = stages.iter().position(|s| s == wait_stage).unwrap();
        let verify_pos = stages.iter().position(|s| s == verify_stage).unwrap();
        assert!(install_pos < restore_pos);
        assert!(restore_pos < wait_pos);
        assert!(wait_pos < verify_pos);

        let verbs: Vec<String> = runner
            .calls
            .iter()
            .map(|c| c.arguments.join(" "))
            .collect();
        assert!(verbs.iter().any(|v| v.is_empty()));
        assert!(verbs.iter().any(|v| v == "winecfg /v"));
        assert!(verbs
            .iter()
            .any(|v| v == "winetricks --force vcrun2022 dotnet48"));
        assert!(verbs.iter().any(|v| v == "winecfg -v win10"));
        let install_idx = verbs
            .iter()
            .position(|v| v == "winetricks --force vcrun2022 dotnet48")
            .unwrap();
        let restore_idx = verbs
            .iter()
            .position(|v| v == "winecfg -v win10")
            .unwrap();
        assert!(install_idx < restore_idx);
        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    #[cfg(unix)]
    fn prepare_local_restores_windows_version_when_installer_fails() {
        let root = new_temp_dir();
        start_test_env(&root);
        let proton = proton_dir(&root);
        let prefix = root.join("owned prefix");
        std::fs::create_dir_all(&prefix).unwrap();
        std::fs::write(prefix.join("system.reg"), EMPTY_REG).unwrap();
        link_pfx_to_self(&prefix);
        let profile = PrefixProfile {
            id: "22222222-2222-2222-2222-222222222222".to_string(),
            label: "Owned".to_string(),
            prefix_root: prefix.to_string_lossy().into_owned(),
            proton_dir: proton,
            owned: true,
        };
        let mut runner = FakeRunner::new(|spec| {
            let joined = spec.arguments.join(" ");
            if joined == "winecfg /v" {
                return (0, "win7\r\n".to_string());
            }
            if joined.starts_with("winetricks ") {
                return (1, "installer failed hard".to_string());
            }
            if joined == "winecfg -v win7" {
                return (0, String::new());
            }
            (0, String::new())
        });

        let outcome = prepare_local(&profile, &mut runner, None);
        end_test_env();

        assert!(!outcome.ok);
        assert!(outcome.message.contains("Installer failed"));
        assert!(outcome.message.contains("installer failed hard"));
        assert!(runner
            .calls
            .iter()
            .any(|c| c.arguments.join(" ") == "winecfg -v win7"));
        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    #[cfg(unix)]
    fn prepare_local_backs_up_existing_external_prefix_before_installing_missing_verbs() {
        let root = new_temp_dir();
        start_test_env(&root);
        let proton = proton_dir(&root);
        let prefix = root.join("external-prefix");
        std::fs::create_dir_all(&prefix).unwrap();
        std::fs::write(prefix.join("system.reg"), EMPTY_REG).unwrap();
        link_pfx_to_self(&prefix);
        let profile = PrefixProfile {
            id: "33333333-3333-3333-3333-333333333333".to_string(),
            label: "External".to_string(),
            prefix_root: prefix.to_string_lossy().into_owned(),
            proton_dir: proton,
            owned: false,
        };
        let prefix_for_runner = prefix.clone();
        let mut runner = FakeRunner::new(move |spec| {
            if spec.executable == "cp" {
                let dest = spec.arguments.last().unwrap();
                std::fs::create_dir_all(dest).unwrap();
                std::fs::write(Path::new(dest).join("system.reg"), EMPTY_REG).unwrap();
                return (0, String::new());
            }
            let joined = spec.arguments.join(" ");
            if joined == "winecfg /v" {
                return (0, "win10\n".to_string());
            }
            if joined.starts_with("winetricks ") {
                std::fs::write(prefix_for_runner.join("system.reg"), READY_REG).unwrap();
                return (0, "installed".to_string());
            }
            if joined == "winecfg -v win10" {
                return (0, String::new());
            }
            (0, String::new())
        });

        let outcome = prepare_local(&profile, &mut runner, None);
        end_test_env();

        assert!(outcome.ok, "{}", outcome.message);
        let backup = outcome.backup_path.expect("backup path");
        assert!(Path::new(&backup).join("pfx").is_dir());
        let backup_path = Path::new(&backup);
        assert_eq!(
            backup_path.parent().unwrap().file_name().unwrap(),
            ".fling-launcher-backups"
        );
        assert!(backup_path
            .file_name()
            .unwrap()
            .to_string_lossy()
            .starts_with("external-prefix-pre-setup-"));
        let backup_index = runner
            .calls
            .iter()
            .position(|c| c.executable == "cp")
            .unwrap();
        let install_index = runner
            .calls
            .iter()
            .position(|c| c.arguments.join(" ").starts_with("winetricks "))
            .unwrap();
        assert!(backup_index < install_index);
        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    #[cfg(unix)]
    fn prepare_steam_backs_up_then_installs_only_missing_verbs_and_restores_version() {
        let root = new_temp_dir();
        start_test_env(&root);
        let proton = proton_dir(&root);
        let compat = root.join("compatdata").join("289070");
        let pfx = compat.join("pfx");
        std::fs::create_dir_all(&pfx).unwrap();
        std::fs::write(pfx.join("system.reg"), EMPTY_REG).unwrap();
        std::fs::write(
            compat.join("config_info"),
            format!(
                "unix\n{}/files/share/fonts/\n",
                proton
            ),
        )
        .unwrap();
        let game = SteamGame {
            app_id: 289070,
            name: "Civ VI".to_string(),
            install_dir: root.join("game").to_string_lossy().into_owned(),
            steam_root: root.join("steam").to_string_lossy().into_owned(),
            compat_data: compat.to_string_lossy().into_owned(),
        };
        let pfx_str = pfx.to_string_lossy().into_owned();
        let proton_str = proton.clone();
        let pfx_for_runner = pfx.clone();
        let mut runner = FakeRunner::new(move |spec| {
            if spec.executable == "cp" {
                let dest = spec.arguments.last().unwrap();
                std::fs::create_dir_all(dest).unwrap();
                std::fs::write(Path::new(dest).join("system.reg"), EMPTY_REG).unwrap();
                return (0, String::new());
            }
            let joined = spec.arguments.join(" ");
            if joined.contains("printf") {
                return (0, format!("{pfx_str}\0{proton_str}\0"));
            }
            if joined.contains("timeout 5s") {
                return (0, String::new());
            }
            if joined.contains("wine winecfg /v") {
                return (0, "win10\n".to_string());
            }
            if joined.contains(" -q ") {
                std::fs::write(pfx_for_runner.join("system.reg"), READY_REG).unwrap();
                return (0, "installed".to_string());
            }
            if joined.contains("wine winecfg -v win10") {
                return (0, String::new());
            }
            (0, String::new())
        });

        let mut stages: Vec<String> = Vec::new();
        let outcome = {
            let mut progress = |stage: &str| stages.push(stage.to_string());
            prepare_steam(
                &game,
                &game.steam_root,
                &mut runner,
                Some(&mut progress as &mut dyn FnMut(&str)),
            )
        };
        end_test_env();

        assert!(outcome.ok, "{}", outcome.message);
        let backup_stage = "Backing up prefix…";
        let install_stage =
            "Installing missing runtimes (vcrun2022, dotnet48) via protontricks…";
        let restore_stage = "Restoring Windows version 'win10'…";
        let backup_pos = stages.iter().position(|s| s == backup_stage).unwrap();
        let install_pos = stages.iter().position(|s| s == install_stage).unwrap();
        let restore_pos = stages.iter().position(|s| s == restore_stage).unwrap();
        let wait_pos = stages
            .iter()
            .position(|s| s == "Waiting for wineserver to exit…")
            .unwrap();
        let verify_pos = stages
            .iter()
            .position(|s| s == "Verifying runtimes…")
            .unwrap();
        assert!(backup_pos < install_pos);
        assert!(install_pos < restore_pos);
        assert!(restore_pos < wait_pos);
        assert!(wait_pos < verify_pos);
        let backup = outcome.backup_path.expect("backup path");
        assert!(Path::new(&backup).join("pfx").is_dir());

        let joined_calls: Vec<String> = runner
            .calls
            .iter()
            .map(|c| c.arguments.join(" "))
            .collect();
        let backup_index = runner
            .calls
            .iter()
            .position(|c| c.executable == "cp")
            .unwrap();
        let query_index = joined_calls
            .iter()
            .position(|a| a.contains("wine winecfg /v"))
            .unwrap();
        let install_index = joined_calls
            .iter()
            .position(|a| a.contains(" -q "))
            .unwrap();
        let restore_index = joined_calls
            .iter()
            .position(|a| a.contains("wine winecfg -v win10"))
            .unwrap();
        assert!(backup_index < query_index);
        assert!(query_index < install_index);
        assert!(install_index < restore_index);
        assert!(joined_calls[install_index].contains("vcrun2022"));
        assert!(joined_calls[install_index].contains("dotnet48"));
        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    #[cfg(unix)]
    fn prepare_steam_aborts_before_install_when_prefix_or_proton_disagrees() {
        let root = new_temp_dir();
        start_test_env(&root);
        let proton = proton_dir(&root);
        let compat = root.join("compatdata").join("289070");
        let pfx = compat.join("pfx");
        std::fs::create_dir_all(&pfx).unwrap();
        std::fs::write(pfx.join("system.reg"), EMPTY_REG).unwrap();
        std::fs::write(
            compat.join("config_info"),
            format!(
                "unix\n{}/files/share/fonts/\n",
                proton
            ),
        )
        .unwrap();
        let game = SteamGame {
            app_id: 289070,
            name: "Civ VI".to_string(),
            install_dir: root.join("game").to_string_lossy().into_owned(),
            steam_root: root.join("steam").to_string_lossy().into_owned(),
            compat_data: compat.to_string_lossy().into_owned(),
        };
        let pfx_str = pfx.to_string_lossy().into_owned();
        let other_proton = root.join("Other Proton").to_string_lossy().into_owned();
        let mut runner = FakeRunner::new(move |spec| {
            let joined = spec.arguments.join(" ");
            if joined.contains("printf") {
                return (0, format!("{pfx_str}\0{other_proton}\0"));
            }
            (0, String::new())
        });

        let outcome = prepare_steam(&game, &game.steam_root, &mut runner, None);
        end_test_env();

        assert!(!outcome.ok);
        assert!(outcome
            .message
            .contains("Start this game once with its selected Proton"));
        assert!(!runner.calls.iter().any(|c| c.executable == "cp"));
        assert!(!runner
            .calls
            .iter()
            .any(|c| c.arguments.join(" ").contains(" -q ")));
        let _ = std::fs::remove_dir_all(&root);
    }
}
