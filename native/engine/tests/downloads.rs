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
            "HTTP/1.1 {status}\r\nContent-Length: {}\r\nContent-Range: bytes {start}-{}/{SIZE}\r\nConnection: close\r\n\r\n",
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
    let store = Store::in_memory().unwrap();
    let d = Downloads::new(store.clone(), dir.clone()).unwrap();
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
    d.pause(e.id.clone());
    wait_for(&d, &e.id, DownloadState::Paused).await;
    // Let the worker wind down before the "restart".
    tokio::time::sleep(Duration::from_millis(300)).await;
    let part = std::fs::metadata(format!("{}.part", e.path)).unwrap().len();
    assert!(part > 0 && (part as usize) < SIZE, "partial: {part}");

    // A restart: the address is gone, so it waits for the host to resume.
    drop(d);
    let d = Downloads::new(store, dir.clone()).unwrap();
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
    d.remove(e.id.clone()).unwrap();
    assert!(!std::path::Path::new(&e.path).exists());
    assert!(d.entries().unwrap().is_empty());
    let _ = std::fs::remove_dir_all(&dir);
}
