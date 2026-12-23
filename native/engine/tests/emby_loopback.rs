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

fn signed_in(kind: ServerKind, base: &str) -> EmbyClient {
    EmbyClient::new(kind, base, "alice", identity())
        .unwrap()
        .with_session("user1", "tok")
}

#[tokio::test]
async fn resume_rejects_empty_list_with_positive_total() {
    let (base, log) = serve(Box::new(|_| {
        (200, json!({"Items": [], "TotalRecordCount": 3}).to_string())
    }));
    let client = signed_in(ServerKind::Jellyfin, &base);
    assert_eq!(client.resume(20).await.unwrap_err(), Error::InvalidResponse);
    let seen = log.lock().unwrap()[0].clone();
    assert!(seen.target.starts_with("/Users/user1/Items/Resume?"));
    assert_eq!(query(&seen.target, "MediaTypes").as_deref(), Some("Video"));
}

#[tokio::test]
async fn latest_reads_a_bare_array_scoped_to_a_library() {
    let (base, log) = serve(Box::new(|_| {
        (200, json!([item("a"), item("b")]).to_string())
    }));
    let client = signed_in(ServerKind::Emby, &base);
    assert_eq!(client.latest(Some("lib"), 12).await.unwrap().len(), 2);
    let seen = log.lock().unwrap()[0].clone();
    assert_eq!(query(&seen.target, "ParentId").as_deref(), Some("lib"));
    assert!(query(&seen.target, "Fields")
        .unwrap()
        .contains("UserDataLastPlayedDate"));
}

#[tokio::test]
async fn item_falls_back_to_the_list_endpoint_on_server_error() {
    let (base, log) = serve(Box::new(|seen| {
        if seen.target.starts_with("/emby/Users/user1/Items/ep%201") {
            (502, "{}".into())
        } else {
            let mut row = item("ep 1");
            row["Type"] = json!("Episode");
            row["IndexNumber"] = json!(3);
            row["ParentIndexNumber"] = json!(2);
            row["SeriesId"] = json!("show");
            (
                200,
                json!({"Items": [row], "TotalRecordCount": 1}).to_string(),
            )
        }
    }));
    let client = signed_in(ServerKind::Emby, &base);
    let ep = client.item("ep 1").await.unwrap();
    assert_eq!(
        (ep.kind, ep.season_number, ep.episode_number),
        (ItemKind::Episode, Some(2), Some(3))
    );
    assert_eq!(ep.series_id.as_deref(), Some("show"));
    let log = log.lock().unwrap();
    assert_eq!(log.len(), 2);
    assert_eq!(query(&log[1].target, "Ids").as_deref(), Some("ep 1"));
}

#[tokio::test]
async fn item_does_not_mask_auth_or_missing_items() {
    for (status, expected) in [(401, Error::AuthRejected), (404, Error::ItemUnavailable)] {
        let (base, log) = serve(Box::new(move |_| (status, "{}".into())));
        let client = signed_in(ServerKind::Jellyfin, &base);
        assert_eq!(client.item("x").await.unwrap_err(), expected);
        assert_eq!(log.lock().unwrap().len(), 1, "no fallback for {status}");
    }
}

#[tokio::test]
async fn seasons_episodes_and_next_up_use_show_endpoints() {
    let (base, log) = serve(Box::new(|seen| {
        let path = seen.target.split('?').next().unwrap().to_owned();
        let rows = match path.as_str() {
            "/Shows/show/Seasons" => {
                json!([{"Id": "s1", "Name": "第 1 季", "Type": "Season", "IndexNumber": 1}])
            }
            "/Shows/show/Episodes" => {
                json!([{"Id": "e1", "Name": "E1", "Type": "Episode", "IndexNumber": 1, "ParentIndexNumber": 1}])
            }
            "/Shows/NextUp" => json!([]),
            _ => return (404, "{}".into()),
        };
        (200, json!({"Items": rows}).to_string())
    }));
    let client = signed_in(ServerKind::Jellyfin, &base);
    let seasons = client.seasons("show").await.unwrap();
    assert_eq!(seasons[0].season_number, Some(1));
    assert_eq!(seasons[0].episode_number, None);
    let eps = client.episodes("show", Some("s1")).await.unwrap();
    assert_eq!(eps[0].episode_number, Some(1));
    assert_eq!(client.next_up("show").await.unwrap(), None);
    let log = log.lock().unwrap();
    assert_eq!(query(&log[1].target, "SeasonId").as_deref(), Some("s1"));
    assert_eq!(query(&log[2].target, "SeriesId").as_deref(), Some("show"));
    assert!(log
        .iter()
        .all(|s| query(&s.target, "UserId").as_deref() == Some("user1")));
}

fn playback_body() -> String {
    json!({
        "PlaySessionId": "ps1",
        "MediaSources": [{
            "Id": "src1", "Container": "mkv,webm", "Name": "4K", "Size": 1.5e10, "Bitrate": 40_000_000,
            "RunTimeTicks": 72_000_000_000_i64,
            "MediaStreams": [
                {"Index": 0, "Type": "Video", "Codec": "hevc", "Width": 3840, "Height": 2160, "VideoRangeType": "DOVIWithHDR10", "BitDepth": 10},
                {"Index": 1, "Type": "Audio", "Codec": "eac3", "Language": "chi", "Channels": 6, "IsDefault": true},
                {"Index": 2, "Type": "Subtitle", "Codec": "subrip", "Language": "chi", "IsExternal": true},
                {"Index": 3, "Type": "Subtitle", "Codec": "ass", "IsExternal": true, "DeliveryUrl": "/emby/Videos/x/src1/Subtitles/3/0/Stream.ass?Foo=1"},
                {"Index": 4, "Type": "Subtitle", "Codec": "srt", "IsExternal": true, "DeliveryUrl": "https://subs.example/a.srt"},
                {"Index": 5, "Type": "Subtitle", "Codec": "pgssub"}
            ]
        }]
    })
    .to_string()
}

#[tokio::test]
async fn playback_info_parses_versions_and_builds_token_safe_urls() {
    let (base, log) = serve(Box::new(|_| (200, playback_body())));
    let client = signed_in(ServerKind::Emby, &base);
    let info = client.playback_info("x", true).await.unwrap();
    {
        let seen = log.lock().unwrap()[0].clone();
        assert_eq!(seen.method, "POST");
        assert!(seen.target.starts_with("/emby/Items/x/PlaybackInfo?"));
        assert_eq!(query(&seen.target, "IsPlayback").as_deref(), Some("true"));
    }
    assert_eq!(info.play_session_id.as_deref(), Some("ps1"));
    let src = &info.sources[0];
    assert_eq!((src.runtime_ms, src.streams.len()), (Some(7_200_000), 6));
    assert_eq!(
        src.streams[0].range,
        viora_engine::models::VideoRange::DolbyVision
    );

    let stream = client
        .stream_request(src, info.play_session_id.as_deref())
        .unwrap();
    let url = url::Url::parse(&stream.url).unwrap();
    assert_eq!(url.path(), "/emby/Videos/x/stream.mkv");
    let q = |k: &str| {
        url.query_pairs()
            .find(|(a, _)| a == k)
            .map(|(_, v)| v.into_owned())
    };
    assert_eq!(q("Static").as_deref(), Some("true"));
    assert_eq!(q("MediaSourceId").as_deref(), Some("src1"));
    assert_eq!(q("PlaySessionId").as_deref(), Some("ps1"));
    assert_eq!(q("api_key").as_deref(), Some("tok"));
    assert!(
        stream.headers.iter().all(|h| !h.value.contains("tok")),
        "no credentials in headers"
    );
    assert!(!format!("{stream:?}").contains("tok"));

    let sub = |i: usize| client.subtitle_request(src, &src.streams[i]).map(|r| r.url);
    let built = sub(2).unwrap();
    assert!(
        built.contains("/emby/Videos/x/src1/Subtitles/2/Stream.srt?api_key=tok"),
        "{built}"
    );
    let given = sub(3).unwrap();
    assert!(
        given.contains("/emby/Videos/x/src1/Subtitles/3/0/Stream.ass?Foo=1&api_key=tok"),
        "{given}"
    );
    assert_eq!(
        sub(4).as_deref(),
        Some("https://subs.example/a.srt"),
        "no token to another host"
    );
    assert_eq!(
        sub(5),
        None,
        "embedded subtitles are played from the stream"
    );
}

#[tokio::test]
async fn missing_media_sources_is_not_an_item_without_versions() {
    let (base, _) = serve(Box::new(|_| {
        (200, json!({"PlaySessionId": "p"}).to_string())
    }));
    let client = signed_in(ServerKind::Jellyfin, &base);
    assert_eq!(
        client.playback_info("x", false).await.unwrap_err(),
        Error::InvalidResponse
    );
}

#[tokio::test]
async fn reports_send_ticks_and_surface_unconfirmed_stops() {
    use viora_engine::models::ReportKind;
    let (base, log) = serve(Box::new(|seen| {
        if seen.target.ends_with("/Stopped") {
            (503, "{}".into())
        } else {
            (204, String::new())
        }
    }));
    let client = signed_in(ServerKind::Jellyfin, &base);
    let (pbase, _) = serve(Box::new(|_| (200, playback_body())));
    let src = signed_in(ServerKind::Jellyfin, &pbase)
        .playback_info("x", true)
        .await
        .unwrap()
        .sources
        .remove(0);
    client
        .report(ReportKind::Start, &src, 0, Some("ps1"), false)
        .await
        .unwrap();
    client
        .report(ReportKind::Progress, &src, 65_432, Some("ps1"), true)
        .await
        .unwrap();
    assert_eq!(
        client
            .report(ReportKind::Stopped, &src, 6_543_219, Some("ps1"), false)
            .await
            .unwrap_err(),
        Error::ServerError
    );
    assert_eq!(
        client
            .report(ReportKind::Progress, &src, -1, None, false)
            .await
            .unwrap_err(),
        Error::InvalidResponse
    );
    let log = log.lock().unwrap();
    let bodies: Vec<Value> = log
        .iter()
        .map(|s| serde_json::from_str(&s.body).unwrap())
        .collect();
    assert_eq!(log[0].target, "/Sessions/Playing");
    assert_eq!(bodies[1]["PositionTicks"], 654_320_000);
    assert_eq!(bodies[1]["IsPaused"], true);
    assert_eq!(bodies[1]["EventName"], "TimeUpdate");
    assert_eq!(bodies[2]["PositionTicks"], 65_432_190_000_i64);
    assert_eq!(bodies[2]["PlaySessionId"], "ps1");
    assert_eq!(log.len(), 3, "a negative position is never sent");
}

#[tokio::test]
async fn played_and_favorite_toggle_with_post_and_delete() {
    let (base, log) = serve(Box::new(|_| (200, "{}".into())));
    let client = signed_in(ServerKind::Emby, &base);
    client.set_played("x", true).await.unwrap();
    client.set_favorite("x", false).await.unwrap();
    let log = log.lock().unwrap();
    assert_eq!(
        (log[0].method.as_str(), log[0].target.as_str()),
        ("POST", "/emby/Users/user1/PlayedItems/x")
    );
    assert_eq!(
        (log[1].method.as_str(), log[1].target.as_str()),
        ("DELETE", "/emby/Users/user1/FavoriteItems/x")
    );
}
