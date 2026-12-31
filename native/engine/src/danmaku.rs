//! Danmaku (弹幕): dandanplay-compatible servers (the user's own
//! danmu_api) plus the built-in dandanplay open platform when
//! this build carries its AppId. Same behavior as the stable app
//! (lib/data/danmaku, lib/features/danmaku/danmaku_service.dart): search
//! the servers concurrently, auto-match by "Title S01E02", pick the right
//! season and episode, then fetch, filter and colour one episode's comments.
//! The host only draws them.
//!
//! A user server's address carries its token in the path
//! (`https://host/token`), so logs and errors name the endpoint only.
use std::collections::{HashMap, HashSet, VecDeque};
use std::sync::{Arc, LazyLock, Mutex};
use std::time::{Duration, Instant};

use base64::engine::general_purpose::STANDARD as B64;
use base64::Engine as _;
use serde::de::{DeserializeSeed, Deserializer, IgnoredAny, MapAccess, SeqAccess, Visitor};
use serde_json::{json, Value};
use sha2::{Digest, Sha256};
use url::Url;

use crate::error::check_status;
use crate::log::{emit, Level};
use crate::models::{ItemKind, MediaItem};
use crate::store::{storage, Store};
use crate::Error;

const BUILTIN_SERVER: &str = "https://api.dandanplay.net";
/// Injected at build time from GitHub secrets; never in the source.
const BUILTIN_APP_ID: Option<&str> = option_env!("VIORA_DANDANPLAY_APP_ID");
const BUILTIN_APP_SECRET: Option<&str> = option_env!("VIORA_DANDANPLAY_APP_SECRET");
/// A popular episode has 10–20k comments, a few MB.
const MAX_BODY: usize = 64 * 1024 * 1024;
const MAX_PARALLEL_SERVERS: usize = 4;
// A slow or broken chain of sources must not cost a full HTTP timeout per source.
const RESOLVE_TIMEOUT: Duration = Duration::from_secs(90);
const RAW_CACHE: usize = 4;
// Keep small episodes for filter changes. Never retain four giant responses.
const RAW_EPISODE_BYTES: usize = 8 * 1024 * 1024;
const CHOICES_KEY: &str = "danmaku.choices.v1";
const CHOICES_MAX: usize = 300;

#[derive(Clone, Copy, Debug, PartialEq, Eq, uniffi::Enum)]
pub enum DanmakuConvert {
    None,
    /// 繁 → 简
    T2s,
    /// 简 → 繁
    S2t,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, uniffi::Enum)]
pub enum DanmakuColorMode {
    None,
    White,
    Partial,
    All,
}

#[derive(serde::Serialize, serde::Deserialize, Clone, Copy, Debug, PartialEq, Eq, uniffi::Enum)]
pub enum DanmakuMode {
    Scroll,
    Top,
    Bottom,
}

#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct DanmakuConfig {
    /// The user's servers, as typed (see `danmaku_normalize_server`).
    pub servers: Vec<String>,
    /// Add the built-in dandanplay last, if this build has it.
    pub use_builtin: bool,
    pub convert: DanmakuConvert,
    pub color_mode: DanmakuColorMode,
    /// Comma-separated (`,` or `，`) words; comments containing one are dropped.
    pub block_words: String,
    /// Same, for search results (e.g. 解说,手语).
    pub search_block_words: String,
    /// At most this many per episode, thinned evenly at random; 0 = all.
    pub max_count: i32,
}

#[derive(serde::Serialize, serde::Deserialize, Clone, Debug, PartialEq, uniffi::Record)]
pub struct DanmakuComment {
    /// From the start of the video.
    pub time_ms: i64,
    pub text: String,
    pub mode: DanmakuMode,
    /// 0xRRGGBB.
    pub color: u32,
}

#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct DanmakuAnime {
    pub server: String,
    pub anime_id: i64,
    pub title: String,
    pub kind: String,
    pub episode_count: Option<i32>,
}

#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct DanmakuEpisode {
    pub server: String,
    pub episode_id: i64,
    pub title: String,
    pub number: Option<i32>,
}

#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct DanmakuTrack {
    pub comments: Vec<DanmakuComment>,
    /// e.g. 「作品(2025)【国产剧】 · 第2集」
    pub source: String,
    pub server: String,
    pub episode_id: i64,
    /// Valid comments before blocking and random sampling.
    #[uniffi(default = 0)]
    pub raw_count: i32,
    #[uniffi(default = 0)]
    pub filtered_count: i32,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, uniffi::Enum)]
pub enum DanmakuOutcome {
    Skipped,
    NoMatch,
    Empty,
    Filtered,
    Ready,
    Failed,
}

#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct DanmakuSourceReport {
    /// An opaque ID valid only in this process. Server URLs may contain access tokens.
    pub key: String,
    pub outcome: DanmakuOutcome,
    pub raw_count: i32,
    pub filtered_count: i32,
    pub error_code: Option<String>,
    pub retryable: bool,
}

#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct DanmakuReport {
    /// One winning track only. Sources are in configuration order.
    pub track: Option<DanmakuTrack>,
    pub sources: Vec<DanmakuSourceReport>,
}

/// The episode or movie to find comments for.
#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct DanmakuTarget {
    pub title: String,
    /// Where a manual choice and time shift are remembered: one per series
    /// season, or per movie.
    pub key: String,
    pub season: Option<i32>,
    pub episode: Option<i32>,
    pub movie: bool,
    /// The release year of a film. An episode's air date is not the series premiere.
    #[uniffi(default = None)]
    pub movie_year: Option<i32>,
}

/// A manual pick, remembered per series season.
#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct DanmakuChoice {
    pub server: Option<String>,
    pub anime_id: Option<i64>,
    pub anime_title: Option<String>,
    /// Source episode = local episode + offset.
    pub offset: i32,
    /// Shift every comment later by this much (negative = earlier).
    pub shift_ms: i64,
}

// ---- configuration ------------------------------------------------------

fn builtin_credentials() -> Option<(&'static str, &'static str)> {
    match (BUILTIN_APP_ID, BUILTIN_APP_SECRET) {
        (Some(id), Some(secret)) if !id.is_empty() && !secret.is_empty() => Some((id, secret)),
        _ => None,
    }
}

/// Whether this build carries the dandanplay AppId (release builds do).
#[uniffi::export]
pub fn danmaku_builtin_available() -> bool {
    builtin_credentials().is_some()
}

fn is_builtin(server: &str) -> bool {
    builtin_credentials().is_some()
        && (server == BUILTIN_SERVER || server.starts_with(&format!("{BUILTIN_SERVER}/")))
}

/// Adds a scheme (http for a LAN/IP host, https for a domain) and drops
/// trailing slashes; blank stays blank.
#[uniffi::export]
pub fn danmaku_normalize_server(raw: String) -> String {
    let s = raw.trim().trim_end_matches('/');
    if s.is_empty() {
        return String::new();
    }
    if s.contains("://") {
        return s.to_owned();
    }
    let host = s.split([':', '/']).next().unwrap_or_default();
    let ip = host.split('.').count() == 4
        && host
            .split('.')
            .all(|p| !p.is_empty() && p.bytes().all(|b| b.is_ascii_digit()));
    let local = ip || host == "localhost" || !host.contains('.');
    format!("{}://{s}", if local { "http" } else { "https" })
}

/// The servers in use: the user's first, the built-in dandanplay last.
fn servers(config: &DanmakuConfig) -> Vec<String> {
    let mut out: Vec<String> = Vec::new();
    for s in &config.servers {
        let s = danmaku_normalize_server(s.clone());
        if !s.is_empty() && !out.contains(&s) {
            out.push(s);
        }
    }
    if config.use_builtin
        && builtin_credentials().is_some()
        && !out.iter().any(|s| s == BUILTIN_SERVER)
    {
        out.push(BUILTIN_SERVER.to_owned());
    }
    out
}

pub fn split_keywords(s: &str) -> Vec<String> {
    s.split([',', '，'])
        .map(str::trim)
        .filter(|k| !k.is_empty())
        .map(str::to_owned)
        .collect()
}

// ---- HTTP -------------------------------------------------------------

static HTTP: LazyLock<reqwest::Client> = LazyLock::new(|| {
    crate::net::client_builder()
        .connect_timeout(Duration::from_secs(8))
        // The first fetch of an episode makes the server scrape video sites.
        .timeout(Duration::from_secs(60))
        .user_agent("Viora")
        .redirect(reqwest::redirect::Policy::none())
        .build()
        .expect("static HTTP client")
});

/// `server` + `endpoint`; refuses an address with an account, query or fragment.
fn url_of(server: &str, endpoint: &str) -> Result<Url, Error> {
    let bad = || {
        Error::InvalidAddress(
            "danmaku server: use http(s)://host/token without ?query or account".into(),
        )
    };
    let base = Url::parse(server).map_err(|_| bad())?;
    if !matches!(base.scheme(), "http" | "https")
        || base.host_str().is_none_or(str::is_empty)
        || !base.username().is_empty()
        || base.password().is_some()
        || base.query().is_some()
        || base.fragment().is_some()
    {
        return Err(bad());
    }
    Url::parse(&format!("{}{endpoint}", server.trim_end_matches('/'))).map_err(|_| bad())
}

/// X-Signature = base64(sha256(AppId + Timestamp + Path + AppSecret)), path without query.
pub fn dandanplay_signature(
    app_id: &str,
    secret: &str,
    path: &str,
    timestamp: i64,
) -> [(&'static str, String); 3] {
    let digest = Sha256::digest(format!("{app_id}{timestamp}{path}{secret}").as_bytes());
    [
        ("X-AppId", app_id.to_owned()),
        ("X-Timestamp", timestamp.to_string()),
        ("X-Signature", B64.encode(digest)),
    ]
}

/// A missing body means the size limit was reached. Only comment downloads
/// have a smaller request to try in that case.
struct Reply {
    what: String,
    body: Option<Vec<u8>>,
}

impl Reply {
    fn bytes(self) -> Result<(String, Vec<u8>), Error> {
        let body = self.body.ok_or_else(|| Error::InvalidResponse(format!(
            "{}: 弹幕服务单次返回超过 64 MiB，请减少服务端合并的弹幕来源后重试 (reason=body_too_large max={MAX_BODY})", self.what
        )))?;
        Ok((self.what, body))
    }
}

// Only an official comment GET can delegate to the delivery service. Build
// a new request so no app signature, credentials or referrer follow it.
fn comment_redirect(origin: &Url, location: &str) -> Option<Url> {
    if origin.origin().ascii_serialization() != BUILTIN_SERVER
        || !origin
            .path()
            .strip_prefix("/api/v2/comment/")
            .is_some_and(|id| !id.is_empty() && id.bytes().all(|b| b.is_ascii_digit()))
    {
        return None;
    }
    let next = Url::parse(location).ok()?;
    let host = next.domain()?;
    if next.scheme() != "https"
        || next.port().is_some()
        || !next.username().is_empty()
        || next.password().is_some()
        || !host.ends_with(".dandanplay.net")
        || &next == origin
    {
        return None;
    }
    Some(next)
}

/// `what` names the endpoint (never the server's token path).
async fn fetch(
    server: &str,
    endpoint: &str,
    query: &[(&str, &str)],
    body: Option<Value>,
) -> Result<Reply, Error> {
    let mut url = url_of(server, endpoint)?;
    if !query.is_empty() {
        url.query_pairs_mut().extend_pairs(query);
    }
    let what = format!(
        "danmaku {} {}",
        if body.is_some() { "POST" } else { "GET" },
        endpoint.split('?').next().unwrap_or(endpoint)
    );
    let comment = body.is_none() && server == BUILTIN_SERVER;
    let mut req = match body {
        Some(b) => HTTP.post(url.clone()).json(&b),
        None => HTTP.get(url.clone()),
    }
    .header("Accept", "application/json");
    if is_builtin(server) {
        if let Some((id, secret)) = builtin_credentials() {
            let now = crate::net::now_ms() / 1000;
            for (k, v) in dandanplay_signature(id, secret, url.path(), now) {
                req = req.header(k, v);
            }
        }
    }
    let started = Instant::now();
    let host = url.host_str().unwrap_or_default().to_owned();
    let result = match req.send().await {
        Ok(reply) if comment && reply.status() == reqwest::StatusCode::FOUND => {
            let next = reply
                .headers()
                .get(reqwest::header::LOCATION)
                .and_then(|v| v.to_str().ok())
                .and_then(|location| comment_redirect(&url, location))
                .ok_or_else(|| Error::InvalidResponse(format!("{what}: 弹幕加速地址无效")))?;
            drop(reply);
            HTTP.get(next)
                .header("Accept", "application/json")
                .send()
                .await
        }
        other => other,
    };
    let ms = started.elapsed().as_millis();
    let mut response = match result {
        Ok(r) => r,
        Err(e) => {
            let err = Error::from(e).context(&what);
            emit(Level::Warn, &format!("{err} [{host}] ({ms} ms)"));
            return Err(err);
        }
    };
    let status = response.status().as_u16();
    emit(
        if (200..300).contains(&status) {
            Level::Debug
        } else {
            Level::Warn
        },
        &format!("{what} [{host}] -> {status} ({ms} ms)"),
    );
    check_status(status).map_err(|e| e.context(&format!("{what} -> HTTP {status}")))?;
    let too_large = || {
        emit(
            Level::Warn,
            &format!("operation=danmaku stage=download reason=body_too_large max={MAX_BODY}"),
        );
        Ok(Reply {
            what: what.clone(),
            body: None,
        })
    };
    if response
        .content_length()
        .is_some_and(|n| n > MAX_BODY as u64)
    {
        return too_large();
    }
    let mut bytes = Vec::with_capacity(16 * 1024);
    while let Some(chunk) = response
        .chunk()
        .await
        .map_err(|e| Error::from(e).context(&what))?
    {
        if chunk.len() > MAX_BODY - bytes.len() {
            return too_large();
        }
        bytes.extend_from_slice(&chunk);
    }
    Ok(Reply {
        what,
        body: Some(bytes),
    })
}

async fn call(
    server: &str,
    endpoint: &str,
    query: &[(&str, &str)],
    body: Option<Value>,
) -> Result<Value, Error> {
    let (what, bytes) = fetch(server, endpoint, query, body).await?.bytes()?;
    let value: Value = serde_json::from_slice(&bytes)
        .map_err(|_| Error::InvalidResponse(format!("{what}: body is not JSON")))?;
    if !value.is_object() {
        return Err(Error::InvalidResponse(format!(
            "{what}: expected an object"
        )));
    }
    if value["success"] == Value::Bool(false) {
        let message = value["errorMessage"]
            .as_str()
            .unwrap_or("server returned an error");
        return Err(Error::ServerError(format!("{what}: {message}")));
    }
    Ok(value)
}

fn list<'a>(v: &'a Value, field: &str) -> Result<&'a [Value], Error> {
    v[field]
        .as_array()
        .map(Vec::as_slice)
        .ok_or_else(|| Error::InvalidResponse(format!("danmaku: expected array '{field}'")))
}

fn int(v: &Value) -> Option<i64> {
    v.as_i64()
        .or_else(|| v.as_f64().filter(|f| f.is_finite()).map(|f| f as i64))
        .or_else(|| v.as_str().and_then(|s| s.trim().parse().ok()))
}

fn text(v: &Value) -> String {
    match v {
        Value::String(s) => s.clone(),
        Value::Null => String::new(),
        other => other.to_string(),
    }
}

fn anime_of(server: &str, j: &Value) -> DanmakuAnime {
    let kind = j["typeDescription"]
        .as_str()
        .or(j["type"].as_str())
        .unwrap_or_default();
    DanmakuAnime {
        server: server.to_owned(),
        anime_id: int(&j["animeId"]).unwrap_or(0),
        title: j["animeTitle"].as_str().unwrap_or_default().to_owned(),
        kind: kind.to_owned(),
        episode_count: int(&j["episodeCount"]).and_then(|n| i32::try_from(n).ok()),
    }
}

fn episode_of(server: &str, j: &Value) -> DanmakuEpisode {
    let title = j["episodeTitle"].as_str().unwrap_or_default().to_owned();
    // Some servers send no episodeNumber (or 0): read 第10集 / EP10 from the title.
    let number = match int(&j["episodeNumber"]).and_then(|n| i32::try_from(n).ok()) {
        Some(n) if n > 0 => Some(n),
        _ => number_from_label(&title),
    };
    DanmakuEpisode {
        server: server.to_owned(),
        episode_id: int(&j["episodeId"]).unwrap_or(0),
        title,
        number,
    }
}

// A bare year is not a reliable episode number. "EP2024" and a provider's
// explicit episodeNumber still count for long-running series.
fn number_from_label(label: &str) -> Option<i32> {
    let n = episode_number_in(label)?;
    (!(1900..=2099).contains(&n) || label.trim().len() != 4).then_some(n)
}

// A preview or extra can mention the main episode without being that episode.
fn is_extra(label: &str) -> bool {
    [
        "预告",
        "預告",
        "花絮",
        "特别篇",
        "特別篇",
        "番外",
        "先导片",
        "先導片",
    ]
    .iter()
    .any(|tag| label.contains(tag))
        || label.to_ascii_lowercase().contains("trailer")
}

fn local_episode(item: &MediaItem) -> Option<i32> {
    let label = number_from_label(&item.name);
    match item.episode_number {
        Some(n) if n > 0 && label.is_none_or(|l| l == n) => Some(n),
        Some(_) => None,
        None => label,
    }
}

fn episode_fits(ep: &DanmakuEpisode, want: i32) -> bool {
    ep.episode_id > 0
        && ep.number == Some(want)
        && number_from_label(&ep.title).is_none_or(|n| n == want)
}

// ---- client calls -------------------------------------------------------

/// Checks one server: an empty search answers quickly; a wrong token gives
/// AuthRejected, a wrong address ItemUnavailable.
#[uniffi::export(async_runtime = "tokio")]
pub async fn danmaku_test(server: String) -> Result<(), Error> {
    let server = danmaku_normalize_server(server);
    let j = call(&server, "/api/v2/search/anime", &[("keyword", "")], None).await?;
    list(&j, "animes").map(drop)
}

/// Searches servers concurrently. The user's servers come first; a
/// built-in result with the same title as one of theirs is dropped; the
/// wanted season ranks first; blocked titles go.
#[uniffi::export(async_runtime = "tokio")]
pub async fn danmaku_search(
    config: DanmakuConfig,
    keyword: String,
    season: Option<i32>,
    movie: bool,
) -> Vec<DanmakuAnime> {
    let servers = servers(&config);
    let mut results = Vec::with_capacity(servers.len());
    for batch in servers.chunks(MAX_PARALLEL_SERVERS) {
        results.extend(
            search_servers(batch, &keyword, None)
                .await
                .into_iter()
                .map(Result::unwrap_or_default),
        );
    }
    let blocked = split_keywords(&config.search_block_words);
    merge_search(&servers, results, &keyword, season, movie, &blocked)
}

// Keep each server's own candidates until resolution has a usable episode.
// Manual search still deduplicates its combined results for the menu.
async fn search_servers(
    servers: &[String],
    keyword: &str,
    movie_year: Option<i32>,
) -> Vec<Result<Vec<DanmakuAnime>, Error>> {
    let mut tasks = tokio::task::JoinSet::new();
    for (i, server) in servers.iter().cloned().enumerate() {
        let keyword = keyword.to_owned();
        tasks.spawn(async move {
            let found = call(
                &server,
                "/api/v2/search/anime",
                &[("keyword", &keyword)],
                None,
            )
            .await
            .and_then(|j| {
                Ok(list(&j, "animes")?
                    .iter()
                    .filter(|a| a.is_object() && year_fits(a, movie_year))
                    .map(|a| anime_of(&server, a))
                    .collect())
            });
            (i, found)
        });
    }
    let mut results =
        vec![Err(Error::Cancelled("danmaku_search: worker stopped".into())); servers.len()];
    while let Some(reply) = tasks.join_next().await {
        if let Ok((i, result)) = reply {
            if let Err(e) = &result {
                emit(
                    Level::Warn,
                    &format!(
                        "operation=danmaku_search serverIndex={i} errorCode={}",
                        e.code()
                    ),
                );
            }
            results[i] = result;
        } else {
            emit(
                Level::Error,
                "operation=danmaku_search stage=join outcome=failed",
            );
        }
    }
    results
}

fn merge_search(
    servers: &[String],
    results: Vec<Vec<DanmakuAnime>>,
    keyword: &str,
    season: Option<i32>,
    movie: bool,
    blocked: &[String],
) -> Vec<DanmakuAnime> {
    // Filter before claiming an ID. A blocked hit must not hide a clean
    // response from this server or a backup.
    let mut results = results;
    for hits in &mut results {
        hits.retain(|a| {
            !a.title.trim().is_empty() && !blocked.iter().any(|w| a.title.contains(w.as_str()))
        });
    }
    let own_titles: std::collections::HashSet<_> = servers
        .iter()
        .zip(&results)
        .filter(|(s, _)| !is_builtin(s))
        .flat_map(|(_, hits)| hits.iter().map(|a| title_identity(&a.title)))
        .collect();
    let mut seen = std::collections::HashSet::new();
    let mut merged = Vec::new();
    for (server, found) in servers.iter().zip(results) {
        let builtin = is_builtin(server);
        for a in found {
            if (!builtin || !own_titles.contains(&title_identity(&a.title)))
                && seen.insert((builtin, a.anime_id))
            {
                merged.push(a);
            }
        }
    }
    rank_animes(merged, keyword, season, movie, &[])
}

#[uniffi::export(async_runtime = "tokio")]
pub async fn danmaku_episodes(anime: DanmakuAnime) -> Result<Vec<DanmakuEpisode>, Error> {
    let j = call(
        &anime.server,
        &format!("/api/v2/bangumi/{}", anime.anime_id),
        &[],
        None,
    )
    .await?;
    Ok(list(&j["bangumi"], "episodes")?
        .iter()
        .filter(|e| e.is_object())
        .map(|e| episode_of(&anime.server, e))
        .collect())
}

struct Candidate {
    server: String,
    episode_id: i64,
    source: String,
}

async fn match_server(
    server: &str,
    target: &DanmakuTarget,
    blocked: &[String],
) -> Result<Option<Candidate>, Error> {
    // The built-in API rejects our metadata-only fileNameOnly request.
    // Use the title/season/episode lookup below for that source.
    if is_builtin(server) {
        return Ok(None);
    }
    let body = json!({ "fileName": file_name(target) });
    let j = call(server, "/api/v2/match", &[], Some(body)).await?;
    match j["isMatched"].as_bool() {
        Some(false) => return Ok(None),
        Some(true) => {}
        None => {
            return Err(Error::InvalidResponse(
                "danmaku match: expected isMatched".into(),
            ))
        }
    }
    for m in list(&j, "matches")? {
        let title = text(&m["animeTitle"]);
        if !match_fits(&title, &target.title, target.season)
            || !year_fits(m, target.movie_year)
            || blocked.iter().any(|word| title.contains(word))
        {
            continue;
        }
        let ep = episode_of(server, m);
        if ep.episode_id <= 0 || is_extra(&ep.title) {
            continue;
        }
        // A file-name match is only a suggestion. Some providers supply an
        // episode title but no episodeNumber; others supply conflicting fields.
        if let (false, Some(want)) = (target.movie, target.episode) {
            if !episode_fits(&ep, want) {
                emit(
                    Level::Debug,
                    "operation=danmaku stage=match outcome=skip reason=episodeMismatch",
                );
                continue;
            }
        }
        return Ok(Some(Candidate {
            server: ep.server,
            episode_id: ep.episode_id,
            source: source_label(&title, &ep.title),
        }));
    }
    Ok(None)
}

/// Parsed comments before filtering, for the last few episodes: switching
/// back or changing filters needs no new download.
struct RawEpisode {
    rows: Vec<DanmakuComment>,
    single_source: bool,
}
type RawCache = VecDeque<(String, Arc<RawEpisode>)>;
static RAW: LazyLock<Mutex<RawCache>> = LazyLock::new(|| Mutex::new(VecDeque::new()));

/// One episode's comments, filtered and coloured by `config`.
#[uniffi::export(async_runtime = "tokio")]
pub async fn danmaku_load(
    config: DanmakuConfig,
    server: String,
    episode_id: i64,
    source: String,
) -> Result<DanmakuTrack, Error> {
    load_track(
        &config,
        Candidate {
            server,
            episode_id,
            source,
        },
    )
    .await
}

async fn load_track(config: &DanmakuConfig, candidate: Candidate) -> Result<DanmakuTrack, Error> {
    let Candidate {
        server,
        episode_id,
        mut source,
    } = candidate;
    let key = format!("{server}#{episode_id}");
    let cached = {
        let raw = RAW.lock().unwrap_or_else(|e| e.into_inner());
        raw.iter().find(|(k, _)| *k == key).map(|(_, v)| v.clone())
    };
    let mut single_source = cached.as_ref().is_some_and(|v| v.single_source);
    let response = if cached.is_some() {
        None
    } else {
        let path = format!("/api/v2/comment/{episode_id}");
        let mut query = [
            ("withRelated", "true"),
            ("chConvert", "0"),
            ("format", "json"),
        ];
        let mut reply = fetch(&server, &path, &query, None).await?;
        if reply.body.is_none() {
            emit(
                Level::Info,
                "operation=danmaku stage=download outcome=retry withRelated=false",
            );
            single_source = true;
            query[0].1 = "false";
            reply = fetch(&server, &path, &query, None).await?;
        }
        Some(reply.bytes()?)
    };
    if single_source {
        source = source_label(&source, "仅当前来源");
    }
    let blocked = split_keywords(&config.block_words);
    let (convert, max_count, color_mode) = (config.convert, config.max_count, config.color_mode);
    let (comments, parsed, raw_count, filtered_count) = tokio::task::spawn_blocking(move || {
        let mut rng = Rng::seeded();
        let mut sample = Sample::new(convert, &blocked, max_count, &mut rng);
        let mut raw_count = cached.as_ref().map_or(0, |c| c.rows.len());
        let mut parsed = None;
        if let Some((what, bytes)) = response {
            // Account for Vec's spare capacity too. Once over budget this episode
            // still contributes to the sample, but won't be retained after playback.
            let mut raw = Vec::new();
            let mut cost = 0;
            decode_comments(&what, &bytes, |row| {
                raw_count += 1;
                sample.push(&row);
                if cost <= RAW_EPISODE_BYTES {
                    cost += 2 * std::mem::size_of::<DanmakuComment>() + row.text.capacity();
                    if cost <= RAW_EPISODE_BYTES {
                        raw.push(row);
                    } else {
                        raw = Vec::new();
                    }
                }
            })?;
            if !raw.is_empty() {
                parsed = Some(Arc::new(RawEpisode {
                    rows: raw,
                    single_source,
                }));
            }
        } else if let Some(rows) = cached {
            for row in &rows.rows {
                sample.push(row);
            }
        }
        let filtered = raw_count - sample.seen;
        Ok::<_, Error>((
            sample.finish(color_mode),
            parsed,
            raw_count as i32,
            filtered as i32,
        ))
    })
    .await
    .map_err(|_| Error::Cancelled("danmaku_load: parse worker stopped".into()))??;
    if let Some(parsed) = parsed {
        let mut raw = RAW.lock().unwrap_or_else(|e| e.into_inner());
        raw.retain(|(k, _)| *k != key);
        raw.push_back((key, parsed));
        while raw.len() > RAW_CACHE {
            raw.pop_front();
        }
    }
    Ok(DanmakuTrack {
        comments,
        source,
        server,
        episode_id,
        raw_count,
        filtered_count,
    })
}

// ---- resolving one episode ------------------------------------------------

/// What to look for when playing `item` on server `server_id`.
#[uniffi::export]
pub fn danmaku_target(server_id: String, item: MediaItem) -> DanmakuTarget {
    let episode = item.kind == ItemKind::Episode;
    DanmakuTarget {
        title: if episode {
            item.series_name
                .clone()
                .unwrap_or_else(|| item.name.clone())
        } else {
            item.name.clone()
        },
        key: if episode {
            format!(
                "{server_id}/{}/s{}",
                item.series_id.as_deref().unwrap_or(&item.id),
                item.season_number.unwrap_or(0)
            )
        } else {
            format!("{server_id}/{}", item.id)
        },
        season: if episode { item.season_number } else { None },
        episode: if episode && !is_extra(&item.name) {
            local_episode(&item)
        } else {
            None
        },
        movie: !episode,
        movie_year: if item.kind == ItemKind::Movie {
            item.year
                .filter(|&y| y > 0)
                .or_else(|| title_year(&item.name))
        } else {
            None
        },
    }
}

/// 「Title S01E02」 for auto-match; a movie is its title.
pub fn file_name(t: &DanmakuTarget) -> String {
    match (t.movie, t.season, t.episode) {
        (false, Some(s), Some(e)) => format!("{} S{s:02}E{e:02}", t.title),
        _ => t.title.clone(),
    }
}

fn source_label(anime: &str, episode: &str) -> String {
    [anime, episode]
        .iter()
        .filter(|s| !s.trim().is_empty())
        .copied()
        .collect::<Vec<_>>()
        .join(" · ")
}

/// The remembered pick first (while its server is still in use), then the
/// servers' auto-match (if it really is this title and season), then a
/// search for the closest title. None when nothing fits.
#[uniffi::export(async_runtime = "tokio")]
pub async fn danmaku_resolve(
    store: Arc<Store>,
    config: DanmakuConfig,
    target: DanmakuTarget,
) -> Result<Option<DanmakuTrack>, Error> {
    let choice = danmaku_choice(store, target.key.clone())?;
    resolve(config, target, choice).await
}

/// Try automatic sources again without reading or replacing a viewer's saved pick.
#[uniffi::export(async_runtime = "tokio")]
pub async fn danmaku_rematch(
    config: DanmakuConfig,
    target: DanmakuTarget,
) -> Result<Option<DanmakuTrack>, Error> {
    resolve(config, target, None).await
}

fn server_key(server: &str) -> String {
    use std::hash::{BuildHasher, RandomState};
    static KEYS: LazyLock<RandomState> = LazyLock::new(RandomState::new);
    format!("{:016x}", KEYS.hash_one(server))
}

/// Return partial failures even when another server supplied an empty episode.
/// Non-empty retry keys restrict the lookup to still-enabled sources.
#[uniffi::export(async_runtime = "tokio")]
pub async fn danmaku_report(
    store: Arc<Store>,
    config: DanmakuConfig,
    target: DanmakuTarget,
    rematch: bool,
    retry_keys: Vec<String>,
) -> Result<DanmakuReport, Error> {
    let choice = if rematch {
        None
    } else {
        danmaku_choice(store, target.key.clone())?
    };
    Ok(run_resolution(config, target, choice, &retry_keys).await.0)
}

async fn resolve(
    config: DanmakuConfig,
    target: DanmakuTarget,
    choice: Option<DanmakuChoice>,
) -> Result<Option<DanmakuTrack>, Error> {
    let (report, error) = run_resolution(config, target, choice, &[]).await;
    match (report.track, error) {
        (None, Some(e)) => Err(e),
        (track, _) => Ok(track),
    }
}

async fn run_resolution(
    config: DanmakuConfig,
    target: DanmakuTarget,
    choice: Option<DanmakuChoice>,
    retry: &[String],
) -> (DanmakuReport, Option<Error>) {
    let mut servers = servers(&config);
    servers.retain(|s| retry.is_empty() || retry.contains(&server_key(s)));
    let mut attempts = Attempts::default();
    let track = tokio::time::timeout(
        RESOLVE_TIMEOUT,
        resolve_sources(&config, &target, choice, &servers, &mut attempts),
    )
    .await;
    let track = match track {
        Ok(track) => track,
        Err(_) => {
            for server in &servers {
                if attempts
                    .reports
                    .get(server)
                    .is_none_or(|r| r.outcome == DanmakuOutcome::NoMatch)
                {
                    attempts.fail(
                        server,
                        Error::Timeout("danmaku: 匹配和下载超时，请检查弹幕源".into()),
                        false,
                    );
                }
            }
            None
        }
    };
    let sources = servers
        .iter()
        .enumerate()
        .map(|(i,s)| {
            let report = attempts
                .reports
                .remove(s)
                .unwrap_or_else(|| summary(s, DanmakuOutcome::Skipped));
            emit(Level::Debug, &format!(
                "operation=danmaku stage=resolve sourceIndex={i} outcome={:?} raw={} blocked={} retryable={} errorCode={}",
                report.outcome, report.raw_count, report.filtered_count, report.retryable, report.error_code.as_deref().unwrap_or("none")
            ));
            report
        })
        .collect();
    (
        DanmakuReport {
            track: track.or(attempts.empty),
            sources,
        },
        attempts.download_failure.or(attempts.lookup_failure),
    )
}

fn summary(server: &str, outcome: DanmakuOutcome) -> DanmakuSourceReport {
    DanmakuSourceReport {
        key: server_key(server),
        outcome,
        raw_count: 0,
        filtered_count: 0,
        error_code: None,
        retryable: false,
    }
}

#[derive(Default)]
struct Attempts {
    downloaded: HashSet<(String, i64)>,
    reports: HashMap<String, DanmakuSourceReport>,
    empty: Option<DanmakuTrack>,
    lookup_failure: Option<Error>,
    download_failure: Option<Error>,
}

impl Attempts {
    fn fail(&mut self, server: &str, e: Error, download: bool) {
        let stage = if download { "download" } else { "lookup" };
        emit(
            Level::Warn,
            &format!(
                "operation=danmaku stage={stage} outcome=failed errorCode={}",
                e.code()
            ),
        );
        let mut report = summary(server, DanmakuOutcome::Failed);
        report.error_code = Some(e.code().to_owned());
        report.retryable = matches!(
            e,
            Error::Timeout(_)
                | Error::Transport(_)
                | Error::ServerError(_)
                | Error::RateLimited(_)
                | Error::Cancelled(_)
        );
        if download
            || self
                .reports
                .get(server)
                .is_none_or(|r| r.outcome != DanmakuOutcome::Failed)
        {
            self.reports.insert(server.into(), report);
        }
        if download {
            &mut self.download_failure
        } else {
            &mut self.lookup_failure
        }
        .get_or_insert(e);
    }

    fn complete(
        &mut self,
        server: &str,
        result: Result<DanmakuTrack, Error>,
    ) -> Option<DanmakuTrack> {
        match result {
            Ok(track) => {
                let had_rows = track.raw_count > 0;
                let outcome = if !had_rows {
                    DanmakuOutcome::Empty
                } else if track.comments.is_empty() {
                    DanmakuOutcome::Filtered
                } else {
                    DanmakuOutcome::Ready
                };
                let mut report = summary(server, outcome);
                report.raw_count = track.raw_count;
                report.filtered_count = track.filtered_count;
                self.reports.insert(server.into(), report);
                if had_rows {
                    return Some(track);
                }
                self.empty.get_or_insert(track);
            }
            Err(e) => self.fail(server, e, true),
        }
        None
    }

    // Remembered, matched and searched candidates can all refer to the same episode.
    async fn try_candidate(
        &mut self,
        config: &DanmakuConfig,
        server: &str,
        candidate: Result<Option<Candidate>, Error>,
    ) -> Option<DanmakuTrack> {
        match candidate {
            Ok(Some(c)) if self.downloaded.insert((c.server.clone(), c.episode_id)) => {
                self.complete(server, load_track(config, c).await)
            }
            Ok(_) => {
                self.reports
                    .entry(server.into())
                    .or_insert_with(|| summary(server, DanmakuOutcome::NoMatch));
                None
            }
            Err(e) => {
                self.fail(server, e, false);
                None
            }
        }
    }
}

// Match concurrently. The first configured source gets an exclusive window
// for the comments request. If it stalls (during match or download), permit
// exactly one already validated backup to race it. Dropping the set cancels
// the other HTTP futures; no lower-priority task can publish a second track.
async fn match_batch(
    config: &DanmakuConfig,
    target: &DanmakuTarget,
    blocked: &[String],
    servers: &[String],
    attempts: &mut Attempts,
) -> Option<DanmakuTrack> {
    enum Reply {
        Match(usize, Result<Option<Candidate>, Error>),
        Load(usize, Result<DanmakuTrack, Error>),
    }
    let mut pending = tokio::task::JoinSet::new();
    for (i, server) in servers.iter().cloned().enumerate() {
        let target = target.clone();
        let blocked = blocked.to_vec();
        pending
            .spawn(async move { Reply::Match(i, match_server(&server, &target, &blocked).await) });
    }
    let mut ready: Vec<Option<Candidate>> = (0..servers.len()).map(|_| None).collect();
    let mut done = vec![false; servers.len()];
    let grace = tokio::time::sleep(Duration::from_millis(200));
    tokio::pin!(grace);
    let mut slow = false;
    let mut backup_started = false;
    while let Some(first) = done.iter().position(|done| !done) {
        let eligible = if slow && !backup_started {
            servers.len()
        } else {
            first + 1
        };
        // Always consider a ready primary first, even if the timer also fired.
        if let Some(i) = (first..eligible).find(|&i| ready[i].is_some()) {
            let candidate = ready[i].take().unwrap();
            if !attempts
                .downloaded
                .insert((candidate.server.clone(), candidate.episode_id))
            {
                done[i] = true;
                continue;
            }
            if i != first {
                backup_started = true;
                emit(
                    Level::Info,
                    "operation=danmaku stage=download outcome=backup reason=slow",
                );
            }
            let config = config.clone();
            pending.spawn(async move { Reply::Load(i, load_track(&config, candidate).await) });
            continue;
        }
        let result = tokio::select! {
            biased;
            result = pending.join_next() => result,
            _ = &mut grace, if !slow => { slow = true; continue; }
        };
        match result {
            Some(Ok(Reply::Match(i, Ok(Some(c))))) => ready[i] = Some(c),
            Some(Ok(Reply::Match(i, result))) => {
                done[i] = true;
                attempts.try_candidate(config, &servers[i], result).await;
            }
            Some(Ok(Reply::Load(i, result))) => {
                done[i] = true;
                if let Some(track) = attempts.complete(&servers[i], result) {
                    return Some(track);
                }
            }
            // A stopped worker must not turn a request into a false “no match”.
            _ => {
                attempts.fail(
                    &servers[first],
                    Error::Cancelled("danmaku_match: worker stopped".into()),
                    false,
                );
                done[first] = true;
            }
        }
    }
    None
}

async fn resolve_sources(
    config: &DanmakuConfig,
    target: &DanmakuTarget,
    choice: Option<DanmakuChoice>,
    servers: &[String],
    attempts: &mut Attempts,
) -> Option<DanmakuTrack> {
    // The saved choice is a *season* offset, never evidence that an
    // unnumbered item is episode one. Manual search/load stays available.
    if !target.movie && target.episode.is_none_or(|n| n <= 0) {
        emit(
            Level::Debug,
            "operation=danmaku stage=resolve outcome=skip reason=unknownEpisode",
        );
        return None;
    }
    if let Some(DanmakuChoice {
        server: Some(server),
        anime_id: Some(anime_id),
        anime_title,
        offset,
        ..
    }) = choice
    {
        if servers.contains(&server) {
            let anime = DanmakuAnime {
                server: server.clone(),
                anime_id,
                title: anime_title.unwrap_or_default(),
                kind: String::new(),
                episode_count: None,
            };
            let candidate = episode_of_anime(anime, target, Some(offset)).await;
            if let Some(track) = attempts.try_candidate(config, &server, candidate).await {
                return Some(track);
            }
        }
    }
    // A special (S00) and a regular episode can have the same number.
    // A viewer's explicit mapping above is still valid for specials.
    if target.season != Some(0) && !target.title.trim().is_empty() {
        let blocked = split_keywords(&config.search_block_words);
        for batch in servers.chunks(MAX_PARALLEL_SERVERS) {
            if let Some(track) = match_batch(config, target, &blocked, batch, attempts).await {
                return Some(track);
            }
        }
        // Keep one best title per server. The same anime ID from another
        // server may still be playable if the first one cannot deliver it.
        for batch in servers.chunks(MAX_PARALLEL_SERVERS) {
            let mut best = Vec::new();
            for (server, result) in batch
                .iter()
                .zip(search_servers(batch, &target.title, target.movie_year).await)
            {
                let hits = match result {
                    Ok(hits) => hits,
                    Err(e) => {
                        attempts.fail(server, e, false);
                        continue;
                    }
                };
                let ranked =
                    rank_animes(hits, &target.title, target.season, target.movie, &blocked);
                if let Some(anime) = pick_anime(&ranked, &target.title, target.season, target.movie)
                {
                    best.push(anime);
                }
            }
            for anime in rank_animes(best, &target.title, target.season, target.movie, &[]) {
                let server = anime.server.clone();
                let candidate = episode_of_anime(anime, target, None).await;
                if let Some(track) = attempts.try_candidate(config, &server, candidate).await {
                    return Some(track);
                }
            }
        }
    }
    None
}

/// Only a saved manual pick may use positional numbering for an unlabelled episode.
async fn episode_of_anime(
    anime: DanmakuAnime,
    target: &DanmakuTarget,
    saved_offset: Option<i32>,
) -> Result<Option<Candidate>, Error> {
    let episodes = danmaku_episodes(anime.clone()).await?;
    let picked = if target.movie {
        episodes
            .iter()
            .find(|ep| ep.episode_id > 0 && (saved_offset.is_some() || !is_extra(&ep.title)))
    } else {
        target.episode.and_then(|n| match saved_offset {
            Some(offset) => pick_episode(&episodes, n.checked_add(offset)?),
            None => episodes
                .iter()
                .find(|ep| episode_fits(ep, n) && !is_extra(&ep.title)),
        })
    };
    Ok(picked.map(|ep| Candidate {
        source: source_label(&anime.title, &ep.title),
        episode_id: ep.episode_id,
        server: anime.server,
    }))
}

// ---- remembered choices ---------------------------------------------------

fn choices(db: &rusqlite::Connection) -> Result<Vec<Value>, Error> {
    let Some(raw) = Store::read_setting(db, CHOICES_KEY.into())? else {
        return Ok(Vec::new());
    };
    serde_json::from_str(&raw)
        .map_err(|_| Error::Storage("danmaku.choices: invalid stored list".into()))
}

#[uniffi::export]
pub fn danmaku_choice(store: Arc<Store>, key: String) -> Result<Option<DanmakuChoice>, Error> {
    Ok(choices(&store.conn())?
        .into_iter()
        .find(|r| r["key"].as_str() == Some(&key))
        .map(|r| DanmakuChoice {
            server: r["server"].as_str().map(str::to_owned),
            anime_id: r["animeId"].as_i64(),
            anime_title: r["animeTitle"].as_str().map(str::to_owned),
            offset: r["offset"]
                .as_i64()
                .and_then(|n| i32::try_from(n).ok())
                .unwrap_or(0),
            shift_ms: r["shiftMs"].as_i64().unwrap_or(0),
        }))
}

/// Serialize the read and write across all open connections to this DB.
#[uniffi::export]
pub fn danmaku_set_choice(
    store: Arc<Store>,
    key: String,
    choice: DanmakuChoice,
) -> Result<(), Error> {
    if key.trim().is_empty() {
        return Err(Error::InvalidArgument(
            "danmaku_set_choice: empty key".into(),
        ));
    }
    let mut db = store.conn();
    let tx = db
        .transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)
        .map_err(storage)?;
    let mut rows = choices(&tx)?;
    rows.retain(|r| r["key"].as_str() != Some(&key));
    rows.push(json!({"key": key, "server": choice.server, "animeId": choice.anime_id,
                     "animeTitle": choice.anime_title, "offset": choice.offset, "shiftMs": choice.shift_ms}));
    rows.drain(..rows.len().saturating_sub(CHOICES_MAX));
    Store::write_setting(
        &tx,
        CHOICES_KEY.into(),
        Some(Value::Array(rows).to_string()),
    )?;
    tx.commit().map_err(storage)
}

// ---- comments: parse, filter, colour --------------------------------------

/// `/api/v2/comment` body. `p` is "time,mode,color,…"; with 8+ parts it is
/// bilibili's "time,mode,size,color,…". Mode 4 = bottom, 5 = top, else scroll.
pub fn parse_comments(json: &Value) -> Vec<DanmakuComment> {
    let mut rows: Vec<_> = json["comments"]
        .as_array()
        .into_iter()
        .flatten()
        .filter_map(parse_comment)
        .collect();
    rows.sort_by_key(|row| row.time_ms);
    rows
}

fn parse_comment(c: &Value) -> Option<DanmakuComment> {
    let value = c
        .get("m")
        .filter(|m| !m.is_null())
        .or_else(|| c.get("message"))?;
    let message = text(value);
    let mut words = message.split_whitespace();
    let mut text = words.next()?.to_owned();
    for word in words {
        text.push(' ');
        text.push_str(word);
    }
    let p = c.get("p")?;
    let number;
    let p = if let Some(s) = p.as_str() {
        s
    } else {
        number = p.to_string();
        &number
    };
    let mut fields = p.split(',');
    let time = fields
        .next()?
        .trim()
        .parse::<f64>()
        .ok()
        .filter(|t| t.is_finite() && *t >= 0.0)?;
    let integer = |field: &str| field.trim().parse::<i64>().ok();
    let mode = fields.next().and_then(integer).unwrap_or(1);
    let color = fields.next();
    let bili = fields.next();
    let color = if fields.nth(3).is_some() { bili } else { color };
    Some(DanmakuComment {
        time_ms: (time * 1000.0).round() as i64,
        text,
        mode: match mode {
            4 => DanmakuMode::Bottom,
            5 => DanmakuMode::Top,
            _ => DanmakuMode::Scroll,
        },
        color: (color.and_then(integer).unwrap_or(0xFF_FFFF) & 0xFF_FFFF) as u32,
    })
}

// One JSON row at a time. Keep accepting mixed numeric/text values and either
// message spelling without building a tree of every provider's extra fields.
struct Comments<'a>(&'a mut dyn FnMut(DanmakuComment));

impl<'de> DeserializeSeed<'de> for &mut Comments<'_> {
    type Value = ();
    fn deserialize<D: Deserializer<'de>>(self, d: D) -> Result<(), D::Error> {
        d.deserialize_seq(self)
    }
}

impl<'de> Visitor<'de> for &mut Comments<'_> {
    type Value = ();
    fn expecting(&self, f: &mut std::fmt::Formatter) -> std::fmt::Result {
        f.write_str("danmaku comment array")
    }
    fn visit_seq<A: SeqAccess<'de>>(self, mut seq: A) -> Result<(), A::Error> {
        while let Some(row) = seq.next_element::<Value>()? {
            if let Some(c) = parse_comment(&row) {
                (self.0)(c)
            }
        }
        Ok(())
    }
}

impl<'de> Visitor<'de> for Comments<'_> {
    type Value = Result<(), Error>;
    fn expecting(&self, f: &mut std::fmt::Formatter) -> std::fmt::Result {
        f.write_str("danmaku response object")
    }
    fn visit_map<A: MapAccess<'de>>(mut self, mut map: A) -> Result<Self::Value, A::Error> {
        let (mut found, mut failed, mut message) = (false, false, Value::Null);
        while let Some(key) = map.next_key::<String>()? {
            match key.as_str() {
                "comments" if !found => {
                    found = true;
                    map.next_value_seed(&mut self)?;
                }
                "comments" => return Err(serde::de::Error::duplicate_field("comments")),
                "success" => failed = map.next_value::<Value>()? == Value::Bool(false),
                "errorMessage" => message = map.next_value::<Value>()?,
                _ => {
                    map.next_value::<IgnoredAny>()?;
                }
            }
        }
        Ok(if failed {
            Err(Error::ServerError(
                message
                    .as_str()
                    .unwrap_or("server returned an error")
                    .into(),
            ))
        } else if !found {
            Err(Error::InvalidResponse("expected array 'comments'".into()))
        } else {
            Ok(())
        })
    }
}

fn decode_comments(
    what: &str,
    bytes: &[u8],
    mut row: impl FnMut(DanmakuComment),
) -> Result<(), Error> {
    let mut decoder = serde_json::Deserializer::from_slice(bytes);
    let invalid = |e: serde_json::Error| {
        Error::InvalidResponse(format!(
            "{what}: invalid comment response at line {} column {}",
            e.line(),
            e.column()
        ))
    };
    let result = decoder
        .deserialize_map(Comments(&mut row))
        .map_err(invalid)?;
    decoder.end().map_err(invalid)?;
    result.map_err(|e| e.context(what))
}

/// Red, yellow, orange, pink, purple, light blue, light green.
pub const PALETTE: [u32; 7] = [
    16711680, 16776960, 16752384, 16738740, 13445375, 11730943, 11730790,
];

/// Small xorshift; colours and thinning need no strong randomness.
pub struct Rng(u64);

impl Rng {
    pub fn seeded() -> Self {
        let mut seed = [0u8; 8];
        let _ = getrandom::getrandom(&mut seed);
        Self(u64::from_le_bytes(seed) | 1)
    }

    pub fn with_seed(seed: u64) -> Self {
        Self(seed | 1)
    }

    fn next(&mut self) -> u64 {
        let mut x = self.0;
        x ^= x << 13;
        x ^= x >> 7;
        x ^= x << 17;
        self.0 = x;
        x
    }

    fn below(&mut self, n: usize) -> usize {
        (self.next() % n as u64) as usize
    }
}

/// 简 → 繁, one character at a time (OpenCC's character table, first form).
static S2T: LazyLock<HashMap<char, char>> = LazyLock::new(|| {
    include_str!("../data/opencc/STCharacters.txt")
        .lines()
        .filter(|l| !l.starts_with('#'))
        .filter_map(|l| {
            let (from, to) = l.split_once('\t')?;
            let mut from = from.chars();
            let first = from.next()?;
            let to = to.split(' ').next()?.chars().next()?;
            from.next().is_none().then_some((first, to))
        })
        .collect()
});

pub fn simplified_to_traditional(s: &str) -> String {
    s.chars().map(|c| *S2T.get(&c).unwrap_or(&c)).collect()
}

/// Conversion, blocked words, the count limit (random, even over the
/// whole video) and colours, in that order.
pub fn process_comments(
    input: &[DanmakuComment],
    convert: DanmakuConvert,
    block_words: &[String],
    max_count: i32,
    color_mode: DanmakuColorMode,
    rng: &mut Rng,
) -> Vec<DanmakuComment> {
    let mut sample = Sample::new(convert, block_words, max_count, rng);
    for row in input {
        sample.push(row);
    }
    sample.finish(color_mode)
}

/// Reservoir sampling keeps a uniform selection across the whole episode
/// without first cloning every comment. Apply blocking before counting rows.
struct Sample<'a> {
    convert: DanmakuConvert,
    blocked: &'a [String],
    limit: usize,
    seen: usize,
    list: Vec<DanmakuComment>,
    rng: &'a mut Rng,
}

impl<'a> Sample<'a> {
    fn new(
        convert: DanmakuConvert,
        blocked: &'a [String],
        max_count: i32,
        rng: &'a mut Rng,
    ) -> Self {
        Self {
            convert,
            blocked,
            limit: usize::try_from(max_count).unwrap_or(0),
            seen: 0,
            list: Vec::new(),
            rng,
        }
    }

    fn push(&mut self, row: &DanmakuComment) {
        let text = match self.convert {
            DanmakuConvert::None => std::borrow::Cow::Borrowed(row.text.as_str()),
            DanmakuConvert::T2s => std::borrow::Cow::Owned(fast2s::convert(&row.text)),
            DanmakuConvert::S2t => std::borrow::Cow::Owned(simplified_to_traditional(&row.text)),
        };
        if self.blocked.iter().any(|w| text.contains(w.as_str())) {
            return;
        }
        self.seen += 1;
        let entry = || DanmakuComment {
            text: text.into_owned(),
            time_ms: row.time_ms,
            mode: row.mode,
            color: row.color,
        };
        if self.limit == 0 || self.list.len() < self.limit {
            self.list.push(entry());
        } else {
            let index = self.rng.below(self.seen);
            if index < self.limit {
                self.list[index] = entry();
            }
        }
    }

    fn finish(mut self, color_mode: DanmakuColorMode) -> Vec<DanmakuComment> {
        self.list.sort_by_key(|c| c.time_ms);
        if color_mode != DanmakuColorMode::None {
            for c in &mut self.list {
                c.color = match color_mode {
                    DanmakuColorMode::White => 0xFF_FFFF,
                    DanmakuColorMode::Partial if self.rng.next() & 1 == 0 => 0xFF_FFFF,
                    _ => PALETTE[self.rng.below(PALETTE.len())],
                };
            }
        }
        self.list
    }
}

// ---- matching rules -------------------------------------------------------

/// A tagged year is evidence for a movie, but never infer it from a title
/// containing digits (e.g. 1917). Keep qualifiers like "(前传)" significant.
fn title_identity(title: &str) -> (String, Option<i32>) {
    let lower = title.to_lowercase();
    let mut out = String::new();
    let mut year = None;
    let mut rest = lower.as_str();
    while let Some(c) = rest.chars().next() {
        rest = &rest[c.len_utf8()..];
        let close = match c {
            '【' => Some('】'),
            '[' => Some(']'),
            '(' => Some(')'),
            '（' => Some('）'),
            _ => None,
        };
        if let Some((inside, tail)) = close.and_then(|end| rest.split_once(end)) {
            let tag = inside.trim();
            if tag.len() == 4 && tag.bytes().all(|b| b.is_ascii_digit()) {
                year = tag.parse().ok();
                rest = tail;
                continue;
            }
            if matches!(c, '【' | '[') && !is_extra(tag) {
                rest = tail;
                continue;
            }
        }
        if !c.is_whitespace() {
            out.push(c);
        }
    }
    (out, year)
}

pub fn same_title_key(title: &str) -> String {
    title_identity(title).0
}

fn title_year(title: &str) -> Option<i32> {
    title_identity(title).1
}

fn year_fits(hit: &Value, wanted: Option<i32>) -> bool {
    let Some(wanted) = wanted else { return true };
    let year = int(&hit["year"]).filter(|n| *n > 0);
    year.is_none_or(|n| n == i64::from(wanted))
        && hit["animeTitle"]
            .as_str()
            .and_then(title_year)
            .is_none_or(|y| y == wanted)
}

const ZH_DIGITS: &[(char, i64)] = &[
    ('零', 0),
    ('一', 1),
    ('二', 2),
    ('两', 2),
    ('三', 3),
    ('四', 4),
    ('五', 5),
    ('六', 6),
    ('七', 7),
    ('八', 8),
    ('九', 9),
    ('壹', 1),
    ('贰', 2),
    ('貳', 2),
    ('叁', 3),
    ('參', 3),
    ('肆', 4),
    ('伍', 5),
    ('陆', 6),
    ('陸', 6),
    ('柒', 7),
    ('捌', 8),
    ('玖', 9),
];
const ZH_UNITS: &[(char, i64)] = &[
    ('十', 10),
    ('百', 100),
    ('千', 1000),
    ('拾', 10),
    ('佰', 100),
    ('仟', 1000),
];

fn zh_digit(c: char) -> Option<i64> {
    ZH_DIGITS.iter().find(|(d, _)| *d == c).map(|(_, v)| *v)
}

fn zh_unit(c: char) -> Option<i64> {
    ZH_UNITS.iter().find(|(d, _)| *d == c).map(|(_, v)| *v)
}

/// The numerals the season patterns accept (digits plus 十 / 拾).
fn is_zh_numeral(c: char) -> bool {
    zh_digit(c).is_some() || matches!(c, '十' | '拾')
}

/// 十二 → 12, 二十 → 20, 叁 → 3; Arabic digits as they are.
pub fn chinese_number(s: &str) -> i64 {
    if !s.is_empty() && s.bytes().all(|b| b.is_ascii_digit()) {
        return s.parse().unwrap_or(0);
    }
    let (mut result, mut current, mut last_unit) = (0i64, 0i64, 1i64);
    for c in s.chars() {
        if let Some(d) = zh_digit(c) {
            current = d;
        } else if let Some(unit) = zh_unit(c) {
            if current == 0 {
                current = 1;
            }
            if unit >= last_unit {
                result = result.saturating_add(current).saturating_mul(unit);
            } else {
                result = result.saturating_add(current * unit);
            }
            last_unit = unit;
            current = 0;
        }
    }
    result.saturating_add(current)
}

/// Season 1 matches 「作品(2025)」; season 2 matches 「作品 第二季」 or 「作品2」.
pub fn match_season(anime_title: &str, query: &str, season: i32) -> bool {
    season_of_title(anime_title, query) == Some(season)
}

/// The episode number in 第10集 / 第 10 话 / EP10 / E10 / 10; None otherwise
/// (a year or other number does not count).
pub fn episode_number_in(title: &str) -> Option<i32> {
    let t = title.trim();
    let positive = |n: Option<i64>| n.filter(|n| *n > 0).and_then(|n| i32::try_from(n).ok());
    // 第 N 集 / 话 / 話 / 期 / 回
    for (i, _) in t.match_indices('第') {
        let rest = t[i + '第'.len_utf8()..].trim_start();
        let numeral: String = if rest.starts_with(|c: char| c.is_ascii_digit()) {
            rest.chars().take_while(char::is_ascii_digit).collect()
        } else {
            rest.chars()
                .take_while(|&c| zh_digit(c).is_some() || zh_unit(c).is_some())
                .collect()
        };
        if !numeral.is_empty()
            && rest[numeral.len()..]
                .trim_start()
                .starts_with(['集', '话', '話', '期', '回'])
        {
            return positive(Some(chinese_number(&numeral)));
        }
    }
    // EP10 / E10, not inside a word
    let chars: Vec<char> = t.chars().collect();
    for i in 0..chars.len() {
        if !matches!(chars[i], 'e' | 'E') || (i > 0 && chars[i - 1].is_ascii_alphabetic()) {
            continue;
        }
        let mut j = i + 1;
        if j < chars.len() && matches!(chars[j], 'p' | 'P') {
            j += 1;
        }
        while j < chars.len() && chars[j].is_whitespace() {
            j += 1;
        }
        let run: String = chars[j..]
            .iter()
            .take_while(|c| c.is_ascii_digit())
            .collect();
        if (1..=4).contains(&run.len()) {
            return positive(run.parse().ok());
        }
    }
    if (1..=4).contains(&t.len()) && t.bytes().all(|b| b.is_ascii_digit()) {
        return positive(t.parse().ok());
    }
    None
}

/// Which season a title is after the query: 作品 → 1, 作品 第二季 / 作品2 /
/// 作品 S2 → 2; None when it doesn't start with the query or the rest is not a season.
pub fn season_of_title(anime_title: &str, query: &str) -> Option<i32> {
    season_of_key(&same_title_key(anime_title), &same_title_key(query))
}

fn season_of_key(title: &str, query: &str) -> Option<i32> {
    if query.is_empty() {
        return None;
    }
    let after = title.strip_prefix(query)?;
    if after.is_empty() {
        return Some(1);
    }
    let int = |s: &str| s.parse::<i64>().ok().and_then(|n| i32::try_from(n).ok());
    if let Some(n) = after
        .strip_prefix("season")
        .or_else(|| after.strip_prefix('s'))
    {
        if !n.is_empty() && n.bytes().all(|b| b.is_ascii_digit()) {
            return int(n);
        }
    }
    let body = after.strip_prefix('第').unwrap_or(after);
    let number = body.strip_suffix(['季', '部']).unwrap_or(body);
    if !number.is_empty() && number.bytes().all(|b| b.is_ascii_digit()) {
        return int(number);
    }
    if !number.is_empty() && number != body && number.chars().all(is_zh_numeral) {
        return i32::try_from(chinese_number(number)).ok();
    }
    None
}

/// Whether an auto-match is this title (and season): a different name, or
/// a title that says it is another season, is refused.
pub fn match_fits(anime_title: &str, query: &str, season: Option<i32>) -> bool {
    // File-name matching can return one series covering all seasons.
    let title = same_title_key(anime_title);
    let query = same_title_key(query);
    !query.is_empty()
        && (title == query || season.is_some_and(|s| season_of_key(&title, &query) == Some(s)))
}

/// The wanted season first, then exact titles; blocked or untitled results go.
pub fn rank_animes(
    animes: Vec<DanmakuAnime>,
    query: &str,
    season: Option<i32>,
    movie: bool,
    blocked: &[String],
) -> Vec<DanmakuAnime> {
    let query = same_title_key(query);
    let score = |a: &DanmakuAnime| {
        let title = same_title_key(&a.title);
        if movie {
            let is_movie = a.kind.contains("电影") || a.title.contains("电影");
            return i32::from(title == query) * 2 + i32::from(is_movie);
        }
        if season.is_some() && season_of_key(&title, &query) == season {
            return 3;
        }
        i32::from(title == query)
    };
    let mut scored: Vec<(i32, DanmakuAnime)> = animes
        .into_iter()
        .filter(|a| !a.title.is_empty() && !blocked.iter().any(|w| a.title.contains(w.as_str())))
        .map(|a| (score(&a), a))
        .collect();
    // Stable: equal scores keep the servers' order.
    scored.sort_by_key(|(score, _)| std::cmp::Reverse(*score));
    scored.into_iter().map(|(_, a)| a).collect()
}

/// Only this very title (or explicitly this season): 「作品」 never picks
/// 「作品2外传」, season 2 never picks season 1.
pub fn pick_anime(
    ranked: &[DanmakuAnime],
    query: &str,
    season: Option<i32>,
    movie: bool,
) -> Option<DanmakuAnime> {
    let query = same_title_key(query);
    if query.is_empty() {
        return None;
    }
    ranked
        .iter()
        .find(|a| {
            let title = same_title_key(&a.title);
            if !movie && season.is_some() {
                season_of_key(&title, &query) == season
            } else {
                title == query
            }
        })
        .cloned()
}

/// Replay a viewer's choice. Both clients encode an unnumbered manual
/// selection as the one-based position in the list.
pub fn pick_episode(episodes: &[DanmakuEpisode], number: i32) -> Option<&DanmakuEpisode> {
    if number <= 0 {
        return None;
    }
    episodes
        .iter()
        .find(|ep| episode_fits(ep, number))
        .or_else(|| {
            episodes
                .get(usize::try_from(number - 1).ok()?)
                .filter(|ep| {
                    ep.episode_id > 0
                        && ep.number.is_none()
                        && number_from_label(&ep.title).is_none()
                })
        })
}

#[cfg(test)]
mod tests {
    use super::*;

    fn anime(title: &str, kind: &str) -> DanmakuAnime {
        DanmakuAnime {
            server: "s".into(),
            anime_id: 1,
            title: title.into(),
            kind: kind.into(),
            episode_count: None,
        }
    }

    #[test]
    fn numbers_seasons_and_episodes() {
        assert_eq!(
            season_of_title(&format!("作品第{}季", "十".repeat(100)), "作品"),
            None
        );
        assert_eq!(chinese_number("十二"), 12);
        assert_eq!(chinese_number("二十"), 20);
        assert_eq!(chinese_number("叁"), 3);
        assert_eq!(chinese_number("一百零五"), 105);
        assert!(match_season("凡人修仙传(2025)", "凡人修仙传", 1));
        assert!(match_season("凡人修仙传 第二季", "凡人修仙传", 2));
        assert!(match_season("凡人修仙传2", "凡人修仙传", 2));
        assert!(!match_season("凡人修仙传2", "凡人修仙传", 1));
        assert_eq!(season_of_title("庆余年", "庆余年"), Some(1));
        assert_eq!(season_of_title("庆余年 第二季", "庆余年"), Some(2));
        assert_eq!(season_of_title("庆余年2", "庆余年"), Some(2));
        assert_eq!(season_of_title("庆余年 S3", "庆余年"), Some(3));
        assert_eq!(season_of_title("庆余年 第 4 部", "庆余年"), Some(4));
        assert_eq!(season_of_title("庆余年 解说版", "庆余年"), None);
        assert_eq!(episode_number_in("第10集"), Some(10));
        assert_eq!(episode_number_in("第十二集 出发"), Some(12));
        assert_eq!(number_from_label("2024"), None);
        assert_eq!(number_from_label("EP2024"), Some(2024));
        assert_eq!(episode_number_in("第 7 话 出发"), Some(7));
        assert_eq!(episode_number_in("EP12"), Some(12));
        assert_eq!(episode_number_in("S01 E3"), Some(3));
        assert_eq!(
            episode_number_in("Episode"),
            None,
            "the E of a word is not an episode"
        );
        assert_eq!(episode_number_in("2024"), Some(2024));
        assert_eq!(episode_number_in("12345"), None);
        assert_eq!(episode_number_in("E12345"), None);
        assert_eq!(episode_number_in("精彩片段"), None);
    }

    #[test]
    fn titles_compare_without_tags_year_or_spaces() {
        assert_eq!(same_title_key("凡人 修仙传(2025)【国产剧】"), "凡人修仙传");
        assert_eq!(same_title_key("[字幕组] Show （2019）"), "show");
        assert_eq!(same_title_key("Show (20a9)"), "show(20a9)");
        assert_eq!(same_title_key("未闭合【标签"), "未闭合【标签");
    }

    #[test]
    fn auto_match_must_be_this_title_and_season() {
        assert!(match_fits("凡人修仙传", "凡人修仙传", Some(1)));
        assert!(!match_fits("斗罗大陆", "凡人修仙传", Some(1)));
        assert!(!match_fits("庆余年 第二季", "庆余年", Some(1)));
        assert!(
            match_fits("庆余年", "庆余年", Some(2)),
            "one entry numbering all seasons"
        );
        assert!(!match_fits("庆余年 解说版", "庆余年", Some(2)));
        assert!(!match_fits("庆余年2外传", "庆余年", Some(2)));
        assert!(!match_fits("天外", "天外奇谭", Some(1)));
        assert!(!match_fits("天外（番外）", "天外", None));
        assert!(!match_fits("天外【番外】", "天外", None));
        assert!(!match_fits("", "天外", Some(1)));
        assert!(match_fits("Show Season 2 (2025)", "SHOW", Some(2)));
    }

    #[test]
    fn ranking_and_picking() {
        let found = vec![
            anime("斗罗大陆2绝世唐门", ""),
            anime("斗罗大陆 第二季", ""),
            anime("斗罗大陆(2018)【国创】", ""),
            anime("斗罗大陆 手语版", ""),
        ];
        let blocked = split_keywords("手语，解说");
        let ranked = rank_animes(found.clone(), "斗罗大陆", Some(2), false, &blocked);
        assert_eq!(
            ranked[0].title, "斗罗大陆 第二季",
            "recognized season suffix beats a different title containing the season number"
        );
        assert_eq!(ranked.len(), 3);
        assert_eq!(
            pick_anime(&ranked, "斗罗大陆", Some(2), false)
                .unwrap()
                .title,
            "斗罗大陆 第二季"
        );
        assert!(pick_anime(&[anime("斗罗大陆(2018)", "")], "斗罗大陆", Some(2), false).is_none());
        let first = rank_animes(found, "斗罗大陆", Some(1), false, &blocked);
        assert_eq!(
            pick_anime(&first, "斗罗大陆", Some(1), false)
                .unwrap()
                .title,
            "斗罗大陆(2018)【国创】"
        );
        let movies = rank_animes(
            vec![
                anime("流浪地球 解说", "TV"),
                anime("流浪地球", "剧场版/电影"),
            ],
            "流浪地球",
            None,
            true,
            &[],
        );
        assert_eq!(movies[0].kind, "剧场版/电影");
        let eps = [
            DanmakuEpisode {
                server: "s".into(),
                episode_id: 10,
                title: "第1集".into(),
                number: Some(1),
            },
            DanmakuEpisode {
                server: "s".into(),
                episode_id: 30,
                title: "特别篇".into(),
                number: None,
            },
            DanmakuEpisode {
                server: "s".into(),
                episode_id: 20,
                title: "第2集".into(),
                number: Some(2),
            },
        ];
        assert_eq!(pick_episode(&eps, 2).unwrap().episode_id, 20);
        assert!(
            pick_episode(&eps, 3).is_none(),
            "the third entry explicitly says episode 2"
        );
        assert_eq!(pick_episode(&eps[..2], 2).unwrap().episode_id, 30);
        assert!(pick_episode(&eps, 4).is_none() && pick_episode(&eps, 0).is_none());
    }

    #[test]
    fn comments_parse_and_filter() {
        let body = json!({"comments": [
            {"p": "12.5,1,16777215", "m": "  好  看 "},
            {"p": "3,5,0,255,1,2,3,4", "m": "顶部 bili"},
            {"p": "4,4,65280", "message": "底部"},
            {"p": "-1,1,1", "m": "bad time"},
            {"p": "", "m": "no p"},
            {"p": "5,1", "m": ""},
            {"p": "6,9,notacolor", "m": 42},
        ]});
        let parsed = parse_comments(&body);
        let got: Vec<_> = parsed
            .iter()
            .map(|c| (c.time_ms, c.text.as_str(), c.mode, c.color))
            .collect();
        assert_eq!(
            got,
            vec![
                (3_000, "顶部 bili", DanmakuMode::Top, 255),
                (4_000, "底部", DanmakuMode::Bottom, 65280),
                (6_000, "42", DanmakuMode::Scroll, 0xFF_FFFF),
                (12_500, "好 看", DanmakuMode::Scroll, 0xFF_FFFF),
            ]
        );
        let mut rng = Rng::with_seed(7);
        let out = process_comments(
            &parsed,
            DanmakuConvert::None,
            &split_keywords("好"),
            2,
            DanmakuColorMode::White,
            &mut rng,
        );
        assert_eq!(out.len(), 2);
        assert!(out.windows(2).all(|w| w[0].time_ms <= w[1].time_ms));
        assert!(out
            .iter()
            .all(|c| c.color == 0xFF_FFFF && !c.text.contains('好')));
        let colored = process_comments(
            &parsed,
            DanmakuConvert::None,
            &[],
            0,
            DanmakuColorMode::All,
            &mut rng,
        );
        assert!(colored.iter().all(|c| PALETTE.contains(&c.color)));
    }

    #[test]
    fn script_conversion_both_ways() {
        assert_eq!(
            simplified_to_traditional("发现后面的头发"),
            "發現後面的頭發"
        );
        let c = DanmakuComment {
            time_ms: 0,
            text: "這個視頻".into(),
            mode: DanmakuMode::Scroll,
            color: 0,
        };
        let out = process_comments(
            &[c],
            DanmakuConvert::T2s,
            &[],
            0,
            DanmakuColorMode::None,
            &mut Rng::with_seed(1),
        );
        assert_eq!(out[0].text, "这个视频");
    }

    #[test]
    fn comment_delivery_uses_only_the_official_https_handoff() {
        let origin = url_of(BUILTIN_SERVER, "/api/v2/comment/123").unwrap();
        let cdn = "https://cas2.dandanplay.net/episode/123?format=json";
        assert_eq!(comment_redirect(&origin, cdn).unwrap().as_str(), cdn);
        for bad in [
            "",
            "http://cas2.dandanplay.net/episode",
            "https://cas2.dandanplay.net.example.org/episode",
            "https://user@cas2.dandanplay.net/episode",
            "https://cas2.dandanplay.net:8443/episode",
            origin.as_str(),
        ] {
            assert!(comment_redirect(&origin, bad).is_none());
        }
        for path in [
            "/api/v2/match",
            "/api/v2/comment/1/app",
            "/api/v2/search/anime",
        ] {
            assert!(comment_redirect(&url_of(BUILTIN_SERVER, path).unwrap(), cdn).is_none());
        }
        let custom = url_of("https://example.org", "/api/v2/comment/123").unwrap();
        assert!(comment_redirect(&custom, cdn).is_none());
    }

    #[test]
    fn servers_and_signature() {
        assert_eq!(
            danmaku_normalize_server(" danmu.example.com/tok/ ".into()),
            "https://danmu.example.com/tok"
        );
        assert_eq!(
            danmaku_normalize_server("192.168.1.3:9321/tok".into()),
            "http://192.168.1.3:9321/tok"
        );
        assert_eq!(
            danmaku_normalize_server("nas:9321".into()),
            "http://nas:9321"
        );
        assert_eq!(danmaku_normalize_server("  ".into()), "");
        let [id, ts, sig] =
            dandanplay_signature("app", "secret", "/api/v2/comment/1", 1_700_000_000);
        assert_eq!((id.1.as_str(), ts.1.as_str()), ("app", "1700000000"));
        let want = B64.encode(Sha256::digest(b"app1700000000/api/v2/comment/1secret"));
        assert_eq!(sig.1, want);
        assert!(url_of("https://u:p@host/tok", "/api").is_err());
        assert!(url_of("https://host/tok?x=1", "/api").is_err());
        assert_eq!(
            url_of("https://host/tok", "/api/v2/x").unwrap().as_str(),
            "https://host/tok/api/v2/x"
        );
    }

    #[test]
    fn target_and_file_name() {
        let t = DanmakuTarget {
            title: "作品".into(),
            key: "k".into(),
            season: Some(1),
            episode: Some(2),
            movie: false,
            movie_year: None,
        };
        assert_eq!(file_name(&t), "作品 S01E02");
        let m = DanmakuTarget {
            movie: true,
            season: None,
            episode: None,
            ..t
        };
        assert_eq!(file_name(&m), "作品");
    }
}
