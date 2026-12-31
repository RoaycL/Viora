//! Shared fixtures for the native engine tests.
#![allow(dead_code)]
use std::io::{BufRead, BufReader, Read, Write};
use std::net::TcpListener;
use std::sync::{Arc, Mutex};
use std::thread;

use viora_engine::ClientIdentity;

/// Recreate the previous on-disk layout without discarding the fixture data.
pub fn older_schema(db: &rusqlite::Connection, version: u32) {
    assert!((7..=9).contains(&version));
    db.execute_batch(
        "ALTER TABLE downloads DROP COLUMN attachments;
         ALTER TABLE play_history DROP COLUMN played;
         DROP INDEX index_items_original;
         ALTER TABLE index_items DROP COLUMN original_norm;
         DROP INDEX index_items_search;
         DROP INDEX index_items_initials;
         DROP INDEX index_items_tmdb;
         DROP INDEX index_items_imdb;
         DROP INDEX index_items_tvdb;
         CREATE INDEX index_items_tmdb ON index_items (tmdb);
         CREATE INDEX index_items_imdb ON index_items (imdb);
         CREATE INDEX index_items_tvdb ON index_items (tvdb);",
    )
    .unwrap();
    if version < 9 {
        db.execute_batch(
            "ALTER TABLE pending_reports DROP COLUMN revision;
             ALTER TABLE pending_reports DROP COLUMN duration_ms;
             ALTER TABLE pending_reports DROP COLUMN ended;
             ALTER TABLE play_history DROP COLUMN resume_ms;",
        )
        .unwrap();
    }
    if version < 8 {
        db.execute_batch("ALTER TABLE index_accounts DROP COLUMN sync_id")
            .unwrap();
    }
    db.pragma_update(None, "user_version", version).unwrap();
}

#[derive(Clone, Debug)]
pub struct Seen {
    pub method: String,
    pub target: String,
    pub headers: Vec<(String, String)>,
    pub body: String,
}

impl Seen {
    pub fn header(&self, name: &str) -> Option<&str> {
        self.headers
            .iter()
            .find(|(k, _)| k.eq_ignore_ascii_case(name))
            .map(|(_, v)| v.as_str())
    }
}

pub type Handler = dyn Fn(&Seen) -> (u16, String) + Send + Sync;
pub type RawHandler = dyn Fn(&Seen) -> Vec<u8> + Send + Sync;

/// Serves each connection once and closes it. Returns base URL and the log.
pub fn serve(handler: Box<Handler>) -> (String, Arc<Mutex<Vec<Seen>>>) {
    serve_raw(Box::new(move |seen| {
        let (status, payload) = handler(seen);
        format!(
            "HTTP/1.1 {status} X\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{payload}",
            payload.len()
        )
        .into_bytes()
    }))
}

/// Like `serve`, but the handler writes the raw response bytes (or none,
/// to drop the connection), for broken-network tests.
pub fn serve_raw(handler: Box<RawHandler>) -> (String, Arc<Mutex<Vec<Seen>>>) {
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
            let response = handler(&seen);
            seen_log.lock().unwrap().push(seen);
            let _ = stream.write_all(&response);
        }
    });
    (base, log)
}

pub fn identity() -> ClientIdentity {
    ClientIdentity::new("install", "Test TV", "0.18.0")
}

pub fn query(target: &str, key: &str) -> Option<String> {
    let url = url::Url::parse(&format!("http://x{target}")).unwrap();
    url.query_pairs()
        .find(|(k, _)| k == key)
        .map(|(_, v)| v.into_owned())
}

/// A movie with only an id and a poster tag (image tests).
pub fn poster_item(id: &str, tag: Option<&str>) -> viora_engine::models::MediaItem {
    viora_engine::models::MediaItem {
        id: id.into(),
        name: "M".into(),
        original_title: None,
        kind: viora_engine::models::ItemKind::Movie,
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
        primary_image_tag: tag.map(Into::into),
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
