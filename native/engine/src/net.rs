//! Shared plumbing for the provider clients: address checks, the HTTP
//! client, request logging, lenient JSON reads and random ids.
use std::sync::RwLock;
use std::time::{Duration, Instant};

use serde_json::Value;
use url::Url;

use crate::error::check_status;
use crate::log::{self, Level};
use crate::{ClientIdentity, Error};

// If-Range requires a strong entity tag. Don't put a weak tag, a list of
// tags, or an unbounded header from the server into a download or stream prefix.
pub(crate) fn strong_etag(value: &str) -> bool {
    (3..=1024).contains(&value.len())
        && value.starts_with('"')
        && value.ends_with('"')
        && value[1..value.len() - 1]
            .bytes()
            .all(|b| b.is_ascii_graphic() && b != b'"')
}

pub(crate) fn response_etag(response: &reqwest::Response) -> Option<&str> {
    let mut tags = response.headers().get_all("etag").iter();
    let tag = tags.next()?.to_str().ok()?;
    (tags.next().is_none() && strong_etag(tag)).then_some(tag)
}

/// Server address → base URL without trailing slash. Credentials, query
/// and fragment are refused: they would leak into every request and log.
pub fn base_url(address: &str) -> Result<Url, Error> {
    let trimmed = address.trim();
    let bad = |why: &str| Error::InvalidAddress(why.into());
    let mut base = Url::parse(trimmed).map_err(|e| bad(&e.to_string()))?;
    if !matches!(base.scheme(), "http" | "https") {
        return Err(bad("only http and https are supported"));
    }
    if base.host_str().is_none_or(str::is_empty) {
        return Err(bad("no host"));
    }
    if !base.username().is_empty() || base.password().is_some() {
        return Err(bad(
            "put the account in username/password, not in the address",
        ));
    }
    if base.query().is_some() || base.fragment().is_some() {
        return Err(bad("the address must not have ?query or #fragment"));
    }
    let path = base.path().trim_end_matches('/').to_owned();
    base.set_path(&path);
    Ok(base)
}

struct SystemProxy {
    address: Url,
    bypass: Vec<String>,
}

static SYSTEM_PROXY: RwLock<Option<SystemProxy>> = RwLock::new(None);

/// 跟随系统代理: every client goes through `address` (`host:port` or a URL) from its next
/// connection on; None = direct. Addresses on the local network, and those matching `bypass`
/// (`*.example.com`, as Windows lists them), always go direct.
#[uniffi::export]
pub fn set_system_proxy(address: Option<String>, bypass: Vec<String>) -> Result<(), Error> {
    let next = match address
        .map(|a| a.trim().to_owned())
        .filter(|a| !a.is_empty())
    {
        None => None,
        Some(a) => {
            let full = if a.contains("://") {
                a
            } else {
                format!("http://{a}")
            };
            let address =
                Url::parse(&full).map_err(|e| Error::InvalidAddress(format!("proxy: {e}")))?;
            let bypass = bypass
                .iter()
                .map(|b| b.trim().to_ascii_lowercase())
                .filter(|b| !b.is_empty())
                .collect();
            Some(SystemProxy { address, bypass })
        }
    };
    *SYSTEM_PROXY.write().unwrap_or_else(|e| e.into_inner()) = next;
    Ok(())
}

fn proxy_for(url: &Url) -> Option<Url> {
    let guard = SYSTEM_PROXY.read().unwrap_or_else(|e| e.into_inner());
    let proxy = guard.as_ref()?;
    let host = url.host_str()?.to_ascii_lowercase();
    let bypassed = proxy.bypass.iter().any(|b| match b.split_once('*') {
        Some((head, tail)) => {
            host.len() >= head.len() + tail.len() && host.starts_with(head) && host.ends_with(tail)
        }
        None => host == *b,
    });
    (!bypassed && !crate::lines::is_lan_host(host)).then(|| proxy.address.clone())
}

/// What every client starts from: direct, or through the system proxy while one is set.
pub(crate) fn client_builder() -> reqwest::ClientBuilder {
    reqwest::Client::builder().proxy(reqwest::Proxy::custom(proxy_for))
}

/// No redirects: a server must never forward our credentials elsewhere.
pub fn http_client(identity: &ClientIdentity, timeout: Duration) -> Result<reqwest::Client, Error> {
    client_builder()
        .connect_timeout(Duration::from_secs(8))
        // Reverse proxies and NAS web servers drop idle keep-alive connections
        // quietly (nginx after 75 s, some after 15–60 s). Don't keep them long.
        .pool_idle_timeout(Duration::from_secs(20))
        .timeout(timeout)
        .user_agent(identity.user_agent.clone())
        .redirect(reqwest::redirect::Policy::none())
        .build()
        .map_err(|e| Error::Transport(format!("HTTP client: {e}")))
}

/// Keep request paths out of telemetry (they can contain account IDs).
/// A successful HTTP status only confirms the headers, not a complete body.
pub async fn send(
    provider: &str,
    req: reqwest::RequestBuilder,
) -> Result<reqwest::Response, Error> {
    let (client, request) = req.build_split();
    let request =
        request.map_err(|e| Error::InvalidArgument(format!("{provider}: bad request: {e}")))?;
    let method = request.method().clone();
    let what = format!("{provider} {method} {}", request.url().path());
    let started = Instant::now();
    // The stable app's stale-connection retry: a pooled connection the server
    // or a proxy already closed only shows when the request goes out. A read
    // (GET/HEAD) is repeated once on a new connection; anything else, a
    // refused connection or a timeout is reported as it is.
    let again = matches!(method, reqwest::Method::GET | reqwest::Method::HEAD)
        .then(|| request.try_clone())
        .flatten();
    let mut result = client.execute(request).await;
    if let (Err(e), Some(again)) = (&result, again) {
        if stale_connection(e) {
            log::emit(
                Level::Debug,
                &format!("operation=http provider={provider} method={method} stage=stale_retry"),
            );
            result = client.execute(again).await;
        }
    }
    let ms = started.elapsed().as_millis();
    match result {
        Ok(response) => {
            let status = response.status().as_u16();
            let checked =
                check_status(status).map_err(|e| e.context(&format!("{what} -> HTTP {status}")));
            let level = if checked.is_ok() {
                Level::Debug
            } else {
                Level::Warn
            };
            log::emit(level, &format!("operation=http provider={provider} method={method} stage=headers status={status} elapsedMs={ms}"));
            checked.map(|()| response)
        }
        Err(e) => {
            let err = Error::from(e).context(&what);
            log::emit(Level::Warn, &format!("operation=http provider={provider} method={method} stage=headers elapsedMs={ms} outcome=failed errorCode={}", err.code()));
            Err(err)
        }
    }
}

/// A pooled connection that was closed under us: not a refusal or a timeout,
/// and the server never answered this request.
fn stale_connection(e: &reqwest::Error) -> bool {
    if e.is_connect() || e.is_timeout() || e.is_status() || e.is_redirect() || e.is_decode() {
        return false;
    }
    let mut source: Option<&dyn std::error::Error> = Some(e);
    while let Some(err) = source {
        let text = err.to_string().to_ascii_lowercase();
        if [
            "connection closed",
            "connection reset",
            "broken pipe",
            "incomplete message",
            "connection was reset",
            "forcibly closed",
        ]
        .iter()
        .any(|s| text.contains(s))
        {
            return true;
        }
        source = err.source();
    }
    false
}

/// Reads a JSON body; a body that isn't JSON names the request.
pub async fn json(what: &str, response: reqwest::Response) -> Result<Value, Error> {
    let bytes = response
        .bytes()
        .await
        .map_err(|e| Error::from(e).context(what))?;
    serde_json::from_slice(&bytes)
        .map_err(|e| Error::InvalidResponse(format!("{what}: body is not JSON ({e})")))
}

/// A binary body, refused past `limit` instead of read to the end.
pub async fn bytes(
    what: &str,
    mut response: reqwest::Response,
    limit: usize,
) -> Result<Vec<u8>, Error> {
    let mut out = Vec::new();
    while let Some(chunk) = response
        .chunk()
        .await
        .map_err(|e| Error::from(e).context(what))?
    {
        if out.len() + chunk.len() > limit {
            return Err(Error::InvalidResponse(format!(
                "{what}: larger than {limit} bytes"
            )));
        }
        out.extend_from_slice(&chunk);
    }
    Ok(out)
}

/// One path segment. Ids come from the server and must not add path parts.
pub fn encode(segment: &str) -> String {
    url::form_urlencoded::byte_serialize(segment.as_bytes())
        .collect::<String>()
        .replace('+', "%20")
}

/// Providers send ids as numbers or strings; blank means absent.
pub fn json_str(v: &Value) -> Option<String> {
    match v {
        Value::String(s) if !s.trim().is_empty() => Some(s.clone()),
        Value::Number(n) => Some(n.to_string()),
        _ => None,
    }
}

/// Integer sent as a number or a numeric string.
pub fn json_i64(v: &Value) -> Option<i64> {
    v.as_i64()
        .or_else(|| v.as_str().and_then(|s| s.trim().parse().ok()))
}

pub fn json_i32(v: &Value) -> Option<i32> {
    json_i64(v).and_then(|n| i32::try_from(n).ok())
}

/// Flag sent as 1/0, true/false or "1"/"0".
pub fn json_flag(v: &Value) -> bool {
    match v {
        Value::Bool(b) => *b,
        other => json_i64(other) == Some(1),
    }
}

/// Not cryptographic: std's per-process random hash keys mixed with the
/// clock. Enough for nonces, session and device ids.
pub fn random_u64() -> u64 {
    use std::hash::{BuildHasher, Hasher};
    use std::sync::atomic::{AtomicU64, Ordering};
    static COUNTER: AtomicU64 = AtomicU64::new(0);
    let mut h = std::collections::hash_map::RandomState::new().build_hasher();
    h.write_u64(COUNTER.fetch_add(1, Ordering::Relaxed));
    h.write_u128(now_ms() as u128);
    h.finish()
}

pub fn random_hex(words: usize) -> String {
    (0..words)
        .map(|_| format!("{:016x}", random_u64()))
        .collect()
}

pub fn now_ms() -> i64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.as_millis() as i64)
        .unwrap_or(0)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn system_proxy_leaves_the_local_network_alone() {
        let to = |u: &str| proxy_for(&Url::parse(u).unwrap()).map(|p| p.to_string());
        assert_eq!(to("https://media.example/x"), None);
        set_system_proxy(
            Some("127.0.0.1:7890".into()),
            vec!["*.cn".into(), "<local>".into(), "10.*".into()],
        )
        .unwrap();
        assert_eq!(
            to("https://media.example/x").as_deref(),
            Some("http://127.0.0.1:7890/")
        );
        assert_eq!(to("https://a.cn/"), None);
        assert_eq!(to("http://192.168.1.5:8096/"), None);
        set_system_proxy(None, vec![]).unwrap();
        assert_eq!(to("https://media.example/x"), None);
    }

    #[test]
    fn addresses_are_checked_with_a_reason() {
        assert_eq!(
            base_url(" http://nas:8096/emby/ ").unwrap().as_str(),
            "http://nas:8096/emby"
        );
        for (bad, why) in [
            ("nas:8096", "only http"),
            ("http://u:p@nas", "username/password"),
            ("http://nas/?a=1", "?query"),
            ("ftp://nas", "only http"),
            ("", "relative URL"),
        ] {
            let msg = base_url(bad).unwrap_err().to_string();
            assert!(msg.contains(why), "{bad}: {msg}");
        }
    }

    #[test]
    fn lenient_json() {
        use serde_json::json;
        assert_eq!(json_str(&json!(12)), Some("12".into()));
        assert_eq!(json_str(&json!("  ")), None);
        assert_eq!(json_i64(&json!(" 42 ")), Some(42));
        assert!(json_flag(&json!(true)) && json_flag(&json!("1")) && json_flag(&json!(1)));
        assert!(!json_flag(&json!(0)) && !json_flag(&json!(null)) && !json_flag(&json!("yes")));
        assert_ne!(random_u64(), random_u64());
    }
}
