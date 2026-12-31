//! The loopback relay adds the stream's headers and passes ranges both ways.
mod common;

use std::io::{Read, Write};
use std::net::TcpStream;
use std::time::Duration;

use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::{TcpListener, TcpStream as Socket};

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

    stream.stop();
}

#[tokio::test]
async fn stop_and_drop_cancel_only_their_own_active_transfers() {
    async fn read_head(socket: &mut Socket) {
        let mut head = Vec::new();
        while !head.ends_with(b"\r\n\r\n") {
            head.push(socket.read_u8().await.unwrap());
        }
    }

    async fn start(upstream: &TcpListener, url: String) -> (Socket, Socket) {
        let (host, path) = url
            .strip_prefix("http://")
            .unwrap()
            .split_once('/')
            .unwrap();
        let mut player = Socket::connect(host).await.unwrap();
        let request = format!("GET /{path} HTTP/1.1\r\nHost: {host}\r\n\r\n");
        player.write_all(request.as_bytes()).await.unwrap();
        let (mut source, _) = upstream.accept().await.unwrap();
        read_head(&mut source).await;
        // One byte must reach the player before we stop. Neither peer closes first.
        source
            .write_all(b"HTTP/1.1 200 OK\r\nContent-Length: 4096\r\n\r\nA")
            .await
            .unwrap();
        read_head(&mut player).await;
        assert_eq!(player.read_u8().await.unwrap(), b'A');
        (player, source)
    }

    async fn closed((player, source): (Socket, Socket)) {
        for mut socket in [player, source] {
            match socket.read(&mut [0]).await {
                Ok(0) => (),
                Err(e) if e.kind() == std::io::ErrorKind::ConnectionReset => (),
                other => panic!("expected closed relay connection, got {other:?}"),
            }
        }
    }

    tokio::time::timeout(Duration::from_secs(5), async {
        let upstream = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let request = PlaybackRequest {
            url: format!("http://{}/movie.mkv", upstream.local_addr().unwrap()),
            headers: vec![Header {
                name: "Authorization".into(),
                value: "tok".into(),
            }],
        };
        let old = local_stream(request.clone(), common::identity())
            .await
            .unwrap();
        let current = local_stream(request, common::identity()).await.unwrap();
        let a = start(&upstream, old.url()).await;
        let b = start(&upstream, old.url()).await;
        let (mut player, mut source) = start(&upstream, current.url()).await;
        old.stop();
        closed(a).await;
        closed(b).await;
        source.write_all(b"B").await.unwrap();
        assert_eq!(player.read_u8().await.unwrap(), b'B');
        drop(current);
        closed((player, source)).await;
    })
    .await
    .expect("stopping a stream must release both peers before the upstream timeout");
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

#[tokio::test(flavor = "multi_thread")]
async fn hls_playlists_and_segments_go_through_the_relay() {
    let (base, log) = common::serve_raw(Box::new(|seen| {
        if seen.header("Authorization") != Some("tok") {
            return b"HTTP/1.1 401 X\r\nContent-Length: 0\r\nConnection: close\r\n\r\n".to_vec();
        }
        let body = match seen.target.as_str() {
            "/v/api/v1/play/preset/abc/index.m3u8" => "#EXTM3U\n#EXT-X-MAP:URI=\"/v/api/v1/play/preset/abc/init.mp4\"\n#EXTINF:6,\nseg0.ts\n#EXTINF:6,\n/v/api/v1/play/preset/abc/seg1.ts?x=1\n",
            "/v/api/v1/play/preset/abc/seg0.ts" => "S0",
            "/v/api/v1/play/preset/abc/seg1.ts?x=1" => "S1",
            _ => return b"HTTP/1.1 404 X\r\nContent-Length: 0\r\nConnection: close\r\n\r\n".to_vec(),
        };
        let kind = if body.starts_with("#EXTM3U") {
            "application/vnd.apple.mpegurl"
        } else {
            "video/mp2t"
        };
        format!("HTTP/1.1 200 OK\r\nContent-Type: {kind}\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}", body.len()).into_bytes()
    }));
    let request = PlaybackRequest {
        url: format!("{base}/v/api/v1/play/preset/abc/index.m3u8"),
        headers: vec![Header {
            name: "Authorization".into(),
            value: "tok".into(),
        }],
    };
    let stream = local_stream(request, common::identity()).await.unwrap();
    let url = stream.url();
    let dir = url.rsplit_once('/').unwrap().0.to_owned();
    let u = url.clone();
    let list = tokio::task::spawn_blocking(move || get(&u, ""))
        .await
        .unwrap();
    let token_dir = dir
        .split_once("127.0.0.1:")
        .unwrap()
        .1
        .split_once('/')
        .unwrap()
        .1;
    assert!(
        list.contains(&format!(
            "\n/{token_dir}/_root/v/api/v1/play/preset/abc/seg0.ts\n"
        )),
        "{list}"
    );
    assert!(
        list.contains(&format!(
            "\n/{token_dir}/_root/v/api/v1/play/preset/abc/seg1.ts?x=1\n"
        )),
        "{list}"
    );
    assert!(
        list.contains(&format!(
            "URI=\"/{token_dir}/_root/v/api/v1/play/preset/abc/init.mp4\""
        )),
        "{list}"
    );

    let d = dir.clone();
    let s0 = tokio::task::spawn_blocking(move || get(&format!("{d}/seg0.ts"), ""))
        .await
        .unwrap();
    assert!(s0.ends_with("S0"), "{s0}");
    let d = dir.clone();
    let s1 = tokio::task::spawn_blocking(move || {
        get(
            &format!("{d}/_root/v/api/v1/play/preset/abc/seg1.ts?x=1"),
            "",
        )
    })
    .await
    .unwrap();
    assert!(s1.ends_with("S1"), "{s1}");
    // Climbing out of the token directory is refused before the server sees it.
    let before = log.lock().unwrap().len();
    let d = dir.clone();
    let out = tokio::task::spawn_blocking(move || get(&format!("{d}/../x"), ""))
        .await
        .unwrap();
    assert!(out.starts_with("HTTP/1.1 404"), "{out}");
    assert_eq!(log.lock().unwrap().len(), before);
    stream.stop();
}

#[tokio::test(flavor = "multi_thread")]
async fn every_playlist_resolves_media_against_its_final_url() {
    let (base, _) = common::serve_raw(Box::new(|seen| {
        assert_eq!(seen.header("Authorization"), Some("tok"));
        let body = match seen.target.as_str() {
            "/start.m3u8" => return b"HTTP/1.1 302 Found\r\nLocation: /show/s1/index.m3u8?master=1\r\nContent-Length: 0\r\nConnection: close\r\n\r\n".to_vec(),
            "/show/s1/index.m3u8?master=1" => "#EXTM3U\n#EXT-X-MEDIA:TYPE=AUDIO,URI=\"audio/a.m3u8?lang=zh\"\n#EXT-X-STREAM-INF:BANDWIDTH=300000\nvideo.m3u8\n",
            "/show/s1/video.m3u8" => return b"HTTP/1.1 302 Found\r\nLocation: /cuts/v/index.m3u8\r\nContent-Length: 0\r\nConnection: close\r\n\r\n".to_vec(),
            "/cuts/v/index.m3u8" => "#EXTM3U\n#EXT-X-MAP:URI=\"../init.mp4?v=1\"\n#EXTINF:6,\nseg.ts?x=a%2Fb&n=2\nhttps://cdn.example.org/elsewhere.ts\n",
            "/cuts/v/seg.ts?x=a%2Fb&n=2" => "video",
            "/cuts/init.mp4?v=1" => "init",
            "/show/s1/audio/a.m3u8?lang=zh" => "#EXTM3U\nsound.aac\n",
            "/show/s1/audio/sound.aac" => "audio",
            other => panic!("unexpected upstream request {other}"),
        };
        format!(
            "HTTP/1.1 200 OK\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
            body.len()
        )
        .into_bytes()
    }));
    let stream = local_stream(
        PlaybackRequest {
            url: format!("{base}/start.m3u8"),
            headers: vec![Header {
                name: "Authorization".into(),
                value: "tok".into(),
            }],
        },
        common::identity(),
    )
    .await
    .unwrap();
    let url = url::Url::parse(&stream.url()).unwrap();
    let fetch = |path: &str| {
        let response = get(url.join(path).unwrap().as_str(), "");
        assert!(response.starts_with("HTTP/1.1 200"), "{response}");
        response.split_once("\r\n\r\n").unwrap().1.to_owned()
    };
    let master = fetch("");
    let audio = fetch(master.split('"').nth(1).unwrap());
    assert_eq!(fetch(audio.lines().last().unwrap()), "audio");
    let video = fetch(master.lines().last().unwrap());
    assert_eq!(fetch(video.split('"').nth(1).unwrap()), "init");
    assert_eq!(fetch(video.lines().nth(3).unwrap()), "video");
    assert_eq!(
        video.lines().last(),
        Some("https://cdn.example.org/elsewhere.ts")
    );
}

#[tokio::test(flavor = "multi_thread")]
async fn truncated_playlist_is_a_gateway_error_not_an_empty_success() {
    let (base, _) = common::serve_raw(Box::new(|_| {
        b"HTTP/1.1 200 OK\r\nContent-Length: 4096\r\nConnection: close\r\n\r\n#EXTM3U\n".to_vec()
    }));
    let stream = local_stream(
        PlaybackRequest {
            url: format!("{base}/index.m3u8"),
            headers: vec![Header {
                name: "X-Client".into(),
                value: "test".into(),
            }],
        },
        common::identity(),
    )
    .await
    .unwrap();
    let response = reqwest::get(stream.url()).await.unwrap();
    assert_eq!(response.status(), 502);
}

fn head() -> viora_engine::local_stream::StreamPrefix {
    viora_engine::local_stream::StreamPrefix {
        bytes: b"0123".to_vec(),
        size: 10,
        etag: r#""v1""#.to_owned(),
        content_type: "video/mp4".to_owned(),
        fresh_ms: 30_000,
    }
}

#[tokio::test(flavor = "multi_thread")]
async fn a_fresh_probe_is_local_and_only_the_first_read_claims_the_prefix() {
    let (base, log) = common::serve_raw(Box::new(|_| {
        b"HTTP/1.1 200 OK\r\nContent-Length: 10\r\nConnection: close\r\n\r\nabcdefghij".to_vec()
    }));
    let stream = viora_engine::local_stream::preloaded_stream(
        PlaybackRequest {
            url: format!("{base}/movie.mp4"),
            headers: vec![],
        },
        common::identity(),
        head(),
    )
    .await
    .unwrap();
    let reply = get(&stream.url(), "Range: bytes=0-2\r\n");
    assert!(
        reply.starts_with("HTTP/1.1 206")
            && reply.contains("content-range: bytes 0-2/10")
            && reply.ends_with("\r\n\r\n012"),
        "{reply}"
    );
    assert!(log.lock().unwrap().is_empty());
    assert!(get(&stream.url(), "").ends_with("\r\n\r\nabcdefghij"));
    assert_eq!(log.lock().unwrap().len(), 1);
}

#[tokio::test(flavor = "multi_thread")]
async fn head_and_validated_suffix_reconstitute_full_and_ranged_responses() {
    let (base, log) = common::serve_raw(Box::new(|_| {
        b"HTTP/1.1 206 Partial Content\r\nETag: \"v1\"\r\nContent-Range: bytes 4-9/10\r\nContent-Length: 6\r\nConnection: close\r\n\r\n456789".to_vec()
    }));
    for extra in ["", "Range: bytes=0-\r\n"] {
        let stream = viora_engine::local_stream::preloaded_stream(
            PlaybackRequest {
                url: format!("{base}/movie.mp4"),
                headers: vec![Header {
                    name: "Authorization".into(),
                    value: "test".into(),
                }],
            },
            common::identity(),
            head(),
        )
        .await
        .unwrap();
        let reply = get(&stream.url(), extra);
        assert!(
            reply.contains("content-length: 10") && reply.ends_with("\r\n\r\n0123456789"),
            "{reply}"
        );
        assert_eq!(reply.starts_with("HTTP/1.1 200"), extra.is_empty());
        assert_eq!(
            reply.contains("content-range: bytes 0-9/10"),
            !extra.is_empty()
        );
    }
    let requests = log.lock().unwrap();
    assert_eq!(requests.len(), 2);
    for request in requests.iter() {
        assert_eq!(request.header("Range"), Some("bytes=4-"));
        assert_eq!(request.header("If-Range"), Some(r#""v1""#));
        assert_eq!(request.header("Authorization"), Some("test"));
    }
}

#[tokio::test(flavor = "multi_thread")]
async fn the_player_never_gets_stale_bytes_when_the_origin_changes() {
    for (tag, range) in [
        ("v2", "4-9/10"),
        ("v1\"\r\nETag: \"v2", "4-9/10"),
        ("v1", "4-9/12"),
        ("v1", "3-8/10"),
    ] {
        let (base, log) = common::serve_raw(Box::new(move |seen| {
            if seen.header("Range") == Some("bytes=4-") {
                return format!("HTTP/1.1 206 Partial Content\r\nETag: \"{tag}\"\r\nContent-Range: bytes {range}\r\nContent-Length: 6\r\nConnection: close\r\n\r\nAABBCC").into_bytes();
            }
            b"HTTP/1.1 206 Partial Content\r\nContent-Range: bytes 0-9/10\r\nContent-Length: 10\r\nConnection: close\r\n\r\nabcdefghij".to_vec()
        }));
        let stream = viora_engine::local_stream::preloaded_stream(
            PlaybackRequest {
                url: format!("{base}/movie.mp4"),
                headers: vec![],
            },
            common::identity(),
            head(),
        )
        .await
        .unwrap();
        let reply = get(&stream.url(), "Range: bytes=0-\r\n");
        assert!(reply.ends_with("\r\n\r\nabcdefghij"), "{reply}");
        let requests = log.lock().unwrap();
        assert_eq!(requests.len(), 2);
        assert_eq!(requests[1].header("Range"), Some("bytes=0-"));
        assert_eq!(requests[1].header("If-Range"), None);
    }
}

#[tokio::test(flavor = "multi_thread")]
async fn bounded_probes_and_tail_reads_do_not_consume_the_single_validated_handoff() {
    use viora_engine::local_stream::preloaded_stream;
    for fresh in [true, false] {
        let (base, seen) = common::serve_raw(Box::new(|s| {
            let (start, end) = match s.header("Range") {
                Some("bytes=8-") => (8, 9),
                Some("bytes=4-") => (4, 9),
                Some("bytes=1-2") => (1, 2),
                Some("bytes=0-") => (0, 9),
                other => panic!("unexpected {other:?}"),
            };
            format!("HTTP/1.1 206 Partial Content\r\nETag: \"v1\"\r\nContent-Range: bytes {start}-{end}/10\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",end+1-start,&"0123456789"[start..=end]).into_bytes()
        }));
        let mut prefix = head();
        if !fresh {
            prefix.fresh_ms = 0;
        }
        let stream = preloaded_stream(
            PlaybackRequest {
                url: format!("{base}/media"),
                headers: vec![],
            },
            common::identity(),
            prefix,
        )
        .await
        .unwrap();
        let url = stream.url();
        let probe = get(&url, "Range: bytes=1-2\r\n");
        assert!(probe.contains("1-2/10") && probe.ends_with("\r\n\r\n12"));
        assert_eq!(seen.lock().unwrap().len(), usize::from(!fresh));
        assert!(get(&url, "Range: bytes=8-\r\n").ends_with("\r\n\r\n89"));
        let other = tokio::task::spawn_blocking(move || get(&url, "Range: bytes=0-\r\n"));
        for resp in [
            get(&stream.url(), "Range: bytes=0-\r\n"),
            other.await.unwrap(),
        ] {
            assert!(resp.ends_with("\r\n\r\n0123456789"), "{resp}");
        }
        let seen = seen.lock().unwrap();
        let mut ranges: Vec<_> = seen
            .iter()
            .rev()
            .take(2)
            .map(|s| s.header("Range").unwrap())
            .collect();
        ranges.sort_unstable();
        assert_eq!(ranges, ["bytes=0-", "bytes=4-"]);
    }
}

#[tokio::test(flavor = "multi_thread")]
async fn retry_after_survives_reopening_a_relay_without_blocking_other_versions() {
    use viora_engine::local_stream::{preloaded_stream, stream_retry_seconds};
    let (base, seen) = common::serve_raw(Box::new(|s| {
        if s.target.ends_with("other") {
            return b"HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok".to_vec();
        }
        let delay = match s.target.as_str() {
            "/empty" => "",
            "/capped" => "Retry-After: 9999999\r\n",
            _ => "Retry-After: 17\r\n",
        };
        format!("HTTP/1.1 429 Too Many Requests\r\n{delay}Content-Length: 0\r\nConnection: close\r\n\r\n").into_bytes()
    }));
    let request = |path: &str| PlaybackRequest {
        url: format!("{base}/{path}"),
        headers: vec![Header {
            name: "Accept".into(),
            value: "*/*".into(),
        }],
    };
    for (path, expected) in [("file?version=1", 17), ("empty", 5), ("capped", 120)] {
        let first = preloaded_stream(request(path), common::identity(), head())
            .await
            .unwrap();
        let reply = get(&first.url(), "");
        assert!(
            reply.starts_with("HTTP/1.1 429")
                && reply.contains(&format!("retry-after: {expected}\r\n")),
            "{reply}"
        );
        first.stop();
        let again = local_stream(request(path), common::identity())
            .await
            .unwrap();
        assert!((1..=expected).contains(&stream_retry_seconds(request(path).url)));
        assert!(get(&again.url(), "").starts_with("HTTP/1.1 429"));
        again.stop();
    }
    let other = local_stream(request("file?version=other"), common::identity())
        .await
        .unwrap();
    assert!(get(&other.url(), "").ends_with("\r\n\r\nok"));
    assert_eq!(seen.lock().unwrap().len(), 4);
}

#[tokio::test(flavor = "multi_thread")]
async fn relay_cooldown_expires_without_holding_any_pending_transfers() {
    use std::sync::atomic::{AtomicBool, Ordering};
    let first = AtomicBool::new(true);
    let (base, seen) = common::serve_raw(Box::new(move |_| {
        if first.swap(false, Ordering::Relaxed) {
            b"HTTP/1.1 429 Too Many Requests\r\nRetry-After: 1\r\nContent-Length: 0\r\nConnection: close\r\n\r\n".to_vec()
        } else {
            b"HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok".to_vec()
        }
    }));
    let remote = format!("{base}/file.mp4");
    let relay = local_stream(
        PlaybackRequest {
            url: remote.clone(),
            headers: vec![Header {
                name: "Accept".into(),
                value: "*/*".into(),
            }],
        },
        common::identity(),
    )
    .await
    .unwrap();
    assert!(get(&relay.url(), "").contains("retry-after: 1"));
    assert!(get(&relay.url(), "").starts_with("HTTP/1.1 429"));
    assert_eq!(seen.lock().unwrap().len(), 1);
    tokio::time::sleep(Duration::from_millis(1050)).await;
    assert!(get(&relay.url(), "").ends_with("\r\n\r\nok"));
    assert_eq!(viora_engine::local_stream::stream_retry_seconds(remote), 0);
}
