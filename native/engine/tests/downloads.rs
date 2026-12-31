//! Offline downloads against a loopback file server with Range support:
//! a full download, pause and resume from the .part, making way for the
//! player, a restart, offline progress, and that the stream address is
//! never stored.
mod common;

use std::sync::{Arc, Mutex};
use std::time::Duration;

use common::{serve_raw, Seen};
use viora_engine::downloads::{DownloadState, Downloads};
use viora_engine::models::{Header, MediaItem, MediaSource, PlaybackRequest};
use viora_engine::store::Store;

const SIZE: usize = 3 << 20;

fn body() -> Vec<u8> {
    (0..SIZE).map(|i| (i % 251) as u8).collect()
}

/// Serves `/file` with Range, checks the token header.
fn file_server() -> (String, Arc<Mutex<Vec<Seen>>>) {
    let data = body();
    serve_raw(Box::new(move |s| {
        if s.header("x-token") != Some("secret") {
            return b"HTTP/1.1 401 X\r\nContent-Length: 0\r\nConnection: close\r\n\r\n".to_vec();
        }
        let from = s
            .header("range")
            .and_then(|r| r.strip_prefix("bytes="))
            .and_then(|r| r.trim_end_matches('-').parse::<usize>().ok());
        let (status, start) = match from {
            Some(f) => ("206 Partial", f),
            None => ("200 OK", 0),
        };
        let mut out = format!(
            "HTTP/1.1 {status}\r\nETag: \"file-v1\"\r\nContent-Length: {}\r\nContent-Range: bytes {start}-{}/{SIZE}\r\nConnection: close\r\n\r\n",
            SIZE - start,
            SIZE - 1
        )
        .into_bytes();
        out.extend_from_slice(&data[start..]);
        out
    }))
}

fn item(id: &str) -> MediaItem {
    serde_json::from_value(serde_json::json!({
        "id": id, "name": "Film", "original_title": null, "kind": "Movie", "year": 2020,
        "genres": [], "overview": null, "tmdb_id": null, "imdb_id": null, "tvdb_id": null,
        "added_ms": null, "runtime_ms": null, "community_rating": null, "official_rating": null,
        "primary_image_tag": null, "backdrop_image_tag": null, "user_data": null,
        "series_id": null, "series_name": null, "season_id": null, "season_number": null,
        "episode_number": null, "child_count": null
    }))
    .unwrap()
}

fn source(item: &str) -> MediaSource {
    serde_json::from_value(serde_json::json!({
        "id": "m1", "item_id": item, "container": "mp4", "name": null, "size": SIZE,
        "bitrate": null, "runtime_ms": null, "is_remote": false, "stream_key": null, "streams": [
            {"index": 3, "guid": null, "kind": "Subtitle", "codec": "srt", "language": null, "title": null,
             "is_default": false, "is_external": true, "width": null, "height": null, "channels": null,
             "bit_depth": null, "frame_rate": null, "range": "Sdr", "delivery_url": "/x?api_key=k"}
        ]
    }))
    .unwrap()
}

fn request(base: &str) -> PlaybackRequest {
    PlaybackRequest {
        url: format!("{base}/file?api_key=hidden"),
        headers: vec![Header {
            name: "X-Token".into(),
            value: "secret".into(),
        }],
    }
}

fn temp_dir(name: &str) -> String {
    let d = std::env::temp_dir().join(format!("viora-dl-{name}-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&d);
    d.to_string_lossy().into_owned()
}

async fn wait_for(d: &Downloads, id: &str, state: DownloadState) {
    for _ in 0..200 {
        if d.entries()
            .unwrap()
            .iter()
            .any(|e| e.id == id && e.state == state)
        {
            return;
        }
        tokio::time::sleep(Duration::from_millis(25)).await;
    }
    panic!("{id} never became {state:?}: {:?}", d.entries().unwrap());
}

#[tokio::test(flavor = "multi_thread")]
async fn downloads_plays_offline_and_never_stores_the_address() {
    let (base, _) = file_server();
    let dir = temp_dir("full");
    let store = Store::open(format!("{dir}.db")).unwrap();
    let d = Downloads::new(store.clone(), dir.clone()).unwrap();
    let e = d
        .clone()
        .add(
            "srv".into(),
            "acc".into(),
            item("i1"),
            source("i1"),
            request(&base),
        )
        .await
        .unwrap();
    assert_eq!(e.source.streams.len(), 0, "external subtitle dropped");
    assert!(e.path.ends_with("Film [i1].mp4"));
    wait_for(&d, &e.id, DownloadState::Done).await;
    assert_eq!(std::fs::read(&e.path).unwrap(), body());
    let hit = d
        .playable("srv".into(), "i1".into(), "acc".into(), None)
        .unwrap();
    assert_eq!(hit.received, SIZE as i64);
    assert!(d
        .playable("srv".into(), "i1".into(), "other".into(), None)
        .is_none());
    d.record_progress("srv".into(), "i1".into(), "acc".into(), 61_000, false)
        .unwrap();
    assert_eq!(d.entries().unwrap()[0].position_ms, 61_000);
    // A native player writes only the selected download. The listener can
    // re-enter the engine and must see committed data, including completion.
    struct Observer(std::sync::Weak<Downloads>, Mutex<Vec<(i64, bool)>>);
    impl viora_engine::downloads::DownloadListener for Observer {
        fn progress(&self, _: String, _: i64, _: u64, _: i64, _: Option<i64>) {}
        fn changed(&self) {
            let entries = self.0.upgrade().unwrap().entries().unwrap();
            self.1
                .lock()
                .unwrap()
                .push((entries[0].position_ms, entries[0].played));
        }
    }
    let observer = Arc::new(Observer(Arc::downgrade(&d), Mutex::default()));
    d.set_listener(Some(observer.clone()));
    let offline = |account: &str| {
        store.clone().open_playback(
            "srv".into(),
            account.into(),
            None,
            hit.source.clone(),
            None,
            Some(hit.id.clone()),
        )
    };
    use viora_engine::models::ReportKind::*;
    assert!(offline("other").is_err());
    let run = offline("acc").unwrap();
    assert!(!run.record(Start, 61_000, false, false).unwrap());
    assert!(!run.record(Progress, 32_000, true, false).unwrap());
    assert!(!run.record(Stopped, 79_000, false, true).unwrap());
    assert_eq!(*observer.1.lock().unwrap(), [(32_000, false), (0, true)]);
    assert_eq!(store.pending_reports().unwrap()[0].source_id, hit.source.id);
    drop(run);
    // Neither the token header nor the api_key ever reach the database.
    drop(d);
    let raw = std::fs::read(format!("{dir}.db")).unwrap();
    let text = String::from_utf8_lossy(&raw);
    assert!(!text.contains("hidden") && !text.contains("secret") && !text.contains("api_key=k"));
    let _ = std::fs::remove_dir_all(&dir);
}

#[tokio::test(flavor = "multi_thread")]
async fn pause_resume_player_hold_and_restart_continue_from_the_part() {
    let (base, seen) = file_server();
    let dir = temp_dir("resume");
    std::fs::create_dir_all(&dir).unwrap();
    let path = format!("{dir}/store.sqlite");
    let d = Downloads::new(Store::open(path.clone()).unwrap(), dir.clone()).unwrap();
    d.set_speed_limit(2);
    let e = d
        .clone()
        .add(
            "srv".into(),
            "acc".into(),
            item("i2"),
            source("i2"),
            request(&base),
        )
        .await
        .unwrap();
    tokio::time::sleep(Duration::from_millis(400)).await;
    let pause = (d.clone(), e.id.clone());
    std::thread::spawn(move || pause.0.pause(pause.1))
        .join()
        .unwrap();
    wait_for(&d, &e.id, DownloadState::Paused).await;
    // Let the worker wind down before the "restart".
    tokio::time::sleep(Duration::from_millis(300)).await;
    let part = std::fs::metadata(format!("{}.part", e.path)).unwrap().len();
    assert!(part > 0 && (part as usize) < SIZE, "partial: {part}");

    // A restart: the address is gone, so it waits for the host to resume.
    drop(d);
    let d = Downloads::new(Store::open(path).unwrap(), dir.clone()).unwrap();
    d.set_speed_limit(2);
    let after = d.entries().unwrap()[0].clone();
    assert_eq!(
        (after.state, after.received),
        (DownloadState::Paused, part as i64)
    );
    d.clone()
        .resume(e.id.clone(), request(&base))
        .await
        .unwrap();
    tokio::time::sleep(Duration::from_millis(300)).await;
    // A player opens: the download makes way and is queued, then continues.
    d.clone().set_playing(true).await;
    wait_for(&d, &e.id, DownloadState::Queued).await;
    assert!(d.waiting_for_playback());
    d.set_speed_limit(0);
    d.clone().set_playing(false).await;
    wait_for(&d, &e.id, DownloadState::Done).await;
    assert_eq!(std::fs::read(&e.path).unwrap(), body());
    let ranges: Vec<String> = seen
        .lock()
        .unwrap()
        .iter()
        .filter_map(|s| s.header("range").map(str::to_owned))
        .collect();
    assert_eq!(ranges.len(), 2, "both continuations used Range: {ranges:?}");
    assert_eq!(ranges[0], format!("bytes={part}-"));
    for req in &seen.lock().unwrap()[1..] {
        assert_eq!(req.header("if-range"), Some("\"file-v1\""));
    }
    d.remove(e.id.clone()).unwrap();
    assert!(!std::path::Path::new(&e.path).exists());
    assert!(d.entries().unwrap().is_empty());
    drop(d);
    let _ = std::fs::remove_dir_all(&dir);
}

/// Build a resumable job without racing a real socket to stop after byte 3.
async fn held_download(
    dir: &str,
    base: &str,
) -> (Arc<Downloads>, viora_engine::downloads::DownloadEntry) {
    let d = Downloads::new(Store::in_memory().unwrap(), dir.into()).unwrap();
    d.clone().set_playing(true).await;
    let mut media = source("test");
    media.size = Some(6);
    let e = d
        .clone()
        .add(
            "srv".into(),
            "acc".into(),
            item("test"),
            media,
            request(base),
        )
        .await
        .unwrap();
    (d, e)
}

/// The first response stops at 3/6 bytes. Later attempts can serve a new
/// representation, a compliant range or a server ignoring If-Range.
fn interrupt_then(
    tag: &'static str,
    next: impl Fn(&Seen) -> Vec<u8> + Send + Sync + 'static,
) -> (String, Arc<Mutex<Vec<Seen>>>) {
    use std::sync::atomic::{AtomicBool, Ordering};
    let first = AtomicBool::new(true);
    serve_raw(Box::new(move |s| {
        if first.swap(false, Ordering::Relaxed) {
            format!("HTTP/1.1 200 OK\r\n{tag}Content-Length: 6\r\nConnection: close\r\n\r\nabc")
                .into_bytes()
        } else {
            next(s)
        }
    }))
}

const V1: &str = "ETag: \"v1\"\r\n";

async fn interrupted_download(
    dir: &str,
    base: &str,
) -> (Arc<Downloads>, viora_engine::downloads::DownloadEntry) {
    let (d, e) = held_download(dir, base).await;
    d.clone().set_playing(false).await;
    wait_for(&d, &e.id, DownloadState::Failed).await;
    assert_eq!(std::fs::read(format!("{}.part", e.path)).unwrap(), b"abc");
    (d, e)
}

const MODIFIED: &str = "Sun, 06 Nov 1994 08:49:37 GMT";
const DATED: &str =
    "Last-Modified: Sun, 06 Nov 1994 08:49:37 GMT\r\nDate: Sun, 06 Nov 1994 08:50:37 GMT\r\n";

async fn interrupted_on_disk(
    dir: &str,
    base: &str,
) -> (
    Arc<Downloads>,
    viora_engine::downloads::DownloadEntry,
    rusqlite::Connection,
) {
    std::fs::create_dir_all(dir).unwrap();
    let path = format!("{dir}/store.sqlite");
    let d = Downloads::new(Store::open(path.clone()).unwrap(), dir.into()).unwrap();
    let mut media = source("test");
    media.size = Some(6);
    let e = d
        .clone()
        .add(
            "srv".into(),
            "acc".into(),
            item("test"),
            media,
            request(base),
        )
        .await
        .unwrap();
    wait_for(&d, &e.id, DownloadState::Failed).await;
    assert_eq!(std::fs::read(format!("{}.part", e.path)).unwrap(), b"abc");
    drop(d);
    let db = rusqlite::Connection::open(&path).unwrap();
    let d = Downloads::new(Store::open(path).unwrap(), dir.into()).unwrap();
    (d, e, db)
}

fn stored_source(db: &rusqlite::Connection) -> serde_json::Value {
    let raw: String = db
        .query_row("SELECT source FROM downloads", [], |r| r.get(0))
        .unwrap();
    serde_json::from_str(&raw).unwrap()
}

#[tokio::test]
async fn last_modified_at_sixty_seconds_resumes_after_restart_and_is_removed() {
    let (base, seen) = interrupt_then(DATED, |_| {
        format!("HTTP/1.1 206 Partial\r\nConnection: close\r\nLast-Modified: {MODIFIED}\r\nContent-Range: bytes 3-5/6\r\nContent-Length: 3\r\n\r\ndef").into_bytes()
    });
    let dir = temp_dir("modified-restart");
    let (d, e, db) = interrupted_on_disk(&dir, &base).await;
    let saved = stored_source(&db);
    assert_eq!(saved["part_modified"], MODIFIED);
    assert!(saved["part_etag"].is_null());
    d.clone()
        .resume(e.id.clone(), request(&base))
        .await
        .unwrap();
    wait_for(&d, &e.id, DownloadState::Done).await;
    assert_eq!(std::fs::read(e.path).unwrap(), b"abcdef");
    let done = stored_source(&db);
    assert!(done.get("part_etag").is_none() && done.get("part_modified").is_none());
    let seen = seen.lock().unwrap();
    assert_eq!(seen.len(), 2);
    assert_eq!(seen[1].header("range"), Some("bytes=3-"));
    assert_eq!(seen[1].header("if-range"), Some(MODIFIED));
    drop(db);
    drop(d);
    std::fs::remove_dir_all(dir).unwrap();
}

#[tokio::test]
async fn last_modified_survives_two_player_holds_without_date_on_partial_responses() {
    let data = body();
    let (base, seen) = serve_raw(Box::new(move |s| {
        let from = s.header("range").and_then(|r| {
            r.strip_prefix("bytes=")?
                .strip_suffix('-')?
                .parse::<usize>()
                .ok()
        });
        let start = from.unwrap_or(0);
        let headers = if from.is_some() {
            format!("206 Partial\r\nLast-Modified: {MODIFIED}\r\nContent-Range: bytes {start}-{}/{SIZE}\r\n", SIZE - 1)
        } else {
            format!("200 OK\r\n{DATED}Accept-Ranges: bytes\r\n")
        };
        let mut out = format!(
            "HTTP/1.1 {headers}Content-Length: {}\r\nConnection: close\r\n\r\n",
            SIZE - start
        )
        .into_bytes();
        out.extend_from_slice(&data[start..]);
        out
    }));
    let dir = temp_dir("modified-holds");
    let d = Downloads::new(Store::in_memory().unwrap(), dir.clone()).unwrap();
    d.set_speed_limit(2);
    let e = d
        .clone()
        .add(
            "srv".into(),
            "acc".into(),
            item("hold"),
            source("hold"),
            request(&base),
        )
        .await
        .unwrap();
    let mut offsets = Vec::new();
    let mut previous = 0;
    for _ in 0..2 {
        tokio::time::timeout(Duration::from_secs(5), async {
            while d.entries().unwrap()[0].received <= previous {
                tokio::time::sleep(Duration::from_millis(10)).await;
            }
        })
        .await
        .unwrap();
        d.clone().set_playing(true).await;
        wait_for(&d, &e.id, DownloadState::Queued).await;
        assert!(d.waiting_for_playback());
        let part = std::fs::metadata(format!("{}.part", e.path)).unwrap().len() as i64;
        assert!(part > previous && part < SIZE as i64);
        offsets.push(part);
        previous = part;
        d.clone().set_playing(false).await;
    }
    d.set_speed_limit(0);
    wait_for(&d, &e.id, DownloadState::Done).await;
    assert_eq!(std::fs::read(e.path).unwrap(), body());
    let seen = seen.lock().unwrap();
    assert_eq!(seen.len(), 3);
    for (s, offset) in seen[1..].iter().zip(offsets) {
        assert_eq!(s.header("range"), Some(format!("bytes={offset}-").as_str()));
        assert_eq!(s.header("if-range"), Some(MODIFIED));
    }
    std::fs::remove_dir_all(dir).unwrap();
}

#[tokio::test]
async fn unconfirmed_last_modified_retries_once_without_range() {
    for (case, headers) in [
        ("changed", Some("Last-Modified: Sun, 06 Nov 1994 08:49:38 GMT\r\n")),
        ("missing", Some("")),
        ("duplicate", Some("Last-Modified: Sun, 06 Nov 1994 08:49:37 GMT\r\nLast-Modified: Sun, 06 Nov 1994 08:49:37 GMT\r\n")),
        ("416", None),
    ] {
        let (base, seen) = interrupt_then(DATED, move |s| {
            if s.header("range").is_none() {
                return b"HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: 6\r\n\r\n123456".to_vec();
            }
            match headers {
                Some(h) => format!("HTTP/1.1 206 Partial\r\nConnection: close\r\n{h}Content-Range: bytes 3-5/6\r\nContent-Length: 3\r\n\r\n456").into_bytes(),
                None => b"HTTP/1.1 416 X\r\nConnection: close\r\nContent-Range: bytes */6\r\nContent-Length: 0\r\n\r\n".to_vec(),
            }
        });
        let dir = temp_dir(&format!("modified-{case}"));
        let (d, e) = interrupted_download(&dir, &base).await;
        d.clone().resume(e.id.clone(), request(&base)).await.unwrap();
        wait_for(&d, &e.id, DownloadState::Done).await;
        assert_eq!(std::fs::read(e.path).unwrap(), b"123456", "{case}");
        let seen = seen.lock().unwrap();
        assert_eq!(seen.len(), 3, "{case}");
        assert_eq!(seen[1].header("range"), Some("bytes=3-"));
        assert_eq!(seen[1].header("if-range"), Some(MODIFIED));
        assert_eq!(seen[2].header("range"), None);
        assert_eq!(seen[2].header("if-range"), None);
        std::fs::remove_dir_all(dir).unwrap();
    }
}

#[tokio::test]
async fn weak_or_ambiguous_dates_restart_without_range() {
    for (case, headers) in [
        ("59s", "Last-Modified: Sun, 06 Nov 1994 08:49:37 GMT\r\nDate: Sun, 06 Nov 1994 08:50:36 GMT\r\n"),
        ("missing-date", "Last-Modified: Sun, 06 Nov 1994 08:49:37 GMT\r\n"),
        ("invalid-date", "Last-Modified: Sun, 06 Nov 1994 08:49:37 GMT\r\nDate: Mon, 06 Nov 1994 08:50:37 GMT\r\n"),
        ("two-dates", "Last-Modified: Sun, 06 Nov 1994 08:49:37 GMT\r\nDate: Sun, 06 Nov 1994 08:50:37 GMT\r\nDate: Sun, 06 Nov 1994 08:50:37 GMT\r\n"),
        ("two-modified", "Last-Modified: Sun, 06 Nov 1994 08:49:37 GMT\r\nLast-Modified: Sun, 06 Nov 1994 08:49:37 GMT\r\nDate: Sun, 06 Nov 1994 08:50:37 GMT\r\n"),
    ] {
        let (base, seen) = interrupt_then(headers, |_| {
            b"HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: 6\r\n\r\n123456".to_vec()
        });
        let dir = temp_dir(&format!("modified-{case}"));
        let (d, e) = interrupted_download(&dir, &base).await;
        d.clone().resume(e.id.clone(), request(&base)).await.unwrap();
        wait_for(&d, &e.id, DownloadState::Done).await;
        assert_eq!(std::fs::read(e.path).unwrap(), b"123456", "{case}");
        let seen = seen.lock().unwrap();
        assert_eq!(seen.len(), 2, "{case}");
        assert_eq!(seen[1].header("range"), None);
        assert_eq!(seen[1].header("if-range"), None);
        std::fs::remove_dir_all(dir).unwrap();
    }
}

#[tokio::test]
async fn interrupted_full_replacement_switches_validator_kinds() {
    for (case, initial, old, replacement, new) in [
        ("tag-to-date", V1, "\"v1\"", DATED, MODIFIED),
        ("date-to-tag", DATED, MODIFIED, V1, "\"v1\""),
    ] {
        let (base, seen) = interrupt_then(initial, move |s| {
            if s.header("if-range") == Some(old) {
                return format!("HTTP/1.1 200 OK\r\n{replacement}Content-Length: 6\r\nConnection: close\r\n\r\n12").into_bytes();
            }
            format!("HTTP/1.1 206 Partial\r\nConnection: close\r\n{replacement}Content-Range: bytes 2-5/6\r\nContent-Length: 4\r\n\r\n3456").into_bytes()
        });
        let dir = temp_dir(case);
        let (d, e, db) = interrupted_on_disk(&dir, &base).await;
        d.clone()
            .resume(e.id.clone(), request(&base))
            .await
            .unwrap();
        wait_for(&d, &e.id, DownloadState::Failed).await;
        assert_eq!(std::fs::read(format!("{}.part", e.path)).unwrap(), b"12");
        let saved = stored_source(&db);
        assert_eq!(
            saved["part_etag"].as_str(),
            (replacement == V1).then_some(new)
        );
        assert_eq!(
            saved["part_modified"].as_str(),
            (replacement == DATED).then_some(new)
        );
        d.clone()
            .resume(e.id.clone(), request(&base))
            .await
            .unwrap();
        wait_for(&d, &e.id, DownloadState::Done).await;
        assert_eq!(std::fs::read(e.path).unwrap(), b"123456");
        let seen = seen.lock().unwrap();
        assert_eq!(seen.len(), 3);
        assert_eq!(seen[1].header("range"), Some("bytes=3-"));
        assert_eq!(seen[1].header("if-range"), Some(old));
        assert_eq!(seen[2].header("range"), Some("bytes=2-"));
        assert_eq!(seen[2].header("if-range"), Some(new));
        drop(db);
        drop(d);
        std::fs::remove_dir_all(dir).unwrap();
    }
}

#[tokio::test]
async fn replacement_with_the_same_size_never_splices_two_versions() {
    for (case, old, partial_tag) in [
        ("if-range", V1, None),
        ("ignored", V1, Some("ETag: \"v2\"\r\n")),
        ("no-confirmation", V1, Some("")),
        ("weak", "ETag: W/\"v1\"\r\n", None),
        ("no-validator", "", None),
    ] {
        let (base, seen) = interrupt_then(old, move |s| {
            if s.header("range").is_some() {
                if let Some(tag) = partial_tag {
                    return format!("HTTP/1.1 206 Partial\r\n{tag}Content-Length: 3\r\nContent-Range: bytes 3-5/6\r\nConnection: close\r\n\r\n456").into_bytes();
                }
            }
            b"HTTP/1.1 200 OK\r\nETag: \"v2\"\r\nContent-Length: 6\r\n\r\n123456".to_vec()
        });
        let dir = temp_dir(case);
        let (d, e) = interrupted_download(&dir, &base).await;
        d.clone()
            .resume(e.id.clone(), request(&base))
            .await
            .unwrap();
        wait_for(&d, &e.id, DownloadState::Done).await;
        assert_eq!(std::fs::read(&e.path).unwrap(), b"123456", "{case}");
        let seen = seen.lock().unwrap();
        assert_eq!(
            seen[1].header("range"),
            (old == V1).then_some("bytes=3-"),
            "{case}"
        );
        assert_eq!(
            seen[1].header("if-range"),
            (old == V1).then_some("\"v1\""),
            "{case}"
        );
        assert_eq!(
            seen.len(),
            if partial_tag.is_some() { 3 } else { 2 },
            "{case}"
        );
        if partial_tag.is_some() {
            assert_eq!(seen[2].header("range"), None);
            assert_eq!(seen[2].header("if-range"), None);
        }
        std::fs::remove_dir_all(dir).unwrap();
    }
}

#[tokio::test]
async fn legacy_partial_is_preserved_until_the_new_response_is_validated() {
    let (base, seen) = serve_raw(Box::new(|_| {
        // No MIME or size. The error document spans transfer chunks.
        b"HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n1\r\n<\r\n5\r\nhtml>\r\n0\r\n\r\n".to_vec()
    }));
    let dir = temp_dir("legacy-prefix");
    let (d, e) = held_download(&dir, &base).await;
    let part = format!("{}.part", e.path);
    std::fs::write(&part, b"old").unwrap();
    d.clone().set_playing(false).await;
    wait_for(&d, &e.id, DownloadState::Failed).await;
    assert_eq!(seen.lock().unwrap()[0].header("range"), None);
    assert_eq!(std::fs::read(&part).unwrap(), b"old");
    assert!(!std::path::Path::new(&e.path).exists());
    std::fs::remove_dir_all(dir).unwrap();
}

#[tokio::test]
async fn unknown_size_rejects_error_documents_but_accepts_binary_media() {
    use DownloadState::{Done, Failed};
    const MP4: &[u8] = b"\0\0\0\x18ftypisom";
    const BINARY: &str = "application/octet-stream";
    for (case, mime, payload, state) in [
        (
            "html",
            "text/html; charset=utf-8",
            b"<html>retry</html>".as_slice(),
            Failed,
        ),
        ("problem", "application/problem+json", b"{}", Failed),
        (
            "generic-html",
            BINARY,
            b"\xef\xbb\xbf\r\n <!DOCTYPE html>",
            Failed,
        ),
        ("mislabeled", "video/mp4", b" {\"error\":403}", Failed),
        ("binary", BINARY, MP4, Done),
        ("mkv", "video/x-matroska", b"\x1a\x45\xdf\xa3", Done),
        ("video", "video/mp4", MP4, Done),
    ] {
        let (base, _) = serve_raw(Box::new(move |_| {
            let mut data = format!(
                "HTTP/1.1 200 OK\r\nContent-Type: {mime}\r\nContent-Length: {}\r\n\r\n",
                payload.len()
            )
            .into_bytes();
            data.extend_from_slice(payload);
            data
        }));
        let dir = temp_dir(case);
        let d = Downloads::new(Store::in_memory().unwrap(), dir.clone()).unwrap();
        let mut media = source(case);
        media.size = None;
        let e = d
            .clone()
            .add(
                "srv".into(),
                "acc".into(),
                item(case),
                media,
                request(&base),
            )
            .await
            .unwrap();
        wait_for(&d, &e.id, state).await;
        let playable = d.playable("srv".into(), case.into(), "acc".into(), None);
        assert_eq!(playable.is_some(), state == DownloadState::Done, "{case}");
        assert!(
            !std::path::Path::new(&format!("{}.part", e.path)).exists(),
            "{case}"
        );
        if state == DownloadState::Done {
            assert_eq!(std::fs::read(e.path).unwrap(), payload);
        } else {
            assert!(!std::path::Path::new(&e.path).exists());
            assert_eq!(d.entries().unwrap()[0].received, 0);
        }
        std::fs::remove_dir_all(dir).unwrap();
    }
}

#[tokio::test]
async fn bad_responses_never_extend_or_publish_a_prefix() {
    for (case, response) in [
        (
            "offset",
            "206 Partial\r\nContent-Range: bytes 2-5/6\r\nContent-Length: 4\r\n\r\ncdef",
        ),
        ("missing", "206 Partial\r\nContent-Length: 3\r\n\r\ndef"),
        (
            "conflict",
            "206 Partial\r\nContent-Range: bytes 3-5/6\r\nContent-Range: bytes 2-4/6\r\nContent-Length: 3\r\n\r\ndef",
        ),
        (
            "changed",
            "206 Partial\r\nContent-Range: bytes 3-6/7\r\nContent-Length: 4\r\n\r\ndefg",
        ),
        (
            "overflow",
            "206 Partial\r\nContent-Range: bytes 3-9223372036854775807/6\r\nContent-Length: 3\r\n\r\ndef",
        ),
        (
            "short",
            "206 Partial\r\nContent-Range: bytes 3-5/6\r\nContent-Length: 2\r\n\r\nde",
        ),
        ("empty", "204 Empty\r\n\r\n"),
        ("truncated", "200 OK\r\nContent-Length: 2\r\n\r\nde"),
        ("login", "200 OK\r\nContent-Length: 6\r\n\r\n<html>"),
    ] {
        let (base, _) = interrupt_then(V1, move |_| {
            let (status, rest) = response.split_once("\r\n").unwrap();
            format!("HTTP/1.1 {status}\r\n{V1}{rest}").into_bytes()
        });
        let dir = temp_dir(case);
        let (d, e) = interrupted_download(&dir, &base).await;
        let part = format!("{}.part", e.path);
        d.clone()
            .resume(e.id.clone(), request(&base))
            .await
            .unwrap();
        wait_for(&d, &e.id, DownloadState::Failed).await;
        assert_eq!(std::fs::read(part).unwrap(), b"abc", "{case}");
        assert!(!std::path::Path::new(&e.path).exists(), "{case}");
        let error = d.entries().unwrap().remove(0).error.unwrap();
        assert!(
            error.contains("HTTP") && !error.contains("hidden"),
            "{error}"
        );
        std::fs::remove_dir_all(&dir).unwrap();
    }
}

#[tokio::test]
async fn equal_length_416_restarts_without_publishing_stale_bytes() {
    let (base, seen) = interrupt_then(V1, |s| {
        if s.header("range").is_some() {
            b"HTTP/1.1 416 X\r\nConnection: close\r\nContent-Range: bytes */6\r\nContent-Length: 0\r\n\r\n".to_vec()
        } else {
            b"HTTP/1.1 200 OK\r\nContent-Length: 6\r\n\r\nabcdef".to_vec()
        }
    });
    let dir = temp_dir("stale");
    let (d, e) = interrupted_download(&dir, &base).await;
    d.clone().set_playing(true).await;
    d.clone()
        .resume(e.id.clone(), request(&base))
        .await
        .unwrap();
    std::fs::write(format!("{}.part", e.path), b"OLDOLD").unwrap();
    // The host polls on its own thread. Use the same Tokio adapter as the
    // generated UniFFI method; the worker must outlive this caller.
    let host = d.clone();
    std::thread::spawn(move || {
        use std::future::Future;
        use std::task::{Context, Waker};
        assert!(tokio::runtime::Handle::try_current().is_err());
        let release = uniffi::deps::async_compat::Compat::new(host.set_playing(false));
        assert!(std::pin::pin!(release)
            .poll(&mut Context::from_waker(Waker::noop()))
            .is_ready());
    })
    .join()
    .unwrap();
    wait_for(&d, &e.id, DownloadState::Done).await;
    assert_eq!(std::fs::read(e.path).unwrap(), b"abcdef");
    assert_eq!(seen.lock().unwrap().len(), 3);
    std::fs::remove_dir_all(&dir).unwrap();
}

#[tokio::test]
async fn a_stalled_request_cannot_block_or_overwrite_a_replacement() {
    let (release, blocked) = std::sync::mpsc::channel::<()>();
    let blocked = Mutex::new(blocked);
    let connected = Arc::new(tokio::sync::Notify::new());
    let signal = connected.clone();
    let (old, _) = serve_raw(Box::new(move |_| {
        signal.notify_one();
        let _ = blocked
            .lock()
            .unwrap()
            .recv_timeout(Duration::from_secs(10));
        b"HTTP/1.1 200 OK\r\nContent-Length: 6\r\n\r\nOLDOLD".to_vec()
    }));
    let (base, seen) = serve_raw(Box::new(|_| {
        b"HTTP/1.1 200 OK\r\nContent-Length: 6\r\n\r\nNEWNEW".to_vec()
    }));
    let dir = temp_dir("replace");
    let (d, e) = held_download(&dir, &old).await;
    d.clone().set_playing(false).await;
    tokio::time::timeout(Duration::from_secs(2), connected.notified())
        .await
        .unwrap();
    d.remove(e.id.clone()).unwrap();
    let new = d
        .clone()
        .add(e.server_id, e.account, e.item, e.source, request(&base))
        .await
        .unwrap();
    wait_for(&d, &new.id, DownloadState::Done).await;
    release.send(()).unwrap();
    assert_eq!(std::fs::read(new.path).unwrap(), b"NEWNEW");
    assert_eq!(seen.lock().unwrap().len(), 1);
    std::fs::remove_dir_all(&dir).unwrap();
}

#[tokio::test]
async fn interrupted_body_never_publishes_and_the_queue_keeps_moving() {
    let (base, _) = serve_raw(Box::new(|_| {
        b"HTTP/1.1 200 OK\r\nContent-Length: 6\r\nConnection: close\r\n\r\nabc".to_vec()
    }));
    let (complete, _) = serve_raw(Box::new(|_| {
        b"HTTP/1.1 200 OK\r\nContent-Length: 6\r\n\r\nabcdef".to_vec()
    }));
    let dir = temp_dir("interrupted");
    let (d, e) = held_download(&dir, &base).await;
    let next = d
        .clone()
        .add(
            "srv".into(),
            "other".into(),
            e.item.clone(),
            e.source.clone(),
            request(&complete),
        )
        .await
        .unwrap();
    assert_ne!(e.path, next.path);
    d.clone().set_playing(false).await;
    wait_for(&d, &e.id, DownloadState::Failed).await;
    wait_for(&d, &next.id, DownloadState::Done).await;
    assert!(!std::path::Path::new(&e.path).exists());
    assert_eq!(std::fs::read(&next.path).unwrap(), b"abcdef");
    std::fs::write(&next.path, b"abc").unwrap();
    assert!(d
        .playable("srv".into(), "test".into(), "other".into(), None)
        .is_none());
    std::fs::remove_dir_all(&dir).unwrap();
}

#[tokio::test]
async fn invalid_download_identity_and_range_are_rejected_before_enqueue() {
    let dir = temp_dir("invalid");
    let d = Downloads::new(Store::in_memory().unwrap(), dir.clone()).unwrap();
    let mut req = request("http://127.0.0.1");
    let error = d
        .clone()
        .add(
            "srv".into(),
            "acc".into(),
            item("a"),
            source("b"),
            req.clone(),
        )
        .await
        .unwrap_err();
    assert!(matches!(error, viora_engine::Error::InvalidArgument(_)));
    req.headers.push(Header {
        name: "RANGE".into(),
        value: "bytes=7-".into(),
    });
    let error = d
        .clone()
        .add("srv".into(), "acc".into(), item("a"), source("a"), req)
        .await
        .unwrap_err();
    assert!(matches!(error, viora_engine::Error::InvalidArgument(_)));
    assert!(d.entries().unwrap().is_empty());
    std::fs::remove_dir_all(&dir).unwrap();
}

#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn simultaneous_adds_claim_one_file_and_send_one_request() {
    let (base, seen) = serve_raw(Box::new(|_| {
        b"HTTP/1.1 200 OK\r\nContent-Length: 6\r\n\r\nabcdef".to_vec()
    }));
    let dir = temp_dir("claim");
    let d = Downloads::new(Store::in_memory().unwrap(), dir.clone()).unwrap();
    let gate = Arc::new(tokio::sync::Barrier::new(16));
    let mut jobs = Vec::new();
    for _ in 0..16 {
        let (d, gate, req) = (d.clone(), gate.clone(), request(&base));
        jobs.push(tokio::spawn(async move {
            let mut media = source("one");
            media.size = Some(6);
            gate.wait().await;
            d.add("srv".into(), "acc".into(), item("one"), media, req)
                .await
                .unwrap()
        }));
    }
    for job in jobs {
        assert_eq!(job.await.unwrap().id, "acc/one/m1");
    }
    wait_for(&d, "acc/one/m1", DownloadState::Done).await;
    assert_eq!(d.entries().unwrap().len(), 1);
    assert_eq!(seen.lock().unwrap().len(), 1);
    std::fs::remove_dir_all(&dir).unwrap();
}

#[tokio::test]
async fn signed_in_download_queues_measured_completion_and_keeps_history_after_ack() {
    use viora_engine::ffi::ServerAccount;
    use viora_engine::models::{ReportKind, ServerKind};
    use viora_engine::store::account_scope;

    let dir = temp_dir("signed-in");
    std::fs::create_dir_all(&dir).unwrap();
    let path = format!("{dir}/store.sqlite");
    let store = Store::open(path.clone()).unwrap();
    let db = rusqlite::Connection::open(path).unwrap();
    let owner = account_scope(
        "srv".into(),
        ServerKind::Jellyfin,
        "me".into(),
        Some("u".into()),
    );
    let account = ServerAccount::new(
        ServerKind::Jellyfin,
        "http://127.0.0.1:1".into(),
        "me".into(),
        common::identity(),
    )
    .unwrap();
    account.restore("u".into(), "token".into()).await.unwrap();
    let id = format!("{owner}/movie/m1");
    let mut src = source("movie");
    src.runtime_ms = Some(120_000);
    db.execute(
        "INSERT INTO downloads(id,server_id,account,item,source,path,state,received,total,position_ms,played,added_ms)
         VALUES(?1,'srv',?2,?3,?4,'file','done',8,8,0,0,0)",
        rusqlite::params![id, owner, serde_json::to_string(&item("movie")).unwrap(), serde_json::to_string(&src).unwrap()],
    ).unwrap();
    let run = store
        .clone()
        .open_playback(
            "srv".into(),
            owner.clone(),
            Some(account),
            src,
            None,
            Some(id),
        )
        .unwrap();
    assert!(run.record(ReportKind::Start, 0, false, false).unwrap());
    assert!(run
        .record(ReportKind::Progress, 45_000, true, false)
        .unwrap());
    assert!(run.record_stop(90_000, false, Some(100_000)).unwrap());
    let pending = store.pending_reports().unwrap();
    assert_eq!(pending.len(), 1);
    assert_eq!(pending[0].position_ms, 100_000);
    assert!(pending[0].play_session_id.is_some());
    // Simulate successful delivery without requiring a listening socket.
    db.execute("DELETE FROM pending_reports WHERE account=?1", [&owner])
        .unwrap();
    let saved = store
        .local_play(owner, "movie".into(), None)
        .unwrap()
        .unwrap();
    assert!(saved.played);
    assert_eq!(saved.position_ms, 0);
    drop(run);
    drop(db);
    drop(store);
    std::fs::remove_dir_all(dir).unwrap();
}

#[tokio::test]
async fn download_lookup_isolates_unrelated_bad_rows_and_slash_delimited_ids() {
    let dir = temp_dir("copies");
    std::fs::create_dir_all(&dir).unwrap();
    let path = format!("{dir}/store.sqlite");
    let store = Store::open(path.clone()).unwrap();
    let d = Downloads::new(store.clone(), dir.clone()).unwrap();
    let db = rusqlite::Connection::open(&path).unwrap();
    let file = format!("{dir}/done.mp4");
    std::fs::write(&file, [0u8; 8]).unwrap();
    for (i, (id, version)) in [
        ("movie/part", "sd"),
        ("movie", "hd"),
        ("movie", "sd"),
        ("unrelated", "bad"),
    ]
    .iter()
    .enumerate()
    {
        let mut src = source(id);
        src.id = version.to_string();
        let json = if *version == "bad" {
            "broken".into()
        } else {
            serde_json::to_string(&item(id)).unwrap()
        };
        db.execute(
            "INSERT INTO downloads(id,server_id,account,item,source,path,state,received,total,position_ms,played,added_ms)
             VALUES(?1,'srv','acc',?2,?3,?4,'done',8,8,0,0,?5)",
            rusqlite::params![
                format!("acc/{id}/{version}"),json,serde_json::to_string(&src).unwrap(),file,i as i64
            ]
        ).unwrap();
    }
    let find = |v: &str| {
        d.find("srv".into(), "movie".into(), "acc".into(), Some(v.into()))
            .unwrap()
    };
    let entry = find("sd");
    assert_eq!(entry.id, "acc/movie/sd");
    let run = store
        .clone()
        .open_playback(
            "srv".into(),
            "acc".into(),
            None,
            entry.source,
            None,
            Some(entry.id),
        )
        .unwrap();
    run.record_stop(90_000, false, Some(100_000)).unwrap();
    assert!(find("sd").played);
    assert!(!find("hd").played);
    assert_eq!(find("absent").id, "acc/movie/hd");
    assert_eq!(
        d.playable("srv".into(), "movie".into(), "acc".into(), None)
            .unwrap()
            .id,
        "acc/movie/hd"
    );
    assert!(d
        .playable(
            "srv".into(),
            "movie".into(),
            "acc".into(),
            Some("missing".into())
        )
        .is_none());
    d.record_progress("srv".into(), "movie".into(), "acc".into(), 123, false)
        .unwrap();
    assert_eq!(find("sd").position_ms, 123);
    assert_eq!(
        d.find("srv".into(), "movie/part".into(), "acc".into(), None)
            .unwrap()
            .position_ms,
        0
    );
    drop(run);
    drop(db);
    drop(d);
    drop(store);
    std::fs::remove_dir_all(dir).unwrap();
}

#[tokio::test]
async fn live_progress_needs_no_queue_reload_and_can_reenter_the_listener() {
    struct Progress(
        std::sync::Weak<Downloads>,
        Mutex<Vec<(String, i64, Option<i64>)>>,
    );
    impl viora_engine::downloads::DownloadListener for Progress {
        fn changed(&self) {}
        fn progress(&self, id: String, added_ms: i64, seq: u64, received: i64, total: Option<i64>) {
            let queue = self.0.upgrade().unwrap();
            let active = &queue.entries().unwrap()[0];
            assert_eq!(active.added_ms, added_ms);
            assert!(seq > 0);
            assert_eq!(active.progress_seq, seq);
            assert_eq!(active.received, received);
            queue.set_listener(None);
            self.1.lock().unwrap().push((id, received, total));
        }
    }
    let (base, _) = file_server();
    let dir = temp_dir("deltas");
    let queue = Downloads::new(Store::in_memory().unwrap(), dir.clone()).unwrap();
    let events = Arc::new(Progress(Arc::downgrade(&queue), Mutex::default()));
    queue.set_listener(Some(events.clone()));
    queue.set_speed_limit(3);
    let row = queue
        .clone()
        .add(
            "srv".into(),
            "acc".into(),
            item("a"),
            source("a"),
            request(&base),
        )
        .await
        .unwrap();
    wait_for(&queue, &row.id, DownloadState::Done).await;
    let events = events.1.lock().unwrap();
    assert_eq!(events.len(), 1);
    assert_eq!(events[0].0, row.id);
    assert!(events[0].1 > 0 && events[0].1 <= SIZE as i64);
    assert_eq!(events[0].2, Some(SIZE as i64));
    std::fs::remove_dir_all(dir).unwrap();
}

#[tokio::test]
async fn stale_cancel_cannot_delete_a_replacement_or_finished_file() {
    let (base, _) = serve_raw(Box::new(|_| {
        b"HTTP/1.1 200 OK\r\nContent-Length: 6\r\n\r\nabcdef".to_vec()
    }));
    let dir = temp_dir("stale-delete");
    let (queue, old) = held_download(&dir, &base).await;
    assert!(queue
        .remove_if_current(old.id.clone(), old.added_ms, old.state)
        .unwrap());
    let new = queue
        .clone()
        .add(
            old.server_id,
            old.account,
            old.item,
            old.source,
            request(&base),
        )
        .await
        .unwrap();
    assert_eq!(new.id, old.id);
    assert!(new.added_ms > old.added_ms);
    assert!(!queue
        .remove_if_current(old.id, old.added_ms, old.state)
        .unwrap());
    queue.clone().set_playing(false).await;
    let active = queue.entries().unwrap().pop().unwrap();
    assert_eq!(active.state, DownloadState::Downloading);
    wait_for(&queue, &new.id, DownloadState::Done).await;
    assert!(!queue
        .remove_if_current(active.id, active.added_ms, active.state)
        .unwrap());
    assert_eq!(std::fs::read(&new.path).unwrap(), b"abcdef");
    assert!(queue
        .remove_if_current(new.id.clone(), new.added_ms, DownloadState::Done)
        .unwrap());
    assert!(!queue
        .remove_if_current(new.id, new.added_ms, DownloadState::Done)
        .unwrap());
    assert!(!std::path::Path::new(&new.path).exists());
    std::fs::remove_dir_all(dir).unwrap();
}

async fn settled(queue: &Downloads) -> viora_engine::downloads::DownloadEntry {
    use viora_engine::downloads::AttachmentState;
    for _ in 0..200 {
        let row = queue.entries().unwrap().pop().unwrap();
        if !row.attachments.is_empty()
            && row
                .attachments
                .iter()
                .all(|a| a.state != AttachmentState::Pending)
        {
            return row;
        }
        tokio::time::sleep(Duration::from_millis(25)).await;
    }
    panic!("attachments never settled: {:?}", queue.entries().unwrap());
}

#[tokio::test(flavor = "multi_thread")]
async fn attachments_play_offline_repair_only_failed_roles_and_remove_only_owned_files() {
    use viora_engine::danmaku::{DanmakuColorMode, DanmakuConfig, DanmakuConvert};
    use viora_engine::downloads::{AttachmentRole::*, AttachmentState::*, DownloadSelection};
    let dir = temp_dir("attachments");
    let db = format!("{dir}.db");
    let (video, video_hits) = serve_raw(Box::new(|_| {
        b"HTTP/1.1 200 OK\r\nContent-Length: 6\r\n\r\nabcdef".to_vec()
    }));
    let (bad, _) = common::serve(Box::new(|_| (503, "unavailable".into())));
    let (sub, sub_hits) = common::serve(Box::new(|r| {
        if r.header("x-token") == Some("secret") {
            (200, "1\n00:00:00,000 --> 00:00:01,000\nHello\n".into())
        } else {
            (401, String::new())
        }
    }));
    let (comments, comment_hits) = common::serve(Box::new(|r| {
        if r.target.starts_with("/private/api/v2/match") {
            (200, r#"{"isMatched":true,"matches":[{"episodeId":77,"animeId":7,"animeTitle":"Film","episodeTitle":"movie"}]}"#.into())
        } else if r.target.starts_with("/private/api/v2/comment/77") {
            (
                200,
                r#"{"comments":[{"p":"1.5,1,16777215","m":"开场"}]}"#.into(),
            )
        } else {
            (404, "{}".into())
        }
    }));
    let config = DanmakuConfig {
        servers: vec![format!("{comments}/private/")],
        use_builtin: false,
        convert: DanmakuConvert::None,
        color_mode: DanmakuColorMode::None,
        block_words: String::new(),
        search_block_words: String::new(),
        max_count: 0,
    };
    let store = Store::open(db.clone()).unwrap();
    let queue = Downloads::new(store.clone(), dir.clone()).unwrap();
    let mut src = source("movie");
    src.size = Some(6);
    src.stream_key = Some(format!("{video}/stream?token=secret"));
    let mut second = src.streams[0].clone();
    second.index = 4;
    second.language = Some("en".into());
    src.streams.push(second);
    let row = queue
        .clone()
        .add(
            "srv".into(),
            "acc".into(),
            item("movie"),
            src.clone(),
            request(&video),
        )
        .await
        .unwrap();
    let id = row.id;
    let added = row.added_ms;
    assert!(queue
        .clone()
        .save_attachments(
            id.clone(),
            added,
            src.clone(),
            vec![],
            Some(DownloadSelection {
                primary: Some(0),
                secondary: Some(0),
                danmaku: false
            }),
            None
        )
        .await
        .is_err());
    queue
        .clone()
        .save_attachments(
            id.clone(),
            added,
            src.clone(),
            vec![Some(request(&bad)), Some(request(&sub))],
            Some(DownloadSelection {
                primary: Some(0),
                secondary: Some(1),
                danmaku: true,
            }),
            Some(config.clone()),
        )
        .await
        .unwrap();
    wait_for(&queue, &id, DownloadState::Done).await;
    let saved = settled(&queue).await;
    let statuses = |row: &viora_engine::downloads::DownloadEntry| {
        row.attachments
            .iter()
            .map(|a| (a.role, a.state))
            .collect::<Vec<_>>()
    };
    assert_eq!(
        statuses(&saved),
        [(Primary, Failed), (Secondary, Ready), (Danmaku, Ready)],
        "{:?}",
        saved.attachments
    );
    let second_path = saved.attachments[1].local_path.clone().unwrap();
    let comment_path = saved.attachments[2].local_path.clone().unwrap();
    drop(queue);
    drop(store);
    let db_conn = rusqlite::Connection::open(&db).unwrap();
    let fields: String = db_conn
        .query_row("SELECT source || attachments FROM downloads", [], |r| {
            r.get(0)
        })
        .unwrap();
    assert!(!["api_key", "secret", "127.0.0.1", "/private/", "hidden"]
        .iter()
        .any(|s| fields.contains(s)));
    drop(db_conn);
    let store = Store::open(db.clone()).unwrap();
    let queue = Downloads::new(store.clone(), dir.clone()).unwrap();
    let offline = || {
        queue
            .playable(
                "srv".into(),
                "movie".into(),
                "acc".into(),
                Some("m1".into()),
            )
            .unwrap()
    };
    assert_eq!(std::fs::read(offline().path).unwrap(), b"abcdef");
    let track = store
        .clone()
        .download_comments(id.clone(), added)
        .await
        .unwrap();
    assert_eq!(track.comments.len(), 1);
    assert_eq!(comment_hits.lock().unwrap().len(), 2);
    src.streams.reverse();
    let repair = || {
        queue.clone().save_attachments(
            id.clone(),
            added,
            src.clone(),
            vec![Some(request(&bad)), Some(request(&sub))],
            None,
            Some(config.clone()),
        )
    };
    repair().await.unwrap();
    let fixed = settled(&queue).await;
    assert_eq!(
        statuses(&fixed),
        [(Primary, Ready), (Secondary, Ready), (Danmaku, Ready)]
    );
    assert_eq!(sub_hits.lock().unwrap().len(), 2);
    assert_eq!(comment_hits.lock().unwrap().len(), 2);
    assert_eq!(fixed.attachments[1].local_path, Some(second_path.clone()));
    let original = fixed.attachments[0].local_path.clone().unwrap();
    std::fs::write(&original, b"user replacement").unwrap();
    std::fs::write(&comment_path, b"user comments").unwrap();
    assert_eq!(offline().attachments[0].state, Failed);
    assert!(store
        .clone()
        .download_comments(id.clone(), added)
        .await
        .is_none());
    assert_eq!(
        statuses(&settled(&queue).await),
        [(Primary, Failed), (Secondary, Ready), (Danmaku, Failed)]
    );
    repair().await.unwrap();
    let next = settled(&queue).await;
    assert!(next.attachments.iter().all(|a| a.state == Ready));
    assert_ne!(
        next.attachments[0].local_path.as_deref(),
        Some(original.as_str())
    );
    assert_eq!(video_hits.lock().unwrap().len(), 1);
    queue.remove(id.clone()).unwrap();
    assert!(next
        .attachments
        .iter()
        .all(|a| !std::path::Path::new(a.local_path.as_ref().unwrap()).exists()));
    assert_eq!(std::fs::read(original).unwrap(), b"user replacement");
    assert_eq!(std::fs::read(comment_path).unwrap(), b"user comments");
    assert!(repair().await.is_err());
    std::fs::remove_dir_all(dir).unwrap();
}

#[tokio::test(flavor = "multi_thread")]
async fn batch_add_cannot_resume_or_duplicate_an_existing_item_even_with_a_new_version() {
    let dir = temp_dir("batch");
    let base = "http://127.0.0.1:1";
    let (q, e) = held_download(&dir, base).await;
    q.pause(e.id.clone());
    let insert = |id: &str, version: &str| {
        let mut src = source(id);
        src.id = version.to_string();
        q.clone()
            .add_new("srv".into(), "acc".into(), item(id), src, request(base))
    };
    assert!(!insert("test", "m1").await.unwrap());
    assert!(!insert("test", "other").await.unwrap());
    assert_eq!(q.entries().unwrap()[0].state, DownloadState::Paused);
    let (a, b) = tokio::join!(
        tokio::spawn(insert("next", "v1")),
        tokio::spawn(insert("next", "v2"))
    );
    assert_ne!(a.unwrap().unwrap(), b.unwrap().unwrap());
    assert_eq!(q.entries().unwrap().len(), 2);
    std::fs::remove_dir_all(dir).unwrap();
}
