//! Workbench behaviour ported from `MainWindow.axaml.cs` and `WorkbenchModel.cs`.
//! Disk/network work always runs on GPUI's background executor; results are applied on the
//! foreground only after re-checking the selected game key and request generation.

mod dialogs;
mod view;

pub use dialogs::{AddGameDialogState, ConfirmDialog, PendingConfirm};

use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

use fling_core::catalog::{self, CatalogEntry};
use fling_core::download::{self, DownloadedTrainer, Release};
use fling_core::faugus::{self, FaugusScan};
use fling_core::launch::{self, ProcessHost};
use fling_core::library;
use fling_core::localization::{self, f, t};
use fling_core::model::{
    GameId, LibraryStore, LocalGame, PrefixProfile, SteamGame, EMPTY_GUID,
};
use fling_core::prefix::{self, PrepareOutcome};
use fling_core::prefix_lock;
use fling_core::proc::{self, RunningTarget};
use fling_core::proton::{self, RuntimeStatus};
use fling_core::steam::{self, SteamScan};
use fling_core::validation;
use futures::StreamExt;
use gpui::{ClickEvent, Context, FocusHandle, KeyDownEvent, Window};

use crate::model::{GameRow, WorkbenchModel};
use crate::theme;

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum FlowStep {
    Trainer,
    Prefix,
    Game,
    Launch,
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum PrimaryActionKind {
    Search,
    Download,
    RunTrainer,
}

#[derive(Clone, Copy, PartialEq, Eq)]
pub enum InputField {
    Search,
    AddExe,
    AddName,
    AddRunningExe,
    AddProfileLabel,
    AddPrefixRoot,
    AddProtonDir,
}

#[derive(Clone, Copy, PartialEq, Eq)]
pub enum IndicatorState {
    Ok,
    Attention,
    Muted,
}

#[derive(Clone, Copy, PartialEq, Eq)]
pub enum BadgeState {
    Ok,
    Attention,
    Muted,
}

pub struct ReadinessBadge {
    pub label: String,
    pub state: BadgeState,
}

#[derive(Clone)]
pub struct ExitEvent {
    pub role: String,
    pub code: i32,
    pub tail: String,
}

#[derive(Clone)]
pub struct RowTarget {
    pub ok: bool,
    pub error: String,
    pub target: Option<RunningTarget>,
    pub steam: Option<SteamGame>,
    pub profile: Option<PrefixProfile>,
    pub game_cwd: Option<String>,
}

impl RowTarget {
    pub fn failure(message: impl Into<String>) -> Self {
        Self {
            ok: false,
            error: message.into(),
            target: None,
            steam: None,
            profile: None,
            game_cwd: None,
        }
    }
}

pub struct Workbench {
    pub focus_handle: FocusHandle,

    pub model: WorkbenchModel,
    pub store: LibraryStore,
    pub faugus_scan: Option<FaugusScan>,
    pub steam_scan: SteamScan,
    pub steam_games: Vec<SteamGame>,
    pub library_load_failed: bool,

    pub catalog: Option<Vec<CatalogEntry>>,
    pub catalog_loading: bool,
    pub releases_loading: bool,
    pub selected_release: Option<Release>,
    pub downloaded_trainer_dir: Option<PathBuf>,
    pub selected_catalog_match: usize,
    pub catalog_match_row_visible: bool,
    pub match_picker_open: bool,

    pub busy: bool,
    pub downloading: bool,
    pub preparing_prefix: bool,
    pub waiting_for_game: bool,
    pub selected_running: bool,
    pub probing_running: bool,

    pub prefix_ready: bool,
    pub prefix_needs_first_launch: bool,
    pub prefix_can_prepare: bool,
    pub prefix_summary: String,
    pub prefix_path: String,
    pub proton_path: String,
    pub prefix_diag: String,
    pub dotnet_indicator: String,
    pub dotnet_state: IndicatorState,
    pub vc_indicator: String,
    pub vc_state: IndicatorState,
    pub readiness_badge: Option<ReadinessBadge>,

    pub active_step: FlowStep,
    pub primary_action_kind: PrimaryActionKind,
    pub has_trainer: bool,

    pub status_line: String,
    pub status_attention: bool,
    pub warnings_dismissed: bool,
    pub theme: String,

    pub active_input: Option<InputField>,
    pub confirm: Option<ConfirmDialog>,
    pub add_game: Option<AddGameDialogState>,

    pub process_host: Arc<ProcessHost>,
    wait_cancel: Option<Arc<AtomicBool>>,
    wait_serial: u64,
    started: bool,
}

fn resolve_faugus_proton(faugus_prefix: &str) -> Option<String> {
    if let Some(found) = prefix::proton_dir_from_config_info(faugus_prefix) {
        return Some(found);
    }
    let trimmed = faugus_prefix.trim_end_matches('/');
    let parent = Path::new(trimmed)
        .parent()
        .map(|p| p.to_string_lossy().into_owned())
        .unwrap_or_default();
    prefix::proton_dir_from_config_info(&parent)
}

fn resolve_row_target(row: &GameRow, store: &LibraryStore, steam_games: &[SteamGame]) -> RowTarget {
    match &row.id {
        GameId::Steam { app_id } => {
            let Some(game) = steam_games.iter().find(|g| g.app_id == *app_id).cloned() else {
                return RowTarget::failure(t("status.steam_not_discovered"));
            };
            match proc::resolve_steam(&game) {
                Ok(target) => RowTarget {
                    ok: true,
                    error: String::new(),
                    target: Some(target),
                    game_cwd: Some(game.install_dir.clone()),
                    steam: Some(game),
                    profile: None,
                },
                Err(e) => RowTarget::failure(e.to_string()),
            }
        }
        GameId::Local { id } => {
            let Some(game) = store.local_games.iter().find(|g| g.id == *id).cloned() else {
                return RowTarget::failure(t("status.local_not_found"));
            };
            let Some(profile) = store
                .profiles
                .iter()
                .find(|p| p.id == game.profile_id)
                .cloned()
            else {
                return RowTarget::failure(t("status.no_profile"));
            };
            let game_cwd = Path::new(&game.game_exe)
                .parent()
                .map(|p| p.to_string_lossy().into_owned());
            match proc::resolve_local(&game, &profile) {
                Ok(target) => RowTarget {
                    ok: true,
                    error: String::new(),
                    target: Some(target),
                    steam: None,
                    profile: Some(profile),
                    game_cwd,
                },
                Err(e) => RowTarget::failure(e.to_string()),
            }
        }
        GameId::Faugus {
            title,
            path,
            prefix: faugus_prefix,
            ..
        } => {
            if faugus_prefix.trim().is_empty() || !Path::new(faugus_prefix).is_dir() {
                return RowTarget::failure(t("status.faugus_no_prefix"));
            }
            let Some(proton_dir) = resolve_faugus_proton(faugus_prefix) else {
                return RowTarget::failure(t("status.faugus_no_proton"));
            };
            let game = LocalGame {
                id: EMPTY_GUID.to_string(),
                name: title.clone(),
                game_exe: path.clone(),
                running_exe: String::new(),
                profile_id: EMPTY_GUID.to_string(),
            };
            let profile = PrefixProfile {
                id: EMPTY_GUID.to_string(),
                label: "Faugus".to_string(),
                prefix_root: faugus_prefix.clone(),
                proton_dir,
                owned: false,
            };
            let game_cwd = Path::new(path)
                .parent()
                .map(|p| p.to_string_lossy().into_owned());
            match proc::resolve_local(&game, &profile) {
                Ok(target) => RowTarget {
                    ok: true,
                    error: String::new(),
                    target: Some(target),
                    steam: None,
                    profile: Some(profile),
                    game_cwd,
                },
                Err(e) => RowTarget::failure(e.to_string()),
            }
        }
    }
}

fn new_guid() -> String {
    use std::io::Read;
    let mut bytes = [0u8; 16];
    let ok = std::fs::File::open("/dev/urandom")
        .and_then(|mut f| f.read_exact(&mut bytes))
        .is_ok();
    if !ok {
        let nanos = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map(|d| d.as_nanos())
            .unwrap_or(0);
        let pid = std::process::id() as u128;
        let mixed = nanos ^ (pid << 64) ^ (nanos << 32) ^ 0x9e3779b97f4a7c15u128;
        bytes = mixed.to_le_bytes();
    }
    bytes[6] = (bytes[6] & 0x0f) | 0x40;
    bytes[8] = (bytes[8] & 0x3f) | 0x80;
    let hex: String = bytes.iter().map(|b| format!("{b:02x}")).collect();
    format!(
        "{}-{}-{}-{}-{}",
        &hex[0..8],
        &hex[8..12],
        &hex[12..16],
        &hex[16..20],
        &hex[20..32]
    )
}

impl Workbench {
    pub fn new(window: &mut Window, cx: &mut Context<Self>) -> Self {
        let focus_handle = cx.focus_handle();
        window.focus(&focus_handle, cx);

        let pending_exits: Arc<Mutex<Vec<ExitEvent>>> = Arc::new(Mutex::new(Vec::new()));
        // Exit wakeup channel: the process-wait thread pushes the event and
        // signals here, so exit handling is immediate (like the C# Exited
        // event posting to the UI thread) while idle stays at zero wakeups.
        let (exit_tx, mut exit_rx) = futures::channel::mpsc::unbounded::<()>();
        let host = Arc::new(ProcessHost::new());
        {
            let weak_host = Arc::downgrade(&host);
            let pending = pending_exits.clone();
            let exit_tx = exit_tx.clone();
            host.set_on_exited(Some(Arc::new(move |child, code| {
                let tail = weak_host
                    .upgrade()
                    .map(|h| h.tail(child, 5))
                    .unwrap_or_default();
                if let Ok(mut queue) = pending.lock() {
                    queue.push(ExitEvent {
                        role: child.role.clone(),
                        code,
                        tail,
                    });
                }
                let _ = exit_tx.unbounded_send(());
            })));
        }

        let pending = pending_exits.clone();
        cx.spawn(async move |this, cx| {
            loop {
                // Race the 3 s probe timer (C# DispatcherTimer) against the
                // exit wakeup channel (C# ProcessHost.Exited event).
                let timer = cx.background_executor().timer(Duration::from_secs(3));
                futures::pin_mut!(timer);
                let next_exit = exit_rx.next();
                futures::pin_mut!(next_exit);
                let probe = match futures::future::select(timer, next_exit).await {
                    futures::future::Either::Left(_) => true,
                    futures::future::Either::Right(_) => false,
                };
                let exits: Vec<ExitEvent> = pending
                    .lock()
                    .map(|mut queue| queue.drain(..).collect())
                    .unwrap_or_default();
                if exits.is_empty() && !probe {
                    continue;
                }
                let alive = this
                    .update(cx, |this, cx| {
                        let mut changed = false;
                        for evt in exits {
                            if evt.role == "Trainer" {
                                this.handle_trainer_exit(evt, cx);
                                changed = true;
                            }
                        }
                        if probe {
                            // C# early-returns here when nothing is selected.
                            this.on_running_timer(cx);
                        }
                        if changed {
                            cx.notify();
                        }
                    })
                    .is_ok();
                if !alive {
                    break;
                }
            }
        })
        .detach();

        let mut workbench = Self {
            focus_handle,
            model: WorkbenchModel::default(),
            store: LibraryStore::default(),
            faugus_scan: None,
            steam_scan: SteamScan::default(),
            steam_games: Vec::new(),
            library_load_failed: false,
            catalog: None,
            catalog_loading: false,
            releases_loading: false,
            selected_release: None,
            downloaded_trainer_dir: None,
            selected_catalog_match: 0,
            catalog_match_row_visible: false,
            match_picker_open: false,
            busy: false,
            downloading: false,
            preparing_prefix: false,
            waiting_for_game: false,
            selected_running: false,
            probing_running: false,
            prefix_ready: false,
            prefix_needs_first_launch: false,
            prefix_can_prepare: false,
            prefix_summary: t("step.prefix.sub.check"),
            prefix_path: "—".to_string(),
            proton_path: "—".to_string(),
            prefix_diag: String::new(),
            dotnet_indicator: "—".to_string(),
            dotnet_state: IndicatorState::Muted,
            vc_indicator: "—".to_string(),
            vc_state: IndicatorState::Muted,
            readiness_badge: None,
            active_step: FlowStep::Trainer,
            primary_action_kind: PrimaryActionKind::Search,
            has_trainer: false,
            status_line: String::new(),
            status_attention: false,
            warnings_dismissed: false,
            theme: theme::load(),
            active_input: None,
            confirm: None,
            add_game: None,
            process_host: host,
            wait_cancel: None,
            wait_serial: 0,
            started: false,
        };
        workbench.populate_prefix_details(None);
        workbench
    }

    /// Called once after the entity exists (mirrors `Window.Loaded += RefreshLibraryAsync`).
    pub fn start(&mut self, cx: &mut Context<Self>) {
        if self.started {
            return;
        }
        self.started = true;
        self.refresh_library_async(cx);
    }

    pub fn selected_key(&self) -> Option<String> {
        self.model.selected.as_ref().map(GameRow::key)
    }

    pub fn selected(&self) -> Option<GameRow> {
        self.model.selected.clone()
    }

    pub fn progress_visible(&self) -> bool {
        self.catalog_loading
            || self.releases_loading
            || self.downloading
            || self.preparing_prefix
            || self.waiting_for_game
    }

    fn set_status(&mut self, text: impl Into<String>, attention: bool) {
        self.status_line = text.into();
        self.status_attention = attention;
    }

    fn handle_trainer_exit(&mut self, event: ExitEvent, cx: &mut Context<Self>) {
        if event.role != "Trainer" {
            return;
        }
        let text = if event.code == 0 || event.tail.is_empty() {
            f("status.trainer_exited", &[("code", &event.code)])
        } else {
            f(
                "status.trainer_exited_tail",
                &[("code", &event.code), ("tail", &event.tail)],
            )
        };
        self.set_status(text, event.code != 0);
        cx.notify();
    }

    fn on_running_timer(&mut self, cx: &mut Context<Self>) {
        if !self.busy && !self.probing_running {
            if let Some(row) = self.model.selected.clone() {
                self.probe_running_state_async(row, true, cx);
            }
        }
    }

    pub fn recompute_has_trainer(&mut self) {
        self.has_trainer = self.has_verified_trainer();
    }

    fn has_verified_trainer(&self) -> bool {
        match (&self.model.selected, &self.downloaded_trainer_dir) {
            (Some(sel), Some(dir)) => download::try_read_runnable(&sel.key(), dir).is_ok(),
            _ => false,
        }
    }

    fn update_primary_action(&mut self) {
        self.recompute_has_trainer();
        if self.model.selected.is_none() || self.selected_release.is_none() {
            self.primary_action_kind = PrimaryActionKind::Search;
            return;
        }
        self.primary_action_kind = if self.has_trainer {
            PrimaryActionKind::RunTrainer
        } else {
            PrimaryActionKind::Download
        };
    }

    fn recommended_step(&self) -> FlowStep {
        if self.model.selected.is_none() {
            return FlowStep::Trainer;
        }
        if !self.has_verified_trainer() {
            return FlowStep::Trainer;
        }
        if self.prefix_needs_first_launch {
            return FlowStep::Game;
        }
        if !self.prefix_ready && self.prefix_can_prepare {
            return FlowStep::Prefix;
        }
        if !self.selected_running {
            return FlowStep::Game;
        }
        FlowStep::Launch
    }

    pub fn set_active_step(&mut self, step: FlowStep, cx: &mut Context<Self>) {
        self.active_step = step;
        self.recompute_has_trainer();
        if step == FlowStep::Prefix {
            self.populate_prefix_details(self.model.selected.clone());
        }
        cx.notify();
    }

    fn set_readiness_badge(&mut self, label: Option<String>, ok: bool, attention: bool) {
        self.readiness_badge = label.map(|label| ReadinessBadge {
            label,
            state: if ok {
                BadgeState::Ok
            } else if attention {
                BadgeState::Attention
            } else {
                BadgeState::Muted
            },
        });
    }

    fn apply_runtime_status(&mut self, status: &RuntimeStatus) {
        let dotnet_text = if status.unknown {
            t("prefix.indicator.unknown")
        } else if status.dotnet_ready {
            t("prefix.indicator.present")
        } else {
            t("prefix.indicator.missing")
        };
        self.dotnet_indicator = dotnet_text;
        self.dotnet_state = if status.unknown {
            IndicatorState::Muted
        } else if status.dotnet_ready {
            IndicatorState::Ok
        } else {
            IndicatorState::Attention
        };
        let vc_text = if status.unknown {
            t("prefix.indicator.unknown")
        } else if status.vc_ready {
            t("prefix.indicator.present")
        } else {
            t("prefix.indicator.missing")
        };
        self.vc_indicator = vc_text;
        self.vc_state = if status.unknown {
            IndicatorState::Muted
        } else if status.vc_ready {
            IndicatorState::Ok
        } else {
            IndicatorState::Attention
        };
        self.prefix_ready = status.ready();
        if status.ready() {
            self.set_readiness_badge(Some(t("prefix.badge.ready")), true, false);
            self.prefix_summary = t("step.prefix.sub.ready");
        } else if !status.missing.is_empty() {
            self.set_readiness_badge(Some(t("prefix.badge.missing")), false, true);
            self.prefix_summary = t("step.prefix.sub.missing");
        } else if status.unknown {
            self.set_readiness_badge(Some(t("prefix.badge.unknown")), false, false);
            self.prefix_summary = t("step.prefix.sub.unknown");
        }
        if !status.missing.is_empty() {
            self.prefix_diag = f(
                "prefix.diag.missing",
                &[("items", &status.missing.join(", "))],
            );
        } else if status.unknown {
            self.prefix_diag = status
                .unknown_reason
                .clone()
                .unwrap_or_else(|| t("prefix.diag.registry_unreadable"));
        }
    }

    /// Read-only prefix diagnostics for the selected row. Never installs, never writes.
    fn populate_prefix_details(&mut self, sel: Option<GameRow>) {
        self.prefix_path = "—".to_string();
        self.proton_path = "—".to_string();
        self.dotnet_indicator = "—".to_string();
        self.dotnet_state = IndicatorState::Muted;
        self.vc_indicator = "—".to_string();
        self.vc_state = IndicatorState::Muted;
        self.readiness_badge = None;
        self.prefix_diag.clear();
        self.prefix_ready = false;
        self.prefix_needs_first_launch = false;
        self.prefix_can_prepare = false;
        self.prefix_summary = t("step.prefix.sub.check");
        let Some(sel) = sel else {
            return;
        };
        match &sel.id {
            GameId::Local { id } => {
                let local_game = self
                    .store
                    .local_games
                    .iter()
                    .find(|g| g.id == *id)
                    .cloned();
                let profile = local_game.and_then(|g| {
                    self.store
                        .profiles
                        .iter()
                        .find(|p| p.id == g.profile_id)
                        .cloned()
                });
                let Some(profile) = profile else {
                    self.prefix_diag = t("prefix.diag.no_profile");
                    self.prefix_summary = t("step.prefix.sub.no_profile");
                    return;
                };
                self.prefix_path = profile.prefix_root.clone();
                self.proton_path = if !profile.proton_dir.is_empty() {
                    profile.proton_dir.clone()
                } else {
                    t("prefix.proton.not_set")
                };
                let status = proton::read_runtime_status(&profile.prefix_root);
                self.apply_runtime_status(&status);
                let has_proton = !profile.proton_dir.trim().is_empty()
                    && Path::new(&profile.proton_dir).join("proton").is_file();
                if profile.owned
                    && !Path::new(&profile.prefix_root)
                        .join("system.reg")
                        .is_file()
                {
                    self.prefix_diag = t("prefix.diag.owned_not_init");
                    self.set_readiness_badge(Some(t("prefix.badge.needs_init")), false, true);
                    self.prefix_summary = t("step.prefix.sub.needs_init");
                    self.prefix_can_prepare = has_proton;
                } else {
                    self.prefix_can_prepare = !status.ready() && !status.unknown && has_proton;
                    if !status.ready() && !status.unknown && !profile.owned {
                        self.prefix_diag
                            .push_str(&t("prefix.diag.external_backup_hint"));
                    }
                }
            }
            GameId::Steam { app_id } => {
                let Some(game) = self
                    .steam_games
                    .iter()
                    .find(|g| g.app_id == *app_id)
                    .cloned()
                else {
                    self.prefix_diag = t("prefix.diag.steam_not_discovered");
                    self.prefix_summary = t("step.prefix.sub.not_discovered");
                    return;
                };
                let wine_prefix = game.wine_prefix();
                self.prefix_path = wine_prefix.clone();
                let proton = prefix::proton_dir_from_config_info(&game.compat_data);
                self.proton_path = proton
                    .clone()
                    .unwrap_or_else(|| t("prefix.proton.steam_unknown"));
                let status = proton::read_runtime_status(&wine_prefix);
                self.apply_runtime_status(&status);
                if !Path::new(&wine_prefix).is_dir() {
                    self.prefix_diag = t("prefix.diag.steam_launch_once");
                    self.set_readiness_badge(Some(t("prefix.badge.not_initialized")), false, true);
                    self.prefix_needs_first_launch = true;
                    self.prefix_can_prepare = false;
                    self.prefix_summary = t("step.prefix.sub.launch_once");
                } else {
                    self.prefix_can_prepare = !status.ready() && !status.unknown;
                    if self.prefix_can_prepare {
                        self.prefix_diag
                            .push_str(&t("prefix.diag.steam_close_hint"));
                    }
                }
            }
            GameId::Faugus {
                prefix: faugus_prefix,
                ..
            } => {
                if !faugus_prefix.is_empty() && Path::new(faugus_prefix).is_dir() {
                    self.prefix_path = faugus_prefix.clone();
                    let proton = resolve_faugus_proton(faugus_prefix);
                    self.proton_path = proton
                        .clone()
                        .unwrap_or_else(|| t("prefix.proton.faugus_unknown"));
                    let status = proton::read_runtime_status(faugus_prefix);
                    self.apply_runtime_status(&status);
                    self.prefix_can_prepare =
                        !status.ready() && !status.unknown && proton.is_some();
                    if self.prefix_can_prepare {
                        self.prefix_diag
                            .push_str(&t("prefix.diag.faugus_umu_hint"));
                    } else if status.ready() {
                        self.prefix_diag = t("prefix.diag.faugus_ready");
                    }
                } else {
                    self.prefix_diag = t("prefix.diag.faugus_missing");
                    self.set_readiness_badge(Some(t("prefix.badge.not_initialized")), false, true);
                    self.prefix_summary = t("step.prefix.sub.not_initialized");
                }
            }
        }
    }

    // ---- Library ----

    fn refresh_library_async(&mut self, cx: &mut Context<Self>) {
        if self.busy {
            return;
        }
        self.set_status(t("status.reading_library"), false);
        cx.notify();
        cx.spawn(async move |this, cx| {
            let store_task = cx.background_executor().spawn(async { library::load() });
            let faugus_task = cx.background_executor().spawn(async { faugus::read_rows() });
            let steam_task = cx.background_executor().spawn(async {
                let root = steam::default_steam_root();
                steam::discover(root.as_deref())
            });
            let store_res = store_task.await;
            let faugus_res = faugus_task.await;
            let steam_res = steam_task.await;
            this.update(cx, |this, cx| {
                let mut library_error: Option<String> = None;
                match store_res {
                    Ok(store) => {
                        this.store = store;
                        this.library_load_failed = false;
                    }
                    Err(e) => {
                        this.library_load_failed = true;
                        this.store = LibraryStore::default();
                        library_error = Some(e.to_string());
                    }
                }
                this.faugus_scan = faugus_res;
                this.steam_games = steam_res.games.clone();
                this.steam_scan = steam_res;
                this.model.apply_library(
                    &this.store,
                    this.faugus_scan.as_ref(),
                    &this.steam_scan,
                );
                this.warnings_dismissed = false;
                this.update_detail_pane(true, cx);
                if let Some(error) = library_error {
                    this.set_status(error, true);
                } else {
                    let count = this.model.rail_rows.len();
                    this.set_status(f("status.games_loaded", &[("count", &count)]), false);
                }
                cx.notify();
            })
            .ok();
        })
        .detach();
    }

    fn update_detail_pane(&mut self, select_recommended_step: bool, cx: &mut Context<Self>) {
        let sel = self.model.selected.clone();
        self.selected_release = None;
        self.downloaded_trainer_dir = None;
        self.model.downloaded.clear();
        if let Some(sel) = &sel {
            let downloads = download::list_downloaded(&sel.key());
            self.model.apply_downloaded(sel, &downloads);
            if let Some(first) = downloads.first() {
                self.selected_release = Some(first.release.clone());
                self.downloaded_trainer_dir = Some(first.dir.clone());
            }
        }
        self.primary_action_kind = PrimaryActionKind::Search;
        self.selected_running = false;
        self.recompute_has_trainer();
        self.populate_prefix_details(sel.clone());
        self.update_primary_action();
        if select_recommended_step {
            let step = self.recommended_step();
            self.active_step = step;
            if step == FlowStep::Prefix {
                self.populate_prefix_details(sel.clone());
            }
        }
        if let Some(sel) = sel {
            self.probe_running_state_async(sel, select_recommended_step, cx);
        }
        cx.notify();
    }

    fn probe_running_state_async(
        &mut self,
        row: GameRow,
        allow_auto_advance: bool,
        cx: &mut Context<Self>,
    ) {
        if self.probing_running {
            return;
        }
        self.probing_running = true;
        let key = row.key();
        let store = self.store.clone();
        let steam_games = self.steam_games.clone();
        cx.spawn(async move |this, cx| {
            let row_bg = row.clone();
            let task = cx.background_executor().spawn(async move {
                resolve_row_target(&row_bg, &store, &steam_games).ok
            });
            let running = task.await;
            this.update(cx, |this, cx| {
                this.probing_running = false;
                if this.selected_key().as_deref() != Some(key.as_str()) {
                    if !this.busy {
                        if let Some(current) = this.model.selected.clone() {
                            this.probe_running_state_async(current, true, cx);
                        }
                    }
                    return;
                }
                let changed = this.selected_running != running;
                if changed {
                    let became_running = !this.selected_running && running;
                    this.selected_running = running;
                    if became_running && allow_auto_advance {
                        this.recompute_has_trainer();
                    }
                    if became_running
                        && allow_auto_advance
                        && this.active_step == FlowStep::Game
                        && this.has_trainer
                        && this.prefix_ready
                    {
                        this.set_active_step(FlowStep::Launch, cx);
                    } else {
                        cx.notify();
                    }
                } else {
                    cx.notify();
                }
            })
            .ok();
        })
        .detach();
    }

    // ---- Search & download ----

    fn search_fling_async(&mut self, refresh_catalog: bool, cx: &mut Context<Self>) {
        if self.busy {
            return;
        }
        let Some(game) = self.model.selected.clone() else {
            self.set_status(t("status.select_game_first"), true);
            cx.notify();
            return;
        };
        let query = if self.model.search_text.trim().is_empty() {
            game.name.clone()
        } else {
            self.model.search_text.clone()
        };
        let need_catalog = self.catalog.is_none() || refresh_catalog;
        if need_catalog {
            if self.catalog_loading {
                return;
            }
            self.catalog_loading = true;
            self.set_status(
                t(if refresh_catalog {
                    "status.catalog_refreshing"
                } else {
                    "status.catalog_loading"
                }),
                false,
            );
            cx.notify();
        }
        let existing = self.catalog.clone();
        cx.spawn(async move |this, cx| {
            let catalog_entries: Vec<CatalogEntry>;
            if need_catalog {
                let fetch = cx.background_executor().spawn(async move {
                    let client = download::create_client();
                    let html = download::fetch_text_bounded(
                        &client,
                        catalog::ALL_TRAINERS_URL,
                        catalog::MAX_HTML_BYTES,
                        download::is_same_fling_origin,
                    )
                    .map_err(|e| e.message().to_string())?;
                    catalog::parse_index(&html).map_err(|e| e.message().to_string())
                });
                match fetch.await {
                    Ok(entries) => {
                        catalog_entries = entries;
                    }
                    Err(msg) => {
                        this.update(cx, |this, cx| {
                            this.catalog_loading = false;
                            this.set_status(
                                f("status.open_fling_manual", &[("error", &msg)]),
                                true,
                            );
                            cx.notify();
                        })
                        .ok();
                        return;
                    }
                }
            } else {
                catalog_entries = existing.unwrap_or_default();
            }
            let matches = catalog::search(&catalog_entries, &query);
            this.update(cx, |this, cx| {
                if need_catalog {
                    this.catalog = Some(catalog_entries);
                    this.catalog_loading = false;
                }
                if matches.is_empty() {
                    this.model.catalog_matches.clear();
                    this.catalog_match_row_visible = false;
                    this.match_picker_open = false;
                    this.set_status(f("status.no_matches", &[("query", &query)]), false);
                    cx.notify();
                    return;
                }
                let generation = this.model.next_generation();
                this.model.apply_catalog_matches(&game, generation, &matches);
                this.selected_catalog_match = 0;
                this.catalog_match_row_visible = matches.len() > 1;
                this.match_picker_open = false;
                this.load_releases_for_entry_async(game, matches[0].clone(), generation, cx);
            })
            .ok();
        })
        .detach();
    }

    fn load_releases_for_entry_async(
        &mut self,
        game: GameRow,
        chosen: CatalogEntry,
        generation: i64,
        cx: &mut Context<Self>,
    ) {
        self.releases_loading = true;
        self.set_status(
            f("status.fetching_releases", &[("title", &chosen.title)]),
            false,
        );
        cx.notify();
        let slug = chosen.slug.clone();
        let page_url = chosen.page_url.clone();
        let title = chosen.title.clone();
        cx.spawn(async move |this, cx| {
            let fetch = cx.background_executor().spawn(async move {
                let client = download::create_client();
                let url = format!(
                    "https://{}/wp-json/get_trainer_file_list/{}",
                    catalog::HOST,
                    slug
                );
                let body = download::fetch_text_bounded(
                    &client,
                    &url,
                    download::MAX_FILE_LIST_BYTES,
                    download::is_same_fling_origin,
                )
                .map_err(|e| e.message().to_string())?;
                let urls = download::parse_file_list(&body);
                Ok::<Vec<Release>, String>(download::build_releases(urls, &page_url))
            });
            match fetch.await {
                Ok(releases) => {
                    this.update(cx, |this, cx| {
                        this.releases_loading = false;
                        this.model.apply_releases(&game, generation, Some(&releases), "");
                        if this.selected_key() != Some(game.key()) {
                            cx.notify();
                            return;
                        }
                        this.selected_release = releases.first().cloned();
                        this.downloaded_trainer_dir = None;
                        if let Some(rel) = &this.selected_release {
                            let dir = download::trainer_dir(&game.key(), &rel.download_url);
                            if download::try_read_runnable(&game.key(), &dir).is_ok() {
                                this.downloaded_trainer_dir = Some(dir);
                            }
                        }
                        this.recompute_has_trainer();
                        this.update_primary_action();
                        let text = if releases.is_empty() {
                            f("status.no_standalone_zip_for", &[("title", &title)])
                        } else {
                            let latest = this
                                .selected_release
                                .as_ref()
                                .map(|r| r.label.clone())
                                .unwrap_or_default();
                            f(
                                "status.releases_found",
                                &[
                                    ("count", &releases.len()),
                                    ("title", &title),
                                    ("latest", &latest),
                                ],
                            )
                        };
                        this.set_status(text, false);
                        cx.notify();
                    })
                    .ok();
                }
                Err(msg) => {
                    this.update(cx, |this, cx| {
                        this.releases_loading = false;
                        this.set_status(
                            f("status.open_fling_manual", &[("error", &msg)]),
                            true,
                        );
                        cx.notify();
                    })
                    .ok();
                }
            }
        })
        .detach();
    }

    fn download_selected_async(&mut self, cx: &mut Context<Self>) {
        if self.busy {
            return;
        }
        let (Some(game), Some(release)) =
            (self.model.selected.clone(), self.selected_release.clone())
        else {
            self.set_status(t("status.search_select_first"), true);
            cx.notify();
            return;
        };
        let dir = download::trainer_dir(&game.key(), &release.download_url);
        if download::try_read_runnable(&game.key(), &dir).is_ok() {
            self.downloaded_trainer_dir = Some(dir);
            self.set_status(
                f("status.already_downloaded", &[("label", &release.label)]),
                false,
            );
            self.recompute_has_trainer();
            self.update_primary_action();
            let step = self.recommended_step();
            self.set_active_step(step, cx);
            return;
        }
        self.busy = true;
        self.downloading = true;
        self.set_status(
            f("status.downloading", &[("label", &release.label)]),
            false,
        );
        cx.notify();
        let release_bg = release.clone();
        let key = game.key();
        cx.spawn(async move |this, cx| {
            let task = cx.background_executor().spawn(async move {
                let client = download::create_client();
                download::download(&client, &release_bg, &key)
            });
            let res = task.await;
            this.update(cx, |this, cx| {
                this.downloading = false;
                match res {
                    Ok(path) => {
                        this.downloaded_trainer_dir = Some(path);
                        this.set_status(
                            f("status.downloaded", &[("label", &release.label)]),
                            false,
                        );
                        if this.selected_key() == Some(game.key()) {
                            let downloads = download::list_downloaded(&game.key());
                            this.model.apply_downloaded(&game, &downloads);
                            this.recompute_has_trainer();
                            this.update_primary_action();
                            let step = this.recommended_step();
                            this.active_step = step;
                            if step == FlowStep::Prefix {
                                this.populate_prefix_details(Some(game.clone()));
                            }
                        }
                    }
                    Err(e) => {
                        let text = if e.page_url().is_some() {
                            f("status.open_fling_manual", &[("error", &e.message())])
                        } else {
                            e.message().to_string()
                        };
                        this.set_status(text, true);
                    }
                }
                this.busy = false;
                cx.notify();
            })
            .ok();
        })
        .detach();
    }

    // ---- Run trainer ----

    fn run_trainer_async(&mut self, cx: &mut Context<Self>) {
        if self.busy {
            return;
        }
        let Some(row) = self.model.selected.clone() else {
            return;
        };
        let (Some(release), Some(trainer_dir)) =
            (self.selected_release.clone(), self.downloaded_trainer_dir.clone())
        else {
            self.set_status(t("status.download_trainer_first"), true);
            cx.notify();
            return;
        };
        if let Err(e) = download::try_read_runnable(&row.key(), &trainer_dir) {
            self.set_status(e.message().to_string(), true);
            cx.notify();
            return;
        }
        let trainer_exe = trainer_dir.join("trainer.exe").to_string_lossy().into_owned();
        self.busy = true;
        cx.notify();
        let store = self.store.clone();
        let steam_games = self.steam_games.clone();
        cx.spawn(async move |this, cx| {
            let row_bg = row.clone();
            let store_bg = store.clone();
            let games_bg = steam_games.clone();
            let task = cx.background_executor().spawn(async move {
                let resolved = resolve_row_target(&row_bg, &store_bg, &games_bg);
                let runtime = resolved
                    .target
                    .as_ref()
                    .map(|target| proton::read_runtime_status(&target.prefix_canonical));
                (resolved, runtime)
            });
            let (resolved, runtime) = task.await;
            this.update(cx, |this, cx| {
                if !resolved.ok || resolved.target.is_none() {
                    let msg = if !resolved.error.is_empty() {
                        resolved.error
                    } else {
                        t("status.start_game_in_prefix")
                    };
                    this.set_status(msg, true);
                    this.busy = false;
                    cx.notify();
                    return;
                }
                let target = resolved.target.clone().unwrap();
                let runtime = runtime.unwrap_or_default();
                if runtime.unknown {
                    let msg = runtime
                        .unknown_reason
                        .clone()
                        .unwrap_or_else(|| t("status.registry_unreadable"));
                    this.set_status(msg, true);
                    this.busy = false;
                    cx.notify();
                    return;
                }
                if !runtime.ready() {
                    let items = runtime.missing.join(", ");
                    this.set_status(
                        f("status.missing_prefix", &[("items", &items)]),
                        true,
                    );
                    this.busy = false;
                    cx.notify();
                    return;
                }
                let sandbox_note = t("confirm.run.sandbox_linux");
                let target_label = t("prefix.label.prefix");
                let body = f(
                    "confirm.run.body",
                    &[
                        ("game", &row.name),
                        ("trainer", &trainer_exe),
                        ("source", &release.download_url),
                        ("targetLabel", &target_label),
                        ("target", &target.prefix_canonical),
                        ("sandboxNote", &sandbox_note),
                    ],
                );
                this.confirm = Some(ConfirmDialog {
                    title: t("confirm.run.title"),
                    body,
                    confirm_label: t("confirm.run.button"),
                    pending: PendingConfirm::RunTrainer {
                        row,
                        trainer_dir,
                        release,
                        resolved_target: target,
                    },
                });
                cx.notify();
            })
            .ok();
        })
        .detach();
    }

    fn dispatch_run_trainer(
        &mut self,
        row: GameRow,
        trainer_dir: PathBuf,
        release: Release,
        resolved_target: RunningTarget,
        cx: &mut Context<Self>,
    ) {
        let lock = match prefix_lock::acquire(&resolved_target.prefix_canonical) {
            Ok(guard) => guard,
            Err(e) => {
                self.set_status(e.to_string(), true);
                self.busy = false;
                cx.notify();
                return;
            }
        };
        if let Err(e) = download::try_read_runnable(&row.key(), &trainer_dir) {
            self.set_status(e.message().to_string(), true);
            self.busy = false;
            cx.notify();
            return;
        }
        let trainer_exe = trainer_dir.join("trainer.exe").to_string_lossy().into_owned();
        let store = self.store.clone();
        let steam_games = self.steam_games.clone();
        let host = self.process_host.clone();
        cx.spawn(async move |this, cx| {
            let _lock = lock;
            let row_bg = row.clone();
            let store_bg = store.clone();
            let games_bg = steam_games.clone();
            let task = cx.background_executor().spawn(async move {
                let rechecked = resolve_row_target(&row_bg, &store_bg, &games_bg);
                let runtime = rechecked
                    .target
                    .as_ref()
                    .map(|target| proton::read_runtime_status(&target.prefix_canonical));
                (rechecked, runtime)
            });
            let (rechecked, runtime) = task.await;
            let _ = release;
            this.update(cx, |this, cx| {
                if !rechecked.ok || rechecked.target.is_none() {
                    let msg = if !rechecked.error.is_empty() {
                        rechecked.error.clone()
                    } else {
                        t("status.session_vanished")
                    };
                    this.set_status(msg, true);
                    this.busy = false;
                    cx.notify();
                    return;
                }
                let target = rechecked.target.clone().unwrap();
                if target.prefix_canonical != resolved_target.prefix_canonical
                    || target.wineserver_pid != resolved_target.wineserver_pid
                    || target.proton_dir != resolved_target.proton_dir
                {
                    this.set_status(t("status.session_changed"), true);
                    this.busy = false;
                    cx.notify();
                    return;
                }
                let runtime = runtime.unwrap_or_default();
                if !runtime.ready() {
                    let msg = if runtime.unknown {
                        runtime
                            .unknown_reason
                            .clone()
                            .unwrap_or_else(|| t("status.registry_unreadable"))
                    } else {
                        let items = runtime.missing.join(", ");
                        f("status.missing_runtimes", &[("items", &items)])
                    };
                    this.set_status(msg, true);
                    this.busy = false;
                    cx.notify();
                    return;
                }
                let spec = if let Some(steam_game) = rechecked.steam.as_ref() {
                    let root = steam::default_steam_root()
                        .unwrap_or_else(|| steam_game.steam_root.clone());
                    launch::steam_trainer_command(&trainer_exe, steam_game, &target, &root)
                } else {
                    let profile = rechecked
                        .profile
                        .as_ref()
                        .expect("resolved local/Faugus target carries a profile");
                    launch::local_trainer_command(
                        &trainer_exe,
                        profile,
                        rechecked.game_cwd.as_deref(),
                    )
                };
                match host.start(&spec, "Trainer", &[]) {
                    Ok(child) => {
                        let pid = child.pid;
                        this.set_status(f("status.trainer_started", &[("pid", &pid)]), false);
                    }
                    Err(e) => {
                        this.set_status(launch::format_launch_error(&e), true);
                    }
                }
                this.busy = false;
                cx.notify();
            })
            .ok();
        })
        .detach();
    }

    // ---- Prepare prefix ----

    fn prepare_prefix_async(&mut self, cx: &mut Context<Self>) {
        if self.busy {
            return;
        }
        let Some(row) = self.model.selected.clone() else {
            return;
        };
        let prefix_str;
        let proton_str;
        let mut steam_game: Option<SteamGame> = None;
        let mut profile: Option<PrefixProfile> = None;
        let mut backup_parent: Option<String> = None;
        match &row.id {
            GameId::Steam { app_id } => {
                let Some(game) = self
                    .steam_games
                    .iter()
                    .find(|g| g.app_id == *app_id)
                    .cloned()
                else {
                    self.set_status(t("status.steam_not_discovered"), true);
                    cx.notify();
                    return;
                };
                prefix_str = game.wine_prefix();
                proton_str = prefix::proton_dir_from_config_info(&game.compat_data)
                    .unwrap_or_else(|| t("prefix.proton.steam_unknown"));
                backup_parent = Some(
                    Path::new(&game.compat_data)
                        .join(".fling-launcher-backups")
                        .to_string_lossy()
                        .into_owned(),
                );
                steam_game = Some(game);
            }
            GameId::Local { id } => {
                let game = self.store.local_games.iter().find(|g| g.id == *id).cloned();
                profile = game.and_then(|g| {
                    self.store
                        .profiles
                        .iter()
                        .find(|p| p.id == g.profile_id)
                        .cloned()
                });
                let Some(prof) = profile.clone() else {
                    self.set_status(t("status.no_profile"), true);
                    cx.notify();
                    return;
                };
                prefix_str = prof.prefix_root.clone();
                proton_str = if !prof.proton_dir.is_empty() {
                    prof.proton_dir.clone()
                } else {
                    t("prefix.proton.not_set")
                };
                if !prof.owned {
                    if let Some(canonical) = proc::canonical(&prefix_str) {
                        backup_parent = Some(prefix::external_backup_parent(&canonical));
                    }
                }
            }
            GameId::Faugus {
                prefix: faugus_prefix,
                ..
            } => {
                let Some(faugus_canonical) = proc::canonical(faugus_prefix) else {
                    self.set_status(t("status.faugus_prefix_missing"), true);
                    cx.notify();
                    return;
                };
                let Some(faugus_proton) = resolve_faugus_proton(&faugus_canonical) else {
                    self.set_status(t("status.faugus_proton_missing"), true);
                    cx.notify();
                    return;
                };
                prefix_str = faugus_canonical.clone();
                proton_str = faugus_proton.clone();
                backup_parent = Some(prefix::external_backup_parent(&faugus_canonical));
                profile = Some(PrefixProfile {
                    id: EMPTY_GUID.to_string(),
                    label: "Faugus".to_string(),
                    prefix_root: faugus_canonical,
                    proton_dir: faugus_proton,
                    owned: false,
                });
            }
        }

        // App-owned local prefixes that do not exist yet will be initialized by prepare_local.
        let needs_init = profile.as_ref().is_some_and(|p| p.owned)
            && !Path::new(&prefix_str).join("system.reg").is_file();
        let missing: Vec<String>;
        if needs_init {
            let prof = profile.as_ref().unwrap();
            if prof.proton_dir.trim().is_empty()
                || !Path::new(&prof.proton_dir).join("proton").is_file()
            {
                self.set_status(t("status.choose_proton_dir"), true);
                cx.notify();
                return;
            }
            missing = vec!["vcrun2022".to_string(), "dotnet48".to_string()];
        } else {
            let status = proton::read_runtime_status(&prefix_str);
            if status.unknown {
                let msg = status
                    .unknown_reason
                    .clone()
                    .unwrap_or_else(|| t("prefix.diag.registry_unreadable"));
                self.set_status(msg, true);
                cx.notify();
                return;
            }
            if status.ready() {
                self.set_status(t("status.prefix_already_ready"), false);
                self.populate_prefix_details(Some(row.clone()));
                cx.notify();
                return;
            }
            missing = prefix::missing_verbs(&status);
        }

        let tool_note = t(if steam_game.is_some() {
            "confirm.prepare.tool_steam"
        } else {
            "confirm.prepare.tool_umu"
        });
        let init_line = if needs_init {
            t("confirm.prepare.step_init")
        } else {
            String::new()
        };
        let backup_line = backup_parent
            .as_ref()
            .map(|p| f("confirm.prepare.backup_line", &[("path", p)]))
            .unwrap_or_default();
        let missing_text = missing.join(", ");
        let body = f(
            "confirm.prepare.body",
            &[
                ("game", &row.name),
                ("prefix", &prefix_str),
                ("proton", &proton_str),
                ("initLine", &init_line),
                ("missing", &missing_text),
                ("backupLine", &backup_line),
                ("toolNote", &tool_note),
            ],
        );
        self.confirm = Some(ConfirmDialog {
            title: t("confirm.prepare.title"),
            body,
            confirm_label: t("confirm.prepare.button"),
            pending: PendingConfirm::PreparePrefix {
                row,
                steam_game,
                profile,
                missing,
            },
        });
        cx.notify();
    }

    fn dispatch_prepare_prefix(
        &mut self,
        row: GameRow,
        steam_game: Option<SteamGame>,
        profile: Option<PrefixProfile>,
        missing: Vec<String>,
        cx: &mut Context<Self>,
    ) {
        self.busy = true;
        self.preparing_prefix = true;
        let missing_text = missing.join(", ");
        self.set_status(
            f("status.preparing_prefix", &[("items", &missing_text)]),
            false,
        );
        cx.notify();
        let row_key = row.key();
        let (tx, rx) = std::sync::mpsc::channel::<String>();
        let slot: Arc<Mutex<Option<PrepareOutcome>>> = Arc::new(Mutex::new(None));
        let slot_bg = slot.clone();
        cx.background_executor()
            .spawn(async move {
                let mut runner = prefix::RealProcessRunner;
                let mut progress = |stage: &str| {
                    let _ = tx.send(stage.to_string());
                };
                let outcome = if let Some(game) = steam_game {
                    let root = steam::default_steam_root()
                        .unwrap_or_else(|| game.steam_root.clone());
                    prefix::prepare_steam(&game, &root, &mut runner, Some(&mut progress))
                } else if let Some(profile) = profile {
                    prefix::prepare_local(&profile, &mut runner, Some(&mut progress))
                } else {
                    PrepareOutcome {
                        ok: false,
                        message: t("status.no_profile"),
                        backup_path: None,
                    }
                };
                if let Ok(mut guard) = slot_bg.lock() {
                    *guard = Some(outcome);
                }
            })
            .detach();
        let row_for_finish = row.clone();
        cx.spawn(async move |this, cx| {
            loop {
                let messages: Vec<String> = rx.try_iter().collect();
                let done = slot.lock().ok().and_then(|mut guard| guard.take());
                let finished = done.is_some();
                this.update(cx, |this, cx| {
                    if let Some(last) = messages.last() {
                        if this.selected_key().as_deref() == Some(row_key.as_str()) {
                            this.set_status(last.clone(), false);
                        }
                    }
                    if let Some(outcome) = done {
                        let backup_suffix = outcome
                            .backup_path
                            .as_ref()
                            .map(|p| f("status.backup_suffix", &[("path", p)]))
                            .unwrap_or_default();
                        let text = format!("{}{}", outcome.message, backup_suffix);
                        this.set_status(text, !outcome.ok);
                        this.populate_prefix_details(Some(row_for_finish.clone()));
                        if outcome.ok
                            && this.selected_key() == Some(row_for_finish.key())
                        {
                            let step = this.recommended_step();
                            this.active_step = step;
                            if step == FlowStep::Prefix {
                                this.populate_prefix_details(Some(row_for_finish.clone()));
                            }
                        }
                        this.busy = false;
                        this.preparing_prefix = false;
                    }
                    cx.notify();
                })
                .ok();
                if finished {
                    break;
                }
                cx.background_executor()
                    .timer(Duration::from_millis(50))
                    .await;
            }
        })
        .detach();
    }

    // ---- Start game ----

    fn start_game(&mut self, row: GameRow, cx: &mut Context<Self>) {
        if self.busy {
            return;
        }
        let spec = match &row.id {
            GameId::Steam { app_id } => launch::steam_open_command(*app_id),
            GameId::Local { id } => {
                let Some(game) = self.store.local_games.iter().find(|g| g.id == *id).cloned()
                else {
                    self.cancel_game_wait(cx);
                    self.set_status(t("status.local_not_found"), true);
                    cx.notify();
                    return;
                };
                let Some(profile) = self
                    .store
                    .profiles
                    .iter()
                    .find(|p| p.id == game.profile_id)
                    .cloned()
                else {
                    self.cancel_game_wait(cx);
                    self.set_status(t("status.no_profile"), true);
                    cx.notify();
                    return;
                };
                if profile.proton_dir.trim().is_empty()
                    || !Path::new(&profile.proton_dir).join("proton").is_file()
                {
                    self.cancel_game_wait(cx);
                    self.set_status(t("status.no_proton_runner"), true);
                    cx.notify();
                    return;
                }
                if !Path::new(&profile.prefix_root).is_dir() {
                    self.cancel_game_wait(cx);
                    self.set_status(t("status.prefix_not_present"), true);
                    cx.notify();
                    return;
                }
                launch::local_game_command(&game, &profile)
            }
            GameId::Faugus { game_id, .. } => match launch::faugus_open_command(game_id) {
                Ok(spec) => spec,
                Err(e) => {
                    self.cancel_game_wait(cx);
                    self.set_status(launch::format_launch_error(&e), true);
                    cx.notify();
                    return;
                }
            },
        };
        if let Err(e) = self.process_host.start(&spec, "Game", &[]) {
            self.cancel_game_wait(cx);
            self.set_status(launch::format_launch_error(&e), true);
            cx.notify();
            return;
        }
        self.cancel_game_wait(cx);
        let cancel = Arc::new(AtomicBool::new(false));
        self.wait_cancel = Some(cancel.clone());
        self.wait_serial = self.wait_serial.wrapping_add(1);
        let serial = self.wait_serial;
        let key = row.key();
        self.waiting_for_game = true;
        self.set_status(
            f("status.waiting_for_game", &[("game", &row.name)]),
            false,
        );
        cx.notify();
        let store = self.store.clone();
        let steam_games = self.steam_games.clone();
        let row_bg = row.clone();
        cx.spawn(async move |this, cx| {
            let deadline = Instant::now() + Duration::from_secs(120);
            let result = loop {
                if cancel.load(Ordering::SeqCst) {
                    break RowTarget::failure(t("status.stopped_waiting"));
                }
                if Instant::now() >= deadline {
                    break RowTarget::failure(t("status.game_timeout"));
                }
                let row_probe = row_bg.clone();
                let store_bg = store.clone();
                let games_bg = steam_games.clone();
                let probe_task = cx
                    .background_executor()
                    .spawn(async move { resolve_row_target(&row_probe, &store_bg, &games_bg) });
                let probe = probe_task.await;
                if probe.ok {
                    break probe;
                }
                for _ in 0..20 {
                    if cancel.load(Ordering::SeqCst) {
                        break;
                    }
                    cx.background_executor()
                        .timer(Duration::from_millis(100))
                        .await;
                }
                if cancel.load(Ordering::SeqCst) {
                    break RowTarget::failure(t("status.stopped_waiting"));
                }
            };
            let cancelled = cancel.load(Ordering::SeqCst);
            this.update(cx, |this, cx| {
                if this.wait_serial != serial {
                    return;
                }
                this.waiting_for_game = false;
                if this.selected_key() != Some(key.clone()) {
                    cx.notify();
                    return;
                }
                if result.ok {
                    this.selected_running = true;
                    this.populate_prefix_details(Some(row_bg.clone()));
                    this.set_status(
                        f("status.game_running", &[("game", &row_bg.name)]),
                        false,
                    );
                    this.recompute_has_trainer();
                    this.update_primary_action();
                    if this.has_trainer && this.prefix_ready {
                        this.active_step = FlowStep::Launch;
                    }
                } else {
                    this.set_status(result.error.clone(), !cancelled);
                }
                cx.notify();
            })
            .ok();
        })
        .detach();
    }

    fn cancel_game_wait(&mut self, cx: &mut Context<Self>) {
        let Some(cancel) = self.wait_cancel.take() else {
            return;
        };
        cancel.store(true, Ordering::SeqCst);
        self.waiting_for_game = false;
        cx.notify();
    }

    // ---- Dialogs / confirm ----

    fn resolve_confirm(&mut self, accepted: bool, cx: &mut Context<Self>) {
        let Some(dialog) = self.confirm.take() else {
            return;
        };
        match dialog.pending {
            PendingConfirm::RunTrainer {
                row,
                trainer_dir,
                release,
                resolved_target,
            } => {
                if !accepted {
                    self.set_status(t("status.trainer_cancelled"), false);
                    self.busy = false;
                    cx.notify();
                    return;
                }
                self.dispatch_run_trainer(row, trainer_dir, release, resolved_target, cx);
            }
            PendingConfirm::PreparePrefix {
                row,
                steam_game,
                profile,
                missing,
            } => {
                if !accepted {
                    cx.notify();
                    return;
                }
                self.dispatch_prepare_prefix(row, steam_game, profile, missing, cx);
            }
            PendingConfirm::DeleteTrainer {
                game,
                trainer_dir,
                label,
            } => {
                if accepted {
                    match download::delete_downloaded(&game.key(), &trainer_dir) {
                        Ok(()) => {
                            if self.selected_key() == Some(game.key()) {
                                self.refresh_downloaded_ui(&game);
                                self.set_status(
                                    f("status.deleted_trainer", &[("label", &label)]),
                                    false,
                                );
                            }
                        }
                        Err(e) => self.set_status(e.message().to_string(), true),
                    }
                }
                self.busy = false;
                cx.notify();
            }
            PendingConfirm::DeleteAll { game, downloads } => {
                if accepted {
                    let mut failed: Vec<String> = Vec::new();
                    for downloaded in &downloads {
                        if let Err(e) =
                            download::delete_downloaded(&game.key(), &downloaded.dir)
                        {
                            failed.push(format!("{}: {}", downloaded.record.label, e.message()));
                        }
                    }
                    if self.selected_key() == Some(game.key()) {
                        self.refresh_downloaded_ui(&game);
                        if failed.is_empty() {
                            let count = downloads.len();
                            self.set_status(
                                f(
                                    "status.deleted_all_trainers",
                                    &[("count", &count), ("game", &game.name)],
                                ),
                                false,
                            );
                        } else {
                            let joined = failed.join("; ");
                            self.set_status(
                                f("status.deleted_with_errors", &[("errors", &joined)]),
                                true,
                            );
                        }
                    }
                }
                self.busy = false;
                cx.notify();
            }
        }
    }

    fn refresh_downloaded_ui(&mut self, game: &GameRow) {
        let downloads = download::list_downloaded(&game.key());
        self.model.apply_downloaded(game, &downloads);
        if let Some(dir) = &self.downloaded_trainer_dir {
            if !self.model.downloaded.iter().any(|d| &d.dir == dir) {
                self.downloaded_trainer_dir = None;
                self.selected_release = None;
            }
        }
        if self.downloaded_trainer_dir.is_none() && !self.model.downloaded.is_empty() {
            let first = self.model.downloaded[0].clone();
            self.selected_release = Some(first.release.clone());
            self.downloaded_trainer_dir = Some(first.dir.clone());
        }
        self.recompute_has_trainer();
        self.update_primary_action();
    }

    fn request_delete_downloaded(
        &mut self,
        game: GameRow,
        download: DownloadedTrainer,
        cx: &mut Context<Self>,
    ) {
        if self.busy {
            return;
        }
        self.busy = true;
        let dir_text = download.dir.to_string_lossy().into_owned();
        let body = f(
            "confirm.delete.body",
            &[
                ("label", &download.record.label),
                ("dir", &dir_text),
            ],
        );
        self.confirm = Some(ConfirmDialog {
            title: t("confirm.delete.title"),
            body,
            confirm_label: t("confirm.delete.button"),
            pending: PendingConfirm::DeleteTrainer {
                game,
                trainer_dir: download.dir.clone(),
                label: download.record.label.clone(),
            },
        });
        cx.notify();
    }

    fn request_delete_all_downloaded(&mut self, game: GameRow, cx: &mut Context<Self>) {
        if self.busy {
            return;
        }
        let downloads = self.model.downloaded.clone();
        if downloads.is_empty() {
            return;
        }
        self.busy = true;
        let root = download::trainers_root(&game.key())
            .to_string_lossy()
            .into_owned();
        let count = downloads.len();
        let body = f(
            "confirm.delete_all.body",
            &[
                ("count", &count),
                ("game", &game.name),
                ("dir", &root),
            ],
        );
        self.confirm = Some(ConfirmDialog {
            title: t("confirm.delete_all.title"),
            body,
            confirm_label: t("confirm.delete_all.button"),
            pending: PendingConfirm::DeleteAll { game, downloads },
        });
        cx.notify();
    }

    // ---- Rail / hidden ----

    fn select_rail_row(&mut self, row: GameRow, cx: &mut Context<Self>) {
        if self.selected_key() != Some(row.key()) {
            self.cancel_game_wait(cx);
            self.model.select(Some(row));
            self.catalog_match_row_visible = false;
            self.match_picker_open = false;
        }
        self.update_detail_pane(true, cx);
    }

    pub fn toggle_show_hidden(&mut self, cx: &mut Context<Self>) {
        let show = !self.model.show_hidden;
        self.model.set_show_hidden(show);
        self.update_detail_pane(true, cx);
    }

    fn set_hidden(&mut self, row: GameRow, hide: bool, cx: &mut Context<Self>) {
        if self.busy {
            return;
        }
        if self.library_load_failed {
            self.set_status(t("status.malformed_library_hidden"), true);
            cx.notify();
            return;
        }
        let key = row.key();
        let mut keys = self.store.hidden_game_keys.clone();
        if hide {
            if !keys.iter().any(|k| k == &key) {
                keys.push(key);
            }
        } else {
            keys.retain(|k| k != &key);
        }
        let new_store = LibraryStore {
            version: self.store.version,
            profiles: self.store.profiles.clone(),
            local_games: self.store.local_games.clone(),
            hidden_game_keys: keys,
        };
        if let Err(e) = library::save(&new_store) {
            let error = e.to_string();
            self.set_status(
                f("status.save_hidden_failed", &[("error", &error)]),
                true,
            );
            cx.notify();
            return;
        }
        self.store = new_store;
        self.model.apply_library(
            &self.store,
            self.faugus_scan.as_ref(),
            &self.steam_scan,
        );
        self.update_detail_pane(true, cx);
        let text = if hide {
            f("status.game_hidden", &[("game", &row.name)])
        } else {
            f("status.game_unhidden", &[("game", &row.name)])
        };
        self.set_status(text, false);
        cx.notify();
    }

    // ---- Misc ----

    fn open_fling_page(&mut self, cx: &mut Context<Self>) {
        if self.model.selected.is_none() {
            return;
        }
        let url = self
            .selected_release
            .as_ref()
            .map(|r| r.page_url.clone())
            .unwrap_or_else(|| catalog::ALL_TRAINERS_URL.to_string());
        if !download::is_same_fling_origin(&url) {
            self.set_status(t("status.refuse_non_fling"), true);
            cx.notify();
            return;
        }
        let spec = match launch::open_fling_url_command(&url) {
            Ok(spec) => spec,
            Err(e) => {
                let error = launch::format_launch_error(&e);
                self.set_status(f("status.open_page_failed", &[("error", &error)]), true);
                cx.notify();
                return;
            }
        };
        if let Err(e) = self.process_host.start(&spec, "Browser", &[]) {
            let error = launch::format_launch_error(&e);
            self.set_status(f("status.open_page_failed", &[("error", &error)]), true);
            cx.notify();
        }
    }

    fn toggle_language(&mut self, cx: &mut Context<Self>) {
        localization::Localization::current().cycle_language(true);
        self.warnings_dismissed = false;
        self.populate_prefix_details(self.model.selected.clone());
        self.update_primary_action();
        cx.notify();
    }

    fn toggle_theme(&mut self, cx: &mut Context<Self>) {
        self.theme = if self.theme == "light" {
            "dark".to_string()
        } else {
            "light".to_string()
        };
        theme::save(&self.theme);
        cx.notify();
    }

    fn focus_search(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        self.set_active_step(FlowStep::Trainer, cx);
        self.active_input = Some(InputField::Search);
        window.focus(&self.focus_handle, cx);
        cx.notify();
    }

    fn select_release(&mut self, release: Release, cx: &mut Context<Self>) {
        if self.busy {
            return;
        }
        let Some(game) = self.model.selected.clone() else {
            return;
        };
        self.selected_release = Some(release.clone());
        let dir = download::trainer_dir(&game.key(), &release.download_url);
        self.downloaded_trainer_dir = if download::try_read_runnable(&game.key(), &dir).is_ok() {
            Some(dir)
        } else {
            None
        };
        self.recompute_has_trainer();
        self.update_primary_action();
        cx.notify();
    }

    fn select_downloaded(&mut self, download: DownloadedTrainer, cx: &mut Context<Self>) {
        self.selected_release = Some(download.release.clone());
        self.downloaded_trainer_dir = Some(download.dir.clone());
        self.recompute_has_trainer();
        self.update_primary_action();
        cx.notify();
    }

    fn select_catalog_match(&mut self, index: usize, cx: &mut Context<Self>) {
        if self.busy {
            return;
        }
        let Some(game) = self.model.selected.clone() else {
            return;
        };
        let Some(chosen) = self.model.catalog_matches.get(index).cloned() else {
            return;
        };
        self.selected_catalog_match = index;
        self.match_picker_open = false;
        let generation = self.model.next_generation();
        self.load_releases_for_entry_async(game, chosen, generation, cx);
    }

    fn on_key_down(&mut self, event: &KeyDownEvent, window: &mut Window, cx: &mut Context<Self>) {
        let keystroke = &event.keystroke;
        let ctrl = keystroke.modifiers.control;
        let key = keystroke.key.as_str();

        if self.confirm.is_some() {
            if key == "escape" {
                self.resolve_confirm(false, cx);
            } else if key == "enter" {
                self.resolve_confirm(true, cx);
            }
            return;
        }
        if self.add_game.is_some() {
            if key == "escape" {
                self.close_add_game(cx);
                return;
            }
            if key == "enter" {
                self.save_add_game(cx);
                return;
            }
            if key == "backspace" {
                self.add_game_backspace(cx);
                return;
            }
            if ctrl && key.eq_ignore_ascii_case("v") {
                self.add_game_paste(cx);
                return;
            }
            if let Some(text) = &keystroke.key_char {
                if !keystroke.modifiers.control
                    && !keystroke.modifiers.platform
                    && !keystroke.modifiers.alt
                {
                    self.add_game_type(text, cx);
                }
            }
            return;
        }

        if ctrl && key.eq_ignore_ascii_case("f") {
            self.focus_search(window, cx);
            return;
        }
        if key == "escape" {
            if self.active_input == Some(InputField::Search)
                && !self.model.search_text.is_empty()
            {
                self.model.search_text.clear();
                cx.notify();
                return;
            }
            self.selected_release = None;
            self.downloaded_trainer_dir = None;
            self.recompute_has_trainer();
            self.update_primary_action();
            cx.notify();
            return;
        }
        if key == "enter" && self.active_input == Some(InputField::Search) {
            self.search_fling_async(false, cx);
            return;
        }
        if self.active_input == Some(InputField::Search) {
            if key == "backspace" {
                if self.model.search_text.pop().is_some() {
                    cx.notify();
                }
                return;
            }
            if ctrl && key.eq_ignore_ascii_case("v") {
                if let Some(text) = cx
                    .read_from_clipboard()
                    .and_then(|item| item.text())
                {
                    let clean: String = text.chars().filter(|c| *c != '\n' && *c != '\r').collect();
                    self.model.search_text.push_str(&clean);
                    cx.notify();
                }
                return;
            }
            if let Some(text) = &keystroke.key_char {
                if !keystroke.modifiers.control
                    && !keystroke.modifiers.platform
                    && !keystroke.modifiers.alt
                {
                    self.model.search_text.push_str(text);
                    cx.notify();
                }
            }
        }
    }
}
