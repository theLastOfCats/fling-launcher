//! NativeAOT-friendly localization service backed by embedded JSON dictionaries under `locales/*.json`.
//!
//! Mirrors `FlingLauncher.Core/Services/Localization.cs`. The C# build embeds `locales/*.json` as
//! `FlingLauncher.Locales.<code>.json` resources; here the same files are compiled in with
//! `include_str!`. Shared format with the Decky Loader plugin and translation platforms
//! (Weblate / Crowdin).

use crate::library;
use std::collections::BTreeMap;
use std::fmt::Display;
use std::fs;
use std::path::PathBuf;
use std::sync::{LazyLock, Mutex};

const EMBEDDED: &[(&str, &str)] = &[
    ("en", include_str!("../../../locales/en.json")),
    ("ru", include_str!("../../../locales/ru.json")),
];

fn native_name(code: &str) -> Option<&'static str> {
    match code.to_ascii_lowercase().as_str() {
        "en" => Some("English"),
        "ru" => Some("Русский"),
        "de" => Some("Deutsch"),
        "es" => Some("Español"),
        "fr" => Some("Français"),
        "it" => Some("Italiano"),
        "ja" => Some("日本語"),
        "ko" => Some("한국어"),
        "pl" => Some("Polski"),
        "pt-br" => Some("Português (Brasil)"),
        "uk" => Some("Українська"),
        "zh-cn" => Some("简体中文"),
        "zh-tw" => Some("繁體中文"),
        _ => None,
    }
}

/// A supported language choice.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct LanguageOption {
    pub code: String,
    pub native_name: String,
    pub short_badge: String,
}

type Catalog = BTreeMap<String, String>;

/// Localization state: loaded catalogs, supported language list, active language.
#[derive(Debug, Clone)]
pub struct Localization {
    catalogs: BTreeMap<String, Catalog>,
    supported: Vec<LanguageOption>,
    language: String,
    config_dir: PathBuf,
}

static CURRENT: LazyLock<Mutex<Localization>> =
    LazyLock::new(|| Mutex::new(Localization::new()));

impl Localization {
    /// The process-wide localization service.
    pub fn current() -> std::sync::MutexGuard<'static, Localization> {
        CURRENT.lock().unwrap_or_else(|e| e.into_inner())
    }

    /// Path of the persisted language preference under the launcher config directory.
    pub fn file_path() -> PathBuf {
        library::config_dir().join("language")
    }

    /// Builds the service, loading the embedded catalogs and resolving the initial language
    /// from the preference file under the current config directory (or the system UI locale).
    pub fn new() -> Self {
        Localization::with_config_dir(library::config_dir())
    }

    /// Builds the service with an explicit config directory for its preference file.
    pub fn with_config_dir(config_dir: PathBuf) -> Self {
        let catalogs = load_embedded_catalogs();
        let mut codes: Vec<String> = catalogs.keys().cloned().collect();
        codes.sort_by(|a, b| {
            let ka = if a == "en" { "" } else { a.as_str() };
            let kb = if b == "en" { "" } else { b.as_str() };
            ka.to_lowercase().cmp(&kb.to_lowercase())
        });
        let supported = codes
            .into_iter()
            .map(|code| {
                let native = native_name(&code)
                    .map(str::to_string)
                    .unwrap_or_else(|| code.to_uppercase());
                let badge = code
                    .split('-')
                    .next()
                    .unwrap_or("")
                    .to_uppercase();
                LanguageOption {
                    code,
                    native_name: native,
                    short_badge: badge,
                }
            })
            .collect();
        let mut loc = Localization {
            catalogs,
            supported,
            language: "en".to_string(),
            config_dir,
        };
        loc.language = loc.resolve_initial_language();
        loc
    }

    /// All supported language choices, English first, remaining codes sorted case-insensitively.
    pub fn supported_languages(&self) -> &[LanguageOption] {
        &self.supported
    }

    /// The active language code.
    pub fn language(&self) -> &str {
        &self.language
    }

    /// Short uppercase badge (e.g. "EN", "RU") for the active language.
    pub fn short_badge(&self) -> String {
        self.supported
            .iter()
            .find(|l| l.code == self.language)
            .map(|l| l.short_badge.clone())
            .unwrap_or_else(|| self.language.to_uppercase())
    }

    /// The next language in the supported cycle.
    pub fn next_language(&self) -> LanguageOption {
        if self.supported.len() <= 1 {
            return self
                .supported
                .first()
                .cloned()
                .unwrap_or_else(|| LanguageOption {
                    code: "en".into(),
                    native_name: "English".into(),
                    short_badge: "EN".into(),
                });
        }
        let idx = self
            .supported
            .iter()
            .position(|l| l.code == self.language)
            .map(|i| (i + 1) % self.supported.len())
            .unwrap_or(0);
        self.supported[idx].clone()
    }

    /// The loaded catalogs keyed by normalized language code (for tests/diagnostics).
    pub fn catalogs(&self) -> &BTreeMap<String, Catalog> {
        &self.catalogs
    }

    fn preference_path(&self) -> PathBuf {
        self.config_dir.join("language")
    }

    /// Looks up a key in the active language, falling back to English, then to the key itself.
    pub fn get<'a>(&'a self, key: &'a str) -> &'a str {
        if let Some(active) = self.catalogs.get(&self.language) {
            if let Some(text) = active.get(key) {
                return text;
            }
        }
        if let Some(fallback) = self.catalogs.get("en") {
            if let Some(text) = fallback.get(key) {
                return text;
            }
        }
        key
    }

    /// Looks up a template and replaces `{name}` placeholders with the argument values.
    pub fn format(&self, key: &str, args: &[(&str, &dyn Display)]) -> String {
        let mut template = self.get(key).to_string();
        for (name, value) in args {
            template = template.replace(&format!("{{{name}}}"), &value.to_string());
        }
        template
    }

    /// Whether a non-blank code resolves to an available catalog.
    pub fn is_supported(&self, code: &str) -> bool {
        !code.trim().is_empty() && self.catalogs.contains_key(&normalize_code(code))
    }

    /// Switches the active language, persisting the preference when `save` is true.
    pub fn set_language(&mut self, code: &str, save: bool) {
        let mut normalized = normalize_code(code);
        if !self.catalogs.contains_key(&normalized) {
            let two_letter = normalized.split('-').next().unwrap_or("");
            normalized = if self.catalogs.contains_key(two_letter) {
                two_letter.to_string()
            } else {
                "en".to_string()
            };
        }

        if save {
            self.save_preference(&normalized);
        }

        if self.language == normalized {
            return;
        }
        self.language = normalized;
    }

    /// Advances to the next supported language.
    pub fn cycle_language(&mut self, save: bool) {
        let next = self.next_language().code;
        self.set_language(&next, save);
    }

    /// Re-reads the language preference file without writing it back.
    pub fn reload_preference(&mut self) {
        let resolved = self.resolve_initial_language();
        self.set_language(&resolved, false);
    }

    fn resolve_initial_language(&self) -> String {
        if let Some(saved) = self.load_preference() {
            if self.catalogs.contains_key(&saved) {
                return saved;
            }
        }

        let ui = system_ui_locale();
        let full = normalize_code(&ui);
        if self.catalogs.contains_key(&full) {
            return full;
        }
        let short_code = normalize_code(ui.split('-').next().unwrap_or(""));
        if self.catalogs.contains_key(&short_code) {
            return short_code;
        }
        "en".to_string()
    }

    fn load_preference(&self) -> Option<String> {
        let path = self.preference_path();
        if !path.is_file() {
            return None;
        }
        let text = fs::read_to_string(&path).ok()?;
        let value = normalize_code(&text);
        if value.is_empty() {
            None
        } else {
            Some(value)
        }
    }

    fn save_preference(&self, code: &str) {
        // Preference persistence is best-effort; the session language still applies.
        let path = self.preference_path();
        if fs::create_dir_all(&self.config_dir).is_ok() {
            let _ = fs::write(path, code);
        }
    }
}

impl Default for Localization {
    fn default() -> Self {
        Localization::new()
    }
}

fn normalize_code(raw: &str) -> String {
    raw.trim().replace('_', "-").to_lowercase()
}

/// System UI locale from the POSIX environment (mirrors `CultureInfo.CurrentUICulture`).
fn system_ui_locale() -> String {
    let candidates = ["LC_ALL", "LC_MESSAGES", "LANG"];
    for var in candidates {
        if let Ok(value) = std::env::var(var) {
            if !value.trim().is_empty() {
                return clean_locale(&value);
            }
        }
    }
    if let Ok(list) = std::env::var("LANGUAGE") {
        if let Some(first) = list.split(':').find(|s| !s.trim().is_empty()) {
            return clean_locale(first);
        }
    }
    String::new()
}

fn clean_locale(raw: &str) -> String {
    let no_modifier = raw.split('@').next().unwrap_or(raw);
    let no_encoding = no_modifier.split('.').next().unwrap_or(no_modifier);
    normalize_code(no_encoding)
}

fn load_embedded_catalogs() -> BTreeMap<String, Catalog> {
    let mut result = BTreeMap::new();
    for (code, json) in EMBEDDED {
        let normalized = normalize_code(code);
        if let Ok(dict) = serde_json::from_str::<Catalog>(json) {
            result.insert(normalized, dict);
        }
    }
    result
}

/// Looks up a key in the process-wide localization service.
pub fn t(key: &str) -> String {
    Localization::current().get(key).to_string()
}

/// Formats a template from the process-wide localization service.
pub fn f(key: &str, args: &[(&str, &dyn Display)]) -> String {
    Localization::current().format(key, args)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::path::Path;
    use std::sync::atomic::{AtomicU64, Ordering};

    static COUNTER: AtomicU64 = AtomicU64::new(0);

    struct TempDir(PathBuf);

    impl TempDir {
        fn new(tag: &str) -> Self {
            let n = COUNTER.fetch_add(1, Ordering::Relaxed);
            let dir = std::env::temp_dir().join(format!(
                "fling-core-loc-{tag}-{}-{n}",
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

    fn placeholders(text: &str) -> Vec<String> {
        let bytes = text.as_bytes();
        let mut out = Vec::new();
        let mut i = 0;
        while i < bytes.len() {
            if bytes[i] == b'{' {
                let start = i;
                let mut j = i + 1;
                while j < bytes.len()
                    && (bytes[j].is_ascii_alphanumeric() || bytes[j] == b'_')
                {
                    j += 1;
                }
                if j > i + 1 && j < bytes.len() && bytes[j] == b'}' {
                    out.push(text[start..=j].to_string());
                    i = j + 1;
                    continue;
                }
            }
            i += 1;
        }
        out.sort();
        out
    }

    #[test]
    fn all_embedded_locales_match_english_keys_and_placeholders() {
        let dir = TempDir::new("keys");
        let loc = Localization::with_config_dir(dir.path().to_path_buf());
        let catalogs = loc.catalogs();
        assert!(catalogs.contains_key("en"), "en catalog must be embedded");
        assert!(catalogs.contains_key("ru"), "ru catalog must be embedded");

        let en = &catalogs["en"];
        assert!(!en.is_empty());

        for (lang, dict) in catalogs {
            if lang == "en" {
                continue;
            }
            let mut missing: Vec<&String> =
                en.keys().filter(|k| !dict.contains_key(*k)).collect();
            missing.sort();
            assert!(missing.is_empty(), "Locale '{lang}' is missing keys: {missing:?}");

            let mut extra: Vec<&String> =
                dict.keys().filter(|k| !en.contains_key(*k)).collect();
            extra.sort();
            assert!(extra.is_empty(), "Locale '{lang}' has unknown keys: {extra:?}");

            for (key, en_value) in en {
                let translated = &dict[key];
                assert!(
                    !translated.trim().is_empty(),
                    "Locale '{lang}' has blank value for '{key}'"
                );
                assert_eq!(
                    placeholders(en_value),
                    placeholders(translated),
                    "Locale '{lang}' placeholder mismatch for '{key}'"
                );
            }
        }
    }

    #[test]
    fn format_replaces_placeholders_and_unknown_key_falls_back_cleanly() {
        let dir = TempDir::new("format");
        let mut loc = Localization::with_config_dir(dir.path().to_path_buf());
        loc.set_language("en", false);
        assert_eq!(
            loc.format("status.releases_for", &[("count", &3), ("game", &"Stray")]),
            "3 releases for Stray."
        );
        assert_eq!(loc.get("missing.key.example"), "missing.key.example");

        loc.set_language("ru", false);
        assert_eq!(
            loc.format("status.releases_for", &[("count", &3), ("game", &"Stray")]),
            "Найдено релизов для Stray: 3."
        );
        loc.set_language("en", false);
    }

    #[test]
    fn language_preference_persists_under_config_dir() {
        let dir = TempDir::new("pref");
        let mut loc = Localization::with_config_dir(dir.path().to_path_buf());
        loc.set_language("en", false);

        loc.set_language("ru", true);
        let path = dir.path().join("language");
        assert!(path.is_file());
        assert_eq!(fs::read_to_string(&path).unwrap().trim(), "ru");

        loc.set_language("en", false);
        loc.reload_preference();
        assert_eq!(loc.language(), "ru");

        loc.set_language("en", true);
        assert_eq!(fs::read_to_string(&path).unwrap(), "en");
    }

    #[test]
    fn saved_preference_is_loaded_on_startup() {
        let dir = TempDir::new("startup");
        fs::write(dir.path().join("language"), "RU\n").unwrap();
        let loc = Localization::with_config_dir(dir.path().to_path_buf());
        assert_eq!(loc.language(), "ru");

        fs::write(dir.path().join("language"), "xx").unwrap();
        let loc = Localization::with_config_dir(dir.path().to_path_buf());
        // unknown saved code falls back to system locale or English, never "xx"
        assert_ne!(loc.language(), "xx");
    }

    #[test]
    fn language_normalization_and_supported_cycle() {
        let dir = TempDir::new("cycle");
        let mut loc = Localization::with_config_dir(dir.path().to_path_buf());
        let codes: Vec<&str> = loc
            .supported_languages()
            .iter()
            .map(|l| l.code.as_str())
            .collect();
        assert_eq!(codes, vec!["en", "ru"]);

        loc.set_language("en", false);
        assert_eq!(loc.short_badge(), "EN");
        assert_eq!(loc.next_language().code, "ru");
        loc.cycle_language(false);
        assert_eq!(loc.language(), "ru");
        assert_eq!(loc.short_badge(), "RU");
        assert_eq!(loc.next_language().code, "en");
        loc.cycle_language(false);
        assert_eq!(loc.language(), "en");

        loc.set_language("ru_RU", false);
        assert_eq!(loc.language(), "ru");
        loc.set_language("  RU  ", false);
        assert_eq!(loc.language(), "ru");
        loc.set_language("de", false);
        assert_eq!(loc.language(), "en");
        loc.set_language("ru-RU", false);
        assert_eq!(loc.language(), "ru");
        loc.set_language("ru-RU", false);
        assert_eq!(loc.language(), "ru");
    }

    #[test]
    fn is_supported_checks_normalized_catalog_keys() {
        let dir = TempDir::new("supported");
        let loc = Localization::with_config_dir(dir.path().to_path_buf());
        assert!(loc.is_supported("en"));
        assert!(loc.is_supported("RU"));
        // NormalizeCode turns "ru_RU" into "ru-ru", which is not itself a catalog key.
        assert!(!loc.is_supported("ru_RU"));
        assert!(!loc.is_supported(""));
        assert!(!loc.is_supported("   "));
        assert!(!loc.is_supported("de"));
    }

    #[test]
    fn native_names_and_badges_match_csharp() {
        let dir = TempDir::new("names");
        let loc = Localization::with_config_dir(dir.path().to_path_buf());
        let langs = loc.supported_languages();
        assert_eq!(langs[0].code, "en");
        assert_eq!(langs[0].native_name, "English");
        assert_eq!(langs[0].short_badge, "EN");
        assert_eq!(langs[1].code, "ru");
        assert_eq!(langs[1].native_name, "Русский");
        assert_eq!(langs[1].short_badge, "RU");
    }

    #[test]
    fn locale_tag_cleaning_strips_encoding_and_modifier() {
        assert_eq!(clean_locale("ru_RU.UTF-8"), "ru-ru");
        assert_eq!(clean_locale("ru_RU.UTF-8@euro"), "ru-ru");
        assert_eq!(normalize_code("  PT_br "), "pt-br");
    }
}
