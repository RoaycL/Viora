//! Online subtitles against synthetic loopback servers: 射手网 search,
//! season-pack picking and status texts, OpenSubtitles login + download
//! with a revoked token, and the media server's own subtitle search.
mod common;

use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::{Arc, Mutex};

use common::{identity, query, serve};
use serde_json::json;
use viora_engine::ffi::ServerAccount;
use viora_engine::log::{set_logger, EngineLogger, Level};
use viora_engine::models::ServerKind;
use viora_engine::subtitles::{
    OnlineSubtitle, SubtitleLanguage, SubtitleQuery, SubtitleSearch, SubtitleSourcesConfig,
};

const TOKEN: &str = "assrt-token-xyz";
const PASSWORD: &str = "os-password-123";

struct Collect(Mutex<Vec<String>>);
impl EngineLogger for Collect {
    fn log(&self, _level: Level, message: String) {
        self.0.lock().unwrap().push(message);
    }
}

fn sources(password: &str) -> SubtitleSourcesConfig {
    SubtitleSourcesConfig {
        os_username: if password.is_empty() {
            String::new()
        } else {
            "me".into()
        },
        os_password: password.into(),
        assrt_token: TOKEN.into(),
    }
}

fn episode() -> SubtitleQuery {
    SubtitleQuery {
        title: "名字".into(),
        original_title: Some("Up".into()),
        year: None,
        tmdb_id: Some(5),
        imdb_id: None,
        season: Some(1),
        episode: Some(2),
    }
}

#[tokio::test]
async fn assrt_searches_by_name_and_picks_the_episode_from_a_pack() {
    let logs = Arc::new(Collect(Mutex::new(Vec::new())));
    set_logger(logs.clone());
    let base: Arc<Mutex<String>> = Arc::default();
    let b = base.clone();
    let (url, seen) = serve(Box::new(move |s| {
        let path = s.target.split('?').next().unwrap();
        let file = |n: &str| json!({"f": n, "url": format!("{}/f/{n}", b.lock().unwrap())});
        match path {
            "/sub/search" => (200, json!({"status": 0, "sub": {"subs": [
                {"id": 1, "native_name": "Pack", "lang": {"desc": "简体", "langlist": {"langchs": true}}},
                {"id": 2, "videoname": "Eng", "lang": {"langlist": {"langeng": true}}},
            ]}}).to_string()),
            "/sub/detail" => (200, json!({"status": 0, "sub": {"subs": [{"filelist": [
                file("Up.S01E01.chs.srt"), file("Up.S01E02.cht.srt"), file("Up.S01E02.chs.srt"),
            ]}]}}).to_string()),
            "/f/Up.S01E02.chs.srt" => (200, "1\n00:00:01,000 --> 00:00:02,000\n好\n".into()),
            "/user/quota" => (200, json!({"status": 1}).to_string()),
            _ => (404, "{}".into()),
        }
    }));
    *base.lock().unwrap() = url.clone();
    let search =
        SubtitleSearch::with_bases(sources(""), "1.0".into(), format!("{url}/os"), url.clone())
            .unwrap();
    let found = search.search(episode(), SubtitleLanguage::Chinese).await;
    assert!(found.errors.is_empty(), "{:?}", found.errors);
    assert_eq!(
        found.subtitles.len(),
        1,
        "English-only subtitle filtered out"
    );
    let pick = found.subtitles[0].clone();
    assert_eq!(
        (pick.name.as_str(), pick.language.as_deref()),
        ("Pack", Some("简体"))
    );
    let file = search.download(pick).await.unwrap();
    assert_eq!(file.file_name, "Up.S01E02.chs.srt");
    assert!(String::from_utf8(file.bytes).unwrap().contains('好'));
    // A bad token is explained, not a raw status.
    let err = search.assrt_quota().await.unwrap_err();
    assert!(err.to_string().contains("token 不对"));
    let seen = seen.lock().unwrap();
    // "Up S01E02" is long enough; "Up" alone would be skipped.
    assert_eq!(query(&seen[0].target, "q").as_deref(), Some("Up S01E02"));
    assert!(!logs.0.lock().unwrap().iter().any(|l| l.contains(TOKEN)));
}

#[tokio::test]
async fn opensubtitles_relogs_once_when_the_token_is_revoked() {
    let logs = Arc::new(Collect(Mutex::new(Vec::new())));
    set_logger(logs.clone());
    let logins = Arc::new(AtomicUsize::new(0));
    let downloads = Arc::new(AtomicUsize::new(0));
    let (l, d) = (logins.clone(), downloads.clone());
    let base: Arc<Mutex<String>> = Arc::default();
    let b = base.clone();
    let (url, seen) = serve(Box::new(move |s| {
        let path = s.target.split('?').next().unwrap();
        match path {
            "/os/login" => {
                let n = l.fetch_add(1, Ordering::SeqCst);
                (200, json!({"token": format!("tok{n}")}).to_string())
            }
            "/os/download" => {
                if d.fetch_add(1, Ordering::SeqCst) == 0 {
                    (401, "{}".into())
                } else {
                    (200, json!({"link": format!("{}/file", b.lock().unwrap()), "file_name": "x.srt"}).to_string())
                }
            }
            "/file" => (200, "\u{feff}subtitle".into()),
            _ => (404, "{}".into()),
        }
    }));
    *base.lock().unwrap() = url.clone();
    let search = SubtitleSearch::with_bases(
        sources(PASSWORD),
        "2.0".into(),
        format!("{url}/os"),
        url.clone(),
    )
    .unwrap();
    let sub = OnlineSubtitle {
        provider: "OpenSubtitles".into(),
        id: "77".into(),
        name: "x".into(),
        language: None,
        format: None,
        downloads: None,
        search_language: None,
        season: None,
        episode: None,
    };
    let file = search.download(sub).await.unwrap();
    assert_eq!(file.bytes, b"subtitle");
    assert_eq!(logins.load(Ordering::SeqCst), 2);
    let seen = seen.lock().unwrap();
    let last_download = seen.iter().rfind(|s| s.target == "/os/download").unwrap();
    assert_eq!(last_download.header("authorization"), Some("Bearer tok1"));
    assert_eq!(last_download.header("user-agent"), Some("Viora v2.0"));
    assert!(last_download.body.contains("\"file_id\":77"));
    assert!(!logs
        .0
        .lock()
        .unwrap()
        .iter()
        .any(|l| l.contains(PASSWORD) || l.contains("tok1")));
}

#[tokio::test]
async fn emby_server_subtitle_search_and_download() {
    let (base, seen) = serve(Box::new(|s| {
        match (s.method.as_str(), s.target.split('?').next().unwrap()) {
            ("GET", "/emby/Items/i1/RemoteSearch/Subtitles/chi") => (200, json!([
                {"Id": "a", "Name": "A", "ProviderName": "Open", "DownloadCount": 1},
                {"Id": "b", "Name": "B", "ProviderName": "Open", "DownloadCount": 9, "Format": "srt"},
            ]).to_string()),
            ("POST", "/emby/Items/i1/RemoteSearch/Subtitles/b") => (204, String::new()),
            _ => (404, "{}".into()),
        }
    }));
    let account = ServerAccount::new(ServerKind::Emby, base, "me".into(), identity()).unwrap();
    account.restore("u".into(), "tok".into()).await.unwrap();
    let found = account
        .search_subtitles("i1".into(), "chi".into())
        .await
        .unwrap();
    assert_eq!(
        found.iter().map(|s| s.id.as_str()).collect::<Vec<_>>(),
        vec!["b", "a"]
    );
    account
        .download_subtitle("i1".into(), "b".into())
        .await
        .unwrap();
    assert!(account
        .search_subtitles("i1".into(), "chinese".into())
        .await
        .is_err());
    assert_eq!(seen.lock().unwrap().len(), 2);
}
