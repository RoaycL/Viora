//! Danmaku end to end against a synthetic dandanplay-compatible server
//! (`http://127.0.0.1:port/<token>`): auto-match, the search fallback,
//! remembered picks, caching, and that the token never reaches the log.
mod common;

use std::sync::{Arc, Mutex};
use std::time::Duration;

use common::{serve, Seen};
use serde_json::{json, Value};
use viora_engine::danmaku::{
    danmaku_choice, danmaku_load, danmaku_resolve, danmaku_search, danmaku_set_choice,
    danmaku_target, danmaku_test, DanmakuChoice, DanmakuColorMode, DanmakuConfig, DanmakuConvert,
};
use viora_engine::log::{set_logger, EngineLogger, Level};
use viora_engine::models::{ItemKind, MediaItem};
use viora_engine::store::Store;
use viora_engine::Error;

const TOKEN: &str = "sekret-token-123";

struct Collect(Mutex<Vec<String>>);
impl EngineLogger for Collect {
    fn log(&self, _level: Level, message: String) {
        self.0.lock().unwrap().push(message);
    }
}

fn config(base: &str) -> DanmakuConfig {
    DanmakuConfig {
        servers: vec![format!("{base}/{TOKEN}/")],
        use_builtin: true,
        convert: DanmakuConvert::None,
        color_mode: DanmakuColorMode::None,
        block_words: "剧透".into(),
        search_block_words: "解说".into(),
        max_count: 0,
    }
}

fn episode(series: &str, season: i32, number: i32) -> MediaItem {
    MediaItem {
        id: format!("e{season}{number}"),
        name: format!("第{number}集"),
        original_title: None,
        kind: ItemKind::Episode,
        year: None,
        genres: vec![],
        overview: None,
        tmdb_id: None,
        imdb_id: None,
        tvdb_id: None,
        added_ms: None,
        runtime_ms: None,
        community_rating: None,
        official_rating: None,
        primary_image_tag: None,
        backdrop_image_tag: None,
        user_data: None,
        series_id: Some("show".into()),
        series_name: Some(series.into()),
        season_id: None,
        season_number: Some(season),
        episode_number: Some(number),
        child_count: None,
        premiere_ms: None,
        logo_image_tag: None,
    }
}

fn comments(n: usize, prefix: &str) -> Value {
    json!({"count": n, "comments": (0..n).map(|i| json!({
        "cid": i, "p": format!("{}.5,1,16777215,[x]", i), "m": format!("{prefix}{i}")
    })).collect::<Vec<_>>()})
}

/// 天外 S01 auto-matches; S02 auto-match names season 1, so search decides.
fn server(seen: &Seen) -> (u16, String) {
    let Some(rest) = seen.target.strip_prefix(&format!("/{TOKEN}")) else {
        return (
            401,
            json!({"success": false, "errorMessage": "bad token"}).to_string(),
        );
    };
    let path = rest.split('?').next().unwrap();
    let body: Value = serde_json::from_str(&seen.body).unwrap_or_default();
    let reply = match path {
        "/api/v2/match" => {
            let name = body["fileName"].as_str().unwrap_or_default();
            assert!(
                body.get("matchMode").is_none(),
                "only dandanplay gets fileNameOnly"
            );
            if name == "天外 S01E02" {
                json!({"isMatched": true, "matches": [{"episodeId": 1002, "animeId": 1, "animeTitle": "天外(2024)", "episodeTitle": "第2集"}]})
            } else {
                json!({"isMatched": true, "matches": [{"episodeId": 1003, "animeId": 1, "animeTitle": "天外 第一季", "episodeTitle": "第3集"}]})
            }
        }
        "/api/v2/search/anime" => json!({"animes": [
            {"animeId": 1, "animeTitle": "天外(2024)", "typeDescription": "TV动画"},
            {"animeId": 9, "animeTitle": "天外 解说版"},
            {"animeId": 2, "animeTitle": "天外 第二季", "typeDescription": "TV动画", "episodeCount": 12},
        ]}),
        "/api/v2/bangumi/2" => json!({"bangumi": {"episodes": [
            {"episodeId": 2001, "episodeTitle": "第1集", "episodeNumber": 1},
            {"episodeId": 2002, "episodeTitle": "第2集", "episodeNumber": "2"},
            {"episodeId": 2003, "episodeTitle": "EP3"},
        ]}}),
        "/api/v2/comment/1002" => comments(5, "一"),
        "/api/v2/comment/2002" => comments(3, "二"),
        "/api/v2/comment/2003" => {
            let mut c = comments(4, "三");
            c["comments"][0]["m"] = json!("剧透警告");
            c
        }
        "/api/v2/comment/404" => json!({"count": 0, "comments": []}),
        _ => return (404, "{}".into()),
    };
    (200, reply.to_string())
}

#[tokio::test]
async fn auto_match_search_fallback_and_remembered_pick() {
    let log = Arc::new(Collect(Mutex::new(Vec::new())));
    set_logger(log.clone());
    let (base, seen) = serve(Box::new(server));
    let store = Store::in_memory().unwrap();
    let cfg = config(&base);

    // Season 1: the server's auto-match fits.
    let t = danmaku_target("srv".into(), episode("天外", 1, 2));
    assert_eq!(t.key, "srv/show/s1");
    let track = danmaku_resolve(store.clone(), cfg.clone(), t)
        .await
        .unwrap()
        .unwrap();
    assert_eq!((track.episode_id, track.comments.len()), (1002, 5));
    assert_eq!(track.source, "天外(2024) · 第2集");
    assert_eq!(track.comments[0].time_ms, 500);

    // Season 2: auto-match names season 1's episode, so search picks 第二季 and its 2nd episode.
    let t = danmaku_target("srv".into(), episode("天外", 2, 2));
    let track = danmaku_resolve(store.clone(), cfg.clone(), t.clone())
        .await
        .unwrap()
        .unwrap();
    assert_eq!(
        (track.episode_id, track.source.as_str()),
        (2002, "天外 第二季 · 第2集")
    );

    // The viewer says the source is one episode ahead: remembered per season.
    let pick = DanmakuChoice {
        server: Some(format!("{base}/{TOKEN}")),
        anime_id: Some(2),
        anime_title: Some("天外 第二季".into()),
        offset: 1,
        shift_ms: -1500,
    };
    danmaku_set_choice(store.clone(), t.key.clone(), pick.clone()).unwrap();
    assert_eq!(
        danmaku_choice(store.clone(), t.key.clone()).unwrap(),
        Some(pick)
    );
    let before = seen.lock().unwrap().len();
    let track = danmaku_resolve(store.clone(), cfg.clone(), t.clone())
        .await
        .unwrap()
        .unwrap();
    assert_eq!(
        track.episode_id, 2003,
        "number 3 has no episodeNumber: read from EP3"
    );
    assert_eq!(track.comments.len(), 3, "the blocked word is filtered");
    let after: Vec<String> = seen.lock().unwrap()[before..]
        .iter()
        .map(|s| s.target.clone())
        .collect();
    assert!(
        after
            .iter()
            .all(|t| !t.contains("/match") && !t.contains("/search")),
        "{after:?}"
    );

    // The same episode again comes from memory; a filter change needs no download.
    let before = seen.lock().unwrap().len();
    let mut white = cfg.clone();
    white.color_mode = DanmakuColorMode::White;
    white.max_count = 2;
    let again = danmaku_load(white, track.server.clone(), 2003, "x".into())
        .await
        .unwrap();
    assert_eq!(again.comments.len(), 2);
    assert_eq!(seen.lock().unwrap().len(), before);

    let messages = log.0.lock().unwrap().join("\n");
    assert!(messages.contains("/api/v2/comment"), "{messages}");
    assert!(
        !messages.contains(TOKEN),
        "the token stays out of the log: {messages}"
    );
}

#[tokio::test]
async fn a_confirmed_match_does_not_wait_for_a_stalled_backup() {
    let (started, wait_for_backup) = std::sync::mpsc::channel();
    let wait_for_backup = Mutex::new(wait_for_backup);
    let (release, blocked) = std::sync::mpsc::channel();
    let blocked = Mutex::new(blocked);
    let (backup, _) = serve(Box::new(move |_| {
        started.send(()).unwrap();
        let _ = blocked
            .lock()
            .unwrap()
            .recv_timeout(Duration::from_secs(10));
        (503, "{}".into())
    }));
    let (primary, _) = serve(Box::new(move |request| {
        if request.target.ends_with("/match") {
            // Prove the requests overlap before allowing the first reply.
            wait_for_backup
                .lock()
                .unwrap()
                .recv_timeout(Duration::from_secs(10))
                .unwrap();
        }
        server(request)
    }));
    let mut cfg = config(&primary);
    cfg.use_builtin = false;
    cfg.servers.push(backup);
    let target = danmaku_target("srv".into(), episode("天外", 1, 2));
    let track = tokio::time::timeout(
        Duration::from_secs(5),
        danmaku_resolve(Store::in_memory().unwrap(), cfg, target),
    )
    .await
    .expect("a lower-priority server delayed a confirmed match")
    .unwrap()
    .unwrap();
    release.send(()).unwrap();
    assert_eq!(track.server, format!("{primary}/{TOKEN}"));
    assert_eq!(track.episode_id, 1002);
}

#[tokio::test]
async fn a_ready_backup_only_wins_if_the_preferred_server_misses() {
    for preferred_matches in [true, false] {
        let (ready, wait) = std::sync::mpsc::channel();
        let wait = Mutex::new(wait);
        let (backup, _) = serve(Box::new(move |request| {
            let reply = server(request);
            if request.target.ends_with("/match") {
                ready.send(()).unwrap();
            }
            reply
        }));
        let (primary, _) = serve(Box::new(move |request| {
            if request.target.ends_with("/match") {
                wait.lock()
                    .unwrap()
                    .recv_timeout(Duration::from_secs(5))
                    .unwrap();
                if !preferred_matches {
                    return (503, "{}".into());
                }
            }
            server(request)
        }));
        let mut cfg = config(&primary);
        cfg.use_builtin = false;
        cfg.servers.push(format!("{backup}/{TOKEN}"));
        let target = danmaku_target("srv".into(), episode("天外", 1, 2));
        let track = danmaku_resolve(Store::in_memory().unwrap(), cfg, target)
            .await
            .unwrap()
            .unwrap();
        let winner = if preferred_matches { primary } else { backup };
        assert_eq!(track.server, format!("{winner}/{TOKEN}"));
    }
}

#[tokio::test]
async fn search_blocks_titles_and_empty_results_are_not_cached() {
    let (base, seen) = serve(Box::new(server));
    let found = danmaku_search(config(&base), "天外".into(), Some(2), false).await;
    let titles: Vec<_> = found.iter().map(|a| a.title.as_str()).collect();
    assert_eq!(titles, vec!["天外 第二季", "天外(2024)"]);

    let server = format!("{base}/{TOKEN}");
    for _ in 0..2 {
        let empty = danmaku_load(config(&base), server.clone(), 404, String::new())
            .await
            .unwrap();
        assert!(empty.comments.is_empty());
    }
    let asked = seen
        .lock()
        .unwrap()
        .iter()
        .filter(|s| s.target.contains("/comment/404"))
        .count();
    assert_eq!(asked, 2, "a scrape that found nothing is asked again");
}

#[tokio::test]
async fn testing_a_server_tells_token_from_address() {
    let (base, _) = serve(Box::new(server));
    danmaku_test(format!("{base}/{TOKEN}")).await.unwrap();
    let wrong = danmaku_test(format!("{base}/nope")).await.unwrap_err();
    assert!(matches!(wrong, Error::AuthRejected(_)), "{wrong:?}");
    assert!(!wrong.to_string().contains("nope"), "{wrong}");
    let (other, _) = serve(Box::new(|_| (404, "{}".into())));
    let missing = danmaku_test(other).await.unwrap_err();
    assert!(matches!(missing, Error::ItemUnavailable(_)), "{missing:?}");
    let bad = danmaku_test("https://user:pw@host/tok".into())
        .await
        .unwrap_err();
    assert!(matches!(bad, Error::InvalidAddress(_)));
}

#[tokio::test]
async fn nothing_fits_gives_none() {
    let (base, _) = serve(Box::new(server));
    let store = Store::in_memory().unwrap();
    let t = danmaku_target("srv".into(), episode("别的剧", 1, 1));
    assert!(danmaku_resolve(store.clone(), config(&base), t)
        .await
        .unwrap()
        .is_none());
    let mut none = config(&base);
    none.servers.clear();
    none.use_builtin = false;
    let t = danmaku_target("srv".into(), episode("天外", 1, 2));
    assert!(danmaku_resolve(store, none, t).await.unwrap().is_none());
}
