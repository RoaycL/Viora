//! A loopback address for a stream that needs request headers (fnOS sends its
//! token as `Authorization`), for players that only take a URL, such as the
//! Windows system player.
//!
//! The relay listens on 127.0.0.1 only, under an unguessable path, forwards
//! GET/HEAD with the caller's `Range` plus the stream's own headers, and passes
//! the status, length and range headers back. Nothing else on the machine can
//! use it without the path, and the headers never leave the engine.

use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::{TcpListener, TcpStream};
use tokio::task::{JoinHandle, JoinSet};

use crate::log::{self, Level};
use crate::models::PlaybackRequest;
use crate::{ClientIdentity, Error};

/// Response headers the player needs; everything else stays upstream.
const PASSED: [&str; 6] = [
    "content-type",
    "content-length",
    "content-range",
    "accept-ranges",
    "last-modified",
    "etag",
];
const MAX_REQUEST_HEAD: usize = 16 * 1024;
/// Marks a playlist entry that was an absolute path on the server.
const ROOT: &str = "_root/";

/// Resolve each playlist against its own final URL, including nested redirects.
/// Only resources on the original server may go back through the header relay.
fn rewrite_playlist(text: &str, prefix: &str, base: &url::Url, upstream: &url::Url) -> String {
    let origin = upstream.origin();
    let same_server = base.origin() == origin;
    let fix = |uri: &str| -> String {
        let Ok(resolved) = base.join(uri) else {
            return uri.to_owned();
        };
        if !same_server || resolved.origin() != origin {
            return resolved.to_string();
        }
        let path = &resolved[url::Position::BeforePath..];
        format!("{prefix}{ROOT}{}", path.trim_start_matches('/'))
    };
    let mut out = String::with_capacity(text.len() + 256);
    for line in text.lines() {
        let trimmed = line.trim();
        if trimmed.starts_with('#') {
            // EXT-X-KEY / EXT-X-MAP / EXT-X-MEDIA carry URI="..."
            if let Some(start) = line.find("URI=\"") {
                let value_at = start + 5;
                if let Some(len) = line[value_at..].find('"') {
                    let uri = &line[value_at..value_at + len];
                    out.push_str(&line[..value_at]);
                    out.push_str(&fix(uri));
                    out.push_str(&line[value_at + len..]);
                    out.push('\n');
                    continue;
                }
            }
            out.push_str(line);
        } else if trimmed.is_empty() {
            out.push_str(line);
        } else {
            out.push_str(&fix(trimmed));
        }
        out.push('\n');
    }
    out
}

#[derive(uniffi::Object)]
pub struct LocalStream {
    url: String,
    task: Option<JoinHandle<()>>,
}

#[uniffi::export]
impl LocalStream {
    /// The address to give the player.
    pub fn url(&self) -> String {
        self.url.clone()
    }

    /// Stops listening (also happens when the object is dropped). Not `close`:
    /// Kotlin objects already have `close()` from AutoCloseable.
    pub fn stop(&self) {
        if let Some(task) = &self.task {
            task.abort();
        }
    }
}

impl Drop for LocalStream {
    fn drop(&mut self) {
        self.stop();
    }
}

/// A loopback address for `request`. Without headers the stream's own URL is
/// returned as is (nothing to add).
#[uniffi::export(async_runtime = "tokio")]
pub async fn local_stream(
    request: PlaybackRequest,
    identity: ClientIdentity,
) -> Result<Arc<LocalStream>, Error> {
    open_stream(request, identity, None).await
}

/// At most one validated head range for the next episode. A strong validator
/// is required before combining these bytes with a fresh upstream response.
#[derive(uniffi::Record)]
pub struct StreamPrefix {
    pub bytes: Vec<u8>,
    pub size: i64,
    pub etag: String,
    pub content_type: String,
    pub fresh_ms: u32,
}

#[uniffi::export(async_runtime = "tokio")]
pub async fn preloaded_stream(
    request: PlaybackRequest,
    identity: ClientIdentity,
    head: StreamPrefix,
) -> Result<Arc<LocalStream>, Error> {
    let valid = !head.bytes.is_empty()
        && head.bytes.len() <= 1024 * 1024
        && head.size > head.bytes.len() as i64
        && head.etag.len() > 2
        && head.etag.starts_with('"')
        && head.etag.ends_with('"')
        && !head.etag[1..head.etag.len() - 1].contains('"')
        && reqwest::header::HeaderValue::from_str(&head.etag).is_ok()
        && reqwest::header::HeaderValue::from_str(&head.content_type).is_ok()
        && head.content_type.starts_with("video/");
    open_stream(request, identity, valid.then_some(head)).await
}

async fn open_stream(
    request: PlaybackRequest,
    identity: ClientIdentity,
    head: Option<StreamPrefix>,
) -> Result<Arc<LocalStream>, Error> {
    if request.headers.is_empty() && head.is_none() {
        return Ok(Arc::new(LocalStream {
            url: request.url,
            task: None,
        }));
    }
    let upstream = url::Url::parse(&request.url)
        .map_err(|e| Error::InvalidAddress(format!("stream address: {e}")))?;
    let http = crate::net::client_builder()
        .connect_timeout(Duration::from_secs(10))
        .read_timeout(Duration::from_secs(60))
        .user_agent(identity.user_agent.clone())
        .build()
        .map_err(|e| Error::Transport(format!("HTTP client: {e}")))?;
    let listener = TcpListener::bind("127.0.0.1:0")
        .await
        .map_err(|e| Error::Transport(format!("local stream: {e}")))?;
    let port = listener
        .local_addr()
        .map_err(|e| Error::Transport(format!("local stream: {e}")))?
        .port();
    let token = crate::net::random_hex(4);
    // Keep the file name: players guess the container from it.
    let name = upstream
        .path_segments()
        .and_then(|mut s| s.next_back())
        .filter(|n| n.contains('.'))
        .map(crate::net::encode)
        .unwrap_or_else(|| "stream".to_owned());
    let path = format!("/{token}/{name}");
    let url = format!("http://127.0.0.1:{port}{path}");
    let shared = Arc::new(Relay {
        http,
        upstream,
        headers: request.headers,
        prefix: format!("/{token}/"),
        path,
        head: Mutex::new(head.map(|data| (Instant::now(), data))),
    });
    let task = tokio::spawn(async move {
        // Reap completed HLS segments as we go. Dropping this set on stop
        // also cancels requests still waiting for upstream data or the player.
        let mut transfers = JoinSet::new();
        loop {
            let accepted = tokio::select! {
                accepted = listener.accept() => accepted,
                Some(_) = transfers.join_next() => continue,
            };
            let Ok((socket, _)) = accepted else { return };
            let relay = shared.clone();
            transfers.spawn(async move {
                if let Err(e) = relay.serve(socket).await {
                    log::emit(Level::Debug, &format!("local stream: {e}"));
                }
            });
        }
    });
    Ok(Arc::new(LocalStream {
        url,
        task: Some(task),
    }))
}

struct Relay {
    http: reqwest::Client,
    upstream: url::Url,
    headers: Vec<crate::models::Header>,
    /// `/<token>/`: an HLS playlist's relative entries (segments, variant
    /// lists) come back under it and go to the same place beside `upstream`.
    prefix: String,
    path: String,
    head: Mutex<Option<(Instant, StreamPrefix)>>,
}

impl Relay {
    /// The stream itself, or a path beside it on the same server (HLS
    /// segments); anything else, or anything leaving that directory, is refused.
    fn target(&self, target: &str) -> Option<url::Url> {
        if target == self.path {
            return Some(self.upstream.clone());
        }
        let rest = target.strip_prefix(&self.prefix)?;
        let (path, query) = rest.split_once('?').unwrap_or((rest, ""));
        // A playlist entry that was an absolute path on the server (see `rewrite_playlist`).
        let (path, absolute) = match path.strip_prefix(ROOT) {
            Some(p) => (p, true),
            None => (path, false),
        };
        if path.is_empty()
            || path
                .split('/')
                .any(|p| p == ".." || p == "." || p.is_empty())
            || path.contains('\\')
        {
            return None;
        }
        let mut url = if absolute {
            self.upstream.join(&format!("/{path}")).ok()?
        } else {
            self.upstream.join(path).ok()?
        };
        if url.origin() != self.upstream.origin() {
            return None;
        }
        url.set_query((!query.is_empty()).then_some(query));
        Some(url)
    }

    fn get(&self, url: url::Url, head_only: bool) -> reqwest::RequestBuilder {
        let mut req = if head_only {
            self.http.head(url)
        } else {
            self.http.get(url)
        };
        for h in &self.headers {
            req = req.header(h.name.as_str(), h.value.as_str());
        }
        req
    }

    /// Serve an explicitly fresh bounded probe without a round trip. For a
    /// normal open-ended read, validate the suffix *before* writing anything
    /// so a changed file or a server ignoring Range can use the ordinary path.
    async fn handoff(&self, socket: &mut TcpStream, range: Option<&str>) -> std::io::Result<bool> {
        let Some((at, head)) = self.head.lock().unwrap().take() else {
            return Ok(false);
        };
        let len = head.bytes.len();
        let size = head.size;
        let mut last = size - 1;
        if let Some(value) = range {
            let Some(end) = value.strip_prefix("bytes=0-") else {
                return Ok(false);
            };
            if !end.is_empty() {
                let Ok(end) = end.parse::<i64>() else {
                    return Ok(false);
                };
                if end < 0 || end >= size {
                    return Ok(false);
                }
                last = end;
            }
        }
        let count = last + 1;
        let suffix = if count > len as i64 {
            let end = if last == size - 1 {
                String::new()
            } else {
                last.to_string()
            };
            let response = self
                .get(self.upstream.clone(), false)
                .header("Range", format!("bytes={len}-{end}"))
                .header("If-Range", &head.etag)
                .send()
                .await;
            let Ok(r) = response else { return Ok(false) };
            let headers = r.headers();
            if r.status() != reqwest::StatusCode::PARTIAL_CONTENT
                || r.url() != &self.upstream
                || headers.contains_key("content-encoding")
                || headers.get("etag").is_none_or(|tag| tag != &head.etag)
                || headers
                    .get("content-range")
                    .is_none_or(|v| v != &format!("bytes {len}-{last}/{size}"))
                || r.content_length() != Some(count as u64 - len as u64)
            {
                log::emit(
                    Level::Info,
                    "operation=preload stage=handoff outcome=miss reason=changed",
                );
                return Ok(false);
            }
            Some(r)
        } else if at.elapsed() < Duration::from_millis(head.fresh_ms.min(30_000).into()) {
            None
        } else {
            return Ok(false);
        };
        let status = if range.is_some() {
            format!("206 Partial Content\r\ncontent-range: bytes 0-{last}/{size}")
        } else {
            "200 OK".to_owned()
        };
        let header = format!("HTTP/1.1 {status}\r\ncontent-type: {}\r\ncontent-length: {count}\r\netag: {}\r\naccept-ranges: bytes\r\nConnection: close\r\n\r\n", head.content_type, head.etag);
        socket.write_all(header.as_bytes()).await?;
        let used = count.min(len as i64) as usize;
        socket.write_all(&head.bytes[..used]).await?;
        log::emit(
            Level::Info,
            &format!("operation=preload stage=handoff outcome=hit copied={used}"),
        );
        if let Some(response) = suffix {
            Self::body(socket, response).await?;
        }
        socket.shutdown().await?;
        Ok(true)
    }

    async fn serve(&self, mut socket: TcpStream) -> std::io::Result<()> {
        let head = read_head(&mut socket).await?;
        let mut lines = head.split("\r\n");
        let mut first = lines.next().unwrap_or_default().split(' ');
        let method = first.next().unwrap_or_default();
        let target = first.next().unwrap_or_default();
        let Some(upstream) = self.target(target) else {
            return reply(&mut socket, "404 Not Found").await;
        };
        let head_only = match method {
            "GET" => false,
            "HEAD" => true,
            _ => return reply(&mut socket, "405 Method Not Allowed").await,
        };
        let range = lines
            .filter_map(|l| l.split_once(':'))
            .find(|(k, _)| k.trim().eq_ignore_ascii_case("range"))
            .map(|(_, v)| v.trim().to_owned());

        if !head_only && target == self.path && self.handoff(&mut socket, range.as_deref()).await? {
            return Ok(());
        }
        let mut req = self.get(upstream, head_only);
        if let Some(r) = &range {
            req = req.header("Range", r);
        }
        let response = match req.send().await {
            Ok(r) => r,
            Err(e) => {
                // The error text can hold the URL (and its token): name the host only.
                log::emit(
                    Level::Warn,
                    &format!(
                        "local stream: upstream {} failed: {}",
                        self.upstream.host_str().unwrap_or("?"),
                        if e.is_timeout() {
                            "timeout"
                        } else if e.is_connect() {
                            "connect"
                        } else {
                            "transport"
                        }
                    ),
                );
                return reply(&mut socket, "502 Bad Gateway").await;
            }
        };
        let status = response.status();
        let playlist = !head_only
            && status.is_success()
            && (response.url().path().ends_with(".m3u8")
                || response
                    .headers()
                    .get("content-type")
                    .and_then(|v| v.to_str().ok())
                    .is_some_and(|t| t.to_ascii_lowercase().contains("mpegurl")));
        if playlist {
            let base = response.url().clone();
            let text = match response.text().await {
                Ok(text) if !text.trim().is_empty() => text,
                result => {
                    let reason = match result {
                        Err(e) if e.is_timeout() => "timeout",
                        Err(_) => "interrupted",
                        Ok(_) => "empty",
                    };
                    log::emit(
                        Level::Warn,
                        &format!(
                            "operation=local_stream stage=playlist status={} outcome={reason}",
                            status.as_u16()
                        ),
                    );
                    return reply(&mut socket, "502 Bad Gateway").await;
                }
            };
            let body = rewrite_playlist(&text, &self.prefix, &base, &self.upstream);
            let head = format!(
                "HTTP/1.1 200 OK\r\ncontent-type: application/vnd.apple.mpegurl\r\ncontent-length: {}\r\nConnection: close\r\n\r\n",
                body.len()
            );
            socket.write_all(head.as_bytes()).await?;
            socket.write_all(body.as_bytes()).await?;
            return socket.shutdown().await;
        }
        let mut out = format!(
            "HTTP/1.1 {} {}\r\n",
            status.as_u16(),
            status.canonical_reason().unwrap_or("")
        );
        for name in PASSED {
            if let Some(v) = response.headers().get(name).and_then(|v| v.to_str().ok()) {
                out.push_str(&format!("{name}: {v}\r\n"));
            }
        }
        out.push_str("Connection: close\r\n\r\n");
        socket.write_all(out.as_bytes()).await?;
        if !head_only {
            Self::body(&mut socket, response).await?;
        }
        socket.shutdown().await
    }

    async fn body(socket: &mut TcpStream, mut response: reqwest::Response) -> std::io::Result<()> {
        let status = response.status();
        // Once response headers have gone to the player, a second HTTP
        // status is no longer possible. Report the failed upstream read.
        while let Some(chunk) = response.chunk().await.map_err(|e| {
            log::emit(
                Level::Warn,
                &format!(
                    "operation=local_stream stage=body status={} outcome=failed timeout={}",
                    status.as_u16(),
                    e.is_timeout()
                ),
            );
            std::io::Error::other(e.without_url())
        })? {
            socket.write_all(&chunk).await?;
        }
        Ok(())
    }
}

async fn read_head(socket: &mut TcpStream) -> std::io::Result<String> {
    let mut buf = Vec::with_capacity(1024);
    let mut chunk = [0u8; 1024];
    while !buf.windows(4).any(|w| w == b"\r\n\r\n") {
        if buf.len() > MAX_REQUEST_HEAD {
            return Err(std::io::Error::other("request head too long"));
        }
        let n = socket.read(&mut chunk).await?;
        if n == 0 {
            return Err(std::io::Error::other("closed before the request"));
        }
        buf.extend_from_slice(&chunk[..n]);
    }
    Ok(String::from_utf8_lossy(&buf).into_owned())
}

async fn reply(socket: &mut TcpStream, status: &str) -> std::io::Result<()> {
    socket
        .write_all(
            format!("HTTP/1.1 {status}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n")
                .as_bytes(),
        )
        .await?;
    socket.shutdown().await
}
