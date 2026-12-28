//! Parses the FLiNG file-list endpoint and downloads/validates standalone trainer ZIPs
//! (port of `FlingLauncher.Core/Services/TrainerDownload.cs`).
//!
//! Caps: HTML 4 MiB (`catalog::MAX_HTML_BYTES`), file-list 256 KiB, payload 64 MiB,
//! timeout 30 s, at most 5 redirects.

use std::fs::{self, File};
use std::io::{Read, Write};
use std::path::{Component, Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use zip::ZipArchive;

/// The only accepted origin host.
pub const HOST: &str = "flingtrainer.com";
/// Cap on the file-list response body.
pub const MAX_FILE_LIST_BYTES: u64 = 256 * 1024;
/// Cap on the downloaded archive / extracted executable payload.
pub const MAX_PAYLOAD_BYTES: u64 = 64 * 1024 * 1024;
/// Maximum number of ZIP entries.
pub const MAX_ZIP_ENTRIES: usize = 128;
/// Maximum number of redirects followed.
pub const MAX_REDIRECTS: usize = 5;
/// HTTP timeout (connect and whole request).
pub const HTTP_TIMEOUT: Duration = Duration::from_secs(30);
/// User-Agent sent on every request.
pub const USER_AGENT: &str = "FlingLauncher/0.1 (Linux; personal offline trainer organizer)";

/// Download / validation error. Mirrors `TrainerDownload.DownloadException`.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Error {
    Download {
        message: String,
        /// FLiNG page to open for a manual download, or `None` for pure transport errors.
        page_url: Option<String>,
    },
}

impl Error {
    pub fn download(message: impl Into<String>) -> Self {
        Error::Download {
            message: message.into(),
            page_url: None,
        }
    }

    pub fn with_page(message: impl Into<String>, page_url: Option<String>) -> Self {
        Error::Download {
            message: message.into(),
            page_url,
        }
    }

    pub fn message(&self) -> &str {
        match self {
            Error::Download { message, .. } => message,
        }
    }

    pub fn page_url(&self) -> Option<&str> {
        match self {
            Error::Download { page_url, .. } => page_url.as_deref(),
        }
    }
}

impl std::fmt::Display for Error {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str(self.message())
    }
}

impl std::error::Error for Error {}

impl From<Error> for String {
    fn from(value: Error) -> Self {
        value.message().to_string()
    }
}

/// One downloadable standalone ZIP from the file-list endpoint.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Release {
    pub label: String,
    pub page_url: String,
    pub download_url: String,
}

/// Persisted release record (`release.json`) beside `trainer.exe`.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct ReleaseRecord {
    pub label: String,
    pub page_url: String,
    pub download_url: String,
    pub game_key: String,
    pub sha256: String,
}

/// A completed cached download: directory, persisted record and its `Release` view.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct DownloadedTrainer {
    pub dir: PathBuf,
    pub record: ReleaseRecord,
    pub release: Release,
}

// ---- HTTP transport ----

/// One HTTP response as seen by the strict redirect/cap logic.
pub struct TransportResponse {
    pub status: u16,
    pub location: Option<String>,
    pub content_length: Option<u64>,
    pub body: Box<dyn Read>,
}

/// Minimal synchronous HTTP GET transport. Implemented by [`Client`] over `ureq`, and by
/// in-memory stubs in tests.
pub trait Transport {
    fn get(&self, url: &str) -> Result<TransportResponse, String>;
}

/// A strict HTTP client: no auto redirects (explicit policy), 30 s timeout, no automatic
/// decompression.
pub struct Client {
    agent: ureq::Agent,
}

impl Client {
    pub fn new() -> Self {
        let agent = ureq::AgentBuilder::new()
            .redirects(0)
            .timeout_connect(HTTP_TIMEOUT)
            .timeout_read(HTTP_TIMEOUT)
            .timeout_write(HTTP_TIMEOUT)
            .timeout(HTTP_TIMEOUT)
            .user_agent(USER_AGENT)
            .build();
        Client { agent }
    }
}

impl Default for Client {
    fn default() -> Self {
        Self::new()
    }
}

/// Creates a strict client (mirrors `TrainerDownload.CreateClient`).
pub fn create_client() -> Client {
    Client::new()
}

fn ureq_to_transport(resp: ureq::Response) -> TransportResponse {
    let status = resp.status();
    let location = resp.header("Location").map(|value| value.to_string());
    let content_length = resp
        .header("Content-Length")
        .and_then(|value| value.trim().parse::<u64>().ok());
    let body: Box<dyn Read> = Box::new(resp.into_reader());
    TransportResponse {
        status,
        location,
        content_length,
        body,
    }
}

impl Transport for Client {
    fn get(&self, url: &str) -> Result<TransportResponse, String> {
        let result = self
            .agent
            .get(url)
            .set("Accept-Encoding", "identity")
            .call();
        match result {
            Ok(resp) => Ok(ureq_to_transport(resp)),
            Err(ureq::Error::Status(_, resp)) => Ok(ureq_to_transport(resp)),
            Err(ureq::Error::Transport(transport)) => Err(transport.to_string()),
        }
    }
}

// ---- URL parsing / gates ----

#[derive(Debug, Clone)]
struct ParsedUrl {
    scheme: String,
    userinfo: Option<String>,
    host: String,
    port: Option<u16>,
    path: String,
    query: Option<String>,
    fragment: Option<String>,
}

fn default_port(scheme: &str) -> Option<u16> {
    match scheme {
        "https" => Some(443),
        "http" => Some(80),
        _ => None,
    }
}

fn normalize_path(path: &str) -> String {
    let segments: Vec<&str> = path.split('/').collect();
    let mut out: Vec<&str> = Vec::new();
    for (i, segment) in segments.iter().enumerate() {
        match *segment {
            "." => {
                if i + 1 == segments.len() {
                    out.push("");
                }
            }
            ".." => {
                if let Some(pos) = out.iter().rposition(|s| !s.is_empty()) {
                    out.truncate(pos);
                }
            }
            other => out.push(other),
        }
    }
    let joined = out.join("/");
    if joined.starts_with('/') {
        joined
    } else {
        format!("/{joined}")
    }
}

fn parse_absolute_url(input: &str) -> Option<ParsedUrl> {
    let s = input.trim();
    let colon = s.find(':')?;
    let scheme_raw = &s[..colon];
    if scheme_raw.is_empty() {
        return None;
    }
    let mut scheme_chars = scheme_raw.chars();
    let first = scheme_chars.next()?;
    if !first.is_ascii_alphabetic() {
        return None;
    }
    if !scheme_chars.all(|c| c.is_ascii_alphanumeric() || matches!(c, '+' | '-' | '.')) {
        return None;
    }
    let rest = s.get(colon + 1..)?;
    let authority_and_rest = rest.strip_prefix("//")?;
    let authority_end = authority_and_rest
        .find(['/', '?', '#'])
        .unwrap_or(authority_and_rest.len());
    let authority = &authority_and_rest[..authority_end];
    if authority.is_empty() {
        return None;
    }
    let (userinfo, hostport) = match authority.rfind('@') {
        Some(at) => (Some(authority[..at].to_string()), &authority[at + 1..]),
        None => (None, authority),
    };
    if hostport.is_empty() {
        return None;
    }
    let (host_raw, port) = if let Some(bracket_rest) = hostport.strip_prefix('[') {
        let close = bracket_rest.find(']')?;
        let host = format!("[{}]", &bracket_rest[..close]);
        let tail = &bracket_rest[close + 1..];
        let port = if tail.is_empty() {
            None
        } else {
            let digits = tail.strip_prefix(':')?;
            if digits.is_empty() || !digits.bytes().all(|b| b.is_ascii_digit()) {
                return None;
            }
            Some(digits.parse::<u16>().ok()?)
        };
        (host, port)
    } else if let Some(pos) = hostport.rfind(':') {
        if hostport[..pos].contains(':') {
            return None;
        }
        let digits = &hostport[pos + 1..];
        if digits.is_empty() || !digits.bytes().all(|b| b.is_ascii_digit()) {
            return None;
        }
        (
            hostport[..pos].to_string(),
            Some(digits.parse::<u16>().ok()?),
        )
    } else {
        (hostport.to_string(), None)
    };
    if host_raw.is_empty() {
        return None;
    }
    if host_raw
        .chars()
        .any(|c| c.is_whitespace() || c.is_control() || matches!(c, '/' | '\\' | '?' | '#' | '%'))
    {
        return None;
    }
    let tail = &authority_and_rest[authority_end..];
    let (before_fragment, fragment) = match tail.find('#') {
        Some(hash) => (
            &tail[..hash],
            Some(tail[hash + 1..].to_string()),
        ),
        None => (tail, None),
    };
    let (path_raw, query) = match before_fragment.find('?') {
        Some(qmark) => (
            &before_fragment[..qmark],
            Some(before_fragment[qmark + 1..].to_string()),
        ),
        None => (before_fragment, None),
    };
    if path_raw
        .chars()
        .any(|c| c.is_whitespace() || c.is_control())
    {
        return None;
    }
    let path = normalize_path(if path_raw.is_empty() { "/" } else { path_raw });
    Some(ParsedUrl {
        scheme: scheme_raw.to_ascii_lowercase(),
        userinfo,
        host: host_raw.to_ascii_lowercase(),
        port,
        path,
        query,
        fragment,
    })
}

impl ParsedUrl {
    fn authority(&self) -> String {
        let mut out = String::new();
        if let Some(userinfo) = &self.userinfo {
            if !userinfo.is_empty() {
                out.push_str(userinfo);
                out.push('@');
            }
        }
        out.push_str(&self.host);
        if let Some(port) = self.port {
            if Some(port) != default_port(&self.scheme) {
                out.push(':');
                out.push_str(&port.to_string());
            }
        }
        out
    }

    fn canonical_without_fragment(&self) -> String {
        let mut out = format!("{}://{}", self.scheme, self.authority());
        out.push_str(&self.path);
        if let Some(query) = &self.query {
            out.push('?');
            out.push_str(query);
        }
        out
    }

    fn canonical(&self) -> String {
        let mut out = self.canonical_without_fragment();
        if let Some(fragment) = &self.fragment {
            out.push('#');
            out.push_str(fragment);
        }
        out
    }
}

/// Canonicalizes an absolute URL the way the C# `new Uri(rawUrl)` did
/// (scheme/host lowercase, default port dropped, dot-segments removed).
pub fn normalize_absolute_url(input: &str) -> Option<String> {
    parse_absolute_url(input).map(|parsed| parsed.canonical())
}

fn has_scheme(value: &str) -> bool {
    let Some(colon) = value.find(':') else {
        return false;
    };
    let prefix = &value[..colon];
    if prefix.is_empty() || prefix.contains(['/', '?', '#']) {
        return false;
    }
    let mut chars = prefix.chars();
    let Some(first) = chars.next() else {
        return false;
    };
    first.is_ascii_alphabetic()
        && chars.all(|c| c.is_ascii_alphanumeric() || matches!(c, '+' | '-' | '.'))
}

fn resolve_redirect(current: &str, location: &str) -> Result<String, Error> {
    let location = location.trim();
    if has_scheme(location) {
        return Ok(normalize_absolute_url(location).unwrap_or_else(|| location.to_string()));
    }
    let current_url = parse_absolute_url(current)
        .ok_or_else(|| Error::download(format!("Invalid redirect base URL: {current}")))?;
    let combined = if let Some(rest) = location.strip_prefix("//") {
        format!("{}://{}", current_url.scheme, rest)
    } else if location.starts_with('/') {
        format!(
            "{}://{}{}",
            current_url.scheme,
            current_url.authority(),
            location
        )
    } else if location.starts_with('?') {
        format!(
            "{}://{}{}{}",
            current_url.scheme,
            current_url.authority(),
            current_url.path,
            location
        )
    } else if location.starts_with('#') {
        format!("{}{}", current_url.canonical_without_fragment(), location)
    } else if location.is_empty() {
        current_url.canonical_without_fragment()
    } else {
        let base_path = match current_url.path.rfind('/') {
            Some(index) => &current_url.path[..=index],
            None => "/",
        };
        format!(
            "{}://{}{}{}",
            current_url.scheme,
            current_url.authority(),
            base_path,
            location
        )
    };
    parse_absolute_url(&combined)
        .map(|parsed| parsed.canonical())
        .ok_or_else(|| Error::download(format!("Invalid redirect URL: {location}")))
}

/// True iff `uri` is an exact https flingtrainer.com origin with no userinfo and default port.
pub fn is_same_fling_origin(uri: &str) -> bool {
    let Some(parsed) = parse_absolute_url(uri) else {
        return false;
    };
    if parsed.scheme != "https" || parsed.host != HOST {
        return false;
    }
    let port = parsed.port.or_else(|| default_port(&parsed.scheme));
    if port != Some(443) {
        return false;
    }
    !parsed.userinfo.as_deref().is_some_and(|u| !u.is_empty())
}

/// Parses `get_trainer_file_list` output: newline-separated absolute URLs despite the
/// JSON content type. Preserves publisher order; skips blanks and duplicates; no inference.
pub fn parse_file_list(body: &str) -> Vec<String> {
    let mut urls = Vec::new();
    let mut seen = std::collections::HashSet::new();
    for raw in body.split('\n') {
        let line = raw.trim_matches(|c| c == '\r' || c == ' ');
        if line.is_empty() {
            continue;
        }
        let Some(parsed) = parse_absolute_url(line) else {
            continue;
        };
        let canonical = parsed.canonical();
        if !seen.insert(canonical.clone()) {
            continue;
        }
        urls.push(canonical);
    }
    urls
}

/// Builds releases from a decoded file list, preserving publisher order. Accepts only
/// exact-origin, queryless `/wp-content/uploads/YYYY/MM/<file>.zip` with a safe nonempty
/// basename; ignores `.rar` and WeMod/Wand/Auto-Updating rows. First supported row is
/// `Latest listed`.
pub fn build_releases<I, S>(urls: I, page_url: &str) -> Vec<Release>
where
    I: IntoIterator<Item = S>,
    S: AsRef<str>,
{
    let mut releases = Vec::new();
    for url in urls {
        let url = url.as_ref();
        let Some(label) = try_accept_archive_url(url) else {
            continue;
        };
        let download_url = normalize_absolute_url(url).unwrap_or_else(|| url.to_string());
        releases.push(Release {
            label,
            page_url: normalize_absolute_url(page_url).unwrap_or_else(|| page_url.to_string()),
            download_url,
        });
    }
    releases
}

fn percent_decode(input: &str) -> String {
    fn hex_value(byte: u8) -> Option<u8> {
        match byte {
            b'0'..=b'9' => Some(byte - b'0'),
            b'a'..=b'f' => Some(byte - b'a' + 10),
            b'A'..=b'F' => Some(byte - b'A' + 10),
            _ => None,
        }
    }
    let bytes = input.as_bytes();
    let mut out = Vec::with_capacity(bytes.len());
    let mut i = 0;
    while i < bytes.len() {
        if bytes[i] == b'%' && i + 2 < bytes.len() {
            if let (Some(high), Some(low)) = (hex_value(bytes[i + 1]), hex_value(bytes[i + 2])) {
                out.push((high << 4) | low);
                i += 3;
                continue;
            }
        }
        out.push(bytes[i]);
        i += 1;
    }
    String::from_utf8_lossy(&out).into_owned()
}

/// Archive URL gate: exact https origin, no query/userinfo/port, path
/// `/wp-content/uploads/YYYY/MM/<basename>.zip`, safe nonempty basename.
/// Returns the release label (basename without `.zip`).
pub fn try_accept_archive_url(url: &str) -> Option<String> {
    let parsed = parse_absolute_url(url)?;
    if parsed.scheme != "https" || parsed.host != HOST {
        return None;
    }
    let port = parsed.port.or_else(|| default_port(&parsed.scheme));
    if port != Some(443) {
        return None;
    }
    if parsed.query.as_deref().is_some_and(|q| !q.is_empty()) {
        return None;
    }
    if parsed.userinfo.as_deref().is_some_and(|u| !u.is_empty()) {
        return None;
    }
    let segments: Vec<&str> = parsed
        .path
        .split('/')
        .filter(|segment| !segment.is_empty())
        .collect();
    if segments.len() != 5 {
        return None;
    }
    if segments[0] != "wp-content" || segments[1] != "uploads" {
        return None;
    }
    let year = segments[2];
    let month = segments[3];
    let file = segments[4];
    if year.len() != 4 || !year.bytes().all(|b| b.is_ascii_digit()) {
        return None;
    }
    if month.len() != 2 || !month.bytes().all(|b| b.is_ascii_digit()) {
        return None;
    }
    if file.len() < 4 || !file.is_char_boundary(file.len() - 4) {
        return None;
    }
    let extension = &file[file.len() - 4..];
    if !extension.eq_ignore_ascii_case(".zip") {
        return None;
    }
    let base0 = &file[..file.len() - 4];
    if base0.is_empty() {
        return None;
    }
    if base0.contains('/') || base0.contains('\\') || base0 == "." || base0 == ".." {
        return None;
    }
    if base0.contains('\0') {
        return None;
    }
    let decoded = percent_decode(base0);
    if decoded.is_empty() || decoded != base0 {
        return None;
    }
    let lower = base0.to_lowercase();
    if lower.contains("wemod") || lower.contains("wand") || lower.contains("auto-updating") {
        return None;
    }
    Some(decoded)
}

// ---- Paths and cache management ----

fn data_dir() -> PathBuf {
    if let Some(xdg) = std::env::var_os("XDG_DATA_HOME") {
        let is_blank = xdg.to_string_lossy().trim().is_empty();
        if !is_blank {
            return PathBuf::from(xdg).join("fling-launcher");
        }
    }
    if let Some(data_local) = dirs::data_local_dir() {
        if !data_local.as_os_str().is_empty() {
            return data_local.join("fling-launcher");
        }
    }
    let home = std::env::var_os("HOME")
        .map(PathBuf::from)
        .unwrap_or_default();
    home.join(".local").join("share").join("fling-launcher")
}

fn sha256_bytes(bytes: &[u8]) -> String {
    hex::encode(Sha256::digest(bytes))
}

fn sha256_file(path: &Path) -> std::io::Result<String> {
    let mut file = File::open(path)?;
    let mut hasher = Sha256::new();
    let mut buffer = [0u8; 65536];
    loop {
        let read = file.read(&mut buffer)?;
        if read == 0 {
            break;
        }
        hasher.update(&buffer[..read]);
    }
    Ok(hex::encode(hasher.finalize()))
}

fn normalize_lexical(path: &Path) -> PathBuf {
    let absolute = if path.is_absolute() {
        path.to_path_buf()
    } else {
        std::env::current_dir()
            .unwrap_or_else(|_| PathBuf::from("/"))
            .join(path)
    };
    let mut out = PathBuf::new();
    for component in absolute.components() {
        match component {
            Component::Prefix(prefix) => out.push(prefix.as_os_str()),
            Component::RootDir => out.push("/"),
            Component::CurDir => {}
            Component::ParentDir => {
                out.pop();
            }
            Component::Normal(name) => out.push(name),
        }
    }
    if out.as_os_str().is_empty() {
        out.push("/");
    }
    out
}

fn append_suffix(path: &Path, suffix: &str) -> PathBuf {
    let mut os = path.as_os_str().to_os_string();
    os.push(suffix);
    PathBuf::from(os)
}

/// Download directory:
/// `$XDG_DATA_HOME/fling-launcher/trainers/<gameKey>/<sha256(download_url)>/`.
pub fn trainer_dir(game_key: &str, download_url: &str) -> PathBuf {
    let url_hash = sha256_bytes(download_url.as_bytes());
    data_dir().join("trainers").join(game_key).join(url_hash)
}

/// The game's trainer cache root.
pub fn trainers_root(game_key: &str) -> PathBuf {
    data_dir().join("trainers").join(game_key)
}

/// Atomically removes one cached trainer directory for this game. Refuses paths outside
/// the game's trainer root and symlinked directories.
pub fn delete_downloaded(game_key: &str, trainer_dir: impl AsRef<Path>) -> Result<(), Error> {
    let root = normalize_lexical(&trainers_root(game_key));
    let target = normalize_lexical(trainer_dir.as_ref());
    if target.parent() != Some(root.as_path()) {
        return Err(Error::download(
            "Refusing to delete outside this game's trainer cache.",
        ));
    }
    if !target.is_dir() {
        return Err(Error::download("Trainer directory is already gone."));
    }
    let metadata = match fs::symlink_metadata(&target) {
        Ok(metadata) => metadata,
        Err(error) => return Err(Error::download(error.to_string())),
    };
    if metadata.file_type().is_symlink() {
        return Err(Error::download(
            "Refusing to delete a symlinked trainer directory.",
        ));
    }
    fs::remove_dir_all(&target).map_err(|error| Error::download(error.to_string()))?;
    Ok(())
}

/// Lists this game's cached trainers whose record, game binding, directory key and
/// executable hash all verify. Unreadable or incomplete records are skipped.
pub fn list_downloaded(game_key: &str) -> Vec<DownloadedTrainer> {
    let root = trainers_root(game_key);
    if !root.is_dir() {
        return Vec::new();
    }
    let entries = match fs::read_dir(&root) {
        Ok(entries) => entries,
        Err(_) => return Vec::new(),
    };
    let mut result = Vec::new();
    for entry in entries.flatten() {
        let dir = entry.path();
        if !dir.is_dir() {
            continue;
        }
        if let Ok((record, release)) = try_read_runnable(game_key, &dir) {
            result.push(DownloadedTrainer {
                dir,
                record,
                release,
            });
        }
    }
    result.sort_by(|a, b| {
        let a_label = a.record.label.to_lowercase();
        let b_label = b.record.label.to_lowercase();
        a_label
            .cmp(&b_label)
            .then_with(|| a.dir.as_os_str().cmp(b.dir.as_os_str()))
    });
    result
}

/// Rechecks a cached trainer for explicit launch: regular `trainer.exe`, matching SHA-256,
/// `release.json` game key and directory key derived from the download URL.
pub fn try_read_runnable(
    game_key: &str,
    trainer_dir: impl AsRef<Path>,
) -> Result<(ReleaseRecord, Release), Error> {
    let dir = trainer_dir.as_ref();
    let exe = dir.join("trainer.exe");
    let json = dir.join("release.json");
    if !exe.is_file() || !json.is_file() {
        return Err(Error::download(
            "Trainer files are missing; download the release again.",
        ));
    }
    // Regular file only: never launch through a symlink planted in the cache.
    let metadata = fs::symlink_metadata(&exe)
        .map_err(|error| Error::download(format!("Could not verify cached trainer: {error}")))?;
    if metadata.file_type().is_symlink() {
        return Err(Error::download(
            "trainer.exe is a symlink; refusing to run it.",
        ));
    }
    let text = fs::read_to_string(&json)
        .map_err(|error| Error::download(format!("Could not verify cached trainer: {error}")))?;
    let parsed: Option<ReleaseRecord> = serde_json::from_str(&text)
        .map_err(|error| Error::download(format!("Could not verify cached trainer: {error}")))?;
    let Some(record) = parsed else {
        return Err(Error::download(
            "Cached trainer record does not belong to this game.",
        ));
    };
    if record.game_key != game_key {
        return Err(Error::download(
            "Cached trainer record does not belong to this game.",
        ));
    }
    let Some(download_url) = normalize_absolute_url(&record.download_url) else {
        return Err(Error::download("Cached trainer record has invalid URLs."));
    };
    if try_accept_archive_url(&download_url).is_none() {
        return Err(Error::download("Cached trainer record has invalid URLs."));
    }
    let Some((page_url, _slug)) = crate::catalog::try_accept_trainer_url(&record.page_url) else {
        return Err(Error::download("Cached trainer record has invalid URLs."));
    };
    if normalize_lexical(dir)
        != normalize_lexical(&crate::download::trainer_dir(game_key, &download_url))
    {
        return Err(Error::download(
            "Cached trainer directory does not match its download URL.",
        ));
    }
    if record.sha256.encode_utf16().count() != 64 {
        return Err(Error::download(
            "Cached trainer record has no valid SHA-256.",
        ));
    }
    let hash = sha256_file(&exe)
        .map_err(|error| Error::download(format!("Could not verify cached trainer: {error}")))?;
    if hash != record.sha256 {
        return Err(Error::download(
            "trainer.exe does not match its stored SHA-256; refusing to run it.",
        ));
    }
    let release = Release {
        label: record.label.clone(),
        page_url,
        download_url,
    };
    Ok((record, release))
}

/// A completed download: regular `trainer.exe` + `release.json` with matching hashes.
pub fn is_cached_complete(trainer_dir: impl AsRef<Path>) -> bool {
    let trainer_dir = trainer_dir.as_ref();
    let exe = trainer_dir.join("trainer.exe");
    let json = trainer_dir.join("release.json");
    if !exe.is_file() || !json.is_file() {
        return false;
    }
    let Ok(metadata) = fs::symlink_metadata(&exe) else {
        return false;
    };
    if metadata.file_type().is_symlink() {
        return false;
    }
    let Ok(text) = fs::read_to_string(&json) else {
        return false;
    };
    let record: Option<ReleaseRecord> = match serde_json::from_str(&text) {
        Ok(record) => record,
        Err(_) => return false,
    };
    let Some(record) = record else {
        return false;
    };
    if record.sha256.encode_utf16().count() != 64 {
        return false;
    }
    let Ok(hash) = sha256_file(&exe) else {
        return false;
    };
    hash == record.sha256
}

// ---- Download + validate ----

fn format_n0(value: u64) -> String {
    let digits = value.to_string();
    let mut out = String::with_capacity(digits.len() + digits.len() / 3);
    for (i, ch) in digits.chars().enumerate() {
        if i > 0 && (digits.len() - i) % 3 == 0 {
            out.push(',');
        }
        out.push(ch);
    }
    out
}

fn status_name(status: u16) -> String {
    match status {
        400 => "BadRequest".to_string(),
        401 => "Unauthorized".to_string(),
        403 => "Forbidden".to_string(),
        404 => "NotFound".to_string(),
        405 => "MethodNotAllowed".to_string(),
        408 => "RequestTimeout".to_string(),
        410 => "Gone".to_string(),
        429 => "TooManyRequests".to_string(),
        500 => "InternalServerError".to_string(),
        502 => "BadGateway".to_string(),
        503 => "ServiceUnavailable".to_string(),
        504 => "GatewayTimeout".to_string(),
        other => other.to_string(),
    }
}

/// Streams `source` into `destination`, enforcing a byte cap. Never buffers unbounded input.
pub fn stream_bounded(
    source: &mut dyn Read,
    destination: &mut dyn Write,
    cap: u64,
) -> Result<(), Error> {
    let mut buffer = [0u8; 81920];
    let mut total: u64 = 0;
    loop {
        let read = source
            .read(&mut buffer)
            .map_err(|error| Error::download(error.to_string()))?;
        if read == 0 {
            break;
        }
        total = total.saturating_add(read as u64);
        if total > cap {
            return Err(Error::download(format!(
                "Payload exceeds the {} cap.",
                format_n0(cap)
            )));
        }
        destination
            .write_all(&buffer[..read])
            .map_err(|error| Error::download(error.to_string()))?;
    }
    Ok(())
}

/// Fetches a UTF-8 text endpoint (catalogue HTML or file-list) with the strict redirect
/// policy and bounded streaming cap. Never buffers unbounded responses.
pub fn fetch_text_bounded<C: Transport + ?Sized>(
    client: &C,
    url: &str,
    max_bytes: u64,
    allow_redirect: impl Fn(&str) -> bool,
) -> Result<String, Error> {
    let mut current = url.to_string();
    for hop in 0..=MAX_REDIRECTS {
        let mut response = client
            .get(&current)
            .map_err(|error| Error::download(format!("Request failed: {error}")))?;
        if (300..400).contains(&response.status) {
            let Some(location) = response.location.as_deref() else {
                return Err(Error::download(format!(
                    "Redirect {} without a Location header.",
                    hop + 1
                )));
            };
            if hop == MAX_REDIRECTS {
                return Err(Error::download(format!(
                    "Too many redirects (more than {MAX_REDIRECTS})."
                )));
            }
            current = resolve_redirect(&current, location)?;
            if !allow_redirect(&current) {
                return Err(Error::download(format!(
                    "Redirected to an unexpected URL: {current}."
                )));
            }
            continue;
        }
        if matches!(response.status, 401 | 403 | 429) {
            return Err(Error::download(format!(
                "Site refused the request: HTTP {} {}.",
                response.status,
                status_name(response.status)
            )));
        }
        if !(200..300).contains(&response.status) {
            return Err(Error::download(format!(
                "Request failed: HTTP {} {}.",
                response.status,
                status_name(response.status)
            )));
        }
        if let Some(length) = response.content_length {
            if length > 0 && length > max_bytes {
                return Err(Error::download(format!(
                    "Response too large: {} bytes (cap {}).",
                    format_n0(length),
                    format_n0(max_bytes)
                )));
            }
        }
        let mut memory = Vec::new();
        stream_bounded(response.body.as_mut(), &mut memory, max_bytes)?;
        return Ok(String::from_utf8_lossy(&memory).into_owned());
    }
    Err(Error::download("Unreachable redirect state."))
}

static STAGING_COUNTER: AtomicU64 = AtomicU64::new(0);

fn unique_staging_suffix() -> String {
    let nanos = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|duration| duration.as_nanos())
        .unwrap_or(0);
    let counter = STAGING_COUNTER.fetch_add(1, Ordering::Relaxed);
    let pid = std::process::id();
    let mut hasher = Sha256::new();
    hasher.update(pid.to_le_bytes());
    hasher.update(nanos.to_le_bytes());
    hasher.update(counter.to_le_bytes());
    let digest = hex::encode(hasher.finalize());
    digest[..32].to_string()
}

/// Downloads, validates and publishes a trainer into its game-scoped directory. Stages in a
/// private temp dir under the same parent and atomically renames after verification. Any
/// failure publishes nothing. Returns the final trainer directory.
pub fn download<C: Transport + ?Sized>(
    client: &C,
    release: &Release,
    game_key: &str,
) -> Result<PathBuf, Error> {
    let target = trainer_dir(game_key, &release.download_url);
    if is_cached_complete(&target) {
        return Ok(target);
    }
    if let Some(parent) = target.parent() {
        fs::create_dir_all(parent).map_err(|error| Error::download(error.to_string()))?;
    }
    let staging = append_suffix(
        &target,
        &format!(".tmp-{}", unique_staging_suffix()),
    );
    let result = (|| -> Result<PathBuf, Error> {
        fs::create_dir(&staging).map_err(|error| Error::download(error.to_string()))?;
        let exe_path = fetch_and_validate(
            client,
            &release.download_url,
            &staging.join("trainer.exe"),
        )?;
        let bytes = fs::read(&exe_path).map_err(|error| Error::download(error.to_string()))?;
        let sha = sha256_bytes(&bytes);
        let record = ReleaseRecord {
            label: release.label.clone(),
            page_url: release.page_url.clone(),
            download_url: release.download_url.clone(),
            game_key: game_key.to_string(),
            sha256: sha,
        };
        let json = serde_json::to_string_pretty(&record)
            .map_err(|error| Error::download(error.to_string()))?;
        fs::write(staging.join("release.json"), json)
            .map_err(|error| Error::download(error.to_string()))?;
        if target.exists() {
            fs::remove_dir_all(&target).map_err(|error| Error::download(error.to_string()))?;
        }
        fs::rename(&staging, &target).map_err(|error| Error::download(error.to_string()))?;
        Ok(target.clone())
    })();
    if staging.exists() {
        let _ = fs::remove_dir_all(&staging);
    }
    result
}

/// Fetches an archive through the redirect policy, validates the ZIP, streams the single
/// `.exe` to `dest_path`, and verifies its PE shape.
pub fn fetch_and_validate<C: Transport + ?Sized>(
    client: &C,
    url: &str,
    dest_path: impl AsRef<Path>,
) -> Result<PathBuf, Error> {
    let dest_path = dest_path.as_ref();
    let mut current = url.to_string();
    for hop in 0..=MAX_REDIRECTS {
        let mut response = client
            .get(&current)
            .map_err(|error| Error::download(format!("Download failed: {error}")))?;
        if (300..400).contains(&response.status) {
            let Some(location) = response.location.as_deref() else {
                return Err(Error::download(format!(
                    "Redirect {} without a Location header.",
                    hop + 1
                )));
            };
            if hop == MAX_REDIRECTS {
                return Err(Error::download(format!(
                    "Too many redirects (more than {MAX_REDIRECTS})."
                )));
            }
            current = resolve_redirect(&current, location)?;
            if try_accept_archive_url(&current).is_none() {
                return Err(Error::download(format!(
                    "Redirected to a non-archive URL: {current}."
                )));
            }
            continue;
        }
        if matches!(response.status, 401 | 403 | 429) {
            return Err(Error::download(format!(
                "Site refused the download: HTTP {} {}. Open the FLiNG page to download manually.",
                response.status,
                status_name(response.status)
            )));
        }
        if !(200..300).contains(&response.status) {
            return Err(Error::download(format!(
                "Download failed: HTTP {} {}.",
                response.status,
                status_name(response.status)
            )));
        }
        if let Some(length) = response.content_length {
            if length > MAX_PAYLOAD_BYTES {
                return Err(Error::download(format!(
                    "Payload too large: {} bytes (cap {}).",
                    format_n0(length),
                    format_n0(MAX_PAYLOAD_BYTES)
                )));
            }
        }
        let staging_zip = append_suffix(dest_path, ".zip");
        let result = (|| -> Result<PathBuf, Error> {
            {
                let mut output = File::create(&staging_zip)
                    .map_err(|error| Error::download(error.to_string()))?;
                stream_bounded(response.body.as_mut(), &mut output, MAX_PAYLOAD_BYTES)?;
            }
            extract_single_executable(&staging_zip, dest_path)?;
            Ok(dest_path.to_path_buf())
        })();
        if staging_zip.exists() {
            let _ = fs::remove_file(&staging_zip);
        }
        return result;
    }
    Err(Error::download("Unreachable redirect state."))
}

// ---- Validation of the ZIP and the PE inside it ----

/// Validates an already-downloaded archive file in place. Returns the archive's single
/// `.exe` entry name.
pub fn validate_executable_zip(zip_path: impl AsRef<Path>) -> Result<String, Error> {
    let file = File::open(zip_path.as_ref()).map_err(|error| {
        Error::download(format!(
            "Downloaded file is not a valid ZIP archive: {error}"
        ))
    })?;
    let mut archive = ZipArchive::new(file).map_err(|error| {
        Error::download(format!(
            "Downloaded file is not a valid ZIP archive: {error}"
        ))
    })?;
    // zip 9 collapses central-directory entries by name, so duplicate names would otherwise
    // bypass both the entry cap and the single-.exe gate. Reject them up front.
    if archive.has_duplicate_names() {
        return Err(Error::download(
            "ZIP archive contains duplicate entry names.",
        ));
    }
    let entry_count = archive.len();
    if entry_count == 0 {
        return Err(Error::download("ZIP holds no entries."));
    }
    if entry_count > MAX_ZIP_ENTRIES {
        return Err(Error::download(format!(
            "ZIP holds {entry_count} entries (cap {MAX_ZIP_ENTRIES})."
        )));
    }
    let mut exe_entry: Option<String> = None;
    for index in 0..entry_count {
        let entry = archive
            .by_index_with_options(
                index,
                zip::ZipReadOptions::new().ignore_encryption_flag(true),
            )
            .map_err(|error| {
                Error::download(format!(
                    "Downloaded file is not a valid ZIP archive: {error}"
                ))
            })?;
        let name = entry
            .name()
            .map(|name| name.into_owned())
            .map_err(|error| {
                Error::download(format!(
                    "Downloaded file is not a valid ZIP archive: {error}"
                ))
            })?;
        if entry.encrypted() {
            return Err(Error::download(format!(
                "ZIP entry is encrypted: '{name}'."
            )));
        }
        if name.contains('\\') {
            return Err(Error::download(format!(
                "ZIP entry uses backslash in name: '{name}'."
            )));
        }
        if name.contains("..") && name.split('/').any(|part| part == "..") {
            return Err(Error::download(format!(
                "ZIP entry escapes the archive root: '{name}'."
            )));
        }
        if Path::new(&name).is_absolute() || name.starts_with('/') {
            return Err(Error::download(format!("ZIP entry is rooted: '{name}'.")));
        }
        let fmt = (entry.external_attributes() >> 16) & 0xF000;
        let is_empty_dir = fmt == 0x4000 && name.ends_with('/') && entry.size() == 0;
        if fmt != 0 && fmt != 0x8000 && !is_empty_dir {
            return Err(Error::download(format!(
                "ZIP entry is not a regular file: '{name}'."
            )));
        }
        let base_name = name.rsplit('/').next().unwrap_or("");
        if base_name.len() >= 4
            && base_name.is_char_boundary(base_name.len() - 4)
            && base_name[base_name.len() - 4..].eq_ignore_ascii_case(".exe")
        {
            if let Some(previous) = &exe_entry {
                return Err(Error::download(format!(
                    "ZIP holds several .exe entries: '{previous}' and '{name}'."
                )));
            }
            exe_entry = Some(name);
        }
    }
    exe_entry.ok_or_else(|| Error::download("ZIP holds no .exe entry."))
}

/// Validates the archive, streams its single `.exe` to `dest_path` (reading to EOF
/// verifies the entry's CRC), then validates the extracted PE header in place.
pub fn extract_single_executable(
    zip_path: impl AsRef<Path>,
    dest_path: impl AsRef<Path>,
) -> Result<(), Error> {
    let zip_path = zip_path.as_ref();
    let dest_path = dest_path.as_ref();
    let exe_entry_name = validate_executable_zip(zip_path)?;
    let file = File::open(zip_path).map_err(|error| {
        Error::download(format!(
            "Downloaded file is not a valid ZIP archive: {error}"
        ))
    })?;
    let mut archive = ZipArchive::new(file).map_err(|error| {
        Error::download(format!(
            "Downloaded file is not a valid ZIP archive: {error}"
        ))
    })?;
    let mut entry = archive
        .by_name(&exe_entry_name)
        .map_err(|_| Error::download("Trainer EXE vanished from the archive."))?;
    if entry.size() > MAX_PAYLOAD_BYTES {
        return Err(Error::download(format!(
            "Trainer EXE too large: {} bytes.",
            format_n0(entry.size())
        )));
    }
    let mut destination =
        File::create(dest_path).map_err(|error| Error::download(error.to_string()))?;
    let mut buffer = [0u8; 81920];
    let mut total: u64 = 0;
    loop {
        let read = match entry.read(&mut buffer) {
            Ok(read) => read,
            Err(error) => {
                if error.kind() == std::io::ErrorKind::InvalidData {
                    return Err(Error::download(format!(
                        "ZIP archive failed integrity check: {error}"
                    )));
                }
                return Err(Error::download(error.to_string()));
            }
        };
        if read == 0 {
            break;
        }
        total = total.saturating_add(read as u64);
        if total > MAX_PAYLOAD_BYTES {
            return Err(Error::download(format!(
                "Trainer EXE exceeds the {}-byte cap.",
                format_n0(MAX_PAYLOAD_BYTES)
            )));
        }
        destination
            .write_all(&buffer[..read])
            .map_err(|error| Error::download(error.to_string()))?;
    }
    drop(destination);
    validate_pe_file(dest_path)?;
    Ok(())
}

/// PE gates on the extracted file: MZ, `PE\0\0` at the DOS `e_lfanew` offset, executable
/// image (not DLL), x86/x64 machine. Format identification, not malware trust.
pub fn validate_pe_file(path: impl AsRef<Path>) -> Result<(), Error> {
    let mut file =
        File::open(path.as_ref()).map_err(|error| Error::download(error.to_string()))?;
    let mut header = [0u8; 4096];
    let mut read_total = 0usize;
    while read_total < header.len() {
        let read = file
            .read(&mut header[read_total..])
            .map_err(|error| Error::download(error.to_string()))?;
        if read == 0 {
            break;
        }
        read_total += read;
    }
    if read_total < 64 {
        return Err(Error::download(
            "Trainer EXE too small to be a Windows image.",
        ));
    }
    if header[0] != b'M' || header[1] != b'Z' {
        return Err(Error::download("Trainer EXE lacks the MZ DOS signature."));
    }
    let pe_offset = i32::from_le_bytes([
        header[0x3C],
        header[0x3D],
        header[0x3E],
        header[0x3F],
    ]);
    if pe_offset < 0 || pe_offset as i64 > read_total as i64 - 24 {
        return Err(Error::download(
            "Trainer EXE has an out-of-range PE offset.",
        ));
    }
    let pe_offset = pe_offset as usize;
    if header[pe_offset] != b'P'
        || header[pe_offset + 1] != b'E'
        || header[pe_offset + 2] != 0
        || header[pe_offset + 3] != 0
    {
        return Err(Error::download(
            "Trainer EXE lacks the PE\\0\\0 signature.",
        ));
    }
    let machine = u16::from_le_bytes([header[pe_offset + 4], header[pe_offset + 5]]);
    const MACHINE_X64: u16 = 0x8664;
    const MACHINE_X86: u16 = 0x014C;
    if machine != MACHINE_X64 && machine != MACHINE_X86 {
        return Err(Error::download(format!(
            "Trainer EXE targets an unsupported CPU: 0x{machine:04X}."
        )));
    }
    let characteristics =
        u16::from_le_bytes([header[pe_offset + 22], header[pe_offset + 23]]);
    const FILE_IMAGE: u16 = 0x0002;
    const FILE_DLL: u16 = 0x2000;
    if characteristics & FILE_IMAGE == 0 {
        return Err(Error::download(
            "Trainer EXE is not an executable image.",
        ));
    }
    if characteristics & FILE_DLL != 0 {
        return Err(Error::download(
            "Trainer EXE is a DLL, not a standalone executable.",
        ));
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::Cursor;
    use std::os::unix::fs::symlink;
    use std::sync::atomic::AtomicUsize;
    use std::sync::{LazyLock, Mutex, MutexGuard};
    use zip::write::SimpleFileOptions;
    use zip::{CompressionMethod, ZipWriter};

    const PAGE: &str = "https://flingtrainer.com/trainer/civ6-trainer/";
    const ARCHIVE: &str = "https://flingtrainer.com/wp-content/uploads/2024/06/civ6-v1.zip";

    fn new_temp_dir() -> PathBuf {
        static COUNTER: AtomicU64 = AtomicU64::new(0);
        let dir = std::env::temp_dir().join(format!(
            "flingtests-{}-{}",
            std::process::id(),
            COUNTER.fetch_add(1, Ordering::SeqCst)
        ));
        fs::create_dir_all(&dir).unwrap();
        dir
    }

    fn test_env_guard() -> MutexGuard<'static, ()> {
        static LOCK: Mutex<()> = Mutex::new(());
        static ROOT: LazyLock<PathBuf> = LazyLock::new(new_temp_dir);
        let guard = LOCK.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
        let root = &*ROOT;
        // Safety: every test that reads XDG_DATA_HOME holds LOCK, so no concurrent access
        // races with this set_var.
        unsafe {
            std::env::set_var("XDG_DATA_HOME", root);
        }
        guard
    }

    fn pe_image_custom(
        machine: u16,
        characteristics: u16,
        pe_signature: bool,
        pe_offset: i32,
    ) -> Vec<u8> {
        let mut image = vec![0u8; 512];
        image[0] = b'M';
        image[1] = b'Z';
        image[0x3C..0x40].copy_from_slice(&pe_offset.to_le_bytes());
        let offset = pe_offset as usize;
        if pe_signature && offset + 24 <= image.len() {
            image[offset] = b'P';
            image[offset + 1] = b'E';
            image[offset + 2] = 0;
            image[offset + 3] = 0;
        }
        if offset + 24 <= image.len() {
            image[offset + 4..offset + 6].copy_from_slice(&machine.to_le_bytes());
            image[offset + 22..offset + 24]
                .copy_from_slice(&characteristics.to_le_bytes());
        }
        image
    }

    fn pe_image() -> Vec<u8> {
        pe_image_custom(0x8664, 0x0002, true, 0x80)
    }

    fn zip_bytes(fill: impl FnOnce(&mut ZipWriter<Cursor<Vec<u8>>>)) -> Vec<u8> {
        let mut writer = ZipWriter::new(Cursor::new(Vec::new()));
        fill(&mut writer);
        writer.finish().unwrap().into_inner()
    }

    fn add_entry(
        zip: &mut ZipWriter<Cursor<Vec<u8>>>,
        name: &str,
        content: &[u8],
        external_attributes: Option<u32>,
    ) {
        let options = SimpleFileOptions::default()
            .compression_method(CompressionMethod::Stored)
            .external_attributes(external_attributes.unwrap_or(0));
        zip.start_file(name, options).unwrap();
        zip.write_all(content).unwrap();
    }

    fn write_zip(
        file_name: &str,
        fill: impl FnOnce(&mut ZipWriter<Cursor<Vec<u8>>>),
    ) -> PathBuf {
        let path = new_temp_dir().join(file_name);
        fs::write(&path, zip_bytes(fill)).unwrap();
        path
    }

    fn validate_pe(image: &[u8]) -> Result<(), Error> {
        let path = new_temp_dir().join("trainer.exe");
        fs::write(&path, image).unwrap();
        validate_pe_file(&path)
    }

    // ---- File list parsing ----

    #[test]
    fn parse_file_list_preserves_publisher_order_and_drops_blanks_and_dupes() {
        let body = "\nhttps://flingtrainer.com/wp-content/uploads/2024/06/b.zip\nhttps://flingtrainer.com/wp-content/uploads/2024/06/a.zip\nhttps://flingtrainer.com/wp-content/uploads/2024/06/b.zip\n  https://flingtrainer.com/wp-content/uploads/2024/06/c.zip  \nnot a url\n";
        let urls = parse_file_list(body);
        assert_eq!(
            vec![
                "https://flingtrainer.com/wp-content/uploads/2024/06/b.zip",
                "https://flingtrainer.com/wp-content/uploads/2024/06/a.zip",
                "https://flingtrainer.com/wp-content/uploads/2024/06/c.zip",
            ],
            urls
        );
    }

    #[test]
    fn build_releases_keeps_order_and_skips_unsupported_rows() {
        let page = PAGE;
        let urls = [
            "https://flingtrainer.com/wp-content/uploads/2024/06/civ6-v2.zip",
            "https://flingtrainer.com/wp-content/uploads/2024/06/civ6-v1.rar",
            "https://flingtrainer.com/wp-content/uploads/2024/06/civ6-wemod.zip",
            "https://flingtrainer.com/wp-content/uploads/2024/06/civ6-wand.zip",
            "https://flingtrainer.com/wp-content/uploads/2024/06/civ6-auto-updating.zip",
            "https://cdn.example.com/wp-content/uploads/2024/06/civ6-mirror.zip",
            "https://flingtrainer.com/wp-content/uploads/2024/06/civ6-query.zip?token=1",
            "https://flingtrainer.com/wp-content/uploads/2024/x/civ6-shape.zip",
            "https://flingtrainer.com/wp-content/uploads/2024/06/civ6-v0.zip",
        ];
        let releases = build_releases(urls, page);
        let labels: Vec<&str> = releases.iter().map(|r| r.label.as_str()).collect();
        assert_eq!(vec!["civ6-v2", "civ6-v0"], labels);
        assert!(releases.iter().all(|r| r.page_url == page));
        assert_eq!(
            "https://flingtrainer.com/wp-content/uploads/2024/06/civ6-v2.zip",
            releases[0].download_url
        );
    }

    #[test]
    fn archive_url_gate_is_a_strict_truth_table() {
        let cases: [(&str, bool, Option<&str>); 14] = [
            (
                "https://flingtrainer.com/wp-content/uploads/2024/06/trainer.zip",
                true,
                Some("trainer"),
            ),
            (
                "https://flingtrainer.com/wp-content/uploads/2024/06/TRAINER.ZIP",
                true,
                Some("TRAINER"),
            ),
            (
                "http://flingtrainer.com/wp-content/uploads/2024/06/trainer.zip",
                false,
                None,
            ),
            (
                "https://flingtrainer.com:8443/wp-content/uploads/2024/06/trainer.zip",
                false,
                None,
            ),
            (
                "https://user@flingtrainer.com/wp-content/uploads/2024/06/trainer.zip",
                false,
                None,
            ),
            (
                "https://flingtrainer.com/wp-content/uploads/2024/06/trainer.zip?download=1",
                false,
                None,
            ),
            (
                "https://flingtrainer.com/wp-content/uploads/2024/06/sub/trainer.zip",
                false,
                None,
            ),
            (
                "https://flingtrainer.com/wp-content/uploads/2024/06/trainer.rar",
                false,
                None,
            ),
            (
                "https://flingtrainer.com/wp-content/uploads/24/06/trainer.zip",
                false,
                None,
            ),
            (
                "https://flingtrainer.com/wp-content/uploads/2024/6/trainer.zip",
                false,
                None,
            ),
            (
                "https://flingtrainer.com/wp-content/uploads/2024/06/.zip",
                false,
                None,
            ),
            (
                "https://flingtrainer.com/wp-content/uploads/2024/06/civ6-wemod.zip",
                false,
                None,
            ),
            (
                "https://flingtrainer.com/wp-content/uploads/2024/06/civ6%20trainer.zip",
                false,
                None,
            ),
            (
                "https://other.example/wp-content/uploads/2024/06/trainer.zip",
                false,
                None,
            ),
        ];
        for (url, accepted, label) in cases {
            let actual = try_accept_archive_url(url);
            assert_eq!(accepted, actual.is_some(), "url={url}");
            assert_eq!(
                label.map(str::to_string),
                actual,
                "label for url={url}"
            );
        }
    }

    #[test]
    fn same_fling_origin_gate() {
        assert!(is_same_fling_origin(
            "https://flingtrainer.com/trainer/some-game/"
        ));
        assert!(is_same_fling_origin("https://FLINGTRAINER.com/anything"));
        assert!(!is_same_fling_origin("http://flingtrainer.com/"));
        assert!(!is_same_fling_origin("https://flingtrainer.com:8443/"));
        assert!(!is_same_fling_origin("https://user@flingtrainer.com/"));
        assert!(!is_same_fling_origin("https://cdn.flingtrainer.com/"));
        assert!(!is_same_fling_origin("/relative"));
    }

    // ---- ZIP entry gates ----

    #[test]
    fn valid_single_exe_zip_passes_and_reports_the_entry() {
        let exe = pe_image();
        let zip = write_zip("ok.zip", |z| {
            add_entry(z, "trainer.exe", &exe, None);
        });
        assert_eq!("trainer.exe", validate_executable_zip(&zip).unwrap());
    }

    #[test]
    fn backslash_entry_name_is_rejected() {
        let exe = pe_image();
        let zip = write_zip("backslash.zip", |z| {
            add_entry(z, "dir\\trainer.exe", &exe, None);
        });
        let error = validate_executable_zip(&zip).unwrap_err();
        assert!(error.message().contains("backslash"));
    }

    #[test]
    fn traversal_entry_is_rejected() {
        let exe = pe_image();
        let zip = write_zip("traversal.zip", |z| {
            add_entry(z, "../trainer.exe", &exe, None);
        });
        let error = validate_executable_zip(&zip).unwrap_err();
        assert!(error.message().contains("escapes"));
    }

    #[test]
    fn rooted_entry_is_rejected() {
        let exe = pe_image();
        let zip = write_zip("rooted.zip", |z| {
            add_entry(z, "/trainer.exe", &exe, None);
        });
        let error = validate_executable_zip(&zip).unwrap_err();
        assert!(error.message().contains("rooted"));
    }

    #[test]
    fn unix_mode_regular_file_is_accepted() {
        let exe = pe_image();
        let zip = write_zip("unix-mode.zip", |z| {
            add_entry(z, "trainer.exe", &exe, Some(0x81A4u32 << 16));
        });
        assert_eq!("trainer.exe", validate_executable_zip(&zip).unwrap());
    }

    #[test]
    fn unix_mode_directory_entry_is_accepted_while_symlink_is_rejected() {
        let exe = pe_image();
        let zip = write_zip("unix-dir.zip", |z| {
            let dir_options = SimpleFileOptions::default()
                .external_attributes(0x41EDu32 << 16);
            z.add_directory("subdir/", dir_options).unwrap();
            add_entry(
                z,
                "subdir/trainer.exe",
                &exe,
                Some(0x81A4u32 << 16),
            );
        });
        assert_eq!(
            "subdir/trainer.exe",
            validate_executable_zip(&zip).unwrap()
        );
    }

    #[test]
    fn corrupt_zip_throws_download_exception() {
        let path = new_temp_dir().join("not-a-zip.zip");
        fs::write(&path, "<html>error page</html>").unwrap();
        let dest = new_temp_dir().join("trainer.exe");
        assert!(extract_single_executable(&path, &dest).is_err());
    }

    #[test]
    fn symlink_entry_is_rejected() {
        let exe = pe_image();
        let zip = write_zip("symlink.zip", |z| {
            add_entry(z, "trainer.exe", &exe, Some(0xA000u32 << 16));
        });
        let error = validate_executable_zip(&zip).unwrap_err();
        assert!(error.message().contains("regular file"));
    }

    #[test]
    fn encrypted_zip_entry_is_rejected() {
        let exe = pe_image();
        let mut bytes = zip_bytes(|z| {
            add_entry(z, "trainer.exe", &exe, None);
        });
        // Set the general-purpose "encrypted" flag in both local and central headers.
        bytes[6] |= 0x01;
        let central_signature = [0x50u8, 0x4b, 0x01, 0x02];
        let central = bytes
            .windows(4)
            .rposition(|window| window == central_signature)
            .unwrap();
        bytes[central + 8] |= 0x01;
        let path = new_temp_dir().join("encrypted.zip");
        fs::write(&path, bytes).unwrap();
        let error = validate_executable_zip(&path).unwrap_err();
        assert!(
            error.message().contains("encrypted"),
            "unexpected error: {}",
            error.message()
        );
    }

    #[test]
    fn duplicate_entry_names_are_rejected() {
        let exe = pe_image();
        let bytes = zip_bytes(|z| {
            add_entry(z, "trainer.exe", &exe, None);
            add_entry(z, "trainee.exe", &exe, None);
        });
        // Patch the second name to duplicate the first (same byte length) in both local and
        // central headers; the writer itself refuses duplicate names.
        let needle = b"trainee.exe";
        let replacement = b"trainer.exe";
        let mut patched = Vec::with_capacity(bytes.len());
        let mut i = 0;
        while i < bytes.len() {
            if bytes[i..].starts_with(needle) {
                patched.extend_from_slice(replacement);
                i += needle.len();
            } else {
                patched.push(bytes[i]);
                i += 1;
            }
        }
        let path = new_temp_dir().join("duplicate-names.zip");
        fs::write(&path, patched).unwrap();
        let error = validate_executable_zip(&path).unwrap_err();
        assert!(
            error.message().contains("duplicate"),
            "unexpected error: {}",
            error.message()
        );
    }

    #[test]
    fn several_exe_entries_are_rejected() {
        let exe = pe_image();
        let zip = write_zip("multi.zip", |z| {
            add_entry(z, "one.exe", &exe, None);
            add_entry(z, "two.exe", &exe, None);
        });
        let error = validate_executable_zip(&zip).unwrap_err();
        assert!(error.message().contains("several .exe"));
    }

    #[test]
    fn missing_exe_entry_is_rejected() {
        let zip = write_zip("noexe.zip", |z| {
            add_entry(z, "readme.txt", &[1, 2, 3], None);
        });
        let error = validate_executable_zip(&zip).unwrap_err();
        assert!(error.message().contains("no .exe"));
    }

    #[test]
    fn entry_count_cap_is_enforced() {
        let zip = write_zip("many.zip", |z| {
            for i in 0..=MAX_ZIP_ENTRIES {
                add_entry(z, &format!("file-{i}.txt"), &[1, 2, 3], None);
            }
        });
        let error = validate_executable_zip(&zip).unwrap_err();
        assert!(error.message().contains("cap"));
    }

    // ---- PE header gates ----

    #[test]
    fn executable_pe_images_pass() {
        for (machine, characteristics) in [(0x8664u16, 0x0002u16), (0x014Cu16, 0x0002u16)] {
            let exe = pe_image_custom(machine, characteristics, true, 0x80);
            let zip = write_zip("pe-ok.zip", |z| {
                add_entry(z, "trainer.exe", &exe, None);
            });
            let dest = new_temp_dir().join("trainer.exe");
            extract_single_executable(&zip, &dest).unwrap();
        }
    }

    #[test]
    fn dll_image_is_rejected() {
        let error = validate_pe(&pe_image_custom(0x8664, 0x2002, true, 0x80)).unwrap_err();
        assert!(error.message().contains("DLL"));
    }

    #[test]
    fn non_image_characteristics_are_rejected() {
        let error = validate_pe(&pe_image_custom(0x8664, 0, true, 0x80)).unwrap_err();
        assert!(error.message().contains("executable image"));
    }

    #[test]
    fn unsupported_cpu_is_rejected() {
        let error = validate_pe(&pe_image_custom(0xAA64, 0x0002, true, 0x80)).unwrap_err();
        assert!(error.message().contains("unsupported CPU"));
    }

    #[test]
    fn missing_pe_signature_is_rejected() {
        let error = validate_pe(&pe_image_custom(0x8664, 0x0002, false, 0x80)).unwrap_err();
        assert!(error.message().contains("PE"));
    }

    #[test]
    fn tiny_exe_is_rejected() {
        let error = validate_pe(&[0u8; 32]).unwrap_err();
        assert!(error.message().contains("too small"));
    }

    #[test]
    fn out_of_range_pe_offset_is_rejected() {
        let mut image = pe_image();
        image[0x3C..0x40].copy_from_slice(&0x400i32.to_le_bytes());
        let error = validate_pe(&image).unwrap_err();
        assert!(error.message().contains("out-of-range"));
    }

    #[test]
    fn truncated_coff_header_at_end_of_buffer_throws_download_exception() {
        let mut image = vec![0u8; 64];
        image[0] = b'M';
        image[1] = b'Z';
        image[0x3C..0x40].copy_from_slice(&60i32.to_le_bytes());
        image[60] = b'P';
        image[61] = b'E';
        let error = validate_pe(&image).unwrap_err();
        assert!(error.message().contains("out-of-range"));
    }

    // ---- Cached records ----

    #[test]
    fn cached_complete_requires_a_matching_sha256() {
        let dir = new_temp_dir();
        let bytes = pe_image();
        fs::write(dir.join("trainer.exe"), &bytes).unwrap();
        let sha = sha256_bytes(&bytes);
        let write_record = |hash: &str| {
            let record = ReleaseRecord {
                label: "civ6-v1".to_string(),
                page_url: PAGE.to_string(),
                download_url: ARCHIVE.to_string(),
                game_key: "local-abc".to_string(),
                sha256: hash.to_string(),
            };
            fs::write(
                dir.join("release.json"),
                serde_json::to_string_pretty(&record).unwrap(),
            )
            .unwrap();
        };

        write_record(&sha);
        assert!(is_cached_complete(&dir));

        write_record(&"0".repeat(64));
        assert!(!is_cached_complete(&dir));

        write_record("short");
        assert!(!is_cached_complete(&dir));

        fs::remove_file(dir.join("trainer.exe")).unwrap();
        write_record(&sha);
        assert!(!is_cached_complete(&dir));
    }

    // ---- Stub transport ----

    struct FakeTransport {
        replies: Mutex<Vec<Reply>>,
        calls: AtomicUsize,
    }

    enum Reply {
        Ok {
            status: u16,
            location: Option<String>,
            content_length: Option<u64>,
            body: Vec<u8>,
        },
    }

    impl FakeTransport {
        fn new(replies: Vec<Reply>) -> Self {
            FakeTransport {
                replies: Mutex::new(replies),
                calls: AtomicUsize::new(0),
            }
        }

        fn calls(&self) -> usize {
            self.calls.load(Ordering::SeqCst)
        }
    }

    impl Transport for FakeTransport {
        fn get(&self, _url: &str) -> Result<TransportResponse, String> {
            self.calls.fetch_add(1, Ordering::SeqCst);
            let mut replies = self.replies.lock().unwrap();
            if replies.is_empty() {
                return Err("no more responses".to_string());
            }
            match replies.remove(0) {
                Reply::Ok {
                    status,
                    location,
                    content_length,
                    body,
                } => Ok(TransportResponse {
                    status,
                    location,
                    content_length,
                    body: Box::new(Cursor::new(body)),
                }),
            }
        }
    }

    fn ok_body(body: Vec<u8>) -> Reply {
        let length = body.len() as u64;
        Reply::Ok {
            status: 200,
            location: None,
            content_length: Some(length),
            body,
        }
    }

    fn release() -> Release {
        Release {
            label: "civ6-v1".to_string(),
            page_url: PAGE.to_string(),
            download_url: ARCHIVE.to_string(),
        }
    }

    // ---- Download into the game-scoped directory ----

    #[test]
    fn download_publishes_a_stable_game_scoped_record_and_reuses_it() {
        let _guard = test_env_guard();
        let exe = pe_image();
        let zip = zip_bytes(|z| {
            add_entry(z, "trainer.exe", &exe, None);
        });
        let client = FakeTransport::new(vec![ok_body(zip)]);
        let release = release();

        let target = download(&client, &release, "local-abc").unwrap();
        assert_eq!(target, trainer_dir("local-abc", &release.download_url));
        assert_eq!(
            exe,
            fs::read(target.join("trainer.exe")).unwrap()
        );
        let raw_json = fs::read_to_string(target.join("release.json")).unwrap();
        assert!(raw_json.contains("\n  \"label\":"));
        let record: ReleaseRecord = serde_json::from_str(&raw_json).unwrap();
        assert_eq!("civ6-v1", record.label);
        assert_eq!(PAGE, record.page_url);
        assert_eq!(ARCHIVE, record.download_url);
        assert_eq!("local-abc", record.game_key);
        assert_eq!(sha256_bytes(&exe), record.sha256);
        assert!(is_cached_complete(&target));
        assert_eq!(1, client.calls());

        let again = download(&client, &release, "local-abc").unwrap();
        assert_eq!(target, again);
        assert_eq!(1, client.calls());
    }

    #[test]
    fn list_downloaded_returns_verified_entries_and_rejects_tampering_or_foreign_game() {
        let _guard = test_env_guard();
        let exe = pe_image();
        let zip = zip_bytes(|z| {
            add_entry(z, "trainer.exe", &exe, None);
        });
        let client = FakeTransport::new(vec![ok_body(zip)]);
        let release = release();
        let target = download(&client, &release, "local-list-abc").unwrap();

        let listed = list_downloaded("local-list-abc");
        assert_eq!(1, listed.len());
        assert_eq!(target, listed[0].dir);
        assert_eq!("civ6-v1", listed[0].release.label);
        assert!(try_read_runnable("local-list-abc", &target).is_ok());

        assert!(list_downloaded("local-list-other").is_empty());
        let error = try_read_runnable("local-list-other", &target).unwrap_err();
        assert!(error.message().contains("does not belong"));

        let mut tampered = exe.clone();
        tampered.push(0);
        fs::write(target.join("trainer.exe"), tampered).unwrap();
        let error = try_read_runnable("local-list-abc", &target).unwrap_err();
        assert!(error.message().contains("SHA-256"));
        assert!(list_downloaded("local-list-abc").is_empty());
    }

    #[test]
    fn list_downloaded_rejects_a_symlinked_trainer_executable() {
        let _guard = test_env_guard();
        let exe = pe_image();
        let zip = zip_bytes(|z| {
            add_entry(z, "trainer.exe", &exe, None);
        });
        let client = FakeTransport::new(vec![ok_body(zip)]);
        let release = release();
        let target = download(&client, &release, "local-sym").unwrap();
        let real = new_temp_dir().join("real.exe");
        fs::rename(target.join("trainer.exe"), &real).unwrap();
        symlink(&real, target.join("trainer.exe")).unwrap();

        let error = try_read_runnable("local-sym", &target).unwrap_err();
        assert!(error.message().contains("symlink"));
        assert!(list_downloaded("local-sym").is_empty());
    }

    #[test]
    fn delete_downloaded_removes_one_trainer_and_refuses_paths_outside_the_game_cache() {
        let _guard = test_env_guard();
        let exe = pe_image();
        let zip = zip_bytes(|z| {
            add_entry(z, "trainer.exe", &exe, None);
        });
        let client = FakeTransport::new(vec![ok_body(zip)]);
        let release = release();
        let target = download(&client, &release, "local-del").unwrap();
        assert_eq!(1, list_downloaded("local-del").len());

        let error = delete_downloaded("local-del", "/tmp/not-the-cache").unwrap_err();
        assert!(error.message().contains("outside"));
        assert!(target.exists());

        let error = delete_downloaded("local-other-del", &target).unwrap_err();
        assert!(error.message().contains("outside"));
        assert!(target.exists());

        delete_downloaded("local-del", &target).unwrap();
        assert!(!target.exists());
        assert!(list_downloaded("local-del").is_empty());

        let error = delete_downloaded("local-del", &target).unwrap_err();
        assert!(error.message().contains("already gone"));
    }

    #[test]
    fn failed_download_leaves_nothing_runnable_behind() {
        let _guard = test_env_guard();
        let zip = zip_bytes(|z| {
            add_entry(z, "readme.txt", &[1, 2, 3], None);
        });
        let client = FakeTransport::new(vec![ok_body(zip)]);
        let release = release();
        let target = trainer_dir("local-bad", &release.download_url);

        let error = download(&client, &release, "local-bad").unwrap_err();
        assert!(error.message().contains("no .exe"));
        assert!(!target.exists());
        let parent = target.parent().unwrap();
        if parent.exists() {
            assert_eq!(0, fs::read_dir(parent).unwrap().count());
        }
    }

    #[test]
    fn fetch_text_bounded_follows_same_origin_redirect_and_enforces_cap() {
        let client = FakeTransport::new(vec![
            Reply::Ok {
                status: 301,
                location: Some("https://flingtrainer.com/all-trainers/".to_string()),
                content_length: None,
                body: Vec::new(),
            },
            ok_body(b"hello-catalog".to_vec()),
        ]);
        let text = fetch_text_bounded(
            &client,
            "https://flingtrainer.com/all-trainers",
            1024,
            is_same_fling_origin,
        )
        .unwrap();
        assert_eq!("hello-catalog", text);
        assert_eq!(2, client.calls());

        let big_client = FakeTransport::new(vec![ok_body(vec![b'x'; 200])]);
        assert!(fetch_text_bounded(
            &big_client,
            "https://flingtrainer.com/all-trainers/",
            64,
            is_same_fling_origin,
        )
        .is_err());
    }

    #[test]
    fn archive_redirect_must_stay_an_archive_url() {
        let exe = pe_image();
        let zip = zip_bytes(|z| {
            add_entry(z, "trainer.exe", &exe, None);
        });
        let client = FakeTransport::new(vec![
            Reply::Ok {
                status: 302,
                location: Some("https://flingtrainer.com/wp-content/uploads/2024/06/civ6-v2.zip".to_string()),
                content_length: None,
                body: Vec::new(),
            },
            ok_body(zip),
        ]);
        let dest = new_temp_dir().join("trainer.exe");
        fetch_and_validate(&client, ARCHIVE, &dest).unwrap();
        assert!(validate_pe_file(&dest).is_ok());

        let bad_client = FakeTransport::new(vec![Reply::Ok {
            status: 302,
            location: Some("https://example.com/evil.zip".to_string()),
            content_length: None,
            body: Vec::new(),
        }]);
        let dest2 = new_temp_dir().join("trainer.exe");
        let error = fetch_and_validate(&bad_client, ARCHIVE, &dest2).unwrap_err();
        assert!(error.message().contains("non-archive"));
    }
}

#[cfg(test)]
mod gate_vectors {
    use super::*;

    fn load_vectors() -> serde_json::Value {
        let path = std::path::Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../tests-vectors/url-gate.json");
        let text = std::fs::read_to_string(&path).expect("url-gate.json must exist");
        serde_json::from_str(&text).expect("url-gate.json parses")
    }

    #[test]
    fn url_gate_vectors_match_the_csharp_gates() {
        let doc = load_vectors();
        let cases = doc["cases"].as_array().expect("cases array");
        assert!(!cases.is_empty());
        for case in cases {
            let url = case["url"].as_str().unwrap();
            let archive = try_accept_archive_url(url);
            assert_eq!(
                archive.is_some(),
                case["archive"].as_bool().unwrap(),
                "archive gate: {url}"
            );
            assert_eq!(archive.as_deref(), case["label"].as_str(), "label: {url}");
            assert_eq!(
                is_same_fling_origin(url),
                case["same_origin"].as_bool().unwrap(),
                "origin: {url}"
            );
        }
    }
}
