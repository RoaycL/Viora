//! Shared plumbing for the provider clients: address checks, the HTTP
//! client, request logging, lenient JSON reads and random ids.
use std::time::{Duration, Instant};

use serde_json::Value;
use url::Url;

use crate::error::check_status;
use crate::log::{self, Level};
use crate::{ClientIdentity, Error};

/// Server address → base URL without trailing slash. Credentials, query
/// and fragment are refused: they would leak into every request and log.
pub fn base_url(address: &str) -> Result<Url, Error> {
    let trimmed = address.trim();
    let bad = |why: &str| Error::InvalidAddress(format!("{why}: {trimmed:?}"));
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

/// No redirects: a server must never forward our credentials elsewhere.
pub fn http_client(identity: &ClientIdentity, timeout: Duration) -> Result<reqwest::Client, Error> {
    reqwest::Client::builder()
        .connect_timeout(Duration::from_secs(8))
        .timeout(timeout)
        .user_agent(identity.user_agent.clone())
        .redirect(reqwest::redirect::Policy::none())
        .build()
        .map_err(|e| Error::Transport(format!("HTTP client: {e}")))
}

/// Sends, logs `provider METHOD /path -> status (ms)` without the query
/// (tokens live there), and maps the status. Returns the 2xx response.
pub async fn send(
    provider: &str,
    req: reqwest::RequestBuilder,
) -> Result<reqwest::Response, Error> {
    let (client, request) = req.build_split();
    let request =
        request.map_err(|e| Error::InvalidArgument(format!("{provider}: bad request: {e}")))?;
    let what = format!("{provider} {} {}", request.method(), request.url().path());
    let started = Instant::now();
    let result = client.execute(request).await;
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
            log::emit(level, &format!("{what} -> {status} ({ms} ms)"));
            checked.map(|()| response)
        }
        Err(e) => {
            let err = Error::from(e).context(&what);
            log::emit(Level::Warn, &format!("{err} ({ms} ms)"));
            Err(err)
        }
    }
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
