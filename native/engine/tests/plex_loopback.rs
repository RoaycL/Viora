//! Plex client against a synthetic loopback server and fake plex.tv.
mod common;

use common::{identity, query, serve};
use serde_json::{json, Value};
use viora_engine::ffi::ServerAccount;
use viora_engine::index::sync_index;
use viora_engine::models::{ItemKind, ReportKind, ServerKind, StreamKind, VideoRange};
use viora_engine::plex::{self, PlexClient};
use viora_engine::store::Store;
use viora_engine::Error;

fn path(target: &str) -> &str {
    target.split('?').next().unwrap()
}

fn container(v: Value) -> (u16, String) {
    (200, json!({ "MediaContainer": v }).to_string())
}

fn movie(id: i64) -> Value {
    json!({
        "ratingKey": id.to_string(), "type": "movie", "title": format!("M{id}"), "originallyAvailableAt": "2023-01-02",
        "Image": [{"type": "coverPoster", "url": "/p"}, {"type": "clearLogo", "url": "/l"}],
        "duration": 5_400_000, "viewOffset": 0, "viewCount": 1, "thumb": format!("/library/metadata/{id}/thumb/1"),
        "Guid": [{"id": "tmdb://550"}, {"id": "imdb://tt0137523"}], "Genre": [{"tag": "Drama"}]
    })
}

fn signed_in(base: &str) -> PlexClient {
    PlexClient::new(base, "", identity())
        .unwrap()
        .with_session("u", "srv-token")
}

#[tokio::test]
async fn token_login_uses_the_shared_server_access_token() {
    let (tv, tv_log) = serve(Box::new(|seen| match path(&seen.target) {
        "/api/v2/resources" => (
            200,
            json!([
                {"clientIdentifier": "other", "accessToken": "nope"},
                {"clientIdentifier": "machine-1", "accessToken": "shared-token"}
            ])
            .to_string(),
        ),
        _ => (404, "{}".into()),
    }));
    let (base, log) = serve(Box::new(|seen| match path(&seen.target) {
        "/identity" => container(json!({"machineIdentifier": "machine-1", "version": "1.40"})),
        "/library/sections" if seen.header("X-Plex-Token") == Some("shared-token") => {
            container(json!({"Directory": []}))
        }
        _ => (401, "{}".into()),
    }));
    let mut client = PlexClient::new(&base, "", identity())
        .unwrap()
        .with_plex_tv(&tv)
        .unwrap();
    let session = client.login("  account-token ").await.unwrap().clone();
    assert_eq!(session.token, "shared-token");
    assert!(session.user_id.starts_with("token-") && session.user_id.len() == 18);
    let tv_seen = tv_log.lock().unwrap()[0].clone();
    assert_eq!(tv_seen.header("X-Plex-Token"), Some("account-token"));
    assert_eq!(
        tv_seen.header("X-Plex-Client-Identifier"),
        Some("install-plex")
    );
    assert!(log
        .lock()
        .unwrap()
        .iter()
        .all(|s| s.header("X-Plex-Token") != Some("account-token")));
}

#[tokio::test]
async fn password_login_rejected_by_plex_tv_is_auth_rejected() {
    let (tv, tv_log) = serve(Box::new(|_| {
        (422, json!({"error": "Invalid email"}).to_string())
    }));
    let (base, _) = serve(Box::new(|_| container(json!({"machineIdentifier": "m"}))));
    let mut client = PlexClient::new(&base, "alice", identity())
        .unwrap()
        .with_plex_tv(&tv)
        .unwrap();
    assert!(matches!(
        client.login("pw").await.unwrap_err(),
        Error::AuthRejected(_)
    ));
    let seen = tv_log.lock().unwrap()[0].clone();
    assert_eq!(path(&seen.target), "/users/sign_in.json");
    assert!(seen.body.contains("user%5Blogin%5D=alice"));
    assert!(client.session().is_none());
}

#[tokio::test]
async fn token_without_server_access_fails_and_keeps_no_session() {
    let (tv, _) = serve(Box::new(|_| (200, "[]".into())));
    let (base, _) = serve(Box::new(|seen| match path(&seen.target) {
        "/identity" => container(json!({"machineIdentifier": "m"})),
        _ => (401, "{}".into()),
    }));
    let mut client = PlexClient::new(&base, "", identity())
        .unwrap()
        .with_plex_tv(&tv)
        .unwrap();
    assert!(matches!(
        client.login("tok").await.unwrap_err(),
        Error::AuthRejected(_)
    ));
    assert!(client.session().is_none());
}

#[tokio::test]
async fn pin_flow_returns_code_then_token() {
    let (tv, _) = serve(Box::new(|seen| {
        match (seen.method.as_str(), path(&seen.target)) {
            ("POST", "/api/v2/pins") => (201, json!({"id": 77, "code": "AB12"}).to_string()),
            ("GET", "/api/v2/pins/77") => (200, json!({"authToken": "acct"}).to_string()),
            ("GET", "/api/v2/pins/78") => (200, json!({"authToken": null}).to_string()),
            _ => (404, "{}".into()),
        }
    }));
    let pin = plex::create_pin(&identity(), Some(&tv)).await.unwrap();
    assert_eq!((pin.id, pin.code.as_str()), (77, "AB12"));
    assert_eq!(
        plex::check_pin(&identity(), 77, Some(&tv))
            .await
            .unwrap()
            .as_deref(),
        Some("acct")
    );
    assert_eq!(
        plex::check_pin(&identity(), 78, Some(&tv)).await.unwrap(),
        None
    );
    assert!(matches!(
        plex::check_pin(&identity(), 79, Some(&tv))
            .await
            .unwrap_err(),
        Error::ItemUnavailable(_)
    ));
}

#[tokio::test]
async fn sections_and_complete_paging() {
    let (base, log) = serve(Box::new(|seen| match path(&seen.target) {
        "/library/sections" => container(json!({"Directory": [
            {"key": 1, "title": "电影", "type": "movie"},
            {"key": "2", "title": "剧集", "type": "show", "composite": "/c/2"},
            {"key": "3", "title": "音乐", "type": "artist"}
        ]})),
        "/library/sections/1/all" => {
            let start: i64 = query(&seen.target, "X-Plex-Container-Start")
                .unwrap()
                .parse()
                .unwrap();
            let rows: Vec<Value> = (start..(start + 100).min(130)).map(movie).collect();
            container(json!({"totalSize": 130, "Metadata": rows}))
        }
        _ => (404, "{}".into()),
    }));
    let client = signed_in(&base);
    let libs = client.libraries().await.unwrap();
    assert_eq!(
        libs.iter().map(|l| l.id.as_str()).collect::<Vec<_>>(),
        ["1", "2"]
    );
    assert_eq!(libs[1].collection_type.as_deref(), Some("tvshows"));
    let items = client.library_items("1").await.unwrap();
    assert_eq!(items.len(), 130);
    assert_eq!(items[0].tmdb_id.as_deref(), Some("550"));
    assert_eq!(items[0].imdb_id.as_deref(), Some("tt0137523"));
    assert_eq!(items[0].genres, ["Drama"]);
    assert!(items[0].user_data.as_ref().unwrap().played);
    assert!(matches!(
        client.library_items("9").await.unwrap_err(),
        Error::ItemUnavailable(_)
    ));
    let log = log.lock().unwrap();
    let pages: Vec<String> = log
        .iter()
        .filter(|s| path(&s.target) == "/library/sections/1/all")
        .map(|s| query(&s.target, "X-Plex-Container-Start").unwrap())
        .collect();
    assert_eq!(pages, ["0", "100"]);
    assert!(log
        .iter()
        .all(|s| s.header("X-Plex-Token") == Some("srv-token")));
}

#[tokio::test]
async fn full_sync_lists_sections_once_and_uses_their_types_on_every_page() {
    let (base, log) = serve(Box::new(|seen| {
        if seen.header("X-Plex-Token") != Some("srv-token") {
            return (401, "{}".into());
        }
        match path(&seen.target) {
            "/library/sections" => container(json!({"Directory": [
                {"key": "7", "type": "movie"}, {"key": "8", "type": "show"}
            ]})),
            "/library/sections/7/all" if query(&seen.target, "type").as_deref() == Some("1") => {
                let start = query(&seen.target, "X-Plex-Container-Start").unwrap();
                container(json!({"totalSize": 2, "Metadata": [movie(start.parse().unwrap())]}))
            }
            "/library/sections/8/all" if query(&seen.target, "type").as_deref() == Some("2") => {
                container(json!({"totalSize": 1, "Metadata": [
                    {"ratingKey": "series", "type": "show", "title": "S"}
                ]}))
            }
            _ => (404, "{}".into()),
        }
    }));
    let account = ServerAccount::new(ServerKind::Plex, base, "".into(), identity()).unwrap();
    account
        .restore("u".into(), "srv-token".into())
        .await
        .unwrap();
    let scope = viora_engine::store::account_scope(
        "s".into(),
        ServerKind::Plex,
        "".into(),
        Some("u".into()),
    );
    let store = Store::in_memory().unwrap();
    store
        .bind_index_accounts([("s".into(), scope.clone())].into())
        .unwrap();
    let sync = sync_index(store.clone(), account, "s".into(), scope, true)
        .await
        .unwrap();
    assert!(sync.full && sync.written);
    let counts = store.index_counts("s".into()).unwrap();
    assert_eq!((counts.movies, counts.series), (2, 1));
    assert_eq!(
        log.lock().unwrap().len(),
        4,
        "one directory and three pages"
    );
}

#[tokio::test]
async fn missing_total_is_not_an_empty_section() {
    let (base, _) = serve(Box::new(|seen| match path(&seen.target) {
        "/library/sections" => container(json!({"Directory": [{"key": "1", "type": "movie"}]})),
        _ => container(json!({"Metadata": []})),
    }));
    assert!(matches!(
        signed_in(&base).library_items("1").await.unwrap_err(),
        Error::InvalidResponse(_)
    ));
}

#[tokio::test]
async fn resume_keeps_partly_watched_and_falls_back_to_on_deck() {
    let (base, log) = serve(Box::new(|seen| match path(&seen.target) {
        "/hubs/continueWatching/items" => (404, "{}".into()),
        "/library/onDeck" => {
            let mut started = movie(1);
            started["viewOffset"] = json!(60_000);
            container(json!({"Metadata": [started, movie(2)]}))
        }
        _ => (500, "{}".into()),
    }));
    let items = signed_in(&base).resume(10).await.unwrap();
    assert_eq!(
        items.iter().map(|i| i.id.as_str()).collect::<Vec<_>>(),
        ["1"]
    );
    assert_eq!(items[0].user_data.as_ref().unwrap().position_ms, 60_000);
    assert_eq!(log.lock().unwrap().len(), 2);
}

#[tokio::test]
async fn latest_shows_episodes_as_their_series_once() {
    let (base, _) = serve(Box::new(|_| {
        let ep = |id: &str| json!({"ratingKey": id, "type": "episode", "title": "E", "grandparentRatingKey": "show", "grandparentTitle": "剧", "grandparentThumb": "/t"});
        container(
            json!({"Metadata": [ep("e1"), ep("e2"), movie(5), {"ratingKey": "x", "type": "track"}]}),
        )
    }));
    let items = signed_in(&base).latest(None, 10).await.unwrap();
    let got: Vec<(&str, ItemKind)> = items.iter().map(|i| (i.id.as_str(), i.kind)).collect();
    assert_eq!(got, [("show", ItemKind::Series), ("5", ItemKind::Movie)]);
    assert_eq!(items[0].name, "剧");
}

#[tokio::test]
async fn episodes_and_next_up() {
    let (base, _) = serve(Box::new(|seen| match path(&seen.target) {
        "/library/metadata/show/allLeaves" => container(json!({"Metadata": [
            {"ratingKey": "sp", "type": "episode", "parentIndex": 0, "index": 1, "viewCount": 0},
            {"ratingKey": "a", "type": "episode", "parentIndex": 1, "index": 1, "viewCount": 1, "parentRatingKey": "s1"},
            {"ratingKey": "b", "type": "episode", "parentIndex": 1, "index": 2, "viewCount": 0},
            {"ratingKey": "c", "type": "episode", "parentIndex": 1, "index": 3, "viewCount": 0}
        ]})),
        "/library/metadata/show/children" => container(json!({"Metadata": [
            {"ratingKey": "s1", "type": "season", "index": 1, "leafCount": 3, "viewedLeafCount": 3}
        ]})),
        _ => (404, "{}".into()),
    }));
    let client = signed_in(&base);
    let eps = client.episodes("show", None).await.unwrap();
    assert_eq!(
        (eps[1].season_number, eps[1].episode_number),
        (Some(1), Some(1))
    );
    assert_eq!(eps[1].season_id.as_deref(), Some("s1"));
    assert_eq!(client.next_up("show").await.unwrap().unwrap().id, "b");
    let seasons = client.seasons("show").await.unwrap();
    assert!(seasons[0].user_data.as_ref().unwrap().played);
}

fn playable() -> Value {
    json!({"Metadata": [{
        "ratingKey": "42", "type": "movie", "title": "M",
        "Media": [{
            "bitrate": 25_000, "duration": 6_000_000, "container": "mkv",
            "Part": [{
                "id": 900, "key": "/library/parts/900/1700000000/file.mkv", "file": "/data/M (2023).mkv",
                "size": 18_000_000_000_i64,
                "Stream": [
                    {"streamType": 1, "codec": "hevc", "width": 3840, "height": 2160, "DOVIPresent": true, "index": 0},
                    {"streamType": 2, "codec": "dca", "channels": 6, "languageCode": "eng", "selected": true, "index": 1},
                    {"streamType": 3, "codec": "srt", "key": "/library/streams/77", "languageCode": "chi"},
                    {"streamType": 3, "codec": "pgs", "index": 3},
                    {"streamType": 4}
                ]
            }]
        }, {"Part": []}]
    }]})
}

#[tokio::test]
async fn versions_of_reads_metadata_once_and_skips_missing_keys() {
    let (base, log) = serve(Box::new(|_| container(playable())));
    let account = ServerAccount::new(ServerKind::Plex, base, "".into(), identity()).unwrap();
    account
        .restore("u".into(), "srv-token".into())
        .await
        .unwrap();
    let sources = account
        .versions_of(vec!["7".into(), "42".into()])
        .await
        .unwrap();
    assert_eq!(sources.len(), 1);
    assert_eq!(sources[0].item_id, "42");
    assert_eq!(sources[0].id, "900");
    assert_eq!(sources[0].streams[0].range, VideoRange::DolbyVision);
    let log = log.lock().unwrap();
    assert_eq!(log.len(), 1);
    assert_eq!(log[0].method, "GET");
    assert_eq!(path(&log[0].target), "/library/metadata/7,42");
}

#[tokio::test]
async fn playback_versions_streams_and_urls() {
    let (base, _) = serve(Box::new(|seen| match path(&seen.target) {
        "/library/metadata/42" => container(playable()),
        _ => (404, "{}".into()),
    }));
    let client = signed_in(&base);
    let info = client.playback_info("42", true).await.unwrap();
    assert_eq!(info.sources.len(), 1, "a version without parts is skipped");
    assert!(info
        .play_session_id
        .as_deref()
        .is_some_and(|s| s.len() == 16));
    let src = &info.sources[0];
    assert_eq!(
        (src.id.as_str(), src.bitrate, src.runtime_ms),
        ("900", Some(25_000_000), Some(6_000_000))
    );
    assert_eq!(src.name.as_deref(), Some("M (2023).mkv"));
    assert_eq!(src.streams.len(), 4);
    assert_eq!(src.streams[0].range, VideoRange::DolbyVision);
    assert_eq!(src.streams[1].codec.as_deref(), Some("dts"));
    assert!(src.streams[1].is_default);
    assert_eq!(
        (src.streams[2].kind, src.streams[2].is_external),
        (StreamKind::Subtitle, true)
    );

    let url = client.stream_request(src, None).unwrap().url;
    assert!(
        url.ends_with("/library/parts/900/1700000000/file.mkv?X-Plex-Token=srv-token"),
        "{url}"
    );
    let sub = client.subtitle_request(src, &src.streams[2]).unwrap().url;
    assert!(
        sub.ends_with("/library/streams/77?X-Plex-Token=srv-token"),
        "{sub}"
    );
    assert!(client.subtitle_request(src, &src.streams[3]).is_none());
}

#[tokio::test]
async fn transcode_names_the_version_by_its_media_position() {
    // An empty Media first: the playable part is Plex's mediaIndex 1, not 0.
    let mut body = playable();
    body["Metadata"][0]["Media"]
        .as_array_mut()
        .unwrap()
        .reverse();
    let (base, _) = serve(Box::new(move |seen| match path(&seen.target) {
        "/library/metadata/42" => container(body.clone()),
        _ => (404, "{}".into()),
    }));
    let client = signed_in(&base);
    let info = client.playback_info("42", true).await.unwrap();
    let request = client
        .transcode_request(&info.sources[0], Some("sess1"), Some(8_000_000), 95_500)
        .await
        .unwrap();
    let url = url::Url::parse(&request.url).unwrap();
    assert_eq!(url.path(), "/video/:/transcode/universal/start.m3u8");
    let q = |k: &str| {
        url.query_pairs()
            .find(|(a, _)| a == k)
            .map(|(_, v)| v.into_owned())
    };
    assert_eq!(q("path").as_deref(), Some("/library/metadata/42"));
    assert_eq!(q("mediaIndex").as_deref(), Some("1"));
    assert_eq!(q("protocol").as_deref(), Some("hls"));
    assert_eq!(q("offset").as_deref(), Some("95"));
    assert_eq!(q("maxVideoBitrate").as_deref(), Some("8000"));
    assert_eq!(q("session").as_deref(), Some("sess1"));
    assert_eq!(q("X-Plex-Token").as_deref(), Some("srv-token"));
    assert!(q("X-Plex-Client-Identifier").is_some());
    assert!(q("X-Plex-Client-Profile-Extra")
        .unwrap()
        .contains("videoCodec=h264&audioCodec=aac"));

    let mut gone = info.sources[0].clone();
    gone.id = "901".into();
    assert!(matches!(
        client.transcode_request(&gone, None, None, 0).await,
        Err(viora_engine::Error::ItemUnavailable(_))
    ));
}

#[tokio::test]
async fn timeline_reports_and_scrobble() {
    let (base, log) = serve(Box::new(|seen| match path(&seen.target) {
        "/library/metadata/42" => container(playable()),
        "/:/timeline" | "/:/scrobble" => (200, String::new()),
        _ => (404, "{}".into()),
    }));
    let client = signed_in(&base);
    let src = client
        .playback_info("42", true)
        .await
        .unwrap()
        .sources
        .remove(0);
    client
        .report(ReportKind::Progress, &src, 1_234, Some("sess"), true)
        .await
        .unwrap();
    client
        .report(ReportKind::Stopped, &src, 5_000, Some("sess"), false)
        .await
        .unwrap();
    client.set_played("42", true).await.unwrap();
    let log = log.lock().unwrap();
    let tl: Vec<_> = log
        .iter()
        .filter(|s| path(&s.target) == "/:/timeline")
        .collect();
    assert_eq!(query(&tl[0].target, "state").as_deref(), Some("paused"));
    assert_eq!(query(&tl[0].target, "time").as_deref(), Some("1234"));
    assert_eq!(query(&tl[0].target, "duration").as_deref(), Some("6000000"));
    assert_eq!(
        query(&tl[0].target, "key").as_deref(),
        Some("/library/metadata/42")
    );
    assert_eq!(query(&tl[1].target, "state").as_deref(), Some("stopped"));
    let scrobble = log
        .iter()
        .find(|s| path(&s.target) == "/:/scrobble")
        .unwrap();
    assert_eq!(query(&scrobble.target, "key").as_deref(), Some("42"));
}

#[test]
fn poster_goes_through_the_photo_transcoder() {
    let client = signed_in("http://127.0.0.1:9");
    let req = client
        .image_request(
            &common::poster_item("42", Some("/library/metadata/42/thumb/1")),
            200,
        )
        .unwrap();
    assert!(
        req.url.contains("/photo/:/transcode?width=200&height=300"),
        "{}",
        req.url
    );
    assert!(req
        .url
        .contains("url=%2Flibrary%2Fmetadata%2F42%2Fthumb%2F1"));
}

#[tokio::test]
async fn partial_plex_feeds_are_errors_not_empty_snapshots() {
    for bad in [
        json!({"size":1}),
        json!({"Metadata":{}}),
        json!({"Metadata":[movie(1), null]}),
        json!({"Metadata":[movie(1), {"type":"movie"}]}),
        json!({"size":2,"Metadata":[movie(1)]}),
        json!({"size":0,"totalSize":1}),
    ] {
        let (base, _) = serve(Box::new(move |_| container(bad.clone())));
        assert!(matches!(
            signed_in(&base).resume(1).await,
            Err(Error::InvalidResponse(_))
        ));
    }
    let (base, _) = serve(Box::new(|_| container(json!({"size":0}))));
    assert!(signed_in(&base).resume(1).await.unwrap().is_empty());
}

#[tokio::test]
async fn plex_page_offsets_and_library_kinds_cannot_be_silently_ignored() {
    for (dirs, page) in [
        (
            json!([{"key":"1","type":"movie"},null]),
            json!({"Metadata":[],"totalSize":0}),
        ),
        (
            json!([{"key":"1","type":"movie"}]),
            json!({"Metadata":[movie(1)],"totalSize":1,"offset":5}),
        ),
        (
            json!([{"key":"1","type":"movie"}]),
            json!({"Metadata":[{"ratingKey":"42"}],"totalSize":1}),
        ),
    ] {
        let (base, _) = serve(Box::new(move |s| match path(&s.target) {
            "/library/sections" => container(json!({"Directory":dirs})),
            _ => container(page.clone()),
        }));
        assert!(matches!(
            signed_in(&base).library_items("1").await,
            Err(Error::InvalidResponse(_))
        ));
    }
}
