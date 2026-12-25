//! External ratings (IMDb, Rotten Tomatoes, Metacritic, Trakt) from OMDb,
//! MDBList and Trakt, with the stable app's rules (lib/data/metadata,
//! lib/domain/usecases/ratings_resolver.dart): look up only by id, never by
//! title; reject replies for another title; each provider on its own with
//! at most 2 requests at once and a back-off after a quota answer; results
//! cached in SQLite (24 h with ratings, 6 h without) under hashed keys, the
//! stale copy shown when a lookup fails; HTTPS only, no redirects, 1 MB
//! bodies, 8 s per request. Errors are short Chinese texts for the page;
//! they never carry a URL or key.
use std::collections::HashMap;
use std::sync::{Arc, Mutex};
use std::time::Duration;

use rusqlite::OptionalExtension;
use serde_json::{json, Value};
use sha2::{Digest, Sha256};
use tokio::sync::Semaphore;
use url::Url;

use crate::log::{self, Level};
use crate::net::now_ms;
use crate::store::Store;
use crate::tmdb::proxify;
use crate::{ClientIdentity, Error};

const POSITIVE_TTL_MS: i64 = 24 * 3_600_000;
const NEGATIVE_TTL_MS: i64 = 6 * 3_600_000;
const CACHE_LIMIT: i64 = 512;
const MAX_BODY: usize = 1024 * 1024;

#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash, uniffi::Enum)]
pub enum RatingProviderId {
    Omdb,
    Trakt,
    /// Series get Rotten Tomatoes too; free keys allow ~1000 requests a day.
    Mdblist,
}

impl RatingProviderId {
    fn name(self) -> &'static str {
        match self {
            Self::Omdb => "omdb",
            Self::Trakt => "trakt",
            Self::Mdblist => "mdblist",
        }
    }

    fn default_url(self) -> &'static str {
        match self {
            Self::Omdb => "https://www.omdbapi.com",
            Self::Trakt => "https://api.trakt.tv",
            Self::Mdblist => "https://api.mdblist.com",
        }
    }

    fn builtin_key(self) -> &'static str {
        match self {
            Self::Omdb => option_env!("VIORA_OMDB_KEY"),
            Self::Trakt => option_env!("VIORA_TRAKT_CLIENT_ID"),
            Self::Mdblist => option_env!("VIORA_MDBLIST_KEY"),
        }
        .unwrap_or_default()
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, uniffi::Enum)]
pub enum RatingSource {
    Imdb,
    RottenTomatoes,
    Metacritic,
    Trakt,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, uniffi::Enum)]
pub enum RatingKind {
    Movie,
    Series,
    Episode,
}

impl RatingKind {
    fn name(self) -> &'static str {
        match self {
            Self::Movie => "movie",
            Self::Series => "series",
            Self::Episode => "episode",
        }
    }
}

/// Ids belong to this entity; a series id is never used as an episode id.
#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct RatingQuery {
    pub kind: RatingKind,
    pub imdb_id: Option<String>,
    pub tmdb_id: Option<i64>,
    pub series_imdb_id: Option<String>,
    pub series_tmdb_id: Option<i64>,
    pub season: Option<i32>,
    pub episode: Option<i32>,
}

impl RatingQuery {
    fn imdb(&self) -> Option<&str> {
        self.imdb_id.as_deref().filter(|i| valid_imdb(i))
    }
    fn series_imdb(&self) -> Option<&str> {
        self.series_imdb_id.as_deref().filter(|i| valid_imdb(i))
    }
    fn tmdb(&self) -> Option<i64> {
        self.tmdb_id.filter(|t| *t > 0)
    }
    fn series_tmdb(&self) -> Option<i64> {
        self.series_tmdb_id.filter(|t| *t > 0)
    }
    fn has_episode_numbers(&self) -> bool {
        self.season.is_some_and(|s| s >= 0) && self.episode.is_some_and(|e| e > 0)
    }
    fn identity(&self) -> String {
        json!({
            "kind": self.kind.name(), "imdb": self.imdb_id, "tmdb": self.tmdb_id,
            "series_imdb": self.series_imdb_id, "series_tmdb": self.series_tmdb_id,
            "season": self.season, "episode": self.episode,
        })
        .to_string()
    }
}

fn valid_imdb(id: &str) -> bool {
    id.len() > 2 && id.starts_with("tt") && id[2..].bytes().all(|b| b.is_ascii_digit())
}

#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct ExternalRating {
    pub source: RatingSource,
    pub value: f64,
    pub scale: f64,
    pub votes: Option<i64>,
    pub kind: RatingKind,
    pub entity_id: String,
    /// Next to the icon: 87% / 8.0 / 74.
    pub short: String,
    /// 87% / 8.0/10 / 74/100.
    pub formatted: String,
}

fn rating(
    source: RatingSource,
    value: f64,
    scale: f64,
    votes: Option<i64>,
    kind: RatingKind,
    entity_id: &str,
) -> ExternalRating {
    let (short, formatted) = if source == RatingSource::RottenTomatoes {
        let p = format!("{}%", value.round());
        (p.clone(), p)
    } else if scale == 10.0 {
        (format!("{value:.1}"), format!("{value:.1}/10"))
    } else {
        let v = value.round();
        (format!("{v}"), format!("{v}/{}", scale.round()))
    };
    ExternalRating {
        source,
        value,
        scale,
        votes,
        kind,
        entity_id: entity_id.to_owned(),
        short,
        formatted,
    }
}

/// Certification is descriptive metadata, not a parents' guide.
#[derive(Clone, Debug, Default, PartialEq, uniffi::Record)]
pub struct RatingsData {
    pub ratings: Vec<ExternalRating>,
    pub certification: Option<String>,
}

impl RatingsData {
    fn is_empty(&self) -> bool {
        self.ratings.is_empty() && self.certification.is_none()
    }
}

#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct RatingsResult {
    pub data: RatingsData,
    pub fetched_ms: Option<i64>,
    /// `data` is an old copy because the lookup failed.
    pub stale: bool,
    pub error: Option<String>,
    /// No usable id: not a failure, the page shows nothing and no retry.
    pub unsupported: bool,
}

#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct RatingProviderConfig {
    pub id: RatingProviderId,
    pub enabled: bool,
    /// Blank = the provider's own address.
    pub base_url: String,
    /// Blank = the built-in key, if this build has one.
    pub api_key: String,
}

#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct RatingsConfig {
    pub providers: Vec<RatingProviderConfig>,
    /// Reverse proxy base, blank = direct. Must be HTTPS.
    pub proxy_base: String,
}

/// Each provider once, on where this build has a key.
#[uniffi::export]
pub fn ratings_defaults() -> RatingsConfig {
    RatingsConfig {
        providers: [
            RatingProviderId::Omdb,
            RatingProviderId::Trakt,
            RatingProviderId::Mdblist,
        ]
        .into_iter()
        .map(|id| RatingProviderConfig {
            id,
            enabled: !id.builtin_key().is_empty(),
            base_url: String::new(),
            api_key: String::new(),
        })
        .collect(),
        proxy_base: String::new(),
    }
}

#[uniffi::export]
pub fn rating_builtin_key_available(id: RatingProviderId) -> bool {
    !id.builtin_key().is_empty()
}

/// Accepts a copied OMDb / MDBList example link (takes its apikey) and
/// HTML-escaped Trakt ids pasted from chat; refuses anything else.
#[uniffi::export]
pub fn rating_normalize_key(id: RatingProviderId, input: String) -> Result<String, Error> {
    let mut key = unescape_html(input.trim());
    if matches!(id, RatingProviderId::Omdb | RatingProviderId::Mdblist) && key.contains("://") {
        let extracted = Url::parse(&key)
            .ok()
            .and_then(|u| {
                u.query_pairs()
                    .find(|(k, _)| k == "apikey")
                    .map(|(_, v)| v.into_owned())
            })
            .filter(|k| !k.is_empty());
        key = extracted
            .ok_or_else(|| Error::InvalidArgument("示例链接需要包含 apikey 参数".into()))?;
    }
    if key.chars().any(char::is_whitespace) || key.contains("://") || key.contains('&') {
        return Err(Error::InvalidArgument(
            "请填写 Key 或 Client ID，不要填写其他内容".into(),
        ));
    }
    Ok(key)
}

fn unescape_html(s: &str) -> String {
    let mut out = String::new();
    let mut rest = s;
    while let Some(i) = rest.find("&#") {
        out.push_str(&rest[..i]);
        let tail = &rest[i + 2..];
        let (hex, digits) = match tail.strip_prefix(['x', 'X']) {
            Some(t) => (true, t),
            None => (false, tail),
        };
        let end = digits.find(';');
        let code =
            end.and_then(|e| u32::from_str_radix(&digits[..e], if hex { 16 } else { 10 }).ok());
        match (end, code.filter(|c| *c > 0).and_then(char::from_u32)) {
            (Some(e), Some(c)) => {
                out.push(c);
                rest = &digits[e + 1..];
            }
            _ => {
                out.push_str("&#");
                rest = tail;
            }
        }
    }
    out.push_str(rest);
    out.replace("&amp;", "&")
}

/// A failure the page can show; `retry_after_s` starts a back-off.
#[derive(Debug)]
struct Failure {
    message: String,
    retry_after_s: Option<u64>,
}

fn fail(message: &str) -> Failure {
    Failure {
        message: message.to_owned(),
        retry_after_s: None,
    }
}

fn number(v: &Value, scale: f64) -> Option<f64> {
    let n = match v {
        Value::Number(n) => n.as_f64(),
        Value::String(s) => s.trim().parse().ok(),
        _ => None,
    }?;
    (n.is_finite() && (0.0..=scale).contains(&n)).then_some(n)
}

fn votes(v: &Value) -> Option<i64> {
    match v {
        Value::Number(n) => n.as_i64().filter(|n| *n >= 0),
        Value::String(s) => {
            let groups: Vec<&str> = s.split(',').collect();
            let ok = !s.is_empty()
                && groups
                    .iter()
                    .all(|g| !g.is_empty() && g.bytes().all(|b| b.is_ascii_digit()))
                && (groups.len() == 1
                    || (groups[0].len() <= 3 && groups[1..].iter().all(|g| g.len() == 3)));
            if ok {
                s.replace(',', "").parse().ok()
            } else {
                None
            }
        }
        _ => None,
    }
}

fn supports(id: RatingProviderId, q: &RatingQuery) -> bool {
    let episode = q.kind == RatingKind::Episode;
    match id {
        RatingProviderId::Omdb => {
            q.imdb().is_some() || (episode && q.has_episode_numbers() && q.series_imdb().is_some())
        }
        RatingProviderId::Mdblist => !episode && (q.imdb().is_some() || q.tmdb().is_some()),
        RatingProviderId::Trakt => {
            if episode {
                q.has_episode_numbers() && (q.series_imdb().is_some() || q.series_tmdb().is_some())
            } else {
                q.imdb().is_some() || q.tmdb().is_some()
            }
        }
    }
}

fn unsupported_text(id: RatingProviderId) -> &'static str {
    match id {
        RatingProviderId::Omdb => "缺少 IMDb ID，无法查询",
        RatingProviderId::Mdblist => "缺少作品 ID，或是单集（MDBList 只有电影和整剧评分）",
        RatingProviderId::Trakt => "缺少作品 ID 或剧集季集信息",
    }
}

pub fn parse_omdb(q: &RatingQuery, j: &Value) -> Result<RatingsData, String> {
    let by_series = q.imdb().is_none();
    if j["Response"].as_str() != Some("True") {
        let error = j["Error"].as_str().unwrap_or_default();
        if error == "Movie not found!" || error == "Episode not found!" {
            return Ok(RatingsData::default());
        }
        if error.to_lowercase().contains("limit") {
            return Err("limit".into());
        }
        return Err("OMDb 查询失败，请检查 Key、额度或服务响应".into());
    }
    let imdb = j["imdbID"].as_str().filter(|i| valid_imdb(i));
    let matches = j["Type"].as_str() == Some(q.kind.name())
        && imdb.is_some()
        && if by_series {
            j["seriesID"].as_str() == q.series_imdb()
                && value_text(&j["Season"]) == q.season.map(|s| s.to_string())
                && value_text(&j["Episode"]) == q.episode.map(|e| e.to_string())
        } else {
            imdb == q.imdb()
        };
    let Some(imdb) = imdb.filter(|_| matches) else {
        return Err("OMDb 返回的作品 ID 或类型不匹配".into());
    };
    let mut out = Vec::new();
    let v = votes(&j["imdbVotes"]);
    if let Some(score) = number(&j["imdbRating"], 10.0) {
        if v != Some(0) {
            out.push(rating(RatingSource::Imdb, score, 10.0, v, q.kind, imdb));
        }
    }
    match &j["Ratings"] {
        Value::Null => {}
        Value::Array(rows) => {
            for row in rows {
                let source = match row["Source"].as_str() {
                    Some("Rotten Tomatoes") => RatingSource::RottenTomatoes,
                    Some("Metacritic") => RatingSource::Metacritic,
                    _ => continue,
                };
                if out.iter().any(|r: &ExternalRating| r.source == source) {
                    continue;
                }
                let suffix = if source == RatingSource::RottenTomatoes {
                    "%"
                } else {
                    "/100"
                };
                let Some(text) = row["Value"].as_str().and_then(|t| t.strip_suffix(suffix)) else {
                    continue;
                };
                if let Some(score) = number(&Value::String(text.into()), 100.0) {
                    out.push(rating(source, score, 100.0, None, q.kind, imdb));
                }
            }
        }
        _ => return Err("OMDb 评分列表格式错误".into()),
    }
    if let Some(m) = number(&j["Metascore"], 100.0) {
        if !out.iter().any(|r| r.source == RatingSource::Metacritic) {
            out.push(rating(
                RatingSource::Metacritic,
                m,
                100.0,
                None,
                q.kind,
                imdb,
            ));
        }
    }
    Ok(RatingsData {
        ratings: out,
        certification: j["Rated"]
            .as_str()
            .filter(|r| !r.is_empty() && *r != "N/A")
            .map(str::to_owned),
    })
}

fn value_text(v: &Value) -> Option<String> {
    match v {
        Value::String(s) => Some(s.clone()),
        Value::Number(n) => Some(n.to_string()),
        _ => None,
    }
}

pub fn parse_mdblist(q: &RatingQuery, j: &Value) -> Result<RatingsData, String> {
    let kind = if q.kind == RatingKind::Movie {
        "movie"
    } else {
        "show"
    };
    if j["response"] == Value::Bool(false) {
        let error = value_text(&j["error"]).unwrap_or_default().to_lowercase();
        if error.contains("not found") {
            return Ok(RatingsData::default());
        }
        if error.contains("limit") {
            return Err("limit".into());
        }
        if error.contains("key") {
            return Err("MDBList API Key 无效".into());
        }
        return Err("MDBList 查询失败，请检查 Key、额度或服务响应".into());
    }
    let returned = j
        .get("type")
        .or_else(|| j.get("mediatype"))
        .and_then(Value::as_str);
    if returned.is_some_and(|t| t != kind) {
        return Err("MDBList 返回的作品类型不匹配".into());
    }
    let returned_imdb = j["ids"]["imdb"].as_str().or_else(|| j["imdbid"].as_str());
    let entity = if let Some(imdb) = q.imdb() {
        if returned_imdb.is_some_and(|r| r != imdb) {
            return Err("MDBList 返回的作品 ID 不匹配".into());
        }
        imdb.to_owned()
    } else {
        returned_imdb
            .map(str::to_owned)
            .unwrap_or_else(|| format!("tmdb:{}", q.tmdb().unwrap_or_default()))
    };
    let mut out: Vec<ExternalRating> = Vec::new();
    match &j["ratings"] {
        Value::Null => {}
        Value::Array(rows) => {
            for row in rows {
                let (source, scale) = match row["source"].as_str() {
                    Some("imdb") => (RatingSource::Imdb, 10.0),
                    Some("tomatoes") => (RatingSource::RottenTomatoes, 100.0),
                    Some("metacritic") => (RatingSource::Metacritic, 100.0),
                    Some("trakt") => (RatingSource::Trakt, 100.0),
                    _ => continue,
                };
                if out.iter().any(|r| r.source == source) {
                    continue;
                }
                let counted = matches!(source, RatingSource::Imdb | RatingSource::Trakt);
                let v = if counted { votes(&row["votes"]) } else { None };
                // MDBList sometimes says 0 for "no score"; unvoted scores aren't shown.
                let Some(value) = number(&row["value"], scale).filter(|v| *v != 0.0) else {
                    continue;
                };
                if v == Some(0) {
                    continue;
                }
                let (value, scale) = if source == RatingSource::Trakt {
                    (value / 10.0, 10.0)
                } else {
                    (value, scale)
                };
                out.push(rating(source, value, scale, v, q.kind, &entity));
            }
        }
        _ => return Err("MDBList 评分列表格式错误".into()),
    }
    Ok(RatingsData {
        ratings: out,
        certification: j["certification"]
            .as_str()
            .map(str::trim)
            .filter(|c| !c.is_empty())
            .map(str::to_owned),
    })
}

/// Exactly one Trakt id for the TMDB id, or None when Trakt has none.
pub fn parse_trakt_mapping(kind: &str, tmdb: i64, rows: &Value) -> Result<Option<String>, String> {
    let Some(rows) = rows.as_array() else {
        return Err("Trakt ID 映射格式错误".into());
    };
    let mut found = std::collections::BTreeSet::new();
    for row in rows {
        if row["type"].as_str() != Some(kind) {
            continue;
        }
        let ids = &row[kind]["ids"];
        if ids["tmdb"].as_i64() != Some(tmdb) {
            continue;
        }
        if let Some(t) = ids["trakt"].as_i64().filter(|t| *t > 0) {
            found.insert(t);
        }
    }
    if found.is_empty() && rows.is_empty() {
        return Ok(None);
    }
    if found.len() != 1 {
        return Err("Trakt 作品 ID 映射不匹配或有歧义".into());
    }
    Ok(found.first().map(|t| t.to_string()))
}

struct Provider {
    id: RatingProviderId,
    key: String,
    base: Url,
}

#[derive(uniffi::Object)]
pub struct RatingsResolver {
    providers: Vec<Provider>,
    proxy_base: String,
    namespace: String,
    store: Arc<Store>,
    http: reqwest::Client,
    gates: HashMap<RatingProviderId, Semaphore>,
    backoff: Mutex<HashMap<RatingProviderId, i64>>,
    trakt_ids: Mutex<HashMap<String, String>>,
}

fn sha_hex(s: &str) -> String {
    Sha256::digest(s.as_bytes())
        .iter()
        .map(|b| format!("{b:02x}"))
        .collect()
}

fn loopback(url: &Url) -> bool {
    matches!(url.host_str(), Some("127.0.0.1" | "localhost" | "[::1]"))
}

impl RatingsResolver {
    fn backed_off(&self, id: RatingProviderId) -> bool {
        let map = self.backoff.lock().unwrap_or_else(|e| e.into_inner());
        map.get(&id).is_some_and(|until| *until > now_ms())
    }

    fn back_off(&self, id: RatingProviderId, seconds: u64) {
        let until = now_ms() + (seconds.clamp(1, 1800) as i64) * 1000;
        self.backoff
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .insert(id, until);
    }

    /// GET JSON. Ok(None) for 404/204.
    async fn get(
        &self,
        p: &Provider,
        path: &str,
        query: &[(&str, String)],
    ) -> Result<Option<Value>, Failure> {
        let mut url = p.base.clone();
        let joined = format!("{}/{path}", url.path().trim_end_matches('/'));
        url.set_path(&joined);
        if !query.is_empty() {
            let mut qp = url.query_pairs_mut();
            for (k, v) in query {
                qp.append_pair(k, v);
            }
        }
        let target = Url::parse(&proxify(&url, &self.proxy_base))
            .map_err(|_| fail("评分请求失败，请检查网络或 API 地址"))?;
        if (target.scheme() != "https" && !loopback(&target))
            || !target.username().is_empty()
            || target.password().is_some()
        {
            return Err(fail(if self.proxy_base.trim().is_empty() {
                "API 地址需要使用 HTTPS，且不带账号密码、参数或片段"
            } else {
                "评分反向代理需要使用 HTTPS"
            }));
        }
        let mut req = self.http.get(target).header("Accept", "application/json");
        if p.id == RatingProviderId::Trakt {
            req = req
                .header("trakt-api-version", "2")
                .header("trakt-api-key", &p.key);
        }
        let what = format!("ratings {} GET /{path}", p.id.name());
        let response = req.send().await.map_err(|e| {
            log::emit(Level::Warn, &format!("{what}: {}", e.without_url()));
            fail("评分请求失败，请检查网络或 API 地址")
        })?;
        let status = response.status().as_u16();
        log::emit(
            if status == 200 {
                Level::Debug
            } else {
                Level::Warn
            },
            &format!("{what} -> {status}"),
        );
        match status {
            200 => {}
            204 | 404 => return Ok(None),
            429 => {
                let wait = response
                    .headers()
                    .get("retry-after")
                    .and_then(|v| v.to_str().ok())
                    .and_then(|v| v.trim().parse::<u64>().ok())
                    .unwrap_or(60);
                return Err(Failure {
                    message: "请求额度已达上限，请稍后重试".into(),
                    retry_after_s: Some(wait),
                });
            }
            401 | 403 => return Err(fail("访问被拒绝，请检查凭据或网络")),
            s => return Err(fail(&format!("评分服务 HTTP {s}"))),
        }
        if response
            .content_length()
            .is_some_and(|l| l as usize > MAX_BODY)
        {
            return Err(fail("评分响应过大"));
        }
        let mut body = Vec::new();
        let mut response = response;
        while let Some(chunk) = response
            .chunk()
            .await
            .map_err(|_| fail("评分请求失败，请检查网络或 API 地址"))?
        {
            if body.len() + chunk.len() > MAX_BODY {
                return Err(fail("评分响应过大"));
            }
            body.extend_from_slice(&chunk);
        }
        serde_json::from_slice(&body)
            .map(Some)
            .map_err(|_| fail("评分服务返回格式错误"))
    }

    fn object(v: Option<Value>) -> Result<Option<Value>, Failure> {
        match v {
            Some(v) if !v.is_object() => Err(fail("评分服务返回格式错误")),
            other => Ok(other),
        }
    }

    fn business(p: &Provider, r: Result<RatingsData, String>) -> Result<RatingsData, Failure> {
        r.map_err(|m| {
            if m == "limit" {
                Failure {
                    message: format!(
                        "{} 请求额度已达上限",
                        if p.id == RatingProviderId::Omdb {
                            "OMDb"
                        } else {
                            "MDBList"
                        }
                    ),
                    retry_after_s: Some(if p.id == RatingProviderId::Omdb {
                        300
                    } else {
                        600
                    }),
                }
            } else {
                fail(&m)
            }
        })
    }

    async fn trakt_id(
        &self,
        p: &Provider,
        tv: bool,
        imdb: Option<&str>,
        tmdb: Option<i64>,
    ) -> Result<Option<String>, Failure> {
        if let Some(i) = imdb {
            return Ok(Some(i.to_owned()));
        }
        let Some(tmdb) = tmdb else { return Ok(None) };
        let kind = if tv { "show" } else { "movie" };
        let key = format!("{kind}/{tmdb}");
        if let Some(hit) = self
            .trakt_ids
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .get(&key)
        {
            return Ok(Some(hit.clone()));
        }
        let Some(rows) = self
            .get(p, &format!("search/tmdb/{tmdb}"), &[("type", kind.into())])
            .await?
        else {
            return Ok(None);
        };
        let found = parse_trakt_mapping(kind, tmdb, &rows).map_err(|m| fail(&m))?;
        if let Some(id) = &found {
            let mut ids = self.trakt_ids.lock().unwrap_or_else(|e| e.into_inner());
            if ids.len() >= 256 {
                ids.clear();
            }
            ids.insert(key, id.clone());
        }
        Ok(found)
    }

    async fn fetch(&self, p: &Provider, q: &RatingQuery) -> Result<RatingsData, Failure> {
        match p.id {
            RatingProviderId::Omdb => {
                let by_series = q.imdb().is_none();
                let mut query = vec![
                    ("apikey", p.key.clone()),
                    (
                        "i",
                        if by_series { q.series_imdb() } else { q.imdb() }
                            .unwrap_or_default()
                            .to_owned(),
                    ),
                    ("r", "json".into()),
                ];
                if by_series {
                    query.push(("Season", q.season.unwrap_or_default().to_string()));
                    query.push(("Episode", q.episode.unwrap_or_default().to_string()));
                }
                match Self::object(self.get(p, "", &query).await?)? {
                    None => Ok(RatingsData::default()),
                    Some(j) => Self::business(p, parse_omdb(q, &j)),
                }
            }
            RatingProviderId::Mdblist => {
                let kind = if q.kind == RatingKind::Movie {
                    "movie"
                } else {
                    "show"
                };
                let path = match q.imdb() {
                    Some(i) => format!("imdb/{kind}/{i}"),
                    None => format!("tmdb/{kind}/{}", q.tmdb().unwrap_or_default()),
                };
                match Self::object(self.get(p, &path, &[("apikey", p.key.clone())]).await?)? {
                    None => Ok(RatingsData::default()),
                    Some(j) => Self::business(p, parse_mdblist(q, &j)),
                }
            }
            RatingProviderId::Trakt => {
                let episode = q.kind == RatingKind::Episode;
                let tv = q.kind != RatingKind::Movie;
                let entity = if episode {
                    self.trakt_id(p, true, q.series_imdb(), q.series_tmdb())
                        .await?
                } else {
                    self.trakt_id(p, tv, q.imdb(), q.tmdb()).await?
                };
                let Some(entity) = entity else {
                    return Ok(RatingsData::default());
                };
                let (season, ep) = (q.season.unwrap_or_default(), q.episode.unwrap_or_default());
                let path = if episode {
                    format!("shows/{entity}/seasons/{season}/episodes/{ep}/ratings")
                } else {
                    format!("{}/{entity}/ratings", if tv { "shows" } else { "movies" })
                };
                let Some(j) = Self::object(self.get(p, &path, &[]).await?)? else {
                    return Ok(RatingsData::default());
                };
                let (Some(score), Some(v)) = (number(&j["rating"], 10.0), votes(&j["votes"]))
                else {
                    return Err(fail("Trakt 评分或票数格式错误"));
                };
                if v == 0 {
                    return Ok(RatingsData::default());
                }
                let id = if episode {
                    format!("{entity}/{season}/{ep}")
                } else {
                    entity
                };
                Ok(RatingsData {
                    ratings: vec![rating(
                        RatingSource::Trakt,
                        score,
                        10.0,
                        Some(v),
                        q.kind,
                        &id,
                    )],
                    certification: None,
                })
            }
        }
    }

    fn cache_read(&self, key: &str) -> Option<(i64, RatingsData)> {
        let row: Option<(i64, String)> = self
            .store
            .conn()
            .query_row(
                "SELECT fetched_ms, data FROM ratings_cache WHERE key = ?1",
                [key],
                |r| Ok((r.get(0)?, r.get(1)?)),
            )
            .optional()
            .ok()
            .flatten();
        let (at, text) = row?;
        decode(&serde_json::from_str(&text).ok()?).map(|d| (at, d))
    }

    fn cache_write(&self, key: &str, at: i64, data: &RatingsData) {
        let db = self.store.conn();
        let done = db
            .execute(
                "INSERT OR REPLACE INTO ratings_cache (key, fetched_ms, data) VALUES (?1, ?2, ?3)",
                rusqlite::params![key, at, encode(data).to_string()],
            )
            .and_then(|_| {
                db.execute(
                    "DELETE FROM ratings_cache WHERE key NOT IN
                     (SELECT key FROM ratings_cache ORDER BY fetched_ms DESC LIMIT ?1)",
                    [CACHE_LIMIT],
                )
            });
        if let Err(e) = done {
            log::emit(Level::Warn, &format!("ratings cache write: {e}"));
        }
    }
}

fn source_name(s: RatingSource) -> &'static str {
    match s {
        RatingSource::Imdb => "imdb",
        RatingSource::RottenTomatoes => "rottenTomatoes",
        RatingSource::Metacritic => "metacritic",
        RatingSource::Trakt => "trakt",
    }
}

fn encode(d: &RatingsData) -> Value {
    json!({
        "ratings": d.ratings.iter().map(|r| json!({
            "source": source_name(r.source), "value": r.value, "scale": r.scale,
            "votes": r.votes, "kind": r.kind.name(), "entity": r.entity_id,
        })).collect::<Vec<_>>(),
        "certification": d.certification,
    })
}

/// A damaged entry reads as a miss.
fn decode(v: &Value) -> Option<RatingsData> {
    let mut ratings = Vec::new();
    for r in v["ratings"].as_array()? {
        let source = match r["source"].as_str()? {
            "imdb" => RatingSource::Imdb,
            "rottenTomatoes" => RatingSource::RottenTomatoes,
            "metacritic" => RatingSource::Metacritic,
            "trakt" => RatingSource::Trakt,
            _ => return None,
        };
        let kind = match r["kind"].as_str()? {
            "movie" => RatingKind::Movie,
            "series" => RatingKind::Series,
            "episode" => RatingKind::Episode,
            _ => return None,
        };
        let (value, scale) = (r["value"].as_f64()?, r["scale"].as_f64()?);
        let votes = r["votes"].as_i64();
        if !(scale > 0.0 && (0.0..=scale).contains(&value)) || votes.is_some_and(|v| v <= 0) {
            return None;
        }
        ratings.push(rating(
            source,
            value,
            scale,
            votes,
            kind,
            r["entity"].as_str()?,
        ));
    }
    Some(RatingsData {
        ratings,
        certification: v["certification"].as_str().map(str::to_owned),
    })
}

#[uniffi::export(async_runtime = "tokio")]
impl RatingsResolver {
    /// Enabled providers with a key; an address that isn't HTTPS is refused.
    #[uniffi::constructor]
    pub fn new(
        store: Arc<Store>,
        identity: ClientIdentity,
        config: RatingsConfig,
    ) -> Result<Arc<Self>, Error> {
        let mut providers = Vec::new();
        let mut keys = Vec::new();
        for p in &config.providers {
            let key = if p.api_key.trim().is_empty() {
                p.id.builtin_key().to_owned()
            } else {
                p.api_key.trim().to_owned()
            };
            keys.push(json!([p.id.name(), p.enabled, p.base_url, sha_hex(&key)]));
            if !p.enabled || key.is_empty() || providers.iter().any(|x: &Provider| x.id == p.id) {
                continue;
            }
            let raw = if p.base_url.trim().is_empty() {
                p.id.default_url()
            } else {
                p.base_url.trim()
            };
            let base = Url::parse(raw)
                .ok()
                .filter(|u| {
                    (u.scheme() == "https" || loopback(u))
                        && u.username().is_empty()
                        && u.password().is_none()
                        && u.query().is_none()
                        && u.fragment().is_none()
                })
                .ok_or_else(|| {
                    Error::InvalidAddress(format!(
                        "{}: API 地址需要使用 HTTPS，且不带账号密码、参数或片段",
                        p.id.name()
                    ))
                })?;
            providers.push(Provider {
                id: p.id,
                key,
                base,
            });
        }
        let namespace = sha_hex(
            &json!({"v": 1, "providers": keys, "proxy": config.proxy_base.trim()}).to_string(),
        );
        let http = crate::net::client_builder()
            .connect_timeout(Duration::from_secs(8))
            .timeout(Duration::from_secs(8))
            .user_agent(format!("{} (external ratings)", identity.user_agent))
            .redirect(reqwest::redirect::Policy::none())
            .build()
            .map_err(|e| Error::Transport(format!("HTTP client: {e}")))?;
        let gates = [
            RatingProviderId::Omdb,
            RatingProviderId::Trakt,
            RatingProviderId::Mdblist,
        ]
        .into_iter()
        .map(|id| (id, Semaphore::new(2)))
        .collect();
        Ok(Arc::new(Self {
            providers,
            proxy_base: config.proxy_base.trim().to_owned(),
            namespace,
            store,
            http,
            gates,
            backoff: Mutex::new(HashMap::new()),
            trakt_ids: Mutex::new(HashMap::new()),
        }))
    }

    /// Providers that will be asked, in settings order.
    pub fn active(&self) -> Vec<RatingProviderId> {
        self.providers.iter().map(|p| p.id).collect()
    }

    /// Never fails: a failure is `error` (with the old copy when there is one).
    pub async fn resolve(&self, id: RatingProviderId, query: RatingQuery) -> RatingsResult {
        let empty = |error: Option<String>, unsupported| RatingsResult {
            data: RatingsData::default(),
            fetched_ms: None,
            stale: false,
            error,
            unsupported,
        };
        let Some(p) = self.providers.iter().find(|p| p.id == id) else {
            return empty(None, false);
        };
        if !supports(id, &query) {
            return empty(Some(unsupported_text(id).into()), true);
        }
        let key = sha_hex(&format!(
            "{}/{}/{}",
            self.namespace,
            id.name(),
            query.identity()
        ));
        let cached = self.cache_read(&key);
        if let Some((at, data)) = &cached {
            let age = now_ms() - at;
            let ttl = if data.is_empty() {
                NEGATIVE_TTL_MS
            } else {
                POSITIVE_TTL_MS
            };
            if (0..ttl).contains(&age) {
                return RatingsResult {
                    data: data.clone(),
                    fetched_ms: Some(*at),
                    stale: false,
                    error: None,
                    unsupported: false,
                };
            }
        }
        let outcome = async {
            if self.backed_off(id) {
                return Err(fail("请求额度已达上限，请稍后重试"));
            }
            let _gate = self.gates[&id]
                .acquire()
                .await
                .map_err(|_| fail("评分查询失败，请检查网络或服务响应"))?;
            // Recheck: a request we waited behind may have hit the quota.
            if self.backed_off(id) {
                return Err(fail("请求额度已达上限，请稍后重试"));
            }
            tokio::time::timeout(Duration::from_secs(10), self.fetch(p, &query))
                .await
                .unwrap_or_else(|_| Err(fail("评分请求失败，请检查网络或 API 地址")))
        }
        .await;
        match outcome {
            Ok(data) => {
                let at = now_ms();
                self.cache_write(&key, at, &data);
                RatingsResult {
                    data,
                    fetched_ms: Some(at),
                    stale: false,
                    error: None,
                    unsupported: false,
                }
            }
            Err(f) => {
                if let Some(s) = f.retry_after_s {
                    self.back_off(id, s);
                }
                let stale = cached.is_some();
                let (fetched_ms, data) = match cached {
                    Some((at, d)) => (Some(at), d),
                    None => (None, RatingsData::default()),
                };
                RatingsResult {
                    data,
                    fetched_ms,
                    stale,
                    error: Some(f.message),
                    unsupported: false,
                }
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn movie(imdb: &str) -> RatingQuery {
        RatingQuery {
            kind: RatingKind::Movie,
            imdb_id: Some(imdb.into()),
            tmdb_id: None,
            series_imdb_id: None,
            series_tmdb_id: None,
            season: None,
            episode: None,
        }
    }

    #[test]
    fn omdb_reads_imdb_rt_and_metascore_and_checks_identity() {
        let j = json!({
            "Response": "True", "Type": "movie", "imdbID": "tt1", "imdbRating": "8.1",
            "imdbVotes": "1,234", "Metascore": "70", "Rated": "PG-13",
            "Ratings": [{"Source": "Rotten Tomatoes", "Value": "87%"},
                        {"Source": "Metacritic", "Value": "74/100"}],
        });
        let d = parse_omdb(&movie("tt1"), &j).unwrap();
        let shorts: Vec<_> = d.ratings.iter().map(|r| r.short.as_str()).collect();
        assert_eq!(shorts, vec!["8.1", "87%", "74"]);
        assert_eq!(d.ratings[0].votes, Some(1234));
        assert_eq!(d.certification.as_deref(), Some("PG-13"));
        assert!(parse_omdb(&movie("tt2"), &j).is_err());
        let missing = json!({"Response": "False", "Error": "Movie not found!"});
        assert!(parse_omdb(&movie("tt1"), &missing).unwrap().is_empty());
        let quota = json!({"Response": "False", "Error": "Request limit reached!"});
        assert_eq!(parse_omdb(&movie("tt1"), &quota).unwrap_err(), "limit");
    }

    #[test]
    fn mdblist_drops_zero_scores_and_rescales_trakt() {
        let j = json!({"type": "movie", "ids": {"imdb": "tt1"}, "ratings": [
            {"source": "imdb", "value": 7.5, "votes": 10},
            {"source": "tomatoes", "value": 0},
            {"source": "trakt", "value": 81, "votes": 5},
            {"source": "metacritic", "value": null},
        ]});
        let d = parse_mdblist(&movie("tt1"), &j).unwrap();
        assert_eq!(d.ratings.len(), 2);
        assert_eq!(d.ratings[1].value, 8.1);
        assert_eq!(d.ratings[1].formatted, "8.1/10");
        let wrong = json!({"type": "show"});
        assert!(parse_mdblist(&movie("tt1"), &wrong).is_err());
    }

    #[test]
    fn trakt_mapping_must_be_unique() {
        let one = json!([{"type": "movie", "movie": {"ids": {"tmdb": 5, "trakt": 9}}}]);
        assert_eq!(
            parse_trakt_mapping("movie", 5, &one).unwrap().as_deref(),
            Some("9")
        );
        assert_eq!(parse_trakt_mapping("movie", 5, &json!([])).unwrap(), None);
        let two = json!([{"type": "movie", "movie": {"ids": {"tmdb": 5, "trakt": 9}}},
                         {"type": "movie", "movie": {"ids": {"tmdb": 5, "trakt": 8}}}]);
        assert!(parse_trakt_mapping("movie", 5, &two).is_err());
    }

    #[test]
    fn keys_from_links_and_html_escapes() {
        assert_eq!(
            rating_normalize_key(
                RatingProviderId::Omdb,
                "http://www.omdbapi.com/?i=tt1&apikey=abc".into()
            )
            .unwrap(),
            "abc"
        );
        assert_eq!(
            rating_normalize_key(RatingProviderId::Trakt, " a&#98;&#x63; ".into()).unwrap(),
            "abc"
        );
        assert!(rating_normalize_key(RatingProviderId::Trakt, "a b".into()).is_err());
        assert_eq!(votes(&json!("12,345")), Some(12345));
        assert_eq!(votes(&json!("1234,5")), None);
    }

    #[test]
    fn cache_round_trip_and_damage() {
        let d = parse_omdb(
            &movie("tt1"),
            &json!({"Response": "True", "Type": "movie", "imdbID": "tt1", "imdbRating": "8", "imdbVotes": "3"}),
        )
        .unwrap();
        assert_eq!(decode(&encode(&d)), Some(d));
        assert_eq!(decode(&json!({"ratings": [{"source": "x"}]})), None);
    }
}
