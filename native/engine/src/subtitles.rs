//! Online subtitles from OpenSubtitles (built-in app key, optional user
//! login for more downloads) and 射手网（伪） (the user's token), same
//! requests and rules as the stable app (lib/data/subtitles): search by
//! TMDB / IMDb id where possible, pick the right file from a season pack,
//! simplified Chinese before traditional, text subtitles only, everything
//! saved as UTF-8. Errors are Chinese texts for the player; tokens and
//! passwords never reach the log.
use std::collections::HashMap;
use std::sync::Mutex;
use std::time::Duration;

use serde_json::{json, Value};

use crate::log::{self, Level};
use crate::net::now_ms;
use crate::Error;

const OPENSUBTITLES_KEY: Option<&str> = option_env!("VIORA_OPENSUBTITLES_KEY");
const OPENSUBTITLES_BASE: &str = "https://api.opensubtitles.com/api/v1";
const ASSRT_BASE: &str = "https://api.assrt.net/v1";
const OPENSUBTITLES: &str = "OpenSubtitles";
const ASSRT: &str = "射手网（伪）";
const TEXT_FORMATS: [&str; 4] = ["srt", "ass", "ssa", "vtt"];
/// Official tokens live 24 h; renew an hour early.
const TOKEN_LIFETIME_MS: i64 = 23 * 3_600_000;
const MAX_FILE: usize = 16 * 1024 * 1024;

#[derive(Clone, Copy, Debug, PartialEq, Eq, uniffi::Enum)]
pub enum SubtitleLanguage {
    Chinese,
    English,
}

impl SubtitleLanguage {
    /// Three-letter code the media servers' subtitle search wants.
    pub fn code(self) -> &'static str {
        match self {
            Self::Chinese => "chi",
            Self::English => "eng",
        }
    }
}

/// Pass only track labels, not playback URLs or the full media graph.
#[derive(uniffi::Record)]
pub struct SubtitleHint {
    pub language: Option<String>,
    pub title: Option<String>,
    pub external: bool,
}

impl SubtitleHint {
    fn scores(&self) -> viora_core::subtitles::SubtitleScores {
        viora_core::subtitles::classify(
            self.language.as_deref().unwrap_or_default(),
            self.title.as_deref().unwrap_or_default(),
        )
    }
}

#[derive(uniffi::Enum)]
pub enum SubtitleTarget {
    Simplified,
    Traditional,
    English,
}

/// Index in the supplied snapshot, or keep the player's own choice.
#[uniffi::export]
pub fn preferred_subtitle_track(tracks: Vec<SubtitleHint>, target: SubtitleTarget) -> Option<u32> {
    tracks
        .iter()
        .enumerate()
        .filter_map(|(i, track)| {
            let scores = track.scores();
            let score = match target {
                SubtitleTarget::Simplified => scores.simplified,
                SubtitleTarget::Traditional => scores.traditional,
                SubtitleTarget::English => scores.english,
            };
            (score > 0).then_some((score, !track.external, std::cmp::Reverse(i)))
        })
        .max()
        .map(|(_, _, i)| i.0 as u32)
}

#[derive(uniffi::Record)]
pub struct SubtitleSourceHints {
    pub tracks: Vec<SubtitleHint>,
}

/// One call per panel, with one flag per source in the same order.
#[uniffi::export]
pub fn preferred_subtitle_sources(sources: Vec<SubtitleSourceHints>, bilingual: bool) -> Vec<bool> {
    sources
        .iter()
        .map(|source| {
            source.tracks.iter().any(|track| {
                let scores = track.scores();
                if bilingual {
                    scores.bilingual
                } else {
                    scores.simplified > 0 || scores.traditional > 0
                }
            })
        })
        .collect()
}

/// What to find subtitles for: for an episode, the series' ids plus numbers.
#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct SubtitleQuery {
    /// Film or series name (Chinese).
    pub title: String,
    /// Usually English; 射手网 matches it better.
    pub original_title: Option<String>,
    pub year: Option<i32>,
    pub tmdb_id: Option<i64>,
    pub imdb_id: Option<String>,
    pub season: Option<i32>,
    pub episode: Option<i32>,
}

impl SubtitleQuery {
    fn is_episode(&self) -> bool {
        self.season.is_some() && self.episode.is_some()
    }

    /// `Name S01E02`.
    fn keyword(&self, name: &str) -> String {
        match (self.season, self.episode) {
            (Some(s), Some(e)) => format!("{name} S{s:02}E{e:02}"),
            _ => name.to_owned(),
        }
    }
}

#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct OnlineSubtitle {
    /// "OpenSubtitles" or "射手网（伪）".
    pub provider: String,
    pub id: String,
    pub name: String,
    /// For display: 简体 / 简 英 / en.
    pub language: Option<String>,
    pub format: Option<String>,
    pub downloads: Option<i64>,
    /// What was searched for: picks the file inside a pack.
    pub search_language: Option<SubtitleLanguage>,
    pub season: Option<i32>,
    pub episode: Option<i32>,
}

#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct SubtitleFile {
    pub file_name: String,
    /// UTF-8 when the source was UTF-8 / UTF-16 with a BOM; other
    /// encodings (GBK...) as they came.
    pub bytes: Vec<u8>,
}

#[derive(Clone, PartialEq, uniffi::Record)]
pub struct SubtitleSourcesConfig {
    /// Optional OpenSubtitles account: more downloads a day.
    pub os_username: String,
    pub os_password: String,
    /// 射手网（伪） API token; blank = off.
    pub assrt_token: String,
}

impl std::fmt::Debug for SubtitleSourcesConfig {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("SubtitleSourcesConfig")
            .field("os_username", &self.os_username)
            .finish_non_exhaustive()
    }
}

/// Sources that will be searched, in order.
#[uniffi::export]
pub fn subtitle_sources(config: SubtitleSourcesConfig) -> Vec<String> {
    let mut out = Vec::new();
    if !config.assrt_token.trim().is_empty() {
        out.push(ASSRT.to_owned());
    }
    if opensubtitles_key().is_some() {
        out.push(OPENSUBTITLES.to_owned());
    }
    out
}

fn opensubtitles_key() -> Option<&'static str> {
    OPENSUBTITLES_KEY.filter(|k| !k.is_empty())
}

fn ext(name: &str) -> String {
    name.rsplit_once('.')
        .map(|(_, e)| e.to_lowercase())
        .unwrap_or_default()
}

fn failure(message: impl Into<String>) -> Error {
    Error::ServerError(message.into())
}

fn word_char(c: char) -> bool {
    c.is_alphanumeric() || c == '_'
}

/// `needle` in `hay` with a word boundary on the sides marked true.
fn find_word(hay: &str, needle: &str, left: bool, right: bool) -> bool {
    hay.match_indices(needle).any(|(i, m)| {
        let before = hay[..i].chars().next_back();
        let after = hay[i + m.len()..].chars().next();
        (!left || before.is_none_or(|c| !word_char(c)))
            && (!right || after.is_none_or(|c| !word_char(c)))
    })
}

fn digits_at(s: &[char], i: usize, max: usize) -> (usize, Option<i32>) {
    let mut n = 0;
    while i + n < s.len() && n < max && s[i + n].is_ascii_digit() {
        n += 1;
    }
    let value = (n > 0)
        .then(|| s[i..i + n].iter().collect::<String>().parse().ok())
        .flatten();
    (n, value)
}

/// Season and episode in a file name: S01E02 / 1x02 / EP02 / 第02集.
pub fn episode_of(file_name: &str) -> Option<(Option<i32>, i32)> {
    let s: Vec<char> = file_name.to_lowercase().chars().collect();
    let boundary = |i: usize| i == 0 || !word_char(s[i - 1]);
    let end_boundary = |i: usize| i >= s.len() || !word_char(s[i]);
    // s01e02, s1.e2
    for i in 0..s.len() {
        if s[i] != 's' {
            continue;
        }
        let (n, season) = digits_at(&s, i + 1, 2);
        if n == 0 || s.get(i + 1 + n).is_some_and(char::is_ascii_digit) {
            continue;
        }
        let mut j = i + 1 + n;
        if s.get(j).is_some_and(|c| matches!(c, ' ' | '.' | '_' | '-')) {
            j += 1;
        }
        if s.get(j) != Some(&'e') {
            continue;
        }
        let (m, ep) = digits_at(&s, j + 1, 3);
        if m > 0 {
            return Some((season, ep?));
        }
    }
    // 1x02
    for i in 0..s.len() {
        if s[i] != 'x' || i == 0 {
            continue;
        }
        let mut k = i;
        while k > 0 && s[k - 1].is_ascii_digit() && i - k < 3 {
            k -= 1;
        }
        let left = i - k;
        if !(1..=2).contains(&left) || !boundary(k) {
            continue;
        }
        let (m, ep) = digits_at(&s, i + 1, 4);
        if (2..=3).contains(&m) && end_boundary(i + 1 + m) {
            let season: i32 = s[k..i].iter().collect::<String>().parse().ok()?;
            return Some((Some(season), ep?));
        }
    }
    // ep02 / e02 / 第02集
    for i in 0..s.len() {
        let start = if s[i] == '第' {
            i + 1
        } else if s[i] == 'e' && boundary(i) {
            if s.get(i + 1) == Some(&'p') {
                i + 2
            } else {
                i + 1
            }
        } else {
            continue;
        };
        let (m, ep) = digits_at(&s, start, 3);
        if m == 0 || s.get(start + m).is_some_and(char::is_ascii_digit) {
            continue;
        }
        let after = start + m;
        if end_boundary(after) || matches!(s.get(after), Some('集' | '话')) {
            return Some((None, ep?));
        }
    }
    None
}

fn file_score(name: &str, language: Option<SubtitleLanguage>) -> i32 {
    let n = name.to_lowercase();
    // A pack can mix en-GB, zh-Hant and zh-Hans. Keep filename-only
    // aliases separate from region tags and from incidental words in a title.
    let scores = viora_core::subtitles::classify("", &n);
    let cht = scores.traditional > 0 || find_word(&n, "tc", false, true);
    let chs = scores.simplified >= 3
        || (!cht && find_word(&n, "zh", true, true))
        || find_word(&n, "sc", false, true)
        || n.split('.').any(|tag| tag == "gb");
    let eng =
        scores.english > 0 || find_word(&n, "en", true, true) || find_word(&n, "eng", true, true);
    let mut s = 0;
    if language == Some(SubtitleLanguage::English) {
        if eng {
            s += 4;
        }
        if chs || cht {
            s -= if eng { 1 } else { 4 };
        }
    } else {
        if chs {
            s += 4;
        }
        if cht {
            s += 2;
        }
    }
    if matches!(ext(&n).as_str(), "ass" | "ssa") {
        s += 1;
    }
    s
}

/// One file from a pack: text subtitles only; in a season pack only the
/// wanted episode (no filter when names carry no episode); Chinese prefers
/// simplified, English avoids Chinese-only files. Returns its index.
pub fn pick_file(
    names: &[String],
    language: Option<SubtitleLanguage>,
    season: Option<i32>,
    episode: Option<i32>,
) -> Option<usize> {
    let mut text: Vec<usize> = (0..names.len())
        .filter(|&i| TEXT_FORMATS.contains(&ext(&names[i]).as_str()))
        .collect();
    if text.is_empty() {
        return None;
    }
    if let Some(ep) = episode {
        let same: Vec<usize> = text
            .iter()
            .copied()
            .filter(|&i| {
                episode_of(&names[i]).is_some_and(|(s, e)| {
                    e == ep && (s.is_none() || season.is_none() || s == season)
                })
            })
            .collect();
        if !same.is_empty() {
            text = same;
        } else if text.iter().any(|&i| episode_of(&names[i]).is_some()) {
            return None;
        }
    }
    // Score each candidate once, retaining the first equally good file.
    text.into_iter()
        .map(|i| (file_score(&names[i], language), std::cmp::Reverse(i)))
        .max()
        .map(|(_, i)| i.0)
}

/// UTF-8 BOM dropped, UTF-16 (with BOM) converted; anything else unchanged.
pub fn normalize_subtitle_bytes(mut bytes: Vec<u8>) -> Vec<u8> {
    if bytes.starts_with(&[0xEF, 0xBB, 0xBF]) {
        bytes.drain(..3);
        return bytes;
    }
    let le = bytes.starts_with(&[0xFF, 0xFE]);
    if le || bytes.starts_with(&[0xFE, 0xFF]) {
        let (pairs, _) = bytes[2..].as_chunks::<2>();
        let read = if le {
            u16::from_le_bytes
        } else {
            u16::from_be_bytes
        };
        let units = pairs.iter().copied().map(read);
        let mut text = String::with_capacity(bytes.len());
        text.extend(char::decode_utf16(units).map(|c| c.unwrap_or(char::REPLACEMENT_CHARACTER)));
        return text.into_bytes();
    }
    bytes
}

/// Saves into `dir` (created if needed) and returns the path. The name
/// keeps its subtitle extension (players go by it), loses characters
/// Windows refuses, and is cut to 180 UTF-8 bytes from the front.
#[uniffi::export]
pub fn subtitle_save(dir: String, file: SubtitleFile) -> Result<String, Error> {
    let dir = std::path::PathBuf::from(dir);
    std::fs::create_dir_all(&dir).map_err(|e| Error::Storage(format!("subtitle dir: {e}")))?;
    let mut name: String = file
        .file_name
        .chars()
        .map(|c| {
            if "\\/:*?\"<>|".contains(c) || c.is_control() {
                '_'
            } else {
                c
            }
        })
        .collect();
    if !TEXT_FORMATS.contains(&ext(&name).as_str()) {
        name.push_str(".srt");
    }
    while name.len() > 180 {
        name.remove(0);
    }
    let path = dir.join(format!("{}_{name}", now_ms()));
    std::fs::write(&path, normalize_subtitle_bytes(file.bytes))
        .map_err(|e| Error::Storage(format!("subtitle file: {e}")))?;
    Ok(path.to_string_lossy().into_owned())
}

/// Login token, VIP API base, expiry (ms), by hashed account.
type TokenCache = HashMap<String, (String, Option<String>, i64)>;
static OS_TOKENS: Mutex<Option<TokenCache>> = Mutex::new(None);

#[derive(uniffi::Object)]
pub struct SubtitleSearch {
    config: SubtitleSourcesConfig,
    http: reqwest::Client,
    user_agent: String,
    os_base: Mutex<String>,
    assrt_base: String,
}

fn http_message(status: Option<u16>, e: &str) -> String {
    match status {
        Some(s) => format!("HTTP {s}"),
        None => e.to_owned(),
    }
}

impl SubtitleSearch {
    fn os_base(&self) -> String {
        self.os_base
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .clone()
    }

    fn logged_in(&self) -> bool {
        !self.config.os_username.trim().is_empty() && !self.config.os_password.is_empty()
    }

    fn os_request(&self, method: reqwest::Method, url: &str) -> reqwest::RequestBuilder {
        self.http
            .request(method, url)
            .header("Api-Key", opensubtitles_key().unwrap_or_default())
            .header("User-Agent", &self.user_agent)
            .header("Accept", "application/json")
    }

    /// Ok(body) for 2xx, Err((status, text)) otherwise.
    async fn exchange(
        &self,
        what: &str,
        req: reqwest::RequestBuilder,
    ) -> Result<Value, (Option<u16>, String)> {
        let response = req.send().await.map_err(|e| {
            let e = e.without_url();
            log::emit(Level::Warn, &format!("{what}: {e}"));
            (e.status().map(|s| s.as_u16()), e.to_string())
        })?;
        let status = response.status().as_u16();
        log::emit(
            if (200..300).contains(&status) {
                Level::Debug
            } else {
                Level::Warn
            },
            &format!("{what} -> {status}"),
        );
        let body = response
            .bytes()
            .await
            .map_err(|e| (Some(status), e.without_url().to_string()))?;
        let j = serde_json::from_slice(&body).unwrap_or(Value::Null);
        if (200..300).contains(&status) {
            Ok(j)
        } else {
            Err((Some(status), j.to_string()))
        }
    }

    async fn os_login(&self) -> Result<Option<String>, Error> {
        if !self.logged_in() {
            return Ok(None);
        }
        // The cache key must not keep the password: hash it.
        let key = {
            use sha2::{Digest, Sha256};
            let d = Sha256::digest(
                format!(
                    "{}\u{0}{}",
                    self.config.os_username.trim(),
                    self.config.os_password
                )
                .as_bytes(),
            );
            d.iter().map(|b| format!("{b:02x}")).collect::<String>()
        };
        {
            let mut tokens = OS_TOKENS.lock().unwrap_or_else(|e| e.into_inner());
            let map = tokens.get_or_insert_with(HashMap::new);
            match map.get(&key) {
                Some((_, _, until)) if *until <= now_ms() => {
                    map.remove(&key);
                }
                Some((token, base, _)) => {
                    if let Some(b) = base {
                        *self.os_base.lock().unwrap_or_else(|e| e.into_inner()) = b.clone();
                    }
                    return Ok(Some(token.clone()));
                }
                None => {}
            }
        }
        let url = format!("{}/login", self.os_base());
        let req = self
            .os_request(reqwest::Method::POST, &url)
            .json(&json!({"username": self.config.os_username.trim(), "password": self.config.os_password}));
        let j = self
            .exchange("opensubtitles POST /login", req)
            .await
            .map_err(|(status, e)| {
                if status == Some(401) {
                    Error::AuthRejected(
                        "OpenSubtitles 账号或密码不对（设置 → 接口与网络 → 在线字幕）".into(),
                    )
                } else {
                    failure(format!(
                        "OpenSubtitles 登录失败：{}",
                        http_message(status, &e)
                    ))
                }
            })?;
        let token = j["token"]
            .as_str()
            .filter(|t| !t.is_empty())
            .ok_or_else(|| failure("OpenSubtitles 登录失败"))?
            .to_owned();
        // VIP accounts get their own API host.
        let base = j["base_url"]
            .as_str()
            .filter(|h| !h.is_empty() && !h.contains('/'))
            .map(|h| format!("https://{h}/api/v1"));
        if let Some(b) = &base {
            *self.os_base.lock().unwrap_or_else(|e| e.into_inner()) = b.clone();
        }
        OS_TOKENS
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .get_or_insert_with(HashMap::new)
            .insert(key, (token.clone(), base, now_ms() + TOKEN_LIFETIME_MS));
        Ok(Some(token))
    }

    fn os_params(q: &SubtitleQuery, l: SubtitleLanguage) -> Vec<(&'static str, String)> {
        let imdb = q
            .imdb_id
            .as_deref()
            .map(|i| i.trim_start_matches("tt").to_owned())
            .filter(|i| !i.is_empty());
        let mut p = vec![(
            "languages",
            match l {
                SubtitleLanguage::Chinese => "zh-cn,zh-tw".to_owned(),
                SubtitleLanguage::English => "en".to_owned(),
            },
        )];
        let name = q
            .original_title
            .clone()
            .filter(|t| !t.trim().is_empty())
            .unwrap_or_else(|| q.title.clone())
            .to_lowercase();
        if q.is_episode() {
            p.push(("season_number", q.season.unwrap_or_default().to_string()));
            p.push(("episode_number", q.episode.unwrap_or_default().to_string()));
            if let Some(t) = q.tmdb_id {
                p.push(("parent_tmdb_id", t.to_string()));
            } else if let Some(i) = imdb {
                p.push(("parent_imdb_id", i));
            } else {
                p.push(("query", name));
            }
        } else if let Some(t) = q.tmdb_id {
            p.push(("tmdb_id", t.to_string()));
        } else if let Some(i) = imdb {
            p.push(("imdb_id", i));
        } else {
            p.push(("query", name));
            if let Some(y) = q.year {
                p.push(("year", y.to_string()));
            }
        }
        // Sorted, as OpenSubtitles asks (better cache hits).
        p.sort_by(|a, b| a.0.cmp(b.0));
        p
    }

    async fn os_search(
        &self,
        q: &SubtitleQuery,
        l: SubtitleLanguage,
    ) -> Result<Vec<OnlineSubtitle>, Error> {
        if opensubtitles_key().is_none() {
            return Ok(vec![]);
        }
        let url = format!("{}/subtitles", self.os_base());
        let req = self
            .os_request(reqwest::Method::GET, &url)
            .query(&Self::os_params(q, l));
        let j = self
            .exchange("opensubtitles GET /subtitles", req)
            .await
            .map_err(|(s, e)| {
                failure(format!("OpenSubtitles 搜索失败：{}", http_message(s, &e)))
            })?;
        let mut out: Vec<OnlineSubtitle> = j["data"]
            .as_array()
            .map(|a| {
                a.iter()
                    .filter_map(|d| {
                        let a = &d["attributes"];
                        let file = &a["files"][0];
                        let id = crate::net::json_str(&file["file_id"])?;
                        let file_name = file["file_name"].as_str().unwrap_or_default();
                        let release = a["release"].as_str().unwrap_or_default();
                        let e = ext(file_name);
                        Some(OnlineSubtitle {
                            provider: OPENSUBTITLES.into(),
                            id,
                            name: if release.is_empty() {
                                file_name
                            } else {
                                release
                            }
                            .to_owned(),
                            language: crate::net::json_str(&a["language"]),
                            format: Some(if e.is_empty() { "srt".into() } else { e }),
                            downloads: a["download_count"].as_i64(),
                            search_language: Some(l),
                            season: q.season,
                            episode: q.episode,
                        })
                    })
                    .collect()
            })
            .unwrap_or_default();
        out.sort_by_key(|s| std::cmp::Reverse(s.downloads.unwrap_or(0)));
        Ok(out)
    }

    async fn os_download(&self, sub: &OnlineSubtitle) -> Result<SubtitleFile, Error> {
        let file_id: Value = sub
            .id
            .parse::<i64>()
            .map(Value::from)
            .unwrap_or(Value::from(sub.id.clone()));
        let mut retried = false;
        let info = loop {
            let token = self.os_login().await?;
            let url = format!("{}/download", self.os_base());
            let mut req = self
                .os_request(reqwest::Method::POST, &url)
                .json(&json!({ "file_id": file_id }));
            if let Some(t) = &token {
                req = req.bearer_auth(t);
            }
            match self.exchange("opensubtitles POST /download", req).await {
                Ok(j) => break j,
                // The token was revoked: log in again once.
                Err((Some(401), _)) if self.logged_in() && !retried => {
                    retried = true;
                    if let Some(map) = OS_TOKENS.lock().unwrap_or_else(|e| e.into_inner()).as_mut()
                    {
                        map.clear();
                    }
                }
                Err((Some(406 | 429), _)) => {
                    return Err(Error::RateLimited(if self.logged_in() {
                        "OpenSubtitles 今天的下载次数已用完，明天再试".into()
                    } else {
                        "OpenSubtitles 今天的匿名下载次数已用完：可以在设置 → 接口与网络 → 在线字幕里登录自己的账号".into()
                    }));
                }
                Err((s, e)) => {
                    return Err(failure(format!(
                        "OpenSubtitles 下载失败：{}",
                        http_message(s, &e)
                    )))
                }
            }
        };
        let link = info["link"]
            .as_str()
            .filter(|l| !l.is_empty())
            .ok_or_else(|| {
                failure(
                    info["message"]
                        .as_str()
                        .unwrap_or("OpenSubtitles 没有返回下载地址")
                        .to_owned(),
                )
            })?;
        let file_name = info["file_name"]
            .as_str()
            .map(str::to_owned)
            .unwrap_or_else(|| format!("{}.srt", sub.id));
        let bytes = self.fetch_file(OPENSUBTITLES, link).await?;
        Ok(SubtitleFile { file_name, bytes })
    }

    async fn fetch_file(&self, provider: &str, link: &str) -> Result<Vec<u8>, Error> {
        let url =
            url::Url::parse(link).map_err(|_| failure(format!("{provider} 下载失败：地址不对")))?;
        if url.scheme() != "https" && !matches!(url.host_str(), Some("127.0.0.1" | "localhost")) {
            return Err(failure(format!("{provider} 下载失败：地址不是 HTTPS")));
        }
        let response = self
            .http
            .get(url)
            .header("User-Agent", &self.user_agent)
            .send()
            .await
            .map_err(|e| failure(format!("{provider} 下载失败：{}", e.without_url())))?;
        let status = response.status().as_u16();
        log::emit(
            Level::Debug,
            &format!("{provider} subtitle file -> {status}"),
        );
        if !(200..300).contains(&status) {
            return Err(failure(format!("{provider} 下载失败：HTTP {status}")));
        }
        let bytes = response
            .bytes()
            .await
            .map_err(|e| failure(format!("{provider} 下载失败：{}", e.without_url())))?;
        if bytes.len() > MAX_FILE {
            return Err(failure(format!("{provider} 下载失败：文件过大")));
        }
        Ok(normalize_subtitle_bytes(bytes.to_vec()))
    }

    async fn assrt_get(&self, path: &str, query: &[(&str, String)]) -> Result<Value, Error> {
        let url = format!("{}{path}", self.assrt_base);
        let mut q = vec![("token", self.config.assrt_token.trim().to_owned())];
        q.extend(query.iter().map(|(k, v)| (*k, v.clone())));
        let req = self
            .http
            .get(&url)
            .header("User-Agent", &self.user_agent)
            .query(&q);
        // Errors (4xx/5xx) carry a status too; explain by it.
        let j = match self.exchange(&format!("assrt GET {path}"), req).await {
            Ok(j) => j,
            Err((s, body)) => match serde_json::from_str::<Value>(&body) {
                Ok(j) if j.is_object() => j,
                _ => {
                    return Err(failure(format!(
                        "射手网（伪）请求失败：{}",
                        http_message(s, "连接失败")
                    )))
                }
            },
        };
        if !j.is_object() {
            return Err(failure("射手网（伪）返回格式不对"));
        }
        let status = j["status"].as_i64().unwrap_or(0);
        if status != 0 {
            let text = match status {
                1 | 20001 => "射手网（伪）的 token 不对（设置 → 接口与网络 → 在线字幕）".to_owned(),
                101 => "射手网（伪）：搜索关键词太短".to_owned(),
                20900 => "射手网（伪）：这条字幕已经不存在".to_owned(),
                30900 => "射手网（伪）请求太频繁（每分钟 20 次），请稍后再试".to_owned(),
                _ => format!(
                    "射手网（伪）：{}",
                    j["errmsg"]
                        .as_str()
                        .map(str::to_owned)
                        .unwrap_or_else(|| format!("错误 {status}"))
                ),
            };
            return Err(match status {
                1 | 20001 => Error::AuthRejected(text),
                30900 => Error::RateLimited(text),
                20900 => Error::ItemUnavailable(text),
                _ => failure(text),
            });
        }
        Ok(j)
    }

    fn assrt_matches(lang: &Value, l: SubtitleLanguage) -> bool {
        let list = &lang["langlist"];
        if !list.is_object() {
            return true;
        }
        let has = |k: &str| list[k].as_bool() == Some(true);
        match l {
            SubtitleLanguage::Chinese => has("langchs") || has("langcht") || has("langdou"),
            SubtitleLanguage::English => has("langeng") || has("langdou"),
        }
    }

    async fn assrt_search(
        &self,
        q: &SubtitleQuery,
        l: SubtitleLanguage,
    ) -> Result<Vec<OnlineSubtitle>, Error> {
        if self.config.assrt_token.trim().is_empty() {
            return Ok(vec![]);
        }
        // Original (English) name first, then the Chinese one.
        let mut names: Vec<String> = Vec::new();
        for n in [
            q.original_title.as_deref().unwrap_or_default(),
            q.title.as_str(),
        ] {
            let n = n.trim();
            if !n.is_empty() && !names.iter().any(|x| x == n) {
                names.push(n.to_owned());
            }
        }
        for name in names {
            let keyword = q.keyword(&name);
            // At least 4 characters (a film called "Up" is skipped).
            if keyword.chars().count() <= 3 {
                continue;
            }
            let j = self
                .assrt_get(
                    "/sub/search",
                    &[("q", keyword), ("cnt", "30".into()), ("pos", "0".into())],
                )
                .await?;
            let list: Vec<OnlineSubtitle> = j["sub"]["subs"]
                .as_array()
                .map(|subs| {
                    subs.iter()
                        .filter(|s| Self::assrt_matches(&s["lang"], l))
                        .filter_map(|s| {
                            let id = crate::net::json_str(&s["id"])?;
                            let native =
                                s["native_name"].as_str().map(str::trim).unwrap_or_default();
                            Some(OnlineSubtitle {
                                provider: ASSRT.into(),
                                name: if native.is_empty() {
                                    crate::net::json_str(&s["videoname"])
                                        .unwrap_or_else(|| id.clone())
                                } else {
                                    native.to_owned()
                                },
                                id,
                                language: crate::net::json_str(&s["lang"]["desc"]),
                                format: crate::net::json_str(&s["subtype"]),
                                downloads: None,
                                search_language: Some(l),
                                season: q.season,
                                episode: q.episode,
                            })
                        })
                        .collect()
                })
                .unwrap_or_default();
            if !list.is_empty() {
                return Ok(list);
            }
        }
        Ok(vec![])
    }

    async fn assrt_download(&self, sub: &OnlineSubtitle) -> Result<SubtitleFile, Error> {
        let j = self
            .assrt_get("/sub/detail", &[("id", sub.id.clone())])
            .await?;
        let detail = &j["sub"]["subs"][0];
        if !detail.is_object() {
            return Err(failure("射手网（伪）没有这条字幕的详情"));
        }
        let files: Vec<&Value> = detail["filelist"]
            .as_array()
            .map(|a| a.iter().collect())
            .unwrap_or_default();
        let names: Vec<String> = files
            .iter()
            .map(|f| f["f"].as_str().unwrap_or_default().to_owned())
            .collect();
        let mut chosen = pick_file(&names, sub.search_language, sub.season, sub.episode).map(|i| {
            (
                files[i]["url"].as_str().map(str::to_owned),
                names[i].clone(),
            )
        });
        // A single file (no pack): filelist is empty, use url directly.
        let single = detail["filename"].as_str().unwrap_or_default();
        if chosen.is_none() && files.is_empty() && TEXT_FORMATS.contains(&ext(single).as_str()) {
            chosen = Some((detail["url"].as_str().map(str::to_owned), single.to_owned()));
        }
        let Some((Some(url), name)) =
            chosen.filter(|(u, _)| u.as_deref().is_some_and(|u| !u.is_empty()))
        else {
            if let Some(ep) = sub.episode {
                if pick_file(&names, sub.search_language, None, None).is_some() {
                    return Err(failure(format!("这个字幕包里没有第 {ep} 集，换一条试试")));
                }
            }
            return Err(failure(
                "这条字幕只有压缩包，没有可直接加载的字幕文件，换一条试试",
            ));
        };
        let bytes = self.fetch_file(ASSRT, &url).await?;
        Ok(SubtitleFile {
            file_name: name,
            bytes,
        })
    }
}

#[uniffi::export(async_runtime = "tokio")]
impl SubtitleSearch {
    /// `app_version` goes into the User-Agent OpenSubtitles requires.
    #[uniffi::constructor]
    pub fn new(
        config: SubtitleSourcesConfig,
        app_version: String,
    ) -> Result<std::sync::Arc<Self>, Error> {
        Self::with_bases(
            config,
            app_version,
            OPENSUBTITLES_BASE.into(),
            ASSRT_BASE.into(),
        )
    }

    /// For tests against a loopback server.
    #[uniffi::constructor]
    pub fn with_bases(
        config: SubtitleSourcesConfig,
        app_version: String,
        opensubtitles_base: String,
        assrt_base: String,
    ) -> Result<std::sync::Arc<Self>, Error> {
        let http = reqwest::Client::builder()
            .connect_timeout(Duration::from_secs(8))
            .timeout(Duration::from_secs(20))
            .redirect(reqwest::redirect::Policy::limited(3))
            .build()
            .map_err(|e| Error::Transport(format!("HTTP client: {e}")))?;
        Ok(std::sync::Arc::new(Self {
            config,
            http,
            user_agent: format!("Viora v{app_version}"),
            os_base: Mutex::new(opensubtitles_base.trim_end_matches('/').to_owned()),
            assrt_base: assrt_base.trim_end_matches('/').to_owned(),
        }))
    }

    /// Every enabled source at once; a source that fails is reported in
    /// `errors` while the others' results still come back.
    pub async fn search(
        &self,
        query: SubtitleQuery,
        language: SubtitleLanguage,
    ) -> SubtitleSearchResult {
        let (a, o) = tokio::join!(
            self.assrt_search(&query, language),
            self.os_search(&query, language)
        );
        let mut out = SubtitleSearchResult {
            subtitles: vec![],
            errors: vec![],
        };
        for r in [a, o] {
            match r {
                Ok(list) => out.subtitles.extend(list),
                Err(e) => out.errors.push(detail(&e)),
            }
        }
        out
    }

    pub async fn download(&self, subtitle: OnlineSubtitle) -> Result<SubtitleFile, Error> {
        match subtitle.provider.as_str() {
            OPENSUBTITLES => self.os_download(&subtitle).await,
            ASSRT => self.assrt_download(&subtitle).await,
            other => Err(Error::InvalidArgument(format!(
                "unknown subtitle source {other:?}"
            ))),
        }
    }

    /// Settings 「保存并测试」 for the OpenSubtitles account.
    pub async fn test_opensubtitles_login(&self) -> Result<(), Error> {
        if let Some(map) = OS_TOKENS.lock().unwrap_or_else(|e| e.into_inner()).as_mut() {
            map.clear();
        }
        self.os_login().await.map(drop)
    }

    /// Settings 「保存并测试」 for the 射手网 token: requests allowed per minute.
    pub async fn assrt_quota(&self) -> Result<Option<i64>, Error> {
        let j = self.assrt_get("/user/quota", &[]).await?;
        Ok(j["user"]["quota"].as_i64())
    }
}

#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct SubtitleSearchResult {
    pub subtitles: Vec<OnlineSubtitle>,
    /// One Chinese line per failed source.
    pub errors: Vec<String>,
}

/// The message without the category prefix.
fn detail(e: &Error) -> String {
    let text = e.to_string();
    text.split_once(": ")
        .map(|(_, d)| d.to_owned())
        .unwrap_or(text)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn episode_numbers_in_file_names() {
        assert_eq!(episode_of("Show.S01E02.chs.srt"), Some((Some(1), 2)));
        assert_eq!(episode_of("show s2.e10.ass"), Some((Some(2), 10)));
        assert_eq!(episode_of("Show 1x05.srt"), Some((Some(1), 5)));
        assert_eq!(episode_of("Show.EP07.srt"), Some((None, 7)));
        assert_eq!(episode_of("某剧 第12集.ass"), Some((None, 12)));
        assert_eq!(episode_of("Movie.2019.1080p.srt"), None);
    }

    #[test]
    fn picks_episode_then_simplified_chinese() {
        let names: Vec<String> = [
            "Show.S01E01.chs.srt",
            "Show.S01E02.cht.ass",
            "Show.S01E02.chs.srt",
            "Show.S01E02.chs.ass",
            "readme.txt",
        ]
        .iter()
        .map(|s| (*s).to_owned())
        .collect();
        assert_eq!(
            pick_file(&names, Some(SubtitleLanguage::Chinese), Some(1), Some(2)),
            Some(3)
        );
        assert_eq!(pick_file(&names, None, Some(1), Some(9)), None);
        let eng: Vec<String> = ["a.chs.srt", "a.en.srt"]
            .iter()
            .map(|s| (*s).to_owned())
            .collect();
        assert_eq!(
            pick_file(&eng, Some(SubtitleLanguage::English), None, None),
            Some(1)
        );
        let plain: Vec<String> = ["a.srt", "b.srt"].iter().map(|s| (*s).to_owned()).collect();
        assert_eq!(pick_file(&plain, None, Some(1), Some(3)), Some(0));
    }

    #[test]
    fn subtitle_packs_distinguish_english_regions_and_chinese_scripts() {
        let names = ["Show.en-GB.ass", "Show.zh-Hant.ass", "Show.zh-Hans.srt"].map(String::from);
        assert_eq!(
            pick_file(&names, Some(SubtitleLanguage::Chinese), None, None),
            Some(2)
        );
        assert_eq!(
            pick_file(&names, Some(SubtitleLanguage::English), None, None),
            Some(0)
        );
        let encoded = ["Show.en_GB.ass", "Show.GB.srt"].map(String::from);
        assert_eq!(pick_file(&encoded, None, None, None), Some(1));
    }

    #[test]
    fn utf16_and_bom_become_utf8() {
        assert_eq!(normalize_subtitle_bytes(vec![0xEF, 0xBB, 0xBF, b'a']), b"a");
        assert_eq!(
            normalize_subtitle_bytes(vec![0xFF, 0xFE, b'a', 0, 0x2d, 0x4e]),
            "a中".as_bytes()
        );
        assert_eq!(normalize_subtitle_bytes(vec![0xFE, 0xFF, 0, b'b']), b"b");
        // One valid pair, one unpaired high surrogate and a trailing partial unit.
        assert_eq!(
            normalize_subtitle_bytes(vec![0xFE, 0xFF, 0xD8, 0x3C, 0xDF, 0xAC, 0xD8, 0x00, 0]),
            "🎬�".as_bytes()
        );
        assert_eq!(normalize_subtitle_bytes(vec![0xC4, 0xE3]), vec![0xC4, 0xE3]);
    }

    #[test]
    fn opensubtitles_params_prefer_ids_and_are_sorted() {
        let mut q = SubtitleQuery {
            title: "名字".into(),
            original_title: Some("Name".into()),
            year: Some(2020),
            tmdb_id: None,
            imdb_id: Some("tt0123".into()),
            season: Some(1),
            episode: Some(2),
        };
        let p = SubtitleSearch::os_params(&q, SubtitleLanguage::Chinese);
        let keys: Vec<&str> = p.iter().map(|(k, _)| *k).collect();
        assert_eq!(
            keys,
            vec![
                "episode_number",
                "languages",
                "parent_imdb_id",
                "season_number"
            ]
        );
        assert_eq!(p[2].1, "0123");
        q.season = None;
        q.imdb_id = None;
        let p = SubtitleSearch::os_params(&q, SubtitleLanguage::English);
        assert!(p.contains(&("query", "name".into())) && p.contains(&("year", "2020".into())));
    }

    #[test]
    fn save_keeps_extension_and_cleans_name() {
        let dir = std::env::temp_dir().join(format!("viora-subs-{}", std::process::id()));
        let path = subtitle_save(
            dir.to_string_lossy().into_owned(),
            SubtitleFile {
                file_name: "a/b:c".into(),
                bytes: vec![0xEF, 0xBB, 0xBF, b'x'],
            },
        )
        .unwrap();
        assert!(path.ends_with("_a_b_c.srt"));
        assert_eq!(std::fs::read(&path).unwrap(), b"x");
        let _ = std::fs::remove_dir_all(dir);
    }
}
