//! Actual v0.17 preference and download record shapes. No media server or network.
use rusqlite::{params, Connection};
use serde_json::{json, Value};
use std::fs;
use std::path::PathBuf;
use std::sync::Arc;
use viora_engine::downloads::{DownloadState, Downloads};
use viora_engine::models::{ItemKind, MediaItem, ServerKind, StreamKind, VideoRange};
use viora_engine::store::{account_scope, Store};

struct Install {
    base: PathBuf,
    store: Arc<Store>,
    scope: String,
}

impl Install {
    fn new() -> Self {
        let mut nonce = [0; 8];
        getrandom::getrandom(&mut nonce).unwrap();
        let base =
            std::env::temp_dir().join(format!("viora-offline-{}", u64::from_ne_bytes(nonce)));
        fs::create_dir_all(base.join("downloads")).unwrap();
        let store = Store::open(base.join("db").to_str().unwrap().into()).unwrap();
        let prefs = json!({"flutter.viora.config.v1":json!({"servers":[{
            "id":"s","username":"alice","userId":"alice-id","type":"emby"
        }]}).to_string()})
        .to_string();
        store
            .import_flutter_prefs(prefs, Default::default())
            .unwrap();
        Self {
            base,
            store,
            scope: account_scope(
                "s".into(),
                ServerKind::Emby,
                "alice".into(),
                Some("alice-id".into()),
            ),
        }
    }
    fn import(&self) -> Result<Option<String>, viora_engine::Error> {
        self.store.import_legacy_media(
            self.base.join("prefs").to_str().unwrap().into(),
            self.base.join("downloads.json").to_str().unwrap().into(),
            vec![self.base.join("downloads").to_str().unwrap().into()],
        )
    }
    fn queue(&self) -> Arc<Downloads> {
        Downloads::new(
            self.store.clone(),
            self.base.join("new").to_str().unwrap().into(),
        )
        .unwrap()
    }
    fn offline(&self, id: &str) -> Value {
        let path = self.base.join(format!("downloads/Film [{id}] (2).mkv"));
        fs::write(&path, b"1234").unwrap();
        json!({
            "account":self.scope, "server":"s", "state":"done", "received":4, "total":4,
            "pos":34567,"played":false,"progressAt":3000,"added":1000,"path":path,
            "item":{"s":"s","id":id,"k":0,"n":"Film","t":"123","y":2021,"or":"R"},
            "source":{"server":"s","item":id,"id":"version","container":"mkv","duration":85000,
                "streams":[{"index":1,"type":"Video","range":"hdr10Plus","frameRate":24.0},
                    {"index":2,"type":"Audio","language":"zh","default":true},
                    {"index":3,"type":"Subtitle","isExternal":true,"deliveryUrl":"?token=secret"}],
                "url":"https://invalid/?token=secret"},
            "error":"?token=secret"
        })
    }
    fn write(&self, rows: Value) {
        fs::write(self.base.join("downloads.json"), rows.to_string()).unwrap()
    }
    fn marks(&self) -> Value {
        serde_json::from_str(
            &self
                .store
                .setting("player.manualSegments".into())
                .unwrap()
                .unwrap(),
        )
        .unwrap()
    }
}

#[test]
fn done_files_resume_with_their_own_account_and_no_url_or_error_survives() {
    let app = Install::new();
    let raw = app.offline("1");
    app.write(json!([raw, raw]));
    let queue = app.queue();
    app.import().unwrap();
    let rows = queue.entries().unwrap();
    assert_eq!(rows.len(), 1);
    let file = &rows[0];
    assert_eq!(file.state, DownloadState::Done);
    assert_eq!(file.position_ms, 34567);
    assert_eq!(file.progress_ms, Some(3000));
    assert_eq!(file.item.official_rating.as_deref(), Some("R"));
    assert_eq!(file.source.streams.len(), 2);
    assert_eq!(file.source.streams[0].range, VideoRange::Hdr10Plus);
    assert_eq!(file.source.streams[1].kind, StreamKind::Audio);
    assert!(file.source.streams[1].is_default);
    assert!(!format!("{file:?}").contains("secret"));
    assert!(queue
        .playable("s".into(), "1".into(), app.scope.clone(), None)
        .is_some());
    assert!(queue
        .playable("s".into(), "1".into(), "bob".into(), None)
        .is_none());
    assert_eq!(fs::read(&file.path).unwrap(), b"1234");
    assert_eq!(
        serde_json::from_slice::<Value>(&fs::read(app.base.join("downloads.json")).unwrap())
            .unwrap(),
        json!([raw, raw])
    );
    queue.remove(file.id.clone()).unwrap();
    assert_eq!(app.import().unwrap(), None);
    assert!(queue.entries().unwrap().is_empty());
}

#[test]
fn untrusted_paths_wrong_accounts_and_incomplete_records_never_become_playable() {
    let app = Install::new();
    let mut wrong = app.offline("a");
    wrong["account"] = json!(account_scope(
        "s".into(),
        ServerKind::Emby,
        "bob".into(),
        Some("another".into())
    ));
    let mut crossed = app.offline("b");
    crossed["source"]["item"] = json!("a");
    let mut paused = app.offline("c");
    paused["state"] = json!("paused");
    let mut changed = app.offline("d");
    changed["total"] = json!(5);
    let mut outside = app.offline("e");
    let file = app.base.join("outside [e].mkv");
    fs::write(&file, b"1234").unwrap();
    outside["path"] = json!(app
        .base
        .join("downloads")
        .join("..")
        .join("outside [e].mkv"));
    let mut misnamed = app.offline("f");
    misnamed["path"] = wrong["path"].clone();
    let mut rows = vec![wrong, crossed, paused, changed, outside, misnamed];
    #[cfg(unix)]
    {
        let mut link = app.offline("g");
        let path = app.base.join("downloads/link [g].mkv");
        std::os::unix::fs::symlink(&file, &path).unwrap();
        link["path"] = json!(path);
        rows.push(link);
    }
    rows.push(app.offline("ok"));
    app.write(json!(rows));
    let msg = app.import().unwrap().unwrap();
    assert!(msg.contains("跳过"));
    let files = app.queue().entries().unwrap();
    assert_eq!(files.len(), 1);
    assert_eq!(files[0].item.id, "ok");
    assert_eq!(fs::read(file).unwrap(), b"1234");
}

#[test]
fn disconnected_download_volume_retries_but_a_deleted_file_does_not_block_import() {
    let app = Install::new();
    let volume = app.base.join("mounted");
    let root = volume.join("downloads");
    let removed = app.offline("deleted");
    fs::remove_file(removed["path"].as_str().unwrap()).unwrap();
    let mut on_disk = app.offline("1");
    let file = PathBuf::from(on_disk["path"].as_str().unwrap());
    on_disk["path"] = json!(root.join(file.file_name().unwrap()));
    app.write(json!([removed, on_disk]));
    let import = || {
        app.store.import_legacy_media(
            app.base.join("prefs").to_str().unwrap().into(),
            app.base.join("downloads.json").to_str().unwrap().into(),
            vec![
                app.base.join("downloads").to_str().unwrap().into(),
                root.to_str().unwrap().into(),
            ],
        )
    };
    assert!(matches!(import(), Err(viora_engine::Error::Storage(_))));
    assert!(app.queue().entries().unwrap().is_empty());

    fs::create_dir_all(&root).unwrap();
    fs::rename(&file, root.join(file.file_name().unwrap())).unwrap();
    assert!(import().unwrap().unwrap().contains("跳过 1 条"));
    let entries = app.queue().entries().unwrap();
    assert_eq!(entries.len(), 1);
    assert_eq!(entries[0].position_ms, 34567);
    assert_eq!(import().unwrap(), None);
}

#[test]
fn failed_read_allows_retry_and_cleared_marks_do_not_return() {
    let app = Install::new();
    fs::write(app.base.join("prefs"),r#"<map><string name="flutter.viora.manualSegments.v1">{&quot;tmdb:movie:123&quot;:{&quot;introEnd&quot;:18000,&quot;creditsFromEnd&quot;:42000}}</string></map>"#).unwrap();
    app.store
        .set_setting(
            "player.manualSegments".into(),
            Some(json!({"s/1":{"introEnd":7000}}).to_string()),
        )
        .unwrap();
    fs::write(app.base.join("downloads.json"), "[").unwrap();
    assert!(app.import().is_err());
    assert_eq!(app.marks(), json!({"s/1":{"introEnd":7000}}));
    app.write(json!([app.offline("1")]));
    std::thread::scope(|scope| {
        let a = scope.spawn(|| app.import().unwrap());
        let b = scope.spawn(|| app.import().unwrap());
        assert_ne!(a.join().unwrap().is_some(), b.join().unwrap().is_some());
    });
    let movie = app.queue().entries().unwrap()[0].item.clone();
    let key = app
        .store
        .legacy_mark_key("s".into(), movie)
        .unwrap()
        .unwrap();
    assert_eq!(app.marks()[key]["creditsFromEnd"], 42000);
    assert_eq!(app.marks()["s/1"]["introEnd"], 7000);
    app.store
        .set_setting("player.manualSegments".into(), None)
        .unwrap();
    assert_eq!(app.import().unwrap(), None);
    assert!(app
        .store
        .setting("player.manualSegments".into())
        .unwrap()
        .is_none());
}

#[test]
fn episode_resolves_its_indexed_series_and_season_and_never_another_users_index() {
    let app = Install::new();
    let marks =
        json!({"tmdb:series:999#s2":{"introEnd":92000},"tmdb:series:999#s1":{"introEnd":11000}});
    fs::write(
        app.base.join("prefs"),
        json!({"flutter.viora.manualSegments.v1":marks.to_string()}).to_string(),
    )
    .unwrap();
    app.write(json!([app.offline("1")]));
    app.import().unwrap();
    let mut episode = app.queue().entries().unwrap()[0].item.clone();
    episode.kind = ItemKind::Episode;
    episode.series_id = Some("show".into());
    episode.season_number = Some(2);
    let lookup = |item: &MediaItem| app.store.legacy_mark_key("s".into(), item.clone()).unwrap();
    assert_eq!(lookup(&episode), None);
    let series = MediaItem {
        kind: ItemKind::Series,
        id: "show".into(),
        tmdb_id: Some("999".into()),
        ..episode.clone()
    };
    let db = Connection::open(app.base.join("db")).unwrap();
    db.execute(
        "INSERT INTO index_accounts(server_id,account) VALUES('s',?1)",
        [&app.scope],
    )
    .unwrap();
    db.execute("INSERT INTO index_items (server_id,item_id,kind,name,norm,initials,pinyin,json) VALUES('s','show','series','Show','','','',?1)",params![serde_json::to_string(&series).unwrap()]).unwrap();
    assert_eq!(app.marks()[lookup(&episode).unwrap()]["introEnd"], 92000);
    episode.season_number = Some(1);
    assert_eq!(app.marks()[lookup(&episode).unwrap()]["introEnd"], 11000);
    db.execute("UPDATE servers SET user_id='switched'", [])
        .unwrap();
    assert_eq!(lookup(&episode), None);
}

#[test]
fn marks_migrate_on_edit_and_share_by_work_and_season() {
    use viora_engine::SegmentMark;
    let app = Install::new();
    app.write(json!([app.offline("1")]));
    app.import().unwrap();
    let mut item = app.queue().entries().unwrap().remove(0).item;
    let db = &app.store;
    db.set_setting(
        "player.manualSegments".into(),
        Some(
            json!({
                "s/show#s1":{"introEnd":12000}, "s/1":{"creditsFromEnd":10000}
            })
            .to_string(),
        ),
    )
    .unwrap();
    let mark = SegmentMark {
        intro_start_ms: Some(0),
        ..Default::default()
    };
    let get = |server: &str, i: &MediaItem| db.segment_mark(server.into(), i.clone()).unwrap();
    assert_eq!(get("s", &item).credits_from_end_ms, Some(10000));
    db.save_segment_mark("s".into(), item.clone(), mark.clone())
        .unwrap();
    assert_eq!(app.marks()["tmdb:movie:123"]["introStart"], 0);
    assert_eq!(db.segment_mark_count().unwrap(), 2);
    item.id = "other".into();
    assert_eq!(get("b", &item), mark);
    item.kind = ItemKind::Episode;
    item.series_id = Some("show".into());
    item.series_name = Some("Ｌｏｋｉ Season 1".into());
    item.season_number = Some(1);
    assert_eq!(get("s", &item).intro_end_ms, Some(12000));
    db.save_segment_mark("s".into(), item.clone(), mark.clone())
        .unwrap();
    assert!(app.marks().get("s/show#s1").is_none());
    assert_eq!(get("s", &item), mark);
    item.series_id = Some("other-show".into());
    item.series_name = Some("Loki".into());
    item.year = Some(2022);
    item.tmdb_id = Some("456".into());
    assert_eq!(get("b", &item), SegmentMark::default());
    item.season_number = Some(2);
    assert_eq!(get("b", &item), SegmentMark::default());
    let mut mixed = app.marks();
    mixed["old/server-item"] = json!({"introEnd":1000});
    db.set_setting("player.manualSegments".into(), Some(mixed.to_string()))
        .unwrap();
    assert_eq!(db.segment_mark_count().unwrap(), 3);
    db.clear_segment_marks().unwrap();
    assert_eq!(db.segment_mark_count().unwrap(), 0);
}

#[test]
fn movie_key_provider_priority_and_title_year() {
    let app = Install::new();
    app.write(json!([app.offline("1")]));
    app.import().unwrap();
    let mut item = app.queue().entries().unwrap().remove(0).item;
    let key = |i: &MediaItem| {
        app.store
            .legacy_mark_key("s".into(), i.clone())
            .unwrap()
            .unwrap()
    };
    item.imdb_id = Some("tt1".into());
    item.tvdb_id = Some("2".into());
    assert_eq!(key(&item), "tmdb:movie:123");
    item.tmdb_id = None;
    assert_eq!(key(&item), "imdb:movie:tt1");
    item.imdb_id = None;
    assert_eq!(key(&item), "tvdb:movie:2");
    item.tvdb_id = None;
    assert_eq!(key(&item), "title:movie:film:2021");
}

#[tokio::test]
async fn local_stop_survives_no_account_and_failed_delivery() {
    use viora_engine::{ffi::ServerAccount, models::ReportKind::*, ClientIdentity};
    let app = Install::new();
    app.write(json!([app.offline("1")]));
    app.import().unwrap();
    let db = &app.store;
    let find =
        |scope: &str, source| db.playable_download("s".into(), "1".into(), scope.into(), source);
    assert!(find("wrong", None).is_none());
    assert!(find(&app.scope, Some("wrong".into())).is_none());
    let entry = find(&app.scope, None).unwrap();
    let open = |account| {
        db.clone().open_playback(
            "s".into(),
            app.scope.clone(),
            account,
            entry.source.clone(),
            None,
            Some(entry.id.clone()),
        )
    };
    let run = open(None).unwrap();
    assert!(!run.record(Progress, 12345, false, false).unwrap());
    assert!(!run.record(Stopped, 23000, false, false).unwrap());
    assert_eq!(find(&app.scope, None).unwrap().position_ms, 23000);
    assert_eq!(db.pending_reports().unwrap()[0].position_ms, 23000);
    assert!(db
        .last_played(app.scope.clone(), "1".into())
        .unwrap()
        .is_some());
    let account = ServerAccount::new(
        ServerKind::Emby,
        "http://127.0.0.1:1".into(),
        "alice".into(),
        ClientIdentity::new("install", "tv", "1"),
    )
    .unwrap();
    account
        .restore("alice-id".into(), "token".into())
        .await
        .unwrap();
    let next = open(Some(account)).unwrap();
    assert!(next.record(Stopped, 84000, false, true).unwrap());
    assert!(next.flush().await.is_err());
    assert!(find(&app.scope, None).unwrap().played);
    let pending = db.pending_reports().unwrap();
    assert_eq!(pending.len(), 1);
    assert_eq!(pending[0].position_ms, 85000);
    assert_eq!(pending[0].source_id, "version");
    assert!(pending[0].play_session_id.is_some());
    fs::write(&entry.path, b"x").unwrap();
    assert!(find(&app.scope, None).is_none());
    app.queue().remove(entry.id.clone()).unwrap();
    assert!(open(None).is_err());
}

#[test]
fn offline_episode_list_is_scoped_deduplicated_and_skips_incomplete_files() {
    let app = Install::new();
    let episode = |id: &str, series: &str, source: &str| {
        let mut row = app.offline(id);
        row["item"]["k"] = json!(3);
        row["item"]["si"] = json!(series);
        row["source"]["id"] = json!(source);
        row
    };
    let last = episode("3", "show", "hd");
    app.write(json!([
        episode("1", "show", "hd"),
        episode("1", "show", "sd"),
        episode("2", "another", "hd"),
        last
    ]));
    app.import().unwrap();
    fs::write(last["path"].as_str().unwrap(), b"x").unwrap();
    let episodes = |server: &str, scope: &str| {
        app.store
            .downloaded_episodes(server.into(), scope.into(), "show".into())
            .unwrap()
    };
    assert!(episodes("s", "other").is_empty());
    assert!(episodes("other", &app.scope).is_empty());
    let found = episodes("s", &app.scope);
    let calendar = app
        .store
        .downloaded_for_series(
            "s".into(),
            app.scope.clone(),
            vec!["show".into(), "another".into(), "show".into()],
        )
        .unwrap();
    let mut ids: Vec<_> = calendar.into_iter().map(|e| e.id).collect();
    ids.sort();
    assert_eq!(ids, ["1", "2"]);
    assert_eq!(found.len(), 1);
    assert_eq!(found[0].id, "1");
}

#[tokio::test]
async fn confirmed_seen_replaces_only_older_offline_stops_for_that_episode() {
    use viora_engine::models::ReportKind::Stopped;
    let app = Install::new();
    let mut row = app.offline("1");
    row["item"]["k"] = json!(3);
    row["item"]["si"] = json!("show");
    app.write(json!([row]));
    app.import().unwrap();
    let db = &app.store;
    let local = || {
        db.playable_download("s".into(), "1".into(), app.scope.clone(), None)
            .unwrap()
    };
    let entry = local();
    let run = db
        .clone()
        .open_playback(
            "s".into(),
            app.scope.clone(),
            None,
            entry.source,
            None,
            Some(entry.id),
        )
        .unwrap();
    run.record(Stopped, 23_000, false, false).unwrap();
    let at = local().progress_ms.unwrap();
    let mark = |scope: &str, start| {
        db.confirm_episode_played("s".into(), scope.into(), entry.item.clone(), start)
            .unwrap()
    };
    mark("other", at);
    mark(&app.scope, at - 1);
    assert_eq!(local().position_ms, 23_000);
    assert_eq!(db.pending_reports().unwrap().len(), 1);
    mark(&app.scope, at);
    assert!(local().played);
    assert_eq!(local().position_ms, 0);
    assert!(db.pending_reports().unwrap().is_empty());
    let episode = db
        .downloaded_episodes("s".into(), app.scope.clone(), "show".into())
        .unwrap()
        .remove(0);
    assert!(episode.user_data.unwrap().played);
}

#[test]
fn conflicting_secondary_ids_and_switched_accounts_cannot_reuse_or_clear_marks() {
    use viora_engine::SegmentMark;
    let app = Install::new();
    app.write(json!([app.offline("1")]));
    app.import().unwrap();
    let mut a = app.queue().entries().unwrap().remove(0).item;
    let store = &app.store;
    a.imdb_id = Some("tt001".into());
    let mut b = a.clone();
    b.imdb_id = Some("tt002".into());
    let mark = SegmentMark {
        intro_end_ms: Some(20_000),
        ..Default::default()
    };
    let blank = SegmentMark::default();
    store
        .save_segment_mark("s".into(), a.clone(), mark.clone())
        .unwrap();
    assert_eq!(store.segment_mark("b".into(), b.clone()).unwrap(), blank);
    store
        .save_segment_mark("b".into(), b.clone(), blank.clone())
        .unwrap();
    assert_eq!(store.segment_mark("s".into(), a).unwrap(), mark);

    b.kind = ItemKind::Episode;
    b.series_name = Some("Remake".into());
    b.series_id = Some("series".into());
    b.season_number = Some(1);
    store
        .save_segment_mark("s".into(), b.clone(), mark.clone())
        .unwrap();
    assert_eq!(store.segment_mark("s".into(), b.clone()).unwrap(), mark);
    let db = Connection::open(app.base.join("db")).unwrap();
    db.execute("UPDATE servers SET user_id='another-account'", [])
        .unwrap();
    assert_eq!(store.segment_mark("s".into(), b).unwrap(), blank);
}
