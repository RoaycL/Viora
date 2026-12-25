//! Several addresses ("lines") per server, the stable app's rules
//! (EmbyClient.probe / probeAll / line): each line is timed three times on
//! the public info endpoint (median; 401/403 still count as reachable, a
//! UA-filtering server says why at sign-in), then — when signed in — a line
//! must also read something with the session, or it counts as down (a
//! proxy that forwards only some paths, a web login page). The chosen line
//! is the user's pick, else the fastest, else the first. A line marked
//! `proxied` is reached through the reverse proxy.
use std::time::{Duration, Instant};

use url::Url;

use crate::ffi::ServerAccount;
use crate::models::ServerKind;
use crate::store::{ServerLine, ServerRecord};
use crate::tmdb::proxify;
use crate::{ClientIdentity, Error};

/// A host on the local network: private IPv4, localhost, `.local` / `.lan` / `.home`,
/// or a bare name such as `nas`. The outside reverse proxy can't reach these.
#[uniffi::export]
pub fn is_lan_host(host: String) -> bool {
    let h = host.trim().to_ascii_lowercase();
    if h.is_empty() {
        return false;
    }
    if h == "localhost" || [".local", ".lan", ".home"].iter().any(|s| h.ends_with(s)) {
        return true;
    }
    let bare = h.trim_start_matches('[').trim_end_matches(']');
    match bare.parse::<std::net::IpAddr>() {
        Ok(std::net::IpAddr::V4(ip)) => ip.is_private() || ip.is_loopback() || ip.is_link_local(),
        Ok(std::net::IpAddr::V6(ip)) => {
            ip.is_loopback() || ip.is_unique_local() || ip.is_unicast_link_local()
        }
        Err(_) => !h.contains('.'),
    }
}

/// The address to give `ServerAccount::new` for this line. A line marked for the
/// reverse proxy goes direct when its host is on the local network.
#[uniffi::export]
pub fn line_address(line: ServerLine, proxy_base: String) -> Result<String, Error> {
    let url = crate::net::base_url(&line.url)?;
    if !line.proxied || is_lan_host(url.host_str().unwrap_or_default().to_owned()) {
        return Ok(url.to_string().trim_end_matches('/').to_owned());
    }
    if proxy_base.trim().is_empty() {
        return Err(Error::InvalidArgument(
            "this line goes through the reverse proxy, but no proxy address is set".into(),
        ));
    }
    crate::net::base_url(proxy_base.trim())?;
    Ok(proxify(&url, &proxy_base).trim_end_matches('/').to_owned())
}

/// The user's pick, else the fastest measured, else the first.
#[uniffi::export]
pub fn best_line(server: ServerRecord) -> Option<ServerLine> {
    if let Some(id) = &server.active_line_id {
        if let Some(l) = server.lines.iter().find(|l| &l.id == id) {
            return Some(l.clone());
        }
    }
    server
        .lines
        .iter()
        .filter(|l| l.latency_ms.is_some())
        .min_by_key(|l| l.latency_ms)
        .or(server.lines.first())
        .cloned()
}

/// Median of three timings, or None when unreachable.
async fn time_line(account: &ServerAccount, deadline: Instant) -> Option<i32> {
    let mut samples = Vec::new();
    for _ in 0..3 {
        let left = deadline.saturating_duration_since(Instant::now());
        if left.is_zero() {
            break;
        }
        let started = Instant::now();
        match tokio::time::timeout(left, account.public_info()).await {
            Ok(Ok(_) | Err(Error::AuthRejected(_))) => {
                samples.push(i32::try_from(started.elapsed().as_millis()).unwrap_or(i32::MAX));
            }
            _ => break,
        }
    }
    samples.sort_unstable();
    samples.get(samples.len() / 2).copied()
}

/// What to probe: one server's lines and, when signed in, its session.
#[derive(Clone, uniffi::Record)]
pub struct LineProbe {
    pub kind: ServerKind,
    pub username: String,
    pub lines: Vec<ServerLine>,
    pub proxy_base: String,
    pub user_id: Option<String>,
    pub token: Option<String>,
    /// Whole probe, 1–60 s.
    pub timeout_ms: u32,
}

impl std::fmt::Debug for LineProbe {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("LineProbe")
            .field("kind", &self.kind)
            .field("lines", &self.lines.len())
            .finish_non_exhaustive()
    }
}

/// Times every line at once and returns them with `latency_ms` set (None
/// = down). With `user_id` and `token`, a line must also read the library
/// list with that session.
#[uniffi::export(async_runtime = "tokio")]
pub async fn probe_lines(probe: LineProbe, identity: ClientIdentity) -> Vec<ServerLine> {
    let LineProbe {
        kind,
        username,
        lines,
        proxy_base,
        user_id,
        token,
        timeout_ms,
    } = probe;
    let budget = Duration::from_millis(u64::from(timeout_ms.clamp(1000, 60_000)));
    let deadline = Instant::now() + budget;
    let mut tasks = tokio::task::JoinSet::new();
    for (i, line) in lines.iter().cloned().enumerate() {
        let (identity, proxy, username) = (identity.clone(), proxy_base.clone(), username.clone());
        let session = user_id.clone().zip(token.clone());
        tasks.spawn(async move {
            let Ok(address) = line_address(line, proxy) else {
                return (i, None);
            };
            let user = if username.trim().is_empty() { "-".to_owned() } else { username };
            let Ok(account) = ServerAccount::new(kind, address, user, identity) else {
                return (i, None);
            };
            let latency = time_line(&account, deadline).await;
            let Some(ms) = latency else { return (i, None) };
            if let Some((uid, tok)) = session {
                if account.restore(uid, tok).await.is_err() {
                    return (i, None);
                }
                let left = deadline.saturating_duration_since(Instant::now()).max(Duration::from_secs(2));
                let reads = tokio::time::timeout(left, account.libraries()).await;
                if !matches!(reads, Ok(Ok(_))) {
                    crate::log::emit(
                        crate::log::Level::Info,
                        "probe: line reachable but the session can't read through it; counted as down",
                    );
                    return (i, None);
                }
            }
            (i, Some(ms))
        });
    }
    let mut out = lines;
    for l in &mut out {
        l.latency_ms = None;
    }
    while let Some(done) = tasks.join_next().await {
        if let Ok((i, ms)) = done {
            out[i].latency_ms = ms;
        }
    }
    out
}

/// Whether an address typed for a line is usable (for the form).
#[uniffi::export]
pub fn line_url_valid(url: String) -> bool {
    crate::net::base_url(&url).is_ok() && Url::parse(url.trim()).is_ok()
}

#[cfg(test)]
mod tests {
    use super::*;

    fn line(id: &str, url: &str, proxied: bool, latency: Option<i32>) -> ServerLine {
        ServerLine {
            id: id.into(),
            name: id.into(),
            url: url.into(),
            proxied,
            latency_ms: latency,
        }
    }

    #[test]
    fn proxied_lines_use_the_proxy_form() {
        assert_eq!(
            line_address(
                line("a", "https://e.example:8443/", true, None),
                "https://p.example/x/".into()
            )
            .unwrap(),
            "https://p.example/x/https/e.example/8443"
        );
        assert_eq!(
            line_address(
                line("a", "http://192.168.1.2:8096", false, None),
                String::new()
            )
            .unwrap(),
            "http://192.168.1.2:8096"
        );
        assert!(line_address(line("a", "https://e.example", true, None), String::new()).is_err());
    }

    #[test]
    fn local_addresses_skip_the_proxy() {
        for host in [
            "192.168.1.2",
            "10.0.0.9",
            "172.20.0.1",
            "nas",
            "nas.local",
            "[fd00::1]",
        ] {
            assert!(is_lan_host(host.into()), "{host}");
            let url = format!("http://{host}:8096");
            assert_eq!(
                line_address(line("a", &url, true, None), "https://p.example".into()).unwrap(),
                url
            );
        }
        for host in ["172.32.0.1", "8.8.8.8", "emby.example.com", ""] {
            assert!(!is_lan_host(host.into()), "{host}");
        }
    }
}
