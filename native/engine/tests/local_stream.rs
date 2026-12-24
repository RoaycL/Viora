//! The loopback relay adds the stream's headers and passes ranges both ways.
mod common;

use std::io::{Read, Write};
use std::net::TcpStream;

use viora_engine::local_stream::local_stream;
use viora_engine::models::{Header, PlaybackRequest};

fn get(url: &str, extra: &str) -> String {
    let rest = url.strip_prefix("http://").unwrap();
    let (host, path) = rest.split_once('/').unwrap();
    let mut s = TcpStream::connect(host).unwrap();
    write!(s, "GET /{path} HTTP/1.1\r\nHost: {host}\r\n{extra}\r\n").unwrap();
    let mut out = String::new();
    s.read_to_string(&mut out).unwrap();
    out
}

#[tokio::test(flavor = "multi_thread")]
async fn relay_adds_headers_and_passes_ranges() {
    let (base, log) = common::serve_raw(Box::new(|seen| {
        if seen.header("Authorization") != Some("tok") {
            return b"HTTP/1.1 401 X\r\nContent-Length: 0\r\nConnection: close\r\n\r\n".to_vec();
        }
        match seen.header("Range") {
            Some("bytes=4-") => b"HTTP/1.1 206 Partial\r\nContent-Type: video/mp4\r\nContent-Range: bytes 4-9/10\r\nContent-Length: 6\r\nX-Secret: s\r\nConnection: close\r\n\r\n456789".to_vec(),
            _ => b"HTTP/1.1 200 OK\r\nContent-Type: video/mp4\r\nAccept-Ranges: bytes\r\nContent-Length: 10\r\nConnection: close\r\n\r\n0123456789".to_vec(),
        }
    }));
    let request = PlaybackRequest {
        url: format!("{base}/v/api/v1/media/range/abc.mkv"),
        headers: vec![Header {
            name: "Authorization".into(),
            value: "tok".into(),
        }],
    };
    let stream = local_stream(request, common::identity()).await.unwrap();
    let url = stream.url();
    assert!(
        url.starts_with("http://127.0.0.1:") && url.ends_with("/abc.mkv"),
        "{url}"
    );
    assert!(!url.contains("tok"));

    let u = url.clone();
    let whole = tokio::task::spawn_blocking(move || get(&u, ""))
        .await
        .unwrap();
    assert!(whole.starts_with("HTTP/1.1 200"), "{whole}");
    assert!(whole.contains("accept-ranges: bytes") && whole.ends_with("0123456789"));

    let u = url.clone();
    let part = tokio::task::spawn_blocking(move || get(&u, "Range: bytes=4-\r\n"))
        .await
        .unwrap();
    assert!(
        part.starts_with("HTTP/1.1 206") && part.contains("content-range: bytes 4-9/10"),
        "{part}"
    );
    assert!(part.ends_with("456789") && !part.to_lowercase().contains("x-secret"));

    // Another path on the same port is refused and never reaches the server.
    let wrong = url.rsplit_once(':').unwrap().0.to_owned()
        + ":"
        + url.split(':').nth(2).unwrap().split('/').next().unwrap()
        + "/guess/abc.mkv";
    let before = log.lock().unwrap().len();
    let refused = tokio::task::spawn_blocking(move || get(&wrong, ""))
        .await
        .unwrap();
    assert!(refused.starts_with("HTTP/1.1 404"), "{refused}");
    assert_eq!(log.lock().unwrap().len(), before);

    stream.close();
}

#[tokio::test]
async fn no_headers_means_the_stream_url_itself() {
    let request = PlaybackRequest {
        url: "http://h/Videos/1/stream.mp4?api_key=k".into(),
        headers: vec![],
    };
    assert_eq!(
        local_stream(request, common::identity())
            .await
            .unwrap()
            .url(),
        "http://h/Videos/1/stream.mp4?api_key=k"
    );
}
