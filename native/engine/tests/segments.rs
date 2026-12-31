//! Intro/credits lookup end to end against synthetic loopback servers: the
//! media server's markers and chapters, the online databases, priority,
//! failures and the cache. No real server or network.
mod common;

use std::sync::Arc;
use std::time::Duration;

use common::{identity, query, serve, Seen};
use serde_json::json;
use viora_engine::ffi::ServerAccount;
use viora_engine::models::{ItemKind, MediaItem, ServerKind};
use viora_engine::segments::{
    segment_cache_clear, segment_config_defaults, SegmentConfig, SegmentFailureKind,
    SegmentProviderConfig, SegmentType,
};
use viora_engine::store::Store;

const MIN: i64 = 60_000;
const TICKS: i64 = 10_000;

fn item(id: &str, kind: ItemKind) -> MediaItem {
    MediaItem {
        id: id.into(),
        name: "Title".into(),
        original_title: None,
        kind,
        year: None,
        genres: vec![],
        overview: None,
        tmdb_id: Some("555".into()),
        imdb_id: Some("tt555".into()),
        tvdb_id: None,
        added_ms: None,
        runtime_ms: None,
        community_rating: None,
        official_rating: None,
        primary_image_tag: None,
        backdrop_image_tag: None,
        user_data: None,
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

fn episode() -> MediaItem {
    MediaItem {
        series_id: Some("show".into()),
        season_number: Some(2),
        episode_number: Some(5),
        ..item("ep", ItemKind::Episode)
    }
}

fn config(base: &str, keys: [&str; 3]) -> SegmentConfig {
    let p = |id: &str, path: &str, key: &str| SegmentProviderConfig {
        id: id.into(),
        base_url: format!("{base}{path}"),
        api_key: key.into(),
        enabled: true,
    };
    SegmentConfig {
        providers: vec![
            p("theintrodb", "/tdb/v4", keys[0]),
            p("introdb", "/idb", keys[1]),
            p("publicmetadb", "/pmdb", keys[2]),
        ],
        server_markers: true,
        chapter_names: true,
        timeout_ms: 0,
    }
}

async fn account(kind: ServerKind, base: &str) -> Arc<ServerAccount> {
    let account = ServerAccount::new(kind, base.into(), "me".into(), identity()).unwrap();
    account.restore("u".into(), "tok".into()).await.unwrap();
    account
}

/// Jellyfin with an outro segment and chapters, and all three databases.
fn jellyfin_and_databases(seen: &Seen) -> (u16, String) {
    let path = seen.target.split('?').next().unwrap();
    let body = match path {
        "/Users/u/Items/show" => json!({"Id": "show", "Name": "Show", "Type": "Series",
            "ProviderIds": {"Tmdb": "100", "Imdb": "tt100"}}),
        "/Users/u/Items/ep" => json!({"Id": "ep", "Chapters": [
            {"Name": "Opening", "StartPositionTicks": 0},
            {"Name": "Part A", "StartPositionTicks": 90_000 * TICKS},
        ]}),
        "/MediaSegments/ep" => json!({"Items": [
            {"Type": "Outro", "StartTicks": 38 * MIN * TICKS, "EndTicks": 40 * MIN * TICKS + 2_000 * TICKS},
            {"Type": "Commercial", "StartTicks": 0, "EndTicks": 10},
        ]}),
        "/tdb/v4/media" => json!({"tmdb_id": 100, "type": "tv", "season": 2, "episode": 5,
            // Same window, different measurements. Only the last row is usable.
            "intro": [
                {"start_ms": 20_000, "end_ms": 80_000, "confidence": 0.1},
                {"start_ms": 20_000, "end_ms": 80_000, "confidence": 0.7, "video_duration_ms": 35 * MIN},
                {"start_ms": 20_000, "end_ms": 80_000, "confidence": 0.9}
            ],
            "credits": [{"start_ms": 37 * MIN, "end_ms": null}]}),
        "/idb/segments" => json!({"imdb_id": "tt100", "season": 2, "episode": 5,
            "recap": {"start_sec": "0:00", "end_sec": 15}}),
        "/pmdb/api/external/skips" => json!({"items": []}),
        _ => return (404, "{}".into()),
    };
    (200, body.to_string())
}

#[tokio::test]
async fn startup_uses_only_local_episode_data_and_isolates_versions() {
    use viora_engine::segments::session::{SegmentMode, SegmentSession};
    use viora_engine::segments::{resolve, Lookup, ServerMarkers, ServerMediaSegment};
    let store = Store::in_memory().unwrap();
    let account = account(ServerKind::Jellyfin, "http://127.0.0.1:1").await;
    let mut cfg = segment_config_defaults();
    cfg.providers.clear();
    let mut series = item("show", ItemKind::Series);
    series.tmdb_id = Some("100".into());
    let lookup = Lookup::new(&episode(), &series, 40 * MIN).unwrap();
    let markers = ServerMarkers {
        media_segments: vec![ServerMediaSegment {
            kind: "intro".into(),
            start_ms: 1000,
            end_ms: MIN,
        }],
        chapters: vec![],
    };
    resolve(
        &store,
        &cfg,
        &lookup,
        &viora_engine::store::account_scope(
            "http://127.0.0.1:1".into(),
            ServerKind::Jellyfin,
            "me".into(),
            Some("u".into()),
        ),
        "src",
        "test",
        async { Ok(markers) },
    )
    .await
    .unwrap();
    let startup = account
        .cached_segments(
            store.clone(),
            episode(),
            "src".into(),
            40 * MIN,
            cfg.clone(),
        )
        .await
        .unwrap();
    let session = SegmentSession::new(
        Some(episode()),
        SegmentMode::Auto,
        SegmentMode::Off,
        SegmentMode::Auto,
        true,
    );
    session.set_segments(startup);
    let intro = session.auto_intro().unwrap();
    assert_eq!(intro.end_ms, MIN);
    session.start(MIN, Some(intro));
    assert_eq!(
        session.poll(1000, 40 * MIN, true, 0, None).seek_ms,
        Some(MIN)
    );
    assert!(account
        .cached_segments(store, episode(), "other".into(), 40 * MIN, cfg)
        .await
        .unwrap()
        .is_empty());
}

#[tokio::test]
async fn episode_uses_server_first_then_databases_then_caches() {
    let (base, log) = serve(Box::new(jellyfin_and_databases));
    let store = Store::in_memory().unwrap();
    let account = account(ServerKind::Jellyfin, &base).await;
    let cfg = config(&base, ["", "idb-key", "pm-key"]);

    let r = account
        .segments(
            store.clone(),
            episode(),
            "src".into(),
            40 * MIN,
            cfg.clone(),
        )
        .await
        .unwrap();
    assert!(r.failures.is_empty(), "{:?}", r.failures);
    assert!(!r.from_cache);
    let got: Vec<_> = r
        .segments
        .iter()
        .map(|s| (s.kind, s.start_ms, s.end_ms, s.provider.as_str()))
        .collect();
    assert_eq!(
        got,
        vec![
            (SegmentType::Recap, 0, 15_000, "introdb"),
            (SegmentType::Intro, 20_000, 80_000, "theintrodb"),
            // The server wins credits; its end 2 s past the file is pulled back.
            (SegmentType::Credits, 38 * MIN, 40 * MIN, "server"),
        ]
    );

    assert_eq!(r.segments[1].confidence, 0.9);
    let seen = log.lock().unwrap().clone();
    let at = |p: &str| {
        seen.iter()
            .find(|s| s.target.starts_with(p))
            .unwrap_or_else(|| panic!("no {p}"))
    };
    let tdb = at("/tdb/v4/media");
    assert_eq!(
        query(&tdb.target, "tmdb_id").as_deref(),
        Some("100"),
        "the series' id, not the episode's"
    );
    assert_eq!(query(&tdb.target, "season").as_deref(), Some("2"));
    assert_eq!(
        query(&tdb.target, "duration_ms").as_deref(),
        Some("2400000")
    );
    assert!(tdb.header("Authorization").is_none(), "no key, no header");
    assert!(tdb.header("User-Agent").unwrap().starts_with("Viora/"));
    assert_eq!(at("/idb/segments").header("X-API-Key"), Some("idb-key"));
    assert_eq!(at("/pmdb/").header("Authorization"), Some("Bearer pm-key"));
    assert!(
        at("/idb/segments").header("X-Emby-Token").is_none(),
        "server token stays with the server"
    );
    let count = seen.len();

    let again = account
        .segments(
            store.clone(),
            episode(),
            "src".into(),
            40 * MIN + 3_000,
            cfg.clone(),
        )
        .await
        .unwrap();
    assert!(again.from_cache);
    assert_eq!(again.segments.len(), 3);
    assert_eq!(again.segments[1], r.segments[1]);
    // Only the regular resolver looks up the series again.
    assert_eq!(log.lock().unwrap().len(), count + 1);

    // Another key is another setup: no reuse.
    let other = config(&base, ["", "other-key", "pm-key"]);
    let fresh = account
        .segments(store.clone(), episode(), "src".into(), 40 * MIN, other)
        .await
        .unwrap();
    assert!(!fresh.from_cache);

    segment_cache_clear(store.clone()).unwrap();
    let cleared = account
        .segments(store.clone(), episode(), "src".into(), 40 * MIN, cfg)
        .await
        .unwrap();
    assert!(!cleared.from_cache);
}

#[tokio::test]
async fn failures_are_reported_and_never_cached() {
    let (base, log) = serve(Box::new(|seen| {
        let path = seen.target.split('?').next().unwrap();
        match path {
            "/tdb/v4/media" => (429, "{}".into()),
            "/idb/segments" => (
                200,
                json!({"imdb_id": "tt999", "intro": {"start_ms": 0, "end_ms": 30_000}}).to_string(),
            ),
            "/emby/Users/u/Items/m" => (
                200,
                json!({"Id": "m", "Chapters": [
                    {"Name": "Intro", "StartPositionTicks": 0},
                    {"Name": "Main", "StartPositionTicks": 45_000 * TICKS},
                ]})
                .to_string(),
            ),
            _ => (500, "{}".into()),
        }
    }));
    let store = Store::in_memory().unwrap();
    let account = account(ServerKind::Emby, &base).await;
    let mut cfg = config(&base, ["", "", ""]);
    cfg.providers[2].enabled = false;
    let movie = item("m", ItemKind::Movie);

    let r = account
        .segments(
            store.clone(),
            movie.clone(),
            "src".into(),
            100 * MIN,
            cfg.clone(),
        )
        .await
        .unwrap();
    let failures: Vec<_> = r
        .failures
        .iter()
        .map(|f| (f.provider.as_str(), f.kind))
        .collect();
    assert_eq!(
        failures,
        vec![
            ("theintrodb", SegmentFailureKind::RateLimited),
            // The reply named another title: refused, not applied.
            ("introdb", SegmentFailureKind::InvalidResponse),
        ]
    );
    // Chapter names still give the intro.
    assert_eq!(r.segments.len(), 1);
    assert_eq!(
        (
            r.segments[0].kind,
            r.segments[0].end_ms,
            r.segments[0].provider.as_str()
        ),
        (SegmentType::Intro, 45_000, "chapters")
    );
    assert!(r.segments[0].confidence < 1.0);

    let before = log.lock().unwrap().len();
    let again = account
        .segments(store.clone(), movie, "src".into(), 100 * MIN, cfg)
        .await
        .unwrap();
    assert!(!again.from_cache, "a failed lookup is asked again");
    assert!(log.lock().unwrap().len() > before);
}

#[tokio::test]
async fn slow_database_times_out_without_holding_the_rest() {
    let (slow, _) = serve(Box::new(|_| {
        std::thread::sleep(Duration::from_millis(1_500));
        (200, "{}".into())
    }));
    let (base, _) = serve(Box::new(|seen| {
        if seen.target.starts_with("/emby/Users/u/Items/m") {
            (200, json!({"Id": "m", "Chapters": [
                {"Name": "Intro", "StartPositionTicks": 0, "MarkerType": "IntroStart"},
                {"Name": "", "StartPositionTicks": 60_000 * TICKS, "MarkerType": "IntroEnd"},
                {"Name": "", "StartPositionTicks": 95 * MIN * TICKS, "MarkerType": "CreditsStart"},
            ]}).to_string())
        } else {
            (404, "{}".into())
        }
    }));
    let store = Store::in_memory().unwrap();
    let account = account(ServerKind::Emby, &base).await;
    let mut cfg = config(&slow, ["", "", ""]);
    cfg.providers.truncate(1);
    cfg.timeout_ms = 300;
    let started = std::time::Instant::now();
    let r = account
        .segments(
            store,
            item("m", ItemKind::Movie),
            "src".into(),
            100 * MIN,
            cfg,
        )
        .await
        .unwrap();
    assert!(
        started.elapsed() < Duration::from_millis(1_200),
        "{:?}",
        started.elapsed()
    );
    assert_eq!(r.failures.len(), 1);
    assert_eq!(r.failures[0].kind, SegmentFailureKind::Timeout);
    let kinds: Vec<_> = r
        .segments
        .iter()
        .map(|s| (s.kind, s.provider.as_str()))
        .collect();
    assert_eq!(
        kinds,
        vec![
            (SegmentType::Intro, "server"),
            (SegmentType::Credits, "server")
        ]
    );
}

#[tokio::test]
async fn nothing_to_look_up_and_bad_input() {
    let (base, log) = serve(Box::new(|_| (500, "{}".into())));
    let store = Store::in_memory().unwrap();
    let account = account(ServerKind::Jellyfin, &base).await;
    let cfg = segment_config_defaults();
    assert_eq!(cfg.providers.iter().filter(|p| p.enabled).count(), 2);

    // A series is not a playable file; an unknown length can't be checked.
    for (it, duration) in [
        (item("s", ItemKind::Series), 10 * MIN),
        (item("m", ItemKind::Movie), 0),
    ] {
        let r = account
            .segments(store.clone(), it, "src".into(), duration, cfg.clone())
            .await
            .unwrap();
        assert!(r.segments.is_empty() && r.failures.is_empty());
    }
    assert!(
        log.lock().unwrap().is_empty(),
        "no request without a lookup"
    );

    let mut bad = cfg.clone();
    bad.providers[0].base_url = "http://api.example.org".into();
    let err = account
        .segments(
            store.clone(),
            item("m", ItemKind::Movie),
            "src".into(),
            10 * MIN,
            bad,
        )
        .await
        .unwrap_err();
    assert!(
        matches!(err, viora_engine::Error::InvalidArgument(_)),
        "{err:?}"
    );
    assert!(account
        .segments(store, item("m", ItemKind::Movie), "src".into(), -1, cfg)
        .await
        .is_err());
}

#[tokio::test]
async fn plex_markers_in_one_read() {
    let (base, log) = serve(Box::new(|seen| {
        assert!(
            seen.target.starts_with("/library/metadata/p?"),
            "{}",
            seen.target
        );
        (
            200,
            json!({"MediaContainer": {"Metadata": [{"ratingKey": "p",
                "Marker": [
                    {"type": "intro", "startTimeOffset": 5_000, "endTimeOffset": 65_000},
                    {"type": "credits", "startTimeOffset": 85 * MIN, "endTimeOffset": 90 * MIN},
                    {"type": "commercial", "startTimeOffset": 0, "endTimeOffset": 1},
                ],
                "Chapter": [{"tag": "Preview", "startTimeOffset": 89 * MIN}],
            }]}})
            .to_string(),
        )
    }));
    let account = account(ServerKind::Plex, &base).await;
    let mut cfg = segment_config_defaults();
    cfg.providers.clear();
    let r = account
        .segments(
            Store::in_memory().unwrap(),
            item("p", ItemKind::Movie),
            "1".into(),
            90 * MIN,
            cfg,
        )
        .await
        .unwrap();
    let got: Vec<_> = r
        .segments
        .iter()
        .map(|s| (s.kind, s.start_ms, s.provider.as_str()))
        .collect();
    assert_eq!(
        got,
        vec![
            (SegmentType::Intro, 5_000, "server"),
            (SegmentType::Credits, 85 * MIN, "server"),
            (SegmentType::Preview, 89 * MIN, "chapters"),
        ]
    );
    let seen = log.lock().unwrap();
    assert_eq!(seen.len(), 1);
    assert_eq!(
        query(&seen[0].target, "includeMarkers").as_deref(),
        Some("1")
    );
}

#[tokio::test]
async fn default_source_markers_cannot_leak_across_movies_plex_servers_or_accounts() {
    let (base, _) = serve(Box::new(|_| {
        (200, json!({"MediaContainer": {"Metadata": [{
        "ratingKey": "m", "Marker": [{"type":"intro","startTimeOffset":5000,"endTimeOffset":65000}]
    }]}}).to_string())
    }));
    let store = Store::in_memory().unwrap();
    let a = account(ServerKind::Plex, &base).await;
    let b = account(ServerKind::Plex, "http://127.0.0.1:1").await;
    assert_eq!(a.device_id().await, b.device_id().await);
    let mut cfg = segment_config_defaults();
    cfg.providers.clear();
    let mut movie = item("m", ItemKind::Movie);
    movie.tmdb_id = None;
    movie.imdb_id = None;
    a.segments(
        store.clone(),
        movie.clone(),
        String::new(),
        90 * MIN,
        cfg.clone(),
    )
    .await
    .unwrap();
    let cached = |account: Arc<ServerAccount>, id: &str| {
        let mut row = movie.clone();
        row.id = id.into();
        let cfg = cfg.clone();
        let store = store.clone();
        async move {
            account
                .cached_segments(store, row, String::new(), 90 * MIN, cfg)
                .await
                .unwrap()
        }
    };
    assert_eq!(cached(a.clone(), "m").await.len(), 1);
    assert!(cached(a.clone(), "not-m").await.is_empty());
    assert!(cached(b, "m").await.is_empty());
    a.restore("new-user".into(), "new-token".into())
        .await
        .unwrap();
    assert!(cached(a, "m").await.is_empty());
}

#[tokio::test]
async fn wrong_parent_from_the_server_does_not_select_external_markers() {
    let (base, log) = serve(Box::new(|seen| {
        if seen.target.starts_with("/Users/u/Items/show?") {
            return (200, json!({"Id":"other","Name":"Other","Type":"Series","ProviderIds":{"Tmdb":"100","Imdb":"tt100"}}).to_string());
        }
        jellyfin_and_databases(seen)
    }));
    let a = account(ServerKind::Jellyfin, &base).await;
    let result = a
        .segments(
            Store::in_memory().unwrap(),
            episode(),
            "src".into(),
            40 * MIN,
            config(&base, ["", "idb-key", "pm-key"]),
        )
        .await
        .unwrap();
    assert!(result.segments.iter().any(|s| s.provider == "server"));
    assert!(log
        .lock()
        .unwrap()
        .iter()
        .all(|s| !["/tdb/", "/idb/", "/pmdb/"]
            .iter()
            .any(|prefix| s.target.starts_with(prefix))));
}
