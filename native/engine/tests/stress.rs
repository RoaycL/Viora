//! Broken networks, concurrency and hostile input. Every case must end in
//! a named error or a correct result: never a panic, a hang or a silently
//! empty / partial answer.
mod common;

use std::collections::HashMap;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::Arc;

use common::{identity, serve, serve_raw};
use serde_json::json;
use viora_engine::emby::EmbyClient;
use viora_engine::ffi::ServerAccount;
use viora_engine::fnos::{self, FnosClient};
use viora_engine::index::replace_for_test;
use viora_engine::models::{ItemKind, MediaItem, MediaSource, ReportKind, ServerKind};
use viora_engine::store::Store;
use viora_engine::Error;

fn emby(base: &str) -> EmbyClient {
    EmbyClient::new(ServerKind::Jellyfin, base, "me", identity())
        .unwrap()
        .with_session("u", "tok")
}

fn http(status: u16, body: &str) -> Vec<u8> {
    format!(
        "HTTP/1.1 {status} X\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
        body.len()
    )
    .into_bytes()
}

#[tokio::test]
async fn dropped_truncated_and_non_json_responses_are_named_errors() {
    // Connection closed without a response.
    let (base, _) = serve_raw(Box::new(|_| Vec::new()));
    let e = emby(&base).libraries().await.unwrap_err();
    assert!(matches!(e, Error::Transport(_)), "{e}");
    assert!(e.to_string().contains("GET /Users/u/Views"), "{e}");

    // Body cut off before Content-Length.
    let (base, _) = serve_raw(Box::new(|_| {
        b"HTTP/1.1 200 OK\r\nContent-Length: 500\r\nConnection: close\r\n\r\n{\"Items\": [".to_vec()
    }));
    let e = emby(&base).libraries().await.unwrap_err();
    assert!(
        matches!(e, Error::Transport(_) | Error::InvalidResponse(_)),
        "{e}"
    );

    // A captive portal answering 200 with HTML.
    let (base, _) = serve_raw(Box::new(|_| http(200, "<html>login to Wi-Fi</html>")));
    let e = emby(&base).libraries().await.unwrap_err();
    assert!(
        matches!(e, Error::InvalidResponse(ref d) if d.contains("not JSON")),
        "{e}"
    );

    // A redirect is not followed (it could carry our token elsewhere).
    let (base, _) = serve_raw(Box::new(|_| {
        b"HTTP/1.1 302 Found\r\nLocation: http://evil.example/\r\nContent-Length: 0\r\nConnection: close\r\n\r\n".to_vec()
    }));
    assert!(emby(&base).libraries().await.is_err());

    // Nothing listening.
    // Refused at once on Linux; Windows retries the SYN and may time out.
    let e = emby("http://127.0.0.1:9").libraries().await.unwrap_err();
    assert!(matches!(e, Error::Transport(_) | Error::Timeout(_)), "{e}");
}

#[tokio::test]
async fn flaky_pages_never_produce_a_partial_library() {
    let calls = Arc::new(AtomicUsize::new(0));
    let c = calls.clone();
    let (base, _) = serve_raw(Box::new(move |seen| {
        let start: usize = common::query(&seen.target, "StartIndex")
            .unwrap()
            .parse()
            .unwrap();
        // Every third request drops; the rest answer one 100-row page of 250.
        if c.fetch_add(1, Ordering::SeqCst) % 3 == 2 {
            return Vec::new();
        }
        let rows: Vec<_> = (start..(start + 100).min(250))
            .map(|i| json!({"Id": format!("i{i}"), "Name": "x", "Type": "Movie"}))
            .collect();
        http(
            200,
            &json!({"Items": rows, "TotalRecordCount": 250}).to_string(),
        )
    }));
    let client = emby(&base);
    for _ in 0..4 {
        match client.library_items("lib").await {
            Ok(items) => assert_eq!(items.len(), 250),
            Err(e) => assert!(matches!(e, Error::Transport(_)), "{e}"),
        }
    }
}

#[tokio::test]
async fn absurd_totals_and_shapes_are_refused() {
    for body in [
        json!({"Items": [], "TotalRecordCount": -1}),
        json!({"Items": [], "TotalRecordCount": 10_000_000}),
        json!({"Items": [{"Id": "a"}], "TotalRecordCount": 0}),
        json!({"Items": {"Id": "a"}, "TotalRecordCount": 1}),
        json!({"Items": [{"Name": "no id"}], "TotalRecordCount": 1}),
        json!([]),
    ] {
        let text = body.to_string();
        let (base, _) = serve(Box::new(move |_| (200, text.clone())));
        let e = emby(&base).library_items("lib").await.unwrap_err();
        assert!(matches!(e, Error::InvalidResponse(_)), "{body}: {e}");
    }
}

#[tokio::test]
async fn concurrent_expired_fnos_calls_sign_in_once() {
    let logins = Arc::new(AtomicUsize::new(0));
    let l = logins.clone();
    let (base, _) = serve(Box::new(move |seen| {
        let path = seen.target.split('?').next().unwrap();
        let ok = |data: serde_json::Value| (200, json!({"code": 0, "data": data}).to_string());
        match path {
            "/v/api/v1/login" => {
                let n = l.fetch_add(1, Ordering::SeqCst);
                ok(json!({"token": format!("tok{n}")}))
            }
            "/v/api/v1/user/info" => ok(json!({"guid": "g"})),
            _ if seen
                .header("Authorization")
                .is_some_and(|t| t.starts_with("tok")) =>
            {
                ok(json!([]))
            }
            _ => (200, json!({"code": -2, "msg": "Auth Failed"}).to_string()),
        }
    }));
    let client = Arc::new(FnosClient::new(&base, "me", identity()).unwrap());
    let mut client_mut = Arc::try_unwrap(client).ok().unwrap();
    client_mut.login("pw").await.unwrap();
    client_mut.set_session("g", "expired");
    let client = Arc::new(client_mut);
    let tasks: Vec<_> = (0..8)
        .map(|_| {
            let c = client.clone();
            tokio::spawn(async move { c.libraries().await })
        })
        .collect();
    for t in tasks {
        t.await.unwrap().unwrap();
    }
    // One for login(), one shared re-login for all eight expired calls.
    assert_eq!(logins.load(Ordering::SeqCst), 2);
}

#[tokio::test]
async fn store_survives_parallel_writers_and_readers() {
    let store = Store::in_memory().unwrap();
    store
        .bind_index_accounts(HashMap::from([("s".into(), "a".into())]))
        .unwrap();
    let mut handles = Vec::new();
    for t in 0..8 {
        let store = store.clone();
        handles.push(std::thread::spawn(move || {
            for i in 0..200 {
                store
                    .record_played(format!("acc{t}"), format!("i{i}"), i)
                    .unwrap();
                if i % 50 == 0 {
                    let items: Vec<MediaItem> = (0..100)
                        .map(|n| item(&format!("{t}-{n}"), "时光代理人"))
                        .collect();
                    replace_for_test(&store, "s", "a", &items);
                }
                store.search_index("sgdlr".into(), 10).unwrap();
            }
        }));
    }
    for h in handles {
        h.join().unwrap();
    }
    assert_eq!(store.index_count("s".into()).unwrap(), 100);
}

#[tokio::test]
async fn rebinding_during_a_sync_discards_its_result() {
    let old = viora_engine::store::account_scope(
        "srv".into(),
        ServerKind::Jellyfin,
        "me".into(),
        Some("u".into()),
    );
    let store = Store::in_memory().unwrap();
    store
        .bind_index_accounts(HashMap::from([("srv".into(), old.clone())]))
        .unwrap();
    let rebind = store.clone();
    let (base, _) = serve(Box::new(move |seen| {
        if seen.target.contains("/Views") {
            // The user switches account while the sync is reading.
            rebind
                .bind_index_accounts(HashMap::from([("srv".into(), "new".into())]))
                .unwrap();
            return (
                200,
                json!({"Items": [{"Id": "m", "Name": "电影", "CollectionType": "movies"}]})
                    .to_string(),
            );
        }
        (
            200,
            json!({"Items": [{"Id": "x", "Name": "X", "Type": "Movie"}], "TotalRecordCount": 1})
                .to_string(),
        )
    }));
    let account = ServerAccount::new(ServerKind::Jellyfin, base, "me".into(), identity()).unwrap();
    account.restore("u".into(), "tok".into()).await.unwrap();
    let r = viora_engine::index::sync_index(store.clone(), account, "srv".into(), old, false)
        .await
        .unwrap();
    assert!(!r.written);
    assert_eq!(store.index_count("srv".into()).unwrap(), 0);
}

fn item(id: &str, name: &str) -> MediaItem {
    MediaItem {
        id: id.into(),
        name: name.into(),
        original_title: None,
        kind: ItemKind::Movie,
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

#[test]
fn hostile_titles_and_queries() {
    let store = Store::in_memory().unwrap();
    store
        .bind_index_accounts(HashMap::from([("s".into(), "a".into())]))
        .unwrap();
    let long = "長".repeat(20_000);
    let items = vec![
        item("1", "100%_真实'; DROP TABLE index_items;--"),
        item("2", &long),
        item("3", "🎬🍿"),
        item("4", "עברית Arabic عربى"),
        item("5", ""),
        item("6", "\u{0}\u{202e}evil"),
    ];
    assert!(replace_for_test(&store, "s", "a", &items));
    // LIKE wildcards in the query are not wildcards.
    assert!(store.search_index("%".into(), 50).unwrap().is_empty());
    assert!(store.search_index("_".into(), 50).unwrap().is_empty());
    assert_eq!(store.search_index("100".into(), 50).unwrap().len(), 1);
    assert_eq!(store.search_index("真实drop".into(), 50).unwrap().len(), 1);
    assert_eq!(store.search_index("長長長".into(), 50).unwrap().len(), 1);
    // This normalized string is longer than SQLite's LIKE pattern limit (bytes).
    assert_eq!(store.search_index(long, 50).unwrap().len(), 1);
    assert!(store.search_index("🎬".into(), 50).unwrap().is_empty());
    assert_eq!(store.search_index("evil".into(), 50).unwrap().len(), 1);
    assert_eq!(store.index_count("s".into()).unwrap(), 6);
}

#[tokio::test]
async fn reports_refuse_impossible_positions() {
    let (base, log) = serve(Box::new(|_| (204, String::new())));
    let account = ServerAccount::new(ServerKind::Emby, base, "me".into(), identity()).unwrap();
    account.restore("u".into(), "tok".into()).await.unwrap();
    let source = MediaSource {
        id: "f".into(),
        item_id: "i".into(),
        container: "mkv".into(),
        name: None,
        size: None,
        bitrate: None,
        runtime_ms: None,
        is_remote: false,
        stream_key: None,
        streams: vec![],
    };
    for bad in [i64::MAX / 10_000 + 1, i64::MAX, -1] {
        let err = account
            .transcode_request(source.clone(), None, None, bad)
            .await
            .unwrap_err();
        assert!(matches!(err, Error::InvalidArgument(ref why) if why.contains("start_ms")));
    }
    let mut missing = source.clone();
    missing.item_id.clear();
    assert!(matches!(
        account.stream_request(missing, None).await,
        Err(Error::InvalidArgument(_))
    ));
    for bad in [-1, i64::MIN] {
        let e = account
            .report(ReportKind::Progress, source.clone(), bad, None, false)
            .await
            .unwrap_err();
        assert!(matches!(e, Error::InvalidArgument(_)), "{e}");
    }
    // Large enough to overflow ticks (ms × 10 000): an error, not a wrapped number.
    let e = account
        .report(ReportKind::Stopped, source, i64::MAX, None, false)
        .await
        .unwrap_err();
    assert!(matches!(e, Error::InvalidArgument(_)), "{e}");
    assert!(
        log.lock().unwrap().is_empty(),
        "nothing sent for impossible positions"
    );
}

#[test]
fn fnos_signature_handles_unicode_queries() {
    let q = [("q", "星际 穿越&x=1".to_owned())];
    let a = fnos::authx("/v/api/v1/search/list", None, &q, 123456, 1);
    let b = fnos::authx("/v/api/v1/search/list", None, &q, 123456, 1);
    assert_eq!(a, b);
    assert!(a.starts_with("nonce=123456&timestamp=1&sign="));
}

#[test]
fn legacy_import_rejects_garbage_without_partial_writes() {
    let store = Store::in_memory().unwrap();
    for junk in [
        "",
        "{",
        "<map><string name=\"flutter.viora.config.v1\">",
        "[1,2,3]",
        "\u{feff}",
    ] {
        let r = store.import_flutter_prefs(junk.into(), Default::default());
        assert!(r.is_err() || r.unwrap().servers_added == 0, "{junk:?}");
    }
    assert!(store.servers().unwrap().is_empty());
}

#[test]
fn invalid_addresses_and_playback_debug_never_echo_credentials() {
    use viora_engine::models::{Header, PlaybackRequest};
    let url = "https://name:private-pass@nas/secret?key=private-token";
    let err = viora_engine::net::base_url(url).unwrap_err();
    let req = PlaybackRequest {
        url: url.into(),
        headers: vec![Header {
            name: "Authorization".into(),
            value: "private-header".into(),
        }],
    };
    assert!(!format!("{err:?} {err} {req:?}").contains("private-"));
}
