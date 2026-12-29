//! 局域网同步, the same protocol as the stable app (lib/data/sync/config_receiver.dart
//! and config_sender.dart), so native and stable apps can send to each other.
//!
//! Receiver: listens only while its page is open, on the first free port of
//! 8090–8093, closes after five idle minutes. `GET /` serves the phone page,
//! `GET /viora/ping` answers discovery, `POST /viora/import` takes
//! `{"code": "1234", "payload": {...}}`. A random 4-digit code; five wrong codes
//! in a row change it. Bodies over 512 KiB are refused; internal errors are never
//! sent back. Sender: a /24 scan of the device's own network for `/viora/ping`,
//! then a POST with the code the other screen shows.

use std::net::{IpAddr, Ipv4Addr, SocketAddr, UdpSocket};
use std::sync::{Arc, Mutex};
use std::time::Duration;

use serde_json::{json, Value};
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::{TcpListener, TcpStream};
use tokio::task::{JoinHandle, JoinSet};

use crate::log::{self, Level};
use crate::Error;

pub const LAN_PORTS: [u16; 4] = [8090, 8091, 8092, 8093];
const IDLE: Duration = Duration::from_secs(5 * 60);
const MAX_BODY: usize = 512 * 1024;
const MAX_HEAD: usize = 16 * 1024;
const PAGE: &str = include_str!("lan_sync_page.html");

/// What the receiving app did with a payload.
#[derive(Clone, Debug, PartialEq, Eq, uniffi::Record)]
pub struct LanImportReply {
    pub ok: bool,
    /// Shown to the sender: a summary such as "新增服务器 1 台", or why it failed.
    pub message: String,
}

/// The receiving app: applies a payload (usually with `sync_apply_payload` and its vault).
#[uniffi::export(with_foreign)]
pub trait LanImportHandler: Send + Sync {
    fn import(&self, payload: String, from: String) -> LanImportReply;
    /// The code changed (five wrong tries) or the receiver closed: refresh the screen.
    fn changed(&self);
}

struct State {
    code: String,
    failures: u32,
    closed_by_timeout: bool,
    running: bool,
}

#[derive(uniffi::Object)]
pub struct LanReceiver {
    port: u16,
    addresses: Vec<String>,
    state: Arc<Mutex<State>>,
    task: Mutex<Option<JoinHandle<()>>>,
}

fn new_code() -> String {
    (1000 + crate::net::random_u64() % 9000).to_string()
}

#[uniffi::export]
impl LanReceiver {
    pub fn port(&self) -> u16 {
        self.port
    }

    /// The current 4-digit pairing code.
    pub fn code(&self) -> String {
        self.state.lock().expect("lan state").code.clone()
    }

    /// This device's LAN addresses, best first (may be empty).
    pub fn addresses(&self) -> Vec<String> {
        self.addresses.clone()
    }

    /// For a QR code: the phone page with the code filled in.
    pub fn url(&self) -> Option<String> {
        self.addresses
            .first()
            .map(|a| format!("http://{a}:{}/?code={}", self.port, self.code()))
    }

    pub fn is_running(&self) -> bool {
        self.state.lock().expect("lan state").running
    }

    /// Closed because nobody used it for five minutes.
    pub fn closed_by_timeout(&self) -> bool {
        self.state.lock().expect("lan state").closed_by_timeout
    }

    /// Stops listening (also when dropped). Not `close`: Kotlin has AutoCloseable.
    pub fn stop(&self) {
        self.state.lock().expect("lan state").running = false;
        if let Some(task) = self.task.lock().expect("lan task").take() {
            task.abort();
        }
    }
}

impl Drop for LanReceiver {
    fn drop(&mut self) {
        self.stop();
    }
}

/// Opens the receiver on the first free port of 8090–8093 (`ports` overrides
/// them, for tests). A zero requests an OS-assigned port without a bind race.
#[uniffi::export(async_runtime = "tokio")]
pub async fn lan_receive(
    device_name: String,
    app_version: String,
    handler: Arc<dyn LanImportHandler>,
    ports: Option<Vec<u16>>,
) -> Result<Arc<LanReceiver>, Error> {
    let ports = ports.unwrap_or_else(|| LAN_PORTS.to_vec());
    let mut bound = None;
    for p in &ports {
        if let Ok(l) = TcpListener::bind(SocketAddr::from((Ipv4Addr::UNSPECIFIED, *p))).await {
            bound = Some(l);
            break;
        }
    }
    let Some(listener) = bound else {
        return Err(Error::Transport(format!(
            "端口 {} 都被占用",
            ports
                .iter()
                .map(u16::to_string)
                .collect::<Vec<_>>()
                .join("、")
        )));
    };
    let port = listener
        .local_addr()
        .map_err(|e| Error::Transport(format!("无法读取接收端口：{e}")))?
        .port();
    let state = Arc::new(Mutex::new(State {
        code: new_code(),
        failures: 0,
        closed_by_timeout: false,
        running: true,
    }));
    let shared = Arc::new(Receiver {
        page: PAGE.replace("{{DEVICE_NAME}}", &escape_html(&device_name)),
        ping: json!({"app": "viora", "name": device_name, "version": app_version}).to_string(),
        state: state.clone(),
        handler,
    });
    let task = tokio::spawn(async move {
        // Closing the page must also cancel half-read requests, not just
        // close the listener. Completed requests never extend the idle window.
        let mut requests = JoinSet::new();
        let mut deadline = tokio::time::Instant::now() + IDLE;
        loop {
            let accepted = tokio::select! {
                a = listener.accept() => a,
                Some(_) = requests.join_next() => continue,
                _ = tokio::time::sleep_until(deadline) => {
                    let mut state=shared.state.lock().expect("lan state");
                    state.closed_by_timeout=true;
                    state.running=false;
                    drop(state);
                    shared.handler.changed();
                    return;
                }
            };
            let Ok((socket, _)) = accepted else { continue };
            deadline = tokio::time::Instant::now() + IDLE;
            let receiver = shared.clone();
            requests.spawn(async move {
                if let Err(e) = receiver.serve(socket).await {
                    log::emit(Level::Debug, &format!("lan sync: {e}"));
                }
            });
        }
    });
    Ok(Arc::new(LanReceiver {
        port,
        addresses: local_addresses(),
        state,
        task: Mutex::new(Some(task)),
    }))
}

struct Receiver {
    page: String,
    ping: String,
    state: Arc<Mutex<State>>,
    handler: Arc<dyn LanImportHandler>,
}

impl Receiver {
    async fn serve(&self, mut socket: TcpStream) -> std::io::Result<()> {
        let (head, mut body) = read_head(&mut socket).await?;
        let mut lines = head.lines();
        let request = lines.next().unwrap_or_default();
        let mut parts = request.split(' ');
        let method = parts.next().unwrap_or_default();
        let path = parts.next().unwrap_or_default();
        let path = path.split('?').next().unwrap_or_default();
        let length = lines
            .filter_map(|l| l.split_once(':'))
            .find(|(k, _)| k.trim().eq_ignore_ascii_case("content-length"))
            .and_then(|(_, v)| v.trim().parse::<usize>().ok());
        match (method, path) {
            ("GET", "/" | "/index.html") => {
                respond(&mut socket, 200, "text/html; charset=utf-8", &self.page).await
            }
            ("GET", "/viora/ping") => respond_json(&mut socket, 200, &self.ping).await,
            ("POST", "/viora/import") => {
                let Some(length) = length.filter(|n| *n <= MAX_BODY) else {
                    let Some(length) = length else {
                        return error(&mut socket, 411, "缺少内容长度").await;
                    };
                    // Read what is on its way first (bounded): replying mid-upload makes
                    // some systems (Windows) abort the connection before the sender sees why.
                    drain(
                        &mut socket,
                        length.saturating_sub(body.len()).min(4 * MAX_BODY),
                    )
                    .await;
                    return error(&mut socket, 413, "内容太大").await;
                };
                while body.len() < length {
                    let mut chunk = vec![0u8; (length - body.len()).min(64 * 1024)];
                    let n = socket.read(&mut chunk).await?;
                    if n == 0 {
                        return Ok(());
                    }
                    body.extend_from_slice(&chunk[..n]);
                }
                body.truncate(length);
                let (status, reply) = self.import(&body).await;
                respond_json(&mut socket, status, &reply.to_string()).await
            }
            _ => error(&mut socket, 404, "没有这个地址").await,
        }
    }

    async fn import(&self, body: &[u8]) -> (u16, Value) {
        let Ok(Value::Object(body)) = serde_json::from_slice::<Value>(body) else {
            return (400, json!({"error": "格式不对"}));
        };
        let given = match &body.get("code") {
            Some(Value::String(s)) => s.trim().to_owned(),
            Some(Value::Number(n)) => n.to_string(),
            _ => String::new(),
        };
        {
            let mut state = self.state.lock().expect("lan state");
            if !state.running {
                return (400, json!({"error":"接收已关闭"}));
            }
            if given != state.code {
                state.failures += 1;
                if state.failures >= 5 {
                    state.failures = 0;
                    let mut next = new_code();
                    while next == state.code {
                        next = new_code();
                    }
                    state.code = next;
                    drop(state);
                    self.handler.changed();
                    return (
                        403,
                        json!({"error": "配对码连续输错，电视上已经换了新的配对码"}),
                    );
                }
                return (
                    403,
                    json!({"error": "配对码不对，请看电视屏幕上的 4 位数字"}),
                );
            }
            state.failures = 0;
        }
        let Some(payload @ Value::Object(p)) = body.get("payload") else {
            return (400, json!({"error": "没有配置内容"}));
        };
        let from = p
            .get("from")
            .and_then(Value::as_str)
            .unwrap_or_default()
            .to_owned();
        let handler = self.handler.clone();
        let text = payload.to_string();
        match tokio::task::spawn_blocking(move || handler.import(text, from)).await {
            Ok(LanImportReply { ok: true, message }) => {
                (200, json!({"ok": true, "message": message}))
            }
            Ok(LanImportReply { message, .. }) => (400, json!({"error": message})),
            Err(_) => (500, json!({"error": "导入失败，请重试"})),
        }
    }
}

async fn drain(socket: &mut TcpStream, mut left: usize) {
    let mut chunk = [0u8; 16 * 1024];
    while left > 0 {
        match tokio::time::timeout(Duration::from_secs(2), socket.read(&mut chunk)).await {
            Ok(Ok(n)) if n > 0 => left = left.saturating_sub(n),
            _ => return,
        }
    }
}

async fn read_head(socket: &mut TcpStream) -> std::io::Result<(String, Vec<u8>)> {
    let mut buf = Vec::with_capacity(1024);
    let mut chunk = [0u8; 4096];
    loop {
        if let Some(end) = buf.windows(4).position(|w| w == b"\r\n\r\n") {
            let rest = buf.split_off(end + 4);
            return Ok((String::from_utf8_lossy(&buf).into_owned(), rest));
        }
        if buf.len() > MAX_HEAD {
            return Err(std::io::Error::other("request head too long"));
        }
        let n = tokio::time::timeout(Duration::from_secs(15), socket.read(&mut chunk))
            .await
            .map_err(|_| std::io::Error::other("slow request"))??;
        if n == 0 {
            return Err(std::io::Error::other("closed before the request"));
        }
        buf.extend_from_slice(&chunk[..n]);
    }
}

async fn respond(
    socket: &mut TcpStream,
    status: u16,
    kind: &str,
    body: &str,
) -> std::io::Result<()> {
    let reason = match status {
        200 => "OK",
        400 => "Bad Request",
        403 => "Forbidden",
        404 => "Not Found",
        411 => "Length Required",
        413 => "Payload Too Large",
        _ => "Internal Server Error",
    };
    let head = format!(
        "HTTP/1.1 {status} {reason}\r\nContent-Type: {kind}\r\nContent-Length: {}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n",
        body.len()
    );
    socket.write_all(head.as_bytes()).await?;
    socket.write_all(body.as_bytes()).await?;
    socket.shutdown().await
}

async fn respond_json(socket: &mut TcpStream, status: u16, body: &str) -> std::io::Result<()> {
    respond(socket, status, "application/json; charset=utf-8", body).await
}

async fn error(socket: &mut TcpStream, status: u16, message: &str) -> std::io::Result<()> {
    respond_json(socket, status, &json!({"error": message}).to_string()).await
}

fn escape_html(s: &str) -> String {
    s.replace('&', "&amp;")
        .replace('<', "&lt;")
        .replace('>', "&gt;")
        .replace('"', "&quot;")
        .replace('\'', "&#39;")
}

fn is_private(ip: Ipv4Addr) -> bool {
    let [a, b, ..] = ip.octets();
    a == 10 || (a == 172 && (16..=31).contains(&b)) || (a == 192 && b == 168)
}

/// This device's private IPv4 address on the LAN: the source address the system
/// would use to reach the internet (a UDP "connect" sends nothing).
#[uniffi::export]
pub fn local_addresses() -> Vec<String> {
    let probe = || -> Option<Ipv4Addr> {
        let socket = UdpSocket::bind("0.0.0.0:0").ok()?;
        socket.connect("8.8.8.8:53").ok()?;
        match socket.local_addr().ok()?.ip() {
            IpAddr::V4(ip) if is_private(ip) => Some(ip),
            _ => None,
        }
    };
    probe().map(|ip| vec![ip.to_string()]).unwrap_or_default()
}

/// A device on the LAN with its receiver open.
#[derive(Clone, Debug, PartialEq, Eq, uniffi::Record)]
pub struct LanTarget {
    pub host: String,
    pub port: u16,
    pub name: String,
    pub version: Option<String>,
}

fn http() -> Result<reqwest::Client, Error> {
    reqwest::Client::builder()
        .no_proxy()
        .build()
        .map_err(|e| Error::Transport(format!("HTTP client: {e}")))
}

async fn ping(
    http: &reqwest::Client,
    host: &str,
    port: u16,
    timeout: Duration,
) -> Option<LanTarget> {
    let res = http
        .get(format!("http://{host}:{port}/viora/ping"))
        .timeout(timeout)
        .send()
        .await
        .ok()?;
    if !res.status().is_success() {
        return None;
    }
    let j: Value = res.json().await.ok()?;
    if j["app"] != "viora" {
        return None;
    }
    Some(LanTarget {
        host: host.to_owned(),
        port,
        name: j["name"].as_str().unwrap_or(host).to_owned(),
        version: j["version"].as_str().map(str::to_owned),
    })
}

/// Devices with their receiver open on this device's /24 network (default port
/// only, like the stable app; 64 at a time, a few seconds). `hosts` overrides
/// the scan list and `port` the port, for tests.
#[uniffi::export(async_runtime = "tokio")]
pub async fn lan_discover(
    timeout_ms: u32,
    hosts: Option<Vec<String>>,
    port: Option<u16>,
) -> Result<Vec<LanTarget>, Error> {
    let own = local_addresses();
    let hosts = hosts.unwrap_or_else(|| {
        own.iter()
            .filter_map(|ip| ip.rsplit_once('.').map(|(net, _)| net.to_owned()))
            .flat_map(|net| (1..255).map(move |i| format!("{net}.{i}")))
            .filter(|h| !own.contains(h))
            .collect()
    });
    let port = port.unwrap_or(LAN_PORTS[0]);
    let timeout = Duration::from_millis(u64::from(timeout_ms.clamp(100, 10_000)));
    let http = http()?;
    let queue = Arc::new(Mutex::new(hosts));
    let found = Arc::new(Mutex::new(Vec::new()));
    let workers: Vec<_> = (0..64)
        .map(|_| {
            let (queue, found, http) = (queue.clone(), found.clone(), http.clone());
            tokio::spawn(async move {
                loop {
                    let Some(host) = queue.lock().expect("queue").pop() else {
                        return;
                    };
                    if let Some(t) = ping(&http, &host, port, timeout).await {
                        found.lock().expect("found").push(t);
                    }
                }
            })
        })
        .collect();
    for w in workers {
        let _ = w.await;
    }
    let mut found = std::mem::take(&mut *found.lock().expect("found"));
    found.sort_by(|a, b| a.host.cmp(&b.host));
    Ok(found)
}

/// `192.168.1.20`, `192.168.1.20:8091` or `http://192.168.1.20:8090/…` as
/// `host:port` (8090 when none is given); None when it isn't an address.
#[uniffi::export]
pub fn lan_parse_address(raw: String) -> Option<String> {
    let s = raw.trim();
    if s.is_empty() {
        return None;
    }
    let with_scheme = if s.contains("://") {
        s.to_owned()
    } else {
        format!("http://{s}")
    };
    let url = url::Url::parse(&with_scheme).ok()?;
    let host = url.host_str()?.to_owned();
    Some(format!("{host}:{}", url.port().unwrap_or(LAN_PORTS[0])))
}

/// Sends a payload (from `sync_build_payload`) to `address` (`host:port`) with
/// the code shown on the other screen; returns the other device's summary. The
/// error names what went wrong in words for the person.
#[uniffi::export(async_runtime = "tokio")]
pub async fn lan_send(address: String, code: String, payload: String) -> Result<String, Error> {
    let target =
        lan_parse_address(address).ok_or_else(|| Error::InvalidAddress("设备地址不对".into()))?;
    let payload: Value = serde_json::from_str(&payload)
        .map_err(|_| Error::InvalidArgument("配置内容不对".into()))?;
    if !payload["viora"].is_number() {
        return Err(Error::InvalidArgument(
            "发送配置必须包含 viora 版本号".into(),
        ));
    }
    let http = http()?;
    let res = http
        .post(format!("http://{target}/viora/import"))
        .timeout(Duration::from_secs(60))
        .json(&json!({"code": code.trim(), "payload": payload}))
        .send()
        .await
        .map_err(|e| {
            if e.is_timeout() {
                Error::Transport("等待对方响应超时".into())
            } else {
                Error::Transport(
                    "连不上这台设备：确认它在同一个局域网，并且「接收配置」页面开着".into(),
                )
            }
        })?;
    let status = res.status();
    let j: Value = res
        .json()
        .await
        .map_err(|_| Error::Transport("对方返回的内容不对，可能不是 Viora".into()))?;
    if !status.is_success() {
        let message = j["error"]
            .as_str()
            .map(str::to_owned)
            .unwrap_or_else(|| format!("HTTP {}", status.as_u16()));
        return Err(if status.as_u16() == 403 {
            Error::AuthRejected(message)
        } else {
            Error::InvalidArgument(message)
        });
    }
    if j["ok"] != true {
        return Err(Error::InvalidResponse(
            "接收设备未确认导入，请检查对方的同步记录".into(),
        ));
    }
    Ok(j["message"].as_str().unwrap_or("已发送").to_owned())
}
