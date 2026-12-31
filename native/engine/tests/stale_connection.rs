//! A connection the server closes without answering (a reused keep-alive
//! connection a proxy already dropped) is retried once for reads, like the
//! stable app's `_request`. Loopback only.
mod common;

use std::io::{Read, Write};
use std::net::TcpListener;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::Arc;

use common::identity;
use viora_engine::emby::EmbyClient;
use viora_engine::models::ServerKind;
use viora_engine::Error;

fn server(drop_first: usize) -> (String, Arc<AtomicUsize>) {
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    let base = format!("http://{}", listener.local_addr().unwrap());
    let seen = Arc::new(AtomicUsize::new(0));
    let count = seen.clone();
    std::thread::spawn(move || {
        for stream in listener.incoming() {
            let mut stream = stream.unwrap();
            let mut buf = [0u8; 4096];
            let _ = stream.read(&mut buf);
            let n = count.fetch_add(1, Ordering::SeqCst);
            if n < drop_first {
                drop(stream); // closed without a reply
                continue;
            }
            let body = r#"{"Id":"srv","ServerName":"Home","Version":"10.10.3","ProductName":"Jellyfin Server"}"#;
            let _ = write!(
                stream,
                "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
                body.len()
            );
        }
    });
    (base, seen)
}

#[tokio::test]
async fn a_read_on_a_dropped_connection_is_retried_once() {
    let (base, seen) = server(1);
    let client = EmbyClient::new(ServerKind::Jellyfin, &base, "alice", identity()).unwrap();
    let info = client.public_info().await.unwrap();
    assert_eq!(info.server_id, "srv");
    assert_eq!(seen.load(Ordering::SeqCst), 2);
}

#[tokio::test]
async fn a_server_that_keeps_dropping_is_still_unreachable_after_one_retry() {
    let (base, seen) = server(usize::MAX);
    let client = EmbyClient::new(ServerKind::Jellyfin, &base, "alice", identity()).unwrap();
    let err = client.public_info().await.unwrap_err();
    assert!(matches!(err, Error::Transport(_)), "{err:?}");
    assert_eq!(seen.load(Ordering::SeqCst), 2);
}
