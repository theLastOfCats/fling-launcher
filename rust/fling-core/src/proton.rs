//! Port of `FlingLauncher.Core/Services/ProtonRuntime.cs`: reads Wine registry readiness from
//! `system.reg` for .NET Framework 4.8+ and VC++ 2022 redistributables (x64 native + x86 under
//! Wow6432Node). Read-only; never installs.

use std::collections::HashMap;
use std::fmt;
use std::path::Path;

use crate::proc;

/// Error type for fallible operations in this module (registry evaluation itself reports
/// unreadable/unsupported registries as [`RuntimeStatus::unknown`], never as an error).
#[derive(Debug)]
pub enum Error {
    Io(std::io::Error),
}

impl fmt::Display for Error {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Error::Io(e) => write!(f, "{e}"),
        }
    }
}

impl std::error::Error for Error {}

impl From<std::io::Error> for Error {
    fn from(value: std::io::Error) -> Self {
        Error::Io(value)
    }
}

/// Runtime readiness verdict for a Wine prefix.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct RuntimeStatus {
    pub dotnet_ready: bool,
    pub vc_ready: bool,
    pub missing: Vec<String>,
    /// Unreadable/unsupported registry or absent prefix: unknown, never "permission to install".
    pub unknown: bool,
    pub unknown_reason: Option<String>,
}

impl RuntimeStatus {
    pub fn ready(&self) -> bool {
        !self.unknown && self.dotnet_ready && self.vc_ready
    }
}

const MIN_DOTNET_RELEASE: u32 = 528040; // .NET 4.8

const NET_NATIVE: &str = r"Software\Microsoft\NET Framework Setup\NDP\v4\Full";
const NET_WOW: &str = r"Software\Wow6432Node\Microsoft\NET Framework Setup\NDP\v4\Full";
const VC_X64: &str = r"Software\Microsoft\VisualStudio\14.0\VC\Runtimes\x64";
const VC_X86: &str = r"Software\Wow6432Node\Microsoft\VisualStudio\14.0\VC\Runtimes\x86";

fn unknown(reason: impl Into<String>) -> RuntimeStatus {
    RuntimeStatus {
        unknown: true,
        unknown_reason: Some(reason.into()),
        ..RuntimeStatus::default()
    }
}

/// Streams `system.reg` once and evaluates runtime keys. Rejects unreadable/unsupported
/// registries as Unknown rather than implying anything is installed.
pub fn read_runtime_status(pfx: &str) -> RuntimeStatus {
    let canonical = match proc::canonical(pfx) {
        Some(c) => c,
        None => return unknown(format!("No system.reg under '{pfx}'.")),
    };
    let system_reg = Path::new(&canonical).join("system.reg");
    if !system_reg.is_file() {
        return unknown(format!("No system.reg under '{pfx}'."));
    }
    // A local prefix carries pfx -> . (resolving to itself); a Steam compatdata prefix IS the
    // pfx directory itself with no inner entry. Any inner pfx that does not resolve back to
    // this directory means the argument is not the canonical prefix.
    let inner_pfx = Path::new(&canonical).join("pfx");
    if inner_pfx.exists() {
        // Resolve symlinks (a local prefix's pfx -> .) before comparing canonical paths.
        let resolved = std::fs::canonicalize(&inner_pfx)
            .ok()
            .map(|p| p.to_string_lossy().into_owned())
            .and_then(|p| proc::canonical(&p));
        if resolved.as_deref() != Some(canonical.as_str()) {
            return unknown(format!(
                "'{pfx}' is not the canonical prefix (inner pfx points elsewhere)."
            ));
        }
    }
    let bytes = match std::fs::read(&system_reg) {
        Ok(b) => b,
        Err(e) => {
            return unknown(format!(
                "Cannot read {}: {e}",
                system_reg.to_string_lossy()
            ))
        }
    };
    let text = String::from_utf8_lossy(&bytes);
    let text = text.strip_prefix('\u{feff}').unwrap_or(&text);
    evaluate_registry(text)
}

/// Wine escapes backslashes in section paths; the section text holds literal `\\` per Wine's
/// escaping.
fn unescape_reg_path(section: &str) -> String {
    let mut out = String::with_capacity(section.len());
    let mut chars = section.chars().peekable();
    while let Some(c) = chars.next() {
        if c == '\\' && chars.peek() == Some(&'\\') {
            out.push('\\');
            chars.next();
        } else {
            out.push(c);
        }
    }
    out
}

#[derive(Debug, Default)]
struct RegSection {
    values: HashMap<String, u32>,
}

impl RegSection {
    fn set(&mut self, name: &str, value: u32) {
        self.values.insert(name.to_ascii_lowercase(), value);
    }

    fn get(&self, name: &str) -> Option<u32> {
        self.values.get(&name.to_ascii_lowercase()).copied()
    }

    fn has(&self, name: &str, value: u32) -> bool {
        self.get(name) == Some(value)
    }

    fn at_least(&self, name: &str, value: u32) -> bool {
        self.get(name).is_some_and(|v| v >= value)
    }
}

fn wanted_index(key: &str) -> Option<usize> {
    const WANTED: [&str; 4] = [NET_NATIVE, NET_WOW, VC_X64, VC_X86];
    WANTED
        .iter()
        .position(|wanted| wanted.eq_ignore_ascii_case(key))
}

/// Evaluates the text of a Wine v2 `system.reg` file. A malformed header, wrong architecture or
/// unsupported registry yields an Unknown status; a readable registry reports exact missing
/// runtime keys.
pub fn evaluate_registry(text: &str) -> RuntimeStatus {
    let mut lines = text.lines();
    let first = lines.next().unwrap_or("");
    if !first.starts_with("WINE REGISTRY Version 2") {
        return unknown("Not a Wine v2 registry file.");
    }
    // #arch line: win64 required. Tolerates missing (older Wine omitted it) only when version line says win64.
    let mut arch = String::new();
    if let Some(line) = lines.next() {
        if let Some(rest) = line.strip_prefix("#arch=") {
            arch = rest.to_string();
        }
    }
    if arch != "win64" && !arch.is_empty() {
        return unknown(format!("Registry arch '{arch}' is not win64."));
    }

    // The exact sections whose quoted dword values we need, keyed case-insensitively.
    let mut wanted: [RegSection; 4] = Default::default();
    let mut current: Option<usize> = None;

    for line in lines {
        if line.is_empty() {
            continue;
        }
        if let Some(rest) = line.strip_prefix('[') {
            if let Some(end) = rest.find(']') {
                // The optional "#time"/timestamp suffix sits AFTER the ']' in Wine's format, so the
                // bracketed section itself needs no trimming.
                let key = unescape_reg_path(&rest[..end]);
                current = wanted_index(&key);
            } else {
                current = None;
            }
            continue;
        }
        let Some(idx) = current else { continue };
        // Only quoted "Name"=dword:XXXXXXXX values matter.
        if let Some(after_open) = line.strip_prefix('"') {
            let Some(quote) = after_open.find('"') else {
                continue;
            };
            let name = &after_open[..quote];
            let rest = line[1 + quote + 1..].trim_start();
            let Some(hex) = rest.strip_prefix("=dword:") else {
                continue;
            };
            let hex = hex.trim();
            if let Ok(value) = u32::from_str_radix(hex, 16) {
                wanted[idx].set(name, value);
            }
        }
    }

    let mut missing: Vec<String> = Vec::new();
    let net_native = &wanted[0];
    let net_wow = &wanted[1];
    if !net_native.has("Install", 1) || !net_native.at_least("Release", MIN_DOTNET_RELEASE) {
        missing.push(".NET 4.8".to_string());
    }
    if !net_wow.has("Install", 1) || !net_wow.at_least("Release", MIN_DOTNET_RELEASE) {
        missing.push(".NET 4.8 (32-bit)".to_string());
    }

    let vc_x64 = &wanted[2];
    let vc_x86 = &wanted[3];
    if !vc_x64.has("Installed", 1) || !vc_x64.at_least("Minor", 30) {
        missing.push("VC++ 2022 x64".to_string());
    }
    if !vc_x86.has("Installed", 1) || !vc_x86.at_least("Minor", 30) {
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

#[cfg(test)]
mod tests {
    use super::*;

    const HEADER: &str = "WINE REGISTRY Version 2\n#arch=win64\n";

    fn reg(body: &str) -> String {
        format!("{HEADER}{body}")
    }

    const NET_READY: &str = r#"
[Software\Microsoft\NET Framework Setup\NDP\v4\Full] 1788449696
"Install"=dword:00000001
"Release"=dword:00080eb1

[Software\Wow6432Node\Microsoft\NET Framework Setup\NDP\v4\Full] 1788449696
"Install"=dword:00000001
"Release"=dword:00080eb1

"#;

    const VC_READY: &str = r#"
[Software\Microsoft\VisualStudio\14.0\VC\Runtimes\x64] 1795706923
"Installed"=dword:00000001
"Major"=dword:0000000e
"Minor"=dword:00000034

[Software\Wow6432Node\Microsoft\VisualStudio\14.0\VC\Runtimes\x86] 1788449445
"Installed"=dword:00000001
"Major"=dword:0000000e
"Minor"=dword:0000002c

"#;

    #[test]
    fn ready_registry_passes() {
        let status = evaluate_registry(&reg(&format!("{NET_READY}{VC_READY}")));
        assert!(status.ready(), "{:?}", status.missing);
        assert!(status.missing.is_empty());
    }

    #[test]
    fn missing_x86_vc_reports() {
        let only_x64 = r#"
[Software\Microsoft\VisualStudio\14.0\VC\Runtimes\x64] 1795706923
"Installed"=dword:00000001
"Major"=dword:0000000e
"Minor"=dword:00000034

"#;
        let status = evaluate_registry(&reg(&format!("{NET_READY}{only_x64}")));
        assert!(!status.vc_ready);
        assert_eq!(status.missing, vec!["VC++ 2022 x86"]);
        assert!(status.dotnet_ready);
    }

    #[test]
    fn missing_dotnet_reports() {
        let old_net = r#"
[Software\Microsoft\NET Framework Setup\NDP\v4\Full] 1
"Install"=dword:00000001
"Release"=dword:0004bb2b

[Software\Wow6432Node\Microsoft\NET Framework Setup\NDP\v4\Full] 1
"Install"=dword:00000001
"Release"=dword:0004bb2b

"#;
        let status = evaluate_registry(&reg(&format!("{old_net}{VC_READY}")));
        assert!(!status.dotnet_ready);
        assert_eq!(status.missing, vec![".NET 4.8", ".NET 4.8 (32-bit)"]);
        assert!(status.vc_ready);
    }

    #[test]
    fn wrong_arch_is_unknown() {
        let status = evaluate_registry("WINE REGISTRY Version 2\n#arch=win32\n");
        assert!(status.unknown);
        assert!(!status.ready());
    }

    #[test]
    fn non_registry_is_unknown() {
        let status = evaluate_registry("garbage");
        assert!(status.unknown);
    }

    #[test]
    fn section_paths_match_case_insensitively() {
        let odd_case = r#"
[software\microsoft\NET Framework Setup\NDP\v4\Full] 1
"Install"=dword:00000001
"Release"=dword:00080eb1

[SOFTWARE\Wow6432Node\Microsoft\NET Framework Setup\NDP\v4\Full] 1
"Install"=dword:00000001
"Release"=dword:00080eb1

[Software\Microsoft\VisualStudio\14.0\VC\Runtimes\X64] 1
"Installed"=dword:00000001
"Major"=dword:0000000e
"Minor"=dword:00000034

[Software\Wow6432Node\Microsoft\VisualStudio\14.0\VC\Runtimes\X86] 1
"Installed"=dword:00000001
"Major"=dword:0000000e
"Minor"=dword:00000034

"#;
        let status = evaluate_registry(&reg(odd_case));
        assert!(status.ready());
    }

    #[test]
    fn escaped_backslash_section_paths_are_unescaped() {
        let doubled = r#"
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
        let status = evaluate_registry(&reg(doubled));
        assert!(status.ready(), "{:?}", status.missing);
    }

    #[test]
    fn read_runtime_status_rejects_missing_prefix() {
        let status = read_runtime_status("/nonexistent-prefix");
        assert!(status.unknown);
    }

    #[test]
    fn read_runtime_status_reads_a_local_prefix_with_self_symlink() {
        use std::sync::atomic::{AtomicU64, Ordering};
        static NEXT: AtomicU64 = AtomicU64::new(0);
        let n = NEXT.fetch_add(1, Ordering::Relaxed);
        let root = std::env::temp_dir().join(format!(
            "flingtests-proton-{}-{n}",
            std::process::id()
        ));
        std::fs::create_dir_all(&root).unwrap();
        std::fs::write(root.join("system.reg"), reg(&format!("{NET_READY}{VC_READY}"))).unwrap();
        #[cfg(unix)]
        std::os::unix::fs::symlink(".", root.join("pfx")).unwrap();
        let status = read_runtime_status(&root.to_string_lossy());
        let _ = std::fs::remove_dir_all(&root);
        assert!(!status.unknown, "{:?}", status.unknown_reason);
        assert!(status.ready(), "{:?}", status.missing);
    }
}

#[cfg(test)]
mod gate_vectors {
    use super::*;

    #[test]
    fn registry_eval_vectors_match_the_csharp_gates() {
        let path = std::path::Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../tests-vectors/registry-eval.json");
        let text = std::fs::read_to_string(&path).expect("registry-eval.json must exist");
        let doc: serde_json::Value =
            serde_json::from_str(&text).expect("registry-eval.json parses");
        let cases = doc["cases"].as_array().expect("cases array");
        assert!(!cases.is_empty());
        for case in cases {
            let name = case["name"].as_str().unwrap_or("?");
            let registry = case["registry"].as_str().unwrap();
            let status = evaluate_registry(registry);
            assert_eq!(
                status.dotnet_ready,
                case["dotnet_ready"].as_bool().unwrap(),
                "{name}"
            );
            assert_eq!(status.vc_ready, case["vc_ready"].as_bool().unwrap(), "{name}");
            assert_eq!(status.unknown, case["unknown"].as_bool().unwrap(), "{name}");
            let expected: Vec<String> = case["missing"]
                .as_array()
                .unwrap()
                .iter()
                .map(|m| m.as_str().unwrap().to_string())
                .collect();
            assert_eq!(status.missing, expected, "{name}");
        }
    }
}
