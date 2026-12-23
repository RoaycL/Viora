//! Reading the stable (Flutter) app's saved data, for a one-time import.
//! Formats: lib/data/config/app_config.dart, config_store.dart,
//! lib/data/history/play_history.dart, pending_reports.dart.
use std::collections::HashMap;

use serde_json::Value;

use crate::models::ServerKind;
use crate::store::{LegacySecret, PendingReport, ServerLine, ServerRecord};

/// shared_preferences string values by key, without the `flutter.` prefix.
/// Windows keeps a JSON object; Android an XML map of `<string name=..>`.
pub fn read_prefs(contents: &str) -> Option<HashMap<String, String>> {
    let text = contents.trim_start_matches('\u{feff}').trim();
    let strip = |k: &str| k.strip_prefix("flutter.").unwrap_or(k).to_owned();
    if text.starts_with('{') {
        let Value::Object(map) = serde_json::from_str(text).ok()? else {
            return None;
        };
        return Some(
            map.into_iter()
                .filter_map(|(k, v)| Some((strip(&k), v.as_str()?.to_owned())))
                .collect(),
        );
    }
    if !text.starts_with('<') {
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
    Some(out)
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

/// Milliseconds since the epoch from Dart's `toIso8601String`. Local times
/// (no offset) are taken as UTC; this only orders "last opened".
pub fn parse_iso_ms(s: &str) -> Option<i64> {
    let s = s.trim();
    let num = |a: usize, b: usize| s.get(a..b)?.parse::<i64>().ok();
    let (y, mo, d) = (num(0, 4)?, num(5, 7)?, num(8, 10)?);
    if s.get(4..5)? != "-" || s.get(7..8)? != "-" || !matches!(s.get(10..11)?, "T" | " ") {
        return None;
    }
    let (h, mi, sec) = (num(11, 13)?, num(14, 16)?, num(17, 19)?);
    let mut rest = s.get(19..)?;
    let mut ms = 0;
    if let Some(frac) = rest.strip_prefix('.') {
        let digits = frac.chars().take_while(char::is_ascii_digit).count();
        let first3: String = frac[..digits]
            .chars()
            .chain("000".chars())
            .take(3)
            .collect();
        ms = first3.parse::<i64>().ok()?;
        rest = &frac[digits..];
    }
    let offset_min = match rest {
        "" | "Z" | "z" => 0,
        o if o.len() == 6 && (o.starts_with('+') || o.starts_with('-')) => {
            let v = o[1..3].parse::<i64>().ok()? * 60 + o[4..6].parse::<i64>().ok()?;
            if o.starts_with('-') {
                -v
            } else {
                v
            }
        }
        _ => return None,
    };
    if !(1..=12).contains(&mo) || !(1..=31).contains(&d) || h > 23 || mi > 59 || sec > 60 {
        return None;
    }
    // days from civil (Howard Hinnant)
    let y2 = if mo <= 2 { y - 1 } else { y };
    let era = y2.div_euclid(400);
    let yoe = y2 - era * 400;
    let mp = (mo + 9) % 12;
    let doy = (153 * mp + 2) / 5 + d - 1;
    let doe = yoe * 365 + yoe / 4 - yoe / 100 + doy;
    let days = era * 146_097 + doe - 719_468;
    Some(((days * 24 + h) * 60 + mi - offset_min) * 60_000 + sec * 1000 + ms)
}

fn opt_str(v: &Value) -> Option<String> {
    v.as_str().filter(|s| !s.is_empty()).map(str::to_owned)
}

fn opt_i32(v: &Value) -> Option<i32> {
    v.as_i64().and_then(|n| i32::try_from(n).ok())
}

fn secret(server_id: Option<&str>, field: &str, vault_key: String, value: &Value) -> LegacySecret {
    LegacySecret {
        server_id: server_id.map(str::to_owned),
        field: field.to_owned(),
        vault_key,
        value: opt_str(value),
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
            let id = opt_str(&s["id"])?;
            let kind = match s["type"].as_str() {
                Some("jellyfin") => ServerKind::Jellyfin,
                Some("plex") => ServerKind::Plex,
                Some("fnos") => ServerKind::Fnos,
                _ => ServerKind::Emby,
            };
            let lines: Vec<ServerLine> = s["lines"]
                .as_array()
                .map(|a| {
                    a.iter()
                        .filter_map(|l| {
                            Some(ServerLine {
                                id: opt_str(&l["id"])?,
                                name: l["name"].as_str().unwrap_or("线路").to_owned(),
                                url: opt_str(&l["url"])?,
                                proxied: l["proxied"].as_bool().unwrap_or(false),
                                latency_ms: opt_i32(&l["latencyMs"]),
                            })
                        })
                        .collect()
                })
                .unwrap_or_default();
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
                active_line_id: opt_str(&s["activeLineId"]),
                username: s["username"].as_str().unwrap_or_default().to_owned(),
                user_id: opt_str(&s["userId"]),
                user_agent: opt_str(&s["userAgent"]),
                adult: s["adult"].as_bool().unwrap_or(false),
                aggregate: s["aggregate"].as_bool().unwrap_or(true),
                index_enabled: s["index"].as_bool().unwrap_or(true),
                note: opt_str(&s["note"]),
                last_access_ms: s["lastAccessAt"].as_str().and_then(parse_iso_ms),
                movie_count: opt_i32(&s["movieCount"]),
                series_count: opt_i32(&s["seriesCount"]),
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
        out.push((key.to_owned(), Value::Object(section).to_string()));
    }
    if let Some(id) = opt_str(&config["deviceId"]) {
        out.push(("device_id".to_owned(), id));
    }
    out
}

pub fn pending_report(j: &Value) -> Option<PendingReport> {
    Some(PendingReport {
        server_id: j["serverId"].as_str().unwrap_or_default().to_owned(),
        account: opt_str(&j["account"])?,
        item_id: opt_str(&j["itemId"])?,
        source_id: j["sourceId"].as_str().unwrap_or_default().to_owned(),
        position_ms: j["positionMs"].as_i64()?,
        at_ms: parse_iso_ms(j["at"].as_str()?)?,
        play_session_id: opt_str(&j["session"]),
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn iso_times() {
        assert_eq!(parse_iso_ms("1970-01-01T00:00:00.000Z"), Some(0));
        assert_eq!(
            parse_iso_ms("2026-11-25T15:01:30.033Z"),
            Some(1_795_618_890_033)
        );
        assert_eq!(
            parse_iso_ms("2026-11-25T23:01:30.033+08:00"),
            Some(1_795_618_890_033)
        );
        assert_eq!(
            parse_iso_ms("2026-11-25T15:01:30.033123"),
            Some(1_795_618_890_033)
        );
        assert_eq!(parse_iso_ms("2026-02-29"), None);
        assert_eq!(parse_iso_ms("garbage"), None);
    }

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
