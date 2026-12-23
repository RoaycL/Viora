//! Emby / Jellyfin client against a synthetic loopback server. No real
//! server, account or network.
use std::io::{BufRead, BufReader, Read, Write};
use std::net::TcpListener;
use std::sync::{Arc, Mutex};
use std::thread;

use serde_json::{json, Value};
use viora_engine::emby::EmbyClient;
use viora_engine::models::{ItemKind, ServerKind};
use viora_engine::{ClientIdentity, Error};

#[derive(Clone, Debug)]
struct Seen {
    method: String,
    target: String,
    headers: Vec<(String, String)>,
    body: String,
}

impl Seen {
    fn header(&self, name: &str) -> Option<&str> {
        self.headers
            .iter()
            .find(|(k, _)| k.eq_ignore_ascii_case(name))
            .map(|(_, v)| v.as_str())
    }
}

type Handler = dyn Fn(&Seen) -> (u16, String) + Send + Sync;

/// Serves each connection once and closes it. Returns base URL and the log.
fn serve(handler: Box<Handler>) -> (String, Arc<Mutex<Vec<Seen>>>) {
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    let base = format!("http://{}", listener.local_addr().unwrap());
    let log = Arc::new(Mutex::new(Vec::new()));
    let seen_log = log.clone();
    thread::spawn(move || {
        for stream in listener.incoming() {
            let Ok(mut stream) = stream else { return };
            let mut reader = BufReader::new(stream.try_clone().unwrap());
            let mut line = String::new();
            if reader.read_line(&mut line).is_err() || line.is_empty() {
                continue;
            }
            let mut parts = line.split_whitespace();
            let method = parts.next().unwrap_or_default().to_owned();
            let target = parts.next().unwrap_or_default().to_owned();
            let mut headers = Vec::new();
            let mut length = 0;
            loop {
                let mut h = String::new();
                reader.read_line(&mut h).unwrap();
                let h = h.trim_end();
                if h.is_empty() {
                    break;
                }
                if let Some((k, v)) = h.split_once(':') {
                    if k.eq_ignore_ascii_case("content-length") {
                        length = v.trim().parse().unwrap_or(0);
                    }
                    headers.push((k.to_owned(), v.trim().to_owned()));
                }
            }
            let mut body = vec![0; length];
            reader.read_exact(&mut body).unwrap();
            let seen = Seen {
                method,
                target,
                headers,
                body: String::from_utf8_lossy(&body).into_owned(),
            };
            let (status, payload) = handler(&seen);
            seen_log.lock().unwrap().push(seen);
            let response = format!(
                "HTTP/1.1 {status} X\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{payload}",
                payload.len()
            );
            let _ = stream.write_all(response.as_bytes());
        }
    });
    (base, log)
}

fn identity() -> ClientIdentity {
    ClientIdentity::new("install", "Test TV", "0.18.0")
}

fn query(target: &str, key: &str) -> Option<String> {
    let url = url::Url::parse(&format!("http://x{target}")).unwrap();
    url.query_pairs()
        .find(|(k, _)| k == key)
        .map(|(_, v)| v.into_owned())
}

fn item(id: &str) -> Value {
    json!({
        "Id": id, "Name": format!("Title {id}"), "Type": "Movie", "ProductionYear": 2024,
        "ProviderIds": {"Tmdb": "42", "imdb": "tt1"}, "RunTimeTicks": 72_000_000_000_i64,
        "ImageTags": {"Primary": "p"}, "BackdropImageTags": ["b"],
        "UserData": {"PlaybackPositionTicks": 12_340_000, "Played": false, "IsFavorite": true}
    })
}

#[tokio::test]
async fn public_info_identifies_jellyfin_without_credentials() {
    let (base, log) = serve(Box::new(|_| {
        (200, json!({"Id": "srv", "ServerName": "Home", "Version": "10.10.3", "ProductName": "Jellyfin Server"}).to_string())
    }));
    let client = EmbyClient::new(ServerKind::Jellyfin, &base, "alice", identity())
        .unwrap()
        .with_session("u", "old-token");
    let info = client.public_info().await.unwrap();
    assert_eq!(
        (info.server_id.as_str(), info.kind),
        ("srv", ServerKind::Jellyfin)
    );
    let seen = log.lock().unwrap()[0].clone();
    assert_eq!(seen.target, "/System/Info/Public");
    assert!(!seen.header("Authorization").unwrap().contains("old-token"));
}

#[tokio::test]
async fn emby_login_uses_prefix_header_and_retries_trimmed_password() {
    let (base, log) = serve(Box::new(|seen| {
        let body: Value = serde_json::from_str(&seen.body).unwrap_or_default();
        if body["Pw"] == "pw" {
            (
                200,
                json!({"AccessToken": "tok", "User": {"Id": "user1"}}).to_string(),
            )
        } else {
            (401, "{}".into())
        }
    }));
    let mut client = EmbyClient::new(ServerKind::Emby, &base, "alice", identity()).unwrap();
    let session = client.login(" pw ").await.unwrap().clone();
    assert_eq!(
        (session.user_id.as_str(), session.token.as_str()),
        ("user1", "tok")
    );
    let log = log.lock().unwrap();
    assert_eq!(log.len(), 2);
    assert_eq!(log[0].target, "/emby/Users/AuthenticateByName");
    assert_eq!(log[0].method, "POST");
    let auth = log[0].header("X-Emby-Authorization").unwrap();
    assert!(auth.starts_with("MediaBrowser Client=\"Viora\"") && !auth.contains("Token="));
    assert!(log[0].header("X-Emby-Token").is_none());
}

#[tokio::test]
async fn wrong_password_is_auth_rejected_not_retried() {
    let (base, log) = serve(Box::new(|_| (401, "{}".into())));
    let mut client = EmbyClient::new(ServerKind::Jellyfin, &base, "alice", identity()).unwrap();
    assert_eq!(client.login("pw").await.unwrap_err(), Error::AuthRejected);
    assert_eq!(log.lock().unwrap().len(), 1);
    assert!(client.session().is_none());
}

#[tokio::test]
async fn libraries_keep_video_collections_and_send_the_token() {
    let (base, log) = serve(Box::new(|_| {
        let items = json!([
            {"Id": "m", "Name": "电影", "CollectionType": "movies", "ImageTags": {"Primary": "t"}},
            {"Id": "music", "Name": "音乐", "CollectionType": "music"},
            {"Id": "mix", "Name": "混合"}
        ]);
        (200, json!({"Items": items}).to_string())
    }));
    let client = EmbyClient::new(ServerKind::Emby, &base, "alice", identity())
        .unwrap()
        .with_session("user1", "tok");
    let libs = client.libraries().await.unwrap();
    let ids: Vec<&str> = libs.iter().map(|l| l.id.as_str()).collect();
    assert_eq!(ids, ["m", "mix"]);
    assert_eq!(libs[0].primary_image_tag.as_deref(), Some("t"));
    let seen = log.lock().unwrap()[0].clone();
    assert_eq!(seen.target, "/emby/Users/user1/Views");
    assert_eq!(seen.header("X-Emby-Token"), Some("tok"));
}

#[tokio::test]
async fn library_items_follow_short_pages_to_the_verified_end() {
    let (base, log) = serve(Box::new(|seen| {
        let start: usize = query(&seen.target, "StartIndex").unwrap().parse().unwrap();
        // Server caps pages at 37 rows even though 100 were requested.
        let rows: Vec<Value> = (start..(start + 37).min(80))
            .map(|i| item(&format!("i{i}")))
            .collect();
        (
            200,
            json!({"Items": rows, "TotalRecordCount": 80}).to_string(),
        )
    }));
    let client = EmbyClient::new(ServerKind::Jellyfin, &base, "alice", identity())
        .unwrap()
        .with_session("user1", "tok");
    let items = client.library_items("lib").await.unwrap();
    assert_eq!(items.len(), 80);
    let first = &items[0];
    assert_eq!(first.kind, ItemKind::Movie);
    assert_eq!(first.tmdb_id.as_deref(), Some("42"));
    assert_eq!(first.imdb_id.as_deref(), Some("tt1"));
    assert_eq!(first.runtime_ms, Some(7_200_000));
    assert_eq!(first.user_data.as_ref().unwrap().position_ms, 1_234);
    assert!(first.user_data.as_ref().unwrap().favorite);
    let starts: Vec<String> = log
        .lock()
        .unwrap()
        .iter()
        .map(|s| query(&s.target, "StartIndex").unwrap())
        .collect();
    assert_eq!(starts, ["0", "37", "74"]);
    let fields = query(&log.lock().unwrap()[0].target, "Fields").unwrap();
    assert!(
        !fields.contains("UserDataPlayCount"),
        "Jellyfin returns user data by default"
    );
}

#[tokio::test]
async fn incomplete_or_inconsistent_pages_never_look_like_a_library() {
    type Case = fn(usize) -> (u16, String);
    let cases: [(Case, Error); 5] = [
        // Total changes between pages.
        (
            |start| {
                (
                    200,
                    json!({"Items": [item(&format!("a{start}"))], "TotalRecordCount": 2 + start})
                        .to_string(),
                )
            },
            Error::InvalidResponse,
        ),
        // Duplicate id across pages.
        (
            |_| {
                (
                    200,
                    json!({"Items": [item("same")], "TotalRecordCount": 2}).to_string(),
                )
            },
            Error::InvalidResponse,
        ),
        // Missing total.
        (
            |_| (200, json!({"Items": []}).to_string()),
            Error::InvalidResponse,
        ),
        // Missing list.
        (
            |_| (200, json!({"TotalRecordCount": 0}).to_string()),
            Error::InvalidResponse,
        ),
        // Second page fails.
        (
            |start| {
                if start == 0 {
                    (
                        200,
                        json!({"Items": [item("a")], "TotalRecordCount": 2}).to_string(),
                    )
                } else {
                    (503, "{}".into())
                }
            },
            Error::ServerError,
        ),
    ];
    for (case, expected) in cases {
        let (base, _) = serve(Box::new(move |seen| {
            case(query(&seen.target, "StartIndex").unwrap().parse().unwrap())
        }));
        let client = EmbyClient::new(ServerKind::Jellyfin, &base, "alice", identity())
            .unwrap()
            .with_session("user1", "tok");
        assert_eq!(client.library_items("lib").await.unwrap_err(), expected);
    }
}

#[tokio::test]
async fn an_explicitly_empty_library_is_empty() {
    let (base, _) = serve(Box::new(|_| {
        (200, json!({"Items": [], "TotalRecordCount": 0}).to_string())
    }));
    let client = EmbyClient::new(ServerKind::Emby, &base, "alice", identity())
        .unwrap()
        .with_session("user1", "tok");
    assert!(client.library_items("lib").await.unwrap().is_empty());
}

#[tokio::test]
async fn signed_out_client_does_not_send_requests() {
    let (base, log) = serve(Box::new(|_| (200, "{}".into())));
    let client = EmbyClient::new(ServerKind::Emby, &base, "alice", identity()).unwrap();
    assert_eq!(client.libraries().await.unwrap_err(), Error::NotSignedIn);
    assert!(log.lock().unwrap().is_empty());
}

#[tokio::test]
async fn unreachable_server_is_a_transport_error() {
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    let base = format!("http://{}", listener.local_addr().unwrap());
    drop(listener);
    let client = EmbyClient::new(ServerKind::Emby, &base, "alice", identity()).unwrap();
    assert_eq!(client.public_info().await.unwrap_err(), Error::Transport);
}
