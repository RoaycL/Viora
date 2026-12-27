//! Reading the stable (Flutter) app's saved data, for a one-time import.
//! Formats: lib/data/config/app_config.dart, config_store.dart,
//! lib/data/history/play_history.dart, pending_reports.dart.
use std::collections::HashMap;

use serde_json::Value;

use crate::models::ServerKind;
use crate::net::{json_i32, json_str};
use crate::store::{LegacySecret, PendingReport, ServerRecord};
use crate::time::parse_iso_ms;

/// Strings and update switches, without the legacy `flutter.` prefix.
/// Windows stores a JSON object. Android uses XML strings and boolean attributes.
pub fn read_prefs(contents: &str) -> Option<HashMap<String, String>> {
    let text = contents.trim_start_matches('\u{feff}').trim();
    let strip = |k: &str| k.strip_prefix("flutter.").unwrap_or(k).to_owned();
    if text.starts_with('{') {
        let Value::Object(map) = serde_json::from_str(text).ok()? else {
            return None;
        };
        return Some(
            map.into_iter()
                .filter_map(|(k, v)| {
                    let name = strip(&k);
                    match v {
                        Value::String(s) => Some((name, s)),
                        Value::Bool(b) if name.starts_with("update.") => {
                            Some((name, b.to_string()))
                        }
                        _ => None,
                    }
                })
                .collect(),
        );
    }
    if !(text.starts_with("<map") || text.starts_with("<?xml"))
        || !(text.ends_with("</map>") || text.ends_with("<map />") || text.ends_with("<map/>"))
    {
        return None;
    }
    let mut out = HashMap::new();
    let mut rest = text;
    while let Some(start) = rest.find("<string ") {
        rest = &rest[start + 8..];
        let close = rest.find('>')?;
        let attrs = &rest[..close];
        if attrs.ends_with('/') {
            // <string name="x" /> is an empty string
            if let Some(name) = attr(attrs, "name") {
                out.insert(strip(&name), String::new());
            }
            rest = &rest[close + 1..];
            continue;
        }
        let end = rest.find("</string>")?;
        if let Some(name) = attr(attrs, "name") {
            out.insert(strip(&name), unescape(&rest[close + 1..end]));
        }
        rest = &rest[end + 9..];
    }
    for tag in text.split("<boolean ").skip(1) {
        let (attrs, _) = tag.split_once('>')?;
        if let (Some(name), Some(value)) = (attr(attrs, "name"), attr(attrs, "value")) {
            let name = strip(&name);
            if name.starts_with("update.") {
                out.insert(name, value);
            }
        }
    }
    Some(out)
}

/// Old clients kept these outside the server config. Preserve explicit opt-outs:
/// an absent auto-check preference defaults to enabled on both native clients.
pub fn update_settings(prefs: &HashMap<String, String>) -> Vec<(String, String)> {
    let mut settings = Vec::new();
    for (old, new) in [
        ("update.autoCheck", "local.auto_update"),
        ("update.useProxy", "local.update_proxy"),
        ("update.includePrerelease", "update.include_beta"),
    ] {
        if let Some(value) = prefs.get(old).and_then(|v| v.parse::<bool>().ok()) {
            settings.push((new.to_owned(), u8::from(value).to_string()));
        }
    }
    if let Some(url) = prefs
        .get("update.manifestUrl")
        .map(|s| s.trim())
        .filter(|s| !s.is_empty())
    {
        settings.push(("update.manifest_url".to_owned(), url.to_owned()));
    }
    settings
}

fn attr(attrs: &str, name: &str) -> Option<String> {
    let at = attrs.find(&format!("{name}=\""))? + name.len() + 2;
    let len = attrs[at..].find('"')?;
    Some(unescape(&attrs[at..at + len]))
}

fn unescape(s: &str) -> String {
    let mut out = String::with_capacity(s.len());
    let mut rest = s;
    while let Some(i) = rest.find('&') {
        out.push_str(&rest[..i]);
        rest = &rest[i..];
        let Some(end) = rest.find(';').filter(|e| *e <= 10) else {
            out.push('&');
            rest = &rest[1..];
            continue;
        };
        let entity = &rest[1..end];
        let ch = match entity {
            "amp" => Some('&'),
            "lt" => Some('<'),
            "gt" => Some('>'),
            "quot" => Some('"'),
            "apos" => Some('\''),
            _ => entity
                .strip_prefix("#x")
                .or_else(|| entity.strip_prefix("#X"))
                .and_then(|h| u32::from_str_radix(h, 16).ok())
                .or_else(|| entity.strip_prefix('#').and_then(|d| d.parse().ok()))
                .and_then(char::from_u32),
        };
        match ch {
            Some(c) => {
                out.push(c);
                rest = &rest[end + 1..];
            }
            None => {
                out.push('&');
                rest = &rest[1..];
            }
        }
    }
    out.push_str(rest);
    out
}

fn secret(server_id: Option<&str>, field: &str, vault_key: String, value: &Value) -> LegacySecret {
    LegacySecret {
        server_id: server_id.map(str::to_owned),
        field: field.to_owned(),
        vault_key,
        value: json_str(value),
    }
}

/// Servers with the secrets each one had (a vault key always, the value too
/// when it was in the file).
pub fn servers(config: &Value) -> Vec<(ServerRecord, Vec<LegacySecret>)> {
    let Some(list) = config["servers"].as_array() else {
        return Vec::new();
    };
    list.iter()
        .filter_map(|s| {
            let id = json_str(&s["id"])?;
            let kind = ServerKind::from_key(s["type"].as_str().unwrap_or_default());
            let lines = crate::store::parse_lines(&s["lines"]);
            let secrets = vec![
                secret(
                    Some(&id),
                    "password",
                    format!("viora.server.{id}.password"),
                    &s["password"],
                ),
                secret(
                    Some(&id),
                    "token",
                    format!("viora.server.{id}.token"),
                    &s["token"],
                ),
            ];
            let record = ServerRecord {
                kind,
                name: s["name"].as_str().unwrap_or("服务器").to_owned(),
                lines,
                active_line_id: json_str(&s["activeLineId"]),
                username: s["username"].as_str().unwrap_or_default().to_owned(),
                user_id: json_str(&s["userId"]),
                user_agent: json_str(&s["userAgent"]),
                adult: s["adult"].as_bool().unwrap_or(false),
                aggregate: s["aggregate"].as_bool().unwrap_or(true),
                index_enabled: s["index"].as_bool().unwrap_or(true),
                note: json_str(&s["note"]),
                last_access_ms: s["lastAccessAt"].as_str().and_then(parse_iso_ms),
                movie_count: json_i32(&s["movieCount"]),
                series_count: json_i32(&s["seriesCount"]),
                id,
            };
            Some((record, secrets))
        })
        .collect()
}

/// Settings sections as JSON text, secrets taken out into `secrets`.
pub fn settings(config: &Value, secrets: &mut Vec<LegacySecret>) -> Vec<(String, String)> {
    let mut out = Vec::new();
    for key in [
        "proxy",
        "playback",
        "tmdb",
        "danmaku",
        "parental",
        "webdav",
        "subtitles",
    ] {
        let Value::Object(mut section) = config[key].clone() else {
            continue;
        };
        let fields: &[(&str, &str, &str)] = match key {
            "webdav" => &[
                ("password", "webdav_password", "viora.webdav.password"),
                ("passphrase", "webdav_passphrase", "viora.webdav.passphrase"),
            ],
            "subtitles" => &[(
                "osPassword",
                "opensubtitles_password",
                "viora.opensubtitles.password",
            )],
            _ => &[],
        };
        for (json_key, field, vault_key) in fields {
            let value = section.remove(*json_key).unwrap_or(Value::Null);
            secrets.push(secret(None, field, (*vault_key).to_owned(), &value));
        }
        // Kept in the old config file in plain text; the host moves them to its vault.
        let plain: &[(&str, &str)] = match key {
            "tmdb" => &[("apiKey", "tmdb_api_key")],
            "subtitles" => &[("assrtToken", "assrt_token")],
            "danmaku" => &[("servers", "danmaku_servers")],
            _ => &[],
        };
        for (json_key, field) in plain {
            let value = section.remove(*json_key).unwrap_or(Value::Null);
            let text = match &value {
                Value::Array(list) if !list.is_empty() => Some(value.to_string()),
                Value::String(s) if !s.is_empty() => Some(s.clone()),
                _ => None,
            };
            if let Some(text) = text {
                secrets.push(LegacySecret {
                    server_id: None,
                    field: (*field).to_owned(),
                    vault_key: String::new(),
                    value: Some(text),
                });
            }
        }
        // Same keys as `settings_sync` (config.<section>).
        out.push((format!("config.{key}"), Value::Object(section).to_string()));
    }
    if let Some(id) = json_str(&config["deviceId"]) {
        out.push(("device_id".to_owned(), id));
    }
    out
}

/// 片头片尾: the settings are a preference, each key an entry of the vault (or,
/// where the vault did not work, one more preference).
pub fn segments(
    prefs: &HashMap<String, String>,
    vault: &HashMap<String, String>,
    secrets: &mut Vec<LegacySecret>,
) -> Option<(String, String)> {
    let mut settings: Value = serde_json::from_str(prefs.get("segments.settings.v1")?).ok()?;
    let fields = settings.as_object_mut()?;
    // Version 1 saved its default, a button; the stable app turns that into skipping too.
    if fields
        .get("defaults_version")
        .and_then(Value::as_i64)
        .unwrap_or(1)
        < 2
    {
        for part in ["intro", "credits"] {
            if fields.get(part).and_then(Value::as_str) == Some("button") {
                fields.insert(part.to_owned(), "auto".into());
            }
        }
        fields.insert("defaults_version".to_owned(), 2.into());
    }
    let fallback: Value = prefs
        .get("segments.keys.fallback.v1")
        .and_then(|s| serde_json::from_str(s).ok())
        .unwrap_or(Value::Null);
    for id in provider_ids(&settings) {
        let vault_key = format!("segments.key.{id}");
        let value = vault.get(&vault_key).cloned().filter(|v| !v.is_empty());
        if let Some(value) = value.or_else(|| json_str(&fallback[&id])) {
            secrets.push(LegacySecret {
                server_id: None,
                field: format!("segments.{id}"),
                vault_key,
                value: Some(value),
            });
        }
    }
    Some(("config.segments".to_owned(), settings.to_string()))
}

/// 外部评分: settings and keys are one entry of the vault.
pub fn ratings(
    vault: &HashMap<String, String>,
    secrets: &mut Vec<LegacySecret>,
) -> Option<(String, String)> {
    const KEY: &str = "viora.ratings.settings.v1";
    let saved: Value = serde_json::from_str(vault.get(KEY)?).ok()?;
    let settings = saved.get("settings").filter(|s| s.is_object())?;
    for id in provider_ids(settings) {
        if let Some(value) = json_str(&saved["keys"][&id]) {
            secrets.push(LegacySecret {
                server_id: None,
                field: format!("ratings.{id}"),
                vault_key: KEY.to_owned(),
                value: Some(value),
            });
        }
    }
    Some(("config.ratings".to_owned(), settings.to_string()))
}

fn provider_ids(settings: &Value) -> Vec<String> {
    let list = settings["providers"].as_array();
    list.into_iter()
        .flatten()
        .filter_map(|p| json_str(&p["id"]))
        .collect()
}

pub fn pending_report(j: &Value) -> Option<PendingReport> {
    Some(PendingReport {
        server_id: j["serverId"].as_str().unwrap_or_default().to_owned(),
        account: json_str(&j["account"])?,
        item_id: json_str(&j["itemId"])?,
        source_id: j["sourceId"].as_str().unwrap_or_default().to_owned(),
        position_ms: j["positionMs"].as_i64()?,
        at_ms: parse_iso_ms(j["at"].as_str()?)?,
        play_session_id: json_str(&j["session"]),
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn android_xml_and_windows_json() {
        let xml = r#"<?xml version='1.0' encoding='utf-8' standalone='yes' ?>
<map>
    <string name="flutter.viora.config.v1">{&quot;deviceId&quot;:&quot;a&amp;b&quot;,&quot;n&quot;:&quot;&#20013;&#x6587;&quot;}</string>
    <boolean name="flutter.x" value="true" />
    <string name="flutter.empty" />
</map>"#;
        let p = read_prefs(xml).unwrap();
        assert_eq!(p["viora.config.v1"], r#"{"deviceId":"a&b","n":"中文"}"#);
        assert_eq!(p["empty"], "");
        assert!(!p.contains_key("x"));
        let json = r#"{"flutter.viora.config.v1":"{}","flutter.count":3}"#;
        let p = read_prefs(json).unwrap();
        assert_eq!(p["viora.config.v1"], "{}");
        assert_eq!(p.len(), 1);
        assert!(read_prefs("nope").is_none());
    }
}
