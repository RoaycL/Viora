//! Local index: search, cross-server matching, balanced latest and a full
//! sync from a synthetic Emby server.
mod common;

use std::collections::HashMap;

use common::{identity, query, serve};
use serde_json::{json, Value};
use viora_engine::ffi::ServerAccount;
use viora_engine::index::{balanced_latest, group_titles, sync_index, ServerItem};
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
        id: id.into(),
        name: name.into(),
        original_title: None,
        kind,
        year: Some(year),
        genres: vec![],
        overview: None,
        tmdb_id: tmdb.map(Into::into),
        imdb_id: None,
        tvdb_id: None,
        added_ms: Some(added),
        runtime_ms: None,
        community_rating: None,
        official_rating: None,
        primary_image_tag: None,
        backdrop_image_tag: None,
        user_data: Some(UserData {
            position_ms: 5,
            played: true,
            favorite: false,
            last_played_ms: None,
        }),
        series_id: None,
        series_name: None,
        season_id: None,
        season_number: None,
        episode_number: None,
        child_count: None,
        premiere_ms: None,
        logo_image_tag: None,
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

fn seeded() -> std::sync::Arc<Store> {
    let store = Store::in_memory().unwrap();
    store
        .bind_index_accounts(HashMap::from([
            ("a".into(), "acc-a".into()),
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
    assert!(store.replace_index_for_test("a", "acc-a", &a));
    assert!(store.replace_index_for_test("b", "acc-b", &b));
    store
}

trait TestReplace {
    fn replace_index_for_test(&self, server: &str, account: &str, items: &[MediaItem]) -> bool;
}

impl TestReplace for Store {
    fn replace_index_for_test(&self, server: &str, account: &str, items: &[MediaItem]) -> bool {
        viora_engine::index::replace_for_test(self, server, account, items)
    }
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
            ("a".into(), "acc-a".into()),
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
    assert!(!store.replace_index_for_test(
        "b",
        "acc-b",
        &[item("x", "X", ItemKind::Movie, 1, None, 1)]
    ));
    store.remove_server("a".into()).unwrap();
    assert_eq!(store.index_count("a".into()).unwrap(), 0);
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
        "acc".into(),
        false,
    )
    .await
    .unwrap_err();
    assert!(
        unbound.to_string().contains("bind_index_accounts"),
        "{unbound}"
    );
    store
        .bind_index_accounts(HashMap::from([("srv".into(), "acc".into())]))
        .unwrap();

    let first = sync_index(
        store.clone(),
        account.clone(),
        "srv".into(),
        "acc".into(),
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
        "acc".into(),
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
    let third = sync_index(store.clone(), account, "srv".into(), "acc".into(), true)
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
