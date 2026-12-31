//! Local index: search, cross-server matching, balanced latest and a full
//! sync from a synthetic Emby server.
mod common;

use std::collections::HashMap;

use common::{identity, query, serve};
use serde_json::{json, Value};
use viora_engine::ffi::ServerAccount;
use viora_engine::index::{
    balanced_latest, group_titles, replace_for_test, sync_index, ServerItem, TitleProbe,
};
use viora_engine::models::{ItemKind, MediaItem, ServerKind, UserData};
use viora_engine::store::Store;

fn item(
    id: &str,
    name: &str,
    kind: ItemKind,
    year: i32,
    tmdb: Option<&str>,
    added: i64,
) -> MediaItem {
    MediaItem {
        name: name.into(),
        kind,
        year: Some(year),
        tmdb_id: tmdb.map(Into::into),
        added_ms: Some(added),
        user_data: Some(UserData {
            position_ms: 5,
            played: true,
            ..Default::default()
        }),
        ..common::poster_item(id, None)
    }
}

fn copy(server: &str, it: MediaItem) -> ServerItem {
    ServerItem {
        server_id: server.into(),
        item: it,
    }
}

fn ids(titles: &[viora_engine::index::AggregatedTitle]) -> Vec<Vec<String>> {
    titles
        .iter()
        .map(|t| {
            t.copies
                .iter()
                .map(|c| format!("{}/{}", c.server_id, c.item.id))
                .collect()
        })
        .collect()
}

fn emby_scope(server: &str) -> String {
    viora_engine::store::account_scope(
        server.into(),
        ServerKind::Emby,
        "me".into(),
        Some("u".into()),
    )
}

fn seeded() -> std::sync::Arc<Store> {
    let store = Store::in_memory().unwrap();
    store
        .bind_index_accounts(HashMap::from([
            ("a".into(), emby_scope("a")),
            ("b".into(), "acc-b".into()),
        ]))
        .unwrap();
    let a = vec![
        item("1", "時光代理人", ItemKind::Series, 2021, None, 300),
        item("2", "流浪地球2", ItemKind::Movie, 2023, Some("842675"), 200),
        item("3", "Iron Man", ItemKind::Movie, 2008, Some("1726"), 100),
        item("ep", "第1集", ItemKind::Episode, 2021, None, 400),
    ];
    let b = vec![
        item("x", "时光代理人 第二季", ItemKind::Series, 2022, None, 50),
        item(
            "y",
            "The Wandering Earth II",
            ItemKind::Movie,
            2023,
            Some("842675"),
            40,
        ),
        item("z", "Iron Man", ItemKind::Movie, 1990, None, 30),
    ];
    assert!(replace_for_test(&store, "a", &emby_scope("a"), &a));
    assert!(replace_for_test(&store, "b", "acc-b", &b));
    store
}

#[test]
fn full_refresh_keeps_unchanged_rows_and_rolls_back_a_failed_diff() {
    let path = std::env::temp_dir().join(format!(
        "viora-diff-{}.db",
        viora_engine::net::random_hex(2)
    ));
    let store = Store::open(path.to_string_lossy().into()).unwrap();
    store
        .bind_index_accounts([("s".into(), "a".into())].into())
        .unwrap();
    let mut rows = vec![
        item("kept", "重庆", ItemKind::Movie, 2021, None, 0),
        item("edit", "昨日", ItemKind::Movie, 2021, None, 1),
        item("gone", "过去", ItemKind::Movie, 2021, None, 2),
    ];
    assert!(replace_for_test(&store, "s", "a", &rows));
    let db = rusqlite::Connection::open(&path).unwrap();
    db.execute_batch(
        "CREATE TRIGGER no_delete BEFORE DELETE ON index_items WHEN OLD.item_id='kept'
            BEGIN SELECT RAISE(ABORT, 'unchanged row deleted'); END;
         CREATE TRIGGER no_update BEFORE UPDATE ON index_items WHEN OLD.item_id='kept'
            BEGIN SELECT RAISE(ABORT, 'unchanged row updated'); END;
         CREATE TRIGGER fail_insert BEFORE INSERT ON index_items WHEN NEW.item_id='new'
            BEGIN SELECT RAISE(ABORT, 'simulated insert failure'); END;",
    )
    .unwrap();
    rows[0].user_data = None; // Per-user data must not dirty a shared title.
    rows[1].name = "明日".into();
    rows[2] = item("new", "未来", ItemKind::Series, 2022, None, 3);
    let find = |q: &str| ids(&store.search_index(q.into(), 10).unwrap());
    assert!(!replace_for_test(&store, "s", "a", &rows));
    assert_eq!(find("过去"), [["s/gone"]]);
    assert_eq!(find("昨日"), [["s/edit"]]);
    db.execute_batch("DROP TRIGGER fail_insert").unwrap();
    assert!(replace_for_test(&store, "s", "a", &rows));
    assert_eq!(find("cq"), [["s/kept"]]);
    assert_eq!(find("mingri"), [["s/edit"]]);
    assert_eq!(find("未来"), [["s/new"]]);
    assert!(find("过去").is_empty() && find("昨日").is_empty());
    drop(db);
    drop(store);
    std::fs::remove_file(path).unwrap();
}

#[test]
fn held_reader_defers_wal_trim_without_losing_a_committed_index() {
    let path =
        std::env::temp_dir().join(format!("viora-wal-{}.db", viora_engine::net::random_hex(2)));
    let wal = path.with_extension("db-wal");
    let store = Store::open(path.to_string_lossy().into()).unwrap();
    store
        .bind_index_accounts([("s".into(), "a".into())].into())
        .unwrap();
    let reader = rusqlite::Connection::open(&path).unwrap();
    reader
        .execute_batch("BEGIN; SELECT count(*) FROM index_items;")
        .unwrap();
    let mut row = item("kept", "重庆", ItemKind::Movie, 2021, None, 1);
    row.overview = Some("x".repeat(9 * 1024 * 1024));
    let rows = [row];
    assert!(replace_for_test(&store, "s", "a", &rows));
    assert_eq!(store.index_count("s".into()).unwrap(), 1);
    assert!(std::fs::metadata(&wal).unwrap().len() > 8 * 1024 * 1024);
    reader.execute_batch("ROLLBACK").unwrap();
    assert!(replace_for_test(&store, "s", "a", &rows));
    // Trimmed after the page; only the closing timestamp update remains.
    assert!(std::fs::metadata(&wal).unwrap().len() < 64 * 1024);
    drop(reader);
    drop(store);
    let store = Store::open(path.to_string_lossy().into()).unwrap();
    assert_eq!(store.index_count("s".into()).unwrap(), 1);
    store.remove_server("s".into()).unwrap();
    assert_eq!(store.index_count("s".into()).unwrap(), 0);
    assert!(std::fs::metadata(wal).unwrap().len() < 8 * 1024 * 1024);
    drop(store);
    std::fs::remove_file(path).unwrap();
}

#[test]
#[ignore = "on-disk comparison for a 105,733-title server"]
fn large_snapshot_wal_and_search() {
    use std::time::Instant;
    let path = std::env::temp_dir().join(format!(
        "viora-scale-{}.db",
        viora_engine::net::random_hex(2)
    ));
    let store = Store::open(path.to_string_lossy().into()).unwrap();
    store
        .bind_index_accounts([("s".into(), "a".into())].into())
        .unwrap();
    let polyphones = std::env::var_os("VIORA_POLYPHONES").is_some();
    let rows = (0..105_733)
        .map(|i| {
            let name = [
                "星球大冒险",
                "Galaxy Travel",
                "漫长的季节",
                "长安十二时辰",
                "New World",
                "重庆银行",
                "地球",
                "The Office",
            ][i % 8];
            let mut row = item(
                &i.to_string(),
                &if polyphones {
                    format!("重庆银行长安音乐星球{i}")
                } else {
                    format!("{name} {i}")
                },
                ItemKind::Movie,
                2020,
                Some(&i.to_string()),
                ((i * 7321) % 105_733) as i64,
            );
            row.overview = Some("电影简介".repeat(60));
            row
        })
        .collect::<Vec<_>>();
    let sample = &rows[100_000].name;
    eprintln!(
        "sample pinyin={} initials={}",
        viora_engine::title::title_pinyin(sample).len(),
        viora_engine::title::title_initials(sample).len()
    );
    let size = |path: &std::path::Path| std::fs::metadata(path).map_or(0, |m| m.len());
    for pass in 1..=2 {
        let start = Instant::now();
        assert!(replace_for_test(&store, "s", "a", &rows));
        eprintln!(
            "sync {pass} time={:?} database={} wal={}",
            start.elapsed(),
            size(&path),
            size(&path.with_extension("db-wal"))
        );
        for q in ["x", "重庆", "nomatch"] {
            let start = Instant::now();
            let hits = store.search_index(q.into(), 100).unwrap().len();
            eprintln!("search {q} time={:?} hits={hits}", start.elapsed());
            assert_eq!(hits, if q == "nomatch" { 0 } else { 100 });
        }
    }
    drop(store);
    std::fs::remove_file(path).unwrap();
}

#[test]
fn counts_movies_and_series_apart() {
    let store = seeded();
    let a = store.index_counts("a".into()).unwrap();
    assert_eq!((a.movies, a.series), (2, 1), "episodes don't count");
    let none = store.index_counts("nobody".into()).unwrap();
    assert_eq!((none.movies, none.series), (0, 0));
}

#[test]
fn a_later_polyphone_must_not_hide_changan() {
    let store = seeded();
    let rows = [
        item("lychee", "长安的荔枝", ItemKind::Series, 2025, None, 2),
        item("tale", "长安诡事传", ItemKind::Movie, 2023, None, 1),
    ];
    assert!(replace_for_test(&store, "a", &emby_scope("a"), &rows));
    let find = |q: &str| ids(&store.search_index(q.into(), 10).unwrap());
    assert_eq!(find("changan"), [["a/lychee"], ["a/tale"]]);
    assert_eq!(find("cagsz"), [["a/tale"]]);
}

#[test]
fn search_by_chinese_pinyin_and_initials() {
    let store = seeded();
    assert_eq!(
        store.index_count("a".into()).unwrap(),
        3,
        "episodes are not indexed"
    );
    assert_eq!(
        ids(&store.search_index("时光".into(), 50).unwrap()),
        [["a/1", "b/x"]]
    );
    assert_eq!(
        ids(&store.search_index("sgdlr".into(), 50).unwrap()),
        [["a/1", "b/x"]]
    );
    // Only matching rows are grouped: the English copy is not among them.
    assert_eq!(
        ids(&store.search_index("liulang".into(), 50).unwrap()),
        [["a/2"]]
    );
    // Same name 18 years apart without ids: two titles.
    assert_eq!(
        ids(&store.search_index("iron man".into(), 50).unwrap()),
        [vec!["a/3"], vec!["b/z"]]
    );
    assert!(store.search_index(" ！ ".into(), 50).unwrap().is_empty());
    let hit = &store.search_index("时光代理人".into(), 1).unwrap()[0].copies[0].item;
    assert!(
        hit.user_data.is_none(),
        "per-user progress stays out of the shared index"
    );
}

#[test]
fn detail_copies_reject_conflicts_even_when_another_id_matches() {
    let store = seeded();
    let movie = |id, name, year, tmdb| item(id, name, ItemKind::Movie, year, tmdb, 1);
    let mut rows = vec![
        movie("imdb", "Other", 1990, Some("conflict")),
        movie("tvdb", "Another", 1980, None),
        movie("alias", "別名", 2022, None),
        movie("name", "時光！", 2024, None),
        movie("old", "时光", 2021, None),
        movie("wrong", "时光", 2023, Some("999")),
        movie("tmdb", "Other", 2020, Some("42")),
        item("series", "时光", ItemKind::Series, 2023, Some("42"), 1),
    ];
    rows[0].imdb_id = Some("tt1".into());
    rows[1].tvdb_id = Some("90".into());
    rows[2].original_title = Some("Time (2022)".into());
    assert!(replace_for_test(&store, "a", &emby_scope("a"), &rows));
    let probe = TitleProbe {
        kind: ItemKind::Movie,
        name: "时光".into(),
        original_title: Some("ＴＩＭＥ".into()),
        year: Some(2023),
        tmdb_id: Some("42".into()),
        imdb_id: Some("tt1".into()),
        tvdb_id: Some(" 90 ".into()),
    };
    let mut result: Vec<_> = store
        .index_copies(probe)
        .unwrap()
        .into_iter()
        .map(|c| c.item.id)
        .collect();
    result.sort();
    assert_eq!(result, ["alias", "name", "tmdb", "tvdb"]);
}

#[test]
fn matches_and_tmdb_lookup() {
    let store = seeded();
    let wandering = item("q", "流浪地球 2", ItemKind::Movie, 2023, Some("842675"), 0);
    let found: Vec<String> = store
        .index_matches(wandering)
        .unwrap()
        .iter()
        .map(|c| c.item.id.clone())
        .collect();
    assert_eq!(found, ["2", "y"]);
    let by_tmdb = store
        .index_by_tmdb(ItemKind::Movie, "1726".into(), None)
        .unwrap();
    assert_eq!(by_tmdb.len(), 1);
    assert!(store
        .index_by_tmdb(ItemKind::Series, "1726".into(), None)
        .unwrap()
        .is_empty());
}

#[test]
fn rebinding_another_account_drops_its_index() {
    let store = seeded();
    store
        .bind_index_accounts(HashMap::from([
            ("a".into(), emby_scope("a")),
            ("b".into(), "other".into()),
        ]))
        .unwrap();
    assert_eq!(
        (
            store.index_count("a".into()).unwrap(),
            store.index_count("b".into()).unwrap()
        ),
        (3, 0)
    );
    assert!(store.index_synced_at("a".into()).unwrap().is_some());
    assert!(store.index_synced_at("b".into()).unwrap().is_none());
    // A sync fetched under the old account is not written.
    assert!(!replace_for_test(
        &store,
        "b",
        "acc-b",
        &[item("x", "X", ItemKind::Movie, 1, None, 1)]
    ));
    store.remove_server("a".into()).unwrap();
    assert_eq!(store.index_count("a".into()).unwrap(), 0);
}

#[test]
fn rebinding_purges_orphan_titles_even_when_the_server_id_is_reused() {
    let path = std::env::temp_dir().join(format!(
        "viora-rebind-{}.db",
        viora_engine::net::random_hex(2)
    ));
    {
        let store = Store::open(path.to_string_lossy().into()).unwrap();
        let ids = ["s", "s1", "s10", "影视"];
        store
            .bind_index_accounts(ids.map(|id| (id.into(), "old".into())).into())
            .unwrap();
        for id in ids {
            assert!(replace_for_test(
                &store,
                id,
                "old",
                &[common::poster_item("movie", None)]
            ));
        }
        // Simulate missing account rows at both ends of the server index.
        let db = rusqlite::Connection::open(&path).unwrap();
        db.execute(
            "DELETE FROM index_accounts WHERE server_id IN ('s', '影视')",
            [],
        )
        .unwrap();
        store
            .bind_index_accounts([("s".into(), "new".into()), ("s10".into(), "old".into())].into())
            .unwrap();
        assert_eq!(
            ids.map(|id| store.index_count(id.into()).unwrap()),
            [0, 0, 1, 0]
        );
        assert!(replace_for_test(&store, "s", "new", &[]));
        store.bind_index_accounts(HashMap::new()).unwrap();
        assert!(!replace_for_test(&store, "s", "new", &[]));
        assert_eq!(store.index_count("s10".into()).unwrap(), 0);
    }
    std::fs::remove_file(path).unwrap();
}

#[test]
fn invisible_servers_cannot_take_search_slots_or_home_quota() {
    let store = Store::in_memory().unwrap();
    let visible = "家里\\\"的 NAS";
    store
        .bind_index_accounts([("hidden".into(), "a".into()), (visible.into(), "b".into())].into())
        .unwrap();
    let mut hidden: Vec<_> = (0..100)
        .map(|i| {
            item(
                &format!("h{i}"),
                &format!("pixel{i}"),
                ItemKind::Movie,
                2023,
                None,
                500 + i,
            )
        })
        .collect();
    // These old hits would displace two visible rows in the final ranking.
    hidden.push(item("exact", "P", ItemKind::Movie, 2023, None, 1));
    hidden.push(item("initial", "片", ItemKind::Movie, 2023, None, 2));
    let visible_rows: Vec<_> = (0..30)
        .map(|i| {
            item(
                &format!("v{i}"),
                &format!("planet{i}"),
                ItemKind::Movie,
                2023,
                None,
                20 + i,
            )
        })
        .collect();
    assert!(replace_for_test(&store, "hidden", "a", &hidden));
    assert!(replace_for_test(&store, visible, "b", &visible_rows));
    let allowed = vec![visible.to_owned()];
    for rows in [
        store
            .search_index_for("p".into(), 24, allowed.clone())
            .unwrap(),
        store.index_latest_for(24, allowed.clone()).unwrap(),
    ] {
        assert_eq!(rows.len(), 24);
        for (i, t) in rows.iter().enumerate() {
            assert_eq!(t.copies.len(), 1);
            assert_eq!(t.copies[0].server_id, visible);
            assert_eq!(t.copies[0].item.id, format!("v{}", 29 - i));
        }
    }
    assert!(store
        .search_index_for("p".into(), 1, vec![])
        .unwrap()
        .is_empty());
    assert!(store.index_latest_for(24, vec![]).unwrap().is_empty());
    assert_eq!(store.index_count("hidden".into()).unwrap(), 102);
    assert_eq!(
        store
            .search_index_for("p".into(), 100, allowed)
            .unwrap()
            .len(),
        30
    );
}

#[test]
fn latest_is_balanced_between_servers() {
    let mut rows: Vec<ServerItem> = (0..10)
        .map(|i| {
            copy(
                "busy",
                item(
                    &format!("b{i}"),
                    &format!("B{i}"),
                    ItemKind::Movie,
                    2000,
                    None,
                    100 - i,
                ),
            )
        })
        .collect();
    rows.push(copy(
        "quiet",
        item("q", "Q", ItemKind::Movie, 2000, None, 1),
    ));
    let picked = balanced_latest(rows, 4);
    assert_eq!(
        ids(&picked),
        [
            vec!["busy/b0"],
            vec!["busy/b1"],
            vec!["busy/b2"],
            vec!["quiet/q"]
        ]
    );

    let store = seeded();
    assert_eq!(
        ids(&store.index_latest(3).unwrap()),
        [vec!["a/1", "b/x"], vec!["a/2", "b/y"], vec!["b/z"]]
    );
}

#[test]
fn grouping_skips_duplicates_and_respects_conflicting_ids() {
    let a = item("1", "Dune", ItemKind::Movie, 2021, Some("438631"), 0);
    let b = item("2", "Dune", ItemKind::Movie, 2021, Some("841"), 0);
    let c = item("3", "沙丘", ItemKind::Movie, 2021, Some("438631"), 0);
    let groups = group_titles(vec![
        copy("s", a.clone()),
        copy("s", a),
        copy("t", b),
        copy("u", c),
    ]);
    assert_eq!(ids(&groups), [vec!["s/1", "u/3"], vec!["t/2"]]);
}

#[tokio::test]
async fn sync_is_full_first_then_incremental() {
    let (base, log) = serve(Box::new(|seen| {
        let path = seen.target.split('?').next().unwrap();
        match path {
            "/emby/Users/u/Views" => (
                200,
                json!({"Items": [
                    {"Id": "m", "Name": "电影", "CollectionType": "movies"},
                    {"Id": "t", "Name": "剧集", "CollectionType": "tvshows"}
                ]})
                .to_string(),
            ),
            "/emby/Users/u/Items" => {
                let rows: Vec<Value> = match query(&seen.target, "ParentId").as_deref() {
                    Some("m") => vec![
                        json!({"Id": "m1", "Name": "星际穿越", "Type": "Movie", "ProductionYear": 2014, "DateCreated": "2024-01-02T03:04:05.0000000Z", "ProviderIds": {"Tmdb": "157336", "Tvdb": ""}}),
                        json!({"Id": "shared", "Name": "Both", "Type": "Movie"}),
                    ],
                    Some(_) => vec![
                        json!({"Id": "s1", "Name": "漫长的季节", "Type": "Series", "DateCreated": "2023-01-01T00:00:00Z", "DateLastMediaAdded": "2024-05-01T00:00:00Z", "ProviderIds": {"Tvdb": "42"}}),
                        json!({"Id": "shared", "Name": "Both", "Type": "Movie"}),
                    ],
                    // Incremental: the whole account, filtered by date.
                    None => {
                        assert!(query(&seen.target, "MinDateLastSaved")
                            .unwrap()
                            .ends_with('Z'));
                        vec![json!({"Id": "new", "Name": "新片", "Type": "Movie"})]
                    }
                };
                let total = rows.len();
                (
                    200,
                    json!({"Items": rows, "TotalRecordCount": total}).to_string(),
                )
            }
            _ => (404, "{}".into()),
        }
    }));
    let account = ServerAccount::new(ServerKind::Emby, base, "me".into(), identity()).unwrap();
    account.restore("u".into(), "tok".into()).await.unwrap();
    let store = Store::in_memory().unwrap();
    let unbound = sync_index(
        store.clone(),
        account.clone(),
        "srv".into(),
        emby_scope("srv"),
        false,
    )
    .await
    .unwrap_err();
    assert!(
        unbound.to_string().contains("bind_index_accounts"),
        "{unbound}"
    );
    store
        .bind_index_accounts(HashMap::from([("srv".into(), emby_scope("srv"))]))
        .unwrap();

    let first = sync_index(
        store.clone(),
        account.clone(),
        "srv".into(),
        emby_scope("srv"),
        false,
    )
    .await
    .unwrap();
    assert_eq!((first.full, first.titles, first.written), (true, 3, true));
    let requests = log.lock().unwrap().len();
    let second = sync_index(
        store.clone(),
        account.clone(),
        "srv".into(),
        emby_scope("srv"),
        false,
    )
    .await
    .unwrap();
    assert_eq!((second.full, second.titles), (false, 1));
    assert_eq!(
        log.lock().unwrap().len(),
        requests + 1,
        "one request for what changed"
    );
    assert_eq!(store.index_count("srv".into()).unwrap(), 4);
    // A forced rebuild drops what the server no longer lists.
    let third = sync_index(
        store.clone(),
        account,
        "srv".into(),
        emby_scope("srv"),
        true,
    )
    .await
    .unwrap();
    assert!(third.full);
    assert_eq!(store.index_count("srv".into()).unwrap(), 3);

    let series = &store.search_index("mcdjj".into(), 5).unwrap()[0].copies[0].item;
    assert_eq!(
        (
            series.id.as_str(),
            series.tvdb_id.as_deref(),
            series.added_ms
        ),
        ("s1", Some("42"), Some(1_714_521_600_000))
    );
    let movie = &store.search_index("星际".into(), 5).unwrap()[0].copies[0].item;
    assert_eq!(
        (
            movie.tmdb_id.as_deref(),
            movie.tvdb_id.as_deref(),
            movie.added_ms
        ),
        (Some("157336"), None, Some(1_704_164_645_000))
    );
}

#[test]
fn tmdb_lookup_only_falls_back_to_imdb_when_either_tmdb_is_absent() {
    let store = seeded();
    let titles = [Some("1"), Some("2"), None].map(|tmdb| {
        let mut row = item(tmdb.unwrap_or("3"), "Dune", ItemKind::Movie, 2021, tmdb, 0);
        row.imdb_id = Some("tt1".into());
        row
    });
    assert!(replace_for_test(&store, "a", &emby_scope("a"), &titles));
    let find = |id: &str| {
        let mut ids: Vec<_> = store
            .index_by_tmdb(ItemKind::Movie, id.into(), Some("tt1".into()))
            .unwrap()
            .into_iter()
            .map(|c| c.item.id)
            .collect();
        ids.sort();
        ids
    };
    assert_eq!(find("1"), ["1", "3"]);
    assert_eq!(find(""), ["1", "2", "3"]);
    assert_eq!(find(" 2 "), ["2", "3"]);
}

#[test]
fn year_extremes_do_not_wrap_into_neighboring_years() {
    let rows = [i32::MIN, i32::MAX].map(|y| {
        copy(
            "s",
            item(&y.to_string(), "Dune", ItemKind::Movie, y, None, 0),
        )
    });
    assert!(!viora_engine::index::same_title(
        rows[0].item.clone(),
        rows[1].item.clone()
    ));
    assert_eq!(group_titles(rows.to_vec()).len(), 2);
}

#[tokio::test]
async fn bad_library_listing_must_not_clear_the_last_good_snapshot() {
    for views in [
        json!({"Items":[{"Name":"Missing ID", "CollectionType":"movies"}]}),
        json!({"Items":[], "TotalRecordCount":2}),
    ] {
        let store = seeded();
        let (base, _) = serve(Box::new(move |_| (200, views.to_string())));
        let account = ServerAccount::new(ServerKind::Emby, base, "me".into(), identity()).unwrap();
        account.restore("u".into(), "tok".into()).await.unwrap();
        let result = sync_index(store.clone(), account, "a".into(), emby_scope("a"), true).await;
        assert_eq!(store.index_count("a".into()).unwrap(), 3);
        assert!(matches!(
            result,
            Err(viora_engine::Error::InvalidResponse(_))
        ));
    }
}

#[tokio::test]
async fn slower_full_sync_cannot_replace_a_newer_snapshot() {
    // Hold a real HTTP response until another sync has committed. No clock sleeps.
    let store = seeded();
    let (arrived, ready) = tokio::sync::oneshot::channel();
    let arrived = std::sync::Mutex::new(Some(arrived));
    let (resume, release) = std::sync::mpsc::channel();
    let release = std::sync::Mutex::new(release);
    let (slow, _) = serve(Box::new(move |s| {
        if s.target.ends_with("/Views") {
            arrived.lock().unwrap().take().unwrap().send(()).unwrap();
            release
                .lock()
                .unwrap()
                .recv_timeout(std::time::Duration::from_secs(10))
                .unwrap();
        }
        (200, json!({"Items":[]}).to_string())
    }));
    let (fast, _) = serve(Box::new(|s| {
        let body = if s.target.ends_with("/Views") {
            json!({"Items":[{"Id":"lib","CollectionType":"movies"}]})
        } else {
            json!({"Items":[{"Id":"1","Type":"Movie","Name":"Fresh"}],"TotalRecordCount":1})
        };
        (200, body.to_string())
    }));
    let start = |base| {
        let store = store.clone();
        tokio::spawn(async move {
            let account =
                ServerAccount::new(ServerKind::Emby, base, "me".into(), identity()).unwrap();
            account.restore("u".into(), "tok".into()).await.unwrap();
            sync_index(store, account, "a".into(), emby_scope("a"), true)
                .await
                .unwrap()
                .written
        })
    };
    let first = start(slow);
    tokio::time::timeout(std::time::Duration::from_secs(10), ready)
        .await
        .unwrap()
        .unwrap();
    assert!(start(fast).await.unwrap());
    resume.send(()).unwrap();
    assert!(!first.await.unwrap());
    assert_eq!(
        ids(&store.search_index("fresh".into(), 10).unwrap()),
        [["a/1"]]
    );
}

#[test]
fn invalid_limits_and_blank_bindings_fail_without_touching_the_index() {
    let store = seeded();
    for bad in [
        store.bind_index_accounts(HashMap::from([("a".into(), " ".into())])),
        store.search_index("x".into(), 0).map(drop),
        store.index_latest(201).map(drop),
        store
            .index_by_tmdb(ItemKind::Movie, " ".into(), None)
            .map(drop),
    ] {
        assert!(matches!(bad, Err(viora_engine::Error::InvalidArgument(_))));
    }
    assert_eq!(store.index_count("a".into()).unwrap(), 3);
}

#[test]
fn first_server_copy_wins_even_if_the_live_response_changed_ids() {
    let a = item("42", "Dune", ItemKind::Movie, 2021, Some("1"), 0);
    let b = item("42", "Dune", ItemKind::Movie, 2021, Some("2"), 0);
    let c = item("43", "Dune", ItemKind::Movie, 2021, Some("3"), 0);
    for gaps in [false, true] {
        let mut rows = vec![
            copy("s", a.clone()),
            copy("s", b.clone()),
            copy("s", c.clone()),
            copy("t", b.clone()),
        ];
        if gaps {
            rows.push(copy(
                "s",
                item("44", "Other", ItemKind::Series, 2020, None, 0),
            ));
        }
        let groups = group_titles(rows);
        assert_eq!(
            ids(&groups[..3]),
            [vec!["s/42"], vec!["s/43"], vec!["t/42"]]
        );
        assert_eq!(groups[0].copies[0].item.tmdb_id.as_deref(), Some("1"));
    }
}

#[test]
fn upgrading_v9_keeps_copy_order_and_searchable_ids_after_replacement() {
    let path = std::env::temp_dir().join(format!(
        "viora-search-{}.db",
        viora_engine::net::random_hex(2)
    ));
    let open = || Store::open(path.to_string_lossy().into()).unwrap();
    let mut rows = [
        item("first", "星球", ItemKind::Movie, 2021, None, 55),
        item("second", "星球", ItemKind::Movie, 2021, None, 5),
        item("third", "Planet", ItemKind::Movie, 2021, Some("42"), 10),
        item("fourth", "World", ItemKind::Movie, 2021, None, 20),
        item("fifth", "Earth", ItemKind::Movie, 2021, None, 30),
    ];
    rows[3].original_title = Some("地 球".into());
    rows[3].imdb_id = Some("tt42".into());
    rows[4].tvdb_id = Some("504".into());
    {
        let store = open();
        store
            .bind_index_accounts([("s".into(), "a".into())].into())
            .unwrap();
        assert!(replace_for_test(&store, "s", "a", &rows));
    }
    common::older_schema(&rusqlite::Connection::open(&path).unwrap(), 9);
    {
        let store = open();
        let alias = TitleProbe {
            kind: ItemKind::Movie,
            name: "地球".into(),
            original_title: None,
            year: None,
            tmdb_id: None,
            imdb_id: None,
            tvdb_id: None,
        };
        assert_eq!(store.index_copies(alias).unwrap()[0].item.id, "fourth");
        let mut probe = item("q", "星球", ItemKind::Movie, 2021, Some("42"), 0);
        probe.imdb_id = rows[3].imdb_id.clone();
        probe.tvdb_id = rows[4].tvdb_id.clone();
        assert_eq!(store.index_synced_at("s".into()).unwrap(), Some(1));
        assert_eq!(
            store
                .index_matches(probe)
                .unwrap()
                .into_iter()
                .map(|c| c.item.id)
                .collect::<Vec<_>>(),
            ["third", "fourth", "fifth", "first", "second"]
        );
        assert_eq!(
            ids(&store.search_index("xq".into(), 2).unwrap()),
            [["s/first", "s/second"]]
        );
        assert!(replace_for_test(&store, "s", "a", &rows[3..4]));
        assert!(store.search_index("星".into(), 1).unwrap().is_empty());
        let copies = store
            .index_by_tmdb(ItemKind::Movie, "42".into(), Some("tt42".into()))
            .unwrap();
        assert_eq!(copies.len(), 1);
        assert_eq!(copies[0].item.id, "fourth");
    }
    std::fs::remove_file(path).unwrap();
}

#[test]
fn broad_search_orders_exact_names_then_initials_then_substrings_before_limiting() {
    let store = Store::in_memory().unwrap();
    store
        .bind_index_accounts(HashMap::from([("s".into(), "a".into())]))
        .unwrap();
    let mut rows: Vec<_> = [
        ("literal", "X", 1),
        ("initial", "星", 2),
        ("middle", "火星球", 50),
        ("last", "Max", 50),
        ("prefix", "星球", 60),
        ("other", "重庆", 80),
        ("unknown", "Xtra", 100),
        ("fullwidth", "Ｘ", 10),
    ]
    .into_iter()
    .map(|(id, name, added)| item(id, name, ItemKind::Movie, 2021, Some(id), added))
    .collect();
    rows[6].added_ms = None;
    assert!(replace_for_test(&store, "s", "a", &rows));
    let find = |q: &str, k| ids(&store.search_index(q.into(), k).unwrap());
    let expected = [
        ["s/literal"],
        ["s/fullwidth"],
        ["s/initial"],
        ["s/prefix"],
        ["s/middle"],
        ["s/last"],
        ["s/unknown"],
    ];
    assert_eq!(find("Ｘ", 20), expected);
    assert_eq!(
        find("x", 2),
        expected[..2],
        "old exact names outrank fresh substrings"
    );
    assert_eq!(
        find("x", 3),
        expected[..3],
        "old exact initials also outrank fresh substrings"
    );
    assert_eq!(find("x", 5), expected[..5], "stable tie at the limit");
    assert_eq!(
        find("xq", 20),
        [["s/prefix"]],
        "hxq is not an initials prefix"
    );
    assert_eq!(find("oxing", 20), [["s/middle"]], "interior pinyin");
    for q in ["cq", "zq"] {
        assert_eq!(find(q, 20), [["s/other"]], "a later reading also matches");
    }
    assert!(find(&"x".repeat(50_001), 20).is_empty());
}

#[tokio::test]
async fn a_different_login_must_not_fetch_or_replace_the_bound_index() {
    let store = seeded();
    let (base, log) = serve(Box::new(|_| (200, json!({"Items":[]}).to_string())));
    let account = ServerAccount::new(ServerKind::Emby, base, "me".into(), identity()).unwrap();
    account
        .restore("other-user".into(), "tok".into())
        .await
        .unwrap();
    let result = sync_index(store.clone(), account, "a".into(), emby_scope("a"), true).await;
    assert!(
        matches!(result, Err(viora_engine::Error::InvalidArgument(ref e)) if e.contains("account_scope")),
        "{result:?}"
    );
    assert!(log.lock().unwrap().is_empty());
    assert_eq!(store.index_count("a".into()).unwrap(), 3);
}

#[tokio::test]
async fn a_shifted_or_untyped_page_cannot_delete_existing_titles() {
    for (reason, page) in [
        (
            "wrong_offset",
            json!({"Items":[{"Id":"2","Type":"Movie"}],"TotalRecordCount":2,"StartIndex":0}),
        ),
        (
            "missing_type",
            json!({"Items":[{"Id":"2"}],"TotalRecordCount":2,"StartIndex":1}),
        ),
        (
            "unexpected_media_type",
            json!({"Items":[{"Id":"2","Type":"MusicArtist"}],"TotalRecordCount":2,"StartIndex":1}),
        ),
    ] {
        let store = seeded();
        let before = store.index_synced_at("a".into()).unwrap();
        let (base, _) = serve(Box::new(move |request| {
            let reply = if request.target.ends_with("/Views") {
                json!({"Items":[{"Id":"lib","CollectionType":"movies"}]})
            } else if query(&request.target, "StartIndex").as_deref() == Some("0") {
                json!({"Items":[{"Id":"1","Type":"Movie"}],"TotalRecordCount":2,"StartIndex":0})
            } else {
                page.clone()
            };
            (200, reply.to_string())
        }));
        let account = ServerAccount::new(ServerKind::Emby, base, "me".into(), identity()).unwrap();
        account.restore("u".into(), "tok".into()).await.unwrap();
        let result = sync_index(store.clone(), account, "a".into(), emby_scope("a"), true).await;
        assert_eq!(
            store.index_count("a".into()).unwrap(),
            3,
            "{reason}: {result:?}"
        );
        assert_eq!(store.index_synced_at("a".into()).unwrap(), before);
        let message = result.unwrap_err().to_string();
        assert!(
            message.contains(reason) && message.contains("offset=1"),
            "{message}"
        );
    }
}

#[test]
fn explicit_compaction_preserves_search_and_never_overwrites_a_busy_catalog() {
    let path = std::env::temp_dir().join(format!(
        "viora-reclaim-{}.db",
        viora_engine::net::random_hex(2)
    ));
    let store = Store::open(path.to_string_lossy().into()).unwrap();
    store
        .bind_index_accounts([("s".into(), "a".into())].into())
        .unwrap();
    store
        .set_setting("keep".into(), Some("untouched".into()))
        .unwrap();
    let mut row = item("kept", "重庆银行", ItemKind::Movie, 2021, Some("42"), 42);
    row.overview = Some(r#"trailer mentions ":null" with quotes"#.to_owned());
    row.primary_image_tag = Some("tag".into());
    row.community_rating = Some(8.1);
    let rows = [row];
    assert!(replace_for_test(&store, "s", "a", &rows));
    let db = rusqlite::Connection::open(&path).unwrap();
    let read = || {
        db.query_row("SELECT json FROM index_items", [], |r| {
            r.get::<_, String>(0)
        })
        .unwrap()
    };
    let compact = read();
    assert!(!compact.contains("\"original_title\":null"));
    let legacy = format!(
        "{},\"original_title\":null,\"child_count\":null,\"imdb_id\":null}}",
        &compact[..compact.len() - 1]
    );
    db.execute("UPDATE index_items SET json=?1", [&legacy])
        .unwrap();
    db.execute_batch("CREATE TRIGGER protect BEFORE UPDATE ON index_items BEGIN SELECT RAISE(ABORT,'unexpected rewrite'); END;").unwrap();
    assert!(
        replace_for_test(&store, "s", "a", &rows),
        "an ordinary sync must leave unchanged legacy records alone"
    );
    assert_eq!(read(), legacy);
    assert!(store.compact_index().is_err());
    assert_eq!(read(), legacy);
    db.execute_batch(
        "DROP TRIGGER protect;
        CREATE TABLE retired(data); INSERT INTO retired VALUES(zeroblob(1048576));
        DROP TABLE retired; PRAGMA wal_checkpoint(TRUNCATE); BEGIN IMMEDIATE;",
    )
    .unwrap();
    assert!(
        store.compact_index().is_err(),
        "must defer to a foreground writer"
    );
    db.execute_batch("ROLLBACK").unwrap();
    let before = std::fs::metadata(&path).unwrap().len();
    let search = |q: &str| store.search_index(q.into(), 10).unwrap();
    let titles = search("cq");
    assert_eq!(ids(&titles), [["s/kept"]]);
    assert_eq!(store.compact_index().unwrap(), 1);
    assert!(std::fs::metadata(&path).unwrap().len() < before);
    assert_eq!(read(), compact);
    for q in ["cq", "zq", "重庆", "hongqing"] {
        assert_eq!(search(q), titles);
    }
    assert_eq!(
        store.setting("keep".into()).unwrap().as_deref(),
        Some("untouched")
    );
    assert_eq!(store.compact_index().unwrap(), 0);
    drop(db);
    drop(store);
    std::fs::remove_file(path).unwrap();
}

fn movie_probe() -> TitleProbe {
    TitleProbe {
        kind: ItemKind::Movie,
        name: "沙丘".into(),
        original_title: Some("Dune".into()),
        year: Some(2021),
        tmdb_id: None,
        imdb_id: None,
        tvdb_id: None,
    }
}

#[test]
fn ambiguous_alias_cannot_bridge_ids_or_remakes_in_either_order() {
    use viora_engine::index::{confirmed_copies, same_playback_item, same_title};
    let movie = |id, name, year, tmdb| item(id, name, ItemKind::Movie, year, tmdb, 1);
    let mut a = movie("a", "沙丘", 2021, Some("1"));
    a.original_title = Some("DUNE".into());
    let weak = movie("b", "Dune!", 2021, None);
    let b = movie("c", "Dune", 2021, Some("2"));
    assert!(same_title(a.clone(), weak.clone()));
    assert!(same_playback_item(a.clone(), weak.clone(), false));
    let rows = vec![
        copy("s", a.clone()),
        copy("t", weak.clone()),
        copy("u", b.clone()),
    ];
    assert_eq!(
        ids(&group_titles(rows.clone())),
        [vec!["s/a", "t/b"], vec!["u/c"]]
    );
    for reversed in [false, true] {
        let mut candidates = rows.clone();
        if reversed {
            candidates.reverse();
        }
        assert!(confirmed_copies(movie_probe(), candidates.clone()).is_empty());
        let probe = TitleProbe {
            tmdb_id: Some("1".into()),
            ..movie_probe()
        };
        let versions = confirmed_copies(probe, candidates);
        assert_eq!(versions.len(), 2);
        assert!(versions.iter().all(|v| v.item.id != "c"));
    }
    let neighbor = movie("d", "Dune", 2022, None);
    assert!(same_title(a.clone(), neighbor.clone()));
    assert!(!same_playback_item(a.clone(), neighbor.clone(), false));
    let probe = TitleProbe {
        year: None,
        ..movie_probe()
    };
    assert!(confirmed_copies(
        probe,
        vec![
            copy("x", neighbor),
            copy("y", movie("e", "Dune", 1984, None))
        ]
    )
    .is_empty());

    let mut other = a.clone();
    other.imdb_id = Some("tt2".into());
    a.imdb_id = Some("tt1".into());
    assert!(!same_title(a.clone(), other.clone()));
    assert!(!same_playback_item(a.clone(), other.clone(), true));
    assert_eq!(group_titles(vec![copy("s", a), copy("t", other)]).len(), 2);
}

#[test]
fn episode_preferences_belong_to_the_show_and_handover_checks_sequence() {
    use viora_engine::index::{playback_title_key, same_playback_item};
    let mut ep = item("e", "第 1 集", ItemKind::Episode, 2024, Some("87"), 0);
    ep.season_number = Some(2);
    ep.episode_number = Some(1);
    ep.series_id = Some("local".into());
    let mut remote = ep.clone();
    remote.series_id = Some("elsewhere".into());
    remote.id = "other".into();
    assert_eq!(playback_title_key(ep.clone()), "episode:series:local");
    assert!(same_playback_item(ep.clone(), remote.clone(), false));
    remote.tmdb_id = None;
    assert!(!same_playback_item(ep.clone(), remote.clone(), false));
    assert!(same_playback_item(ep.clone(), remote.clone(), true));
    remote.episode_number = Some(2);
    assert!(!same_playback_item(ep.clone(), remote.clone(), true));
    remote.episode_number = Some(1);
    remote.season_number = Some(1);
    assert!(!same_playback_item(ep.clone(), remote.clone(), true));
    remote.season_number = Some(2);
    remote.tmdb_id = Some("88".into());
    assert!(!same_playback_item(ep.clone(), remote, true));
    ep.series_id = None;
    assert_eq!(playback_title_key(ep), "episode:item:e");
    let title = item("x", "Dune", ItemKind::Movie, 2021, Some("87"), 0);
    assert_eq!(playback_title_key(title), "movie:tmdb:87");
    let mut series = item("x", "ＤＵＮＥ！", ItemKind::Series, 2021, None, 0);
    assert_eq!(playback_title_key(series.clone()), "series:year:2021:dune");
    series.year = None;
    assert!(playback_title_key(series).is_empty());
}

#[test]
fn parent_lookup_is_server_local_and_expires_on_account_replacement() {
    let store = seeded();
    let lookup = |s: &str| store.index_item(s.into(), "1".into());
    let a = lookup("a").unwrap().unwrap();
    assert_eq!(a.kind, ItemKind::Series);
    assert!(lookup("b").unwrap().is_none());
    assert!(lookup(" ").is_err());
    store
        .bind_index_accounts([("a".into(), "new".into())].into())
        .unwrap();
    assert!(lookup("a").unwrap().is_none());
}

#[tokio::test]
async fn copy_search_keeps_partial_and_empty_success_but_surfaces_total_failure() {
    let (base, _) = serve(Box::new(|seen| {
        match query(&seen.target, "SearchTerm").as_deref() {
            Some("Dune") => (
                200,
                json!({"Items":[{"Name":"Dune","Type":"Movie","Id":"m","ProductionYear":2021}]})
                    .to_string(),
            ),
            Some("empty") => (200, json!({"Items":[]}).to_string()),
            _ => (503, "{}".into()),
        }
    }));
    let account = ServerAccount::new(ServerKind::Emby, base, "me".into(), identity()).unwrap();
    account.restore("u".into(), "tok".into()).await.unwrap();
    let mut probe = movie_probe();
    assert_eq!(
        account.search_copies(probe.clone()).await.unwrap()[0].id,
        "m"
    );
    probe.original_title = Some("empty".into());
    assert!(account
        .search_copies(probe.clone())
        .await
        .unwrap()
        .is_empty());
    probe.original_title = Some("also-fails".into());
    assert!(account.search_copies(probe.clone()).await.is_err());
    probe.original_title = None;
    assert!(account.search_copies(probe).await.is_err());
}

#[tokio::test]
async fn id_lookup_only_follows_an_empty_search_and_rechecks_unfiltered_rows() {
    for kind in [ServerKind::Emby, ServerKind::Jellyfin] {
        let (base, log) = serve(Box::new(|seen| {
            let response = if query(&seen.target, "AnyProviderIdEquals").is_some() {
                // A server can silently ignore the filter and return a whole page.
                json!({"Items":[
                    {"Id":"ok","Type":"Movie","Name":"Another Translation","ProviderIds":{"Tmdb":"42","Imdb":"tt1"}},
                    {"Id":"ok","Type":"Movie","Name":"Duplicate","ProviderIds":{"Tmdb":"42"}},
                    {"Id":"conflict","Type":"Movie","Name":"Dune","ProviderIds":{"Tmdb":"10","Imdb":"tt1"}},
                    {"Id":"no-id","Type":"Movie","Name":"Dune","ProductionYear":2021},
                    {"Id":"series","Type":"Series","Name":"Dune","ProviderIds":{"Tmdb":"42"}}
                ]})
            } else {
                match query(&seen.target, "SearchTerm").as_deref() {
                    Some("hit") => {
                        json!({"Items":[{"Id":"direct","Name":"hit","Type":"Movie","ProviderIds":{"Tmdb":"42"}}]})
                    }
                    Some("down" | "unavailable") => return (503, "{}".into()),
                    _ => json!({"Items":[]}),
                }
            };
            (200, response.to_string())
        }));
        let account = ServerAccount::new(kind, base, "me".into(), identity()).unwrap();
        account.restore("u".into(), "tok".into()).await.unwrap();
        let mut probe = TitleProbe {
            tmdb_id: Some(" 42 ".into()),
            imdb_id: Some("tt1".into()),
            tvdb_id: Some("12,tmdb.10".into()),
            ..movie_probe()
        };
        let translated = account.search_copies(probe.clone()).await.unwrap();
        assert_eq!(translated.len(), 1);
        assert_eq!(translated[0].id, "ok");
        probe.name = "hit".into();
        assert_eq!(
            account.search_copies(probe.clone()).await.unwrap()[0].id,
            "direct"
        );
        probe.name = "down".into();
        probe.original_title = Some("unavailable".into());
        assert!(account.search_copies(probe).await.is_err());
        let requests = log.lock().unwrap();
        let filters: Vec<_> = requests
            .iter()
            .filter(|r| query(&r.target, "AnyProviderIdEquals").is_some())
            .collect();
        assert_eq!(filters.len(), 1);
        let url = &filters[0].target;
        assert_eq!(
            query(url, "AnyProviderIdEquals").as_deref(),
            Some("tmdb.42,imdb.tt1")
        );
        assert_eq!(query(url, "Limit").as_deref(), Some("20"));
        assert!(query(url, "SearchTerm").is_none());
        assert!(query(url, "Fields").unwrap().contains("ProviderIds"));
    }
}

/// The stable app's index paging: 200 rows a page; a page the server can't
/// produce (5xx) is asked again from the same place with half the rows,
/// down to 50, and the sync still completes.
#[tokio::test]
async fn sync_pages_by_200_and_halves_the_page_after_a_server_error() {
    let (base, log) = serve(Box::new(|seen| {
        let path = seen.target.split('?').next().unwrap();
        match path {
            "/emby/Users/u/Views" => (
                200,
                json!({"Items": [{"Id": "m", "Name": "电影", "CollectionType": "movies"}]})
                    .to_string(),
            ),
            "/emby/Users/u/Items" => {
                let limit: usize = query(&seen.target, "Limit").unwrap().parse().unwrap();
                let start: usize = query(&seen.target, "StartIndex").unwrap().parse().unwrap();
                if limit > 100 && start > 0 {
                    return (500, "{}".into());
                }
                let rows: Vec<Value> = (start..(start + limit).min(260))
                    .map(|i| json!({"Id": format!("m{i}"), "Name": format!("片{i}"), "Type": "Movie"}))
                    .collect();
                (
                    200,
                    json!({"Items": rows, "TotalRecordCount": 260}).to_string(),
                )
            }
            _ => (404, "{}".into()),
        }
    }));
    let account = ServerAccount::new(ServerKind::Emby, base, "me".into(), identity()).unwrap();
    account.restore("u".into(), "tok".into()).await.unwrap();
    let store = Store::in_memory().unwrap();
    store
        .bind_index_accounts(HashMap::from([("srv".into(), emby_scope("srv"))]))
        .unwrap();
    let done = sync_index(store, account, "srv".into(), emby_scope("srv"), false)
        .await
        .unwrap();
    assert_eq!((done.full, done.titles, done.written), (true, 260, true));
    let pages: Vec<(String, String)> = log
        .lock()
        .unwrap()
        .iter()
        .filter(|s| s.target.starts_with("/emby/Users/u/Items"))
        .map(|s| {
            (
                query(&s.target, "StartIndex").unwrap(),
                query(&s.target, "Limit").unwrap(),
            )
        })
        .collect();
    let pages: Vec<(&str, &str)> = pages
        .iter()
        .map(|(a, b)| (a.as_str(), b.as_str()))
        .collect();
    assert_eq!(&pages[..3], &[("0", "200"), ("200", "200"), ("200", "100")]);
}
