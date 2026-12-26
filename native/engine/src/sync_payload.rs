//! The "servers" part of the sync JSON (LAN push and WebDAV), with the
//! stable app's merge rules (lib/data/sync/config_payload.dart).
//!
//! Passwords never live in the Store: the host passes the ones it holds in
//! its credential vault, and gets back the ones a merge brought in.
use std::collections::{HashMap, HashSet};
use std::sync::Arc;

use serde_json::{json, Value};

use crate::error::EngineError as Error;
use crate::models::ServerKind;
use crate::store::{ServerLine, ServerRecord, Store};

#[derive(Clone, Debug, PartialEq, Eq, uniffi::Record)]
pub struct ServerCredential {
    pub server_id: String,
    pub password: String,
}

#[derive(Clone, Debug, PartialEq, Eq, uniffi::Record)]
pub struct ServerMerge {
    pub added: u32,
    pub updated: u32,
    pub removed: u32,
    pub unchanged: u32,
    /// Servers to sign in again (new, or address / account changed).
    pub changed_ids: Vec<String>,
    /// Passwords to put in the vault (only ones that differ from `passwords`).
    pub credentials: Vec<ServerCredential>,
    /// Servers dropped by a replacing merge: forget their vault entries.
    pub removed_ids: Vec<String>,
    /// e.g. "新增服务器 2 台、更新服务器 1 台", empty when nothing came in.
    pub summary: String,
}

/// This device's servers as the sync JSON array (a string), in list order.
/// `passwords` maps server id to its password; missing means none.
#[uniffi::export]
pub fn sync_servers_payload(
    store: Arc<Store>,
    passwords: HashMap<String, String>,
) -> Result<String, Error> {
    let servers: Vec<Value> = store
        .servers()?
        .into_iter()
        .map(|s| {
            json!({
                "type": s.kind.key(),
                "name": s.name,
                "lines": s.lines.iter().map(|l| json!({"name": l.name, "url": l.url, "proxied": l.proxied})).collect::<Vec<_>>(),
                "username": s.username,
                "password": passwords.get(&s.id).cloned().unwrap_or_default(),
                "userAgent": s.user_agent,
                "adult": s.adult,
                "aggregate": s.aggregate,
            })
        })
        .collect();
    Ok(Value::Array(servers).to_string())
}

/// Merges a received `servers` JSON array into the Store. A server is the
/// same when type and username match and any address matches (case,
/// trailing slashes ignored). An empty incoming password keeps the local
/// one. `replace` also removes local servers the list does not have (WebDAV
/// download); an empty list without `replace` changes nothing.
#[uniffi::export]
pub fn sync_merge_servers(
    store: Arc<Store>,
    servers_json: String,
    passwords: HashMap<String, String>,
    replace: bool,
) -> Result<ServerMerge, Error> {
    let incoming = match serde_json::from_str::<Value>(&servers_json) {
        Ok(Value::Array(list)) => list,
        _ => {
            return Err(Error::InvalidArgument(
                "servers_json must be the sync payload's \"servers\" array".into(),
            ))
        }
    };
    let mut merge = ServerMerge {
        added: 0,
        updated: 0,
        removed: 0,
        unchanged: 0,
        changed_ids: vec![],
        credentials: vec![],
        removed_ids: vec![],
        summary: String::new(),
    };
    if incoming.is_empty() && !replace {
        return Ok(merge);
    }
    let mut list = store.servers()?;
    let mut kept = HashSet::new();
    for raw in incoming.iter().filter(|r| r.is_object()) {
        let lines = parse_lines(raw);
        if lines.is_empty() {
            continue;
        }
        let kind = ServerKind::from_key(raw["type"].as_str().unwrap_or_default());
        let text = |k: &str| raw[k].as_str().unwrap_or_default().trim().to_owned();
        let (username, name) = (text("username"), text("name"));
        let incoming_password = raw["password"].as_str().unwrap_or_default().to_owned();
        let ua = Some(text("userAgent")).filter(|u| !u.is_empty());
        let adult = raw["adult"].as_bool();
        let aggregate = raw["aggregate"].as_bool();
        let found = list.iter().position(|s| {
            s.kind == kind
                && s.username == username
                && lines
                    .iter()
                    .any(|l| s.lines.iter().any(|x| norm(&x.url) == norm(&l.url)))
        });
        match found {
            Some(i) => {
                let old = &list[i];
                kept.insert(old.id.clone());
                let old_password = passwords.get(&old.id).cloned().unwrap_or_default();
                let password = if incoming_password.is_empty() {
                    old_password.clone()
                } else {
                    incoming_password
                };
                let credentials = password != old_password;
                let same_lines =
                    old.lines.len() == lines.len()
                        && old.lines.iter().zip(&lines).all(|(a, b)| {
                            a.name == b.name && a.url == b.url && a.proxied == b.proxied
                        });
                if !credentials
                    && (name.is_empty() || name == old.name)
                    && ua == old.user_agent
                    && adult.unwrap_or(old.adult) == old.adult
                    && aggregate.unwrap_or(old.aggregate) == old.aggregate
                    && same_lines
                {
                    merge.unchanged += 1;
                    continue;
                }
                let mut next = old.clone();
                if !name.is_empty() {
                    next.name = name;
                }
                next.lines = lines;
                next.active_line_id = None;
                next.user_agent = ua;
                next.adult = adult.unwrap_or(old.adult);
                next.aggregate = aggregate.unwrap_or(old.aggregate);
                if credentials {
                    next.user_id = None;
                    merge.credentials.push(ServerCredential {
                        server_id: next.id.clone(),
                        password,
                    });
                }
                merge.changed_ids.push(next.id.clone());
                merge.updated += 1;
                list[i] = next;
            }
            None => {
                let id = crate::net::random_hex(2);
                if !incoming_password.is_empty() {
                    merge.credentials.push(ServerCredential {
                        server_id: id.clone(),
                        password: incoming_password,
                    });
                }
                kept.insert(id.clone());
                merge.changed_ids.push(id.clone());
                merge.added += 1;
                list.push(ServerRecord {
                    id,
                    kind,
                    name,
                    lines,
                    active_line_id: None,
                    username,
                    user_id: None,
                    user_agent: ua,
                    adult: adult.unwrap_or(false),
                    aggregate: aggregate.unwrap_or(true),
                    index_enabled: true,
                    note: None,
                    last_access_ms: None,
                    movie_count: None,
                    series_count: None,
                });
            }
        }
    }
    if replace {
        for gone in list.iter().filter(|s| !kept.contains(&s.id)) {
            store.remove_server(gone.id.clone())?;
            merge.removed_ids.push(gone.id.clone());
        }
        merge.removed = merge.removed_ids.len() as u32;
        list.retain(|s| kept.contains(&s.id));
    }
    for server in &list {
        if merge.changed_ids.contains(&server.id) {
            store.save_server(server.clone())?;
        }
    }
    store.reorder_servers(list.iter().map(|s| s.id.clone()).collect())?;
    let mut parts = vec![];
    for (n, what) in [
        (merge.added, "新增"),
        (merge.updated, "更新"),
        (merge.removed, "删除"),
    ] {
        if n > 0 {
            parts.push(format!("{what}服务器 {n} 台"));
        }
    }
    if parts.is_empty() && merge.unchanged > 0 {
        parts.push(format!("服务器 {} 台（无变化）", merge.unchanged));
    }
    merge.summary = parts.join("、");
    Ok(merge)
}

/// Lines with an address; no scheme means http, no name means "线路 N".
fn parse_lines(raw: &Value) -> Vec<ServerLine> {
    raw["lines"]
        .as_array()
        .map(|lines| {
            lines
                .iter()
                .enumerate()
                .filter_map(|(i, l)| {
                    let url = l["url"].as_str()?.trim();
                    if url.is_empty() {
                        return None;
                    }
                    let name = l["name"].as_str().map(str::trim).filter(|n| !n.is_empty());
                    Some(ServerLine {
                        id: crate::net::random_hex(1),
                        name: name.map_or_else(|| format!("线路 {}", i + 1), str::to_owned),
                        url: if url.contains("://") {
                            url.to_owned()
                        } else {
                            format!("http://{url}")
                        },
                        proxied: l["proxied"].as_bool().unwrap_or(false),
                        latency_ms: None,
                    })
                })
                .collect()
        })
        .unwrap_or_default()
}

fn norm(url: &str) -> String {
    url.trim().to_lowercase().trim_end_matches('/').to_owned()
}
