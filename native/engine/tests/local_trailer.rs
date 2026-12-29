//! Authenticated, synthetic HTTP fixtures matching Emby UserLibraryService
//! and Jellyfin LibraryController. Discovery must never fetch a video itself.
mod common;

use common::{identity, query, serve};
use serde_json::{json, Value};
use std::sync::Arc;
use std::time::Duration;
use tokio::sync::RwLock;
use viora_engine::ffi::ServerAccount;
use viora_engine::lines::line_address;
use viora_engine::models::ServerKind;
use viora_engine::parental::{set_parental, ParentalConfig};
use viora_engine::store::ServerLine;
use viora_engine::Error;

// Kids mode is global to this test process.
static POLICY: RwLock<()> = RwLock::const_new(());

fn trailer() -> Value {
    json!({
        "Id": "345", "Type": "Trailer", "MediaType": "Video", "IsFolder": false,
        "LocationType": "FileSystem", "Path": "/movies/Film/Film-trailer.mp4",
        "OfficialRating": "G",
        "MediaSources": [{
            "Protocol": "File", "Id": "mediasource_345", "IsRemote": false,
            "Path": "/movies/Film/Film-trailer.mp4", "Container": "mp4",
            "SupportsDirectStream": true, "RequiresOpening": false,
            "MediaStreams": [{"Type":"Video", "Index":0, "Codec":"h264"}]
        }]
    })
}

async fn signed_in(kind: ServerKind, base: &str) -> Arc<ServerAccount> {
    let account = ServerAccount::new(kind, base.into(), "alice".into(), identity()).unwrap();
    account
        .restore("alice_id".into(), "first-token".into())
        .await
        .unwrap();
    account
}

#[tokio::test]
async fn emby_only_gets_local_extras_and_never_starts_a_session() {
    let _policy = POLICY.read().await;
    let (base, log) = serve(Box::new(|_| {
        let mut local = trailer();
        local["MediaSources"][0]["DirectStreamUrl"] = json!("https://outside.invalid/movie");
        (200, json!([{"Type":"Movie","Id":"123"}, local]).to_string())
    }));
    let account = signed_in(ServerKind::Emby, &base).await;
    let request = account.local_trailer("123".into()).await.unwrap().unwrap();
    assert!(request
        .url
        .starts_with(&format!("{base}/emby/Videos/345/stream.mp4?")));
    let url = url::Url::parse(&request.url).unwrap();
    let params: std::collections::HashMap<_, _> = url.query_pairs().collect();
    assert_eq!(params["Static"], "true");
    assert_eq!(params["MediaSourceId"], "mediasource_345");
    assert_eq!(params["api_key"], "first-token");
    assert!(!params.contains_key("PlaySessionId"));
    let seen = log.lock().unwrap();
    assert_eq!(seen.len(), 1);
    assert_eq!(seen[0].method, "GET");
    assert!(seen[0]
        .target
        .starts_with("/emby/Users/alice_id/Items/123/LocalTrailers?"));
    assert_eq!(seen[0].header("X-Emby-Token"), Some("first-token"));
    assert!(query(&seen[0].target, "Fields")
        .unwrap()
        .contains("MediaSources"));
}

#[tokio::test]
async fn jellyfin_requires_play_access_and_distinguishes_formatted_parent_guids() {
    let _policy = POLICY.read().await;
    const PARENT: &str = "acb852337ae44d829532e2fc906a473c";
    let (base, log) = serve(Box::new(|_| {
        let missing_access = trailer();
        let mut parent = trailer();
        parent["Id"] = json!("ACB85233-7AE4-4D82-9532-E2FC906A473C");
        parent["PlayAccess"] = json!("Full");
        let mut extra = trailer();
        extra["Id"] = json!("7a5ab475df6848f28471e2fc906a473c");
        extra["Type"] = json!("Video");
        extra["ExtraType"] = json!("Trailer");
        extra["PlayAccess"] = json!("Full");
        extra["MediaSources"][0]["Id"] = extra["Id"].clone();
        (200, json!([missing_access, parent, extra]).to_string())
    }));
    let account = signed_in(ServerKind::Jellyfin, &format!("{base}/jf")).await;
    let request = account.local_trailer(PARENT.into()).await.unwrap().unwrap();
    assert!(request.url.starts_with(&format!(
        "{base}/jf/Videos/7a5ab475df6848f28471e2fc906a473c/stream.mp4?"
    )));
    assert!(request.url.contains("ApiKey=first-token"));
    let seen = log.lock().unwrap();
    assert_eq!(seen.len(), 1);
    assert_eq!(
        seen[0].target,
        format!("/jf/Items/{PARENT}/LocalTrailers?userId=alice_id")
    );
    assert!(seen[0]
        .header("Authorization")
        .unwrap()
        .contains("first-token"));
}

#[tokio::test]
async fn no_fallback_to_a_movie_link_pointer_or_unproven_source() {
    let _policy = POLICY.read().await;
    let mut rows = Vec::new();
    for (field, value) in [
        ("/Id", json!("00123")),
        ("/Id", json!("..")),
        ("/Type", json!("Movie")),
        ("/Type", json!("Video")),
        ("/MediaType", json!("Audio")),
        ("/LocationType", json!("Remote")),
        ("/LocationType", Value::Null),
        ("/Path", json!("film.strm")),
        ("/MediaSources", Value::Null),
        ("/MediaSources/0/Id", json!("123")),
        ("/MediaSources/0/Id", json!("mediasource_123")),
        ("/MediaSources/0/MediaStreams/0/Type", json!("Audio")),
        ("/MediaSources/0/Id", Value::Null),
        ("/MediaSources/0/Protocol", json!("Http")),
        ("/MediaSources/0/Protocol", Value::Null),
        ("/MediaSources/0/IsRemote", json!(true)),
        ("/MediaSources/0/Path", json!("https://host/trailer.mp4")),
        ("/MediaSources/0/Container", json!("mp4/../../stream")),
        ("/MediaSources/0/SupportsDirectStream", json!(false)),
    ] {
        let mut row = trailer();
        *row.pointer_mut(field).unwrap() = value;
        rows.push(row);
    }
    let mut denied = trailer();
    denied["PlayAccess"] = json!("None");
    rows.push(denied);
    let (base, log) = serve(Box::new(move |_| (200, json!(rows).to_string())));
    let account = signed_in(ServerKind::Emby, &base).await;
    assert!(account.local_trailer("123".into()).await.unwrap().is_none());
    assert_eq!(log.lock().unwrap().len(), 1);
}

#[tokio::test]
async fn empty_results_differ_from_unauthorized_invalid_and_oversized_responses() {
    let _policy = POLICY.read().await;
    let (base, log) = serve(Box::new(|s| {
        if s.target.contains("/Items/1/") {
            (200, "[]".into())
        } else if s.target.contains("/Items/2/") {
            (401, "{}".into())
        } else if s.target.contains("/Items/3/") {
            (200, "{}".into())
        } else {
            (200, format!("[{}]", " ".repeat(512 * 1024)))
        }
    }));
    for kind in [ServerKind::Plex, ServerKind::Fnos] {
        let account = ServerAccount::new(kind, base.clone(), "alice".into(), identity()).unwrap();
        assert!(account.local_trailer("123".into()).await.unwrap().is_none());
    }
    let account = ServerAccount::new(ServerKind::Emby, base, "alice".into(), identity()).unwrap();
    assert!(matches!(
        account.local_trailer("1".into()).await,
        Err(Error::NotSignedIn(_))
    ));
    account
        .restore("user".into(), "token".into())
        .await
        .unwrap();
    for id in [" ", "..", "../Videos/123"] {
        assert!(matches!(
            account.local_trailer(id.into()).await,
            Err(Error::InvalidArgument(_))
        ));
    }
    assert!(log.lock().unwrap().is_empty());
    assert!(account.local_trailer("1".into()).await.unwrap().is_none());
    assert!(matches!(
        account.local_trailer("2".into()).await,
        Err(Error::AuthRejected(_))
    ));
    for id in ["3", "4"] {
        assert!(matches!(
            account.local_trailer(id.into()).await,
            Err(Error::InvalidResponse(_))
        ));
    }
    assert_eq!(log.lock().unwrap().len(), 4);
}

#[tokio::test]
async fn autoplay_checks_the_effective_line_before_any_authenticated_get() {
    let _policy = POLICY.read().await;
    let line = ServerLine {
        id: "a".into(),
        name: "a".into(),
        url: "https://media.invalid:8443".into(),
        proxied: true,
        latency_ms: None,
    };
    let public_proxy = line_address(line.clone(), "http://public.invalid/proxy".into()).unwrap();
    for address in ["http://media.invalid", &public_proxy] {
        let account = signed_in(ServerKind::Emby, address).await;
        assert!(account.local_trailer("123".into()).await.unwrap().is_none());
    }
    let (base, log) = serve(Box::new(|_| (200, json!([trailer()]).to_string())));
    let local_proxy = line_address(line, format!("{base}/proxy")).unwrap();
    let account = signed_in(ServerKind::Emby, &local_proxy).await;
    let request = account.local_trailer("123".into()).await.unwrap().unwrap();
    assert!(request.url.starts_with(&format!(
        "{base}/proxy/https/media.invalid/8443/emby/Videos/"
    )));
    assert_eq!(log.lock().unwrap().len(), 1);
}

#[tokio::test]
async fn kids_mode_checks_both_ratings_and_drops_results_when_policy_changes() {
    let _policy = POLICY.write().await;
    let config = ParentalConfig {
        enabled: true,
        max_age: 7,
        block_unrated: true,
        pin_hash: String::new(),
    };
    set_parental(config.clone());
    let (base, log) = serve(Box::new(move |s| {
        let id = s
            .target
            .split('?')
            .next()
            .unwrap()
            .split('/')
            .nth(5)
            .unwrap();
        if !s.target.contains("LocalTrailers") {
            let rating = if id == "1" { "R" } else { "G" };
            return (
                200,
                json!({"Type":"Movie","Id":id,"OfficialRating":rating}).to_string(),
            );
        }
        let mut row = trailer();
        match id {
            "2" => row["OfficialRating"] = json!("R"),
            "3" => row["OfficialRating"] = Value::Null,
            "5" => set_parental(ParentalConfig {
                enabled: false,
                ..config.clone()
            }),
            _ => {}
        }
        (200, json!([row]).to_string())
    }));
    let account = signed_in(ServerKind::Emby, &base).await;
    for id in ["1", "2", "3", "4", "5"] {
        assert_eq!(
            account.local_trailer(id.into()).await.unwrap().is_some(),
            id == "4",
            "parent {id}"
        );
    }
    assert_eq!(log.lock().unwrap().len(), 9);
}

#[tokio::test]
async fn switching_accounts_cannot_change_the_token_in_a_pending_lookup() {
    let _policy = POLICY.read().await;
    let entered = Arc::new(tokio::sync::Notify::new());
    let signal = entered.clone();
    let (release, wait) = std::sync::mpsc::channel();
    let wait = std::sync::Mutex::new(wait);
    let (base, _) = serve(Box::new(move |s| {
        if s.target.contains("/Users/alice_id/") {
            signal.notify_one();
            wait.lock()
                .unwrap()
                .recv_timeout(Duration::from_secs(2))
                .unwrap();
        }
        (200, json!([trailer()]).to_string())
    }));
    let account = signed_in(ServerKind::Emby, &base).await;
    let pending = account.clone();
    let first = tokio::spawn(async move { pending.local_trailer("123".into()).await });
    tokio::time::timeout(Duration::from_secs(2), entered.notified())
        .await
        .unwrap();
    let restore = account.restore("bob".into(), "second-token".into());
    tokio::pin!(restore);
    assert!(
        tokio::time::timeout(Duration::from_millis(20), &mut restore)
            .await
            .is_err()
    );
    release.send(()).unwrap();
    restore.await.unwrap();
    assert!(first
        .await
        .unwrap()
        .unwrap()
        .unwrap()
        .url
        .contains("api_key=first-token"));
    assert!(account
        .local_trailer("123".into())
        .await
        .unwrap()
        .unwrap()
        .url
        .contains("api_key=second-token"));
}
