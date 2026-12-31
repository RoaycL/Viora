//! TMDB against a synthetic loopback API: key handling, the SQLite cache
//! and its stale fallback, retries, kids mode, the proxy form and paging.
mod common;

use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::Arc;

use common::{identity, query, serve};
use serde_json::json;
use viora_engine::models::ItemKind;
use viora_engine::store::Store;
use viora_engine::tmdb::{TmdbClient, TmdbConfig, TmdbRow};

fn config(base: &str, key: &str) -> TmdbConfig {
    TmdbConfig {
        api_key: key.into(),
        base_url: format!("{base}/3"),
        proxy_base: String::new(),
        kids_max_age: None,
        utc_offset_minutes: 480,
    }
}

fn path(target: &str) -> &str {
    target.split('?').next().unwrap()
}

#[tokio::test]
async fn v3_key_goes_in_the_query_and_replies_are_cached() {
    let (base, seen) = serve(Box::new(|s| {
        match path(&s.target) {
        "/3/movie/5" => (
            200,
            json!({"id": 5, "title": "名字", "overview": "简介", "genres": [{"id": 18, "name": "剧情"}]})
                .to_string(),
        ),
        _ => (404, "{}".into()),
    }
    }));
    let store = Store::in_memory().unwrap();
    let client = TmdbClient::new(store.clone(), identity(), config(&base, "shortkey")).unwrap();
    let zh = client.zh_meta(ItemKind::Movie, "5".into()).await.unwrap();
    assert_eq!((zh.title.as_str(), zh.genres[0].as_str()), ("名字", "剧情"));
    assert!(client
        .zh_meta(ItemKind::Episode, "5".into())
        .await
        .is_none());
    assert!(client
        .zh_meta(ItemKind::Movie, "../x".into())
        .await
        .is_none());
    // Second ask comes from SQLite, also for a new client on the same store.
    let again = TmdbClient::new(store, identity(), config(&base, "shortkey")).unwrap();
    again.zh_meta(ItemKind::Movie, "5".into()).await.unwrap();
    let seen = seen.lock().unwrap();
    assert_eq!(seen.len(), 1);
    assert_eq!(
        query(&seen[0].target, "api_key").as_deref(),
        Some("shortkey")
    );
    assert_eq!(query(&seen[0].target, "language").as_deref(), Some("zh-CN"));
    assert!(seen[0].header("authorization").is_none());
}

#[tokio::test]
async fn calendar_reads_only_the_requested_shows_cached_seasons() {
    let (base, seen) =
        serve(Box::new(|s| {
            let season = if path(&s.target).ends_with("/2") {
                2
            } else {
                1
            };
            (200, json!({"episodes": [
            {"season_number":season, "episode_number":2, "name":"Two", "air_date":"2027-01-04"},
            {"season_number":season, "episode_number":1, "name":"One", "air_date":null},
            {"season_number":8, "episode_number":1, "name":"Wrong season"}
        ]}).to_string())
        }));
    let store = Store::in_memory().unwrap();
    let client = TmdbClient::new(store.clone(), identity(), config(&base, "test")).unwrap();
    client.season(20, 2).await.unwrap();
    client.season(201, 1).await.unwrap();
    client.season(20, 1).await.unwrap();
    let cached = client.known_episodes(20).unwrap();
    assert_eq!(
        cached
            .iter()
            .map(|e| (e.season, e.number))
            .collect::<Vec<_>>(),
        [(1, 1), (1, 2), (2, 1), (2, 2)]
    );
    assert!(cached[0].air_date.is_none());
    assert_eq!(cached[1].air_date.as_deref(), Some("2027-01-04"));
    viora_engine::tmdb::tmdb_cache_clear(store).unwrap();
    assert!(client.known_episodes(20).unwrap().is_empty());
    assert_eq!(seen.lock().unwrap().len(), 3);
}

#[tokio::test]
async fn calendar_accepts_same_day_delays_but_not_a_malformed_refresh() {
    let turn = AtomicUsize::new(0);
    let (base, seen) = serve(Box::new(move |_| {
        let date = match turn.fetch_add(1, Ordering::Relaxed) {
            0 => "2027-01-04",
            1 => "2027-02-04",
            _ => {
                return (
                    200,
                    json!({"episodes":[{"season_number":2,"episode_number":1}]}).to_string(),
                )
            }
        };
        (
            200,
            json!({"episodes":[{"season_number":1, "episode_number":1, "air_date":date}]})
                .to_string(),
        )
    }));
    let store = Store::in_memory().unwrap();
    let client = TmdbClient::new(store, identity(), config(&base, "test")).unwrap();
    client.season(20, 1).await.unwrap();
    client.refresh_calendar_season(20, 1).await.unwrap();
    assert!(client.refresh_calendar_season(20, 1).await.is_err());
    assert_eq!(
        client.known_episodes(20).unwrap()[0].air_date.as_deref(),
        Some("2027-02-04")
    );
    assert_eq!(seen.lock().unwrap().len(), 3);
}

#[tokio::test]
async fn v4_token_is_a_bearer_header_and_never_in_the_url() {
    let token = "t".repeat(64);
    let (base, seen) = serve(Box::new(|_| (200, json!({"images": {}}).to_string())));
    let client = TmdbClient::new(
        Store::in_memory().unwrap(),
        identity(),
        config(&base, &token),
    )
    .unwrap();
    client.test().await.unwrap();
    let seen = seen.lock().unwrap();
    assert!(!seen[0].target.contains(&token));
    assert_eq!(
        seen[0].header("authorization"),
        Some(format!("Bearer {token}").as_str())
    );
}

#[tokio::test]
async fn no_key_is_refused_unless_built_in() {
    let made = TmdbClient::new(
        Store::in_memory().unwrap(),
        identity(),
        config("http://127.0.0.1:1", ""),
    );
    assert_eq!(made.is_ok(), viora_engine::tmdb::tmdb_builtin_available());
}

#[tokio::test]
async fn server_errors_are_retried_then_succeed() {
    let calls = Arc::new(AtomicUsize::new(0));
    let c = calls.clone();
    let (base, _) = serve(Box::new(move |_| {
        if c.fetch_add(1, Ordering::SeqCst) == 0 {
            (502, "{}".into())
        } else {
            (
                200,
                json!({"results": [{"id": 1, "name": "剧"}]}).to_string(),
            )
        }
    }));
    let client =
        TmdbClient::new(Store::in_memory().unwrap(), identity(), config(&base, "k")).unwrap();
    let row = client.row(TmdbRow::OnTheAir).await.unwrap();
    assert_eq!(row.len(), 1);
    assert!(row[0].is_tv);
    assert_eq!(calls.load(Ordering::SeqCst), 2);
}

#[tokio::test]
async fn expired_copy_is_used_when_the_network_fails() {
    let dir = std::env::temp_dir().join(format!("viora-tmdb-{}", std::process::id()));
    std::fs::create_dir_all(&dir).unwrap();
    let db = dir.join("e.db");
    let _ = std::fs::remove_file(&db);
    let ok = Arc::new(AtomicUsize::new(1));
    let flag = ok.clone();
    let (base, _) = serve(Box::new(move |_| {
        if flag.load(Ordering::SeqCst) == 1 {
            (
                200,
                json!({"results": [{"id": 1, "name": "人", "known_for_department": "Acting"}]})
                    .to_string(),
            )
        } else {
            (404, "{}".into())
        }
    }));
    let store = Store::open(db.to_string_lossy().into_owned()).unwrap();
    let client = TmdbClient::new(store, identity(), config(&base, "k")).unwrap();
    assert_eq!(
        client.popular_people().await.unwrap()[0].role.as_deref(),
        Some("演员")
    );
    // Age the entry past its 6 h lifetime, then break the server.
    rusqlite::Connection::open(&db)
        .unwrap()
        .execute("UPDATE tmdb_cache SET fetched_ms = 0", [])
        .unwrap();
    ok.store(0, Ordering::SeqCst);
    assert_eq!(client.popular_people().await.unwrap()[0].name, "人");
    // A 404 with nothing cached is an error, not an empty list.
    assert!(client.person(3).await.is_err());
}

#[tokio::test]
async fn kids_mode_filters_rows_recommendations_and_people() {
    let (base, seen) = serve(Box::new(|s| match path(&s.target) {
        "/3/discover/movie" | "/3/discover/tv" => (
            200,
            json!({"results": [{"id": 1, "title": "动画", "name": "动画"}]}).to_string(),
        ),
        "/3/movie/9" => (
            200,
            json!({"id": 9, "title": "M", "recommendations": {"results": [
                {"media_type": "movie", "id": 1, "title": "A", "genre_ids": [16]},
                {"media_type": "movie", "id": 2, "title": "B", "genre_ids": [27]},
            ]}})
            .to_string(),
        ),
        _ => (404, "{}".into()),
    }));
    let mut cfg = config(&base, "k");
    cfg.kids_max_age = Some(7);
    let client = TmdbClient::new(Store::in_memory().unwrap(), identity(), cfg).unwrap();
    assert!(client.popular_people().await.unwrap().is_empty());
    client.row(TmdbRow::TrendingDay).await.unwrap();
    client.row(TmdbRow::AnimeToday).await.unwrap();
    let d = client.title(false, 9).await.unwrap();
    assert_eq!(
        d.recommendations.iter().map(|r| r.id).collect::<Vec<_>>(),
        vec![1]
    );
    let seen = seen.lock().unwrap();
    assert_eq!(
        query(&seen[0].target, "certification.lte").as_deref(),
        Some("G")
    );
    assert_eq!(
        query(&seen[1].target, "with_genres").as_deref(),
        Some("16,10762")
    );
}

#[tokio::test]
async fn anime_today_falls_back_to_three_days_and_network_reads_two_pages() {
    let (base, seen) = serve(Box::new(|s| {
        let from = query(&s.target, "air_date.gte");
        let to = query(&s.target, "air_date.lte");
        let page = query(&s.target, "page");
        let results = match (from == to, page.as_deref()) {
            (true, None) => json!([]),
            (_, Some("2")) => json!([{"id": 20, "name": "二"}]),
            _ => json!([{"id": 10, "name": "一"}]),
        };
        (200, json!({ "results": results }).to_string())
    }));
    let client =
        TmdbClient::new(Store::in_memory().unwrap(), identity(), config(&base, "k")).unwrap();
    let anime = client.row(TmdbRow::AnimeToday).await.unwrap();
    assert_eq!(anime[0].id, 10);
    let shows = client.network(213).await.unwrap();
    assert_eq!(shows.iter().map(|s| s.id).collect::<Vec<_>>(), vec![10, 20]);
    let seen = seen.lock().unwrap();
    assert_eq!(seen.len(), 4);
    assert_eq!(
        query(&seen[0].target, "with_original_language").as_deref(),
        Some("ja")
    );
}

#[tokio::test]
async fn proxy_carries_the_original_host_in_the_path() {
    let (proxy, seen) = serve(Box::new(|_| (200, json!({"results": []}).to_string())));
    let mut cfg = config("https://api.themoviedb.org", "k");
    cfg.base_url = String::new();
    cfg.proxy_base = format!("{proxy}/p/");
    let client = TmdbClient::new(Store::in_memory().unwrap(), identity(), cfg.clone()).unwrap();
    assert!(client.search("Name".into()).await.unwrap().is_empty());
    assert!(client.search("  ".into()).await.unwrap().is_empty());
    let seen = seen.lock().unwrap();
    assert_eq!(seen.len(), 1);
    assert_eq!(
        path(&seen[0].target),
        "/p/https/api.themoviedb.org/443/3/search/multi"
    );
    assert_eq!(query(&seen[0].target, "query").as_deref(), Some("Name"));
    assert_eq!(
        viora_engine::tmdb::tmdb_image_url(cfg, "/a.jpg".into(), String::new()),
        format!("{proxy}/p/https/image.tmdb.org/443/t/p/w500/a.jpg")
    );
}
