//! Port of `FlingLauncher/Views/WorkbenchModel.cs`: rail rows, selection, hidden state,
//! search/release collections with generation-guarded applies.

use std::collections::HashSet;

use fling_core::catalog::CatalogEntry;
use fling_core::download::{DownloadedTrainer, Release};
use fling_core::faugus::FaugusScan;
use fling_core::localization::{f, t};
use fling_core::model::{GameId, LibraryStore, PrefixProfile};
use fling_core::proc::RunningTarget;
use fling_core::steam::SteamScan;

/// One library rail row: game plus its derived state for display.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct GameRow {
    pub id: GameId,
    pub name: String,
    pub kind: String,
    pub status_text: String,
    pub hidden: bool,
}

impl GameRow {
    pub fn key(&self) -> String {
        self.id.disk_key()
    }

    pub fn hidden_badge_text(&self) -> String {
        t("rail.badge.hidden")
    }

    pub fn hide_tooltip(&self) -> String {
        if self.hidden {
            t("rail.tooltip.unhide")
        } else {
            t("rail.tooltip.hide")
        }
    }
}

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

/// The 4-step recommendation as a pure function of the derived state (the GPUI shell
/// previously computed this inline in its entity, untestable without a window).
pub fn recommended_step(
    has_selection: bool,
    has_verified_trainer: bool,
    prefix_needs_first_launch: bool,
    prefix_ready: bool,
    prefix_can_prepare: bool,
    selected_running: bool,
) -> FlowStep {
    if !has_selection || !has_verified_trainer {
        return FlowStep::Trainer;
    }
    if prefix_needs_first_launch {
        return FlowStep::Game;
    }
    if !prefix_ready && prefix_can_prepare {
        return FlowStep::Prefix;
    }
    if !selected_running {
        return FlowStep::Game;
    }
    FlowStep::Launch
}

/// Session identity equality for dispatch recheck: canonical prefix, wineserver pid and
/// Proton directory must all match the pre-confirmation resolution.
pub fn dispatch_identity_matches(before: &RunningTarget, after: &RunningTarget) -> bool {
    before.prefix_canonical == after.prefix_canonical
        && before.wineserver_pid == after.wineserver_pid
        && before.proton_dir == after.proton_dir
}

#[derive(Debug, Clone)]
pub struct WorkbenchModel {
    pub rows: Vec<GameRow>,
    pub rail_rows: Vec<GameRow>,
    pub catalog_matches: Vec<CatalogEntry>,
    pub releases: Vec<Release>,
    pub downloaded: Vec<DownloadedTrainer>,
    pub selected: Option<GameRow>,
    pub show_hidden: bool,
    pub search_text: String,
    pub status_line: String,
    pub status_attention: bool,
    pub profiles: Vec<PrefixProfile>,
    request_generation: i64,
}

impl Default for WorkbenchModel {
    fn default() -> Self {
        Self {
            rows: Vec::new(),
            rail_rows: Vec::new(),
            catalog_matches: Vec::new(),
            releases: Vec::new(),
            downloaded: Vec::new(),
            selected: None,
            show_hidden: false,
            search_text: String::new(),
            status_line: t("status.select_game"),
            status_attention: false,
            profiles: Vec::new(),
            request_generation: 0,
        }
    }
}

fn lower_cmp(a: &str, b: &str) -> std::cmp::Ordering {
    a.to_lowercase().cmp(&b.to_lowercase())
}

impl WorkbenchModel {
    /// Rebuilds rail rows from local games, Faugus imports and the Steam scan.
    /// Each section sorted case-insensitively by name then ID. Keeps selection by GameId;
    /// when it vanished selects the first remaining row.
    pub fn apply_library(
        &mut self,
        store: &LibraryStore,
        faugus: Option<&FaugusScan>,
        steam: &SteamScan,
    ) {
        let hidden: HashSet<&str> = store.hidden_game_keys.iter().map(String::as_str).collect();
        let mut rows: Vec<GameRow> = Vec::new();

        let mut locals: Vec<_> = store.local_games.iter().collect();
        locals.sort_by(|a, b| lower_cmp(&a.name, &b.name).then_with(|| a.id.cmp(&b.id)));
        for game in locals {
            let id = GameId::Local { id: game.id.clone() };
            let key = id.disk_key();
            rows.push(GameRow {
                id,
                name: game.name.clone(),
                kind: "Local".to_string(),
                status_text: String::new(),
                hidden: hidden.contains(key.as_str()),
            });
        }

        if let Some(faugus) = faugus {
            let mut imported: Vec<_> = faugus.rows.iter().filter(|r| r.is_importable()).collect();
            imported.sort_by(|a, b| {
                let at = a.title.as_deref().unwrap_or("");
                let bt = b.title.as_deref().unwrap_or("");
                lower_cmp(at, bt)
                    .then_with(|| a.game_id.as_deref().unwrap_or("").cmp(b.game_id.as_deref().unwrap_or("")))
            });
            for row in imported {
                let game_id = row.game_id.clone().unwrap_or_default();
                let title = row.title.clone().unwrap_or_default();
                let path = row.path.clone().unwrap_or_default();
                let prefix = row.prefix.clone().unwrap_or_default();
                let disable_umu = row.disable_umu();
                let id = GameId::Faugus {
                    game_id,
                    title: title.clone(),
                    path,
                    prefix,
                    disable_umu,
                };
                let key = id.disk_key();
                rows.push(GameRow {
                    id,
                    name: title,
                    kind: "Faugus".to_string(),
                    status_text: String::new(),
                    hidden: hidden.contains(key.as_str()),
                });
            }
        }

        let mut steam_games: Vec<_> = steam.games.iter().collect();
        steam_games.sort_by(|a, b| lower_cmp(&a.name, &b.name).then_with(|| a.app_id.cmp(&b.app_id)));
        for game in steam_games {
            let id = GameId::Steam { app_id: game.app_id };
            let key = id.disk_key();
            rows.push(GameRow {
                id,
                name: game.name.clone(),
                kind: "Steam".to_string(),
                status_text: String::new(),
                hidden: hidden.contains(key.as_str()),
            });
        }

        self.rows = rows;
        self.profiles = store.profiles.clone();
        self.rebuild_rail_rows();
        let kept = self
            .selected
            .as_ref()
            .and_then(|sel| self.rail_rows.iter().find(|r| r.key() == sel.key()).cloned());
        self.selected = kept.or_else(|| self.rail_rows.first().cloned());
        self.status_line = match &self.selected {
            Some(sel) => f("status.selected_game", &[("game", &sel.name)]),
            None => {
                if !self.rows.is_empty() && !self.show_hidden {
                    t("status.all_hidden")
                } else {
                    t("status.add_game_to_begin")
                }
            }
        };
    }

    fn rebuild_rail_rows(&mut self) {
        self.rail_rows = self
            .rows
            .iter()
            .filter(|row| self.show_hidden || !row.hidden)
            .cloned()
            .collect();
    }

    /// Toggles whether hidden rows appear in the rail; falls back to the first visible row if selected vanished.
    pub fn set_show_hidden(&mut self, show: bool) {
        self.show_hidden = show;
        self.rebuild_rail_rows();
        let kept = self
            .selected
            .as_ref()
            .and_then(|sel| self.rail_rows.iter().find(|r| r.key() == sel.key()).cloned());
        self.selected = kept.or_else(|| self.rail_rows.first().cloned());
    }

    pub fn select(&mut self, row: Option<GameRow>) {
        self.selected = row;
        if let Some(row) = &self.selected {
            // Stale results from another game must not survive a selection change scoped by GameId.
            self.request_generation += 1;
            self.search_text = String::new();
            self.catalog_matches.clear();
            self.releases.clear();
            self.downloaded.clear();
            self.status_line = f("status.selected_game", &[("game", &row.name)]);
            self.status_attention = false;
        }
    }

    /// Applies the selected game's cached trainers; results for another game are dropped.
    pub fn apply_downloaded(&mut self, for_row: &GameRow, downloads: &[DownloadedTrainer]) {
        if self.selected.as_ref().map(GameRow::key) != Some(for_row.key()) {
            return;
        }
        self.downloaded = downloads.to_vec();
    }

    /// Applies matched FLiNG catalogue pages for the current search generation.
    pub fn apply_catalog_matches(
        &mut self,
        for_row: &GameRow,
        generation: i64,
        matches: &[CatalogEntry],
    ) {
        if self.selected.as_ref().map(GameRow::key) != Some(for_row.key())
            || generation != self.request_generation
        {
            return;
        }
        self.catalog_matches = matches.to_vec();
    }

    /// Applies search matches; a stale response (older generation) is dropped.
    pub fn apply_releases(
        &mut self,
        for_row: &GameRow,
        generation: i64,
        found: Option<&[Release]>,
        error: &str,
    ) {
        if self.selected.as_ref().map(GameRow::key) != Some(for_row.key())
            || generation != self.request_generation
        {
            return;
        }
        self.releases.clear();
        if !error.is_empty() {
            self.status_line = error.to_string();
            self.status_attention = true;
        } else {
            let found = found.unwrap_or(&[]);
            self.releases = found.to_vec();
            self.status_line = if !found.is_empty() {
                f(
                    "status.releases_for",
                    &[("count", &found.len()), ("game", &for_row.name)],
                )
            } else {
                t("status.no_standalone_zip")
            };
            self.status_attention = false;
        }
    }

    pub fn next_generation(&mut self) -> i64 {
        self.request_generation += 1;
        self.request_generation
    }

    /// Explicit library refresh keeps selection by GameId; gone selects the first remaining.
    #[allow(dead_code)]
    pub fn selection_after_refresh(&mut self, disk_key: &GameId) {
        let key = disk_key.disk_key();
        let kept = self
            .rail_rows
            .iter()
            .find(|r| r.key() == key)
            .cloned()
            .or_else(|| self.rail_rows.first().cloned());
        self.selected = kept;
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use fling_core::catalog::CatalogEntry;
    use fling_core::download::{DownloadedTrainer, Release, ReleaseRecord};
    use fling_core::faugus::FaugusRow;
    use fling_core::localization::Localization;
    use fling_core::model::{GameId, LibraryStore, LocalGame, SteamGame};
    use fling_core::steam::SteamScan;
    use std::path::PathBuf;
    use std::sync::atomic::{AtomicU32, Ordering};

    static NEXT_ID: AtomicU32 = AtomicU32::new(1);

    fn fresh_id() -> String {
        let n = NEXT_ID.fetch_add(1, Ordering::SeqCst);
        format!("00000000-0000-0000-0000-{n:012}")
    }

    fn model() -> WorkbenchModel {
        Localization::current().set_language("en", false);
        WorkbenchModel::default()
    }

    fn local_with_id(name: &str, id: &str) -> LocalGame {
        LocalGame {
            id: id.to_string(),
            name: name.to_string(),
            game_exe: format!("/games/{name}.exe"),
            running_exe: String::new(),
            profile_id: fresh_id(),
        }
    }

    fn local(name: &str) -> LocalGame {
        local_with_id(name, &fresh_id())
    }

    fn faugus(id: &str, title: &str) -> FaugusRow {
        FaugusRow {
            game_id: Some(id.to_string()),
            title: Some(title.to_string()),
            path: Some(format!("/games/{id}.exe")),
            prefix: Some("/tmp/flingtests/prefix".to_string()),
            runner: None,
            disable_umu_raw: None,
        }
    }

    fn steam(app_id: u32, name: &str) -> SteamGame {
        SteamGame {
            app_id,
            name: name.to_string(),
            install_dir: format!("/steam/common/{name}"),
            steam_root: "/steam".to_string(),
            compat_data: format!("/steam/compatdata/{app_id}"),
        }
    }

    fn release(label: &str) -> Release {
        Release {
            label: label.to_string(),
            page_url: "https://flingtrainer.com/trainer/x-trainer/".to_string(),
            download_url: "https://flingtrainer.com/wp-content/uploads/2024/06/x.zip".to_string(),
        }
    }

    fn store(games: Vec<LocalGame>) -> LibraryStore {
        LibraryStore {
            version: 1,
            profiles: Vec::new(),
            local_games: games,
            hidden_game_keys: Vec::new(),
        }
    }

    #[test]
    fn apply_library_sorts_local_then_faugus_then_steam_by_name() {
        let mut model = model();

        model.apply_library(
            &store(vec![local("zeta local"), local("Alpha local")]),
            Some(&FaugusScan {
                rows: vec![faugus("g", "Middle faugus")],
                warnings: Vec::new(),
            }),
            &SteamScan {
                games: vec![steam(10, "Beta steam")],
                warnings: Vec::new(),
            },
        );

        assert_eq!(
            model.rows.iter().map(|r| r.name.as_str()).collect::<Vec<_>>(),
            vec!["Alpha local", "zeta local", "Middle faugus", "Beta steam"]
        );
        assert_eq!(
            model.rows.iter().map(|r| r.kind.as_str()).collect::<Vec<_>>(),
            vec!["Local", "Local", "Faugus", "Steam"]
        );
        assert_eq!(model.selected.as_ref().unwrap().name, "Alpha local");
    }

    #[test]
    fn apply_library_keeps_the_current_selection_by_game_id() {
        let mut model = model();
        let original = store(vec![local("Alpha"), local("Beta")]);
        model.apply_library(&original, None, &SteamScan::default());
        let beta = model.rows[1].clone();
        model.select(Some(beta.clone()));

        model.apply_library(
            &store(original.local_games.clone()),
            None,
            &SteamScan::default(),
        );

        let selected = model.selected.expect("selection retained");
        assert_eq!(selected.key(), beta.key());
        assert_eq!(selected.name, "Beta");
    }

    #[test]
    fn apply_library_falls_back_to_first_row_when_selection_vanished() {
        let mut model = model();
        model.apply_library(&store(vec![local("Alpha")]), None, &SteamScan::default());
        let alpha = model.rows[0].clone();
        model.select(Some(alpha));

        model.apply_library(&store(vec![local("Gamma")]), None, &SteamScan::default());

        assert_eq!(model.selected.as_ref().unwrap().name, "Gamma");
        assert_eq!(model.rows.len(), 1);
    }

    #[test]
    fn apply_library_with_no_games_reports_add_a_game() {
        let mut model = model();

        model.apply_library(&store(Vec::new()), None, &SteamScan::default());

        assert!(model.rows.is_empty());
        assert!(model.selected.is_none());
        assert_eq!(model.status_line, "Add a game to begin.");
    }

    #[test]
    fn select_clears_releases_of_the_previous_game() {
        let mut model = model();
        model.apply_library(
            &store(vec![local("Alpha"), local("Beta")]),
            None,
            &SteamScan::default(),
        );
        model.releases.push(release("old"));
        assert_eq!(model.releases.len(), 1);

        let beta = model.rows[1].clone();
        model.select(Some(beta));

        assert!(model.releases.is_empty());
        assert_eq!(model.selected.as_ref().unwrap().name, "Beta");
        assert!(!model.status_attention);
    }

    #[test]
    fn apply_releases_accepts_the_current_generation() {
        let mut model = model();
        model.apply_library(&store(vec![local("Alpha")]), None, &SteamScan::default());
        let row = model.selected.clone().unwrap();
        let generation = model.next_generation();

        model.apply_releases(
            &row,
            generation,
            Some(&[release("v1"), release("v2")]),
            "",
        );

        assert_eq!(
            model.releases.iter().map(|r| r.label.as_str()).collect::<Vec<_>>(),
            vec!["v1", "v2"]
        );
        assert_eq!(model.status_line, "2 releases for Alpha.");
        assert!(!model.status_attention);
    }

    #[test]
    fn apply_releases_drops_stale_generations() {
        let mut model = model();
        model.apply_library(&store(vec![local("Alpha")]), None, &SteamScan::default());
        let row = model.selected.clone().unwrap();
        let generation = model.next_generation();
        model.apply_releases(&row, generation, Some(&[release("current")]), "");

        model.apply_releases(&row, generation - 1, Some(&[release("stale")]), "stale error");

        assert_eq!(model.releases.len(), 1);
        assert_eq!(model.releases[0].label, "current");
        assert_ne!(model.status_line, "stale error");
    }

    #[test]
    fn apply_releases_drops_results_for_another_game() {
        let mut model = model();
        model.apply_library(
            &store(vec![local("Alpha"), local("Beta")]),
            None,
            &SteamScan::default(),
        );
        let selected = model.selected.clone().unwrap();
        let other = model
            .rows
            .iter()
            .find(|r| r.key() != selected.key())
            .cloned()
            .unwrap();
        let generation = model.next_generation();

        model.apply_releases(&other, generation, Some(&[release("wrong game")]), "");

        assert!(model.releases.is_empty());
    }

    #[test]
    fn apply_releases_error_clears_rows_and_raises_attention() {
        let mut model = model();
        model.apply_library(&store(vec![local("Alpha")]), None, &SteamScan::default());
        let row = model.selected.clone().unwrap();
        let generation = model.next_generation();
        model.apply_releases(&row, generation, Some(&[release("v1")]), "");

        model.apply_releases(&row, generation, None, "Site refused the search.");

        assert!(model.releases.is_empty());
        assert_eq!(model.status_line, "Site refused the search.");
        assert!(model.status_attention);
    }

    #[test]
    fn apply_releases_without_matches_is_an_empty_state() {
        let mut model = model();
        model.apply_library(&store(vec![local("Alpha")]), None, &SteamScan::default());
        let row = model.selected.clone().unwrap();
        let generation = model.next_generation();

        model.apply_releases(&row, generation, Some(&[]), "");

        assert!(model.releases.is_empty());
        assert_eq!(model.status_line, "No standalone ZIP found.");
        assert!(!model.status_attention);
    }

    #[test]
    fn hidden_games_are_collapsed_until_show_hidden_is_enabled() {
        let mut model = model();
        let alpha = local("Alpha");
        let beta = local("Beta");
        let hidden_key = GameId::Local { id: beta.id.clone() }.disk_key();
        let library = LibraryStore {
            version: 1,
            profiles: Vec::new(),
            local_games: vec![alpha, beta],
            hidden_game_keys: vec![hidden_key],
        };

        model.apply_library(&library, None, &SteamScan::default());

        assert_eq!(
            model.rail_rows.iter().map(|r| r.name.as_str()).collect::<Vec<_>>(),
            vec!["Alpha"]
        );
        assert_eq!(
            model.rows.iter().map(|r| r.name.as_str()).collect::<Vec<_>>(),
            vec!["Alpha", "Beta"]
        );
        assert_eq!(model.selected.as_ref().unwrap().name, "Alpha");
        assert!(model.rows.iter().find(|r| r.name == "Beta").unwrap().hidden);

        model.set_show_hidden(true);

        assert_eq!(
            model.rail_rows.iter().map(|r| r.name.as_str()).collect::<Vec<_>>(),
            vec!["Alpha", "Beta"]
        );
        assert!(model.show_hidden);
    }

    #[test]
    fn hiding_every_game_leaves_no_rail_selection_and_reports_all_hidden() {
        let mut model = model();
        let alpha = local("Alpha");
        let library = LibraryStore {
            version: 1,
            profiles: Vec::new(),
            local_games: vec![alpha.clone()],
            hidden_game_keys: vec![GameId::Local { id: alpha.id }.disk_key()],
        };

        model.apply_library(&library, None, &SteamScan::default());

        assert!(model.rail_rows.is_empty());
        assert!(model.selected.is_none());
        assert!(model.status_line.contains("All games are hidden"));
    }

    #[test]
    fn selection_after_refresh_keeps_the_game_id() {
        let mut model = model();
        model.apply_library(
            &store(vec![local("Alpha"), local("Beta")]),
            None,
            &SteamScan::default(),
        );
        let second = model.rows[1].id.clone();

        model.selection_after_refresh(&second);

        assert_eq!(model.selected.as_ref().unwrap().key(), second.disk_key());
    }

    #[test]
    fn apply_downloaded_is_scoped_to_the_selected_game_and_cleared_on_select() {
        let mut model = model();
        model.apply_library(
            &store(vec![local("Alpha"), local("Beta")]),
            None,
            &SteamScan::default(),
        );
        let row = model.selected.clone().unwrap();
        let cached = release("cached");
        let record = ReleaseRecord {
            label: "cached".to_string(),
            page_url: cached.page_url.clone(),
            download_url: cached.download_url.clone(),
            game_key: row.key(),
            sha256: "a".repeat(64),
        };
        let download = DownloadedTrainer {
            dir: PathBuf::from("/tmp/cached"),
            record,
            release: cached,
        };

        model.apply_downloaded(&row, &[download.clone()]);
        assert_eq!(model.downloaded.len(), 1);

        let other = model
            .rows
            .iter()
            .find(|r| r.key() != row.key())
            .cloned()
            .unwrap();
        model.apply_downloaded(&other, &[download]);
        assert_eq!(model.downloaded.len(), 1);

        model.select(Some(other));
        assert!(model.downloaded.is_empty());
    }

    #[test]
    fn selection_after_refresh_falls_back_to_the_first_row() {
        let mut model = model();
        model.apply_library(
            &store(vec![local("Alpha"), local("Beta")]),
            None,
            &SteamScan::default(),
        );

        model.selection_after_refresh(&GameId::Local { id: fresh_id() });

        assert_eq!(model.selected.as_ref().unwrap().key(), model.rows[0].key());
    }

    #[test]
    fn apply_library_ties_break_by_id_and_app_id() {
        let mut model = model();
        let local_b = local_with_id("same", "00000000-0000-0000-0000-00000000000b");
        let local_a = local_with_id("Same", "00000000-0000-0000-0000-00000000000a");

        model.apply_library(
            &store(vec![local_b, local_a]),
            None,
            &SteamScan {
                games: vec![steam(20, "same"), steam(10, "Same")],
                warnings: Vec::new(),
            },
        );

        assert_eq!(
            model.rows[0].id,
            GameId::Local {
                id: "00000000-0000-0000-0000-00000000000a".to_string()
            }
        );
        assert_eq!(
            model.rows[1].id,
            GameId::Local {
                id: "00000000-0000-0000-0000-00000000000b".to_string()
            }
        );
        assert_eq!(model.rows[2].id, GameId::Steam { app_id: 10 });
        assert_eq!(model.rows[3].id, GameId::Steam { app_id: 20 });
    }

    fn catalog_entry(title: &str, slug: &str) -> CatalogEntry {
        CatalogEntry {
            title: title.to_string(),
            page_url: format!("https://flingtrainer.com/trainer/{slug}/"),
            slug: slug.to_string(),
        }
    }

    #[test]
    fn apply_catalog_matches_accepts_current_generation_and_drops_stale() {
        let mut model = model();
        model.apply_library(&store(vec![local("Alpha")]), None, &SteamScan::default());
        let row = model.selected.clone().unwrap();
        let generation = model.next_generation();
        let current = catalog_entry("Alpha Trainer", "alpha-trainer");

        model.apply_catalog_matches(&row, generation, std::slice::from_ref(&current));
        assert_eq!(model.catalog_matches, vec![current.clone()]);

        model.apply_catalog_matches(
            &row,
            generation - 1,
            &[catalog_entry("Stale Trainer", "stale-trainer")],
        );
        assert_eq!(model.catalog_matches, vec![current]);
    }

    #[test]
    fn apply_catalog_matches_drops_results_for_another_game() {
        let mut model = model();
        model.apply_library(
            &store(vec![local("Alpha"), local("Beta")]),
            None,
            &SteamScan::default(),
        );
        let selected = model.selected.clone().unwrap();
        let other = model
            .rows
            .iter()
            .find(|r| r.key() != selected.key())
            .cloned()
            .unwrap();
        let generation = model.next_generation();

        model.apply_catalog_matches(
            &other,
            generation,
            &[catalog_entry("Wrong Game", "wrong-game")],
        );

        assert!(model.catalog_matches.is_empty());
    }

    #[test]
    fn recommended_step_covers_every_branch() {
        // No selection or no verified trainer always lands on Trainer.
        assert_eq!(recommended_step(false, true, false, true, false, true), FlowStep::Trainer);
        assert_eq!(recommended_step(true, false, false, true, false, true), FlowStep::Trainer);
        // Verified but prefix never initialized -> launch the game once first.
        assert_eq!(recommended_step(true, true, true, false, false, false), FlowStep::Game);
        // Verified, prefix preparable but not ready -> Prefix.
        assert_eq!(recommended_step(true, true, false, false, true, false), FlowStep::Prefix);
        // Verified, prefix ready, game not running -> Game.
        assert_eq!(recommended_step(true, true, false, true, false, false), FlowStep::Game);
        // Everything ready -> Launch.
        assert_eq!(recommended_step(true, true, false, true, false, true), FlowStep::Launch);
    }

    #[test]
    fn dispatch_identity_requires_all_three_fields() {
        let base = RunningTarget {
            prefix_canonical: "/pfx".to_string(),
            proton_dir: "/proton".to_string(),
            wineserver_pid: 42,
            steam_app_id: Some(1332010),
        };
        assert!(dispatch_identity_matches(&base, &base.clone()));

        let mut changed = base.clone();
        changed.prefix_canonical = "/other".to_string();
        assert!(!dispatch_identity_matches(&base, &changed));

        let mut changed = base.clone();
        changed.wineserver_pid = 43;
        assert!(!dispatch_identity_matches(&base, &changed));

        let mut changed = base.clone();
        changed.proton_dir = "/other-proton".to_string();
        assert!(!dispatch_identity_matches(&base, &changed));

        // AppID is not part of dispatch identity.
        let mut changed = base.clone();
        changed.steam_app_id = Some(7);
        assert!(dispatch_identity_matches(&base, &changed));
    }
}
