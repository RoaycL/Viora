//! Danmaku end to end against a synthetic dandanplay-compatible server
//! (`http://127.0.0.1:port/<token>`): auto-match, the search fallback,
//! remembered picks, caching, and that the token never reaches the log.
mod common;

use std::sync::{Arc, Mutex};
use std::time::Duration;

use common::{serve, serve_raw, Seen};
use serde_json::{json, Value};
use viora_engine::danmaku::{
    danmaku_choice, danmaku_load, danmaku_rematch, danmaku_resolve, danmaku_search,
    danmaku_set_choice, danmaku_target, danmaku_test, DanmakuChoice, DanmakuColorMode,
    DanmakuConfig, DanmakuConvert,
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
        use_builtin: false,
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
        Some(pick.clone())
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

    let automatic = danmaku_rematch(cfg.clone(), t.clone())
        .await
        .unwrap()
        .unwrap();
    assert_eq!(
        automatic.episode_id, 2002,
        "explicit rematch bypasses the offset"
    );
    assert_eq!(danmaku_choice(store.clone(), t.key).unwrap(), Some(pick));

    let messages = log.0.lock().unwrap().join("\n");
    assert!(messages.contains("/api/v2/comment"), "{messages}");
    assert!(
        !messages.contains(TOKEN),
        "the token stays out of the log: {messages}"
    );
}

#[tokio::test]
async fn a_title_can_supply_the_missing_episode_but_list_position_cannot() {
    let (base, calls) = serve(Box::new(|req| {
        let reply = if req.target.ends_with("/match") {
            let body: Value = serde_json::from_str(&req.body).unwrap();
            assert_eq!(body["fileName"], "天外 S01E02");
            json!({"isMatched":true,"matches":[
                {"episodeId":9,"animeTitle":"天外(2024)","episodeTitle":"第九集"},
                {"episodeId":3,"animeTitle":"天外(2024)","episodeTitle":"特别篇"},
                {"episodeId":5,"animeTitle":"天外(2024)","episodeTitle":"远行"}
            ]})
        } else if req.target.contains("/search/anime?") {
            json!({"animes":[{"animeId":1,"animeTitle":"天外(2024)"}]})
        } else if req.target.ends_with("/bangumi/1") {
            json!({"bangumi":{"episodes":[
                {"episodeId":1,"episodeNumber":1},
                {"episodeId":5,"episodeTitle":"远行"},
                {"episodeId":4,"episodeTitle":"第2集预告"},
                {"episodeId":2,"episodeTitle":"第二集"}
            ]}})
        } else if req.target.contains("/comment/") {
            comments(1, "ok")
        } else {
            return (404, "{}".into());
        };
        (200, reply.to_string())
    }));
    let mut item = episode("天外", 1, 2);
    item.episode_number = None;
    item.year = Some(2025); // Air date of this episode, not the show's first year.
    let store = Store::in_memory().unwrap();
    for title in ["天外 第2集", "天外 S01E02", "第二集"] {
        item.name = title.into();
        let t = danmaku_target("srv".into(), item.clone());
        assert_eq!((t.episode, t.movie_year), (Some(2), None));
        let got = danmaku_resolve(store.clone(), config(&base), t.clone())
            .await
            .unwrap()
            .unwrap();
        assert_eq!(got.episode_id, 2);
        assert_eq!(danmaku_choice(store.clone(), t.key).unwrap(), None);
    }
    assert!(calls
        .lock()
        .unwrap()
        .iter()
        .filter(|c| c.target.contains("/comment/"))
        .all(|c| c.target.contains("/comment/2?")));
}

#[tokio::test]
async fn missing_or_contradictory_episode_does_not_apply_a_saved_season_offset() {
    let (base, calls) = serve(Box::new(server));
    let store = Store::in_memory().unwrap();
    let cfg = config(&base);
    let choice = DanmakuChoice {
        server: Some(format!("{base}/{TOKEN}")),
        anime_id: Some(2),
        anime_title: Some("天外 第二季".into()),
        offset: 1,
        shift_ms: 250,
    };
    let key = "srv/show/s2".to_string();
    danmaku_set_choice(store.clone(), key.clone(), choice.clone()).unwrap();
    for (name, number) in [
        ("特别篇", None),
        ("2024", None),
        ("第2集 预告", None),
        ("第2集", Some(9)),
        ("第2集", Some(0)),
    ] {
        let mut item = episode("天外", 2, 2);
        item.name = name.into();
        item.episode_number = number;
        let t = danmaku_target("srv".into(), item);
        assert_eq!(t.key, key);
        assert!(danmaku_resolve(store.clone(), cfg.clone(), t)
            .await
            .unwrap()
            .is_none());
    }
    let special = danmaku_target("srv".into(), episode("天外", 0, 2));
    assert!(danmaku_rematch(cfg.clone(), special)
        .await
        .unwrap()
        .is_none());
    assert!(calls.lock().unwrap().is_empty());
    assert_eq!(danmaku_choice(store.clone(), key).unwrap(), Some(choice));
    let t = danmaku_target("srv".into(), episode("天外", 2, 2));
    assert_eq!(
        danmaku_resolve(store, cfg, t)
            .await
            .unwrap()
            .unwrap()
            .episode_id,
        2003
    );
}

#[tokio::test]
async fn a_movie_remake_is_rejected_on_match_and_search_but_can_be_chosen_manually() {
    let (base, calls) = serve(Box::new(|req| {
        let reply = if req.target.ends_with("/match") {
            json!({"isMatched":true,"matches":[
                {"episodeId":19,"animeTitle":"天外(2024)","episodeTitle":"正片"}
            ]})
        } else if req.target.contains("/search/anime?") {
            json!({"animes":[
                {"animeId":1,"animeTitle":"天外（2024）"},
                {"animeId":2,"animeTitle":"天外","year":"2024"},
                {"animeId":3,"animeTitle":"天外(2012)【电影】"}
            ]})
        } else if req.target.ends_with("/bangumi/3") {
            json!({"bangumi":{"episodes":[{"episodeId":31,"episodeTitle":"正片"}]}})
        } else if req.target.contains("/comment/") {
            comments(1, "ok")
        } else {
            return (404, "{}".into());
        };
        (200, reply.to_string())
    }));
    let mut item = episode("天外", 1, 2);
    item.kind = ItemKind::Movie;
    item.name = "天外".into();
    item.year = Some(2012);
    let cfg = config(&base);
    let got = danmaku_rematch(cfg.clone(), danmaku_target("srv".into(), item))
        .await
        .unwrap()
        .unwrap();
    assert_eq!(got.episode_id, 31);
    assert!(!calls
        .lock()
        .unwrap()
        .iter()
        .any(|c| c.target.contains("/comment/19?")));
    let manual = danmaku_search(cfg, "天外".into(), None, true).await;
    assert!(manual.iter().any(|a| a.anime_id == 1));
}

#[tokio::test]
async fn a_partial_title_or_a_season_number_in_another_title_cannot_win() {
    let (base, calls) = serve(Box::new(|req| {
        let reply = if req.target.ends_with("/match") {
            json!({"isMatched":true,"matches":[
                {"episodeId":12,"animeTitle":"天外奇谭","episodeTitle":"第2集"}
            ]})
        } else if req.target.contains("/search/anime?") {
            json!({"animes":[{"animeId":2,"animeTitle":"天外奇谭 第二季"}]})
        } else {
            return (404, "{}".into());
        };
        (200, reply.to_string())
    }));
    let target = danmaku_target("srv".into(), episode("天外", 2, 2));
    assert!(danmaku_rematch(config(&base), target)
        .await
        .unwrap()
        .is_none());
    assert_eq!(calls.lock().unwrap().len(), 2);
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
        let (backup, requests) = serve(Box::new(move |request| {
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
        cfg.servers.push(format!("{backup}/{TOKEN}"));
        let target = danmaku_target("srv".into(), episode("天外", 1, 2));
        let track = danmaku_resolve(Store::in_memory().unwrap(), cfg, target)
            .await
            .unwrap()
            .unwrap();
        if preferred_matches {
            assert!(!requests
                .lock()
                .unwrap()
                .iter()
                .any(|r| r.target.contains("/comment/")));
        }
        let winner = if preferred_matches { primary } else { backup };
        assert_eq!(track.server, format!("{winner}/{TOKEN}"));
    }
}

#[tokio::test]
async fn wrong_episode_empty_and_failed_download_keep_the_next_match_available() {
    for mode in [
        "title",
        "number",
        "other season",
        "503",
        "empty",
        "filtered",
    ] {
        let (base, seen) = serve(Box::new(move |request| {
            let primary = request.target.starts_with("/a/");
            let reply = if request.target.ends_with("/match") {
                let mut m =
                    json!({"episodeId":1002,"animeTitle":"天外(2024)","episodeTitle":"第2集"});
                if primary {
                    match mode {
                        "title" => m["episodeTitle"] = json!("第9集"),
                        "number" => m["episodeNumber"] = json!("9"),
                        "other season" => m["animeTitle"] = json!("天外 第二季"),
                        _ => {}
                    }
                }
                json!({"isMatched":true, "matches":[m]})
            } else if request.target.contains("/comment/1002?") {
                if primary {
                    match mode {
                        "503" => return (503, "{}".into()),
                        "empty" => comments(0, ""),
                        "filtered" => comments(2, "剧透"),
                        _ => comments(1, "错误"),
                    }
                } else {
                    comments(2, "备用")
                }
            } else {
                return (404, "{}".into());
            };
            (200, reply.to_string())
        }));
        let mut cfg = config(&base);
        cfg.servers = vec![format!("{base}/a"), format!("{base}/b")];
        let t = danmaku_target("srv".into(), episode("天外", 1, 2));
        let track = danmaku_resolve(Store::in_memory().unwrap(), cfg, t)
            .await
            .unwrap()
            .unwrap();
        let calls = seen.lock().unwrap();
        assert!(
            !calls.iter().any(|r| r.target.contains("/search/")),
            "{mode}"
        );
        let downloads: Vec<_> = calls
            .iter()
            .filter(|r| r.target.contains("/comment/"))
            .map(|r| r.target.split('/').nth(1).unwrap())
            .collect();
        match mode {
            "503" | "empty" => assert_eq!(downloads, ["a", "b"], "{mode}"),
            "filtered" => {
                assert_eq!(downloads, ["a"]);
                assert!(track.comments.is_empty());
                continue;
            }
            _ => assert_eq!(downloads, ["b"], "{mode}"),
        }
        assert_eq!(track.comments[0].text, "备用0", "{mode}");
    }
}

#[tokio::test]
async fn a_download_failure_survives_search_and_the_same_episode_is_not_fetched_twice() {
    for status in [200, 503] {
        let (base, seen) = serve(Box::new(move |r| {
            if r.target.contains("/comment/1002?") {
                return (status, comments(0, "").to_string());
            }
            if r.target.ends_with("/bangumi/1") {
                return (
                    200,
                    json!({"bangumi":{"episodes":[{"episodeId":1002,"episodeNumber":2}]}})
                        .to_string(),
                );
            }
            server(r)
        }));
        let cfg = config(&base);
        let t = danmaku_target("srv".into(), episode("天外", 1, 2));
        let result = danmaku_rematch(cfg, t).await;
        if status == 503 {
            assert!(
                matches!(result, Err(Error::ServerError(ref e)) if e.contains("503")),
                "{result:?}"
            );
        } else {
            assert!(result.unwrap().unwrap().comments.is_empty());
        }
        assert_eq!(
            seen.lock()
                .unwrap()
                .iter()
                .filter(|s| s.target.contains("/comment/"))
                .count(),
            1
        );
    }
}

#[tokio::test]
async fn search_keeps_each_server_even_when_anime_ids_match_and_skips_numbered_conflicts() {
    let (base, calls) = serve(Box::new(|r| {
        let reply = if r.target.ends_with("/match") {
            json!({"isMatched":false})
        } else if r.target.contains("/search/anime?") {
            json!({"animes":[{"animeId":1,"animeTitle":"天外"}]})
        } else if r.target.ends_with("/bangumi/1") {
            let title = if r.target.starts_with("/first") {
                "第九集"
            } else {
                "第二集"
            };
            json!({"bangumi":{"episodes":[{"episodeTitle":"第一集","episodeId":1},{"episodeTitle":title,"episodeId":2}]}})
        } else if r.target.contains("/comment/2?") {
            comments(2, "ok")
        } else {
            return (404, "{}".into());
        };
        (200, reply.to_string())
    }));
    let mut cfg = config(&base);
    cfg.servers = vec![format!("{base}/first"), format!("{base}/backup")];
    let t = danmaku_target("srv".into(), episode("天外", 1, 2));
    let track = danmaku_rematch(cfg, t).await.unwrap().unwrap();
    assert_eq!(track.server, format!("{base}/backup"));
    assert!(!calls
        .lock()
        .unwrap()
        .iter()
        .any(|r| r.target.starts_with("/first/api/v2/comment/")));
}

#[tokio::test]
async fn when_all_lookup_requests_fail_the_player_gets_an_error() {
    let (base, _) = serve(Box::new(|_| (503, "{}".into())));
    let cfg = config(&base);
    let t = danmaku_target("srv".into(), episode("天外", 1, 2));
    assert!(matches!(
        danmaku_rematch(cfg, t).await,
        Err(Error::ServerError(_))
    ));
}

#[tokio::test]
async fn oversized_merged_response_gets_one_attempt_without_related_sources() {
    let (base, seen) = serve_raw(Box::new(|r| {
        if r.target.contains("withRelated=true") {
            return b"HTTP/1.1 200 OK\r\nContent-Length: 67108865\r\nConnection: close\r\n\r\n"
                .to_vec();
        }
        let body = comments(1, "单源").to_string();
        format!(
            "HTTP/1.1 200 OK\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
            body.len()
        )
        .into_bytes()
    }));
    let track = danmaku_load(config(&base), format!("{base}/{TOKEN}"), 42, "作品".into())
        .await
        .unwrap();
    assert_eq!(track.comments[0].text, "单源0");
    let calls = seen.lock().unwrap();
    assert_eq!(calls.len(), 2);
    assert!(
        calls[0].target.contains("withRelated=true")
            && calls[1].target.contains("withRelated=false")
    );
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
    let t = danmaku_target("srv".into(), episode("天外", 1, 2));
    assert!(danmaku_resolve(store, none, t).await.unwrap().is_none());
}

#[tokio::test]
async fn filtered_hit_does_not_steal_the_id_of_a_clean_result() {
    let (base, _) = serve(Box::new(|_| {
        (
            200,
            json!({"animes": [
                {"animeId":7,"animeTitle":"天外 解说"},
                {"animeId":7,"animeTitle":"天外"}
            ]})
            .to_string(),
        )
    }));
    let cfg = config(&base);
    let found = danmaku_search(cfg, "天外".into(), None, false).await;
    assert_eq!(found.len(), 1);
    assert_eq!(found[0].title, "天外");
}

#[tokio::test]
async fn missing_lists_are_errors_but_explicit_empty_comments_are_valid() {
    let (base, _) = serve(Box::new(|s| {
        if s.target.contains("/comment/1?") {
            (200, r#"{"comments":[]}"#.into())
        } else {
            (200, r#"{"error":"backend offline"}"#.into())
        }
    }));
    let cfg = config(&base);
    let url = format!("{base}/{TOKEN}");
    assert!(danmaku_load(cfg.clone(), url.clone(), 1, "".into())
        .await
        .unwrap()
        .comments
        .is_empty());
    assert!(matches!(
        danmaku_load(cfg, url.clone(), 2, "".into()).await,
        Err(Error::InvalidResponse(_))
    ));
    assert!(matches!(
        danmaku_test(url).await,
        Err(Error::InvalidResponse(_))
    ));
}

#[tokio::test]
async fn oversized_episode_is_rejected_from_headers_before_a_short_read() {
    let (base, seen) = serve_raw(Box::new(|_| {
        b"HTTP/1.1 200 OK\r\nContent-Length: 67108865\r\nConnection: close\r\n\r\n".to_vec()
    }));
    let error = danmaku_load(config(&base), format!("{base}/{TOKEN}"), 1, String::new())
        .await
        .unwrap_err();
    assert!(matches!(error, Error::InvalidResponse(_)));
    let message = error.to_string();
    assert!(message.contains("reason=body_too_large") && message.contains("64 MiB"));
    assert!(!message.contains(TOKEN));
    assert_eq!(seen.lock().unwrap().len(), 2);
}

#[tokio::test]
async fn late_failure_and_trailing_junk_cannot_publish_or_cache_partial_rows() {
    use std::sync::atomic::{AtomicUsize, Ordering};
    let calls = AtomicUsize::new(0);
    let (base, seen) = serve(Box::new(move |_| {
        let body = match calls.fetch_add(1, Ordering::Relaxed) {
            0 => r#"{"comments":[{"p":"1","m":"stale"}],"success":false}"#,
            1 => r#"{"comments":[{"p":"1","m":"stale"}]}trailing"#,
            _ => r#"{"comments":[null,{"p":"2","m":null,"message":"ok"}]}"#,
        };
        (200, body.to_string())
    }));
    let load = || danmaku_load(config(&base), format!("{base}/{TOKEN}"), 8, String::new());
    assert!(matches!(load().await, Err(Error::ServerError(_))));
    assert!(matches!(load().await, Err(Error::InvalidResponse(_))));
    assert_eq!(load().await.unwrap().comments[0].text, "ok");
    assert_eq!(seen.lock().unwrap().len(), 3);
}

#[tokio::test]
async fn large_episode_filters_before_sampling_and_does_not_keep_the_raw_track() {
    use std::fmt::Write;
    let (base, seen) = serve(Box::new(|_| {
        let mut body = String::from(r#"{"comments":["#);
        for i in (1..=110_000).rev() {
            let message = if i > 9 { "剧透" } else { "可以看" };
            write!(body, r#"{{"p":"{i},1,42","m":"{message}"}}, "#).unwrap();
        }
        body.push_str(r#"{"p":"0,5,0,255,1,2,3,4","message":"最后一条"}]}"#);
        (200, body)
    }));
    let mut cfg = config(&base);
    cfg.max_count = 10;
    let server = format!("{base}/{TOKEN}");
    let track = danmaku_load(cfg.clone(), server.clone(), 9, String::new())
        .await
        .unwrap();
    assert_eq!(track.comments.len(), 10);
    assert_eq!(track.comments[0].text, "最后一条");
    assert_eq!(track.comments[0].color, 255);
    assert!(track
        .comments
        .windows(2)
        .all(|w| w[0].time_ms < w[1].time_ms));
    cfg.block_words.clear();
    cfg.max_count = 3000;
    let again = danmaku_load(cfg, server, 9, String::new()).await.unwrap();
    assert_eq!(again.comments.len(), 3000);
    assert_eq!(seen.lock().unwrap().len(), 2);
}

#[test]
fn concurrent_picks_for_different_seasons_survive_and_bad_history_is_preserved() {
    let store = Store::in_memory().unwrap();
    let pick = DanmakuChoice {
        server: None,
        anime_id: None,
        anime_title: None,
        offset: 1,
        shift_ms: -10,
    };
    let start = std::sync::Barrier::new(12);
    std::thread::scope(|scope| {
        for i in 0..12 {
            let (store, pick, start) = (store.clone(), pick.clone(), &start);
            scope.spawn(move || {
                start.wait();
                danmaku_set_choice(store, format!("srv/title/s{i}"), pick).unwrap();
            });
        }
    });
    for i in 0..12 {
        assert_eq!(
            danmaku_choice(store.clone(), format!("srv/title/s{i}"))
                .unwrap()
                .as_ref(),
            Some(&pick)
        );
    }
    let key = "danmaku.choices.v1";
    store.set_setting(key.into(), Some("[".into())).unwrap();
    assert!(matches!(
        danmaku_set_choice(store.clone(), "next".into(), pick),
        Err(Error::Storage(_))
    ));
    assert_eq!(store.setting(key.into()).unwrap().as_deref(), Some("["));
}

#[tokio::test]
async fn a_failed_name_match_does_not_mask_a_later_comment_error() {
    let (base, _) = serve(Box::new(|r| {
        if r.target.ends_with("/match") {
            return (
                200,
                json!({"success":false,"errorMessage":"invalid match input"}).to_string(),
            );
        }
        if r.target.contains("/search/anime?") {
            return (
                200,
                json!({"animes":[{"animeId":1,"animeTitle":"天外"}]}).to_string(),
            );
        }
        if r.target.ends_with("/bangumi/1") {
            return (
                200,
                json!({"bangumi":{"episodes":[{"episodeId":1,"episodeNumber":2}]}}).to_string(),
            );
        }
        (503, "{}".into())
    }));
    let cfg = config(&base);
    let target = danmaku_target("srv".into(), episode("天外", 1, 2));
    assert!(
        matches!(danmaku_rematch(cfg, target).await, Err(Error::ServerError(e)) if e.contains("comment/1") && e.contains("503"))
    );
}

#[tokio::test]
async fn source_report_distinguishes_empty_filtered_and_failed_and_retries_only_failed() {
    use std::sync::atomic::{AtomicBool, Ordering};
    use viora_engine::danmaku::{danmaku_report, DanmakuOutcome::*};
    let down = Arc::new(AtomicBool::new(true));
    let unavailable = down.clone();
    let (base, seen) = serve(Box::new(move |r| {
        let key = r.target.split('/').nth(1).unwrap();
        if key == "error" && unavailable.load(Ordering::Relaxed) {
            return (503, "{}".into());
        }
        let reply = if r.target.ends_with("/match") {
            json!({"isMatched":true,"matches":[{"episodeId":1002,"animeTitle":"天外(2024)","episodeTitle":"第2集"}]})
        } else if r.target.contains("/comment/") {
            match key {
                "filtered" => comments(3, "剧透"),
                "empty" => comments(0, ""),
                "error" => comments(5, "ok"),
                _ => panic!("unexpected source"),
            }
        } else {
            json!({"animes":[]})
        };
        (200, reply.to_string())
    }));
    let mut cfg = config(&base);
    cfg.max_count = 2;
    let t = danmaku_target("srv".into(), episode("天外", 1, 2));
    let store = Store::in_memory().unwrap();
    let mut retry = Vec::new();
    for paths in [["error", "empty"], ["empty", "error"]] {
        cfg.servers = paths.map(|p| format!("{base}/{p}")).to_vec();
        let report = danmaku_report(store.clone(), cfg.clone(), t.clone(), false, vec![])
            .await
            .unwrap();
        assert!(report.track.unwrap().comments.is_empty());
        assert_eq!(report.sources.len(), 2);
        retry.clear();
        for (path, source) in paths.iter().zip(&report.sources) {
            assert!(!source.key.contains(&base));
            if *path == "error" {
                assert!(source.retryable);
                assert_eq!(source.outcome, Failed);
                assert_eq!(source.error_code.as_deref(), Some("ServerError"));
                retry.push(source.key.clone());
            } else {
                assert_eq!(source.outcome, Empty);
                assert!(!source.retryable);
            }
        }
    }
    cfg.servers = vec![format!("{base}/filtered")];
    let filtered = danmaku_report(store.clone(), cfg.clone(), t.clone(), false, vec![])
        .await
        .unwrap();
    let first = &filtered.sources[0];
    assert_eq!(
        (first.outcome, first.raw_count, first.filtered_count),
        (Filtered, 3, 3)
    );
    assert!(!first.retryable && filtered.track.unwrap().comments.is_empty());
    // A removed source cannot be re-enabled by an old retry button.
    down.store(false, Ordering::Relaxed);
    seen.lock().unwrap().clear();
    let removed = danmaku_report(store.clone(), cfg.clone(), t.clone(), false, retry.clone())
        .await
        .unwrap();
    assert!(removed.sources.is_empty() && seen.lock().unwrap().is_empty());
    cfg.servers.push(format!("{base}/error"));
    let recovered = danmaku_report(store, cfg, t, false, retry).await.unwrap();
    assert_eq!(recovered.sources.len(), 1);
    assert_eq!(recovered.sources[0].outcome, Ready);
    let track = recovered.track.unwrap();
    // Thinning is independent of text filtering.
    assert_eq!(
        (track.raw_count, track.filtered_count, track.comments.len()),
        (5, 0, 2)
    );
    assert!(seen
        .lock()
        .unwrap()
        .iter()
        .all(|r| r.target.starts_with("/error/")));
}

#[tokio::test]
async fn a_stalled_match_or_download_allows_one_verified_backup_never_a_mixed_track() {
    use viora_engine::danmaku::{danmaku_report, DanmakuOutcome};
    for stalled in ["match", "comment"] {
        let (release, wait) = std::sync::mpsc::channel();
        let wait = Mutex::new(wait);
        let (primary, _) = serve(Box::new(move |r| {
            if r.target.contains(stalled) {
                let _ = wait.lock().unwrap().recv_timeout(Duration::from_secs(8));
            }
            server(r)
        }));
        let (other, seen) = serve(Box::new(|r| {
            if r.target.ends_with("/match") {
                return (200,json!({"isMatched":true,"matches":[{"episodeId":1002,"animeTitle":"天外","episodeTitle":"第2集"}]}).to_string());
            }
            (200, comments(3, "备用").to_string())
        }));
        let mut cfg = config(&primary);
        cfg.servers
            .extend(["a", "b", "c"].map(|key| format!("{other}/{key}")));
        let target = danmaku_target("srv".into(), episode("天外", 1, 2));
        let report = tokio::time::timeout(
            Duration::from_secs(4),
            danmaku_report(Store::in_memory().unwrap(), cfg, target, false, vec![]),
        )
        .await
        .expect("a blocked source cannot delay a matching standby forever")
        .unwrap();
        let _ = release.send(());
        assert_eq!(report.sources[0].outcome, DanmakuOutcome::Skipped);
        let track = report.track.unwrap();
        assert_eq!(track.comments.len(), 3);
        assert!(track.comments.iter().all(|c| c.text.starts_with("备用")));
        assert_eq!(
            seen.lock()
                .unwrap()
                .iter()
                .filter(|s| s.target.contains("/comment/"))
                .count(),
            1
        );
    }
}
