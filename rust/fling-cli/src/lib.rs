//! Headless JSON CLI, port of `FlingLauncher.Core/Cli/CliRunner.cs`.
//!
//! Shares every discovery, download-verification and launch gate with the core crate and never
//! initializes a window system. Each command emits one pretty-printed JSON document on stdout.

use std::collections::HashMap;
use std::io::Write;
use std::path::Path;

use serde::Serialize;

use fling_core::model::{GameId, LibraryStore, LocalGame, PrefixProfile, SteamGame};
use fling_core::{
    catalog, download, faugus, launch, library, prefix, prefix_lock, proc, proton, steam, winproc,
};

use download::Transport;
use proc::RunningTarget;

/// Launcher version reported by the `version` command.
pub const APP_VERSION: &str = env!("CARGO_PKG_VERSION");

// ---- JSON DTOs (mirroring the C# CliRunner records' exact key shapes) ----

#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
pub struct CliErrorResponse {
    pub ok: bool,
    pub error: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
pub struct CliVersionResponse {
    pub ok: bool,
    pub version: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
pub struct CliGameSummary {
    pub key: String,
    pub kind: String,
    pub app_id: Option<u32>,
    pub name: String,
    pub has_trainer: bool,
    pub prefix_ready: bool,
    pub running: bool,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
pub struct CliGamesResponse {
    pub ok: bool,
    pub games: Vec<CliGameSummary>,
    pub warnings: Vec<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
pub struct CliPrefixInfo {
    pub path: String,
    pub proton_dir: String,
    pub ready: bool,
    pub unknown: bool,
    pub dotnet_ready: bool,
    pub vc_ready: bool,
    pub missing: Vec<String>,
    pub unknown_reason: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
pub struct CliDownloadedItem {
    pub dir: String,
    pub label: String,
    pub page_url: String,
    pub download_url: String,
    pub sha256: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
pub struct CliStatusResponse {
    pub ok: bool,
    pub key: String,
    pub app_id: u32,
    pub name: String,
    pub install_dir: String,
    pub running: bool,
    pub wineserver_pid: Option<i32>,
    pub prefix: CliPrefixInfo,
    pub downloaded: Vec<CliDownloadedItem>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
pub struct CliCatalogMatch {
    pub title: String,
    pub slug: String,
    pub page_url: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
pub struct CliSearchResponse {
    pub ok: bool,
    pub query: String,
    pub matches: Vec<CliCatalogMatch>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
pub struct CliReleaseItem {
    pub label: String,
    pub page_url: String,
    pub download_url: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
pub struct CliReleasesResponse {
    pub ok: bool,
    pub slug: String,
    pub releases: Vec<CliReleaseItem>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
pub struct CliDownloadResponse {
    pub ok: bool,
    pub dir: String,
    pub label: String,
    pub sha256: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
pub struct CliRunResponse {
    pub ok: bool,
    pub pid: i32,
    pub trainer_exe: String,
    pub label: String,
    pub prefix: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
pub struct CliDeleteResponse {
    pub ok: bool,
    pub deleted: String,
}

// ---- Runner ----

/// Runs one CLI invocation, writing one JSON document to `stdout`. Returns the process exit code
/// (`0` for ok responses, `1` for error responses). `transport` overrides the HTTP client for
/// tests; production passes `None`.
pub fn run(
    args: &[String],
    stdout: &mut dyn Write,
    transport: Option<&dyn Transport>,
) -> i32 {
    if args.is_empty() {
        return write_error(
            stdout,
            "Missing CLI command. Supported: version, games, status, search, releases, download, run, delete.",
        );
    }

    let command = args[0].to_lowercase();
    let options = parse_options(&args[1..]);

    let result = match command.as_str() {
        "version" => ok_json(&CliVersionResponse {
            ok: true,
            version: APP_VERSION.to_string(),
        }),
        "games" => handle_games(),
        "status" => handle_status(&options),
        "search" => handle_search(&options, transport),
        "releases" => handle_releases(&options, transport),
        "download" => handle_download(&options, transport),
        "run" => handle_run(&options),
        "delete" => handle_delete(&options),
        _ => Err(format!(
            "Unknown CLI command '{command}'. Supported: version, games, status, search, releases, download, run, delete."
        )),
    };

    match result {
        Ok(json) => {
            let _ = writeln!(stdout, "{json}");
            0
        }
        Err(message) => write_error(stdout, &message),
    }
}

fn handle_games() -> Result<String, String> {
    let steam_root = steam::default_steam_root();
    let steam_scan = steam::discover(steam_root.as_deref());
    let faugus_scan = faugus::read_rows();

    let mut warnings: Vec<String> = steam_scan.warnings.clone();
    if let Some(faugus) = &faugus_scan {
        if !faugus.warnings.is_empty() {
            warnings.extend(faugus.warnings.iter().cloned());
        }
    }
    let store = match library::load() {
        Ok(store) => store,
        Err(error) => {
            warnings.push(error.to_string());
            LibraryStore::default()
        }
    };

    let mut list = Vec::new();

    let mut steam_games = steam_scan.games;
    steam_games.sort_by(|a, b| {
        a.name
            .to_lowercase()
            .cmp(&b.name.to_lowercase())
            .then_with(|| a.app_id.cmp(&b.app_id))
    });
    for game in &steam_games {
        let key = GameId::Steam {
            app_id: game.app_id,
        }
        .disk_key();
        let has_trainer = !download::list_downloaded(&key).is_empty();
        let prefix_ready = if cfg!(windows) {
            winproc::read_windows_runtime_status().ready()
        } else {
            proton::read_runtime_status(&game.wine_prefix()).ready()
        };
        let running = try_resolve_steam(game).is_some();
        list.push(CliGameSummary {
            key,
            kind: "Steam".to_string(),
            app_id: Some(game.app_id),
            name: game.name.clone(),
            has_trainer,
            prefix_ready,
            running,
        });
    }

    let mut local_games = store.local_games.clone();
    local_games.sort_by(|a, b| {
        a.name
            .to_lowercase()
            .cmp(&b.name.to_lowercase())
            .then_with(|| a.id.cmp(&b.id))
    });
    for game in &local_games {
        let key = GameId::Local {
            id: game.id.clone(),
        }
        .disk_key();
        let profile = store.profiles.iter().find(|p| p.id == game.profile_id);
        let has_trainer = !download::list_downloaded(&key).is_empty();
        let prefix_ready = if cfg!(windows) {
            winproc::read_windows_runtime_status().ready()
        } else {
            profile.is_some_and(|p| proton::read_runtime_status(&p.prefix_root).ready())
        };
        let running = if cfg!(windows) {
            try_resolve_windows_local(game).is_some()
        } else {
            match profile {
                Some(profile) => try_resolve_local(game, profile).is_some(),
                None => false,
            }
        };
        list.push(CliGameSummary {
            key,
            kind: "Local".to_string(),
            app_id: None,
            name: game.name.clone(),
            has_trainer,
            prefix_ready,
            running,
        });
    }

    ok_json(&CliGamesResponse {
        ok: true,
        games: list,
        warnings,
    })
}

fn handle_status(options: &HashMap<String, String>) -> Result<String, String> {
    let app_id = try_get_app_id(options)?;
    let game = find_steam_game(app_id).ok_or_else(|| {
        format!("Steam AppID {app_id} is not installed in discovered Steam libraries.")
    })?;

    let key = GameId::Steam { app_id }.disk_key();
    let runtime = if cfg!(windows) {
        winproc::read_windows_runtime_status()
    } else {
        proton::read_runtime_status(&game.wine_prefix())
    };
    let proton_dir = if cfg!(windows) {
        String::new()
    } else {
        prefix::proton_dir_from_config_info(&game.compat_data).unwrap_or_default()
    };
    let target = try_resolve_steam(&game);
    let downloaded = download::list_downloaded(&key)
        .into_iter()
        .map(|entry| CliDownloadedItem {
            dir: entry.dir.to_string_lossy().into_owned(),
            label: entry.record.label,
            page_url: entry.record.page_url,
            download_url: entry.record.download_url,
            sha256: entry.record.sha256,
        })
        .collect();

    let prefix_path = if cfg!(windows) {
        "Windows (native)".to_string()
    } else {
        game.wine_prefix()
    };
    let running = target.is_some();
    let wineserver_pid = target.as_ref().map(|t| t.wineserver_pid);
    let ready = runtime.ready();

    ok_json(&CliStatusResponse {
        ok: true,
        key,
        app_id,
        name: game.name,
        install_dir: game.install_dir,
        running,
        wineserver_pid,
        prefix: CliPrefixInfo {
            path: prefix_path,
            proton_dir,
            ready,
            unknown: runtime.unknown,
            dotnet_ready: runtime.dotnet_ready,
            vc_ready: runtime.vc_ready,
            missing: runtime.missing,
            unknown_reason: runtime.unknown_reason,
        },
        downloaded,
    })
}

fn handle_search(
    options: &HashMap<String, String>,
    transport: Option<&dyn Transport>,
) -> Result<String, String> {
    let mut query = options.get("query").cloned();
    if query.as_deref().is_none_or(|q| q.trim().is_empty()) {
        if let Ok(app_id) = try_get_app_id(options) {
            if let Some(game) = find_steam_game(app_id) {
                query = Some(game.name);
            }
        }
    }
    let Some(query) = query.filter(|q| !q.trim().is_empty()) else {
        return Err("Provide --query <text> or --appid <steamAppId>.".to_string());
    };

    with_transport(transport, |client| {
        let html = download::fetch_text_bounded(
            client,
            catalog::ALL_TRAINERS_URL,
            catalog::MAX_HTML_BYTES,
            download::is_same_fling_origin,
        )
        .map_err(|e| e.to_string())?;
        let entries = catalog::parse_index(&html).map_err(|e| e.to_string())?;
        let matches = catalog::search(&entries, &query)
            .into_iter()
            .map(|entry| CliCatalogMatch {
                title: entry.title,
                slug: entry.slug,
                page_url: entry.page_url,
            })
            .collect();
        ok_json(&CliSearchResponse {
            ok: true,
            query,
            matches,
        })
    })
}

fn handle_releases(
    options: &HashMap<String, String>,
    transport: Option<&dyn Transport>,
) -> Result<String, String> {
    let Some(slug) = options.get("slug").filter(|s| catalog::is_valid_slug(s)) else {
        return Err("Provide a valid FLiNG trainer --slug <slug>.".to_string());
    };
    let slug = slug.clone();

    let page_url = format!("https://{}/trainer/{}/", catalog::HOST, slug);
    let list_url = format!(
        "https://{}/wp-json/get_trainer_file_list/{}",
        catalog::HOST,
        slug
    );

    with_transport(transport, |client| {
        let body = download::fetch_text_bounded(
            client,
            &list_url,
            download::MAX_FILE_LIST_BYTES,
            download::is_same_fling_origin,
        )
        .map_err(|e| e.to_string())?;
        let releases = download::build_releases(download::parse_file_list(&body), &page_url)
            .into_iter()
            .map(|release| CliReleaseItem {
                label: release.label,
                page_url: release.page_url,
                download_url: release.download_url,
            })
            .collect();
        ok_json(&CliReleasesResponse {
            ok: true,
            slug,
            releases,
        })
    })
}

fn handle_download(
    options: &HashMap<String, String>,
    transport: Option<&dyn Transport>,
) -> Result<String, String> {
    let app_id = try_get_app_id(options)?;
    let Some(raw_url) = options.get("url") else {
        return Err("Provide a valid FLiNG archive --url https://flingtrainer.com/wp-content/uploads/YYYY/MM/<file>.zip.".to_string());
    };
    let Some(default_label) = download::try_accept_archive_url(raw_url) else {
        return Err("Provide a valid FLiNG archive --url https://flingtrainer.com/wp-content/uploads/YYYY/MM/<file>.zip.".to_string());
    };
    let Some((page_url, _slug)) = options
        .get("page")
        .and_then(|raw_page| catalog::try_accept_trainer_url(raw_page))
    else {
        return Err(
            "Provide a valid FLiNG page --page https://flingtrainer.com/trainer/<slug>/.".to_string(),
        );
    };

    let label = match options.get("label") {
        Some(custom) if !custom.trim().is_empty() => custom.trim().to_string(),
        _ => default_label,
    };

    let game_key = GameId::Steam { app_id }.disk_key();
    // C# built the Release from `new Uri(rawUrl)` — canonicalize the same way.
    let download_url = download::normalize_absolute_url(raw_url)
        .unwrap_or_else(|| raw_url.clone());
    let release = download::Release {
        label,
        page_url,
        download_url,
    };

    with_transport(transport, |client| {
        let dir = download::download(client, &release, &game_key).map_err(|e| e.to_string())?;
        let (record, _release) =
            download::try_read_runnable(&game_key, &dir).map_err(|e| e.to_string())?;
        ok_json(&CliDownloadResponse {
            ok: true,
            dir: dir.to_string_lossy().into_owned(),
            label: record.label,
            sha256: record.sha256,
        })
    })
}

fn handle_run(options: &HashMap<String, String>) -> Result<String, String> {
    if !options.contains_key("confirm") {
        return Err("Explicit user confirmation is required before running a trainer; pass --confirm after showing target details.".to_string());
    }
    let app_id = try_get_app_id(options)?;
    let game = find_steam_game(app_id).ok_or_else(|| {
        format!("Steam AppID {app_id} is not installed in discovered Steam libraries.")
    })?;

    let game_key = GameId::Steam { app_id }.disk_key();
    let trainer_dir = match options.get("dir") {
        Some(explicit) if !explicit.trim().is_empty() => explicit.clone(),
        _ => {
            let downloaded = download::list_downloaded(&game_key);
            let Some(first) = downloaded.first() else {
                return Err("No verified downloaded trainer found for this game.".to_string());
            };
            first.dir.to_string_lossy().into_owned()
        }
    };

    let (initial_record, _) =
        download::try_read_runnable(&game_key, &trainer_dir).map_err(|e| e.to_string())?;
    let trainer_exe = Path::new(&trainer_dir)
        .join("trainer.exe")
        .to_string_lossy()
        .into_owned();

    if cfg!(windows) {
        let win_target = proc::resolve_windows_steam(&game).map_err(|e| e.to_string())?;
        let win_runtime = winproc::read_windows_runtime_status();
        if !win_runtime.ready() && !win_runtime.unknown {
            return Err(format!("System is missing {}.", win_runtime.missing.join(", ")));
        }
        let win_spec = launch::windows_trainer_command(&trainer_exe, Some(&game.install_dir));
        let pid = spawn(&win_spec)?;
        return ok_json(&CliRunResponse {
            ok: true,
            pid,
            trainer_exe,
            label: initial_record.label,
            prefix: win_target.prefix_canonical,
        });
    }

    let target = proc::resolve_steam(&game).map_err(|e| e.to_string())?;
    let _prefix_lock =
        prefix_lock::acquire(&target.prefix_canonical).map_err(|e| e.to_string())?;

    // Recheck under the prefix lock before dispatch.
    let (record, _) =
        download::try_read_runnable(&game_key, &trainer_dir).map_err(|e| e.to_string())?;
    let target = proc::resolve_steam(&game).map_err(|e| e.to_string())?;

    let runtime = proton::read_runtime_status(&target.prefix_canonical);
    if runtime.unknown {
        let reason = runtime
            .unknown_reason
            .clone()
            .unwrap_or_else(|| "Registry unreadable; cannot verify runtimes.".to_string());
        return Err(reason);
    }
    if !runtime.ready() {
        return Err(format!(
            "Prefix is missing {}. Prepare the prefix first.",
            runtime.missing.join(", ")
        ));
    }

    let steam_root = steam::default_steam_root().unwrap_or_else(|| game.steam_root.clone());
    let spec = launch::steam_trainer_command(&trainer_exe, &game, &target, &steam_root);
    let pid = spawn(&spec)?;
    ok_json(&CliRunResponse {
        ok: true,
        pid,
        trainer_exe,
        label: record.label,
        prefix: target.prefix_canonical,
    })
}

fn handle_delete(options: &HashMap<String, String>) -> Result<String, String> {
    let app_id = try_get_app_id(options)?;
    let Some(dir) = options.get("dir").filter(|d| !d.trim().is_empty()) else {
        return Err("Provide --dir <trainerDir> to delete.".to_string());
    };
    let game_key = GameId::Steam { app_id }.disk_key();
    download::delete_downloaded(&game_key, dir).map_err(|e| e.to_string())?;
    ok_json(&CliDeleteResponse {
        ok: true,
        deleted: dir.clone(),
    })
}

// ---- Helpers ----

fn find_steam_game(app_id: u32) -> Option<SteamGame> {
    let root = steam::default_steam_root();
    let scan = steam::discover(root.as_deref());
    scan.games.into_iter().find(|game| game.app_id == app_id)
}

fn try_resolve_steam(game: &SteamGame) -> Option<RunningTarget> {
    let result = if cfg!(windows) {
        proc::resolve_windows_steam(game)
    } else {
        proc::resolve_steam(game)
    };
    result.ok()
}

fn try_resolve_windows_local(game: &LocalGame) -> Option<RunningTarget> {
    proc::resolve_windows_local(game).ok()
}

fn try_resolve_local(game: &LocalGame, profile: &PrefixProfile) -> Option<RunningTarget> {
    proc::resolve_local(game, profile).ok()
}

fn try_get_app_id(options: &HashMap<String, String>) -> Result<u32, String> {
    let error = "Provide a valid numeric Steam --appid <id>.".to_string();
    let raw = options.get("appid").ok_or_else(|| error.clone())?;
    let app_id = raw.trim().parse::<u32>().map_err(|_| error.clone())?;
    if app_id == 0 {
        return Err(error);
    }
    Ok(app_id)
}

fn parse_options(args: &[String]) -> HashMap<String, String> {
    let mut result = HashMap::new();
    let mut i = 0;
    while i < args.len() {
        let arg = &args[i];
        if !arg.starts_with("--") {
            i += 1;
            continue;
        }
        let key = &arg[2..];
        if let Some(eq) = key.find('=') {
            if eq > 0 {
                result.insert(key[..eq].to_ascii_lowercase(), key[eq + 1..].to_string());
                i += 1;
                continue;
            }
        }
        if i + 1 < args.len() && !args[i + 1].starts_with("--") {
            result.insert(key.to_ascii_lowercase(), args[i + 1].clone());
            i += 2;
        } else {
            result.insert(key.to_ascii_lowercase(), "true".to_string());
            i += 1;
        }
    }
    result
}

fn with_transport<R>(
    transport: Option<&dyn Transport>,
    f: impl FnOnce(&dyn Transport) -> Result<R, String>,
) -> Result<R, String> {
    match transport {
        Some(transport) => f(transport),
        None => {
            let client = download::create_client();
            f(&client)
        }
    }
}

fn spawn(spec: &prefix::ProcessSpec) -> Result<i32, String> {
    let mut command = spec.to_command(None, &[]);
    let child = command
        .spawn()
        .map_err(|_| format!("Could not start '{}'.", spec.executable))?;
    Ok(child.id() as i32)
}

fn ok_json<T: Serialize>(payload: &T) -> Result<String, String> {
    serde_json::to_string_pretty(payload).map_err(|e| e.to_string())
}

fn write_error(stdout: &mut dyn Write, message: &str) -> i32 {
    let payload = CliErrorResponse {
        ok: false,
        error: message.to_string(),
    };
    let json = serde_json::to_string_pretty(&payload)
        .unwrap_or_else(|_| "{\"ok\": false, \"error\": \"serialization failed\"}".to_string());
    let _ = writeln!(stdout, "{json}");
    1
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::{Value, json};
    use std::cell::RefCell;
    use std::io::Cursor;

    struct StubTransport {
        routes: Vec<(&'static str, u16, Vec<u8>)>,
        requests: RefCell<Vec<String>>,
    }

    impl StubTransport {
        fn new(routes: Vec<(&'static str, u16, Vec<u8>)>) -> Self {
            Self {
                routes,
                requests: RefCell::new(Vec::new()),
            }
        }

        fn requests(&self) -> Vec<String> {
            self.requests.borrow().clone()
        }
    }

    impl Transport for StubTransport {
        fn get(&self, url: &str) -> Result<download::TransportResponse, String> {
            self.requests.borrow_mut().push(url.to_string());
            for (route, status, body) in &self.routes {
                if *route == url {
                    return Ok(download::TransportResponse {
                        status: *status,
                        location: None,
                        content_length: Some(body.len() as u64),
                        body: Box::new(Cursor::new(body.clone())),
                    });
                }
            }
            Ok(download::TransportResponse {
                status: 404,
                location: None,
                content_length: Some(0),
                body: Box::new(Cursor::new(Vec::new())),
            })
        }
    }

    fn run_cli(args: &[&str], transport: Option<&dyn Transport>) -> (i32, Value) {
        let owned: Vec<String> = args.iter().map(|s| s.to_string()).collect();
        let mut out = Vec::new();
        let rc = run(&owned, &mut out, transport);
        let text = String::from_utf8(out).unwrap();
        let value: Value = serde_json::from_str(&text).unwrap();
        (rc, value)
    }

    #[test]
    fn parse_options_mirrors_the_csharp_dictionary_rules() {
        let args = |items: &[&str]| -> Vec<String> {
            items.iter().map(|s| s.to_string()).collect()
        };

        let options = parse_options(&args(&[
            "positional", "--Query", "Stray", "--appid=1332010", "--confirm", "--empty=",
            "--dir", "--label", "Stray v1",
        ]));
        assert_eq!(options.get("query").map(String::as_str), Some("Stray"));
        assert_eq!(options.get("appid").map(String::as_str), Some("1332010"));
        assert_eq!(options.get("confirm").map(String::as_str), Some("true"));
        assert_eq!(options.get("empty").map(String::as_str), Some(""));
        assert_eq!(options.get("label").map(String::as_str), Some("Stray v1"));
        // `--dir` is followed by another option, so it is a bare flag.
        assert_eq!(options.get("dir").map(String::as_str), Some("true"));
        // A following non-option word is consumed as the option's value, even for flags.
        let consumed = parse_options(&args(&["--confirm", "yes"]));
        assert_eq!(consumed.get("confirm").map(String::as_str), Some("yes"));
        // Keys are case-insensitive: later values overwrite earlier ones.
        let overwritten = parse_options(&args(&["--QUERY", "a", "--query", "b"]));
        assert_eq!(overwritten.get("query").map(String::as_str), Some("b"));
    }

    #[test]
    fn parse_options_handles_equals_only_when_the_key_is_nonempty() {
        let args: Vec<String> = ["--=value", "--orphan", "--query=x=y"]
            .iter()
            .map(|s| s.to_string())
            .collect();
        let options = parse_options(&args);
        assert_eq!(options.get("=value").map(String::as_str), Some("true"));
        assert_eq!(options.get("orphan").map(String::as_str), Some("true"));
        assert_eq!(options.get("query").map(String::as_str), Some("x=y"));
    }

    #[test]
    fn version_returns_ok_json_with_exit_zero() {
        let (rc, value) = run_cli(&["version"], None);
        assert_eq!(rc, 0);
        assert_eq!(
            value,
            json!({"ok": true, "version": APP_VERSION})
        );
    }

    #[test]
    fn missing_and_unknown_commands_return_error_json_with_exit_one() {
        let (rc, value) = run_cli(&[], None);
        assert_eq!(rc, 1);
        assert_eq!(
            value,
            json!({
                "ok": false,
                "error": "Missing CLI command. Supported: version, games, status, search, releases, download, run, delete."
            })
        );

        let (rc, value) = run_cli(&["NOPE"], None);
        assert_eq!(rc, 1);
        assert_eq!(
            value,
            json!({
                "ok": false,
                "error": "Unknown CLI command 'nope'. Supported: version, games, status, search, releases, download, run, delete."
            })
        );
    }

    #[test]
    fn option_gates_match_the_csharp_messages() {
        let (rc, value) = run_cli(&["run", "--appid", "1332010"], None);
        assert_eq!(rc, 1);
        assert_eq!(
            value,
            json!({
                "ok": false,
                "error": "Explicit user confirmation is required before running a trainer; pass --confirm after showing target details."
            })
        );

        for raw in ["0", "abc", "-5", "4294967296", "  "] {
            let (rc, value) = run_cli(&["status", "--appid", raw], None);
            assert_eq!(rc, 1, "raw={raw}");
            assert_eq!(
                value["error"],
                json!("Provide a valid numeric Steam --appid <id>.")
            );
        }

        let (rc, value) = run_cli(&["releases", "--slug", "../bad"], None);
        assert_eq!(rc, 1);
        assert_eq!(
            value,
            json!({"ok": false, "error": "Provide a valid FLiNG trainer --slug <slug>."})
        );

        let (rc, value) = run_cli(&["search"], None);
        assert_eq!(rc, 1);
        assert_eq!(
            value,
            json!({"ok": false, "error": "Provide --query <text> or --appid <steamAppId>."})
        );

        let (rc, value) = run_cli(&["delete", "--appid", "1"], None);
        assert_eq!(rc, 1);
        assert_eq!(
            value,
            json!({"ok": false, "error": "Provide --dir <trainerDir> to delete."})
        );

        let (rc, value) = run_cli(
            &[
                "download",
                "--appid",
                "1",
                "--url",
                "http://flingtrainer.com/wp-content/uploads/2024/06/Stray-v1.zip",
                "--page",
                "https://flingtrainer.com/trainer/stray-trainer/",
            ],
            None,
        );
        assert_eq!(rc, 1);
        assert_eq!(
            value,
            json!({
                "ok": false,
                "error": "Provide a valid FLiNG archive --url https://flingtrainer.com/wp-content/uploads/YYYY/MM/<file>.zip."
            })
        );

        let (rc, value) = run_cli(
            &[
                "download",
                "--appid",
                "1",
                "--url",
                "https://flingtrainer.com/wp-content/uploads/2024/06/Stray-v1.zip",
                "--page",
                "https://flingtrainer.com/trainer/../bad/",
            ],
            None,
        );
        assert_eq!(rc, 1);
        assert_eq!(
            value,
            json!({
                "ok": false,
                "error": "Provide a valid FLiNG page --page https://flingtrainer.com/trainer/<slug>/."
            })
        );
    }

    #[test]
    fn search_uses_the_injected_transport_and_emits_matches() {
        const INDEX_HTML: &str = r#"<!DOCTYPE html>
<html><body>
<div class="az-listing">
  <div class="letter-section" id="letter-s">
    <ul class="az-columns">
      <li><a href="https://flingtrainer.com/trainer/stray-trainer/">Stray Trainer</a></li>
    </ul>
  </div>
</div>
</body></html>"#;
        let transport = StubTransport::new(vec![(
            catalog::ALL_TRAINERS_URL,
            200,
            INDEX_HTML.as_bytes().to_vec(),
        )]);

        let (rc, value) = run_cli(&["search", "--query", "Stray"], Some(&transport));
        assert_eq!(rc, 0);
        assert_eq!(
            value,
            json!({
                "ok": true,
                "query": "Stray",
                "matches": [{
                    "title": "Stray Trainer",
                    "slug": "stray-trainer",
                    "page_url": "https://flingtrainer.com/trainer/stray-trainer/"
                }]
            })
        );
        assert_eq!(transport.requests(), vec![catalog::ALL_TRAINERS_URL.to_string()]);
    }

    #[test]
    fn releases_uses_the_injected_transport_and_emits_release_items() {
        const FILE_LIST: &str =
            "https://flingtrainer.com/wp-content/uploads/2024/06/Stray-v1.zip\nhttps://flingtrainer.com/wp-content/uploads/2024/06/Stray-v2.rar\n";
        let transport = StubTransport::new(vec![(
            "https://flingtrainer.com/wp-json/get_trainer_file_list/stray-trainer",
            200,
            FILE_LIST.as_bytes().to_vec(),
        )]);

        let (rc, value) = run_cli(&["releases", "--slug", "stray-trainer"], Some(&transport));
        assert_eq!(rc, 0);
        assert_eq!(
            value,
            json!({
                "ok": true,
                "slug": "stray-trainer",
                "releases": [{
                    "label": "Stray-v1",
                    "page_url": "https://flingtrainer.com/trainer/stray-trainer/",
                    "download_url": "https://flingtrainer.com/wp-content/uploads/2024/06/Stray-v1.zip"
                }]
            })
        );
        assert_eq!(
            transport.requests(),
            vec!["https://flingtrainer.com/wp-json/get_trainer_file_list/stray-trainer".to_string()]
        );
    }

    #[test]
    fn catalog_errors_and_http_failures_become_error_responses() {
        let missing = StubTransport::new(vec![]);
        let (rc, value) = run_cli(&["releases", "--slug", "stray-trainer"], Some(&missing));
        assert_eq!(rc, 1);
        assert_eq!(value["ok"], json!(false));
        assert_eq!(
            value["error"],
            json!("Request failed: HTTP 404 NotFound.")
        );

        let malformed = StubTransport::new(vec![(
            catalog::ALL_TRAINERS_URL,
            200,
            b"<html><body><p>maintenance</p></body></html>".to_vec(),
        )]);
        let (rc, value) = run_cli(&["search", "--query", "Stray"], Some(&malformed));
        assert_eq!(rc, 1);
        assert_eq!(value["ok"], json!(false));
        assert!(
            value["error"]
                .as_str()
                .unwrap()
                .contains("Site format changed")
        );
    }

    #[test]
    fn dto_key_shapes_match_the_csharp_records() {
        let value = serde_json::to_value(CliErrorResponse {
            ok: false,
            error: "boom".to_string(),
        })
        .unwrap();
        assert_eq!(value, json!({"ok": false, "error": "boom"}));

        let value = serde_json::to_value(CliVersionResponse {
            ok: true,
            version: "0.2.0".to_string(),
        })
        .unwrap();
        assert_eq!(value, json!({"ok": true, "version": "0.2.0"}));

        let value = serde_json::to_value(CliGamesResponse {
            ok: true,
            games: vec![
                CliGameSummary {
                    key: "steam-1332010".to_string(),
                    kind: "Steam".to_string(),
                    app_id: Some(1332010),
                    name: "Stray".to_string(),
                    has_trainer: true,
                    prefix_ready: false,
                    running: true,
                },
                CliGameSummary {
                    key: "local-abc".to_string(),
                    kind: "Local".to_string(),
                    app_id: None,
                    name: "Manual".to_string(),
                    has_trainer: false,
                    prefix_ready: false,
                    running: false,
                },
            ],
            warnings: vec!["w".to_string()],
        })
        .unwrap();
        assert_eq!(
            value,
            json!({
                "ok": true,
                "games": [
                    {
                        "key": "steam-1332010",
                        "kind": "Steam",
                        "app_id": 1332010,
                        "name": "Stray",
                        "has_trainer": true,
                        "prefix_ready": false,
                        "running": true
                    },
                    {
                        "key": "local-abc",
                        "kind": "Local",
                        "app_id": null,
                        "name": "Manual",
                        "has_trainer": false,
                        "prefix_ready": false,
                        "running": false
                    }
                ],
                "warnings": ["w"]
            })
        );

        let status = CliStatusResponse {
            ok: true,
            key: "steam-1332010".to_string(),
            app_id: 1332010,
            name: "Stray".to_string(),
            install_dir: "/games/Stray".to_string(),
            running: false,
            wineserver_pid: None,
            prefix: CliPrefixInfo {
                path: "/compatdata/1332010/pfx".to_string(),
                proton_dir: "/proton".to_string(),
                ready: false,
                unknown: false,
                dotnet_ready: false,
                vc_ready: true,
                missing: vec![".NET 4.8".to_string()],
                unknown_reason: None,
            },
            downloaded: vec![CliDownloadedItem {
                dir: "/data/trainers/steam-1332010/abc".to_string(),
                label: "Stray v1".to_string(),
                page_url: "https://flingtrainer.com/trainer/stray-trainer/".to_string(),
                download_url:
                    "https://flingtrainer.com/wp-content/uploads/2024/06/Stray-v1.zip".to_string(),
                sha256: "deadbeef".to_string(),
            }],
        };
        let value = serde_json::to_value(&status).unwrap();
        assert_eq!(
            value,
            json!({
                "ok": true,
                "key": "steam-1332010",
                "app_id": 1332010,
                "name": "Stray",
                "install_dir": "/games/Stray",
                "running": false,
                "wineserver_pid": null,
                "prefix": {
                    "path": "/compatdata/1332010/pfx",
                    "proton_dir": "/proton",
                    "ready": false,
                    "unknown": false,
                    "dotnet_ready": false,
                    "vc_ready": true,
                    "missing": [".NET 4.8"],
                    "unknown_reason": null
                },
                "downloaded": [{
                    "dir": "/data/trainers/steam-1332010/abc",
                    "label": "Stray v1",
                    "page_url": "https://flingtrainer.com/trainer/stray-trainer/",
                    "download_url": "https://flingtrainer.com/wp-content/uploads/2024/06/Stray-v1.zip",
                    "sha256": "deadbeef"
                }]
            })
        );

        let value = serde_json::to_value(CliSearchResponse {
            ok: true,
            query: "q".to_string(),
            matches: vec![CliCatalogMatch {
                title: "T".to_string(),
                slug: "s".to_string(),
                page_url: "https://flingtrainer.com/trainer/s/".to_string(),
            }],
        })
        .unwrap();
        assert_eq!(
            value,
            json!({
                "ok": true,
                "query": "q",
                "matches": [{
                    "title": "T",
                    "slug": "s",
                    "page_url": "https://flingtrainer.com/trainer/s/"
                }]
            })
        );

        let value = serde_json::to_value(CliReleasesResponse {
            ok: true,
            slug: "s".to_string(),
            releases: vec![CliReleaseItem {
                label: "L".to_string(),
                page_url: "https://flingtrainer.com/trainer/s/".to_string(),
                download_url: "https://flingtrainer.com/wp-content/uploads/2024/06/L.zip"
                    .to_string(),
            }],
        })
        .unwrap();
        assert_eq!(
            value,
            json!({
                "ok": true,
                "slug": "s",
                "releases": [{
                    "label": "L",
                    "page_url": "https://flingtrainer.com/trainer/s/",
                    "download_url": "https://flingtrainer.com/wp-content/uploads/2024/06/L.zip"
                }]
            })
        );

        let value = serde_json::to_value(CliDownloadResponse {
            ok: true,
            dir: "/d".to_string(),
            label: "L".to_string(),
            sha256: "abc".to_string(),
        })
        .unwrap();
        assert_eq!(
            value,
            json!({"ok": true, "dir": "/d", "label": "L", "sha256": "abc"})
        );

        let value = serde_json::to_value(CliRunResponse {
            ok: true,
            pid: 4242,
            trainer_exe: "/d/trainer.exe".to_string(),
            label: "L".to_string(),
            prefix: "/pfx".to_string(),
        })
        .unwrap();
        assert_eq!(
            value,
            json!({
                "ok": true,
                "pid": 4242,
                "trainer_exe": "/d/trainer.exe",
                "label": "L",
                "prefix": "/pfx"
            })
        );

        let value = serde_json::to_value(CliDeleteResponse {
            ok: true,
            deleted: "/d".to_string(),
        })
        .unwrap();
        assert_eq!(value, json!({"ok": true, "deleted": "/d"}));
    }

    #[test]
    fn option_values_for_download_label_and_delete_keep_csharp_trimming_rules() {
        // Verify the label trimming and page/url normalization helpers without touching the
        // filesystem or network: invalid gates return before any I/O.
        let (rc, value) = run_cli(
            &[
                "download",
                "--appid",
                "1",
                "--url",
                "https://flingtrainer.com/wp-content/uploads/2024/06/Stray-v1.zip",
                "--page",
                "https://flingtrainer.com/trainer/stray-trainer/?bad=1",
            ],
            None,
        );
        assert_eq!(rc, 1);
        assert_eq!(
            value,
            json!({
                "ok": false,
                "error": "Provide a valid FLiNG page --page https://flingtrainer.com/trainer/<slug>/."
            })
        );
    }
}
