//! Modal dialog state and the Add local game workflow (port of `ConfirmDialog.cs` and
//! `AddGameDialog.cs`).

use super::*;
use gpui::PathPromptOptions;

#[derive(Clone, Copy, PartialEq, Eq)]
pub enum AddField {
    Exe,
    Name,
    RunningExe,
    ProfileLabel,
    PrefixRoot,
    ProtonDir,
}

#[derive(Clone)]
pub enum PendingConfirm {
    RunTrainer {
        row: GameRow,
        trainer_dir: PathBuf,
        release: Release,
        resolved_target: RunningTarget,
    },
    PreparePrefix {
        row: GameRow,
        steam_game: Option<SteamGame>,
        profile: Option<PrefixProfile>,
        missing: Vec<String>,
    },
    DeleteTrainer {
        game: GameRow,
        trainer_dir: PathBuf,
        label: String,
    },
    DeleteAll {
        game: GameRow,
        downloads: Vec<DownloadedTrainer>,
    },
}

pub struct ConfirmDialog {
    pub title: String,
    pub body: String,
    pub confirm_label: String,
    pub pending: PendingConfirm,
}

pub struct AddGameDialogState {
    pub store: LibraryStore,
    pub installed_protons: Vec<(String, String)>,
    pub exe: String,
    pub name: String,
    pub running_exe: String,
    pub show_advanced: bool,
    pub profile_index: usize,
    pub profile_label: String,
    pub owned_mode: bool,
    pub prefix_root: String,
    pub proton_dir: String,
    pub proton_index: usize,
    pub error: Option<String>,
    pub profile_open: bool,
    pub proton_open: bool,
}

impl AddGameDialogState {
    pub fn new(store: LibraryStore, installed_protons: Vec<(String, String)>) -> Self {
        Self {
            store,
            installed_protons,
            exe: String::new(),
            name: String::new(),
            running_exe: String::new(),
            show_advanced: false,
            profile_index: 0,
            profile_label: String::new(),
            owned_mode: true,
            prefix_root: String::new(),
            proton_dir: String::new(),
            proton_index: 0,
            error: None,
            profile_open: false,
            proton_open: false,
        }
    }

    pub fn set_proton_text(&mut self, path: &str) {
        self.proton_dir = path.to_string();
        let canonical = proc::canonical(path).unwrap_or_else(|| {
            let mut trimmed = path.trim_end_matches('/').to_string();
            if trimmed.is_empty() {
                trimmed = "/".to_string();
            }
            trimmed
        });
        let mut match_idx = 0usize;
        for (i, (_, installed_path)) in self.installed_protons.iter().enumerate() {
            if *installed_path == canonical {
                match_idx = i + 1;
                break;
            }
        }
        self.proton_index = match_idx;
    }

    pub fn profile_display(&self) -> String {
        if self.profile_index == 0 {
            t("add_game.profile.new")
        } else if let Some(profile) = self.store.profiles.get(self.profile_index - 1) {
            format!("{} — {}", profile.label, profile.prefix_root)
        } else {
            t("add_game.profile.new")
        }
    }
}

fn field_from_input(input: InputField) -> Option<AddField> {
    match input {
        InputField::AddExe => Some(AddField::Exe),
        InputField::AddName => Some(AddField::Name),
        InputField::AddRunningExe => Some(AddField::RunningExe),
        InputField::AddProfileLabel => Some(AddField::ProfileLabel),
        InputField::AddPrefixRoot => Some(AddField::PrefixRoot),
        InputField::AddProtonDir => Some(AddField::ProtonDir),
        InputField::Search => None,
    }
}

impl Workbench {
    pub fn open_add_game(&mut self, cx: &mut Context<Self>) {
        if self.busy {
            return;
        }
        let store = match library::load() {
            Ok(store) => store,
            Err(e) => {
                self.set_status(e.to_string(), true);
                cx.notify();
                return;
            }
        };
        let installed = prefix::discover_installed_protons();
        self.active_input = None;
        self.add_game = Some(AddGameDialogState::new(store, installed));
        cx.notify();
    }

    pub fn close_add_game(&mut self, cx: &mut Context<Self>) {
        self.add_game = None;
        self.active_input = None;
        cx.notify();
    }

    fn fail_add_game(&mut self, message: String, cx: &mut Context<Self>) {
        if let Some(dialog) = self.add_game.as_mut() {
            dialog.error = Some(message);
        }
        cx.notify();
    }

    fn add_field_mut(&mut self) -> Option<&mut String> {
        let field = field_from_input(self.active_input?)?;
        let dialog = self.add_game.as_mut()?;
        Some(match field {
            AddField::Exe => &mut dialog.exe,
            AddField::Name => &mut dialog.name,
            AddField::RunningExe => &mut dialog.running_exe,
            AddField::ProfileLabel => &mut dialog.profile_label,
            AddField::PrefixRoot => &mut dialog.prefix_root,
            AddField::ProtonDir => &mut dialog.proton_dir,
        })
    }

    pub fn add_game_type(&mut self, text: &str, cx: &mut Context<Self>) {
        let clean: String = text
            .chars()
            .filter(|c| !c.is_control())
            .collect();
        if clean.is_empty() {
            return;
        }
        if let Some(field) = self.add_field_mut() {
            field.push_str(&clean);
            cx.notify();
        }
    }

    pub fn add_game_backspace(&mut self, cx: &mut Context<Self>) {
        if let Some(field) = self.add_field_mut() {
            if field.pop().is_some() {
                cx.notify();
            }
        }
    }

    pub fn add_game_paste(&mut self, cx: &mut Context<Self>) {
        let Some(text) = cx.read_from_clipboard().and_then(|item| item.text()) else {
            return;
        };
        let clean: String = text.chars().filter(|c| *c != '\n' && *c != '\r').collect();
        if let Some(field) = self.add_field_mut() {
            field.push_str(&clean);
            cx.notify();
        }
    }

    pub fn add_browse_exe(&mut self, cx: &mut Context<Self>) {
        if self.add_game.is_none() {
            return;
        }
        let title = t("add_game.picker.game_exe");
        let rx = cx.prompt_for_paths(PathPromptOptions {
            files: true,
            directories: false,
            multiple: false,
            prompt: Some(title.into()),
        });
        cx.spawn(async move |this, cx| {
            let path = match rx.await {
                Ok(Ok(Some(paths))) => paths.into_iter().next(),
                _ => None,
            };
            let Some(path) = path else { return };
            let text = path.to_string_lossy().into_owned();
            this.update(cx, |this, cx| {
                if let Some(dialog) = this.add_game.as_mut() {
                    dialog.exe = text.clone();
                    if dialog.name.trim().is_empty() {
                        dialog.name = validation::suggest_game_name(&text);
                    }
                    if dialog.profile_label.trim().is_empty() && !dialog.name.trim().is_empty() {
                        dialog.profile_label = dialog.name.trim().to_string();
                    }
                    dialog.error = None;
                }
                cx.notify();
            })
            .ok();
        })
        .detach();
    }

    pub fn add_browse_running_exe(&mut self, cx: &mut Context<Self>) {
        if self.add_game.is_none() {
            return;
        }
        let title = t("add_game.picker.running_exe");
        let rx = cx.prompt_for_paths(PathPromptOptions {
            files: true,
            directories: false,
            multiple: false,
            prompt: Some(title.into()),
        });
        cx.spawn(async move |this, cx| {
            let path = match rx.await {
                Ok(Ok(Some(paths))) => paths.into_iter().next(),
                _ => None,
            };
            let Some(path) = path else { return };
            let text = path.to_string_lossy().into_owned();
            this.update(cx, |this, cx| {
                if let Some(dialog) = this.add_game.as_mut() {
                    dialog.running_exe = text;
                    dialog.error = None;
                }
                cx.notify();
            })
            .ok();
        })
        .detach();
    }

    pub fn add_browse_prefix(&mut self, cx: &mut Context<Self>) {
        if self.add_game.is_none() {
            return;
        }
        let title = t("add_game.picker.prefix");
        let rx = cx.prompt_for_paths(PathPromptOptions {
            files: false,
            directories: true,
            multiple: false,
            prompt: Some(title.into()),
        });
        cx.spawn(async move |this, cx| {
            let path = match rx.await {
                Ok(Ok(Some(paths))) => paths.into_iter().next(),
                _ => None,
            };
            let Some(path) = path else { return };
            let text = path.to_string_lossy().into_owned();
            this.update(cx, |this, cx| {
                let Some(dialog) = this.add_game.as_mut() else {
                    return;
                };
                match validation::try_normalize_existing_prefix(&text) {
                    Ok(canonical) => {
                        dialog.prefix_root = canonical.clone();
                        if dialog.proton_dir.trim().is_empty() {
                            let parent = Path::new(&canonical)
                                .parent()
                                .map(|p| p.to_string_lossy().into_owned())
                                .unwrap_or_default();
                            let detected = prefix::proton_dir_from_config_info(&canonical)
                                .or_else(|| prefix::proton_dir_from_config_info(&parent));
                            if let Some(detected) = detected {
                                dialog.set_proton_text(&detected);
                            }
                        }
                    }
                    Err(_) => {
                        dialog.prefix_root = text;
                    }
                }
                dialog.error = None;
                cx.notify();
            })
            .ok();
        })
        .detach();
    }

    pub fn add_browse_proton(&mut self, cx: &mut Context<Self>) {
        if self.add_game.is_none() {
            return;
        }
        let title = t("add_game.picker.proton");
        let rx = cx.prompt_for_paths(PathPromptOptions {
            files: false,
            directories: true,
            multiple: false,
            prompt: Some(title.into()),
        });
        cx.spawn(async move |this, cx| {
            let path = match rx.await {
                Ok(Ok(Some(paths))) => paths.into_iter().next(),
                _ => None,
            };
            let Some(path) = path else { return };
            let text = path.to_string_lossy().into_owned();
            this.update(cx, |this, cx| {
                if let Some(dialog) = this.add_game.as_mut() {
                    dialog.set_proton_text(&text);
                    dialog.error = None;
                }
                cx.notify();
            })
            .ok();
        })
        .detach();
    }

    pub fn save_add_game(&mut self, cx: &mut Context<Self>) {
        let Some(dialog) = self.add_game.as_ref() else {
            return;
        };
        let exe_raw = dialog.exe.clone();
        let name = dialog.name.trim().to_string();
        let running_raw = dialog.running_exe.trim().to_string();
        let profile_index = dialog.profile_index;
        let profile_label_raw = dialog.profile_label.trim().to_string();
        let proton_raw = dialog.proton_dir.trim().to_string();
        let owned = dialog.owned_mode;
        let prefix_root_raw = dialog.prefix_root.trim().to_string();
        let mut store = dialog.store.clone();
        if let Some(dialog) = self.add_game.as_mut() {
            dialog.error = None;
        }

        let exe = match validation::try_absolute_exe(&exe_raw) {
            Ok(path) => path,
            Err(e) => {
                let err = t(e.message_key());
                let message = f("add_game.err.game_exe", &[("error", &err)]);
                self.fail_add_game(message, cx);
                return;
            }
        };
        if name.is_empty() {
            self.fail_add_game(t("add_game.err.name_required"), cx);
            return;
        }
        let running = if running_raw.is_empty() {
            String::new()
        } else {
            match validation::try_absolute_exe(&running_raw) {
                Ok(path) => path,
                Err(e) => {
                    let err = t(e.message_key());
                    let message = f("add_game.err.running_exe", &[("error", &err)]);
                    self.fail_add_game(message, cx);
                    return;
                }
            }
        };

        let profile_id: String;
        if profile_index > 0 {
            let Some(profile) = store.profiles.get(profile_index - 1).cloned() else {
                self.fail_add_game(t("status.no_profile"), cx);
                return;
            };
            profile_id = profile.id;
        } else {
            let label = if profile_label_raw.is_empty() {
                name.clone()
            } else {
                profile_label_raw
            };
            let mut proton = proton_raw;
            if proton.is_empty()
                || !Path::new(&proton).is_absolute()
                || !Path::new(&proton).is_dir()
                || !Path::new(&proton).join("proton").is_file()
            {
                self.fail_add_game(t("status.choose_proton_dir"), cx);
                return;
            }
            proton = proc::canonical(&proton).unwrap_or_else(|| {
                let mut full = proc::full_path(&proton);
                while full.len() > 1 && full.ends_with('/') {
                    full.pop();
                }
                full
            });
            let id = new_guid();
            let prefix = if owned {
                library::owned_prefix_root(&id).to_string_lossy().into_owned()
            } else {
                match validation::try_normalize_existing_prefix(&prefix_root_raw) {
                    Ok(path) => path,
                    Err(e) => {
                        self.fail_add_game(t(e.message_key()), cx);
                        return;
                    }
                }
            };
            let identity = library::canonical_prefix_identity(&prefix);
            let same_idx = identity.as_ref().and_then(|ident| {
                store.profiles.iter().position(|p| {
                    library::canonical_prefix_identity(&p.prefix_root).as_deref()
                        == Some(ident.as_str())
                })
            });
            let profile = if let Some(idx) = same_idx {
                let existing = store.profiles[idx].clone();
                let same_proton = if existing.proton_dir.trim().is_empty() {
                    String::new()
                } else {
                    proc::canonical(&existing.proton_dir).unwrap_or_else(|| {
                        let mut full = proc::full_path(&existing.proton_dir);
                        while full.len() > 1 && full.ends_with('/') {
                            full.pop();
                        }
                        full
                    })
                };
                if same_proton == proton {
                    existing
                } else if same_proton.is_empty() {
                    let updated = PrefixProfile {
                        proton_dir: proton.clone(),
                        ..existing.clone()
                    };
                    store.profiles[idx] = updated.clone();
                    updated
                } else {
                    let message = f(
                        "add_game.err.proton_conflict",
                        &[("proton", &existing.proton_dir)],
                    );
                    self.fail_add_game(message, cx);
                    return;
                }
            } else {
                let created = PrefixProfile {
                    id,
                    label,
                    prefix_root: prefix,
                    proton_dir: proton,
                    owned,
                };
                store.profiles.push(created.clone());
                created
            };
            profile_id = profile.id;
        }

        store.local_games.push(LocalGame {
            id: new_guid(),
            name,
            game_exe: exe,
            running_exe: running,
            profile_id,
        });
        self.add_game = None;
        self.active_input = None;
        match library::save(&store) {
            Ok(()) => {
                self.refresh_library_async(cx);
            }
            Err(e) => {
                self.set_status(e.to_string(), true);
                cx.notify();
            }
        }
    }
}
