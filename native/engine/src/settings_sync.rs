//! The rest of the settings, kept by the engine, and the whole sync JSON
//! (LAN push and WebDAV) with the stable app's rules
//! (lib/data/sync/config_payload.dart).
//!
//! Each section is stored in the Store as the stable app's JSON for it
//! (`settings_get` / `settings_set`), minus its secrets: those stay in the
//! host's credential vault and travel through a `secrets` map whose keys
//! are listed on `SettingsSection`. A merge returns the secrets to save.
use std::collections::HashMap;
use std::sync::Arc;

use serde_json::{json, Map, Value};

use crate::error::EngineError as Error;
use crate::store::Store;
use crate::sync_payload::{sync_merge_servers, sync_servers_payload, ServerMerge};

/// Secret keys in the `secrets` maps:
/// servers `server.<id>`; tmdb `tmdb.apiKey`; danmaku `danmaku.servers`
/// (a JSON array); subtitles `subtitles.osPassword`, `subtitles.assrtToken`;
/// webdav `webdav.password`, `webdav.passphrase`; segments
/// `segments.<provider id>`; ratings `ratings.<provider id>`.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash, uniffi::Enum)]
pub enum SettingsSection {
    Proxy,
    Playback,
    Tmdb,
    Danmaku,
    Subtitles,
    Webdav,
    Segments,
    Ratings,
    /// Kids mode; device-only, never synced.
    Parental,
}

impl SettingsSection {
    fn key(self) -> &'static str {
        match self {
            Self::Proxy => "proxy",
            Self::Playback => "playback",
            Self::Tmdb => "tmdb",
            Self::Danmaku => "danmaku",
            Self::Subtitles => "subtitles",
            Self::Webdav => "webdav",
            Self::Segments => "segments",
            Self::Ratings => "ratings",
            Self::Parental => "parental",
        }
    }

    /// Top-level fields that are secrets (moved to the vault).
    fn secret_fields(self) -> &'static [&'static str] {
        match self {
            Self::Tmdb => &["apiKey"],
            Self::Danmaku => &["servers"],
            Self::Subtitles => &["osPassword", "assrtToken"],
            Self::Webdav => &["password", "passphrase"],
            _ => &[],
        }
    }
}

/// What the person ticks on the sync page.
#[derive(Clone, Copy, Debug, PartialEq, Eq, uniffi::Enum)]
pub enum SyncSection {
    /// 媒体服务器：地址、线路、账号密码
    Servers,
    /// 反向代理与播放 UA
    Network,
    Tmdb,
    /// 弹幕服务器、屏蔽词（显示设置每台设备各自设置）
    Danmaku,
    Segments,
    /// 数据源开关与地址；Key 只在本机允许时一起同步
    Ratings,
    Subtitles,
    Webdav,
}

/// Danmaku fields shared between devices; size, opacity... stay per device.
const DANMAKU_SYNCED: [&str; 6] = [
    "servers",
    "convert",
    "colorMode",
    "blockWords",
    "searchBlockWords",
    "useBuiltin",
];
const RATING_IDS: [&str; 3] = ["omdb", "trakt", "mdblist"];

fn setting_key(section: SettingsSection) -> String {
    format!("config.{}", section.key())
}

fn object(text: Option<String>) -> Map<String, Value> {
    match text.and_then(|t| serde_json::from_str::<Value>(&t).ok()) {
        Some(Value::Object(m)) => m,
        _ => Map::new(),
    }
}

/// Removes secrets: top-level fields and providers' `apiKey`.
fn strip(section: SettingsSection, m: &mut Map<String, Value>) {
    for f in section.secret_fields() {
        m.remove(*f);
    }
    if let Some(Value::Array(list)) = m.get_mut("providers") {
        for p in list.iter_mut().filter_map(Value::as_object_mut) {
            p.remove("apiKey");
        }
    }
}

fn load(store: &Store, section: SettingsSection) -> Result<Map<String, Value>, Error> {
    Ok(object(store.setting(setting_key(section))?))
}

fn save(store: &Store, section: SettingsSection, mut m: Map<String, Value>) -> Result<(), Error> {
    strip(section, &mut m);
    store.set_setting(setting_key(section), Some(Value::Object(m).to_string()))
}

/// The section's JSON (the stable app's shape), without secrets; None if never set.
#[uniffi::export]
pub fn settings_get(store: Arc<Store>, section: SettingsSection) -> Result<Option<String>, Error> {
    store.setting(setting_key(section))
}

/// Saves the section's JSON; secret fields in it are dropped (keep them in the vault).
#[uniffi::export]
pub fn settings_set(
    store: Arc<Store>,
    section: SettingsSection,
    json: String,
) -> Result<(), Error> {
    match serde_json::from_str::<Value>(&json) {
        Ok(Value::Object(m)) => save(&store, section, m),
        _ => Err(Error::InvalidArgument(format!(
            "{} settings must be a JSON object",
            section.key()
        ))),
    }
}

fn secret<'a>(secrets: &'a HashMap<String, String>, key: &str) -> Option<&'a str> {
    secrets
        .get(key)
        .map(String::as_str)
        .filter(|s| !s.is_empty())
}

/// This device's sync JSON for the ticked sections. `from` names the
/// device (「Windows · 书房」). Rating keys go only when this device's
/// ratings settings allow it (`syncKeys`).
#[uniffi::export]
pub fn sync_build_payload(
    store: Arc<Store>,
    sections: Vec<SyncSection>,
    secrets: HashMap<String, String>,
    from: String,
) -> Result<String, Error> {
    let mut p = Map::new();
    p.insert("viora".into(), json!(1));
    p.insert("from".into(), json!(from));
    let has = |s: SyncSection| sections.contains(&s);
    if has(SyncSection::Servers) {
        let passwords: HashMap<String, String> = secrets
            .iter()
            .filter_map(|(k, v)| {
                k.strip_prefix("server.")
                    .map(|id| (id.to_owned(), v.clone()))
            })
            .collect();
        let servers: Value = serde_json::from_str(&sync_servers_payload(store.clone(), passwords)?)
            .map_err(|e| Error::Storage(e.to_string()))?;
        p.insert("servers".into(), servers);
    }
    if has(SyncSection::Network) {
        p.insert(
            "proxy".into(),
            Value::Object(load(&store, SettingsSection::Proxy)?),
        );
        let playback = load(&store, SettingsSection::Playback)?;
        let shared: Map<String, Value> = ["userAgent", "uaForApi", "clientName"]
            .iter()
            .filter_map(|k| playback.get(*k).map(|v| ((*k).to_owned(), v.clone())))
            .collect();
        p.insert("playback".into(), Value::Object(shared));
    }
    if has(SyncSection::Tmdb) {
        let mut m = load(&store, SettingsSection::Tmdb)?;
        m.insert(
            "apiKey".into(),
            json!(secret(&secrets, "tmdb.apiKey").unwrap_or_default()),
        );
        p.insert("tmdb".into(), Value::Object(m));
    }
    if has(SyncSection::Danmaku) {
        let mut m: Map<String, Value> = load(&store, SettingsSection::Danmaku)?
            .into_iter()
            .filter(|(k, _)| DANMAKU_SYNCED.contains(&k.as_str()))
            .collect();
        let servers = secret(&secrets, "danmaku.servers")
            .and_then(|s| serde_json::from_str::<Value>(s).ok())
            .filter(Value::is_array)
            .unwrap_or_else(|| json!([]));
        m.insert("servers".into(), servers);
        p.insert("danmaku".into(), Value::Object(m));
    }
    if has(SyncSection::Subtitles) {
        // Only filled fields: an empty one would clear the other device's.
        let mut m = Map::new();
        let local = load(&store, SettingsSection::Subtitles)?;
        if let Some(u) = local
            .get("osUsername")
            .and_then(Value::as_str)
            .filter(|u| !u.is_empty())
        {
            m.insert("osUsername".into(), json!(u));
        }
        for (field, key) in [
            ("osPassword", "subtitles.osPassword"),
            ("assrtToken", "subtitles.assrtToken"),
        ] {
            if let Some(v) = secret(&secrets, key) {
                m.insert(field.into(), json!(v));
            }
        }
        p.insert("subtitles".into(), Value::Object(m));
    }
    if has(SyncSection::Webdav) {
        let mut m = load(&store, SettingsSection::Webdav)?;
        let configured = m
            .get("url")
            .and_then(Value::as_str)
            .is_some_and(|u| !u.trim().is_empty());
        if configured {
            m.insert(
                "password".into(),
                json!(secret(&secrets, "webdav.password").unwrap_or_default()),
            );
            m.insert(
                "passphrase".into(),
                json!(secret(&secrets, "webdav.passphrase").unwrap_or_default()),
            );
            p.insert("webdav".into(), Value::Object(m));
        }
    }
    if has(SyncSection::Segments) {
        if let Some(raw) = store.setting(setting_key(SettingsSection::Segments))? {
            let settings = object(Some(raw));
            let keys: Map<String, Value> = provider_ids(&settings)
                .into_iter()
                .filter_map(|id| {
                    secret(&secrets, &format!("segments.{id}")).map(|k| (id, json!(k)))
                })
                .collect();
            p.insert(
                "segments".into(),
                json!({"settings": settings, "keys": keys}),
            );
        }
    }
    if has(SyncSection::Ratings) {
        if let Some(raw) = store.setting(setting_key(SettingsSection::Ratings))? {
            let mut settings = object(Some(raw));
            let sync_keys = settings
                .remove("syncKeys")
                .and_then(|v| v.as_bool())
                .unwrap_or(false);
            let mut section = json!({ "settings": settings });
            if sync_keys {
                let keys: Map<String, Value> = RATING_IDS
                    .iter()
                    .filter_map(|id| {
                        secret(&secrets, &format!("ratings.{id}"))
                            .map(|k| ((*id).to_owned(), json!(k)))
                    })
                    .collect();
                section["keys"] = Value::Object(keys);
            }
            p.insert("ratings".into(), section);
        }
    }
    Ok(Value::Object(p).to_string())
}

fn provider_ids(settings: &Map<String, Value>) -> Vec<String> {
    settings
        .get("providers")
        .and_then(Value::as_array)
        .map(|l| {
            l.iter()
                .filter_map(|p| p["id"].as_str().map(str::to_owned))
                .collect()
        })
        .unwrap_or_default()
}

#[derive(Clone, Debug, PartialEq, Eq, uniffi::Record)]
pub struct SyncApplied {
    pub servers: Option<ServerMerge>,
    /// Secrets to put in the vault (an empty value clears one).
    pub secrets: HashMap<String, String>,
    pub changed: Vec<SettingsSection>,
    /// e.g. "新增服务器 2 台、反向代理、TMDB"; empty when nothing came in.
    pub summary: String,
}

fn merge_into(local: &mut Map<String, Value>, incoming: &Map<String, Value>) {
    for (k, v) in incoming {
        local.insert(k.clone(), v.clone());
    }
}

/// Merges a received sync JSON into this device. Servers as in
/// `sync_merge_servers` (passwords from `server.<id>` secrets); the other
/// sections overwrite only the fields they bring. A section that isn't an
/// object, or a payload without `"viora"`, is refused.
#[uniffi::export]
pub fn sync_apply_payload(
    store: Arc<Store>,
    payload: String,
    secrets: HashMap<String, String>,
    replace_servers: bool,
) -> Result<SyncApplied, Error> {
    let p = match serde_json::from_str::<Value>(&payload) {
        Ok(Value::Object(m)) if m.get("viora").is_some_and(Value::is_number) => m,
        _ => return Err(Error::InvalidArgument("不是 Viora 的配置".into())),
    };
    let mut out = SyncApplied {
        servers: None,
        secrets: HashMap::new(),
        changed: vec![],
        summary: String::new(),
    };
    let mut summary: Vec<String> = Vec::new();
    if let Some(servers) = p.get("servers").filter(|s| s.is_array()) {
        let passwords: HashMap<String, String> = secrets
            .iter()
            .filter_map(|(k, v)| {
                k.strip_prefix("server.")
                    .map(|id| (id.to_owned(), v.clone()))
            })
            .collect();
        let merge = sync_merge_servers(
            store.clone(),
            servers.to_string(),
            passwords,
            replace_servers,
        )?;
        for c in &merge.credentials {
            out.secrets
                .insert(format!("server.{}", c.server_id), c.password.clone());
        }
        for id in &merge.removed_ids {
            out.secrets.insert(format!("server.{id}"), String::new());
        }
        if !merge.summary.is_empty() {
            summary.push(merge.summary.clone());
        }
        out.servers = Some(merge);
    }
    let section = |key: &str| -> Result<Option<&Map<String, Value>>, Error> {
        match p.get(key) {
            None | Some(Value::Null) => Ok(None),
            Some(Value::Object(m)) => Ok(Some(m)),
            Some(_) => Err(Error::InvalidArgument(format!("{key} 设置格式错误"))),
        }
    };
    // What each touched section held before, to report only real changes.
    let mut before: Vec<(SettingsSection, Option<String>)> = Vec::new();
    for s in [
        SettingsSection::Proxy,
        SettingsSection::Playback,
        SettingsSection::Tmdb,
        SettingsSection::Webdav,
        SettingsSection::Danmaku,
        SettingsSection::Subtitles,
        SettingsSection::Segments,
        SettingsSection::Ratings,
    ] {
        before.push((s, store.setting(setting_key(s))?));
    }
    let mut plain =
        |s: SettingsSection, _label: &str, incoming: &Map<String, Value>| -> Result<(), Error> {
            let mut local = load(&store, s)?;
            merge_into(&mut local, incoming);
            save(&store, s, local)?;
            out.changed.push(s);
            Ok(())
        };
    if let Some(m) = section("proxy")? {
        plain(SettingsSection::Proxy, "反向代理", m)?;
    }
    if let Some(m) = section("playback")? {
        plain(SettingsSection::Playback, "播放 UA", m)?;
    }
    if let Some(m) = section("tmdb")? {
        if let Some(k) = m.get("apiKey").and_then(Value::as_str) {
            out.secrets.insert("tmdb.apiKey".into(), k.to_owned());
        }
        plain(SettingsSection::Tmdb, "TMDB", m)?;
    }
    if let Some(m) = section("webdav")? {
        for (field, key) in [
            ("password", "webdav.password"),
            ("passphrase", "webdav.passphrase"),
        ] {
            if let Some(v) = m.get(field).and_then(Value::as_str) {
                out.secrets.insert(key.into(), v.to_owned());
            }
        }
        plain(SettingsSection::Webdav, "WebDAV 同步", m)?;
    }
    if let Some(m) = section("danmaku")? {
        // Shared fields only: an old full payload's sizes don't overwrite ours.
        let shared: Map<String, Value> = m
            .iter()
            .filter(|(k, _)| DANMAKU_SYNCED.contains(&k.as_str()))
            .map(|(k, v)| (k.clone(), v.clone()))
            .collect();
        if let Some(servers) = shared.get("servers").filter(|s| s.is_array()) {
            out.secrets
                .insert("danmaku.servers".into(), servers.to_string());
        }
        plain(SettingsSection::Danmaku, "弹幕", &shared)?;
    }
    if let Some(m) = section("subtitles")?.filter(|m| !m.is_empty()) {
        for (field, key) in [
            ("osPassword", "subtitles.osPassword"),
            ("assrtToken", "subtitles.assrtToken"),
        ] {
            if let Some(v) = m.get(field).and_then(Value::as_str) {
                out.secrets.insert(key.into(), v.to_owned());
            }
        }
        plain(SettingsSection::Subtitles, "在线字幕", m)?;
    }
    if let Some(seg) = section("segments")? {
        let keys: Vec<(String, String)> = seg
            .get("keys")
            .and_then(Value::as_object)
            .map(|k| {
                k.iter()
                    .filter_map(|(id, v)| {
                        v.as_str()
                            .map(str::trim)
                            .filter(|v| !v.is_empty())
                            .map(|v| (id.clone(), v.to_owned()))
                    })
                    .collect()
            })
            .unwrap_or_default();
        let incoming = seg.get("settings").and_then(Value::as_object);
        if !keys.is_empty() || incoming.is_some() {
            let mut settings = incoming
                .cloned()
                .unwrap_or(load(&store, SettingsSection::Segments)?);
            // A provider whose key came in is switched on.
            if let Some(Value::Array(list)) = settings.get_mut("providers") {
                for p in list.iter_mut().filter_map(Value::as_object_mut) {
                    let id = p
                        .get("id")
                        .and_then(Value::as_str)
                        .unwrap_or_default()
                        .to_owned();
                    if keys.iter().any(|(k, _)| *k == id) {
                        p.insert("enabled".into(), json!(true));
                    }
                }
            }
            for (id, k) in keys {
                out.secrets.insert(format!("segments.{id}"), k);
            }
            save(&store, SettingsSection::Segments, settings)?;
            out.changed.push(SettingsSection::Segments);
        }
    }
    if let Some(r) = section("ratings")? {
        let mut keys: Vec<(String, String)> = Vec::new();
        if let Some(k) = r.get("keys").and_then(Value::as_object) {
            for id in RATING_IDS {
                if let Some(v) = k.get(id).and_then(Value::as_str) {
                    let provider = match id {
                        "omdb" => crate::ratings::RatingProviderId::Omdb,
                        "trakt" => crate::ratings::RatingProviderId::Trakt,
                        _ => crate::ratings::RatingProviderId::Mdblist,
                    };
                    // An explicit empty key clears; anything else must be a key.
                    let key = if v.trim().is_empty() {
                        String::new()
                    } else {
                        crate::ratings::rating_normalize_key(provider, v.to_owned())?
                    };
                    keys.push((id.to_owned(), key));
                }
            }
        }
        let incoming = match r.get("settings") {
            None | Some(Value::Null) => None,
            Some(Value::Object(m)) => Some(m.clone()),
            Some(_) => return Err(Error::InvalidArgument("外部评分设置格式错误".into())),
        };
        if !keys.is_empty() || incoming.is_some() {
            let local = load(&store, SettingsSection::Ratings)?;
            let had_settings = incoming.is_some();
            let mut settings = incoming.unwrap_or_else(|| local.clone());
            // Permission to export keys is ours, never granted by a peer.
            settings.insert(
                "syncKeys".into(),
                local.get("syncKeys").cloned().unwrap_or(json!(false)),
            );
            if !had_settings {
                if let Some(Value::Array(list)) = settings.get_mut("providers") {
                    for p in list.iter_mut().filter_map(Value::as_object_mut) {
                        let id = p
                            .get("id")
                            .and_then(Value::as_str)
                            .unwrap_or_default()
                            .to_owned();
                        if let Some((_, k)) = keys.iter().find(|(i, _)| *i == id) {
                            p.insert("enabled".into(), json!(!k.is_empty()));
                        }
                    }
                }
            }
            for (id, k) in keys {
                out.secrets.insert(format!("ratings.{id}"), k);
            }
            save(&store, SettingsSection::Ratings, settings)?;
            out.changed.push(SettingsSection::Ratings);
        }
    }
    // Keep only secrets that differ from the vault (an empty one clears an existing entry).
    out.secrets.retain(|k, v| match secrets.get(k) {
        Some(old) => old != v,
        None => !v.is_empty() && v != "[]",
    });
    let secret_prefix = |s: SettingsSection| match s {
        SettingsSection::Tmdb => "tmdb.",
        SettingsSection::Webdav => "webdav.",
        SettingsSection::Danmaku => "danmaku.",
        SettingsSection::Subtitles => "subtitles.",
        SettingsSection::Segments => "segments.",
        SettingsSection::Ratings => "ratings.",
        _ => "\0",
    };
    let mut changed = Vec::new();
    for s in std::mem::take(&mut out.changed) {
        let was = before
            .iter()
            .find(|(b, _)| *b == s)
            .and_then(|(_, v)| v.clone());
        let stored = store.setting(setting_key(s))?;
        let same = match (&was, &stored) {
            (Some(a), Some(b)) => object(Some(a.clone())) == object(Some(b.clone())),
            (None, Some(b)) => object(Some(b.clone())).is_empty(),
            (a, b) => a == b,
        };
        let secret_changed = out.secrets.keys().any(|k| k.starts_with(secret_prefix(s)));
        if !same || secret_changed {
            summary.push(label(s).to_owned());
            changed.push(s);
        } else if was.is_none() {
            // Nothing new: don't leave an empty section behind where there was none.
            store.set_setting(setting_key(s), None)?;
        }
    }
    out.changed = changed;
    out.summary = summary.join("、");
    Ok(out)
}

fn label(s: SettingsSection) -> &'static str {
    match s {
        SettingsSection::Proxy => "反向代理",
        SettingsSection::Playback => "播放 UA",
        SettingsSection::Tmdb => "TMDB",
        SettingsSection::Danmaku => "弹幕",
        SettingsSection::Subtitles => "在线字幕",
        SettingsSection::Webdav => "WebDAV 同步",
        SettingsSection::Segments => "片头片尾",
        SettingsSection::Ratings => "外部评分",
        SettingsSection::Parental => "儿童模式",
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn secrets(pairs: &[(&str, &str)]) -> HashMap<String, String> {
        pairs
            .iter()
            .map(|(k, v)| ((*k).to_owned(), (*v).to_owned()))
            .collect()
    }

    #[test]
    fn secrets_never_reach_the_store_but_travel_in_the_payload() {
        let store = Store::in_memory().unwrap();
        settings_set(store.clone(), SettingsSection::Webdav,
            json!({"url": "https://dav", "username": "me", "password": "pw", "path": "Viora/x.json"}).to_string()).unwrap();
        settings_set(store.clone(), SettingsSection::Ratings,
            json!({"providers": [{"id": "omdb", "enabled": true, "baseUrl": "", "apiKey": "leak"}], "useProxy": false, "syncKeys": true}).to_string()).unwrap();
        let stored = settings_get(store.clone(), SettingsSection::Webdav)
            .unwrap()
            .unwrap();
        assert!(!stored.contains("pw"));
        assert!(!settings_get(store.clone(), SettingsSection::Ratings)
            .unwrap()
            .unwrap()
            .contains("leak"));
        let payload = sync_build_payload(
            store,
            vec![SyncSection::Webdav, SyncSection::Ratings],
            secrets(&[("webdav.password", "pw"), ("ratings.omdb", "k1")]),
            "电视".into(),
        )
        .unwrap();
        let v: Value = serde_json::from_str(&payload).unwrap();
        assert_eq!(v["webdav"]["password"], "pw");
        assert_eq!(v["ratings"]["keys"]["omdb"], "k1");
        assert!(v["ratings"]["settings"].get("syncKeys").is_none());
    }

    #[test]
    fn apply_merges_fields_keeps_local_sync_permission_and_returns_secrets() {
        let store = Store::in_memory().unwrap();
        settings_set(
            store.clone(),
            SettingsSection::Danmaku,
            json!({"fontSize": 30, "convert": "none"}).to_string(),
        )
        .unwrap();
        settings_set(store.clone(), SettingsSection::Ratings,
            json!({"providers": [{"id": "trakt", "enabled": false, "baseUrl": ""}], "syncKeys": false}).to_string()).unwrap();
        let payload = json!({
            "viora": 1,
            "proxy": {"baseUrl": "https://p"},
            "danmaku": {"fontSize": 99, "convert": "t2s", "servers": ["https://d/tok"]},
            "subtitles": {"assrtToken": "at"},
            "ratings": {"keys": {"trakt": "id1"}},
            "segments": {"keys": {"theintrodb": " k "}},
        })
        .to_string();
        let applied = sync_apply_payload(store.clone(), payload, HashMap::new(), false).unwrap();
        assert_eq!(
            applied.summary,
            "反向代理、弹幕、在线字幕、片头片尾、外部评分"
        );
        let danmaku: Value = serde_json::from_str(
            &settings_get(store.clone(), SettingsSection::Danmaku)
                .unwrap()
                .unwrap(),
        )
        .unwrap();
        assert_eq!(
            (danmaku["fontSize"].as_i64(), danmaku["convert"].as_str()),
            (Some(30), Some("t2s"))
        );
        assert!(danmaku.get("servers").is_none());
        assert_eq!(applied.secrets["danmaku.servers"], "[\"https://d/tok\"]");
        assert_eq!(applied.secrets["subtitles.assrtToken"], "at");
        assert_eq!(applied.secrets["segments.theintrodb"], "k");
        let ratings: Value = serde_json::from_str(
            &settings_get(store, SettingsSection::Ratings)
                .unwrap()
                .unwrap(),
        )
        .unwrap();
        assert_eq!(ratings["providers"][0]["enabled"], true);
        assert_eq!(ratings["syncKeys"], false);
        assert!(sync_apply_payload(
            Store::in_memory().unwrap(),
            "{}".into(),
            HashMap::new(),
            false
        )
        .is_err());
    }

    #[test]
    fn only_real_changes_are_reported() {
        let a = Store::in_memory().unwrap();
        let b = Store::in_memory().unwrap();
        // A fresh device sends empty sections; nothing changes on the other one.
        let empty = sync_build_payload(
            a.clone(),
            vec![
                SyncSection::Network,
                SyncSection::Tmdb,
                SyncSection::Danmaku,
            ],
            HashMap::new(),
            "A".into(),
        )
        .unwrap();
        let applied = sync_apply_payload(b.clone(), empty, HashMap::new(), false).unwrap();
        assert_eq!(
            (
                applied.summary.as_str(),
                applied.changed.len(),
                applied.secrets.len()
            ),
            ("", 0, 0)
        );
        assert!(settings_get(b.clone(), SettingsSection::Proxy)
            .unwrap()
            .is_none());
        // A real change is reported once, then not again.
        settings_set(
            a.clone(),
            SettingsSection::Tmdb,
            json!({"language": "zh-CN"}).to_string(),
        )
        .unwrap();
        let p = sync_build_payload(
            a.clone(),
            vec![SyncSection::Tmdb],
            secrets(&[("tmdb.apiKey", "k")]),
            "A".into(),
        )
        .unwrap();
        let first = sync_apply_payload(b.clone(), p.clone(), HashMap::new(), false).unwrap();
        assert_eq!(first.summary, "TMDB");
        let again =
            sync_apply_payload(b.clone(), p, secrets(&[("tmdb.apiKey", "k")]), false).unwrap();
        assert_eq!(again.summary, "");
    }
}
