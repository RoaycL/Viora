//! The servers part of the sync JSON: round trip and the stable app's merge rules.
use std::collections::HashMap;

use serde_json::{json, Value};
use viora_engine::models::ServerKind;
use viora_engine::store::Store;
use viora_engine::sync_payload::{sync_merge_servers, sync_servers_payload};

fn incoming(servers: Value) -> String {
    servers.to_string()
}

#[test]
fn new_servers_are_added_with_their_password_handed_back() {
    let store = Store::in_memory().unwrap();
    let merge = sync_merge_servers(
        store.clone(),
        incoming(json!([
            {"type": "jellyfin", "name": "家", "lines": [{"name": "", "url": "192.168.1.3:8096"}],
             "username": "a", "password": "pw", "adult": false},
            {"type": "emby", "lines": [{"url": "  "}], "username": "skip"}
        ])),
        HashMap::new(),
        false,
    )
    .unwrap();
    assert_eq!(
        (merge.added, merge.summary.as_str()),
        (1, "新增服务器 1 台")
    );
    let saved = store.servers().unwrap();
    assert_eq!(saved.len(), 1, "a server without addresses is skipped");
    let s = &saved[0];
    assert_eq!(
        (s.kind, s.lines[0].url.as_str(), s.lines[0].name.as_str()),
        (ServerKind::Jellyfin, "http://192.168.1.3:8096", "线路 1")
    );
    assert_eq!(merge.credentials[0].server_id, s.id);
    assert_eq!(merge.credentials[0].password, "pw");

    // Payload carries what the host passes in; the Store has no password.
    let out: Value = serde_json::from_str(
        &sync_servers_payload(store.clone(), HashMap::from([(s.id.clone(), "pw".into())])).unwrap(),
    )
    .unwrap();
    assert_eq!(out[0]["type"], "jellyfin");
    assert_eq!(out[0]["password"], "pw");
    assert_eq!(out[0]["lines"][0]["url"], "http://192.168.1.3:8096");
}

#[test]
fn same_server_matches_by_type_user_and_any_address() {
    let store = Store::in_memory().unwrap();
    let first = json!([{"type": "emby", "name": "家", "lines": [{"name": "内网", "url": "http://nas:8096/"}], "username": "a", "password": "pw"}]);
    let added = sync_merge_servers(
        store.clone(),
        incoming(first.clone()),
        HashMap::new(),
        false,
    )
    .unwrap();
    let id = added.changed_ids[0].clone();
    let vault = HashMap::from([(id.clone(), "pw".to_owned())]);

    // Same content: unchanged, no sign-in again.
    let mut again = first.clone();
    again[0]["lines"][0]["url"] = json!("http://nas:8096/");
    let same = sync_merge_servers(store.clone(), incoming(again), vault.clone(), false).unwrap();
    assert_eq!(
        (
            same.unchanged,
            same.summary.as_str(),
            same.changed_ids.len()
        ),
        (1, "服务器 1 台（无变化）", 0)
    );

    // A second line plus an empty password: updated, keeps the local password.
    let mut more = first.clone();
    more[0]["password"] = json!("");
    more[0]["lines"] = json!([{"name": "内网", "url": "http://NAS:8096"}, {"name": "外网", "url": "https://nas.example.com"}]);
    let updated = sync_merge_servers(store.clone(), incoming(more), vault.clone(), false).unwrap();
    assert_eq!((updated.updated, updated.credentials.len()), (1, 0));
    assert_eq!(store.servers().unwrap()[0].lines.len(), 2);
    assert_eq!(store.servers().unwrap()[0].id, id);

    // Another username on the same address is another server.
    let mut other = first.clone();
    other[0]["username"] = json!("b");
    assert_eq!(
        sync_merge_servers(store.clone(), incoming(other), vault.clone(), false)
            .unwrap()
            .added,
        1
    );

    // A new password clears the session and is handed back.
    let mut changed = first;
    changed[0]["password"] = json!("new");
    let creds = sync_merge_servers(store.clone(), incoming(changed), vault, false).unwrap();
    assert_eq!(creds.credentials[0].password, "new");
    assert!(store.server(id).unwrap().unwrap().user_id.is_none());
}

#[test]
fn replacing_merge_removes_servers_the_cloud_no_longer_has() {
    let store = Store::in_memory().unwrap();
    let two = json!([
        {"type": "emby", "lines": [{"url": "http://a"}], "username": "x"},
        {"type": "plex", "lines": [{"url": "http://b:32400"}], "username": ""}
    ]);
    sync_merge_servers(store.clone(), incoming(two), HashMap::new(), false).unwrap();
    let keep = json!([{"type": "plex", "lines": [{"url": "http://b:32400"}], "username": ""}]);
    let without_replace =
        sync_merge_servers(store.clone(), incoming(keep.clone()), HashMap::new(), false).unwrap();
    assert_eq!(without_replace.removed, 0);
    let replaced = sync_merge_servers(store.clone(), incoming(keep), HashMap::new(), true).unwrap();
    assert_eq!((replaced.removed, replaced.removed_ids.len()), (1, 1));
    let left = store.servers().unwrap();
    assert_eq!((left.len(), left[0].kind), (1, ServerKind::Plex));
    assert!(sync_merge_servers(store, "{}".into(), HashMap::new(), false).is_err());
}

#[test]
fn replacement_rejects_partially_unreadable_lists_before_deleting_servers() {
    let store = Store::in_memory().unwrap();
    let old = json!({"type":"emby","lines":[{"url":"home"}]});
    sync_merge_servers(
        store.clone(),
        json!([old]).to_string(),
        HashMap::new(),
        false,
    )
    .unwrap();
    let before = store.servers().unwrap();
    for bad in [
        Value::Null,
        json!({"lines":[]}),
        json!({"lines":[{"url":" "}]}),
        json!({"lines":[{"url":"https://"}]}),
        json!({"type":"unknown","lines":[{"url":"home"}]}),
        json!({"type":42,"lines":[{"url":"home"}]}),
        json!({"username":[],"lines":[{"url":"home"}]}),
    ] {
        let list = json!([{"type":"plex","lines":[{"url":"cloud"}]},bad]);
        let err =
            sync_merge_servers(store.clone(), list.to_string(), HashMap::new(), true).unwrap_err();
        assert!(err.to_string().contains("servers[1]"), "{err}");
        assert_eq!(store.servers().unwrap(), before);
    }
    let cleared = sync_merge_servers(store.clone(), "[]".into(), HashMap::new(), true).unwrap();
    assert_eq!(cleared.removed, 1);
    assert!(store.servers().unwrap().is_empty());
}

#[test]
fn invalid_last_section_rolls_back_server_deletion_pending_stops_and_settings() {
    use viora_engine::settings_sync::sync_apply_payload;
    use viora_engine::store::PendingReport;
    let store = Store::in_memory().unwrap();
    sync_merge_servers(
        store.clone(),
        json!([{"lines":[{"url":"home"}]}]).to_string(),
        HashMap::new(),
        false,
    )
    .unwrap();
    let before = store.servers().unwrap();
    let stop = PendingReport {
        server_id: before[0].id.clone(),
        account: "owner".into(),
        item_id: "i".into(),
        source_id: "s".into(),
        position_ms: 42_000,
        at_ms: 2,
        play_session_id: None,
    };
    store.save_pending_report(stop.clone()).unwrap();
    let payload = json!({"viora":1,"servers":[],"proxy":{"baseUrl":"https://p"},"ratings":{"settings":"broken"}});
    assert!(sync_apply_payload(store.clone(), payload.to_string(), HashMap::new(), true).is_err());
    assert_eq!(store.servers().unwrap(), before);
    assert_eq!(store.pending_reports().unwrap(), [stop]);
    assert_eq!(store.setting("config.proxy".into()).unwrap(), None);
}
