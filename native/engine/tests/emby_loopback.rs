//! Emby / Jellyfin client against a synthetic loopback server. No real
//! server, account or network.
mod common;

use std::net::TcpListener;

use common::{identity, query, serve};

use serde_json::{json, Value};
use viora_engine::emby::EmbyClient;
use viora_engine::ffi::ServerAccount;
use viora_engine::models::{ItemKind, ServerKind, VideoRange};
use viora_engine::Error;

fn item(id: &str) -> Value {
    json!({
        "Id": id, "Name": format!("Title {id}"), "Type": "Movie", "PremiereDate": "2024-02-29T00:00:00.0000000Z",
        "ProviderIds": {"Tmdb": "42", "imdb": "tt1"}, "RunTimeTicks": 72_000_000_000_i64,
        "ImageTags": {"Primary": "p", "Logo": "l"}, "BackdropImageTags": ["b"],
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
    assert!(matches!(
        client.login("pw").await.unwrap_err(),
        Error::AuthRejected(_)
    ));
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
        // Server caps pages at 37 rows even though 1000 were requested.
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
async fn large_emby_library_reads_past_the_old_cap_and_keeps_the_last_short_page() {
    const TOTAL: usize = 100_001;
    let (base, log) = serve(Box::new(|seen| {
        let start: usize = query(&seen.target, "StartIndex").unwrap().parse().unwrap();
        let rows = (start..(start + 1000).min(TOTAL))
            .map(|i| format!(r#"{{"Id":"{i}","Type":"Movie"}}"#))
            .collect::<Vec<_>>()
            .join(",");
        (
            200,
            format!(r#"{{"Items":[{rows}],"TotalRecordCount":{TOTAL}}}"#),
        )
    }));
    let client = EmbyClient::new(ServerKind::Emby, &base, "alice", identity())
        .unwrap()
        .with_session("user1", "tok");
    let items = client.library_items("lib").await.unwrap();
    assert_eq!(items.len(), TOTAL);
    assert_eq!(items.last().unwrap().id, "100000");
    let requests = log.lock().unwrap();
    assert_eq!(requests.len(), 101);
    for (i, request) in requests.iter().enumerate() {
        assert_eq!(
            query(&request.target, "StartIndex"),
            Some((i * 1000).to_string())
        );
        assert_eq!(query(&request.target, "Limit").as_deref(), Some("1000"));
        assert_eq!(
            query(&request.target, "EnableTotalRecordCount").as_deref(),
            Some("true")
        );
    }
}

#[tokio::test]
async fn rejected_catalog_page_logs_only_the_numeric_shape_and_reason() {
    use std::sync::{Arc, Mutex};
    use viora_engine::log::{set_logger, EngineLogger, Level};

    struct Warnings(Mutex<Vec<String>>);
    impl EngineLogger for Warnings {
        fn log(&self, level: Level, message: String) {
            if level == Level::Warn && message.contains("Items stage=page") {
                self.0.lock().unwrap().push(message);
            }
        }
    }
    let warnings = Arc::new(Warnings(Mutex::new(Vec::new())));
    set_logger(warnings.clone());
    let (base, log) = serve(Box::new(|_| {
        let rows: Vec<_> = (0..1000)
            .map(|i| json!({"Id": format!("private-{i}")}))
            .collect();
        (
            200,
            json!({"Items": rows, "TotalRecordCount": 500_001}).to_string(),
        )
    }));
    let client = EmbyClient::new(ServerKind::Emby, &base, "private-user", identity())
        .unwrap()
        .with_session("private-account", "private-token");
    let err = client.changed_since(0).await.unwrap_err();
    let expected = "emby Items stage=page offset=0 total=500001 count=1000 limit=1000 max=500000 reason=total_exceeds_limit";
    assert_eq!(err, Error::InvalidResponse(expected.into()));
    assert!(warnings.0.lock().unwrap().iter().any(|s| s == expected));
    assert_eq!(log.lock().unwrap().len(), 1);
}

#[tokio::test]
async fn incomplete_or_inconsistent_pages_never_look_like_a_library() {
    type Case = fn(usize) -> (u16, String);
    let cases: [(Case, Error); 5] = [
        // Total shrinks between pages: rows moved up past the cursor.
        (
            |start| {
                (
                    200,
                    json!({"Items": [item(&format!("a{start}"))], "TotalRecordCount": 3 - start})
                        .to_string(),
                )
            },
            Error::InvalidResponse(String::new()),
        ),
        // Duplicate id across pages.
        (
            |_| {
                (
                    200,
                    json!({"Items": [item("same")], "TotalRecordCount": 2}).to_string(),
                )
            },
            Error::InvalidResponse(String::new()),
        ),
        // Missing total.
        (
            |_| (200, json!({"Items": []}).to_string()),
            Error::InvalidResponse(String::new()),
        ),
        // Missing list.
        (
            |_| (200, json!({"TotalRecordCount": 0}).to_string()),
            Error::InvalidResponse(String::new()),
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
            Error::ServerError(String::new()),
        ),
    ];
    for (case, expected) in cases {
        let (base, _) = serve(Box::new(move |seen| {
            case(query(&seen.target, "StartIndex").unwrap().parse().unwrap())
        }));
        let client = EmbyClient::new(ServerKind::Jellyfin, &base, "alice", identity())
            .unwrap()
            .with_session("user1", "tok");
        let e = client.library_items("lib").await.unwrap_err();
        assert!(e.same_kind(&expected), "{e}");
    }
}

fn ids(items: &[viora_engine::models::MediaItem]) -> Vec<&str> {
    items.iter().map(|i| i.id.as_str()).collect()
}

#[tokio::test]
async fn a_title_added_while_paging_shifts_rows_without_failing_the_read() {
    // Newest first: "d" arrives in front after the first page, so the second
    // page repeats "b". Nothing older is missed; "d" waits for the next sync.
    let (base, _) = serve(Box::new(|seen| {
        let reply = match query(&seen.target, "StartIndex").as_deref() {
            Some("0") => json!({"Items": [item("c"), item("b")], "TotalRecordCount": 3}),
            _ => json!({"Items": [item("b"), item("a")], "TotalRecordCount": 4}),
        };
        (200, reply.to_string())
    }));
    let client = signed_in(ServerKind::Emby, &base);
    let items = client.library_items("lib").await.unwrap();
    assert_eq!(ids(&items), ["c", "b", "a"]);
}

#[tokio::test]
async fn a_library_snapshot_rejects_repeats_the_total_does_not_explain() {
    let (base, _) = serve(Box::new(|seen| {
        let reply = match query(&seen.target, "StartIndex").as_deref() {
            Some("0") => json!({"Items": [item("c"), item("b")], "TotalRecordCount": 4}),
            _ => json!({"Items": [item("b"), item("a")], "TotalRecordCount": 4}),
        };
        (200, reply.to_string())
    }));
    let client = signed_in(ServerKind::Emby, &base);
    let err = client.library_items("lib").await.unwrap_err().to_string();
    assert!(err.contains("reason=duplicate_id"), "{err}");
}

#[tokio::test]
async fn an_incremental_read_skips_a_title_listed_twice() {
    // Account-wide queries list a title once per library that holds it.
    let (base, _) = serve(Box::new(|seen| {
        let reply = match query(&seen.target, "StartIndex").as_deref() {
            Some("0") => json!({"Items": [item("a"), item("b")], "TotalRecordCount": 4}),
            _ => json!({"Items": [item("b"), item("c")], "TotalRecordCount": 4}),
        };
        (200, reply.to_string())
    }));
    let client = signed_in(ServerKind::Emby, &base);
    let items = client.changed_since(0).await.unwrap();
    assert_eq!(ids(&items), ["a", "b", "c"]);
}

#[tokio::test]
async fn a_server_that_ignores_start_index_is_rejected() {
    let (base, log) = serve(Box::new(|_| {
        (
            200,
            json!({"Items": [item("a"), item("b")], "TotalRecordCount": 4}).to_string(),
        )
    }));
    let client = signed_in(ServerKind::Emby, &base);
    let err = client.changed_since(0).await.unwrap_err().to_string();
    assert!(err.contains("reason=repeated_page"), "{err}");
    assert_eq!(log.lock().unwrap().len(), 2);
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
    assert!(matches!(
        client.libraries().await.unwrap_err(),
        Error::NotSignedIn(_)
    ));
    assert!(log.lock().unwrap().is_empty());
}

#[tokio::test]
async fn unreachable_server_is_a_transport_error() {
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    let base = format!("http://{}", listener.local_addr().unwrap());
    drop(listener);
    let client = EmbyClient::new(ServerKind::Emby, &base, "alice", identity()).unwrap();
    assert!(matches!(
        client.public_info().await.unwrap_err(),
        Error::Transport(_)
    ));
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
    assert!(matches!(
        client.resume(20).await.unwrap_err(),
        Error::InvalidResponse(_)
    ));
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
    for (status, expected) in [
        (401, Error::AuthRejected(String::new())),
        (404, Error::ItemUnavailable(String::new())),
    ] {
        let (base, log) = serve(Box::new(move |_| (status, "{}".into())));
        let client = signed_in(ServerKind::Jellyfin, &base);
        let e = client.item("x").await.unwrap_err();
        assert!(e.same_kind(&expected), "{e}");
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

#[tokio::test]
async fn capped_episode_lists_follow_the_actual_offset_and_keep_the_season_filter() {
    for kind in [ServerKind::Emby, ServerKind::Jellyfin] {
        let (base, log) = serve(Box::new(|s| {
            let offset = query(&s.target, "StartIndex")
                .map(|n| n.parse::<i32>().unwrap())
                .unwrap_or(0);
            let rows = match offset {
                0 => vec![1, 2],
                2 => vec![3],
                3 => vec![4],
                _ => return (400, "{}".into()),
            };
            let items: Vec<_> = rows.into_iter().map(|n| json!({
                "Id": format!("e{n}"), "Type": "Episode", "SeriesId": "show", "IndexNumber": n
            })).collect();
            (
                200,
                json!({"Items": items, "StartIndex": offset, "TotalRecordCount": 4}).to_string(),
            )
        }));
        let episodes = signed_in(kind, &base)
            .episodes("show", Some("s1"))
            .await
            .unwrap();
        assert_eq!(
            episodes.iter().map(|e| e.id.as_str()).collect::<Vec<_>>(),
            ["e1", "e2", "e3", "e4"]
        );
        let log = log.lock().unwrap();
        assert_eq!(log.len(), 3);
        assert!(log
            .iter()
            .all(|s| query(&s.target, "SeasonId").as_deref() == Some("s1")
                && query(&s.target, "UserId").as_deref() == Some("user1")));
        assert!(query(&log[0].target, "Limit").is_none());
        assert_eq!(query(&log[2].target, "StartIndex").as_deref(), Some("3"));
    }
}

#[tokio::test]
async fn complete_episode_lists_larger_than_a_page_keep_the_original_request() {
    for kind in [ServerKind::Emby, ServerKind::Jellyfin] {
        let (base, log) = serve(Box::new(|s| {
            let rows = (1..=1001)
                .map(|n| json!({"Id": format!("e{n}"), "Type": "Episode"}))
                .collect::<Vec<_>>();
            let mut reply = json!({"Items": rows});
            if s.target.starts_with("/emby/") {
                reply["TotalRecordCount"] = json!(1001);
            }
            (200, reply.to_string())
        }));
        let rows = signed_in(kind, &base).episodes("show", None).await.unwrap();
        assert_eq!(rows.len(), 1001);
        let log = log.lock().unwrap();
        assert_eq!(log.len(), 1);
        assert!(query(&log[0].target, "StartIndex").is_none());
        assert!(query(&log[0].target, "Limit").is_none());
    }
}

#[tokio::test]
async fn incomplete_episode_pages_cannot_replace_a_calendar_snapshot() {
    for kind in [ServerKind::Emby, ServerKind::Jellyfin] {
        for bad in [
            json!({"Items": [], "TotalRecordCount": 2}),
            json!({"Items": [{"Id": "a"}], "TotalRecordCount": 2}),
            json!({"Items": [{"Id": "b"}], "StartIndex": 0, "TotalRecordCount": 2}),
            json!({"Items": [{"Id": "b"}], "TotalRecordCount": 3}),
            json!({"Items": [{"Id": "b"}]}),
        ] {
            let (base, log) = serve(Box::new(move |s| {
                if query(&s.target, "StartIndex").is_none() {
                    (
                        200,
                        json!({"Items": [{"Id": "a"}], "TotalRecordCount": 2}).to_string(),
                    )
                } else {
                    (200, bad.to_string())
                }
            }));
            let error = signed_in(kind, &base)
                .episodes("show", None)
                .await
                .unwrap_err();
            assert!(matches!(error, Error::InvalidResponse(_)), "{error}");
            assert_eq!(log.lock().unwrap().len(), 2);
        }
        let (base, log) = serve(Box::new(|_| {
            (200, json!({"Items":[],"TotalRecordCount":2}).to_string())
        }));
        assert!(matches!(
            signed_in(kind, &base).episodes("show", None).await,
            Err(Error::InvalidResponse(_))
        ));
        assert_eq!(log.lock().unwrap().len(), 1);
    }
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
async fn versions_of_validates_the_batch_before_reading() {
    let account = ServerAccount::new(
        ServerKind::Emby,
        "https://media.example".into(),
        "alice".into(),
        identity(),
    )
    .unwrap();
    assert!(account.versions_of(vec![]).await.unwrap().is_empty());
    for ids in [
        vec!["a".into(), " ".into()],
        vec!["a,b".into()],
        vec!["a".into(); 51],
    ] {
        assert!(matches!(
            account.versions_of(ids).await,
            Err(Error::InvalidArgument(_))
        ));
    }
}

#[tokio::test]
async fn versions_of_reads_both_items_in_one_get_without_playback() {
    for (kind, path) in [
        (ServerKind::Emby, "/emby/Users/u/Items"),
        (ServerKind::Jellyfin, "/Users/u/Items"),
    ] {
        let (base, log) = serve(Box::new(|_| {
            let playback: Value = serde_json::from_str(&playback_body()).unwrap();
            (
                200,
                json!({"Items":[
                    {"Id":"b", "Type":"Episode", "MediaSources":playback["MediaSources"]},
                    {"Id":"a", "Type":"Movie", "MediaSources":[{"Id":"src2"}]}
                ]})
                .to_string(),
            )
        }));
        let account = ServerAccount::new(kind, base, "alice".into(), identity()).unwrap();
        account.restore("u".into(), "tok".into()).await.unwrap();
        let sources = account
            .versions_of(vec!["a".into(), "missing".into(), "b".into()])
            .await
            .unwrap();
        assert_eq!(sources.len(), 2);
        let src = sources.iter().find(|s| s.item_id == "b").unwrap();
        assert_eq!(src.id, "src1");
        assert_eq!(src.streams[0].width, Some(3840));
        assert_eq!(src.streams[0].range, VideoRange::DolbyVision);
        assert!(sources.iter().any(|s| s.item_id == "a" && s.id == "src2"));
        let log = log.lock().unwrap();
        assert_eq!(log.len(), 1);
        let seen = &log[0];
        assert_eq!(seen.method, "GET");
        assert_eq!(seen.target.split('?').next(), Some(path));
        assert_eq!(query(&seen.target, "Ids").as_deref(), Some("a,missing,b"));
        let fields = query(&seen.target, "Fields").unwrap();
        assert!(fields.split(',').any(|f| f == "MediaSources"));
        assert!(fields.split(',').any(|f| f == "MediaStreams"));
    }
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
    assert_eq!(q("ApiKey"), None, "Emby keeps only api_key");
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
async fn transcode_asks_for_hls_h264_aac_from_the_resume_point() {
    let (base, _log) = serve(Box::new(|_| (200, playback_body())));
    let client = signed_in(ServerKind::Jellyfin, &base);
    let info = client.playback_info("x", true).await.unwrap();
    let request = client
        .transcode_request(&info.sources[0], Some("ps1"), None, 90_000)
        .unwrap();
    let url = url::Url::parse(&request.url).unwrap();
    assert_eq!(url.path(), "/Videos/x/master.m3u8");
    let q = |k: &str| {
        url.query_pairs()
            .find(|(a, _)| a == k)
            .map(|(_, v)| v.into_owned())
    };
    assert_eq!(q("MediaSourceId").as_deref(), Some("src1"));
    assert_eq!(q("VideoCodec").as_deref(), Some("h264"));
    assert_eq!(q("AudioCodec").as_deref(), Some("aac"));
    assert_eq!(q("StartTimeTicks").as_deref(), Some("900000000"));
    assert_eq!(q("MaxStreamingBitrate").as_deref(), Some("20000000"));
    assert_eq!(q("PlaySessionId").as_deref(), Some("ps1"));
    assert_eq!(q("api_key").as_deref(), Some("tok"));
    // Jellyfin 10.11+ refuses the legacy name by default; it gets ApiKey too.
    assert_eq!(q("ApiKey").as_deref(), Some("tok"));
    assert!(request.headers.iter().all(|h| !h.value.contains("tok")));
    let from_start = client
        .transcode_request(&info.sources[0], None, Some(4_000_000), 0)
        .unwrap();
    assert!(!from_start.url.contains("StartTimeTicks"));
    assert!(from_start.url.contains("MaxStreamingBitrate=4000000"));
}

#[tokio::test]
async fn missing_media_sources_is_not_an_item_without_versions() {
    let (base, _) = serve(Box::new(|_| {
        (200, json!({"PlaySessionId": "p"}).to_string())
    }));
    let client = signed_in(ServerKind::Jellyfin, &base);
    assert!(matches!(
        client.playback_info("x", false).await.unwrap_err(),
        Error::InvalidResponse(_)
    ));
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
    assert!(matches!(
        client
            .report(ReportKind::Stopped, &src, 6_543_219, Some("ps1"), false)
            .await
            .unwrap_err(),
        Error::ServerError(_)
    ));
    assert!(matches!(
        client
            .report(ReportKind::Progress, &src, -1, None, false)
            .await
            .unwrap_err(),
        Error::InvalidArgument(ref why) if why.contains("position_ms")
    ));
    let log = log.lock().unwrap();
    assert_eq!(log.len(), 3, "invalid position must be rejected before I/O");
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
    // Strict servers and proxies answer 411 to a POST without a length.
    assert_eq!(log[0].header("Content-Length"), Some("0"));
    assert_eq!(
        (log[1].method.as_str(), log[1].target.as_str()),
        ("DELETE", "/emby/Users/user1/FavoriteItems/x")
    );
}

#[test]
fn poster_is_the_scaled_primary_image_without_a_token() {
    let client = signed_in(ServerKind::Emby, "http://127.0.0.1:9");
    let req = client
        .image_request(&common::poster_item("x", Some("t1")), 300)
        .unwrap();
    assert!(
        req.url
            .starts_with("http://127.0.0.1:9/emby/Items/x/Images/Primary?tag=t1&maxWidth=300"),
        "{}",
        req.url
    );
    assert!(!req.url.contains("api_key"));
    assert!(client
        .image_request(&common::poster_item("x", None), 300)
        .is_none());
}

#[test]
fn avatar_is_the_signed_in_users_picture_without_a_token_in_the_url() {
    let client = signed_in(ServerKind::Jellyfin, "http://127.0.0.1:9");
    let req = client.avatar_request(160).unwrap();
    assert!(
        req.url
            .starts_with("http://127.0.0.1:9/Users/user1/Images/Primary?maxWidth=160"),
        "{}",
        req.url
    );
    assert!(!req.url.to_lowercase().contains("api_key"));
}

#[test]
fn logo_is_the_titles_picture() {
    let client = signed_in(ServerKind::Emby, "http://127.0.0.1:9");
    let mut item = common::poster_item("x", Some("t1"));
    assert!(client.logo_request(&item, 640).is_none());
    item.logo_image_tag = Some("l1".into());
    let req = client.logo_request(&item, 640).unwrap();
    assert!(
        req.url
            .starts_with("http://127.0.0.1:9/emby/Items/x/Images/Logo?tag=l1&maxWidth=640"),
        "{}",
        req.url
    );
}

#[test]
fn backdrop_is_the_first_scaled_backdrop() {
    let client = signed_in(ServerKind::Emby, "http://127.0.0.1:9");
    let mut item = common::poster_item("x", Some("t1"));
    assert!(client.backdrop_request(&item, 1280).is_none());
    item.backdrop_image_tag = Some("b1".into());
    let req = client.backdrop_request(&item, 1280).unwrap();
    assert!(
        req.url
            .starts_with("http://127.0.0.1:9/emby/Items/x/Images/Backdrop/0?tag=b1&maxWidth=1280"),
        "{}",
        req.url
    );
}

/// The stable app's `_request`: a token that stops working mid-session signs
/// in again once with the saved password and repeats the request; without a
/// password, or when the password is refused, it stays AuthRejected.
#[tokio::test]
async fn expired_token_signs_in_again_once_with_the_remembered_password() {
    let (base, log) = serve(Box::new(|seen| {
        if seen.target.ends_with("/Users/AuthenticateByName") {
            let body: Value = serde_json::from_str(&seen.body).unwrap_or_default();
            return if body["Pw"] == "pw" {
                (
                    200,
                    json!({"AccessToken": "fresh", "User": {"Id": "user1"}}).to_string(),
                )
            } else {
                (401, "{}".into())
            };
        }
        if seen.header("X-Emby-Token") == Some("fresh") {
            (
                200,
                json!({"Items": [{"Id": "m", "Name": "电影", "CollectionType": "movies"}]})
                    .to_string(),
            )
        } else {
            (401, "{}".into())
        }
    }));
    let account =
        ServerAccount::new(ServerKind::Emby, base.clone(), "alice".into(), identity()).unwrap();
    account
        .restore("user1".into(), "expired".into())
        .await
        .unwrap();
    // No password: the 401 stands, nothing signs in.
    assert!(matches!(
        account.libraries().await.unwrap_err(),
        Error::AuthRejected(_)
    ));
    assert_eq!(log.lock().unwrap().len(), 1);

    account.remember_password("pw".into()).await;
    let libs = account.libraries().await.unwrap();
    assert_eq!(libs.len(), 1);
    let targets: Vec<String> = log
        .lock()
        .unwrap()
        .iter()
        .map(|s| s.target.clone())
        .collect();
    assert_eq!(
        targets[1..],
        [
            "/emby/Users/user1/Views",
            "/emby/Users/AuthenticateByName",
            "/emby/Users/user1/Views"
        ]
    );
    // The new token sticks: the next call goes straight through.
    account.libraries().await.unwrap();
    assert_eq!(log.lock().unwrap().len(), 5);

    // A refused password is not retried in a loop.
    let (base, log) = serve(Box::new(|_| (401, "{}".into())));
    let account =
        ServerAccount::new(ServerKind::Jellyfin, base, "alice".into(), identity()).unwrap();
    account
        .restore("user1".into(), "expired".into())
        .await
        .unwrap();
    account.remember_password("wrong".into()).await;
    assert!(matches!(
        account.libraries().await.unwrap_err(),
        Error::AuthRejected(_)
    ));
    assert!(matches!(
        account.libraries().await.unwrap_err(),
        Error::AuthRejected(_)
    ));
    // views, login, views (second call: within 30 s, no second login)
    assert_eq!(log.lock().unwrap().len(), 3);
}
