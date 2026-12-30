//! WebDAV config sync, file-compatible with the stable app
//! (lib/data/sync/webdav_sync.dart, lib/features/sync/webdav_service.dart).
//!
//! The engine owns the transport, the optional encryption and the
//! "who changed what" decision; the host owns the payload: it builds the
//! local JSON (`SyncHost::payload`) and merges a remote one into its
//! settings (`SyncHost::apply`). Cloud file:
//!
//! ```json
//! {"viora": 1, "from": "…", "rev": "…", "updatedAt": "…", "servers": [...], ...}
//! ```
//!
//! or, with a passphrase, `{"viora": 1, "encrypted": {"alg": "AES-256-GCM",
//! "kdf": "PBKDF2-SHA256", "iterations": 60000, "salt", "nonce", "data",
//! "mac"}}` (base64; salt 24 bytes, nonce 12, mac 16).
use std::sync::Arc;
use std::time::{Duration, Instant};

use aes_gcm::aead::{Aead, KeyInit};
use aes_gcm::{Aes256Gcm, Nonce};
use base64::engine::general_purpose::STANDARD as B64;
use base64::Engine as _;
use reqwest::{Method, StatusCode};
use serde_json::{json, Map, Value};
use sha1::{Digest, Sha1};
use url::Url;

use crate::error::EngineError as Error;
use crate::log::{emit, Level};
use crate::store::Store;

const ITERATIONS: u32 = 60_000;
/// Same key the stable app keeps its sync state under, scoped per file below.
const STATE_KEY: &str = "webdav.state";
/// Keys that change on every upload and so do not count as a change.
const VOLATILE: [&str; 3] = ["from", "rev", "updatedAt"];

#[derive(Clone, Debug, uniffi::Record)]
pub struct WebDavConfig {
    /// Folder URL, e.g. `https://dav.example.com/remote.php/dav/files/me/`.
    /// Without a scheme it is taken as https.
    pub url: String,
    /// File path under `url`, e.g. `Viora/config.json`.
    pub path: String,
    pub username: String,
    pub password: String,
    /// Empty: the cloud file is plain JSON.
    pub passphrase: String,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, uniffi::Enum)]
pub enum SyncMode {
    /// Pull, push or merge, whichever side changed.
    Auto,
    /// Overwrite the cloud file with this device's payload.
    Upload,
    /// Replace this device's settings with the cloud file.
    Download,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, uniffi::Enum)]
pub enum SyncAction {
    Unchanged,
    /// No cloud file yet: this device's payload was written.
    Created,
    Uploaded,
    Downloaded,
    /// Both sides changed: the cloud payload was merged in (no server removed) and the result uploaded.
    Merged,
}

#[derive(Clone, Debug, uniffi::Record)]
pub struct SyncOutcome {
    pub action: SyncAction,
    /// The device name the cloud file came from, when it says.
    pub from: Option<String>,
    /// What `SyncHost::apply` reported, when it ran.
    pub applied: Option<String>,
}

/// The host side of a sync: its settings as the sync JSON, and merging one in.
#[uniffi::export(with_foreign)]
pub trait SyncHost: Send + Sync {
    /// This device's payload (an object with `"viora": 1`), without rev/updatedAt.
    fn payload(&self) -> String;
    /// Merge a cloud payload. `replace_servers` false keeps servers missing from it.
    /// Returns a short summary for the person, e.g. "新增服务器 2 台".
    fn apply(&self, remote: String, replace_servers: bool) -> String;
}

/// Checks the address and account (PROPFIND on the folder).
#[uniffi::export(async_runtime = "tokio")]
pub async fn webdav_test(config: WebDavConfig) -> Result<(), Error> {
    let dav = Dav::new(&config)?;
    let base = dav.base.clone();
    let status = dav
        .send(
            Method::from_bytes(b"PROPFIND").expect("valid method"),
            base,
            None,
            &[("Depth", "0")],
        )
        .await?
        .0;
    if status != StatusCode::MULTI_STATUS && status != StatusCode::OK {
        return Err(dav.fail("PROPFIND", status));
    }
    Ok(())
}

/// One sync. Concurrent calls wait for each other. A cloud file changed by
/// another device between read and write is retried, up to three times.
#[uniffi::export(async_runtime = "tokio")]
pub async fn webdav_sync(
    store: Arc<Store>,
    config: WebDavConfig,
    host: Arc<dyn SyncHost>,
    mode: SyncMode,
) -> Result<SyncOutcome, Error> {
    static RUNNING: tokio::sync::Mutex<()> = tokio::sync::Mutex::const_new(());
    let _one = RUNNING.lock().await;
    let dav = Dav::new(&config)?;
    let started = Instant::now();
    for attempt in 1..=3 {
        let result = match sync_once(&store, &dav, &config, host.as_ref(), mode).await {
            Err(Conflict::Changed) if attempt < 3 => {
                emit(
                    Level::Info,
                    &format!("operation=webdav_sync mode={mode:?} attempt={attempt} outcome=conflict retry=true"),
                );
                continue;
            }
            Err(Conflict::Changed) => Err(Error::ServerError(
                "webdav: the cloud file kept changing on another device; sync again".into(),
            )),
            Err(Conflict::Failed(e)) => Err(e.context("webdav_sync")),
            Ok(outcome) => Ok(outcome),
        };
        let (level, outcome) = match &result {
            Ok(o) => (Level::Info, format!("{:?}", o.action)),
            Err(e) => (Level::Warn, format!("failed errorCode={}", e.code())),
        };
        let elapsed = started.elapsed().as_millis();
        emit(
            level,
            &format!("operation=webdav_sync mode={mode:?} attempt={attempt} outcome={outcome} elapsedMs={elapsed}"),
        );
        return result;
    }
    unreachable!("the last attempt returns")
}

/// Forget what was last synced: the next sync merges both sides.
#[uniffi::export]
pub fn webdav_reset(store: Arc<Store>, config: WebDavConfig) -> Result<(), Error> {
    store.set_setting(state_key(&config), None)
}

enum Conflict {
    /// Precondition failed: someone else wrote the file since it was read.
    Changed,
    Failed(Error),
}

impl From<Error> for Conflict {
    fn from(e: Error) -> Self {
        Conflict::Failed(e)
    }
}

#[derive(Default, serde::Deserialize)]
struct State {
    hash: Option<String>,
    rev: Option<String>,
}

// UniFFI maps an exception from an infallible String callback to an unwind.
// Convert only the host boundary. Never acknowledge a failed import or expose
// the foreign exception text, which can contain settings.
fn host_call(stage: &str, call: impl FnOnce() -> String) -> Result<String, Error> {
    std::panic::catch_unwind(std::panic::AssertUnwindSafe(call)).map_err(|_| {
        Error::Storage(format!(
            "webdav stage={stage}: 本机配置读写失败，未确认同步"
        ))
    })
}

async fn sync_once(
    store: &Store,
    dav: &Dav,
    config: &WebDavConfig,
    host: &dyn SyncHost,
    mode: SyncMode,
) -> Result<SyncOutcome, Conflict> {
    // A settings edit made during a slow GET must participate in the merge.
    // Using a stale pre-GET snapshot could classify that edit as "unchanged"
    // and replace the user's new servers with the cloud list.
    let remote = if mode == SyncMode::Upload {
        None
    } else {
        read_remote(dav, config).await?
    };
    let read_local = || {
        parse_payload(
            &host_call("payload", || host.payload())?,
            "SyncHost::payload",
        )
    };
    let local = read_local()?;
    let local_hash = hash_of(&local);
    let done = |action, from: Option<String>, applied| SyncOutcome {
        action,
        from,
        applied,
    };

    if mode == SyncMode::Upload {
        upload(store, dav, config, local, &local_hash, None, false).await?;
        return Ok(done(SyncAction::Uploaded, None, None));
    }
    let Some((remote, etag)) = remote else {
        if mode == SyncMode::Download {
            return Err(
                Error::ItemUnavailable("webdav: no config file in the cloud yet".into()).into(),
            );
        }
        upload(store, dav, config, local, &local_hash, None, true).await?;
        return Ok(done(SyncAction::Created, None, None));
    };
    let rev = remote.get("rev").and_then(Value::as_str).map(str::to_owned);
    let from = remote
        .get("from")
        .and_then(Value::as_str)
        .map(str::trim)
        .filter(|f| !f.is_empty())
        .map(str::to_owned);
    let state = if mode == SyncMode::Auto {
        load_state(store, config)?
    } else {
        State::default()
    };
    let remote_changed = rev.is_none() || rev != state.rev;
    let local_changed = Some(&local_hash) != state.hash.as_ref();

    if mode == SyncMode::Download || (remote_changed && !local_changed) {
        let text = Value::Object(remote).to_string();
        let applied = host_call("apply", || host.apply(text, true))?;
        let now = hash_of(&read_local()?);
        save_state(store, config, &now, rev.as_deref())?;
        return Ok(done(SyncAction::Downloaded, from, Some(applied)));
    }
    if !local_changed {
        return Ok(done(SyncAction::Unchanged, from, None));
    }
    let strong = etag.filter(|e| e.len() >= 2 && e.starts_with('"') && e.ends_with('"'));
    let (payload, hash, outcome) = if remote_changed {
        let text = serde_json::to_string(&remote).expect("JSON values serialize");
        let applied = host_call("apply", || host.apply(text, false))?;
        let merged = read_local()?;
        let merged_hash = hash_of(&merged);
        (
            merged,
            merged_hash,
            done(SyncAction::Merged, from, Some(applied)),
        )
    } else {
        (local, local_hash, done(SyncAction::Uploaded, None, None))
    };
    // Without If-Match the GET/PUT pair cannot be atomic. Check the entire
    // file, including legacy files with no revision, immediately before PUT.
    if strong.is_none()
        && read_remote(dav, config)
            .await?
            .is_none_or(|(current, _)| current != remote)
    {
        return Err(Conflict::Changed);
    }
    upload(store, dav, config, payload, &hash, strong.as_deref(), false).await?;
    Ok(outcome)
}

fn parse_payload(text: &str, what: &str) -> Result<Map<String, Value>, Error> {
    match serde_json::from_str::<Value>(text) {
        Ok(Value::Object(mut map)) if map.get("viora").is_some_and(Value::is_number) => {
            // The host also builds LAN payloads. Exclude this device's DAV settings
            // from both the cloud file and its change digest.
            map.remove("webdav");
            Ok(map)
        }
        _ => Err(Error::InvalidArgument(format!(
            "{what} must be a JSON object with a numeric \"viora\" version"
        ))),
    }
}

/// Digest of the payload without the fields that change on every upload.
fn hash_of(payload: &Map<String, Value>) -> String {
    let mut copy = payload.clone();
    for key in VOLATILE {
        copy.remove(key);
    }
    let digest = Sha1::digest(Value::Object(copy).to_string().as_bytes());
    digest.iter().map(|b| format!("{b:02x}")).collect()
}

/// One state per file: pointing at another URL or path starts over (merge).
fn state_key(config: &WebDavConfig) -> String {
    let digest = Sha1::digest(format!("{}\n{}", config.url.trim(), config.path.trim()).as_bytes());
    let id: String = digest.iter().take(6).map(|b| format!("{b:02x}")).collect();
    format!("{STATE_KEY}.{id}")
}

fn load_state(store: &Store, config: &WebDavConfig) -> Result<State, Error> {
    let Some(raw) = store.setting(state_key(config))? else {
        return Ok(State::default());
    };
    serde_json::from_str(&raw)
        .map_err(|e| Error::Storage(format!("webdav_sync stage=load_state: {e}")))
}

fn save_state(
    store: &Store,
    config: &WebDavConfig,
    hash: &str,
    rev: Option<&str>,
) -> Result<(), Error> {
    let value =
        json!({"hash": hash, "rev": rev, "at": crate::time::format_iso_ms(crate::net::now_ms())});
    store.set_setting(state_key(config), Some(value.to_string()))
}

async fn read_remote(
    dav: &Dav,
    config: &WebDavConfig,
) -> Result<Option<(Map<String, Value>, Option<String>)>, Error> {
    let (status, body, etag) = dav.send(Method::GET, dav.file.clone(), None, &[]).await?;
    if status == StatusCode::NOT_FOUND {
        return Ok(None);
    }
    if status != StatusCode::OK {
        return Err(dav.fail("GET", status));
    }
    Ok(Some((decode_remote(&body, &config.passphrase)?, etag)))
}

fn decode_remote(body: &[u8], passphrase: &str) -> Result<Map<String, Value>, Error> {
    let not_viora =
        || Error::InvalidResponse("webdav: the cloud file is not a Viora config".into());
    let Ok(Value::Object(mut file)) = serde_json::from_slice::<Value>(body) else {
        return Err(not_viora());
    };
    if let Some(sealed) = file.get("encrypted").filter(|e| e.is_object()) {
        file = decrypt(sealed, passphrase)?;
    }
    if !file.get("viora").is_some_and(Value::is_number) {
        return Err(not_viora());
    }
    // Older clients included their connection settings, even in encrypted files.
    file.remove("webdav");
    Ok(file)
}

async fn upload(
    store: &Store,
    dav: &Dav,
    config: &WebDavConfig,
    payload: Map<String, Value>,
    hash: &str,
    if_match: Option<&str>,
    create_only: bool,
) -> Result<(), Conflict> {
    let rev = crate::net::random_hex(2);
    let mut file = payload;
    file.insert("rev".into(), Value::String(rev.clone()));
    file.insert(
        "updatedAt".into(),
        Value::String(crate::time::format_iso_ms(crate::net::now_ms())),
    );
    if !config.passphrase.is_empty() {
        file = encrypt(&file, &config.passphrase)?;
    }
    let body = serde_json::to_vec_pretty(&Value::Object(file)).expect("JSON values serialize");
    dav.write(body, if_match, create_only).await?;
    save_state(store, config, hash, Some(&rev))?;
    Ok(())
}

fn key(passphrase: &str, salt: &[u8], iterations: u32) -> [u8; 32] {
    let mut out = [0u8; 32];
    pbkdf2::pbkdf2_hmac::<sha2::Sha256>(passphrase.as_bytes(), salt, iterations, &mut out);
    out
}

fn random_bytes<const N: usize>() -> Result<[u8; N], Error> {
    let mut out = [0u8; N];
    getrandom::getrandom(&mut out)
        .map_err(|e| Error::Unsupported(format!("no system randomness for encryption: {e}")))?;
    Ok(out)
}

pub(crate) fn encrypt(
    payload: &Map<String, Value>,
    passphrase: &str,
) -> Result<Map<String, Value>, Error> {
    let salt: [u8; 24] = random_bytes()?;
    let nonce: [u8; 12] = random_bytes()?;
    let cipher = Aes256Gcm::new(&key(passphrase, &salt, ITERATIONS).into());
    let clear = Value::Object(payload.clone()).to_string();
    let mut sealed = cipher
        .encrypt(Nonce::from_slice(&nonce), clear.as_bytes())
        .map_err(|_| Error::Unsupported("AES-GCM encryption failed".into()))?;
    let mac = sealed.split_off(sealed.len() - 16);
    let mut file = Map::new();
    file.insert(
        "viora".into(),
        payload.get("viora").cloned().unwrap_or(json!(1)),
    );
    file.insert(
        "encrypted".into(),
        json!({
            "alg": "AES-256-GCM",
            "kdf": "PBKDF2-SHA256",
            "iterations": ITERATIONS,
            "salt": B64.encode(salt),
            "nonce": B64.encode(nonce),
            "data": B64.encode(&sealed),
            "mac": B64.encode(&mac),
        }),
    );
    Ok(file)
}

pub(crate) fn decrypt(sealed: &Value, passphrase: &str) -> Result<Map<String, Value>, Error> {
    if passphrase.is_empty() {
        return Err(Error::InvalidArgument(
            "webdav: the cloud file is encrypted; set the passphrase".into(),
        ));
    }
    let bad = || Error::InvalidResponse("webdav: malformed encrypted cloud file".into());
    let field = |k: &str| {
        sealed
            .get(k)
            .and_then(Value::as_str)
            .and_then(|s| B64.decode(s).ok())
            .ok_or_else(bad)
    };
    let (salt, nonce, mut data, mac) = (
        field("salt")?,
        field("nonce")?,
        field("data")?,
        field("mac")?,
    );
    let iterations = sealed
        .get("iterations")
        .and_then(Value::as_u64)
        .map_or(Ok(ITERATIONS), |i| u32::try_from(i).map_err(|_| bad()))?;
    if nonce.len() != 12 || mac.len() != 16 || iterations == 0 {
        return Err(bad());
    }
    data.extend_from_slice(&mac);
    let cipher = Aes256Gcm::new(&key(passphrase, &salt, iterations).into());
    let clear = cipher
        .decrypt(Nonce::from_slice(&nonce), data.as_slice())
        .map_err(|_| {
            Error::AuthRejected("webdav: the passphrase does not decrypt the cloud file".into())
        })?;
    match serde_json::from_slice::<Value>(&clear) {
        Ok(Value::Object(map)) => Ok(map),
        _ => Err(bad()),
    }
}

struct Dav {
    http: reqwest::Client,
    base: Url,
    file: Url,
    dirs: Vec<Url>,
    auth: Option<String>,
}

impl Dav {
    fn new(config: &WebDavConfig) -> Result<Self, Error> {
        let raw = config.url.trim();
        let raw = if raw.contains("://") {
            raw.to_owned()
        } else {
            format!("https://{raw}")
        };
        let mut base = crate::net::base_url(&raw)?;
        base.set_path(&format!("{}/", base.path().trim_end_matches('/')));
        let segments: Vec<&str> = config
            .path
            .split('/')
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .collect();
        if segments.is_empty() {
            return Err(Error::InvalidArgument("webdav file path is empty".into()));
        }
        let join = |parts: &[&str], dir: bool| {
            let mut path = parts
                .iter()
                .map(|s| crate::net::encode(s))
                .collect::<Vec<_>>()
                .join("/");
            if dir {
                path.push('/');
            }
            base.join(&path)
                .map_err(|e| Error::InvalidArgument(format!("webdav path {:?}: {e}", config.path)))
        };
        let file = join(&segments, false)?;
        let dirs = (1..segments.len())
            .map(|i| join(&segments[..i], true))
            .collect::<Result<Vec<_>, _>>()?;
        let auth = (!config.username.is_empty() || !config.password.is_empty()).then(|| {
            format!(
                "Basic {}",
                B64.encode(format!("{}:{}", config.username, config.password))
            )
        });
        let http = crate::net::client_builder()
            .connect_timeout(Duration::from_secs(10))
            .timeout(Duration::from_secs(30))
            .user_agent("Viora")
            .redirect(reqwest::redirect::Policy::limited(3))
            .build()
            .map_err(|e| Error::Transport(format!("webdav client: {e}")))?;
        Ok(Self {
            http,
            base,
            file,
            dirs,
            auth,
        })
    }

    /// Status, body and ETag. Only transport failures are errors here.
    async fn send(
        &self,
        method: Method,
        url: Url,
        body: Option<Vec<u8>>,
        headers: &[(&str, &str)],
    ) -> Result<(StatusCode, Vec<u8>, Option<String>), Error> {
        let label = format!("webdav {method} {}", url.path());
        let mut req = self.http.request(method, url);
        if let Some(auth) = &self.auth {
            req = req.header("Authorization", auth);
        }
        for (k, v) in headers {
            req = req.header(*k, *v);
        }
        if let Some(body) = body {
            req = req
                .header("Content-Type", "application/json; charset=utf-8")
                .body(body);
        }
        let started = Instant::now();
        let response = req.send().await.map_err(|e| {
            let e = e.without_url();
            if e.is_timeout() {
                Error::Timeout(format!("{label}: {e}"))
            } else {
                Error::Transport(format!("{label}: {e}"))
            }
        })?;
        let status = response.status();
        emit(
            Level::Debug,
            &format!(
                "{label} -> {} ({} ms)",
                status.as_u16(),
                started.elapsed().as_millis()
            ),
        );
        let etag = response
            .headers()
            .get("etag")
            .and_then(|v| v.to_str().ok())
            .map(str::to_owned);
        let bytes = response
            .bytes()
            .await
            .map_err(|e| Error::Transport(format!("{label}: body: {}", e.without_url())))?;
        Ok((status, bytes.to_vec(), etag))
    }

    fn fail(&self, action: &str, status: StatusCode) -> Error {
        let at = format!(
            "webdav {action} {} -> HTTP {}",
            self.file.path(),
            status.as_u16()
        );
        match status.as_u16() {
            401 => Error::AuthRejected(format!("{at}: wrong WebDAV username or password")),
            403 => Error::AuthRejected(format!("{at}: the account may not access this path")),
            404 => Error::ItemUnavailable(format!("{at}: path does not exist")),
            405 => Error::Unsupported(format!(
                "{at}: this location is read-only; pick a writable folder"
            )),
            507 => Error::ServerError(format!("{at}: no space left on the WebDAV server")),
            s if s >= 500 => Error::ServerError(at),
            _ => Error::InvalidResponse(at),
        }
    }

    /// PUT, creating missing folders once. 412 is a conflict.
    async fn write(
        &self,
        body: Vec<u8>,
        if_match: Option<&str>,
        create_only: bool,
    ) -> Result<(), Conflict> {
        let mut headers = Vec::new();
        if let Some(tag) = if_match {
            headers.push(("If-Match", tag));
        }
        if create_only {
            headers.push(("If-None-Match", "*"));
        }
        let mut status = self
            .send(Method::PUT, self.file.clone(), Some(body.clone()), &headers)
            .await?
            .0;
        // Missing parent folder: most servers say 409 or 404, some (nginx, Alist) 405.
        if matches!(status.as_u16(), 404 | 405 | 409) && !self.dirs.is_empty() {
            for dir in &self.dirs {
                let made = self
                    .send(
                        Method::from_bytes(b"MKCOL").expect("valid method"),
                        dir.clone(),
                        None,
                        &[],
                    )
                    .await?
                    .0;
                // 201 created; 405 already exists.
                if !matches!(made.as_u16(), 200 | 201 | 405) {
                    return Err(self.fail("MKCOL", made).into());
                }
            }
            status = self
                .send(Method::PUT, self.file.clone(), Some(body), &headers)
                .await?
                .0;
        }
        match status.as_u16() {
            200 | 201 | 204 => Ok(()),
            412 => Err(Conflict::Changed),
            _ => Err(self.fail("PUT", status).into()),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn config(passphrase: &str) -> WebDavConfig {
        WebDavConfig {
            url: "dav.example.com/dav".into(),
            path: "/Viora/sub dir/config.json".into(),
            username: "u".into(),
            password: "p".into(),
            passphrase: passphrase.into(),
        }
    }

    #[test]
    fn paths_resolve_like_the_stable_app() {
        let dav = Dav::new(&config("")).unwrap();
        assert_eq!(
            dav.file.as_str(),
            "https://dav.example.com/dav/Viora/sub%20dir/config.json"
        );
        let dirs: Vec<_> = dav.dirs.iter().map(Url::as_str).collect();
        assert_eq!(
            dirs,
            [
                "https://dav.example.com/dav/Viora/",
                "https://dav.example.com/dav/Viora/sub%20dir/"
            ]
        );
        assert_eq!(dav.auth.as_deref(), Some("Basic dTpw"));
        let mut empty = config("");
        empty.path = " / ".into();
        assert!(matches!(Dav::new(&empty), Err(Error::InvalidArgument(_))));
    }

    #[test]
    fn encryption_round_trips_and_names_a_wrong_passphrase() {
        let payload = parse_payload(r#"{"viora":1,"servers":[{"name":"家"}]}"#, "t").unwrap();
        let file = encrypt(&payload, "口令").unwrap();
        assert_eq!(file["viora"], 1);
        assert_eq!(file["encrypted"]["iterations"], ITERATIONS);
        assert!(!Value::Object(file.clone()).to_string().contains("家"));
        assert_eq!(decrypt(&file["encrypted"], "口令").unwrap(), payload);
        assert!(matches!(
            decrypt(&file["encrypted"], "错的"),
            Err(Error::AuthRejected(_))
        ));
        assert!(matches!(
            decrypt(&file["encrypted"], ""),
            Err(Error::InvalidArgument(_))
        ));
    }

    /// Sealed outside this code (Python `cryptography`, the same standard
    /// PBKDF2-SHA256 + AES-256-GCM the stable app's Dart package uses).
    #[test]
    fn decrypts_a_file_sealed_by_another_implementation() {
        let file: Value = serde_json::from_str(
            r#"{"viora": 1, "encrypted": {"alg": "AES-256-GCM", "kdf": "PBKDF2-SHA256", "iterations": 60000,
            "salt": "803gPEYF7ptaJko38Z03Z+cn2hYYQ33d", "nonce": "DVgryQ6xDATcF2ko",
            "data": "KiRpEYQ0KSNy5yqKFY6i9kxpWS//huhX6H+z+DghjtsdR9/cJKzFnC/cEM8wAlJ/0AM0S0tfqhPRXXGfggJ4fPevaPSni3VVROW88soakQgcGmyIZ33uDqZKdg==",
            "mac": "rwJQ3GSNrwg9whTG++i5Yg=="}}"#,
        )
        .unwrap();
        let clear = decrypt(&file["encrypted"], "口令").unwrap();
        assert_eq!(clear["from"], "Windows · 书房");
        assert_eq!(clear["servers"][0]["name"], "家");
    }

    #[test]
    fn webdav_settings_stay_local_even_with_legacy_cloud_files() {
        let legacy = json!({
            "viora": 1, "servers": ["home"],
            "webdav": {"url": "https://dav", "username": "me", "password": "pw", "passphrase": "key"}
        });
        let expected = json!({"viora": 1, "servers": ["home"]});
        let local = parse_payload(&legacy.to_string(), "host").unwrap();
        assert_eq!(&local, expected.as_object().unwrap());
        let sealed = encrypt(legacy.as_object().unwrap(), "key").unwrap();
        for file in [legacy, Value::Object(sealed)] {
            let remote = decode_remote(&serde_json::to_vec(&file).unwrap(), "key").unwrap();
            assert_eq!(remote, local);
        }
    }

    #[test]
    fn hash_ignores_upload_bookkeeping_only() {
        let a = parse_payload(
            r#"{"viora":1,"from":"TV","rev":"1","tmdb":{"key":"k"}}"#,
            "t",
        )
        .unwrap();
        let b = parse_payload(
            r#"{"tmdb":{"key":"k"},"viora":1,"from":"PC","updatedAt":"x"}"#,
            "t",
        )
        .unwrap();
        let c = parse_payload(r#"{"viora":1,"tmdb":{"key":"other"}}"#, "t").unwrap();
        assert_eq!(hash_of(&a), hash_of(&b));
        assert_ne!(hash_of(&a), hash_of(&c));
    }

    #[test]
    fn state_is_per_file() {
        let mut other = config("");
        other.path = "Viora/other.json".into();
        assert_ne!(state_key(&config("")), state_key(&other));
    }
}
