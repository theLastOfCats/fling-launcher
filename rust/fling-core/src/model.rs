//! Data model ported from `FlingLauncher.Core/Services/Library.cs`.
//!
//! JSON shapes mirror the C# source-generated serializer (`FlingJsonContext`): default
//! `System.Text.Json` property naming with no policy, i.e. PascalCase keys, indented output.

use serde::{Deserialize, Serialize};
use std::path::Path;

/// Canonical hyphenated lowercase empty GUID, matching C# `Guid.Empty.ToString()`.
pub const EMPTY_GUID: &str = "00000000-0000-0000-0000-000000000000";

/// True when a GUID string represents C# `Guid.Empty` (blank or the all-zero canonical form).
pub fn is_empty_guid(id: &str) -> bool {
    let trimmed = id.trim();
    trimmed.is_empty() || trimmed == EMPTY_GUID
}

/// Which library row a feature addresses. Disk keys: steam-<appid>, local-<guid>, faugus-<gameid>.
///
/// The untagged representation mirrors the C# record properties (`AppId`, `Id`, `GameId`...)
/// so a serialized `GameId` has the same shape as the derived records under System.Text.Json.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(untagged)]
pub enum GameId {
    Steam {
        #[serde(rename = "AppId")]
        app_id: u32,
    },
    Local {
        #[serde(rename = "Id")]
        id: String,
    },
    Faugus {
        #[serde(rename = "GameId")]
        game_id: String,
        #[serde(rename = "Title")]
        title: String,
        #[serde(rename = "Path")]
        path: String,
        #[serde(rename = "Prefix")]
        prefix: String,
        #[serde(rename = "DisableUmu")]
        disable_umu: bool,
    },
}

impl GameId {
    /// Stable disk key used for hidden-game lists and per-game data buckets.
    pub fn disk_key(&self) -> String {
        match self {
            GameId::Steam { app_id } => format!("steam-{app_id}"),
            GameId::Local { id } => format!("local-{id}"),
            GameId::Faugus { game_id, .. } => format!("faugus-{game_id}"),
        }
    }
}

/// One named prefix + Proton pairing that local games can share.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct PrefixProfile {
    pub id: String,
    pub label: String,
    /// Absolute Wine prefix directory (the one holding drive_c/system.reg/pfx).
    pub prefix_root: String,
    /// Absolute installed Proton directory (holding the executable `proton`), "" until chosen.
    pub proton_dir: String,
    /// True when the app owns the prefix path ($XDG_DATA_HOME/fling-launcher/prefixes/<id>).
    #[serde(default)]
    pub owned: bool,
}

/// A manually registered game (native exe path), optionally with a different running exe for launcher stubs.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct LocalGame {
    pub id: String,
    pub name: String,
    pub game_exe: String,
    /// Launcher stub that ends up running the game; defaults to GameExe when empty.
    #[serde(default)]
    pub running_exe: String,
    pub profile_id: String,
}

/// A Steam entry resolved from an appmanifest. Compatdata is the game's standard prefix.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct SteamGame {
    pub app_id: u32,
    pub name: String,
    /// Absolute install directory (steamapps/common/<installdir>).
    pub install_dir: String,
    /// Absolute Steam client root used to discover this entry.
    pub steam_root: String,
    /// Absolute expected compatdata prefix; never substituted.
    pub compat_data: String,
}

impl SteamGame {
    /// The Wine prefix inside compatdata: the directory with system.reg/pfx semantics.
    pub fn wine_prefix(&self) -> String {
        Path::new(&self.compat_data)
            .join("pfx")
            .to_string_lossy()
            .into_owned()
    }
}

/// The on-disk library: profiles and manually registered local games. Steam/Faugus entries are derived.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct LibraryStore {
    #[serde(default = "default_version")]
    pub version: i32,
    #[serde(default)]
    pub profiles: Vec<PrefixProfile>,
    #[serde(default)]
    pub local_games: Vec<LocalGame>,
    /// Disk keys of library rows hidden from the rail (can be shown and unhidden).
    #[serde(default)]
    pub hidden_game_keys: Vec<String>,
}

fn default_version() -> i32 {
    1
}

impl Default for LibraryStore {
    fn default() -> Self {
        Self {
            version: default_version(),
            profiles: Vec::new(),
            local_games: Vec::new(),
            hidden_game_keys: Vec::new(),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn disk_keys_follow_the_documented_shape() {
        assert_eq!(
            GameId::Steam { app_id: 289070 }.disk_key(),
            "steam-289070"
        );
        assert_eq!(
            GameId::Local {
                id: "00000000-0000-0000-0000-000000000000".into()
            }
            .disk_key(),
            "local-00000000-0000-0000-0000-000000000000"
        );
        assert_eq!(
            GameId::Faugus {
                game_id: "civ".into(),
                title: "Civilization VI".into(),
                path: "/g.exe".into(),
                prefix: "/p".into(),
                disable_umu: false,
            }
            .disk_key(),
            "faugus-civ"
        );
    }

    #[test]
    fn game_id_roundtrips_csharp_property_shapes() {
        let steam = GameId::Steam { app_id: 1332010 };
        let value = serde_json::to_value(&steam).unwrap();
        assert_eq!(value, json!({ "AppId": 1332010 }));
        assert_eq!(serde_json::from_value::<GameId>(value).unwrap(), steam);

        let local = GameId::Local {
            id: "11111111-2222-3333-4444-555555555555".into(),
        };
        let value = serde_json::to_value(&local).unwrap();
        assert_eq!(value, json!({ "Id": "11111111-2222-3333-4444-555555555555" }));
        assert_eq!(serde_json::from_value::<GameId>(value).unwrap(), local);

        let faugus = GameId::Faugus {
            game_id: "civ".into(),
            title: "Civilization VI".into(),
            path: "/g.exe".into(),
            prefix: "/p".into(),
            disable_umu: true,
        };
        let value = serde_json::to_value(&faugus).unwrap();
        assert_eq!(
            value,
            json!({
                "GameId": "civ",
                "Title": "Civilization VI",
                "Path": "/g.exe",
                "Prefix": "/p",
                "DisableUmu": true,
            })
        );
        assert_eq!(serde_json::from_value::<GameId>(value).unwrap(), faugus);
    }

    #[test]
    fn empty_guid_matches_csharp_guid_empty() {
        assert!(is_empty_guid(EMPTY_GUID));
        assert!(is_empty_guid(""));
        assert!(!is_empty_guid("11111111-2222-3333-4444-555555555555"));
    }

    #[test]
    fn library_store_json_matches_csharp_keys_and_defaults() {
        let store = LibraryStore::default();
        assert_eq!(store.version, 1);
        let value = serde_json::to_value(&store).unwrap();
        assert_eq!(
            value,
            json!({
                "Version": 1,
                "Profiles": [],
                "LocalGames": [],
                "HiddenGameKeys": [],
            })
        );

        let parsed: LibraryStore = serde_json::from_str(
            r#"{"Version":1,"Profiles":[{"Id":"p","Label":"L","PrefixRoot":"/root","ProtonDir":"","Owned":true}],"LocalGames":[{"Id":"g","Name":"Game","GameExe":"/g.exe","ProfileId":"p"}],"HiddenGameKeys":["steam-1"]}"#,
        )
        .unwrap();
        assert_eq!(parsed.profiles.len(), 1);
        assert!(parsed.profiles[0].owned);
        assert_eq!(parsed.local_games[0].running_exe, "");
        assert_eq!(parsed.hidden_game_keys, vec!["steam-1".to_string()]);
    }

    #[test]
    fn missing_store_fields_use_csharp_defaults() {
        let parsed: LibraryStore = serde_json::from_str("{}").unwrap();
        assert_eq!(parsed, LibraryStore::default());
    }

    #[test]
    fn steam_game_wine_prefix_combines_compatdata_and_pfx() {
        let game = SteamGame {
            app_id: 620,
            name: "Portal 2".into(),
            install_dir: "/steam/steamapps/common/Portal 2".into(),
            steam_root: "/steam".into(),
            compat_data: "/steam/steamapps/compatdata/620".into(),
        };
        assert_eq!(
            game.wine_prefix(),
            "/steam/steamapps/compatdata/620/pfx"
        );
    }
}
