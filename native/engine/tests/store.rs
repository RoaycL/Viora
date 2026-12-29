//! Local SQLite store and the one-time import of the stable app's data.
mod common;

use std::collections::HashMap;

use serde_json::json;
use viora_engine::models::ServerKind;
use viora_engine::store::{account_scope, PendingReport, ServerLine, ServerRecord, Store};

fn server(id: &str) -> ServerRecord {
    ServerRecord {
        id: id.into(),
        kind: ServerKind::Jellyfin,
        name: format!("S {id}"),
        lines: vec![ServerLine {
            id: "l1".into(),
            name: "内网".into(),
            url: "http://nas:8096".into(),
            proxied: false,
            latency_ms: Some(12),
        }],
        active_line_id: None,
        username: "me".into(),
        user_id: Some("u".into()),
        user_agent: None,
        adult: false,
        aggregate: true,
        index_enabled: true,
        note: None,
        last_access_ms: Some(5),
        movie_count: None,
        series_count: Some(3),
    }
}

fn temp_db(name: &str) -> String {
    let dir = std::env::temp_dir().join(format!("viora-store-{name}-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&dir);
    std::fs::create_dir_all(&dir).unwrap();
    dir.join("viora.db").to_string_lossy().into_owned()
}

#[test]
fn servers_keep_order_and_survive_reopen() {
    let path = temp_db("servers");
    let store = Store::open(path.clone()).unwrap();
    for id in ["a", "b", "c"] {
        store.save_server(server(id)).unwrap();
    }
    let mut b = server("b");
    b.name = "改名".into();
    store.save_server(b.clone()).unwrap();
    assert_eq!(
        store
            .servers()
            .unwrap()
            .iter()
            .map(|s| s.id.as_str())
            .collect::<Vec<_>>(),
        ["a", "b", "c"]
    );
    store.reorder_servers(vec!["c".into(), "a".into()]).unwrap();
    store.remove_server("a".into()).unwrap();
    let device = store.device_id().unwrap();
    assert_eq!(device.len(), 32);
    drop(store);

    let store = Store::open(path).unwrap();
    let list = store.servers().unwrap();
    assert_eq!(
        list.iter().map(|s| s.id.as_str()).collect::<Vec<_>>(),
        ["c", "b"]
    );
    assert_eq!(list[1], b);
    assert_eq!(store.device_id().unwrap(), device);
    assert!(store.server("a".into()).unwrap().is_none());
}

#[test]
fn settings_history_and_pending_reports() {
    let store = Store::in_memory().unwrap();
    store
        .set_setting("playback".into(), Some("{\"a\":1}".into()))
        .unwrap();
    assert_eq!(
        store.setting("playback".into()).unwrap().as_deref(),
        Some("{\"a\":1}")
    );
    store.set_setting("playback".into(), None).unwrap();
    assert!(store.setting("playback".into()).unwrap().is_none());

    for i in 0..510 {
        store
            .record_played("acc".into(), format!("i{i}"), 1000 + i)
            .unwrap();
    }
    assert!(store
        .last_played("acc".into(), "i0".into())
        .unwrap()
        .is_none());
    assert_eq!(
        store.last_played("acc".into(), "i509".into()).unwrap(),
        Some(1509)
    );
    assert_eq!(
        store.last_played("acc".into(), "i10".into()).unwrap(),
        Some(1010)
    );

    store.save_server(server("s")).unwrap();
    let report = PendingReport {
        server_id: "s".into(),
        account: "acc".into(),
        item_id: "m".into(),
        source_id: "f".into(),
        position_ms: 1,
        at_ms: 2,
        play_session_id: None,
    };
    store.save_pending_report(report.clone()).unwrap();
    store
        .save_pending_report(PendingReport {
            position_ms: 9,
            ..report.clone()
        })
        .unwrap();
    assert_eq!(
        store.pending_reports().unwrap(),
        vec![PendingReport {
            position_ms: 9,
            ..report.clone()
        }]
    );
    store
        .remove_pending_report("acc".into(), "m".into())
        .unwrap();
    assert!(store.pending_reports().unwrap().is_empty());
    store.save_pending_report(report).unwrap();
    store.remove_server("s".into()).unwrap();
    assert!(store.pending_reports().unwrap().is_empty());
}

#[test]
fn account_scope_matches_the_stable_app() {
    assert_eq!(
        account_scope("s1".into(), ServerKind::Emby, "我".into(), None),
        "ce714fba13936258b4460121fa69524d4dfcd451e744444fcaa82f625ad96e0d"
    );
}

fn legacy_config() -> String {
    json!({
        "version": 1,
        "deviceId": "dev-1",
        "servers": [
            {"id": "s1", "type": "fnos", "name": "飞牛", "username": "me", "password": "", "userId": "g", "token": null,
             "lines": [{"id": "l", "name": "外网", "url": "https://nas.example:5666", "proxied": true, "latencyMs": null}],
             "activeLineId": "l", "adult": true, "aggregate": false, "index": false, "lastAccessAt": "2026-11-25T15:01:30.033Z", "movieCount": 7},
            {"id": "s2", "type": "plex", "username": "", "password": "old-plain", "token": "tok", "lines": []},
            {"type": "emby"}
        ],
        "playback": {"userAgent": "x"},
        "webdav": {"url": "https://dav", "password": "dav-pw", "passphrase": ""},
        "subtitles": {"osUser": "u", "osPassword": ""}
    })
    .to_string()
}

#[test]
fn imports_windows_prefs_once() {
    let prefs = json!({
        "flutter.viora.config.v1": legacy_config(),
        "flutter.viora.playHistory.v1": json!({"v2/acc/m1": 100, "v2/acc/m2": 200, "bad": 1}).to_string(),
        "flutter.viora.pendingPlayReports.v1": json!([
            {"serverId": "s1", "account": "acc", "itemId": "m1", "sourceId": "f", "positionMs": 5000, "at": "1970-01-01T00:00:01.000Z", "session": "p"},
            {"account": "acc"}
        ]).to_string(),
        "flutter.other": 3
    })
    .to_string();
    let store = Store::in_memory().unwrap();
    store.save_server(server("s2")).unwrap();
    let summary = store
        .import_flutter_prefs(prefs.clone(), HashMap::new())
        .unwrap();
    assert_eq!((summary.servers_added, summary.servers_skipped), (1, 1));
    assert_eq!((summary.play_times, summary.pending_reports), (2, 1));
    assert_eq!(summary.settings, 4); // playback, webdav, subtitles, device_id

    let s1 = store.server("s1".into()).unwrap().unwrap();
    assert_eq!(
        (
            s1.kind,
            s1.name.as_str(),
            s1.adult,
            s1.aggregate,
            s1.index_enabled
        ),
        (ServerKind::Fnos, "飞牛", true, false, false)
    );
    assert_eq!(
        (
            s1.active_line_id.as_deref(),
            s1.lines[0].proxied,
            s1.last_access_ms,
            s1.movie_count
        ),
        (Some("l"), true, Some(1_795_618_890_033), Some(7))
    );
    // The existing s2 is untouched, and its old secrets are not offered.
    assert_eq!(store.server("s2".into()).unwrap().unwrap(), server("s2"));
    let fields: Vec<(Option<&str>, &str, Option<&str>)> = summary
        .secrets
        .iter()
        .map(|s| (s.server_id.as_deref(), s.field.as_str(), s.value.as_deref()))
        .collect();
    assert_eq!(
        fields,
        [
            (Some("s1"), "password", None),
            (Some("s1"), "token", None),
            (None, "webdav_password", Some("dav-pw")),
            (None, "webdav_passphrase", None),
            (None, "opensubtitles_password", None),
        ]
    );
    assert_eq!(summary.secrets[0].vault_key, "viora.server.s1.password");
    assert!(!format!("{:?}", summary.secrets).contains("dav-pw"));
    let webdav: serde_json::Value =
        serde_json::from_str(&store.setting("config.webdav".into()).unwrap().unwrap()).unwrap();
    assert_eq!(webdav, json!({"url": "https://dav"}));
    assert_eq!(store.device_id().unwrap(), "dev-1");
    assert_eq!(
        store.last_played("acc".into(), "m2".into()).unwrap(),
        Some(200)
    );
    let pending = store.pending_reports().unwrap();
    assert_eq!(
        (
            pending[0].position_ms,
            pending[0].at_ms,
            pending[0].play_session_id.as_deref()
        ),
        (5000, 1000, Some("p"))
    );

    let again = store.import_flutter_prefs(prefs, HashMap::new()).unwrap();
    assert_eq!(
        (again.servers_added, again.settings, again.pending_reports),
        (0, 0, 0)
    );
    assert!(again.secrets.iter().all(|s| s.server_id.is_none()));
    assert_eq!(store.servers().unwrap().len(), 2);
}

#[test]
fn unfinished_migration_retries_only_its_own_unchanged_servers_after_restart() {
    for (key, value, done) in [
        ("stable.migration.pending", "settings", "stable.imported"),
        ("local.stable_import_pending", "1", "tv.stable_imported"),
    ] {
        let path = temp_db(done);
        let rows = ["mine","existing","changed","moved","removed","reused"].map(|id| json!({
            "id":id, "type":"emby", "username":"me", "userId":"u", "password":"old-only", "token":"old-session",
            "lines":[{"id":"line","url":"https://one.example"}]
        }));
        let prefs = json!({
            "flutter.viora.config.v1": json!({"servers": rows}).to_string(),
            "flutter.viora.pendingPlayReports.v1": json!([{
                "serverId":"removed", "account":"a", "itemId":"i", "positionMs":500, "at":"2025-01-01T00:00:00Z"
            }]).to_string()
        }).to_string();
        let import = |db: &Store| {
            db.import_flutter_prefs(prefs.clone(), HashMap::new())
                .unwrap()
        };
        {
            let db = Store::open(path.clone()).unwrap();
            let mut existing = server("existing");
            existing.kind = ServerKind::Emby;
            existing.lines[0].id = "line".into();
            existing.lines[0].url = "https://one.example".into();
            db.save_server(existing).unwrap();
            db.set_setting(key.into(), Some(value.into())).unwrap();
            assert_eq!(import(&db).servers_added, 5);
            assert_eq!(db.pending_reports().unwrap().len(), 1);
        }
        // The process exited after SQLite committed but before the host could save credentials.
        {
            let db = Store::open(path.clone()).unwrap();
            let mut changed = db.server("changed".into()).unwrap().unwrap();
            changed.user_id = Some("someone-else".into());
            db.save_server(changed).unwrap();
            let mut moved = db.server("moved".into()).unwrap().unwrap();
            moved.lines[0].url = "https://other.example".into();
            db.save_server(moved).unwrap();
            db.remove_server("removed".into()).unwrap();
            let reused = db.server("reused".into()).unwrap().unwrap();
            db.remove_server(reused.id.clone()).unwrap();
            db.save_server(reused).unwrap();
        }
        for _ in 0..2 {
            let db = Store::open(path.clone()).unwrap();
            let replay = import(&db);
            assert_eq!(replay.servers_added, 0);
            assert!(db.pending_reports().unwrap().is_empty());
            assert!(db.server("removed".into()).unwrap().is_none());
            assert_eq!(
                replay
                    .secrets
                    .iter()
                    .map(|s| (s.server_id.as_deref(), s.value.as_deref()))
                    .collect::<Vec<_>>(),
                [
                    (Some("mine"), Some("old-only")),
                    (Some("mine"), Some("old-session"))
                ]
            );
        }
        let db = Store::open(path).unwrap();
        db.set_setting(done.into(), Some("1".into())).unwrap();
        assert_eq!(
            db.setting("local.stable_import_owners".into()).unwrap(),
            None
        );
    }
}

#[test]
fn imports_update_source_and_opt_out_without_overwriting_native_choices() {
    let android = r#"<map>
      <boolean name="flutter.update.autoCheck" value="false" />
      <boolean name="flutter.update.useProxy" value="true" />
      <boolean name="flutter.update.includePrerelease" value="true" />
      <string name="flutter.update.manifestUrl">https://example.org/latest.json?a=1&amp;b=2</string>
    </map>"#;
    let windows = json!({
        "flutter.update.autoCheck": false,
        "flutter.update.useProxy": true,
        "flutter.update.includePrerelease": true,
        "flutter.update.manifestUrl": "https://example.org/latest.json?a=1&b=2",
    })
    .to_string();
    for prefs in [android, windows.as_str()] {
        let store = Store::in_memory().unwrap();
        let get = |key: &str| store.setting(key.into()).unwrap().unwrap();
        let import = || {
            store
                .import_flutter_prefs(prefs.to_owned(), HashMap::new())
                .unwrap()
        };
        assert_eq!(import().settings, 4);
        assert_eq!(get("local.auto_update"), "0");
        assert_eq!(get("local.update_proxy"), "1");
        assert_eq!(get("update.include_beta"), "1");
        assert_eq!(
            get("update.manifest_url"),
            "https://example.org/latest.json?a=1&b=2"
        );
        store
            .set_setting("local.auto_update".into(), Some("1".into()))
            .unwrap();
        store
            .set_setting(
                "update.manifest_url".into(),
                Some("https://local/latest.json".into()),
            )
            .unwrap();
        assert_eq!(import().settings, 0);
        assert_eq!(get("local.auto_update"), "1");
        assert_eq!(get("update.manifest_url"), "https://local/latest.json");
    }
}

#[test]
fn imports_android_xml() {
    let escaped = legacy_config()
        .replace('&', "&amp;")
        .replace('"', "&quot;")
        .replace('<', "&lt;");
    let xml = format!("<?xml version='1.0' encoding='utf-8' standalone='yes' ?>\n<map>\n    <string name=\"flutter.viora.config.v1\">{escaped}</string>\n</map>\n");
    let store = Store::in_memory().unwrap();
    let summary = store.import_flutter_prefs(xml, HashMap::new()).unwrap();
    assert_eq!(summary.servers_added, 2);
    assert_eq!(store.servers().unwrap()[0].name, "飞牛");
    assert!(store
        .import_flutter_prefs("not prefs".into(), HashMap::new())
        .is_err());
}

#[test]
fn imports_what_the_old_vault_held() {
    let segments = json!({
        "providers": [{"id": "theintrodb", "base_url": "", "enabled": true}, {"id": "introdb", "base_url": "", "enabled": false}],
        "intro": "button", "recap": "button", "credits": "off"
    });
    let prefs = json!({
        "flutter.viora.config.v1": legacy_config(),
        "flutter.segments.settings.v1": segments.to_string(),
        "flutter.segments.keys.fallback.v1": json!({"introdb": "fallback-key"}).to_string()
    });
    let ratings = json!({
        "settings": {"providers": [{"id": "omdb", "enabled": true, "baseUrl": ""}], "useProxy": false, "syncKeys": true},
        "keys": {"omdb": "omdb-key", "trakt": ""}
    });
    let vault: HashMap<String, String> = [
        ("viora.server.s1.password", "s1-pw"),
        ("viora.server.s1.token", "s1-tok"),
        ("viora.server.s2.password", "not this one"),
        ("viora.webdav.password", "nor this"),
        ("viora.webdav.passphrase", "phrase"),
        ("viora.opensubtitles.password", ""),
        ("segments.key.theintrodb", "intro-key"),
        ("viora.ratings.settings.v1", &ratings.to_string()),
    ]
    .map(|(k, v)| (k.to_owned(), v.to_owned()))
    .into();
    let store = Store::in_memory().unwrap();
    let summary = store
        .import_flutter_prefs(prefs.to_string(), vault)
        .unwrap();
    let found: Vec<(Option<&str>, &str, Option<&str>)> = summary
        .secrets
        .iter()
        .map(|s| (s.server_id.as_deref(), s.field.as_str(), s.value.as_deref()))
        .collect();
    assert_eq!(
        found,
        [
            (Some("s1"), "password", Some("s1-pw")),
            (Some("s1"), "token", Some("s1-tok")),
            // As in the stable app, what is in the config file comes first.
            (Some("s2"), "password", Some("old-plain")),
            (Some("s2"), "token", Some("tok")),
            (None, "webdav_password", Some("dav-pw")),
            (None, "webdav_passphrase", Some("phrase")),
            (None, "opensubtitles_password", None),
            (None, "segments.theintrodb", Some("intro-key")),
            (None, "segments.introdb", Some("fallback-key")),
            (None, "ratings.omdb", Some("omdb-key")),
        ]
    );
    let section = |key: &str| -> serde_json::Value {
        serde_json::from_str(&store.setting(key.into()).unwrap().unwrap()).unwrap()
    };
    let saved = section("config.segments");
    assert_eq!(
        (&saved["intro"], &saved["recap"], &saved["credits"]),
        (&json!("auto"), &json!("button"), &json!("off"))
    );
    let saved = section("config.ratings");
    assert_eq!(saved["providers"][0]["enabled"], true);
    assert!(!saved.to_string().contains("omdb-key"));
}

#[test]
fn newer_schema_is_left_alone() {
    let path = temp_db("newer");
    drop(Store::open(path.clone()).unwrap());
    let db = rusqlite::Connection::open(&path).unwrap();
    db.execute_batch("PRAGMA user_version = 99;").unwrap();
    drop(db);
    assert!(Store::open(path).is_err());
}

#[test]
fn simultaneous_openers_do_not_replay_the_same_index_migration() {
    let path = temp_db("concurrent_upgrade");
    drop(Store::open(path.clone()).unwrap());
    let db = rusqlite::Connection::open(&path).unwrap();
    common::older_schema(&db, 9);
    db.execute_batch("BEGIN IMMEDIATE").unwrap();
    let start = std::sync::Barrier::new(5);
    std::thread::scope(|scope| {
        let openers: Vec<_> = (0..4)
            .map(|_| {
                scope.spawn(|| {
                    start.wait();
                    Store::open(path.clone())
                })
            })
            .collect();
        start.wait();
        db.execute_batch("COMMIT").unwrap();
        for opener in openers {
            opener.join().unwrap().unwrap();
        }
    });
}

#[test]
fn v7_index_survives_upgrade_and_remains_writable() {
    let path = temp_db("index_upgrade");
    let bind = HashMap::from([("s".to_owned(), "a".to_owned())]);
    let store = Store::open(path.clone()).unwrap();
    store.bind_index_accounts(bind.clone()).unwrap();
    drop(store);
    let db = rusqlite::Connection::open(&path).unwrap();
    common::older_schema(&db, 7);
    db.execute_batch("UPDATE index_accounts SET full_ms=42,synced_ms=50;")
        .unwrap();
    drop(db);
    let store = Store::open(path.clone()).unwrap();
    store.bind_index_accounts(bind).unwrap();
    assert_eq!(store.index_synced_at("s".into()).unwrap(), Some(50));
    assert!(viora_engine::index::replace_for_test(&store, "s", "a", &[]));
    assert_eq!(
        Store::open(path)
            .unwrap()
            .index_synced_at("s".into())
            .unwrap(),
        Some(1)
    );
}

#[test]
fn truncated_import_is_retryable_without_committing_one_good_section() {
    let store = Store::in_memory().unwrap();
    let broken = json!({
        "flutter.viora.config.v1": legacy_config(),
        "flutter.viora.playHistory.v1": "{"
    });
    let err = store
        .import_flutter_prefs(broken.to_string(), HashMap::new())
        .unwrap_err();
    assert!(err.to_string().contains("playHistory"));
    assert!(store.servers().unwrap().is_empty());
    let config = json!({"flutter.viora.config.v1": legacy_config()});
    let summary = store
        .import_flutter_prefs(config.to_string(), HashMap::new())
        .unwrap();
    assert_eq!(summary.servers_added, 2);
}

#[test]
fn late_local_play_time_cannot_reorder_newer_history() {
    let store = Store::in_memory().unwrap();
    store.record_played("a".into(), "m".into(), 50).unwrap();
    store.record_played("a".into(), "m".into(), 10).unwrap();
    assert_eq!(store.last_played("a".into(), "m".into()).unwrap(), Some(50));
}
