//! TMDB: Chinese metadata for library items, home-page rows, title /
//! person / season pages, search and streaming-network shelves. Same
//! requests and rules as the stable app (lib/data/tmdb): zh-CN, bearer
//! token for v4 keys, lists cached 6 h and details 3 d in SQLite with the
//! stale copy used when the network fails, two retries for transient
//! failures, at most 8 requests at once, and kids-mode filtering.
use std::sync::{Arc, Mutex};
use std::time::Duration;

use rusqlite::OptionalExtension;
use serde_json::Value;
use tokio::sync::Semaphore;
use url::Url;

use crate::log::{self, Level};
use crate::models::{ItemKind, MediaItem};
use crate::net::{self, json_i32, json_i64, now_ms};
use crate::store::Store;
use crate::{ClientIdentity, Error};

const BUILTIN_TOKEN: Option<&str> = option_env!("VIORA_TMDB_TOKEN");
const DEFAULT_BASE: &str = "https://api.themoviedb.org/3";
const IMAGE_BASE: &str = "https://image.tmdb.org/t/p/";
const LIST_TTL_MS: i64 = 6 * 3_600_000;
const DETAIL_TTL_MS: i64 = 3 * 86_400_000;
const SEASON_TTL_MS: i64 = 12 * 3_600_000;
const CACHE_LIMIT: i64 = 2000;
/// Genres kids mode keeps: animation, family, kids.
const KIDS_GENRES: [i64; 3] = [16, 10751, 10762];

#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct TmdbConfig {
    /// v3 API key or v4 read token; blank = the built-in token, if any.
    pub api_key: String,
    /// Blank = api.themoviedb.org; or a self-hosted TMDB mirror.
    pub base_url: String,
    /// Reverse-proxy base (`{base}/{scheme}/{host}/{port}{path}`); blank = direct.
    pub proxy_base: String,
    /// Kids mode age limit; None = off.
    pub kids_max_age: Option<i32>,
    /// The user's time zone, for 「今日番剧」.
    pub utc_offset_minutes: i32,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, uniffi::Enum)]
pub enum TmdbRow {
    TrendingDay,
    TrendingWeek,
    NowPlaying,
    OnTheAir,
    AnimeToday,
    TopRatedTv,
}

/// One title in a list.
#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct TmdbCard {
    pub id: i64,
    pub is_tv: bool,
    pub title: String,
    pub original_title: Option<String>,
    pub overview: String,
    /// YYYY-MM-DD
    pub date: Option<String>,
    pub year: Option<i32>,
    pub rating: Option<f64>,
    pub poster_path: Option<String>,
    pub backdrop_path: Option<String>,
    /// Chinese names (from the detail reply, else mapped from genre ids).
    pub genres: Vec<String>,
    pub genre_ids: Vec<i64>,
}

#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct TmdbPerson {
    pub id: i64,
    pub name: String,
    pub profile_path: Option<String>,
    /// Character, else department in Chinese.
    pub role: Option<String>,
    pub biography: Option<String>,
}

#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct TmdbSeason {
    pub number: i32,
    pub name: String,
    pub episode_count: i32,
    pub air_date: Option<String>,
    pub poster_path: Option<String>,
}

#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct TmdbEpisode {
    pub season: i32,
    pub number: i32,
    pub name: String,
    pub overview: String,
    pub still_path: Option<String>,
    pub air_date: Option<String>,
    pub runtime_minutes: Option<i32>,
}

#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct TmdbDetail {
    pub card: TmdbCard,
    pub logo_path: Option<String>,
    pub runtime_minutes: Option<i32>,
    pub seasons: Option<i32>,
    pub season_list: Vec<TmdbSeason>,
    pub imdb_id: Option<String>,
    pub tagline: Option<String>,
    /// First 20.
    pub cast: Vec<TmdbPerson>,
    pub recommendations: Vec<TmdbCard>,
}

#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct TmdbPersonPage {
    pub person: Option<TmdbPerson>,
    /// Newest first, with a poster, no duplicates.
    pub credits: Vec<TmdbCard>,
}

#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct TmdbZhMeta {
    pub title: String,
    pub overview: String,
    pub genres: Vec<String>,
    pub tagline: Option<String>,
}

#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct TmdbNetwork {
    pub id: i64,
    pub name: String,
    pub logo_path: String,
}

#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct LocalizedMeta {
    pub title: String,
    pub overview: Option<String>,
    pub genres: Vec<String>,
}

#[uniffi::export]
pub fn tmdb_builtin_available() -> bool {
    BUILTIN_TOKEN.is_some_and(|t| !t.is_empty())
}

fn effective_key(config: &TmdbConfig) -> String {
    let own = config.api_key.trim();
    if own.is_empty() {
        BUILTIN_TOKEN.unwrap_or_default().to_owned()
    } else {
        own.to_owned()
    }
}

/// Whether TMDB can be used at all (own key or built-in token).
#[uniffi::export]
pub fn tmdb_enabled(config: TmdbConfig) -> bool {
    !effective_key(&config).is_empty()
}

/// `{base}/{scheme}/{host}/{port}{path}{?query}`, the stable app's proxy form.
pub fn proxify(url: &Url, proxy_base: &str) -> String {
    let base = proxy_base.trim().trim_end_matches('/');
    let original = url.as_str();
    if base.is_empty() || original.starts_with(&format!("{base}/")) {
        return original.to_owned();
    }
    let port = url.port_or_known_default().unwrap_or(443);
    let query = url.query().map(|q| format!("?{q}")).unwrap_or_default();
    format!(
        "{base}/{}/{}/{port}{}{query}",
        url.scheme(),
        url.host_str().unwrap_or_default(),
        url.path()
    )
}

/// Image address; `size` is w185 / w342 / w500 / w780 / w1280 / original.
#[uniffi::export]
pub fn tmdb_image_url(config: TmdbConfig, path: String, size: String) -> String {
    let size = if size.is_empty() { "w500" } else { &size };
    let raw = format!("{IMAGE_BASE}{size}{path}");
    match Url::parse(&raw) {
        Ok(url) => proxify(&url, &config.proxy_base),
        Err(_) => raw,
    }
}

/// The fixed 「播出平台」 shelf.
#[uniffi::export]
pub fn tmdb_networks() -> Vec<TmdbNetwork> {
    [
        (213, "Netflix", "/wwemzKWzjKYJFfCeiB57q3r4Bcm.png"),
        (2739, "Disney+", "/1edZOYAfoyZyZ3rklNSiUpXX30Q.png"),
        (49, "HBO", "/tuomPhY2UtuPTqqFnKMVHvSb724.png"),
        (2552, "Apple TV+", "/bngHRFi794mnMq34gfVcm9nDxN1.png"),
        (1024, "Prime Video", "/w7HfLNm9CWwRmAMU58udl2L7We7.png"),
        (1330, "爱奇艺", "/fNxBFqWr7eWEgNeBDvvCxsSItXx.png"),
        (2007, "腾讯视频", "/6Lfll43wYG2eyereOBjpYFRSGs4.png"),
        (1419, "优酷", "/w2TeR3fvPZ9a617tNIF1oOfyPtk.png"),
        (1605, "哔哩哔哩", "/cdRh1NZIUaqDUhwjgqWbp6zhWHK.png"),
        (1631, "芒果TV", "/iE3rtBcUfWGiJosaZv2TroBxEZz.png"),
        (453, "Hulu", "/pqUTCleNUiTLAVlelGxUgWn1ELh.png"),
    ]
    .into_iter()
    .map(|(id, name, logo)| TmdbNetwork {
        id,
        name: name.into(),
        logo_path: logo.into(),
    })
    .collect()
}

pub fn genre_name(id: i64) -> Option<&'static str> {
    Some(match id {
        28 => "动作",
        12 => "冒险",
        16 => "动画",
        35 => "喜剧",
        80 => "犯罪",
        99 => "纪录",
        18 => "剧情",
        10751 => "家庭",
        14 => "奇幻",
        36 => "历史",
        27 => "恐怖",
        10402 => "音乐",
        9648 => "悬疑",
        10749 => "爱情",
        878 => "科幻",
        10770 => "电视电影",
        53 => "惊悚",
        10752 => "战争",
        37 => "西部",
        10759 => "动作冒险",
        10762 => "儿童",
        10763 => "新闻",
        10764 => "真人秀",
        10765 => "科幻奇幻",
        10766 => "肥皂剧",
        10767 => "脱口秀",
        10768 => "战争政治",
        _ => return None,
    })
}

/// CJK ideographs (㐀-鿿, 豈-﫿), like the stable app's `hasCjk`.
pub fn has_cjk(s: &str) -> bool {
    s.chars()
        .any(|c| ('\u{3400}'..='\u{9fff}').contains(&c) || ('\u{f900}'..='\u{faff}').contains(&c))
}

/// Whether this item should be looked up for Chinese metadata.
#[uniffi::export]
pub fn tmdb_wants_zh(item: MediaItem) -> bool {
    let id = item.tmdb_id.as_deref().unwrap_or_default();
    if id.is_empty() || !matches!(item.kind, ItemKind::Movie | ItemKind::Series) {
        return false;
    }
    let overview_ok = item
        .overview
        .as_deref()
        .is_none_or(|o| o.is_empty() || has_cjk(o));
    !(has_cjk(&item.name) && overview_ok)
}

/// The library's own text where it is already Chinese, TMDB's otherwise.
#[uniffi::export]
pub fn tmdb_localize(item: MediaItem, zh: Option<TmdbZhMeta>) -> LocalizedMeta {
    let pick = |original: &str, candidate: Option<&str>| match candidate {
        Some(c) if !has_cjk(original) && !c.is_empty() && has_cjk(c) => c.to_owned(),
        _ => original.to_owned(),
    };
    let overview = match item.overview.as_deref() {
        None | Some("") => match &zh {
            Some(z) if !z.overview.is_empty() => Some(z.overview.clone()),
            _ => item.overview.clone(),
        },
        Some(o) => Some(pick(o, zh.as_ref().map(|z| z.overview.as_str()))),
    };
    let genres = match &zh {
        Some(z) if !z.genres.is_empty() && !item.genres.iter().any(|g| has_cjk(g)) => {
            z.genres.clone()
        }
        _ => item.genres.clone(),
    };
    LocalizedMeta {
        title: pick(&item.name, zh.as_ref().map(|z| z.title.as_str())),
        overview,
        genres,
    }
}

fn opt_str(v: &Value) -> Option<String> {
    v.as_str().map(str::to_owned)
}

fn date_year(date: Option<&str>) -> Option<i32> {
    let d = date?;
    if d.len() < 4 {
        return None;
    }
    d[..4].parse().ok()
}

fn department(d: Option<&str>) -> Option<String> {
    Some(
        match d? {
            "Acting" => "演员",
            "Directing" => "导演",
            "Writing" => "编剧",
            "Production" => "制片",
            other => other,
        }
        .to_owned(),
    )
}

pub fn parse_person(j: &Value) -> Option<TmdbPerson> {
    let name = j["name"].as_str().filter(|n| !n.is_empty())?;
    let character = j["character"]
        .as_str()
        .or_else(|| j["roles"][0]["character"].as_str())
        .filter(|c| !c.is_empty());
    Some(TmdbPerson {
        id: json_i64(&j["id"])?,
        name: name.to_owned(),
        profile_path: opt_str(&j["profile_path"]),
        role: character
            .map(str::to_owned)
            .or_else(|| department(j["known_for_department"].as_str())),
        biography: opt_str(&j["biography"]),
    })
}

/// None for people and other media types, or a title without a name.
pub fn parse_card(j: &Value, is_tv: Option<bool>) -> Option<TmdbCard> {
    let media = j["media_type"].as_str();
    if media.is_some_and(|m| m != "movie" && m != "tv") {
        return None;
    }
    let tv = is_tv.unwrap_or(media == Some("tv"));
    let (name_key, original_key, date_key) = if tv {
        ("name", "original_name", "first_air_date")
    } else {
        ("title", "original_title", "release_date")
    };
    let title = j[name_key]
        .as_str()
        .or_else(|| j["title"].as_str())
        .or_else(|| j["name"].as_str())
        .unwrap_or_default();
    if title.is_empty() {
        return None;
    }
    let date = j[date_key]
        .as_str()
        .filter(|d| d.len() >= 10)
        .map(|d| d[..10].to_owned());
    let genre_ids: Vec<i64> = j["genre_ids"]
        .as_array()
        .map(|a| a.iter().filter_map(Value::as_i64).collect())
        .unwrap_or_default();
    let named: Vec<String> = j["genres"]
        .as_array()
        .map(|a| a.iter().filter_map(|g| opt_str(&g["name"])).collect())
        .unwrap_or_default();
    let genres = if named.is_empty() {
        genre_ids
            .iter()
            .filter_map(|&g| genre_name(g))
            .map(str::to_owned)
            .collect()
    } else {
        named
    };
    Some(TmdbCard {
        id: json_i64(&j["id"])?,
        is_tv: tv,
        title: title.to_owned(),
        original_title: opt_str(&j[original_key]),
        overview: j["overview"].as_str().unwrap_or_default().to_owned(),
        year: date_year(date.as_deref()),
        date,
        rating: j["vote_average"].as_f64().filter(|v| *v != 0.0),
        poster_path: opt_str(&j["poster_path"]),
        backdrop_path: opt_str(&j["backdrop_path"]),
        genres,
        genre_ids,
    })
}

/// Logo: Chinese first, then English, then language-less.
fn pick_logo(logos: &[Value]) -> Option<String> {
    for lang in [Some("zh"), Some("en"), None] {
        for l in logos {
            if l["iso_639_1"].as_str() == lang {
                if let Some(p) = l["file_path"].as_str() {
                    return Some(p.to_owned());
                }
            }
        }
    }
    None
}

fn parse_season(j: &Value) -> Option<TmdbSeason> {
    let n = json_i32(&j["season_number"])?;
    let name = j["name"].as_str().map(str::trim).unwrap_or_default();
    Some(TmdbSeason {
        number: n,
        name: if !name.is_empty() {
            name.to_owned()
        } else if n == 0 {
            "特别篇".into()
        } else {
            format!("第 {n} 季")
        },
        episode_count: json_i32(&j["episode_count"]).unwrap_or(0),
        air_date: opt_str(&j["air_date"]).filter(|d| !d.is_empty()),
        poster_path: opt_str(&j["poster_path"]),
    })
}

fn parse_episode(j: &Value) -> TmdbEpisode {
    let n = json_i32(&j["episode_number"]).unwrap_or(0);
    let name = j["name"].as_str().map(str::trim).unwrap_or_default();
    TmdbEpisode {
        season: json_i32(&j["season_number"]).unwrap_or(0),
        number: n,
        name: if name.is_empty() {
            format!("第 {n} 集")
        } else {
            name.to_owned()
        },
        overview: j["overview"].as_str().unwrap_or_default().to_owned(),
        still_path: opt_str(&j["still_path"]),
        air_date: opt_str(&j["air_date"]).filter(|d| !d.is_empty()),
        runtime_minutes: json_i32(&j["runtime"]),
    }
}

pub fn parse_detail(j: &Value, is_tv: bool) -> Option<TmdbDetail> {
    let card = parse_card(j, Some(is_tv))?;
    let credits = if j["aggregate_credits"].is_object() {
        &j["aggregate_credits"]
    } else {
        &j["credits"]
    };
    let runtime = json_i32(&j["runtime"]).or_else(|| json_i32(&j["episode_run_time"][0]));
    let tagline = j["tagline"]
        .as_str()
        .map(str::trim)
        .filter(|t| !t.is_empty());
    Some(TmdbDetail {
        card,
        logo_path: j["images"]["logos"].as_array().and_then(|l| pick_logo(l)),
        runtime_minutes: runtime,
        seasons: json_i32(&j["number_of_seasons"]),
        season_list: j["seasons"]
            .as_array()
            .map(|a| a.iter().filter_map(parse_season).collect())
            .unwrap_or_default(),
        imdb_id: opt_str(&j["imdb_id"]).or_else(|| opt_str(&j["external_ids"]["imdb_id"])),
        tagline: tagline.map(str::to_owned),
        cast: credits["cast"]
            .as_array()
            .map(|a| a.iter().take(20).filter_map(parse_person).collect())
            .unwrap_or_default(),
        recommendations: j["recommendations"]["results"]
            .as_array()
            .map(|a| {
                a.iter()
                    .filter_map(|r| parse_card(r, Some(r["media_type"].as_str() == Some("tv"))))
                    .collect()
            })
            .unwrap_or_default(),
    })
}

fn kids_ok(r: &Value) -> bool {
    if r["adult"].as_bool() == Some(true) {
        return false;
    }
    let ids: Vec<i64> = match r["genre_ids"].as_array() {
        Some(a) => a.iter().filter_map(Value::as_i64).collect(),
        None => r["genres"]
            .as_array()
            .map(|a| a.iter().filter_map(|g| g["id"].as_i64()).collect())
            .unwrap_or_default(),
    };
    ids.iter().any(|g| KIDS_GENRES.contains(g))
}

fn cards(j: &Value, is_tv: Option<bool>) -> Vec<TmdbCard> {
    j["results"]
        .as_array()
        .map(|a| a.iter().filter_map(|r| parse_card(r, is_tv)).collect())
        .unwrap_or_default()
}

fn ymd(ms: i64) -> String {
    crate::time::format_iso_ms(ms)[..10].to_owned()
}

static PERMITS: Semaphore = Semaphore::const_new(8);
static LIMIT: Mutex<usize> = Mutex::new(8);

/// Requests allowed at once across every client (TV 4, desktop 8).
#[uniffi::export]
pub fn tmdb_set_parallelism(max: u32) {
    let max = max.clamp(1, 32) as usize;
    let mut limit = LIMIT.lock().unwrap_or_else(|e| e.into_inner());
    if max > *limit {
        PERMITS.add_permits(max - *limit);
    } else {
        // Permits in use now can't be taken back; the limit counts only what was removed.
        let gone = PERMITS.forget_permits(*limit - max);
        *limit -= gone;
        return;
    }
    *limit = max;
}

#[derive(uniffi::Object)]
pub struct TmdbClient {
    config: TmdbConfig,
    key: String,
    base: String,
    store: Arc<Store>,
    http: reqwest::Client,
}

impl TmdbClient {
    fn bearer(&self) -> bool {
        self.key.len() > 40
    }

    fn kids(&self) -> Option<i32> {
        self.config.kids_max_age
    }

    fn cache_get(&self, key: &str) -> Option<(i64, Value)> {
        let row: Option<(i64, String)> = self
            .store
            .conn()
            .query_row(
                "SELECT fetched_ms, body FROM tmdb_cache WHERE key = ?1",
                [key],
                |r| Ok((r.get(0)?, r.get(1)?)),
            )
            .optional()
            .ok()
            .flatten();
        let (at, text) = row?;
        serde_json::from_str(&text).ok().map(|v| (at, v))
    }

    fn cache_put(&self, key: &str, body: &Value) -> Result<(), Error> {
        let json = body.to_string();
        let db = self.store.conn();
        db.execute(
            "INSERT OR REPLACE INTO tmdb_cache (key, fetched_ms, body) VALUES (?1, ?2, ?3)",
            rusqlite::params![key, now_ms(), json],
        )
        .and_then(|_| {
            db.execute(
                "DELETE FROM tmdb_cache WHERE key NOT IN
                     (SELECT key FROM tmdb_cache ORDER BY fetched_ms DESC LIMIT ?1)",
                [CACHE_LIMIT],
            )
        })
        .map(|_| ())
        .map_err(|e| Error::Storage(e.to_string()))
    }

    async fn fetch(&self, path: &str, query: &[(&str, String)]) -> Result<Value, Error> {
        let mut url = Url::parse(&format!("{}{path}", self.base))
            .map_err(|e| Error::InvalidAddress(format!("TMDB address: {e}")))?;
        {
            let mut q = url.query_pairs_mut();
            q.append_pair("language", "zh-CN");
            for (k, v) in query {
                q.append_pair(k, v);
            }
            if !self.bearer() {
                q.append_pair("api_key", &self.key);
            }
        }
        let target = proxify(&url, &self.config.proxy_base);
        let what = format!("tmdb GET {path}");
        let mut attempt = 0;
        loop {
            let permit = PERMITS
                .acquire()
                .await
                .map_err(|_| Error::Cancelled("tmdb".into()))?;
            let mut req = self.http.get(&target).header("Accept", "application/json");
            if self.bearer() {
                req = req.bearer_auth(&self.key);
            }
            let result = match net::send("tmdb", req).await {
                Ok(r) => net::json(&what, r).await,
                Err(e) => Err(e),
            };
            drop(permit);
            match result {
                Err(
                    e @ (Error::Transport(_)
                    | Error::Timeout(_)
                    | Error::ServerError(_)
                    | Error::RateLimited(_)),
                ) if attempt < 2 => {
                    log::emit(Level::Debug, &format!("{e}; retrying"));
                    tokio::time::sleep(Duration::from_secs(if attempt == 0 { 1 } else { 3 })).await;
                    attempt += 1;
                }
                other => return other,
            }
        }
    }

    /// Cached GET: fresh hit, else network, else the stale copy.
    async fn get(&self, path: &str, query: &[(&str, String)], ttl_ms: i64) -> Result<Value, Error> {
        let mut key = format!("{path}?language=zh-CN");
        for (k, v) in query {
            key.push_str(&format!("&{k}={v}"));
        }
        let hit = self.cache_get(&key);
        if let Some((at, v)) = &hit {
            if now_ms() - at < ttl_ms {
                return Ok(v.clone());
            }
        }
        match self.fetch(path, query).await {
            Ok(v) => {
                if let Err(e) = self.cache_put(&key, &v) {
                    log::emit(Level::Warn, &format!("tmdb cache write: {e}"));
                }
                Ok(v)
            }
            Err(e) => match hit {
                Some((_, v)) => {
                    log::emit(Level::Info, &format!("{e}; using cached copy"));
                    Ok(v)
                }
                None => Err(e),
            },
        }
    }

    async fn discover(&self, tv: bool, query: Vec<(&str, String)>) -> Result<Vec<TmdbCard>, Error> {
        let path = if tv {
            "/discover/tv"
        } else {
            "/discover/movie"
        };
        Ok(cards(&self.get(path, &query, LIST_TTL_MS).await?, Some(tv)))
    }

    async fn kids_row(&self, row: TmdbRow, max_age: i32) -> Result<Vec<TmdbCard>, Error> {
        let cert = if max_age <= 7 {
            "G"
        } else if max_age <= 12 {
            "PG"
        } else {
            "PG-13"
        };
        let tv_genres = if max_age <= 7 {
            "10762"
        } else {
            "10762|16|10751"
        };
        let movies = |extra: &[(&'static str, &'static str)]| {
            let mut q = vec![
                ("certification_country", "US".to_owned()),
                ("certification.lte", cert.to_owned()),
                ("with_genres", "16|10751".to_owned()),
                ("include_adult", "false".to_owned()),
            ];
            q.extend(extra.iter().map(|(k, v)| (*k, (*v).to_owned())));
            q
        };
        let tv = |extra: &[(&'static str, &'static str)]| {
            let mut q = vec![
                ("with_genres", tv_genres.to_owned()),
                ("include_adult", "false".to_owned()),
            ];
            for (k, v) in extra {
                // The anime row overrides the genre filter.
                q.retain(|(qk, _)| qk != k);
                q.push((*k, (*v).to_owned()));
            }
            q
        };
        match row {
            TmdbRow::TrendingDay => {
                self.discover(false, movies(&[("sort_by", "popularity.desc")]))
                    .await
            }
            TmdbRow::TrendingWeek => {
                self.discover(true, tv(&[("sort_by", "popularity.desc")]))
                    .await
            }
            TmdbRow::NowPlaying => {
                self.discover(
                    false,
                    movies(&[
                        ("sort_by", "primary_release_date.desc"),
                        ("vote_count.gte", "50"),
                    ]),
                )
                .await
            }
            TmdbRow::OnTheAir => {
                self.discover(
                    true,
                    tv(&[("sort_by", "first_air_date.desc"), ("vote_count.gte", "20")]),
                )
                .await
            }
            // Both animation and kids: 16 alone would let teen anime through.
            TmdbRow::AnimeToday => {
                self.discover(
                    true,
                    tv(&[("with_genres", "16,10762"), ("sort_by", "popularity.desc")]),
                )
                .await
            }
            TmdbRow::TopRatedTv => {
                self.discover(
                    true,
                    tv(&[("sort_by", "vote_average.desc"), ("vote_count.gte", "200")]),
                )
                .await
            }
        }
    }

    async fn anime_airing(&self, from: i64, to: i64) -> Result<Vec<TmdbCard>, Error> {
        self.discover(
            true,
            vec![
                ("with_genres", "16".into()),
                ("with_original_language", "ja".into()),
                ("air_date.gte", ymd(from)),
                ("air_date.lte", ymd(to)),
                ("sort_by", "popularity.desc".into()),
            ],
        )
        .await
    }
}

#[uniffi::export(async_runtime = "tokio")]
impl TmdbClient {
    /// Fails when there is neither an own key nor a built-in token.
    #[uniffi::constructor]
    pub fn new(
        store: Arc<Store>,
        identity: ClientIdentity,
        config: TmdbConfig,
    ) -> Result<Arc<Self>, Error> {
        let key = effective_key(&config);
        if key.is_empty() {
            return Err(Error::InvalidArgument("no TMDB key".into()));
        }
        let base = config.base_url.trim().trim_end_matches('/');
        let base = if base.is_empty() { DEFAULT_BASE } else { base };
        net::base_url(base)?;
        Ok(Arc::new(Self {
            base: base.to_owned(),
            key,
            store,
            http: net::http_client(&identity, Duration::from_secs(15))?,
            config,
        }))
    }

    /// Checks the key and address without the cache (for the settings page).
    pub async fn test(&self) -> Result<(), Error> {
        self.fetch("/configuration", &[]).await.map(|_| ())
    }

    /// Chinese title / overview / genres for a library movie or series;
    /// None for other kinds or when TMDB fails (the library text stays).
    pub async fn zh_meta(&self, kind: ItemKind, tmdb_id: String) -> Option<TmdbZhMeta> {
        let kind = match kind {
            ItemKind::Movie => "movie",
            ItemKind::Series => "tv",
            _ => return None,
        };
        if tmdb_id.is_empty() || !tmdb_id.chars().all(|c| c.is_ascii_digit()) {
            return None;
        }
        let j = match self
            .get(&format!("/{kind}/{tmdb_id}"), &[], DETAIL_TTL_MS)
            .await
        {
            Ok(j) => j,
            Err(e) => {
                log::emit(Level::Info, &format!("tmdb zh meta: {e}"));
                return None;
            }
        };
        Some(TmdbZhMeta {
            title: j["title"]
                .as_str()
                .or_else(|| j["name"].as_str())
                .unwrap_or_default()
                .to_owned(),
            overview: j["overview"].as_str().unwrap_or_default().to_owned(),
            genres: j["genres"]
                .as_array()
                .map(|a| a.iter().filter_map(|g| opt_str(&g["name"])).collect())
                .unwrap_or_default(),
            tagline: opt_str(&j["tagline"]),
        })
    }

    pub async fn row(&self, row: TmdbRow) -> Result<Vec<TmdbCard>, Error> {
        if let Some(age) = self.kids() {
            return self.kids_row(row, age).await;
        }
        let list = |path: &'static str, query: Vec<(&'static str, String)>, tv: Option<bool>| async move {
            Ok::<_, Error>(cards(&self.get(path, &query, LIST_TTL_MS).await?, tv))
        };
        match row {
            TmdbRow::TrendingDay => list("/trending/all/day", vec![], None).await,
            TmdbRow::TrendingWeek => list("/trending/all/week", vec![], None).await,
            TmdbRow::NowPlaying => {
                list(
                    "/movie/now_playing",
                    vec![("region", "CN".into())],
                    Some(false),
                )
                .await
            }
            TmdbRow::OnTheAir => list("/tv/on_the_air", vec![], Some(true)).await,
            TmdbRow::TopRatedTv => list("/tv/top_rated", vec![], Some(true)).await,
            TmdbRow::AnimeToday => {
                let now = now_ms() + i64::from(self.config.utc_offset_minutes) * 60_000;
                let today = self.anime_airing(now, now).await?;
                // Nothing listed yet today: the last three days instead of an empty row.
                if today.is_empty() {
                    self.anime_airing(now - 2 * 86_400_000, now).await
                } else {
                    Ok(today)
                }
            }
        }
    }

    /// Empty in kids mode (a person page lists all their work).
    pub async fn popular_people(&self) -> Result<Vec<TmdbPerson>, Error> {
        if self.kids().is_some() {
            return Ok(vec![]);
        }
        let j = self.get("/person/popular", &[], LIST_TTL_MS).await?;
        Ok(j["results"]
            .as_array()
            .map(|a| a.iter().filter_map(parse_person).collect())
            .unwrap_or_default())
    }

    /// Detail page: credits, logo, recommendations and IMDb id in one request.
    pub async fn title(&self, is_tv: bool, id: i64) -> Result<TmdbDetail, Error> {
        let kind = if is_tv { "tv" } else { "movie" };
        let credits = if is_tv {
            "aggregate_credits"
        } else {
            "credits"
        };
        let mut j = self
            .get(
                &format!("/{kind}/{id}"),
                &[
                    (
                        "append_to_response",
                        format!("{credits},recommendations,images,external_ids"),
                    ),
                    ("include_image_language", "zh,en,null".into()),
                ],
                DETAIL_TTL_MS,
            )
            .await?;
        if self.kids().is_some() {
            if let Some(results) = j["recommendations"]["results"].as_array_mut() {
                results.retain(kids_ok);
            }
        }
        parse_detail(&j, is_tv)
            .ok_or_else(|| Error::InvalidResponse(format!("tmdb GET /{kind}/{id}: no title")))
    }

    /// Calendar dates already seen for this show. No network requests or
    /// guessed release days. Read one cached season at a time outside the lock.
    pub fn known_episodes(&self, tv_id: i64) -> Result<Vec<TmdbEpisode>, Error> {
        if tv_id <= 0 {
            return Ok(Vec::new());
        }
        let prefix = format!("/tv/{tv_id}/season/");
        let storage = |e: rusqlite::Error| Error::Storage(e.to_string());
        let keys = {
            let db = self.store.conn();
            let mut stmt = db
                .prepare("SELECT key FROM tmdb_cache WHERE key GLOB ?1")
                .map_err(storage)?;
            let rows = stmt
                .query_map([format!("{prefix}[0-9]*[?]language=zh-CN")], |row| {
                    row.get::<_, String>(0)
                })
                .map_err(storage)?;
            rows.collect::<Result<Vec<_>, _>>().map_err(storage)?
        };
        let mut known = Vec::new();
        for key in keys {
            let Some(season) = key
                .strip_prefix(&prefix)
                .and_then(|s| s.strip_suffix("?language=zh-CN"))
                .and_then(|s| s.parse::<i32>().ok())
            else {
                continue;
            };
            let Some((_, body)) = self.cache_get(&key) else {
                continue;
            };
            for entry in body["episodes"].as_array().into_iter().flatten() {
                if json_i32(&entry["season_number"]) != Some(season) {
                    continue;
                }
                let mut episode = parse_episode(entry);
                if episode.number > 0 {
                    episode.overview = String::new();
                    episode.still_path = None;
                    known.push(episode);
                }
            }
        }
        known.sort_by_key(|e| (e.season, e.number));
        Ok(known)
    }

    /// An explicit calendar refresh must see same-day postponements even
    /// inside the normal season TTL. Failed replies keep the prior schedule.
    pub async fn refresh_calendar_season(&self, tv_id: i64, season: i32) -> Result<(), Error> {
        if tv_id <= 0 || season <= 0 {
            return Err(Error::InvalidArgument(
                "expected a TV ID and season number".into(),
            ));
        }
        let path = format!("/tv/{tv_id}/season/{season}");
        let body = self.fetch(&path, &[]).await?;
        if !body["episodes"].as_array().is_some_and(|rows| {
            rows.iter().all(|e| {
                json_i32(&e["season_number"]) == Some(season)
                    && json_i32(&e["episode_number"]).is_some_and(|n| n > 0)
            })
        }) {
            return Err(Error::InvalidResponse(format!(
                "tmdb GET {path}: invalid episode list"
            )));
        }
        self.cache_put(&format!("{path}?language=zh-CN"), &body)
    }

    /// Every episode of a season, by number.
    pub async fn season(&self, tv_id: i64, season: i32) -> Result<Vec<TmdbEpisode>, Error> {
        let j = self
            .get(&format!("/tv/{tv_id}/season/{season}"), &[], SEASON_TTL_MS)
            .await?;
        let mut out: Vec<TmdbEpisode> = j["episodes"]
            .as_array()
            .map(|a| a.iter().map(parse_episode).collect())
            .unwrap_or_default();
        out.sort_by_key(|e| e.number);
        Ok(out)
    }

    pub async fn person(&self, id: i64) -> Result<TmdbPersonPage, Error> {
        let j = self
            .get(
                &format!("/person/{id}"),
                &[("append_to_response", "combined_credits".into())],
                DETAIL_TTL_MS,
            )
            .await?;
        let kids = self.kids().is_some();
        let mut credits: Vec<TmdbCard> = j["combined_credits"]["cast"]
            .as_array()
            .map(|a| {
                a.iter()
                    .filter(|c| !kids || kids_ok(c))
                    .filter_map(|c| parse_card(c, None))
                    .filter(|c| c.poster_path.is_some())
                    .collect()
            })
            .unwrap_or_default();
        credits.sort_by(|a, b| b.date.cmp(&a.date));
        let mut seen = std::collections::HashSet::new();
        credits.retain(|c| seen.insert((c.is_tv, c.id)));
        Ok(TmdbPersonPage {
            person: parse_person(&j),
            credits,
        })
    }

    /// Movies and series by any title TMDB knows (original, translations,
    /// aliases), so an English or Japanese name finds the library entry.
    pub async fn search(&self, query: String) -> Result<Vec<TmdbCard>, Error> {
        let query = query.trim().to_owned();
        if query.is_empty() {
            return Ok(vec![]);
        }
        let j = self
            .get(
                "/search/multi",
                &[("query", query), ("include_adult", "false".into())],
                LIST_TTL_MS,
            )
            .await?;
        Ok(cards(&j, None))
    }

    /// Series on a streaming network, first two pages at once.
    pub async fn network(&self, network_id: i64) -> Result<Vec<TmdbCard>, Error> {
        let page = |n: i32| {
            let mut q = vec![
                ("with_networks", network_id.to_string()),
                ("sort_by", "popularity.desc".into()),
                ("page", n.to_string()),
            ];
            if let Some(age) = self.kids() {
                let g = if age <= 7 { "10762" } else { "10762|16|10751" };
                q.push(("with_genres", g.into()));
                q.push(("include_adult", "false".into()));
            }
            self.discover(true, q)
        };
        let (a, b) = tokio::join!(page(1), page(2));
        let mut out = a?;
        // The second page is a bonus.
        out.extend(b.unwrap_or_default());
        Ok(out)
    }
}

/// Forgets every cached TMDB reply.
#[uniffi::export]
pub fn tmdb_cache_clear(store: Arc<Store>) -> Result<(), Error> {
    store
        .conn()
        .execute("DELETE FROM tmdb_cache", [])
        .map(|_| ())
        .map_err(|e| Error::Storage(e.to_string()))
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn proxy_form_matches_the_stable_app() {
        let u = Url::parse("https://image.tmdb.org/t/p/w500/a.jpg").unwrap();
        assert_eq!(
            proxify(&u, "https://p.example/x/"),
            "https://p.example/x/https/image.tmdb.org/443/t/p/w500/a.jpg"
        );
        assert_eq!(proxify(&u, ""), u.as_str());
        let q = Url::parse("http://h:8080/3/movie?language=zh-CN").unwrap();
        assert_eq!(
            proxify(&q, "https://p"),
            "https://p/http/h/8080/3/movie?language=zh-CN"
        );
    }

    #[test]
    fn cards_skip_people_and_map_genres() {
        let j = json!({"results": [
            {"media_type": "person", "name": "A", "id": 1},
            {"media_type": "tv", "id": 2, "name": "剧", "first_air_date": "2024-03-01",
             "genre_ids": [16, 999], "vote_average": 0},
            {"media_type": "movie", "id": 3, "title": "", "release_date": ""},
        ]});
        let out = cards(&j, None);
        assert_eq!(out.len(), 1);
        assert!(out[0].is_tv);
        assert_eq!(out[0].year, Some(2024));
        assert_eq!(out[0].genres, vec!["动画".to_owned()]);
        assert_eq!(out[0].rating, None);
    }

    #[test]
    fn detail_logo_runtime_cast_and_seasons() {
        let j = json!({
            "id": 7, "name": "S", "episode_run_time": [24], "number_of_seasons": 2,
            "tagline": "  ", "external_ids": {"imdb_id": "tt7"},
            "images": {"logos": [{"iso_639_1": null, "file_path": "/n.png"},
                                 {"iso_639_1": "en", "file_path": "/en.png"}]},
            "aggregate_credits": {"cast": [{"id": 1, "name": "P", "roles": [{"character": "角"}]},
                                           {"id": 2, "name": "Q", "known_for_department": "Directing"}]},
            "seasons": [{"season_number": 0, "name": ""}, {"season_number": 1, "name": " ", "episode_count": 12}],
            "recommendations": {"results": [{"media_type": "movie", "id": 9, "title": "M"}]},
        });
        let d = parse_detail(&j, true).unwrap();
        assert_eq!(d.logo_path.as_deref(), Some("/en.png"));
        assert_eq!(d.runtime_minutes, Some(24));
        assert_eq!(d.tagline, None);
        assert_eq!(d.imdb_id.as_deref(), Some("tt7"));
        assert_eq!(d.cast[0].role.as_deref(), Some("角"));
        assert_eq!(d.cast[1].role.as_deref(), Some("导演"));
        assert_eq!(d.season_list[0].name, "特别篇");
        assert_eq!(d.season_list[1].name, "第 1 季");
        assert!(!d.recommendations[0].is_tv);
    }

    #[test]
    fn kids_filter_needs_a_kids_genre_and_no_adult_flag() {
        assert!(kids_ok(&json!({"genre_ids": [16]})));
        assert!(kids_ok(&json!({"genres": [{"id": 10751}]})));
        assert!(!kids_ok(&json!({"genre_ids": [16], "adult": true})));
        assert!(!kids_ok(&json!({"genre_ids": [28]})));
    }

    fn item(name: &str, overview: Option<&str>, genres: &[&str]) -> MediaItem {
        MediaItem {
            id: "i".into(),
            name: name.into(),
            original_title: None,
            kind: ItemKind::Movie,
            year: None,
            genres: genres.iter().map(|g| (*g).to_owned()).collect(),
            overview: overview.map(str::to_owned),
            tmdb_id: Some("1".into()),
            imdb_id: None,
            tvdb_id: None,
            added_ms: None,
            runtime_ms: None,
            community_rating: None,
            official_rating: None,
            primary_image_tag: None,
            backdrop_image_tag: None,
            user_data: None,
            series_id: None,
            series_name: None,
            season_id: None,
            season_number: None,
            episode_number: None,
            child_count: None,
            premiere_ms: None,
            logo_image_tag: None,
        }
    }

    #[test]
    fn localize_keeps_chinese_library_text() {
        assert!(!tmdb_wants_zh(item("中文", None, &[])));
        assert!(tmdb_wants_zh(item("中文", Some("English"), &[])));
        assert!(tmdb_wants_zh(item("Name", None, &[])));
        let zh = TmdbZhMeta {
            title: "名字".into(),
            overview: "简介".into(),
            genres: vec!["剧情".into()],
            tagline: None,
        };
        let out = tmdb_localize(item("Name", Some("Plot"), &["Drama"]), Some(zh.clone()));
        assert_eq!(
            (out.title.as_str(), out.overview.as_deref()),
            ("名字", Some("简介"))
        );
        assert_eq!(out.genres, vec!["剧情".to_owned()]);
        let kept = tmdb_localize(item("原名", Some("原简介"), &["动作"]), Some(zh));
        assert_eq!(
            (kept.title.as_str(), kept.genres[0].as_str()),
            ("原名", "动作")
        );
    }
}
