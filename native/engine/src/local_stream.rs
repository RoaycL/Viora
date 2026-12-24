//! A loopback address for a stream that needs request headers (fnOS sends its
//! token as `Authorization`), for players that only take a URL, such as the
//! Windows system player.
//!
//! The relay listens on 127.0.0.1 only, under an unguessable path, forwards
//! GET/HEAD with the caller's `Range` plus the stream's own headers, and passes
//! the status, length and range headers back. Nothing else on the machine can
//! use it without the path, and the headers never leave the engine.

use std::sync::Arc;
use std::time::Duration;

use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::{TcpListener, TcpStream};
use tokio::task::JoinHandle;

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
    if request.headers.is_empty() {
        return Ok(Arc::new(LocalStream {
            url: request.url,
            task: None,
        }));
    }
    let upstream = url::Url::parse(&request.url)
        .map_err(|e| Error::InvalidAddress(format!("stream address: {e}")))?;
    let http = reqwest::Client::builder()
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
        path,
    });
    let task = tokio::spawn(async move {
        loop {
            let Ok((socket, _)) = listener.accept().await else {
                return;
            };
            let relay = shared.clone();
            tokio::spawn(async move {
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
    path: String,
}

impl Relay {
    async fn serve(&self, mut socket: TcpStream) -> std::io::Result<()> {
        let head = read_head(&mut socket).await?;
        let mut lines = head.split("\r\n");
        let mut first = lines.next().unwrap_or_default().split(' ');
        let method = first.next().unwrap_or_default();
        let target = first.next().unwrap_or_default();
        if target != self.path {
            return reply(&mut socket, "404 Not Found").await;
        }
        let head_only = match method {
            "GET" => false,
            "HEAD" => true,
            _ => return reply(&mut socket, "405 Method Not Allowed").await,
        };
        let range = lines
            .filter_map(|l| l.split_once(':'))
            .find(|(k, _)| k.trim().eq_ignore_ascii_case("range"))
            .map(|(_, v)| v.trim().to_owned());

        let mut req = if head_only {
            self.http.head(self.upstream.clone())
        } else {
            self.http.get(self.upstream.clone())
        };
        for h in &self.headers {
            req = req.header(h.name.as_str(), h.value.as_str());
        }
        if let Some(r) = &range {
            req = req.header("Range", r);
        }
        let mut response = match req.send().await {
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
            while let Ok(Some(chunk)) = response.chunk().await {
                socket.write_all(&chunk).await?;
            }
        }
        socket.shutdown().await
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
