//! Port of `FlingLauncher.Core/Services/GameLaunch.cs`: launch commands for local games and
//! trainers, both backends. Command builders are pure and tested; execution uses
//! `std::process::Command` with argument vectors only, never a shell.

use std::collections::HashMap;
use std::fmt;
use std::io::{BufRead, BufReader};
use std::path::Path;
use std::process::Stdio;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex};
use std::thread;

use crate::download;
use crate::faugus;
use crate::model::{LocalGame, PrefixProfile, SteamGame};
use crate::prefix::ProcessSpec;
use crate::proc::RunningTarget;

/// Environment keys a child must not inherit when the launcher sets explicit selectors.
pub const INHERITED_KEYS_TO_STRIP: [&str; 17] = [
    "PROTON_VERSION",
    "WINE",
    "WINEPREFIX",
    "WINESERVER",
    "WINELOADER",
    "WINEARCH",
    "WINETRICKS",
    "WINEDLLOVERRIDES",
    "STEAM_RUNTIME",
    "STEAM_COMPAT_CLIENT_INSTALL_PATH",
    "STEAM_COMPAT_DATA_PATH",
    "SteamAppId",
    "SteamGameId",
    "PROTON_VERB",
    "PROTONPATH",
    "GAMEID",
    "STORE",
];

/// Error type for launch command assembly and child startup.
#[derive(Debug)]
pub enum Error {
    RefusedUrl(String),
    InvalidFaugusGameId(String),
    Spawn {
        executable: String,
        message: String,
    },
}

impl fmt::Display for Error {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Error::RefusedUrl(msg) => write!(f, "{msg}"),
            Error::InvalidFaugusGameId(msg) => write!(f, "{msg}"),
            Error::Spawn { message, .. } => write!(f, "{message}"),
        }
    }
}

impl std::error::Error for Error {}

fn parent_dir(exe: &str) -> Option<String> {
    Path::new(exe)
        .parent()
        .map(|p| p.to_string_lossy().into_owned())
}

/// Local game launch: umu-run <absolute game.exe>, PROTON_VERB=waitforexitandrun, profile
/// prefix/Proton env, cwd the game executable's parent.
pub fn local_game_command(game: &LocalGame, profile: &PrefixProfile) -> ProcessSpec {
    ProcessSpec::new("umu-run", vec![game.game_exe.clone()])
        .env("WINEPREFIX", profile.prefix_root.clone())
        .env("PROTONPATH", profile.proton_dir.clone())
        .env("GAMEID", "umu-default")
        .env("STORE", "none")
        .env("PROTON_VERB", "waitforexitandrun")
        .with_working_directory(parent_dir(&game.game_exe))
}

/// Local trainer join: umu-run <trainer.exe> with PROTON_VERB=runinprefix and the same
/// profile/runner env; working directory inherited from the game profile (the game's cwd), no shell.
pub fn local_trainer_command(
    trainer_exe: &str,
    profile: &PrefixProfile,
    game_cwd: Option<&str>,
) -> ProcessSpec {
    ProcessSpec::new("umu-run", vec![trainer_exe.to_string()])
        .env("WINEPREFIX", profile.prefix_root.clone())
        .env("PROTONPATH", profile.proton_dir.clone())
        .env("GAMEID", "umu-default")
        .env("STORE", "none")
        .env("PROTON_VERB", "runinprefix")
        .with_working_directory(game_cwd.map(str::to_owned))
}

/// Native Steam trainer join against the LIVE session's runner: `<active proton>/proton
/// runinprefix <trainer.exe>` with STEAM_COMPAT_* and Steam AppID env from the resolved target.
pub fn steam_trainer_command(
    trainer_exe: &str,
    game: &SteamGame,
    target: &RunningTarget,
    steam_root: &str,
) -> ProcessSpec {
    let proton_executable = Path::new(&target.proton_dir)
        .join("proton")
        .to_string_lossy()
        .into_owned();
    ProcessSpec::new(
        proton_executable,
        vec!["runinprefix".to_string(), trainer_exe.to_string()],
    )
    .env("STEAM_COMPAT_CLIENT_INSTALL_PATH", steam_root)
    .env("STEAM_COMPAT_DATA_PATH", game.compat_data.clone())
    .env("SteamAppId", game.app_id.to_string())
    .env("SteamGameId", game.app_id.to_string())
    .env("WINEPREFIX", target.prefix_canonical.clone())
    .with_working_directory(Some(target.prefix_canonical.clone()))
}

/// Steam game open via steam:// URL. Steam owns every launch setting.
pub fn steam_open_command(app_id: u32) -> ProcessSpec {
    if cfg!(windows) {
        ProcessSpec {
            executable: format!("steam://rungameid/{app_id}"),
            arguments: Vec::new(),
            environment: HashMap::new(),
            working_directory: None,
            use_shell_execute: true,
        }
    } else {
        ProcessSpec::new("xdg-open", vec![format!("steam://rungameid/{app_id}")])
    }
}

/// Opens a verified FLiNG https:// URL in the default browser.
pub fn open_fling_url_command(uri: &str) -> Result<ProcessSpec, Error> {
    if !download::is_same_fling_origin(uri) {
        return Err(Error::RefusedUrl(format!(
            "Refusing to open a non-FLiNG URL: {uri}"
        )));
    }
    if cfg!(windows) {
        Ok(ProcessSpec {
            executable: uri.to_string(),
            arguments: Vec::new(),
            environment: HashMap::new(),
            working_directory: None,
            use_shell_execute: true,
        })
    } else {
        Ok(ProcessSpec::new("xdg-open", vec![uri.to_string()]))
    }
}

/// Native Windows game launch: direct executable, no shell.
pub fn windows_game_command(game: &LocalGame) -> ProcessSpec {
    ProcessSpec::new(game.game_exe.clone(), Vec::new())
        .with_working_directory(parent_dir(&game.game_exe))
}

/// Native Windows trainer launch: direct executable, no shell.
pub fn windows_trainer_command(trainer_exe: &str, working_dir: Option<&str>) -> ProcessSpec {
    ProcessSpec::new(trainer_exe.to_string(), Vec::new()).with_working_directory(
        working_dir
            .map(str::to_owned)
            .or_else(|| parent_dir(trainer_exe)),
    )
}

/// Turns Windows Defender / UAC Win32 errors into actionable guidance.
pub fn format_launch_error(err: &(dyn std::error::Error + 'static)) -> String {
    #[cfg(windows)]
    {
        if let Some(io_err) = err.downcast_ref::<std::io::Error>() {
            if let Some(code) = io_err.raw_os_error() {
                match code {
                    225 => return "Windows Defender blocked this executable (detected as potentially unwanted). Restore or allow it in Windows Security if you trust the download.".to_string(),
                    740 => return "This executable requires Administrator privileges (UAC). Run FLiNG Launcher as Administrator or launch the trainer elevated.".to_string(),
                    5 => return "Access denied starting the executable (antivirus quarantine or permissions).".to_string(),
                    _ => {}
                }
            }
        }
    }
    err.to_string()
}

/// Delegated Faugus launch (Linux): faugus-launcher --game <validated id>.
pub fn faugus_open_command(faugus_game_id: &str) -> Result<ProcessSpec, Error> {
    if !faugus::is_valid_game_id(faugus_game_id) {
        return Err(Error::InvalidFaugusGameId(format!(
            "Invalid Faugus gameid '{faugus_game_id}'."
        )));
    }
    Ok(ProcessSpec::new(
        "faugus-launcher",
        vec!["--game".to_string(), faugus_game_id.to_string()],
    ))
}

/// A started child process tracked by [`ProcessHost`].
pub struct RunningChild {
    pub id: u64,
    pub pid: u32,
    pub role: String,
    log: Arc<Mutex<String>>,
    exit_code: Mutex<Option<i32>>,
}

impl RunningChild {
    /// Exit code once the child has been reaped; None while it is still running.
    pub fn exit_code(&self) -> Option<i32> {
        *self
            .exit_code
            .lock()
            .unwrap_or_else(|e| e.into_inner())
    }
}

pub type StartedCallback = Arc<dyn Fn(&RunningChild) + Send + Sync>;
pub type ExitedCallback = Arc<dyn Fn(&RunningChild, i32) + Send + Sync>;

/// Spawn seam: how a prepared [`std::process::Command`] becomes a child. Production uses
/// `Command::spawn`; tests inject failing or scripted spawns without touching real binaries.
pub type SpawnFn =
    dyn Fn(&mut std::process::Command) -> std::io::Result<std::process::Child> + Send + Sync;

struct ProcessHostInner {
    children: Mutex<Vec<Arc<RunningChild>>>,
    next_id: AtomicU64,
    started: Mutex<Option<StartedCallback>>,
    exited: Mutex<Option<ExitedCallback>>,
    spawn: Arc<SpawnFn>,
}

/// Launches and reaps child processes, keeping a bounded log tail. Distinguishes started vs
/// exited; never claims the game was detected from a spawn alone.
pub struct ProcessHost {
    inner: Arc<ProcessHostInner>,
}

impl Default for ProcessHost {
    fn default() -> Self {
        Self::new()
    }
}

impl ProcessHost {
    pub fn new() -> Self {
        Self::with_spawn(Arc::new(|cmd| cmd.spawn()))
    }

    pub fn with_spawn(spawn: Arc<SpawnFn>) -> Self {
        Self {
            inner: Arc::new(ProcessHostInner {
                children: Mutex::new(Vec::new()),
                next_id: AtomicU64::new(1),
                started: Mutex::new(None),
                exited: Mutex::new(None),
                spawn,
            }),
        }
    }

    pub fn children(&self) -> Vec<Arc<RunningChild>> {
        self.inner
            .children
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .clone()
    }

    pub fn set_on_started(&self, callback: Option<StartedCallback>) {
        *self
            .inner
            .started
            .lock()
            .unwrap_or_else(|e| e.into_inner()) = callback;
    }

    pub fn set_on_exited(&self, callback: Option<ExitedCallback>) {
        *self
            .inner
            .exited
            .lock()
            .unwrap_or_else(|e| e.into_inner()) = callback;
    }

    pub fn start(
        &self,
        spec: &ProcessSpec,
        role: &str,
        extra_env: &[(&str, &str)],
    ) -> Result<Arc<RunningChild>, Error> {
        let mut cmd = spec.to_command(None, extra_env);
        if !spec.use_shell_execute {
            cmd.stdout(Stdio::piped());
            cmd.stderr(Stdio::piped());
        }
        let mut child = (self.inner.spawn)(&mut cmd).map_err(|e| Error::Spawn {
            executable: spec.executable.clone(),
            message: e.to_string(),
        })?;
        let pid = child.id();
        let id = self.inner.next_id.fetch_add(1, Ordering::Relaxed);
        let log = Arc::new(Mutex::new(String::new()));
        let running = Arc::new(RunningChild {
            id,
            pid,
            role: role.to_string(),
            log: log.clone(),
            exit_code: Mutex::new(None),
        });
        self.inner
            .children
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .push(running.clone());

        let mut readers = Vec::new();
        if !spec.use_shell_execute {
            if let Some(stdout) = child.stdout.take() {
                let log = log.clone();
                readers.push(thread::spawn(move || read_stream(stdout, log)));
            }
            if let Some(stderr) = child.stderr.take() {
                let log = log.clone();
                readers.push(thread::spawn(move || read_stream(stderr, log)));
            }
        }

        let inner = self.inner.clone();
        let tracked = running.clone();
        thread::spawn(move || {
            let code = match child.wait() {
                Ok(status) => status.code().unwrap_or(-1),
                Err(_) => -1,
            };
            for reader in readers {
                let _ = reader.join();
            }
            *tracked
                .exit_code
                .lock()
                .unwrap_or_else(|e| e.into_inner()) = Some(code);
            inner
                .children
                .lock()
                .unwrap_or_else(|e| e.into_inner())
                .retain(|c| c.id != tracked.id);
            let callback = inner
                .exited
                .lock()
                .unwrap_or_else(|e| e.into_inner())
                .clone();
            if let Some(callback) = callback {
                callback(&tracked, code);
            }
        });

        let callback = self
            .inner
            .started
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .clone();
        if let Some(callback) = callback {
            callback(&running);
        }
        Ok(running)
    }

    /// The bounded log tail; never raw /proc contents, only this child's output.
    pub fn tail(&self, child: &RunningChild, lines: usize) -> String {
        let log = child.log.lock().unwrap_or_else(|e| e.into_inner());
        let all: Vec<&str> = log.split('\n').filter(|l| !l.is_empty()).collect();
        let start = all.len().saturating_sub(lines);
        all[start..].join("\n")
    }
}

fn read_stream<R: std::io::Read>(stream: R, log: Arc<Mutex<String>>) {
    let reader = BufReader::new(stream);
    for line in reader.lines() {
        let Ok(line) = line else { break };
        append_log(&log, &line);
    }
}

fn append_log(log: &Arc<Mutex<String>>, text: &str) {
    let mut guard = log.lock().unwrap_or_else(|e| e.into_inner());
    guard.push_str(text);
    guard.push('\n');
    if guard.len() > 64 * 1024 {
        let mut start = guard.len() - 16 * 1024;
        while start < guard.len() && !guard.is_char_boundary(start) {
            start += 1;
        }
        let tail = guard[start..].to_string();
        guard.clear();
        guard.push_str(&tail);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn profile() -> PrefixProfile {
        PrefixProfile {
            id: "11111111-1111-1111-1111-111111111111".to_string(),
            label: "Shared prefix".to_string(),
            prefix_root: "/tmp/flingtests/prefix root".to_string(),
            proton_dir: "/tmp/flingtests/GE-Proton 10 25".to_string(),
            owned: false,
        }
    }

    const GAME_EXE: &str = "/tmp/flingtests/Game Dir/Game.exe";
    const TRAINER_EXE: &str = "/tmp/flingtests/trainer dir/trainer.exe";

    fn game() -> LocalGame {
        LocalGame {
            id: "22222222-2222-2222-2222-222222222222".to_string(),
            name: "Game Dir".to_string(),
            game_exe: GAME_EXE.to_string(),
            running_exe: String::new(),
            profile_id: profile().id,
        }
    }

    fn steam_fixture() -> SteamGame {
        SteamGame {
            app_id: 289070,
            name: "Sid Meier's Civilization VI".to_string(),
            install_dir: "/home/player/SteamLibrary/steamapps/common/Sid Meier's Civilization VI".to_string(),
            steam_root: "/home/player/.local/share/Steam".to_string(),
            compat_data: "/home/player/SteamLibrary/steamapps/compatdata/289070".to_string(),
        }
    }

    fn target() -> RunningTarget {
        RunningTarget {
            prefix_canonical: "/home/player/SteamLibrary/steamapps/compatdata/289070/pfx".to_string(),
            proton_dir: "/home/player/.local/share/Steam/compatibilitytools.d/Proton - Experimental".to_string(),
            wineserver_pid: 4242,
            steam_app_id: Some(289070),
        }
    }

    fn command_args(spec: &ProcessSpec) -> Vec<String> {
        spec.to_command(None, &[])
            .get_args()
            .map(|a| a.to_string_lossy().into_owned())
            .collect()
    }

    #[test]
    fn local_game_command_uses_absolute_exe_and_its_parent_directory() {
        let profile = profile();
        let spec = local_game_command(&game(), &profile);
        assert_eq!(spec.executable, "umu-run");
        assert_eq!(spec.arguments, vec![GAME_EXE]);
        assert_eq!(spec.working_directory.as_deref(), Some("/tmp/flingtests/Game Dir"));
        assert_eq!(spec.environment["PROTON_VERB"], "waitforexitandrun");
        assert_eq!(spec.environment["WINEPREFIX"], profile.prefix_root);
        assert_eq!(spec.environment["PROTONPATH"], profile.proton_dir);
        assert_eq!(spec.environment["GAMEID"], "umu-default");
        assert_eq!(spec.environment["STORE"], "none");

        let command = spec.to_command(None, &[]);
        assert_eq!(command_args(&spec), vec![GAME_EXE]);
        assert_eq!(command.get_current_dir(), Some(Path::new("/tmp/flingtests/Game Dir")));
        assert!(!spec.use_shell_execute);
    }

    #[test]
    fn local_trainer_command_joins_the_prefix_with_runinprefix() {
        let profile = profile();
        let spec = local_trainer_command(TRAINER_EXE, &profile, Some("/tmp/flingtests/Game Dir"));
        assert_eq!(spec.executable, "umu-run");
        assert_eq!(spec.arguments, vec![TRAINER_EXE]);
        assert_eq!(spec.working_directory.as_deref(), Some("/tmp/flingtests/Game Dir"));
        assert_eq!(spec.environment["PROTON_VERB"], "runinprefix");
        assert_eq!(spec.environment["WINEPREFIX"], profile.prefix_root);
        assert_eq!(spec.environment["PROTONPATH"], profile.proton_dir);
    }

    #[test]
    fn steam_trainer_command_uses_the_active_proton_and_app_id_env() {
        let game = steam_fixture();
        let target = target();
        let spec = steam_trainer_command(TRAINER_EXE, &game, &target, &game.steam_root);
        assert_eq!(
            spec.executable,
            format!("{}/proton", target.proton_dir)
        );
        assert_eq!(
            spec.arguments,
            vec!["runinprefix".to_string(), TRAINER_EXE.to_string()]
        );
        assert_eq!(
            spec.environment["STEAM_COMPAT_CLIENT_INSTALL_PATH"],
            "/home/player/.local/share/Steam"
        );
        assert_eq!(spec.environment["STEAM_COMPAT_DATA_PATH"], game.compat_data);
        assert_eq!(spec.environment["SteamAppId"], "289070");
        assert_eq!(spec.environment["SteamGameId"], "289070");
        assert_eq!(spec.environment["WINEPREFIX"], target.prefix_canonical);
        assert_eq!(
            spec.working_directory.as_deref(),
            Some(target.prefix_canonical.as_str())
        );
    }

    #[test]
    fn faugus_open_command_passes_the_game_id_as_argv() {
        let spec = faugus_open_command("civ6").unwrap();
        assert_eq!(spec.executable, "faugus-launcher");
        assert_eq!(spec.arguments, vec!["--game", "civ6"]);
    }

    #[test]
    fn faugus_open_command_rejects_invalid_game_id() {
        for bad in ["../escape", "--flag", "has space", ""] {
            assert!(matches!(
                faugus_open_command(bad),
                Err(Error::InvalidFaugusGameId(_))
            ));
        }
    }

    #[test]
    fn steam_open_command_uses_steam_url() {
        let spec = steam_open_command(289070);
        if cfg!(windows) {
            assert_eq!(spec.executable, "steam://rungameid/289070");
            assert!(spec.arguments.is_empty());
            assert!(spec.use_shell_execute);
        } else {
            assert_eq!(spec.executable, "xdg-open");
            assert_eq!(spec.arguments, vec!["steam://rungameid/289070"]);
        }
    }

    #[test]
    fn open_fling_url_command_accepts_fling_urls_and_refuses_other_origins() {
        let spec = open_fling_url_command("https://flingtrainer.com/trainer/stray-trainer/").unwrap();
        if cfg!(windows) {
            assert!(spec.use_shell_execute);
        } else {
            assert_eq!(spec.executable, "xdg-open");
            assert_eq!(
                spec.arguments,
                vec!["https://flingtrainer.com/trainer/stray-trainer/"]
            );
        }
        assert!(matches!(
            open_fling_url_command("https://example.com/trainer/x/"),
            Err(Error::RefusedUrl(_))
        ));
        assert!(matches!(
            open_fling_url_command("http://flingtrainer.com/trainer/x/"),
            Err(Error::RefusedUrl(_))
        ));
    }

    #[test]
    fn windows_game_and_trainer_commands_run_directly_without_shell() {
        let game = LocalGame {
            id: "00000000-0000-0000-0000-000000000000".to_string(),
            name: "Demo".to_string(),
            game_exe: r"D:\Games\Demo\demo.exe".to_string(),
            running_exe: String::new(),
            profile_id: "00000000-0000-0000-0000-000000000000".to_string(),
        };
        let game_spec = windows_game_command(&game);
        assert_eq!(game_spec.executable, r"D:\Games\Demo\demo.exe");
        assert!(game_spec.arguments.is_empty());
        assert!(!game_spec.use_shell_execute);

        let trainer_spec = windows_trainer_command(r"C:\Trainers\trainer.exe", Some(r"D:\Games\Demo"));
        assert_eq!(trainer_spec.executable, r"C:\Trainers\trainer.exe");
        assert_eq!(trainer_spec.working_directory.as_deref(), Some(r"D:\Games\Demo"));
        assert!(!trainer_spec.use_shell_execute);

        let trainer_path = if cfg!(windows) {
            r"C:\Trainers\trainer.exe"
        } else {
            "/tmp/trainers/trainer.exe"
        };
        let expected_cwd = if cfg!(windows) {
            r"C:\Trainers"
        } else {
            "/tmp/trainers"
        };
        let default_cwd = windows_trainer_command(trainer_path, None);
        assert_eq!(default_cwd.working_directory.as_deref(), Some(expected_cwd));
    }

    #[test]
    fn process_spec_to_command_uses_argv_and_strips_wine_inheritance() {
        let spec = local_game_command(&game(), &profile());
        let command = spec.to_command(None, &[]);
        assert_eq!(command_args(&spec), vec![GAME_EXE]);
        let envs: Vec<(String, Option<String>)> = command
            .get_envs()
            .map(|(k, v)| {
                (
                    k.to_string_lossy().into_owned(),
                    v.map(|v| v.to_string_lossy().into_owned()),
                )
            })
            .collect();
        assert!(envs
            .iter()
            .any(|(k, v)| k == "PROTON_VERSION" && v.is_none()));
        assert!(envs.iter().any(|(k, v)| k == "WINEPREFIX"
            && v.as_deref() == Some("/tmp/flingtests/prefix root")));
    }

    #[test]
    fn format_launch_error_returns_message() {
        let err = std::io::Error::new(std::io::ErrorKind::NotFound, "missing exe");
        assert!(format_launch_error(&err).contains("missing exe"));
    }

    #[test]
    fn process_host_spawn_failure_surfaces_without_starting() {
        let host = ProcessHost::with_spawn(Arc::new(|_cmd| {
            Err(std::io::Error::new(
                std::io::ErrorKind::NotFound,
                "no such exe",
            ))
        }));
        let spec = ProcessSpec::new("definitely-missing-binary", vec![]);
        let err = match host.start(&spec, "Game", &[]) {
            Ok(_) => panic!("start must fail with the injected spawn error"),
            Err(e) => e,
        };
        assert!(matches!(err, Error::Spawn { .. }), "{err:?}");
        assert!(host.children().is_empty());
    }

    #[test]
    fn process_host_injected_spawner_controls_child() {
        use std::process::{Command, Stdio};
        let host = ProcessHost::with_spawn(Arc::new(|_cmd: &mut Command| {
            Command::new("/bin/sh")
                .args(["-c", "echo from-spawner; exit 7"])
                .stdout(Stdio::piped())
                .stderr(Stdio::piped())
                .spawn()
        }));
        let exited = Arc::new(Mutex::new(None::<i32>));
        let exited_cb = exited.clone();
        host.set_on_exited(Some(Arc::new(move |_child, code| {
            *exited_cb.lock().unwrap_or_else(|e| e.into_inner()) = Some(code);
        })));
        let spec = ProcessSpec::new("ignored-by-spawner", vec![]);
        let child = host.start(&spec, "Trainer", &[]).unwrap();
        let deadline = std::time::Instant::now() + std::time::Duration::from_secs(5);
        loop {
            if child.exit_code().is_some() {
                break;
            }
            assert!(std::time::Instant::now() < deadline, "child never exited");
            std::thread::sleep(std::time::Duration::from_millis(10));
        }
        assert_eq!(child.exit_code(), Some(7));
        assert_eq!(*exited.lock().unwrap_or_else(|e| e.into_inner()), Some(7));
        assert!(host.tail(&child, 5).contains("from-spawner"));
    }

    #[test]
    fn process_host_tail_keeps_last_lines() {
        let host = ProcessHost::new();
        let child = RunningChild {
            id: 1,
            pid: 10,
            role: "Process".to_string(),
            log: Arc::new(Mutex::new("one\ntwo\nthree\nfour\n".to_string())),
            exit_code: Mutex::new(None),
        };
        assert_eq!(host.tail(&child, 2), "three\nfour");
        assert_eq!(host.tail(&child, 30), "one\ntwo\nthree\nfour");
    }
}
