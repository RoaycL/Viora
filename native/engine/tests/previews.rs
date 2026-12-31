//! Seek-bar pictures and chapters, against a loopback server.
mod common;
use common::{identity, serve_raw};
use serde_json::json;
use viora_engine::ffi::ServerAccount;
use viora_engine::models::ServerKind;
use viora_engine::plex::PlexClient;
use viora_engine::{emby::EmbyClient, Error};

fn answer(status: u16, body: &[u8]) -> Vec<u8> {
    let mut out = format!(
        "HTTP/1.1 {status} X\r\nContent-Length: {}\r\nConnection: close\r\n\r\n",
        body.len()
    )
    .into_bytes();
    out.extend(body);
    out
}

/// Two frames, at 0 s and 10 s.
fn bif() -> Vec<u8> {
    let mut out = vec![0x89, 0x42, 0x49, 0x46, 0x0d, 0x0a, 0x1a, 0x0a];
    for word in [0u32, 2, 0] {
        out.extend(word.to_le_bytes());
    }
    out.resize(64, 0);
    for word in [0u32, 88, 10, 93, u32::MAX, 99] {
        out.extend(word.to_le_bytes());
    }
    out.extend(b"firstsecond");
    out
}

#[tokio::test]
async fn jellyfin_fetches_the_sheet_a_moment_is_on() {
    let (base, log) = serve_raw(Box::new(|seen| {
        if seen.target.starts_with("/Users/user1/Items/m1") {
            let info = json!({"Width": 320, "Height": 180, "TileWidth": 10, "TileHeight": 10, "ThumbnailCount": 250, "Interval": 10000});
            return answer(
                200,
                json!({"Id": "m1", "Trickplay": {"s1": {"320": info}}})
                    .to_string()
                    .as_bytes(),
            );
        }
        if seen.target.starts_with("/Videos/m1/Trickplay/320/1.jpg") {
            return answer(200, b"\xff\xd8sheet");
        }
        answer(404, b"")
    }));
    let client = EmbyClient::new(ServerKind::Jellyfin, &base, "alice", identity())
        .unwrap()
        .with_session("user1", "tok");
    let previews = client.previews("m1", "s1").await.unwrap().unwrap();
    let cell = previews.cell(1_130_000);
    assert_eq!((cell.sheet, cell.x, cell.y, cell.width), (1, 960, 180, 320));
    assert_eq!(previews.sheet(cell.sheet).await.unwrap(), b"\xff\xd8sheet");
    let last = log.lock().unwrap().last().unwrap().clone();
    assert!(last.target.contains("MediaSourceId=s1"));
    assert!(!last.target.contains("tok"), "{}", last.target);
}

#[tokio::test]
async fn emby_and_plex_read_a_bif_once() {
    let (base, log) = serve_raw(Box::new(|seen| {
        if seen.target.starts_with("/emby/Videos/m1/index.bif")
            || seen.target.starts_with("/library/parts/42/indexes/sd")
        {
            return answer(200, &bif());
        }
        if seen.target.contains("broken") {
            return answer(200, b"<html></html>");
        }
        answer(404, b"")
    }));
    let emby = EmbyClient::new(ServerKind::Emby, &base, "alice", identity())
        .unwrap()
        .with_session("user1", "tok");
    let plex = PlexClient::new(&base, "", identity())
        .unwrap()
        .with_session("u", "tok");
    for previews in [
        emby.previews("m1", "s1").await.unwrap().unwrap(),
        plex.previews("m1", "42").await.unwrap().unwrap(),
    ] {
        let (early, late) = (previews.cell(9_000), previews.cell(12_000));
        assert_eq!((early.sheet, late.sheet, late.width), (0, 1, 0));
        assert_eq!(previews.sheet(0).await.unwrap(), b"first");
        assert_eq!(previews.sheet(1).await.unwrap(), b"second");
        assert!(matches!(
            previews.sheet(2).await.unwrap_err(),
            Error::InvalidArgument(_)
        ));
    }
    assert_eq!(log.lock().unwrap().len(), 2);
    // Not made, or not a BIF: no previews rather than an error.
    assert!(emby.previews("none", "s1").await.unwrap().is_none());
    assert!(emby.previews("broken", "s1").await.unwrap().is_none());
    assert!(plex.previews("m1", "7").await.unwrap().is_none());
}

#[tokio::test]
async fn chapters_leave_out_marks_and_repeats() {
    let (base, _) = serve_raw(Box::new(|seen| {
        let at = |s: i64| s * 10_000_000;
        let body = if seen.target.contains("/Items/one") {
            json!({"Id": "one", "Chapters": [{"Name": "Only", "StartPositionTicks": 0}]})
        } else {
            json!({"Id": "m1", "Chapters": [
                {"Name": "Second", "StartPositionTicks": at(60), "MarkerType": "Chapter"},
                {"Name": "Opening", "StartPositionTicks": 0},
                {"Name": "IntroStart", "StartPositionTicks": at(5), "MarkerType": "IntroStart"},
                {"Name": "Again", "StartPositionTicks": at(60)},
                {"Name": "End", "StartPositionTicks": at(90), "MarkerType": "CreditsStart"},
            ]})
        };
        answer(200, body.to_string().as_bytes())
    }));
    let account = ServerAccount::new(ServerKind::Emby, base, "me".into(), identity()).unwrap();
    account.restore("user1".into(), "tok".into()).await.unwrap();
    let list = account.chapters("m1".into()).await.unwrap();
    let seen: Vec<_> = list.iter().map(|c| (c.name.as_str(), c.start_ms)).collect();
    assert_eq!(seen, [("Opening", 0), ("Second", 60_000)]);
    assert!(account.chapters("one".into()).await.unwrap().is_empty());
}

#[tokio::test]
async fn a_subtitle_fetched_by_the_server_is_waited_for() {
    use std::sync::atomic::{AtomicUsize, Ordering};
    static ASKED: AtomicUsize = AtomicUsize::new(0);
    let (base, log) = serve_raw(Box::new(|seen| {
        if !seen.target.contains("/PlaybackInfo") {
            return answer(204, b"");
        }
        let mut streams = vec![
            json!({"Index": 0, "Type": "Video", "Codec": "h264"}),
            json!({"Index": 2, "Type": "Subtitle", "Codec": "srt", "IsExternal": true}),
        ];
        // Known before, then once without it, then listed.
        if ASKED.fetch_add(1, Ordering::SeqCst) >= 2 {
            streams.push(
                json!({"Index": 3, "Type": "Subtitle", "Codec": "srt", "IsExternal": true, "Language": "chi"}),
            );
        }
        let source = json!({"Id": "s1", "Container": "mkv", "SupportsDirectStream": true, "MediaStreams": streams});
        let body = json!({"MediaSources": [source], "PlaySessionId": "p"});
        answer(200, body.to_string().as_bytes())
    }));
    let account = ServerAccount::new(ServerKind::Emby, base, "me".into(), identity()).unwrap();
    account.restore("user1".into(), "tok".into()).await.unwrap();
    let info = account.playback_info("m1".into(), true).await.unwrap();
    let new = account
        .fetch_subtitle(info.sources[0].clone(), "srt/42".into())
        .await
        .unwrap()
        .unwrap();
    assert_eq!((new.index, new.language.as_deref()), (3, Some("chi")));
    let log = log.lock().unwrap();
    assert!(log
        .iter()
        .any(|s| s.method == "POST" && s.target.ends_with("/RemoteSearch/Subtitles/srt%2F42")));
}

#[tokio::test]
async fn a_missing_cut_never_borrows_another_timeline_or_requests_its_sheet() {
    let (base, seen) = serve_raw(Box::new(|r| {
        if r.target.starts_with("/Users/user1/Items/movie") {
            let info = |width, interval| json!({"Width":width,"Height":180,"TileWidth":10,"TileHeight":10,"ThumbnailCount":100,"Interval":interval});
            return answer(
                200,
                json!({"Trickplay":{"A":{"320":info(320,10000)},"B":{"640":info(640,5000)}}})
                    .to_string()
                    .as_bytes(),
            );
        }
        if r.target.ends_with("MediaSourceId=A") {
            return answer(200, b"sheet A");
        }
        answer(404, b"")
    }));
    let client = EmbyClient::new(ServerKind::Jellyfin, &base, "alice", identity())
        .unwrap()
        .with_session("user1", "tok");
    let b = client
        .previews("movie", "B")
        .await
        .unwrap()
        .unwrap()
        .cell(30_000);
    assert_eq!(b.x, 6 * 640);
    assert!(client.previews("movie", "C").await.unwrap().is_none());
    let a = client.previews("movie", "A").await.unwrap().unwrap();
    assert_eq!(a.cell(30_000).x, 3 * 320);
    assert_eq!(a.sheet(0).await.unwrap(), b"sheet A");
    assert_eq!(
        seen.lock()
            .unwrap()
            .iter()
            .filter(|r| r.target.contains("Trickplay/"))
            .count(),
        1
    );
}
