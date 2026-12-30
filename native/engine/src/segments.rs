//! Intro / recap / credits / preview lookup for one playable file, the
//! network half of `viora_core::segments` (which holds the rules). Same
//! sources and order as the stable app (lib/features/segments/segment_service.dart):
//! media-server markers first, then TheIntroDB / IntroDB / PublicMetaDB in
//! the configured order, then chapter names. Every source runs at once
//! under one deadline (6 s by default); playback never waits for it.
//! Results are cached in the Store: seven days, or one hour when nothing
//! was found, and nothing is cached while any source failed.
pub mod session;

use std::sync::Arc;
use std::time::Duration;

use serde_json::{json, Map, Value};
use sha2::{Digest, Sha256};
use url::Url;
use viora_core::segments::{self as rules, Candidate, Failure, SegmentKind};

use crate::models::{ItemKind, MediaItem};
use crate::net::now_ms;
use crate::store::Store;
use crate::Error;

pub use viora_core::segments::{ServerChapter, ServerMediaSegment};

#[derive(Clone, Copy, Debug, PartialEq, Eq, uniffi::Enum)]
pub enum SegmentType {
    Intro,
    Recap,
    Credits,
    Preview,
}

impl From<SegmentKind> for SegmentType {
    fn from(kind: SegmentKind) -> Self {
        match kind {
            SegmentKind::Intro => Self::Intro,
            SegmentKind::Recap => Self::Recap,
            SegmentKind::Credits => Self::Credits,
            SegmentKind::Preview => Self::Preview,
        }
    }
}

/// One online database. `id` is theintrodb, introdb or publicmetadb.
#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct SegmentProviderConfig {
    pub id: String,
    pub base_url: String,
    /// Personal key, if the user has one (PublicMetaDB needs it).
    pub api_key: String,
    pub enabled: bool,
}

#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct SegmentConfig {
    /// Online databases, in priority order.
    pub providers: Vec<SegmentProviderConfig>,
    /// Markers the media server stores (Jellyfin media segments, Emby
    /// chapter markers, Plex markers).
    pub server_markers: bool,
    /// Chapters named like OP / ED / 片头 / 片尾, as the last resort.
    pub chapter_names: bool,
    /// 0 means the default 6 s.
    pub timeout_ms: i64,
}

/// The stable app's defaults: all three databases, PublicMetaDB off (it
/// needs a personal key), server markers and chapter names on.
#[uniffi::export]
pub fn segment_config_defaults() -> SegmentConfig {
    let provider = |id: &str, url: &str| SegmentProviderConfig {
        id: id.to_owned(),
        base_url: url.to_owned(),
        api_key: String::new(),
        enabled: id != PUBLICMETADB,
    };
    SegmentConfig {
        providers: vec![
            provider(THEINTRODB, "https://api.theintrodb.org/v4"),
            provider(INTRODB, "https://api.introdb.app"),
            provider(PUBLICMETADB, "https://publicmetadb.com"),
        ],
        server_markers: true,
        chapter_names: true,
        timeout_ms: 0,
    }
}

/// The stable app's 片头片尾 settings (the JSON saved as `config.segments`, synced as
/// is) plus the vault's keys (provider id to key) as a lookup config. Order and
/// switches come from the settings; unknown ids are dropped and missing ones added
/// with defaults. `use_proxy` sends the databases through `proxy_base` when set.
#[uniffi::export]
pub fn segment_config_from_settings(
    settings_json: Option<String>,
    keys: std::collections::HashMap<String, String>,
    proxy_base: String,
) -> SegmentConfig {
    let defaults = segment_config_defaults();
    let saved: Map<String, Value> = settings_json
        .and_then(|raw| serde_json::from_str(&raw).ok())
        .unwrap_or_default();
    let via_proxy = saved.get("use_proxy").and_then(Value::as_bool) == Some(true)
        && !proxy_base.trim().is_empty();
    let mut providers: Vec<SegmentProviderConfig> = Vec::new();
    for row in saved
        .get("providers")
        .and_then(Value::as_array)
        .into_iter()
        .flatten()
    {
        let Some(id) = row["id"].as_str() else {
            continue;
        };
        let Some(default) = defaults.providers.iter().find(|p| p.id == id) else {
            continue;
        };
        if providers.iter().any(|p| p.id == id) {
            continue;
        }
        let base = row["base_url"]
            .as_str()
            .map(str::trim)
            .filter(|u| Url::parse(u).is_ok_and(|u| matches!(u.scheme(), "http" | "https")))
            .unwrap_or(&default.base_url);
        providers.push(SegmentProviderConfig {
            id: id.to_owned(),
            base_url: base.trim_end_matches('/').to_owned(),
            api_key: String::new(),
            enabled: row["enabled"].as_bool().unwrap_or(true),
        });
    }
    for default in &defaults.providers {
        if !providers.iter().any(|p| p.id == default.id) {
            providers.push(default.clone());
        }
    }
    for p in &mut providers {
        p.api_key = keys
            .get(&p.id)
            .map(|k| k.trim().to_owned())
            .unwrap_or_default();
        if via_proxy {
            if let Ok(url) = Url::parse(&p.base_url) {
                p.base_url = crate::tmdb::proxify(&url, &proxy_base)
                    .trim_end_matches('/')
                    .to_owned();
            }
        }
    }
    let flag = |key: &str| saved.get(key).and_then(Value::as_bool).unwrap_or(true);
    SegmentConfig {
        providers,
        server_markers: flag("server_markers"),
        chapter_names: flag("chapter_names"),
        timeout_ms: 0,
    }
}

#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct SkipSegment {
    pub kind: SegmentType,
    pub start_ms: i64,
    pub end_ms: i64,
    /// server, chapters, theintrodb, introdb or publicmetadb.
    pub provider: String,
    pub confidence: f64,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, uniffi::Enum)]
pub enum SegmentFailureKind {
    Timeout,
    Unauthorized,
    RateLimited,
    Unavailable,
    InvalidResponse,
}

#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct SegmentFailure {
    pub provider: String,
    pub kind: SegmentFailureKind,
}

#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct SegmentResult {
    /// Sorted by start; ready for `viora_core::segments::SkipController`.
    pub segments: Vec<SkipSegment>,
    /// Sources that failed this time (the result is then not cached).
    pub failures: Vec<SegmentFailure>,
    pub from_cache: bool,
}

pub const THEINTRODB: &str = "theintrodb";
pub const INTRODB: &str = "introdb";
pub const PUBLICMETADB: &str = "publicmetadb";
const DEFAULT_TIMEOUT: Duration = Duration::from_secs(6);
const MAX_BODY: usize = 1024 * 1024;
const CACHE_LIMIT: i64 = 256;

/// What the online databases are asked about. TV ids identify the series.
#[derive(Clone, Debug, PartialEq)]
pub struct Lookup {
    pub query: rules::Query,
    episode_id: Option<String>,
    pub tmdb_id: Option<i64>,
    pub imdb_id: Option<String>,
}

impl Lookup {
    /// `title` is the series for an episode, else the item itself.
    pub fn new(item: &MediaItem, title: &MediaItem, duration_ms: i64) -> Option<Self> {
        let kind = match item.kind {
            ItemKind::Movie => rules::MediaKind::Movie,
            ItemKind::Episode => rules::MediaKind::Episode,
            _ => return None,
        };
        Some(Self {
            episode_id: (item.kind == ItemKind::Episode).then(|| item.id.clone()),
            query: rules::Query {
                kind,
                season: item.season_number,
                episode: item.episode_number,
                duration_ms,
            },
            tmdb_id: title
                .tmdb_id
                .as_deref()
                .and_then(|s| s.trim().parse().ok())
                .filter(|&n: &i64| n > 0),
            imdb_id: title.imdb_id.clone().filter(|s| {
                s.len() > 2 && s.starts_with("tt") && s[2..].bytes().all(|b| b.is_ascii_digit())
            }),
        })
    }

    fn is_movie(&self) -> bool {
        self.query.kind == rules::MediaKind::Movie
    }
}

/// Server markers and chapters as the provider client read them.
#[derive(Clone, Debug, Default, PartialEq)]
pub struct ServerMarkers {
    pub media_segments: Vec<ServerMediaSegment>,
    pub chapters: Vec<ServerChapter>,
}

/// One source's outcome: candidates, or why there are none.
type Reply = Result<Vec<Candidate>, Failure>;

fn failure_kind(failure: Failure) -> SegmentFailureKind {
    match failure {
        Failure::Timeout => SegmentFailureKind::Timeout,
        Failure::Unauthorized => SegmentFailureKind::Unauthorized,
        Failure::RateLimited => SegmentFailureKind::RateLimited,
        Failure::Unavailable => SegmentFailureKind::Unavailable,
        Failure::InvalidResponse => SegmentFailureKind::InvalidResponse,
    }
}

fn server_failure(error: &Error) -> Failure {
    match error {
        Error::Timeout(_) => Failure::Timeout,
        Error::AuthRejected(_) | Error::NotSignedIn(_) => Failure::Unauthorized,
        Error::InvalidResponse(_) => Failure::InvalidResponse,
        _ => Failure::Unavailable,
    }
}

/// Runs the lookup. `markers` fetches this file's server markers (only
/// called when server markers or chapter names are on). `account` keeps one
/// account's cache apart from another's; it is hashed before storage.
pub async fn resolve<F>(
    store: &Store,
    config: &SegmentConfig,
    lookup: &Lookup,
    account: &str,
    source_id: &str,
    user_agent: &str,
    markers: F,
) -> Result<SegmentResult, Error>
where
    F: std::future::Future<Output = Result<ServerMarkers, Error>>,
{
    let empty = SegmentResult {
        segments: Vec::new(),
        failures: Vec::new(),
        from_cache: false,
    };
    let duration = lookup.query.duration_ms;
    if !lookup.query.can_lookup() {
        return Ok(empty);
    }
    let online: Vec<&SegmentProviderConfig> = config
        .providers
        .iter()
        .filter(|p| p.enabled && (p.id != PUBLICMETADB || !p.api_key.is_empty()))
        .filter(|p| matches!(p.id.as_str(), THEINTRODB | INTRODB | PUBLICMETADB))
        .collect();
    for p in &online {
        endpoint(&p.base_url, "", &[])?; // a bad address is the caller's mistake
    }
    if let Some(segments) = cached(store, config, lookup, account, source_id)? {
        return Ok(SegmentResult {
            segments,
            from_cache: true,
            ..empty
        });
    }

    let timeout = match config.timeout_ms {
        ms if ms > 0 => Duration::from_millis(ms as u64),
        _ => DEFAULT_TIMEOUT,
    };
    let http = crate::net::client_builder()
        .connect_timeout(timeout)
        .timeout(timeout)
        .user_agent(format!("{user_agent} (segments)"))
        // Never forward a personal key to a redirected host.
        .redirect(reqwest::redirect::Policy::none())
        .build()
        .map_err(|e| Error::Transport(format!("HTTP client: {e}")))?;
    let mut tasks = tokio::task::JoinSet::new();
    for (i, p) in online.iter().enumerate() {
        let (http, p, lookup) = (http.clone(), (*p).clone(), lookup.clone());
        tasks.spawn(async move {
            let reply = match tokio::time::timeout(timeout, fetch(&http, &p, &lookup)).await {
                Ok(reply) => reply,
                Err(_) => Err(Failure::Timeout),
            };
            (i, reply)
        });
    }
    let want_server = config.server_markers || config.chapter_names;
    let server = async {
        if !want_server {
            return None;
        }
        Some(match tokio::time::timeout(timeout, markers).await {
            Ok(Ok(m)) => Ok(m),
            Ok(Err(e)) => Err(server_failure(&e)),
            Err(_) => Err(Failure::Timeout),
        })
    };
    let online_replies = async {
        let mut replies: Vec<Option<Reply>> = vec![None; online.len()];
        while let Some(done) = tasks.join_next().await {
            if let Ok((i, reply)) = done {
                replies[i] = Some(reply);
            }
        }
        replies
            .into_iter()
            .map(|r| r.unwrap_or(Err(Failure::Unavailable)))
            .collect::<Vec<_>>()
    };
    let (server, online_replies) = tokio::join!(server, online_replies);

    let mut ids: Vec<&str> = Vec::new();
    let mut replies: Vec<Reply> = Vec::new();
    if config.server_markers {
        ids.push(rules::SERVER_PROVIDER);
        replies.push(match &server {
            Some(Ok(m)) => Ok(rules::server_candidates(
                &m.media_segments,
                &m.chapters,
                duration,
            )),
            Some(Err(f)) => Err(*f),
            None => Ok(Vec::new()),
        });
    }
    for (p, reply) in online.iter().zip(online_replies) {
        ids.push(&p.id);
        replies.push(reply);
    }
    if config.chapter_names {
        ids.push(rules::CHAPTERS_PROVIDER);
        replies.push(match &server {
            Some(Ok(m)) => Ok(rules::chapter_name_candidates(&m.chapters)),
            // One failure per request: the server entry already names it.
            Some(Err(_)) if config.server_markers => Ok(Vec::new()),
            Some(Err(f)) => Err(*f),
            None => Ok(Vec::new()),
        });
    }

    let failures: Vec<SegmentFailure> = ids
        .iter()
        .zip(&replies)
        .filter_map(|(id, r)| {
            r.as_ref().err().map(|f| SegmentFailure {
                provider: (*id).to_owned(),
                kind: failure_kind(*f),
            })
        })
        .collect();
    let slices: Vec<_> = replies
        .iter()
        .map(|r| Some(r.as_deref().unwrap_or_default()))
        .collect();
    let (_, winners) = rules::select_candidates(&ids, &slices, duration);
    if failures.is_empty() {
        let key = cache_key(config, lookup, account, source_id);
        if let Err(e) = cache_write(store, &key, winners.iter().map(|(candidate, _)| *candidate)) {
            crate::log::emit(
                crate::log::Level::Warn,
                &format!(
                    "operation=segments stage=store outcome=failed errorCode={}",
                    e.code()
                ),
            );
        }
    }
    Ok(SegmentResult {
        segments: winners.into_iter().map(|(_, s)| skip_segment(s)).collect(),
        failures,
        ..empty
    })
}

fn skip_segment(s: rules::Segment) -> SkipSegment {
    SkipSegment {
        kind: s.kind.into(),
        start_ms: s.start_ms,
        end_ms: s.end_ms,
        provider: s.provider,
        confidence: s.confidence,
    }
}

// ---- online databases -------------------------------------------------

/// HTTPS base (http only on loopback) without credentials, query or
/// fragment, plus `path` and query.
fn endpoint(base: &str, path: &str, query: &[(&str, String)]) -> Result<Url, Error> {
    let bad = || {
        Error::InvalidArgument(format!("segment source address {base:?}: must be https:// without account, ?query or #fragment"))
    };
    let mut url = Url::parse(base.trim()).map_err(|_| bad())?;
    // Plain http only for a local test server.
    let loopback = matches!(url.host_str(), Some("127.0.0.1" | "[::1]" | "localhost"));
    if !(url.scheme() == "https" || (url.scheme() == "http" && loopback))
        || url.host_str().is_none_or(str::is_empty)
        || !url.username().is_empty()
        || url.password().is_some()
        || url.query().is_some()
        || url.fragment().is_some()
    {
        return Err(bad());
    }
    let joined = format!("{}/{}", url.path().trim_end_matches('/'), path);
    url.set_path(&joined);
    if !query.is_empty() {
        url.query_pairs_mut()
            .extend_pairs(query.iter().map(|(k, v)| (*k, v.as_str())));
    }
    Ok(url)
}

async fn fetch(http: &reqwest::Client, p: &SegmentProviderConfig, lookup: &Lookup) -> Reply {
    let Some((path, query, verify)) = request_for(&p.id, lookup) else {
        return Ok(Vec::new());
    };
    let url = endpoint(&p.base_url, path, &query).map_err(|_| Failure::Unavailable)?;
    let mut req = http.get(url).header("Accept", "application/json");
    if !p.api_key.is_empty() {
        req = match p.id.as_str() {
            INTRODB => req.header("X-API-Key", &p.api_key),
            _ => req.bearer_auth(&p.api_key),
        };
    }
    let started = std::time::Instant::now();
    let response = req.send().await.map_err(|e| {
        if e.is_timeout() {
            Failure::Timeout
        } else {
            Failure::Unavailable
        }
    })?;
    let status = response.status().as_u16();
    crate::log::emit(
        crate::log::Level::Debug,
        &format!(
            "{} GET /{path} -> {status} ({} ms)",
            p.id,
            started.elapsed().as_millis()
        ),
    );
    if status == 404 || status == 204 {
        return Ok(Vec::new());
    }
    if status != 200 {
        return Err(rules::failure_for_status(status));
    }
    if response
        .content_length()
        .is_some_and(|n| n > MAX_BODY as u64)
    {
        return Err(Failure::InvalidResponse);
    }
    let mut response = response;
    let mut body = Vec::new();
    while let Some(chunk) = response.chunk().await.map_err(|e| {
        if e.is_timeout() {
            Failure::Timeout
        } else {
            Failure::Unavailable
        }
    })? {
        if body.len() + chunk.len() > MAX_BODY {
            return Err(Failure::InvalidResponse);
        }
        body.extend_from_slice(&chunk);
    }
    let value: Value = serde_json::from_slice(&body).map_err(|_| Failure::InvalidResponse)?;
    let object = value.as_object().ok_or(Failure::InvalidResponse)?;
    verify_identity(object, &verify)?;
    parse(&p.id, object).ok_or(Failure::InvalidResponse)
}

type Request = (
    &'static str,
    Vec<(&'static str, String)>,
    Vec<(&'static str, Value)>,
);

/// Path, query and the identity the reply must not contradict; None when
/// this database can't be asked about this file.
fn request_for(id: &str, lookup: &Lookup) -> Option<Request> {
    let q = &lookup.query;
    let episode = || {
        vec![
            ("season", q.season.unwrap_or_default().to_string()),
            ("episode", q.episode.unwrap_or_default().to_string()),
        ]
    };
    let episode_identity = |out: &mut Vec<(&'static str, Value)>| {
        if !lookup.is_movie() {
            out.push(("season", json!(q.season)));
            out.push(("episode", json!(q.episode)));
        }
    };
    match id {
        THEINTRODB => {
            let mut query = Vec::new();
            let mut verify = Vec::new();
            if let Some(tmdb) = lookup.tmdb_id {
                query.push(("tmdb_id", tmdb.to_string()));
                verify.push(("tmdb_id", json!(tmdb)));
            } else {
                query.push(("imdb_id", lookup.imdb_id.clone()?));
            }
            if !lookup.is_movie() {
                query.extend(episode());
            }
            query.push(("duration_ms", q.duration_ms.to_string()));
            query.push(("details", "true".to_owned()));
            verify.push((
                "type",
                json!(if lookup.is_movie() { "movie" } else { "tv" }),
            ));
            episode_identity(&mut verify);
            Some(("media", query, verify))
        }
        INTRODB => {
            let imdb = lookup.imdb_id.clone()?;
            let mut query = vec![("imdb_id", imdb.clone())];
            if lookup.is_movie() {
                query.push(("is_movie", "true".to_owned()));
            } else {
                query.extend(episode());
            }
            let mut verify = vec![("imdb_id", json!(imdb))];
            episode_identity(&mut verify);
            Some(("segments", query, verify))
        }
        PUBLICMETADB => {
            let tmdb = lookup.tmdb_id?;
            let media = if lookup.is_movie() { "movie" } else { "tv" };
            let mut query = vec![
                ("tmdb_id", tmdb.to_string()),
                ("media_type", media.to_owned()),
            ];
            if !lookup.is_movie() {
                query.extend(episode());
            }
            let mut verify = vec![("tmdb_id", json!(tmdb)), ("media_type", json!(media))];
            episode_identity(&mut verify);
            Some(("api/external/skips", query, verify))
        }
        _ => None,
    }
}

/// Refuse a reply that names another item: never guess, never apply a
/// neighbouring episode's times.
fn verify_identity(reply: &Map<String, Value>, expected: &[(&str, Value)]) -> Result<(), Failure> {
    fn text(v: &Value) -> Option<String> {
        match v {
            Value::Null => None,
            Value::String(s) => Some(s.clone()),
            other => Some(other.to_string()),
        }
    }
    for (key, want) in expected {
        if let (Some(got), Some(want)) = (reply.get(*key).and_then(text), text(want)) {
            if got != want {
                return Err(Failure::InvalidResponse);
            }
        }
    }
    Ok(())
}

/// Milliseconds sent as a finite number.
fn ms(v: Option<&Value>) -> Option<i64> {
    let n = v?.as_f64()?;
    n.is_finite().then(|| n.round() as i64)
}

/// Seconds as a number, or IntroDB's clock form (`1:02.5`, `01:02:03`).
fn seconds(v: Option<&Value>) -> Option<i64> {
    match v? {
        Value::Number(n) => {
            let n = n.as_f64()?;
            n.is_finite().then(|| (n * 1000.0).round() as i64)
        }
        Value::String(s) => {
            let parts: Vec<&str> = s.split(':').collect();
            if parts.is_empty() || parts.len() > 3 {
                return None;
            }
            let mut total = 0.0;
            for (i, part) in parts.iter().enumerate() {
                let n: f64 = part.trim().parse().ok()?;
                if !n.is_finite() || n < 0.0 || (i > 0 && n >= 60.0) {
                    return None;
                }
                if i + 1 < parts.len() && n.fract() != 0.0 {
                    return None;
                }
                total = total * 60.0 + n;
            }
            Some((total * 1000.0).round() as i64)
        }
        _ => None,
    }
}

/// Missing confidence means certain; anything else unreadable means none.
fn confidence(row: &Map<String, Value>) -> f64 {
    match row.get("confidence") {
        None | Some(Value::Null) => 1.0,
        Some(v) => v.as_f64().filter(|n| n.is_finite()).unwrap_or(0.0),
    }
}

fn candidate(
    provider: &str,
    kind: SegmentKind,
    start: i64,
    end: Option<i64>,
    row: &Map<String, Value>,
    reference: Option<i64>,
) -> Candidate {
    Candidate {
        confidence: confidence(row),
        reference_duration_ms: reference,
        ..Candidate::new(provider, kind, start, end)
    }
}

/// Reply body → candidates; None when the shape is wrong.
pub fn parse(id: &str, reply: &Map<String, Value>) -> Option<Vec<Candidate>> {
    match id {
        THEINTRODB => parse_theintrodb(reply),
        INTRODB => parse_introdb(reply),
        PUBLICMETADB => parse_publicmetadb(reply),
        _ => Some(Vec::new()),
    }
}

/// TheIntroDB v4 /media: per kind an array of {start_ms, end_ms}; a null
/// start is the beginning, a null end the end of the file (credits and
/// previews only).
fn parse_theintrodb(reply: &Map<String, Value>) -> Option<Vec<Candidate>> {
    let mut out = Vec::new();
    for (name, kind) in [
        ("intro", SegmentKind::Intro),
        ("recap", SegmentKind::Recap),
        ("credits", SegmentKind::Credits),
        ("preview", SegmentKind::Preview),
    ] {
        let Some(entries) = reply.get(name).filter(|v| !v.is_null()) else {
            continue;
        };
        for entry in entries.as_array()? {
            let Some(row) = entry.as_object() else {
                continue;
            };
            if !row.contains_key("start_ms") || !row.contains_key("end_ms") {
                continue;
            }
            let start = if row["start_ms"].is_null() {
                Some(0)
            } else {
                ms(row.get("start_ms"))
            };
            let end = ms(row.get("end_ms"));
            let Some(start) = start else { continue };
            if !row["end_ms"].is_null() && end.is_none() {
                continue;
            }
            if end.is_none() && !matches!(kind, SegmentKind::Credits | SegmentKind::Preview) {
                continue;
            }
            let reference = ms(row
                .get("video_duration_ms")
                .or_else(|| reply.get("group_duration_ms"))
                .or_else(|| reply.get("video_duration_ms")));
            out.push(candidate(THEINTRODB, kind, start, end, row, reference));
        }
    }
    Some(out)
}

/// IntroDB /segments: intro, recap and outro objects in `*_ms` or `*_sec`.
/// A post-credits scene inside the outro ends the credits there (it is
/// content, not something to skip).
fn parse_introdb(reply: &Map<String, Value>) -> Option<Vec<Candidate>> {
    let time = |row: &Map<String, Value>, field: &str| {
        let key = format!("{field}_ms");
        if row.contains_key(&key) {
            ms(row.get(&key))
        } else {
            seconds(row.get(&format!("{field}_sec")))
        }
    };
    let mut out = Vec::new();
    for (name, kind) in [
        ("intro", SegmentKind::Intro),
        ("recap", SegmentKind::Recap),
        ("outro", SegmentKind::Credits),
    ] {
        let Some(entry) = reply.get(name).filter(|v| !v.is_null()) else {
            continue;
        };
        let row = entry.as_object()?;
        let (Some(start), Some(mut end)) = (time(row, "start"), time(row, "end")) else {
            continue;
        };
        if kind == SegmentKind::Credits {
            if let Some(stinger) = reply
                .get("post_credits")
                .and_then(Value::as_object)
                .and_then(|s| time(s, "start"))
            {
                if stinger > start && stinger < end {
                    end = stinger;
                }
            }
        }
        let reference = ms(row.get("duration_ms").or_else(|| reply.get("duration_ms")));
        out.push(candidate(INTRODB, kind, start, Some(end), row, reference));
    }
    Some(out)
}

/// PublicMetaDB /api/external/skips: contributor rows under `items` (or one
/// flat row) with intro_* and credits_* in ms. It has no recap.
fn parse_publicmetadb(reply: &Map<String, Value>) -> Option<Vec<Candidate>> {
    let single = [Value::Object(reply.clone())];
    let rows: &[Value] = match reply.get("items") {
        Some(Value::Null) => return Some(Vec::new()),
        Some(items) => items.as_array()?,
        None => &single,
    };
    let mut out = Vec::new();
    for row in rows.iter().filter_map(Value::as_object) {
        for (name, kind) in [
            ("intro", SegmentKind::Intro),
            ("credits", SegmentKind::Credits),
        ] {
            let Some(start) = ms(row.get(&format!("{name}_start_ms"))) else {
                continue;
            };
            let raw_end = row.get(&format!("{name}_end_ms")).filter(|v| !v.is_null());
            let end = ms(raw_end);
            if raw_end.is_some() && end.is_none() {
                continue;
            }
            if kind == SegmentKind::Intro && end.is_none() {
                continue;
            }
            out.push(candidate(
                PUBLICMETADB,
                kind,
                start,
                end,
                row,
                ms(row.get("duration_ms")),
            ));
        }
    }
    Some(out)
}

// ---- cache ------------------------------------------------------------

/// Any change of source, address, key or order starts a new namespace, so
/// one setup never reuses another's result. Keys are only stored hashed.
fn cache_key(config: &SegmentConfig, lookup: &Lookup, account: &str, source_id: &str) -> String {
    let hash = |s: &str| format!("{:x}", Sha256::digest(s.as_bytes()));
    let signature = json!({
        "version": 2,
        "providers": config.providers.iter().map(|p| json!({
            "id": p.id, "base_url": p.base_url, "enabled": p.enabled, "key_hash": hash(&p.api_key),
        })).collect::<Vec<_>>(),
        "server": config.server_markers,
        "chapters": config.chapter_names,
    });
    let q = &lookup.query;
    // The episode's own server ID is known before opening. Series database
    // IDs require a network lookup, so never depend on them for a cache hit.
    let identity = json!([
        lookup.is_movie(),
        if lookup.is_movie() {
            lookup.tmdb_id
        } else {
            None
        },
        lookup.episode_id.as_ref().or(lookup.imdb_id.as_ref()),
        q.season,
        q.episode,
        account,
        source_id,
        // Versions within ten seconds share an entry; it is revalidated
        // against the exact length on every read.
        q.duration_ms / 10_000,
    ]);
    hash(&format!("{signature}:{identity}"))
}

pub(crate) fn cached(
    store: &Store,
    config: &SegmentConfig,
    lookup: &Lookup,
    account: &str,
    source_id: &str,
) -> Result<Option<Vec<SkipSegment>>, Error> {
    let key = cache_key(config, lookup, account, source_id);
    Ok(cache_read(store, &key)?.and_then(|(fetched, candidates)| {
        rules::cached_segments(
            now_ms().saturating_sub(fetched),
            &candidates,
            lookup.query.duration_ms,
        )
        .map(|segments| segments.into_iter().map(skip_segment).collect())
    }))
}

fn kind_key(kind: SegmentKind) -> &'static str {
    match kind {
        SegmentKind::Intro => "intro",
        SegmentKind::Recap => "recap",
        SegmentKind::Credits => "credits",
        SegmentKind::Preview => "preview",
    }
}

fn cache_read(store: &Store, key: &str) -> Result<Option<(i64, Vec<Candidate>)>, Error> {
    use rusqlite::OptionalExtension;
    let row: Option<(i64, String)> = store
        .conn()
        .query_row(
            "SELECT fetched_ms, candidates FROM segment_cache WHERE key = ?1",
            [key],
            |r| Ok((r.get(0)?, r.get(1)?)),
        )
        .optional()
        .map_err(|e| Error::Storage(e.to_string()))?;
    let Some((fetched, text)) = row else {
        return Ok(None);
    };
    // A damaged entry is just a miss.
    let Ok(Value::Array(rows)) = serde_json::from_str::<Value>(&text) else {
        return Ok(None);
    };
    let mut out = Vec::new();
    for row in &rows {
        let kind = match row["kind"].as_str() {
            Some("intro") => SegmentKind::Intro,
            Some("recap") => SegmentKind::Recap,
            Some("credits") => SegmentKind::Credits,
            Some("preview") => SegmentKind::Preview,
            _ => return Ok(None),
        };
        let (Some(start), Some(provider), Some(confidence)) = (
            row["start_ms"].as_i64(),
            row["provider"].as_str(),
            row["confidence"].as_f64(),
        ) else {
            return Ok(None);
        };
        out.push(Candidate {
            kind,
            start_ms: start,
            end_ms: row["end_ms"].as_i64(),
            provider: provider.to_owned(),
            confidence,
            reference_duration_ms: row["reference_duration_ms"].as_i64(),
        });
    }
    Ok(Some((fetched, out)))
}

fn cache_write<'a>(
    store: &Store,
    key: &str,
    candidates: impl Iterator<Item = &'a Candidate>,
) -> Result<(), Error> {
    let rows: Vec<Value> = candidates
        .map(|c| {
            json!({
                "kind": kind_key(c.kind), "start_ms": c.start_ms, "end_ms": c.end_ms,
                "provider": c.provider, "confidence": c.confidence,
                "reference_duration_ms": c.reference_duration_ms,
            })
        })
        .collect();
    let db = store.conn();
    db.execute(
        "INSERT OR REPLACE INTO segment_cache (key, fetched_ms, candidates) VALUES (?1, ?2, ?3)",
        rusqlite::params![key, now_ms(), Value::Array(rows).to_string()],
    )
    .and_then(|_| {
        db.execute(
            "DELETE FROM segment_cache WHERE key NOT IN
             (SELECT key FROM segment_cache ORDER BY fetched_ms DESC LIMIT ?1)",
            [CACHE_LIMIT],
        )
    })
    .map(|_| ())
    .map_err(|e| Error::Storage(e.to_string()))
}

/// Forgets every cached lookup, e.g. after the user corrected a marker.
#[uniffi::export]
pub fn segment_cache_clear(store: Arc<Store>) -> Result<(), Error> {
    store
        .conn()
        .execute("DELETE FROM segment_cache", [])
        .map(|_| ())
        .map_err(|e| Error::Storage(e.to_string()))
}

#[cfg(test)]
mod tests {
    #[test]
    fn stable_settings_become_a_lookup_config() {
        let keys =
            std::collections::HashMap::from([("publicmetadb".to_owned(), " k1 ".to_owned())]);
        let none = super::segment_config_from_settings(None, keys.clone(), String::new());
        assert_eq!(none.providers.len(), 3);
        assert!(!none.providers[2].enabled && none.providers[2].api_key == "k1");
        let raw = r#"{"providers":[{"id":"publicmetadb","base_url":"https://p.example/","enabled":true},
            {"id":"bogus","base_url":"https://x"},{"id":"introdb","base_url":"ftp://no","enabled":false}],
            "server_markers":false,"chapter_names":true,"use_proxy":true}"#;
        let c = super::segment_config_from_settings(
            Some(raw.into()),
            keys,
            "https://proxy.example".into(),
        );
        let ids: Vec<_> = c.providers.iter().map(|p| p.id.as_str()).collect();
        assert_eq!(ids, ["publicmetadb", "introdb", "theintrodb"]);
        assert!(c.providers[0].enabled && !c.providers[1].enabled && c.providers[2].enabled);
        assert!(
            c.providers[0]
                .base_url
                .starts_with("https://proxy.example/"),
            "{}",
            c.providers[0].base_url
        );
        assert!(
            c.providers[1].base_url.contains("api.introdb.app"),
            "bad URL falls back to the default"
        );
        assert!(!c.server_markers && c.chapter_names);
        let direct = super::segment_config_from_settings(
            Some(raw.into()),
            Default::default(),
            String::new(),
        );
        assert_eq!(direct.providers[0].base_url, "https://p.example");
    }

    use super::*;

    fn obj(v: Value) -> Map<String, Value> {
        v.as_object().unwrap().clone()
    }

    #[test]
    fn introdb_clock_times_and_post_credits() {
        let reply = obj(json!({
            "imdb_id": "tt1", "season": 1, "episode": 2,
            "intro": {"start_sec": "0:05", "end_sec": 95.5, "confidence": 0.9},
            "outro": {"start_ms": 2_400_000, "end_ms": 2_600_000},
            "post_credits": {"start_ms": 2_500_000},
        }));
        let out = parse(INTRODB, &reply).unwrap();
        assert_eq!(out.len(), 2);
        assert_eq!(
            (out[0].start_ms, out[0].end_ms, out[0].confidence),
            (5_000, Some(95_500), 0.9)
        );
        assert_eq!(
            out[1].end_ms,
            Some(2_500_000),
            "credits end where the stinger starts"
        );
        assert_eq!(seconds(Some(&json!("1:02:03"))), Some(3_723_000));
        assert_eq!(seconds(Some(&json!("1:75"))), None);
        assert_eq!(seconds(Some(&json!("1.5:00"))), None);
    }

    #[test]
    fn theintrodb_null_ends_only_for_credits_and_previews() {
        let reply = obj(json!({
            "group_duration_ms": 1_500_000,
            "intro": [{"start_ms": null, "end_ms": 60_000}, {"start_ms": 10, "end_ms": null}],
            "credits": [{"start_ms": 1_400_000, "end_ms": null, "confidence": 0.7}],
            "preview": "oops",
        }));
        assert_eq!(
            parse(THEINTRODB, &reply),
            None,
            "a non-array kind is a bad reply"
        );
        let mut ok = reply.clone();
        ok.remove("preview");
        let out = parse(THEINTRODB, &ok).unwrap();
        assert_eq!(out.len(), 2);
        assert_eq!((out[0].start_ms, out[0].end_ms), (0, Some(60_000)));
        assert_eq!(
            (out[1].end_ms, out[1].reference_duration_ms),
            (None, Some(1_500_000))
        );
    }

    #[test]
    fn publicmetadb_items_or_flat_row() {
        let rows = obj(json!({"items": [
            {"intro_start_ms": 1000, "intro_end_ms": 31_000, "credits_start_ms": 900_000},
            {"intro_start_ms": 1000},
        ]}));
        let out = parse(PUBLICMETADB, &rows).unwrap();
        assert_eq!(
            out.len(),
            2,
            "an intro needs an end; credits may run to the end"
        );
        let flat = obj(json!({"intro_start_ms": 0, "intro_end_ms": 20_000}));
        assert_eq!(parse(PUBLICMETADB, &flat).unwrap().len(), 1);
    }

    #[test]
    fn identity_mismatch_is_refused() {
        let reply = obj(json!({"tmdb_id": 7, "season": 1, "episode": 3}));
        assert!(verify_identity(&reply, &[("tmdb_id", json!(7)), ("episode", json!(3))]).is_ok());
        assert_eq!(
            verify_identity(&reply, &[("episode", json!(4))]),
            Err(Failure::InvalidResponse)
        );
        assert!(
            verify_identity(&reply, &[("type", json!("tv"))]).is_ok(),
            "absent fields pass"
        );
    }

    #[test]
    fn endpoints_must_be_plain_https() {
        let url = endpoint(
            "https://api.example.org/v4/",
            "media",
            &[("a", "1 2".into())],
        )
        .unwrap();
        assert_eq!(url.as_str(), "https://api.example.org/v4/media?a=1+2");
        for bad in [
            "http://api.example.org",
            "https://u:p@api.example.org",
            "https://api.example.org?k=1",
            "nonsense",
        ] {
            assert!(endpoint(bad, "media", &[]).is_err(), "{bad}");
        }
    }
}
