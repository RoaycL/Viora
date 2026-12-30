//! 飞牛影视 client against a synthetic loopback server that checks every
//! Authx signature the way the real server does.
mod common;

use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::Arc;

use common::{identity, serve, Seen};
use serde_json::{json, Value};
use viora_engine::ffi::ServerAccount;
use viora_engine::fnos::{self, FnosClient};
use viora_engine::models::{ItemKind, ReportKind, ServerKind, StreamKind, VideoRange};
use viora_engine::Error;

fn path(target: &str) -> &str {
    target.split('?').next().unwrap()
}

/// Recomputes the signature from the request, like the server.
fn signed(seen: &Seen) -> bool {
    let Some(header) = seen.header("Authx") else {
        return false;
    };
    let field = |k: &str| {
        header
            .split('&')
            .find_map(|p| p.strip_prefix(&format!("{k}=")))
            .map(str::to_owned)
    };
    let (Some(nonce), Some(ts)) = (field("nonce"), field("timestamp")) else {
        return false;
    };
    let url = url::Url::parse(&format!("http://x{}", seen.target)).unwrap();
    let query: Vec<(String, String)> = url
        .query_pairs()
        .map(|(k, v)| (k.into_owned(), v.into_owned()))
        .collect();
    let query: Vec<(&str, String)> = query.iter().map(|(k, v)| (k.as_str(), v.clone())).collect();
    let body = (seen.method != "GET").then_some(seen.body.as_str());
    let expected = fnos::authx(
        path(&seen.target),
        body,
        &query,
        nonce.parse().unwrap(),
        ts.parse().unwrap(),
    );
    expected == header
}

fn ok(data: Value) -> (u16, String) {
    (200, json!({"code": 0, "msg": "", "data": data}).to_string())
}

fn fail(code: i64) -> (u16, String) {
    (200, json!({"code": code, "msg": "x"}).to_string())
}

fn body(seen: &Seen) -> Value {
    serde_json::from_str(&seen.body).unwrap_or(Value::Null)
}

/// Common routes; `extra` answers first. Rejects unsigned or unauthenticated calls.
fn server(
    extra: impl Fn(&Seen) -> Option<(u16, String)> + Send + Sync + 'static,
) -> (String, Arc<std::sync::Mutex<Vec<Seen>>>) {
    serve(Box::new(move |seen| {
        if !signed(seen) {
            return fail(5000);
        }
        if seen.header("Cookie") != Some("mode=relay") {
            return fail(-1);
        }
        if let Some(r) = extra(seen) {
            return r;
        }
        let authed = seen.header("Authorization") == Some("tok");
        match (seen.method.as_str(), path(&seen.target)) {
            ("POST", "/v/api/v1/login") => {
                let b = body(seen);
                if b["app_name"] == "trimemedia-web"
                    && b["username"] == "me"
                    && b["password"] == "pw"
                    && b["nonce"].is_string()
                {
                    ok(json!({"token": "tok"}))
                } else {
                    fail(-15)
                }
            }
            (_, _) if !authed => fail(-2),
            ("GET", "/v/api/v1/user/info") => ok(json!({"guid": "user-guid", "username": "me"})),
            ("GET", "/v/api/v1/tag/genres") => ok(json!([{"id": 18, "value": "剧情"}])),
            _ => fail(-404),
        }
    }))
}

fn signed_in(base: &str) -> FnosClient {
    FnosClient::new(base, "me", identity())
        .unwrap()
        .with_session("user-guid", "tok")
}

#[tokio::test]
async fn login_signs_every_call_and_retries_a_padded_password() {
    let (base, log) = server(|_| None);
    let mut client = FnosClient::new(&base, "me", identity()).unwrap();
    assert!(matches!(
        client.login("bad").await,
        Err(Error::AuthRejected(_))
    ));
    let session = client.login("pw ").await.unwrap();
    assert_eq!(
        (session.user_id.as_str(), session.token.as_str()),
        ("user-guid", "tok")
    );
    let seen = log.lock().unwrap().clone();
    // bad, "pw " (rejected), "pw", user/info
    assert_eq!(seen.len(), 4);
    assert!(seen.iter().all(signed));
    assert_eq!(seen[3].header("Authorization"), Some("tok"));
    assert!(seen[0].header("Authorization").is_none());
}

#[tokio::test]
async fn library_pages_are_complete_and_episodes_learn_their_series() {
    let (base, log) = server(|seen| match path(&seen.target) {
        "/v/api/v1/item/list" => {
            let b = body(seen);
            assert_eq!(b["ancestor_guid"], "lib");
            assert_eq!(b["tags"]["type"], json!(["Movie", "TV"]));
            let page = b["page"].as_i64().unwrap();
            let range = if page == 1 { 0..100 } else { 100..150 };
            let list: Vec<Value> = range
                .map(|i| json!({"guid": format!("m{i}"), "type": "Movie", "title": format!("M{i}"), "release_date": "2021-05-01", "genres": [18], "runtime": 90, "vote_average": "7.5", "poster": "/p.webp"}))
                .collect();
            Some(ok(json!({"total": 150, "list": list})))
        }
        _ => None,
    });
    let items = signed_in(&base).library_items("lib").await.unwrap();
    assert_eq!(items.len(), 150);
    let first = &items[0];
    assert_eq!(
        (first.year, first.runtime_ms, first.community_rating),
        (Some(2021), Some(5_400_000), Some(7.5))
    );
    assert_eq!(first.genres, vec!["剧情"]);
    assert_eq!(first.premiere_ms, Some(1_619_827_200_000));
    assert_eq!(first.primary_image_tag.as_deref(), Some("/p.webp"));
    let pages: Vec<i64> = log
        .lock()
        .unwrap()
        .iter()
        .filter(|s| path(&s.target).ends_with("item/list"))
        .map(|s| body(s)["page"].as_i64().unwrap())
        .collect();
    assert_eq!(pages, vec![1, 2]);
}

#[tokio::test]
async fn short_or_repeated_pages_are_refused() {
    for bad in ["short", "dup"] {
        let (base, _) = server(move |seen| match path(&seen.target) {
            "/v/api/v1/item/list" => {
                let page = body(seen)["page"].as_i64().unwrap();
                let n = if bad == "short" && page == 1 { 99 } else { 100 };
                let list: Vec<Value> = (0..n)
                    .map(|i| json!({"guid": if bad == "dup" { format!("m{i}") } else { format!("p{page}-{i}") }, "type": "Movie"}))
                    .collect();
                Some(ok(json!({"total": 200, "list": list})))
            }
            _ => None,
        });
        assert!(
            matches!(
                signed_in(&base).library_items("lib").await,
                Err(Error::InvalidResponse(_))
            ),
            "{bad}"
        );
    }
}

#[tokio::test]
async fn expired_token_signs_in_again_once() {
    let (base, log) = server(|seen| match path(&seen.target) {
        "/v/api/v1/mediadb/list" if seen.header("Authorization") == Some("old") => Some(fail(-2)),
        "/v/api/v1/mediadb/list" => Some(ok(json!([
            {"guid": "a", "title": "电影", "category": "Movie", "posters": ["/a.webp"]},
            {"guid": "b", "title": "照片", "category": "Photo"},
            {"guid": "c", "title": "剧集", "category": "TV"}
        ]))),
        _ => None,
    });
    let mut client = FnosClient::new(&base, "me", identity()).unwrap();
    client.login("pw").await.unwrap();
    client.set_session("user-guid", "old");
    // Without a known password there is nothing to retry with.
    assert!(matches!(
        FnosClient::new(&base, "me", identity())
            .unwrap()
            .with_session("u", "old")
            .libraries()
            .await,
        Err(Error::AuthRejected(_))
    ));
    let libs = client.libraries().await.unwrap();
    assert_eq!(
        libs.iter().map(|l| l.id.as_str()).collect::<Vec<_>>(),
        vec!["a", "c"]
    );
    assert_eq!(libs[0].primary_image_tag.as_deref(), Some("/a.webp"));
    assert_eq!(libs[1].collection_type.as_deref(), Some("tvshows"));
    assert_eq!(client.session().unwrap().token, "tok");
    let logins = log
        .lock()
        .unwrap()
        .iter()
        .filter(|s| s.target.ends_with("/login"))
        .count();
    assert_eq!(logins, 2);
}

#[tokio::test]
async fn automatic_relogin_cannot_replace_the_index_with_another_users_catalog() {
    use viora_engine::index::sync_index;
    use viora_engine::store::{account_scope, Store};

    let lookups = AtomicUsize::new(0);
    let (base, log) = server(move |seen| match path(&seen.target) {
        "/v/api/v1/mediadb/list" if seen.header("Authorization") == Some("old") => Some(fail(-2)),
        "/v/api/v1/mediadb/list" => Some(ok(json!([]))),
        "/v/api/v1/user/info" if lookups.fetch_add(1, Ordering::SeqCst) > 0 => {
            Some(ok(json!({"guid": "different-user"})))
        }
        _ => None,
    });
    let account = ServerAccount::new(ServerKind::Fnos, base, "me".into(), identity()).unwrap();
    let first = account.login("pw".into()).await.unwrap();
    account
        .restore(first.user_id.clone(), "old".into())
        .await
        .unwrap();
    let scope = account_scope(
        "s".into(),
        ServerKind::Fnos,
        "me".into(),
        Some(first.user_id),
    );
    let store = Store::in_memory().unwrap();
    store
        .bind_index_accounts([("s".into(), scope.clone())].into())
        .unwrap();
    let result = sync_index(store.clone(), account, "s".into(), scope, true).await;
    assert!(matches!(result, Err(Error::AuthRejected(_))), "{result:?}");
    assert_eq!(store.index_synced_at("s".into()).unwrap(), None);
    assert_eq!(
        log.lock()
            .unwrap()
            .iter()
            .filter(|s| s.target.ends_with("mediadb/list"))
            .count(),
        1
    );
}

#[tokio::test]
async fn failed_user_info_does_not_publish_an_unverified_token() {
    for response in [(503, String::new()), ok(json!({})), fail(-2)] {
        let lookups = AtomicUsize::new(0);
        let (base, _) = server(move |seen| match path(&seen.target) {
            "/v/api/v1/mediadb/list" if seen.header("Authorization") == Some("old") => {
                Some(fail(-2))
            }
            "/v/api/v1/mediadb/list" => Some(ok(json!([]))),
            "/v/api/v1/user/info" if lookups.fetch_add(1, Ordering::SeqCst) > 0 => {
                Some(response.clone())
            }
            _ => None,
        });
        let mut client = FnosClient::new(&base, "me", identity()).unwrap();
        client.login("pw").await.unwrap();
        client.set_session("user-guid", "old");
        let before = client.session();
        assert!(client.libraries().await.is_err());
        assert_eq!(client.session(), before);
    }
}

#[tokio::test]
async fn bad_signature_is_retried() {
    let calls = Arc::new(AtomicUsize::new(0));
    let c = calls.clone();
    let (base, _) = server(move |seen| match path(&seen.target) {
        "/v/api/v1/play/list" if c.fetch_add(1, Ordering::SeqCst) < 2 => Some(fail(5000)),
        "/v/api/v1/play/list" => Some(ok(json!([
            {"guid": "m1", "type": "Movie", "title": "半", "ts": 600, "duration": 6000},
            {"guid": "m2", "type": "Movie", "title": "完", "ts": 0},
            {"guid": "e1", "type": "Episode", "title": "第1集", "parent_guid": "s1", "tv_title": "剧", "season_number": 1, "episode_number": 1, "watched_ts": 30}
        ]))),
        "/v/api/v1/item/s1" => Some(ok(
            json!({"guid": "s1", "type": "Season", "parent_guid": "tv1"}),
        )),
        _ => None,
    });
    let resume = signed_in(&base).resume(10).await.unwrap();
    assert_eq!(calls.load(Ordering::SeqCst), 3);
    assert_eq!(
        resume.iter().map(|i| i.id.as_str()).collect::<Vec<_>>(),
        vec!["m1", "e1"]
    );
    assert_eq!(resume[0].user_data.as_ref().unwrap().position_ms, 600_000);
    let ep = &resume[1];
    assert_eq!(ep.kind, ItemKind::Episode);
    assert_eq!(
        (
            ep.series_id.as_deref(),
            ep.season_id.as_deref(),
            ep.series_name.as_deref()
        ),
        (Some("tv1"), Some("s1"), Some("剧"))
    );
}

#[tokio::test]
async fn resume_only_looks_up_seasons_that_make_the_cut() {
    let (base, log) = server(|seen| match path(&seen.target) {
        "/v/api/v1/play/list" => {
            let mut rows = Vec::new();
            for i in 0..100 {
                let mut row = json!({
                    "guid": format!("ep{i}"), "type": "Episode", "parent_guid": format!("s{i}"),
                    "is_watched": i < 50, "watched_ts": "42"
                });
                if i == 50 {
                    row["ts"] = json!(0);
                }
                if i == 51 {
                    row["watched"] = json!("1");
                }
                rows.push(row);
            }
            Some(ok(Value::Array(rows)))
        }
        p if p.starts_with("/v/api/v1/item/") => Some(ok(json!({"parent_guid":"series"}))),
        _ => None,
    });
    let items = signed_in(&base).resume(1).await.unwrap();
    assert_eq!(items.len(), 1);
    assert_eq!(items[0].id, "ep52");
    assert_eq!(items[0].series_id.as_deref(), Some("series"));
    assert_eq!(items[0].user_data.as_ref().unwrap().position_ms, 42_000);
    let requests = log.lock().unwrap();
    let lookups: Vec<_> = requests
        .iter()
        .map(|r| path(&r.target))
        .filter(|p| p.starts_with("/v/api/v1/item/"))
        .collect();
    assert_eq!(lookups.len(), 1);
    assert_eq!(lookups[0], "/v/api/v1/item/s52");
}

#[tokio::test]
async fn watch_history_reads_one_snapshot_with_independent_limits_and_overlapping_episodes() {
    let (base, log) = server(|seen| match path(&seen.target) {
        "/v/api/v1/play/list" => Some(ok(json!([
            {"guid": "show", "type": "TV"},
            {"guid": "finished", "type": "Movie", "is_watched": "1", "ts": 51},
            {"guid": "a", "type": "Episode", "parent_guid": "s1", "watched_ts": "12"},
            {"guid": "past-recent-limit", "type": "Movie", "watched": true},
            {"guid": "b", "type": "Episode", "parent_guid": "s1", "ts": 14},
            {"guid": "older", "type": "Episode", "parent_guid": "s2", "ts": 23}
        ]))),
        "/v/api/v1/item/s1" => Some(ok(json!({"parent_guid":"series"}))),
        _ => None,
    });
    let account = ServerAccount::new(ServerKind::Fnos, base, "me".into(), identity()).unwrap();
    account.restore("u".into(), "tok".into()).await.unwrap();
    for limit in [0, 101] {
        assert!(matches!(
            account.watch_history(limit).await,
            Err(Error::InvalidArgument(_))
        ));
    }
    assert!(log.lock().unwrap().is_empty());
    let items = account.watch_history(2).await.unwrap();
    assert_eq!(
        items.iter().map(|i| i.id.as_str()).collect::<Vec<_>>(),
        ["a", "b", "finished"]
    );
    assert_eq!(items[0].user_data.as_ref().unwrap().position_ms, 12_000);
    assert_eq!(items[1].series_id.as_deref(), Some("series"));
    let requests = log.lock().unwrap();
    assert_eq!(
        requests.iter().map(|r| path(&r.target)).collect::<Vec<_>>(),
        [
            "/v/api/v1/play/list",
            "/v/api/v1/item/s1",
            "/v/api/v1/tag/genres"
        ]
    );
}

#[tokio::test]
async fn resume_does_not_hide_a_malformed_row_beyond_the_limit() {
    let (base, _) = server(|seen| match path(&seen.target) {
        "/v/api/v1/play/list" => Some(ok(json!([
            {"guid": "m1", "type": "Movie", "ts": 5},
            {"guid": "  ", "type": "Episode", "watched": true}
        ]))),
        _ => None,
    });
    assert!(matches!(
        signed_in(&base).resume(1).await,
        Err(Error::InvalidResponse(_))
    ));
    let account = ServerAccount::new(ServerKind::Fnos, base, "me".into(), identity()).unwrap();
    account.restore("u".into(), "tok".into()).await.unwrap();
    assert!(matches!(
        account.watch_history(1).await,
        Err(Error::InvalidResponse(_))
    ));
}

#[tokio::test]
async fn next_up_follows_the_last_watched_episode() {
    let (base, _) = server(|seen| match path(&seen.target) {
        "/v/api/v1/season/list/tv1" => Some(ok(json!([
            {"guid": "s0", "type": "Season", "season_number": 0},
            {"guid": "s1", "type": "Season", "season_number": 1}
        ]))),
        "/v/api/v1/episode/list/s0" => Some(ok(
            json!([{"guid": "sp", "type": "Episode", "parent_guid": "s0", "season_number": 0, "episode_number": 1}]),
        )),
        "/v/api/v1/episode/list/s1" => Some(ok(json!([
            {"guid": "e1", "type": "Episode", "parent_guid": "s1", "season_number": 1, "episode_number": 1, "watched": 1},
            {"guid": "e2", "type": "Episode", "parent_guid": "s1", "season_number": 1, "episode_number": 2, "watched": 1},
            {"guid": "e3", "type": "Episode", "parent_guid": "s1", "season_number": 1, "episode_number": 3}
        ]))),
        _ => None,
    });
    let client = signed_in(&base);
    assert_eq!(client.next_up("tv1").await.unwrap().unwrap().id, "e3");
    let eps = client.episodes("tv1", None).await.unwrap();
    assert_eq!(eps.len(), 4);
    assert!(eps.iter().all(|e| e.series_id.as_deref() == Some("tv1")));
}

#[tokio::test]
async fn versions_of_skips_per_item_stream_reads() {
    let account = ServerAccount::new(
        ServerKind::Fnos,
        "https://media.example".into(),
        "me".into(),
        identity(),
    )
    .unwrap();
    assert!(matches!(
        account.versions_of(vec!["a".into()]).await,
        Err(Error::Unsupported(_))
    ));
}

#[tokio::test]
async fn playback_streams_and_reports() {
    let (base, log) = server(|seen| match path(&seen.target) {
        "/v/api/v1/stream/list/m1" => Some(ok(json!({
            "files": [
                {"guid": "f1", "file_name": "a.mkv", "size": 100},
                {"guid": "f2", "file_name": "b.MP4", "size": 200},
                {"guid": "f3", "file_name": "c.iso", "can_play": 0}
            ],
            "video_streams": [
                {"guid": "v2", "media_guid": "f2", "index": 0, "codec_name": "HEVC", "width": 3840, "height": 2160, "bit_depth": 10, "color_range_type": "DOVI", "duration": 5400, "bps": 20000000, "avg_frame_rate": "23.976"},
                {"guid": "v1", "media_guid": "f1", "index": 0, "codec_name": "h264", "duration": 5400}
            ],
            "audio_streams": [
                {"guid": "a2", "media_guid": "f2", "index": 1, "codec_name": "eac3", "language": "und", "channels": 6},
                {"guid": "a3", "media_guid": "f2", "index": 2, "codec_name": "aac", "language": "chi", "is_default": 1, "bps": 128000}
            ],
            "subtitle_streams": [
                {"guid": "sub1", "media_guid": "f2", "index": 3, "format": "SRT", "is_external": 1, "language": "chi"}
            ]
        }))),
        "/v/api/v1/play/info" => Some(ok(json!({"media_guid": "f2"}))),
        "/v/api/v1/play/record" | "/v/api/v1/item/watched" | "/v/api/v1/item/favorite" => {
            Some(ok(Value::Null))
        }
        _ => None,
    });
    let client = signed_in(&base);
    let info = client.playback_info("m1", true).await.unwrap();
    assert_eq!(
        info.sources
            .iter()
            .map(|s| s.id.as_str())
            .collect::<Vec<_>>(),
        vec!["f2", "f1"]
    );
    let src = &info.sources[0];
    assert_eq!(
        (src.container.as_str(), src.runtime_ms, src.bitrate),
        ("mp4", Some(5_400_000), Some(20_128_000))
    );
    let video = src
        .streams
        .iter()
        .find(|s| s.kind == StreamKind::Video)
        .unwrap();
    assert_eq!(
        (video.codec.as_deref(), video.range, video.frame_rate),
        (Some("hevc"), VideoRange::DolbyVision, Some(23.976))
    );
    let audio: Vec<_> = src
        .streams
        .iter()
        .filter(|s| s.kind == StreamKind::Audio)
        .collect();
    assert_eq!(
        (
            audio[0].language.as_deref(),
            audio[0].is_default,
            audio[1].is_default
        ),
        (None, false, true)
    );
    let sub = src
        .streams
        .iter()
        .find(|s| s.kind == StreamKind::Subtitle)
        .unwrap();
    assert_eq!(
        (sub.codec.as_deref(), sub.delivery_url.as_deref()),
        (Some("srt"), Some("/v/api/v1/subtitle/dl/sub1"))
    );

    let stream = client.stream_request(src, None).unwrap();
    assert_eq!(stream.url, format!("{base}/v/api/v1/media/range/f2"));
    assert!(stream
        .headers
        .iter()
        .any(|h| h.name == "Authorization" && h.value == "tok"));
    let subtitle = client.subtitle_request(src, sub).unwrap();
    assert_eq!(subtitle.url, format!("{base}/v/api/v1/subtitle/dl/sub1"));
    assert!(subtitle.headers.iter().any(|h| h.name == "Authx"));

    client
        .report(ReportKind::Stopped, src, 754_900, None, false)
        .await
        .unwrap();
    client.set_played("m1", false).await.unwrap();
    client.set_favorite("m1", true).await.unwrap();
    let seen = log.lock().unwrap().clone();
    let record = seen
        .iter()
        .find(|s| path(&s.target).ends_with("play/record"))
        .unwrap();
    let b = body(record);
    assert_eq!(
        (
            b["item_guid"].clone(),
            b["media_guid"].clone(),
            b["video_guid"].clone(),
            b["audio_guid"].clone(),
            b["ts"].clone(),
            b["duration"].clone()
        ),
        (
            json!("m1"),
            json!("f2"),
            json!("v2"),
            json!("a3"),
            json!(754),
            json!(5400)
        )
    );
    let watched = seen
        .iter()
        .find(|s| path(&s.target).ends_with("item/watched"))
        .unwrap();
    assert_eq!(
        (watched.method.as_str(), body(watched)["item_guid"].clone()),
        ("DELETE", json!("m1"))
    );
    let fav = seen
        .iter()
        .find(|s| path(&s.target).ends_with("item/favorite"))
        .unwrap();
    assert_eq!(fav.method, "PUT");
}

#[tokio::test]
async fn missing_item_is_unavailable_and_address_is_checked() {
    let (base, _) = server(|seen| match path(&seen.target) {
        "/v/api/v1/item/gone" => Some(ok(json!({}))),
        _ => None,
    });
    assert!(matches!(
        signed_in(&base).item("gone").await,
        Err(Error::ItemUnavailable(_))
    ));
    for bad in [
        "ftp://nas",
        "http://u:p@nas:5666",
        "nas:5666",
        "http://nas/?x=1",
    ] {
        assert!(
            matches!(
                FnosClient::new(bad, "me", identity()),
                Err(Error::InvalidAddress(_))
            ),
            "{bad}"
        );
    }
}

#[test]
fn poster_goes_through_sys_img_with_the_token_header() {
    let client = signed_in("http://127.0.0.1:9");
    let req = client
        .image_request(&common::poster_item("m1", Some("/39/09/p.webp")), 240)
        .unwrap();
    assert_eq!(
        req.url,
        "http://127.0.0.1:9/v/api/v1/sys/img/39/09/p.webp?w=240"
    );
    assert!(req.headers.iter().any(|h| h.name == "Authorization"));
}

#[tokio::test]
async fn transcode_asks_play_play_and_quits_on_stop() {
    let (base, log) = server(|seen| match path(&seen.target) {
        "/v/api/v1/stream/list/m1" => Some(ok(json!({
            "files": [{"guid": "f2", "file_name": "b.mkv", "size": 200}],
            "video_streams": [
                {"guid": "v2", "media_guid": "f2", "index": 0, "codec_name": "hevc", "width": 3840, "height": 1608, "duration": 5400, "bps": 20000000}
            ],
            "audio_streams": [
                {"guid": "a2", "media_guid": "f2", "index": 1, "codec_name": "truehd", "channels": 8},
                {"guid": "a3", "media_guid": "f2", "index": 2, "codec_name": "aac", "is_default": 1}
            ]
        }))),
        "/v/api/v1/play/info" => Some(ok(json!({"media_guid": "f2"}))),
        "/v/api/v1/stream" => Some(ok(json!({"qualities": []}))),
        "/v/api/v1/play/play" => Some(ok(
            json!({"play_link": "/v/api/v1/play/preset/abc/index.m3u8"}),
        )),
        "/v/api/v1/play/record" | "/v/api/v1/media/p" => Some(ok(Value::Null)),
        _ => None,
    });
    let client = signed_in(&base);
    let info = client.playback_info("m1", true).await.unwrap();
    let src = &info.sources[0];
    let hls = client.transcode_request(src, None, 754_900).await.unwrap();
    assert_eq!(
        hls.url,
        format!("{base}/v/api/v1/play/preset/abc/index.m3u8")
    );
    assert!(hls
        .headers
        .iter()
        .any(|h| h.name == "Authorization" && h.value == "tok"));
    assert!(hls
        .headers
        .iter()
        .any(|h| h.name == "Cookie" && h.value == "mode=relay; Trim-MC-token=tok"));

    client
        .report(ReportKind::Stopped, src, 760_000, None, false)
        .await
        .unwrap();
    let seen = log.lock().unwrap().clone();
    let play = seen
        .iter()
        .find(|s| path(&s.target) == "/v/api/v1/play/play")
        .unwrap();
    let b = body(play);
    assert_eq!(
        (
            b["media_guid"].clone(),
            b["video_guid"].clone(),
            b["audio_guid"].clone(),
            b["video_encoder"].clone(),
            b["audio_encoder"].clone(),
            b["resolution"].clone(),
            b["startTimestamp"].clone(),
            b["channels"].clone(),
        ),
        (
            json!("f2"),
            json!("v2"),
            json!("a3"),
            json!("h264"),
            json!("aac"),
            json!("1920x804"),
            json!(754),
            json!(2),
        )
    );
    assert!(b["bitrate"].as_i64().unwrap() <= 8_000_000);
    let record = seen
        .iter()
        .find(|s| path(&s.target).ends_with("play/record"))
        .unwrap();
    assert_eq!(
        body(record)["play_link"],
        json!("/v/api/v1/play/preset/abc/index.m3u8")
    );
    let quit = seen
        .iter()
        .find(|s| path(&s.target) == "/v/api/v1/media/p")
        .unwrap();
    let q = body(quit);
    assert_eq!(
        (q["req"].clone(), q["playLink"].clone()),
        (
            json!("media.quit"),
            json!("/v/api/v1/play/preset/abc/index.m3u8")
        )
    );
}

#[tokio::test]
async fn stream_metadata_keeps_fractional_times_and_never_wraps() {
    let (base, _) = server(|seen| match path(&seen.target) {
        "/v/api/v1/stream/list/m1" => Some(ok(json!({
            "files": [{"guid":"a"}, {"guid":"b"}, {"guid":"a","file_name":"alias.mkv"}],
            "video_streams": [
                {"media_guid":"b","duration":1e22,"bps":i64::MAX},
                {"media_guid":"a","duration":1.625,"bps":4000}
            ],
            "audio_streams": [{"media_guid":"b","bps":1},{"media_guid":"a","bps":-1}]
        }))),
        "/v/api/v1/play/info" => Some(ok(json!({"media_guid":"b"}))),
        _ => None,
    });
    let info = signed_in(&base).playback_info("m1", true).await.unwrap();
    let [b, a, alias] = info.sources.as_slice() else {
        panic!("expected two versions and an alias")
    };
    assert_eq!(b.id, "b");
    assert_eq!((b.runtime_ms, b.bitrate), (None, None));
    assert_eq!((a.runtime_ms, a.bitrate), (Some(1625), Some(4000)));
    assert_eq!(alias.streams, a.streams);
}

#[tokio::test]
async fn broken_listings_cannot_replace_the_fnos_catalog() {
    let (base, _) = server(|seen| match path(&seen.target) {
        "/v/api/v1/mediadb/list" => Some(ok(json!([{"guid":"bad"}]))),
        "/v/api/v1/item/list" => Some(ok(json!({"list":[{"guid":"missing-type"}],"total":1}))),
        _ => None,
    });
    let client = signed_in(&base);
    assert!(matches!(
        client.libraries().await,
        Err(Error::InvalidResponse(_))
    ));
    let error = client.library_items("lib").await.unwrap_err().to_string();
    assert!(
        error.contains("page=1") && error.contains("unexpected_media_type"),
        "{error}"
    );
}
