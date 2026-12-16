//! FLiNG A–Z catalogue scraping and search (port of `FlingLauncher.Core/Services/FlingCatalog.cs`).

use std::fmt;

use scraper::{Html, Selector};

/// All-trainers index URL.
pub const ALL_TRAINERS_URL: &str = "https://flingtrainer.com/all-trainers/";
/// The only accepted origin host.
pub const HOST: &str = "flingtrainer.com";
/// Maximum number of search matches returned.
pub const MAX_MATCHES: usize = 30;
/// Cap on the catalogue HTML response body.
pub const MAX_HTML_BYTES: u64 = 4 * 1024 * 1024;

/// One trainer row from the FLiNG A–Z index.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct CatalogEntry {
    pub title: String,
    pub page_url: String,
    pub slug: String,
}

/// Catalogue format / parsing error. A missing container or zero accepted entries is a
/// site-format error (not an empty state).
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Error {
    Format(String),
}

impl Error {
    pub fn message(&self) -> &str {
        match self {
            Error::Format(message) => message,
        }
    }
}

impl fmt::Display for Error {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(self.message())
    }
}

impl std::error::Error for Error {}

impl From<Error> for String {
    fn from(value: Error) -> Self {
        value.message().to_string()
    }
}

/// Parsed absolute URL components used by the catalogue gates.
struct ParsedUrl {
    scheme: String,
    userinfo: Option<String>,
    host: String,
    port: Option<u16>,
    path: String,
    query: Option<String>,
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

fn parse_absolute(href: &str) -> Option<ParsedUrl> {
    let s = href.trim();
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
    let (before_fragment, _fragment) = match tail.find('#') {
        Some(hash) => (&tail[..hash], Some(&tail[hash + 1..])),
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
    })
}

/// Parses the A–Z page: `.az-listing .letter-section ul.az-columns li a[href]`.
/// A missing list/container or zero accepted entries is a site-format error (not an empty state).
pub fn parse_index(html: &str) -> Result<Vec<CatalogEntry>, Error> {
    let doc = Html::parse_document(html);
    let listing_selector = Selector::parse("div.az-listing").expect("static selector");
    let link_selector = Selector::parse("a[href]").expect("static selector");
    let listing = doc.select(&listing_selector).next().ok_or_else(|| {
        Error::Format(
            "Site format changed: no .az-listing container on the A–Z page.".to_string(),
        )
    })?;
    let links: Vec<_> = listing.select(&link_selector).collect();
    if links.is_empty() {
        return Err(Error::Format(
            "Site format changed: no trainer links inside .az-listing.".to_string(),
        ));
    }
    let mut seen = std::collections::HashSet::new();
    let mut entries = Vec::new();
    for anchor in links {
        let href = anchor.value().attr("href").unwrap_or("");
        if href.is_empty() {
            continue;
        }
        let Some((page_url, slug)) = try_accept_trainer_url(href) else {
            continue;
        };
        if !seen.insert(page_url.clone()) {
            continue;
        }
        let raw_title: String = anchor.text().collect();
        let title = if raw_title.is_empty() {
            String::new()
        } else {
            normalize_whitespace(&raw_title)
        };
        if title.is_empty() {
            continue;
        }
        entries.push(CatalogEntry {
            title,
            page_url,
            slug,
        });
    }
    if entries.is_empty() {
        return Err(Error::Format(
            "Site format changed: no trainer links accepted from .az-listing.".to_string(),
        ));
    }
    Ok(entries)
}

/// Accepts only exact-origin, queryless `/trainer/<slug>/` with a safe slug. Rejects queries.
/// Returns the canonical page URL and slug.
pub fn try_accept_trainer_url(href: &str) -> Option<(String, String)> {
    let parsed = parse_absolute(href)?;
    if parsed.host != HOST {
        return None;
    }
    if parsed.scheme != "https" {
        return None;
    }
    let port = parsed.port.or_else(|| default_port(&parsed.scheme));
    if port != Some(443) {
        return None;
    }
    if parsed.query.as_deref().is_some_and(|q| !q.is_empty()) {
        return None;
    }
    if parsed
        .userinfo
        .as_deref()
        .is_some_and(|u| !u.is_empty())
    {
        return None;
    }
    let segments: Vec<&str> = parsed
        .path
        .split('/')
        .filter(|segment| !segment.is_empty())
        .collect();
    if segments.len() != 2 || segments[0] != "trainer" {
        return None;
    }
    let candidate = segments[1];
    if !is_valid_slug(candidate) {
        return None;
    }
    let rebuilt = format!("https://{HOST}/trainer/{candidate}/");
    Some((rebuilt, candidate.to_string()))
}

/// Slug: ASCII alphanumeric, '-', '_'; digits-only allowed; no empty.
pub fn is_valid_slug(slug: &str) -> bool {
    if slug.is_empty() {
        return false;
    }
    slug.bytes()
        .all(|b| b.is_ascii_alphanumeric() || b == b'-' || b == b'_')
}

/// Collapses runs of whitespace (incl. HTML entities leftovers) to single spaces and trims.
pub fn normalize_whitespace(text: &str) -> String {
    let mut out = String::with_capacity(text.len());
    let mut pending_space = false;
    for ch in text.chars() {
        if ch.is_whitespace() {
            pending_space = !out.is_empty();
            continue;
        }
        if pending_space {
            out.push(' ');
            pending_space = false;
        }
        out.push(ch);
    }
    out
}

fn push_decomposed(ch: char, out: &mut String) {
    // Strip common OtherSymbol marks before compatibility decomposition so ™/®/© do not
    // expand into letters.
    if matches!(ch, '\u{2122}' | '\u{2120}' | '\u{00AE}' | '\u{00A9}') {
        out.push(' ');
        return;
    }
    // Fullwidth ASCII forms.
    if ('\u{FF01}'..='\u{FF5E}').contains(&ch) {
        if let Some(ascii) = char::from_u32(ch as u32 - 0xFEE0) {
            out.push(ascii);
            return;
        }
    }
    match ch {
        '\u{00A0}' | '\u{3000}' => out.push(' '),
        '\u{FB00}' => out.push_str("ff"),
        '\u{FB01}' => out.push_str("fi"),
        '\u{FB02}' => out.push_str("fl"),
        '\u{FB03}' => out.push_str("ffi"),
        '\u{FB04}' => out.push_str("ffl"),
        '\u{FB05}' | '\u{FB06}' => out.push_str("st"),
        '\u{0132}' => out.push_str("IJ"),
        '\u{0133}' => out.push_str("ij"),
        '\u{00B2}' => out.push('2'),
        '\u{00B3}' => out.push('3'),
        '\u{00B9}' => out.push('1'),
        '\u{00AA}' => out.push('a'),
        '\u{00BA}' => out.push('o'),
        '\u{2070}' => out.push('0'),
        '\u{2074}'..='\u{2079}' => {
            if let Some(d) = char::from_u32('0' as u32 + (ch as u32 - 0x2070)) {
                out.push(d);
            }
        }
        '\u{2080}'..='\u{2089}' => {
            if let Some(d) = char::from_u32('0' as u32 + (ch as u32 - 0x2080)) {
                out.push(d);
            }
        }
        '\u{2160}'..='\u{216F}' => {
            let n = ch as u32 - 0x2160 + 1;
            out.push_str(&roman_numeral(n));
        }
        '\u{2170}'..='\u{217F}' => {
            let n = ch as u32 - 0x2170 + 1;
            out.push_str(&roman_numeral(n).to_ascii_lowercase());
        }
        '\u{212A}' => out.push('K'),
        '\u{212B}' => out.push('\u{00C5}'),
        '\u{00B5}' => out.push('\u{03BC}'),
        _ => out.push(ch),
    }
}

fn roman_numeral(n: u32) -> String {
    const VALUES: [(u32, &str); 13] = [
        (1000, "M"),
        (900, "CM"),
        (500, "D"),
        (400, "CD"),
        (100, "C"),
        (90, "XC"),
        (50, "L"),
        (40, "XL"),
        (10, "X"),
        (9, "IX"),
        (5, "V"),
        (4, "IV"),
        (1, "I"),
    ];
    let mut value = n;
    let mut out = String::new();
    for (amount, symbol) in VALUES {
        while value >= amount {
            out.push_str(symbol);
            value -= amount;
        }
    }
    out
}

/// Punctuation / symbol categories that collapse to a space in [`search_key`].
fn maps_to_space(ch: char) -> bool {
    if ch.is_ascii() {
        return matches!(
            ch,
            '_' | '-'
                | '('
                | ')'
                | '['
                | ']'
                | '{'
                | '}'
                | '!'
                | '"'
                | '#'
                | '%'
                | '&'
                | '\''
                | '*'
                | ','
                | '.'
                | '/'
                | ':'
                | ';'
                | '?'
                | '@'
                | '\\'
                | '+'
                | '<'
                | '='
                | '>'
                | '|'
                | '~'
        );
    }
    matches!(
        ch,
        '\u{00A1}'
            | '\u{00A6}'
            | '\u{00A7}'
            | '\u{00A9}'
            | '\u{00AB}'
            | '\u{00AC}'
            | '\u{00AE}'
            | '\u{00B0}'
            | '\u{00B1}'
            | '\u{00B6}'
            | '\u{00B7}'
            | '\u{00BB}'
            | '\u{00BF}'
            | '\u{00D7}'
            | '\u{00F7}'
    ) || matches!(
        ch,
        '\u{2000}'..='\u{206F}'
            | '\u{2190}'..='\u{2BFF}'
            | '\u{2E00}'..='\u{2E7F}'
            | '\u{3000}'..='\u{303F}'
            | '\u{FE30}'..='\u{FE6F}'
            | '\u{FF61}'..='\u{FF65}'
            | '\u{1F000}'..='\u{1FAFF}'
    ) && !matches!(
        ch,
        '\u{200B}'..='\u{200F}'
            | '\u{202A}'..='\u{202E}'
            | '\u{2060}'..='\u{2064}'
            | '\u{2066}'..='\u{206F}'
    )
}

/// Search key: strips trademark/copyright symbols before NFKC, Unicode lowercase,
/// punctuators/spaces collapsed to single spaces (preserving non-Latin letters), and only a
/// trailing ' trainer' stripped from titles.
pub fn search_key(text: &str) -> String {
    let mut decomposed = String::with_capacity(text.len());
    for ch in text.chars() {
        push_decomposed(ch, &mut decomposed);
    }
    let lowered = decomposed.to_lowercase();
    let mut mapped = String::with_capacity(lowered.len());
    for ch in lowered.chars() {
        if ch.is_whitespace() || maps_to_space(ch) {
            mapped.push(' ');
        } else {
            mapped.push(ch);
        }
    }
    let collapsed = normalize_whitespace(&mapped);
    const SUFFIX: &str = " trainer";
    if collapsed.len() > SUFFIX.len() && collapsed.ends_with(SUFFIX) {
        collapsed[..collapsed.len() - SUFFIX.len()]
            .trim_end()
            .to_string()
    } else {
        collapsed
    }
}

/// Searches the session index: exact normalized match first, then all query tokens as
/// title substrings; ties ordered by normalized title then URL. Empty query = empty result.
pub fn search(entries: &[CatalogEntry], query: &str) -> Vec<CatalogEntry> {
    let q = search_key(query).trim().to_string();
    if q.is_empty() {
        return Vec::new();
    }
    let keyed: Vec<(&CatalogEntry, String)> = entries
        .iter()
        .map(|entry| (entry, search_key(&entry.title)))
        .filter(|(_, key)| !key.is_empty())
        .collect();
    let mut results: Vec<(&CatalogEntry, String)> = keyed
        .iter()
        .filter(|(_, key)| *key == q)
        .map(|(entry, key)| (*entry, key.clone()))
        .collect();
    if results.is_empty() {
        let tokens: Vec<&str> = q
            .split(' ')
            .map(str::trim)
            .filter(|token| !token.is_empty())
            .collect();
        if tokens.is_empty() {
            return Vec::new();
        }
        results = keyed
            .iter()
            .filter(|(_, key)| tokens.iter().all(|token| key.contains(token)))
            .map(|(entry, key)| (*entry, key.clone()))
            .collect();
        results.sort_by(|(a, ka), (b, kb)| {
            ka.cmp(kb).then_with(|| a.page_url.cmp(&b.page_url))
        });
    } else {
        results.sort_by(|(a, ka), (b, kb)| {
            ka.cmp(kb).then_with(|| a.page_url.cmp(&b.page_url))
        });
    }
    results.truncate(MAX_MATCHES);
    results.into_iter().map(|(entry, _)| entry.clone()).collect()
}

/// Build the search URL for the A–Z catalogue (constant helper mirroring C#).
pub fn all_trainers_url() -> &'static str {
    ALL_TRAINERS_URL
}

#[cfg(test)]
mod tests {
    use super::*;

    const INDEX_HTML: &str = r#"<!DOCTYPE html>
<html><body>
<div class="site">
  <div class="az-listing">
    <div class="letter-section" id="letter-s">
      <h2>S</h2>
      <ul class="az-columns">
        <li><a href="https://flingtrainer.com/trainer/sid-meiers-civilization-vi-trainer/">Sid Meier's Civilization VI</a></li>
        <li><a href="https://flingtrainer.com/trainer/civilization-vi-test-build/">Civilization VI Test Build</a></li>
        <li><a href="https://flingtrainer.com/trainer/portal-2-trainer/">Portal 2 Trainer</a></li>
        <li><a href="https://flingtrainer.com/trainer/12345/">Legacy numeric slug</a></li>
      </ul>
    </div>
    <div class="letter-section" id="letter-t">
      <ul class="az-columns">
        <li><a href="https://flingtrainer.com/trainer/portal-2-trainer/">Portal 2 duplicated</a></li>
      </ul>
    </div>
  </div>
</div>
</body></html>"#;

    fn index() -> Vec<CatalogEntry> {
        parse_index(INDEX_HTML).unwrap()
    }

    #[test]
    fn parses_the_az_listing_structure_and_dedups_urls() {
        let entries = index();
        assert_eq!(4, entries.len());
        assert!(entries.iter().any(|e| e.title == "Sid Meier's Civilization VI"
            && e.slug == "sid-meiers-civilization-vi-trainer"
            && e.page_url == "https://flingtrainer.com/trainer/sid-meiers-civilization-vi-trainer/"));
        assert!(entries.iter().any(|e| e.slug == "12345"));
        assert_eq!(1, entries.iter().filter(|e| e.slug == "portal-2-trainer").count());
    }

    #[test]
    fn exact_normalized_title_ranks_first() {
        let entries = index();
        let by_case = search(&entries, "SID MEIER'S CIVILIZATION VI");
        assert_eq!(1, by_case.len());
        assert_eq!("Sid Meier's Civilization VI", by_case[0].title);

        let by_punctuation = search(&entries, "Sid Meier’s: Civilization VI!");
        assert_eq!(1, by_punctuation.len());
        assert_eq!("Sid Meier's Civilization VI", by_punctuation[0].title);
    }

    #[test]
    fn near_match_titles_fall_back_to_token_matching_in_key_order() {
        let entries = index();
        let results = search(&entries, "civilization vi");
        assert_eq!(2, results.len());
        assert_eq!("Civilization VI Test Build", results[0].title);
        assert_eq!("Sid Meier's Civilization VI", results[1].title);
        assert!(!results.iter().any(|r| r.slug == "portal-2-trainer"));
    }

    #[test]
    fn trailing_trainer_is_stripped_from_title_keys() {
        assert_eq!("portal 2", search_key("Portal 2 Trainer"));
        assert_eq!("portal 2 trainer edition", search_key("Portal 2 Trainer Edition"));
        assert_eq!("trainer portal", search_key("Trainer Portal"));

        let results = search(&index(), "portal 2 trainer");
        assert_eq!(1, results.len());
        assert_eq!("Portal 2 Trainer", results[0].title);
    }

    #[test]
    fn empty_query_returns_no_results() {
        assert!(search(&index(), "").is_empty());
        assert!(search(&index(), "   ").is_empty());
    }

    #[test]
    fn no_match_is_an_ordinary_empty_result_not_a_format_error() {
        assert!(search(&index(), "no such game anywhere").is_empty());
    }

    #[test]
    fn missing_listing_container_is_a_format_error() {
        assert!(parse_index("<html><body><p>maintenance</p></body></html>").is_err());
    }

    #[test]
    fn listing_without_trainer_links_is_a_format_error() {
        assert!(parse_index(
            "<div class=\"az-listing\"><div class=\"letter-section\"></div></div>"
        )
        .is_err());

        assert!(parse_index(
            r#"<div class="az-listing">
              <a href="https://example.com/trainer/not-fling/">External</a>
              <a href="https://flingtrainer.com/trainer/x/?page=2">Query link</a>
            </div>"#
        )
        .is_err());
    }

    #[test]
    fn trainer_url_gate_accepts_only_exact_origin_trainer_pages() {
        let cases = [
            ("https://flingtrainer.com/trainer/some-game/", true),
            ("https://flingtrainer.com/trainer/12345/", true),
            ("https://flingtrainer.com/trainer/under_score/", true),
            ("https://FLINGTRAINER.com/trainer/some-game/", true),
            ("https://flingtrainer.com/trainer/some-game", true),
            ("http://flingtrainer.com/trainer/some-game/", false),
            ("https://flingtrainer.com:8443/trainer/some-game/", false),
            ("https://user@flingtrainer.com/trainer/some-game/", false),
            ("https://flingtrainer.com/trainer/some-game/?q=1", false),
            ("https://flingtrainer.com/trainer/some-game/extra/", false),
            ("https://flingtrainer.com/trainer/", false),
            ("https://flingtrainer.com/trainers/some-game/", false),
            ("https://cdn.flingtrainer.com/trainer/some-game/", false),
            ("https://flingtrainer.com/trainer/has%20space/", false),
            ("/trainer/some-game/", false),
        ];
        for (href, accepted) in cases {
            let result = try_accept_trainer_url(href);
            assert_eq!(accepted, result.is_some(), "href={href}");
            if let Some((page_url, slug)) = result {
                assert_eq!(format!("https://flingtrainer.com/trainer/{slug}/"), page_url);
            }
        }
    }

    #[test]
    fn results_are_capped_at_the_maximum() {
        let entries: Vec<CatalogEntry> = (0..35)
            .map(|i| CatalogEntry {
                title: format!("Test Game {i}"),
                page_url: format!("https://flingtrainer.com/trainer/test-game-{i}/"),
                slug: format!("test-game-{i}"),
            })
            .collect();
        let results = search(&entries, "test game");
        assert_eq!(MAX_MATCHES, results.len());
        assert_eq!(30, results.len());
    }

    #[test]
    fn search_key_collapses_whitespace_and_punctuation() {
        assert_eq!(
            "sid meier s civilization vi",
            search_key("  Sid   Meier's\tCivilization\u{00A0}VI  ")
        );
        assert_eq!("", search_key("   "));
    }

    #[test]
    fn search_key_strips_trademark_symbols_and_preserves_non_latin_letters() {
        assert_eq!("doom eternal", search_key("DOOM® Eternal™"));
        assert_eq!("stray", search_key("Stray™"));
        assert_eq!("黒神話 悟空", search_key("黒神話：悟空"));
    }
}
