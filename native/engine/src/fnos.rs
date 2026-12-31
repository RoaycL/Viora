//! 飞牛影视 (fnOS) client. No official API: same reverse-engineered
//! `/v/api/v1` protocol as the stable app (lib/data/fnos/fnos_client.dart).
//! Every call carries `Authorization: <token>` and an `Authx` signature;
//! HTTP is always 200 and the result is in `{code, msg, data}`.
use std::collections::{HashMap, HashSet};
use std::sync::Mutex;
use std::time::Duration;

use md5::{Digest, Md5};
use serde_json::{json, Value};
use url::Url;

use crate::index::{Collected, PageSink};
use crate::models::{
    Header, ItemKind, MediaItem, MediaLibrary, MediaSource, MediaStream, PlaybackInfo,
    PlaybackRequest, PublicInfo, ReportKind, ServerKind, Session, StreamKind, UserData, VideoRange,
};
use crate::net::{self, encode, json_flag, json_i32, json_i64, json_str, now_ms, random_u64};
use crate::{ClientIdentity, Error};

/// Not Viora's secret: every fnOS web client (trimemedia-web) signs with
/// this pair, published in its front-end code.
const API_KEY: &str = "NDzZTVxnRKP8Z0jXg1VAMonaG8akvh";
const API_SECRET: &str = "16CCEB3D-AB42-077D-36A1-F355324E4237";
const API: &str = "/v/api/v1";
const CODE_AUTH_FAILED: i64 = -2;
const CODE_PASSWORD_INCORRECT: i64 = -15;
const CODE_INVALID_SIGN: i64 = 5000;
const PAGE_SIZE: i32 = 100;
const FNOS_TRANSCODE_BITRATE: i64 = 8_000_000;

fn md5_hex(s: &str) -> String {
    Md5::digest(s.as_bytes())
        .iter()
        .map(|b| format!("{b:02x}"))
        .collect()
}

/// Body digest: the exact JSON sent; for GET, sorted unencoded `k=v&k=v`.
pub fn payload_digest(body: Option<&str>, query: &[(&str, String)]) -> String {
    if let Some(b) = body {
        return md5_hex(b);
    }
    let mut pairs: Vec<String> = query.iter().map(|(k, v)| format!("{k}={v}")).collect();
    pairs.sort();
    md5_hex(&pairs.join("&"))
}

/// `nonce=<6 digits>&timestamp=<ms>&sign=md5(key_path_nonce_ts_digest_secret)`;
/// `path` is `/v/api/v1/...` without the query.
pub fn authx(
    path: &str,
    body: Option<&str>,
    query: &[(&str, String)],
    nonce: u32,
    timestamp_ms: i64,
) -> String {
    let digest = payload_digest(body, query);
    let sign = md5_hex(&format!(
        "{API_KEY}_{path}_{nonce}_{timestamp_ms}_{digest}_{API_SECRET}"
    ));
    format!("nonce={nonce}&timestamp={timestamp_ms}&sign={sign}")
}

fn nonce() -> u32 {
    100_000 + (random_u64() % 900_000) as u32
}

pub struct FnosClient {
    base: Url,
    identity: ClientIdentity,
    username: String,
    /// Kept in memory only, to sign in again once when the token expires.
    password: Mutex<Option<String>>,
    session: Mutex<Option<Session>>,
    http: reqwest::Client,
    /// Season guid → series guid (an episode only names its season).
    season_series: Mutex<HashMap<String, String>>,
    genres: Mutex<Option<HashMap<i64, String>>>,
    /// One sign-in at a time: concurrent calls that all find the token
    /// expired must not each log in (and void each other's token).
    relogin: tokio::sync::Mutex<()>,
    /// The running server transcode (play/play's play_link), told to stop on the stop report.
    transcode_link: Mutex<Option<String>>,
}

impl FnosClient {
    pub fn new(address: &str, username: &str, identity: ClientIdentity) -> Result<Self, Error> {
        let mut base = net::base_url(address)?;
        // People paste the web client's address, which ends in /v; the API lives beside it.
        if let Some(root) = base.path().strip_suffix("/v").map(str::to_owned) {
            base.set_path(&root);
        }
        let http = net::http_client(&identity, Duration::from_secs(40))?;
        Ok(Self {
            base,
            identity,
            username: username.trim().to_owned(),
            password: Mutex::new(None),
            session: Mutex::new(None),
            http,
            season_series: Mutex::new(HashMap::new()),
            genres: Mutex::new(None),
            relogin: tokio::sync::Mutex::new(()),
            transcode_link: Mutex::new(None),
        })
    }

    pub fn with_session(self, user_id: &str, token: &str) -> Self {
        let mut s = self;
        s.set_session(user_id, token);
        s
    }

    pub fn set_session(&mut self, user_id: &str, token: &str) {
        let session = self.session.get_mut().expect("lock");
        if session.as_ref().is_some_and(|s| s.user_id != user_id) {
            *self.password.get_mut().expect("lock") = None;
        }
        *session = Some(Session {
            user_id: user_id.to_owned(),
            token: token.to_owned(),
            device_id: self.identity.install_id.clone(),
        });
    }

    /// The password to sign in again with when a restored token expires.
    pub fn remember_password(&self, password: &str) {
        *self.password.lock().expect("lock") = (!password.is_empty()).then(|| password.to_owned());
    }

    pub fn session(&self) -> Option<Session> {
        self.session.lock().expect("lock").clone()
    }

    pub fn device_id(&self) -> &str {
        &self.identity.install_id
    }

    fn token(&self) -> Option<String> {
        self.session
            .lock()
            .expect("lock")
            .as_ref()
            .map(|s| s.token.clone())
    }

    fn url(&self, path: &str, query: &[(&str, String)]) -> Url {
        let mut url = self.base.clone();
        url.set_path(&format!(
            "{}{}",
            self.base.path().trim_end_matches('/'),
            path
        ));
        if !query.is_empty() {
            url.query_pairs_mut()
                .extend_pairs(query.iter().map(|(k, v)| (*k, v.as_str())));
        }
        url
    }

    async fn call_once(
        &self,
        method: &reqwest::Method,
        path: &str,
        query: &[(&str, String)],
        data: Option<&Value>,
        token: Option<&str>,
    ) -> Result<(i64, Value), Error> {
        let full = format!("{API}{path}");
        // POST/PUT/DELETE bodies get a random nonce field, like the web client.
        let body = (method != reqwest::Method::GET).then(|| {
            let mut d = data.cloned().unwrap_or_else(|| json!({}));
            d["nonce"] = json!(nonce().to_string());
            d.to_string()
        });
        let header = authx(&full, body.as_deref(), query, nonce(), now_ms());
        let mut req = self
            .http
            .request(method.clone(), self.url(&full, query))
            .header("Accept", "application/json")
            .header("Cookie", "mode=relay")
            .header("Authx", header);
        if let Some(token) = token {
            req = req.header("Authorization", token);
        }
        if let Some(b) = body {
            req = req.header("Content-Type", "application/json").body(b);
        }
        let what = format!("fnos {method} {full}");
        let mut v = net::json(&what, net::send("fnos", req).await?).await?;
        let code = v["code"].as_i64().ok_or_else(|| {
            Error::InvalidResponse(format!("{what}: no code in {{code, msg, data}}"))
        })?;
        if code != 0 {
            let msg = v["msg"].as_str().unwrap_or_default();
            crate::log::emit(
                crate::log::Level::Warn,
                &format!("{what} -> code {code} {msg}"),
            );
        }
        Ok((code, v["data"].take()))
    }

    /// One API call; `data` on success. A bad signature (nonce collision)
    /// retries twice; an expired token signs in again once.
    async fn call(
        &self,
        method: reqwest::Method,
        path: &str,
        query: &[(&str, String)],
        data: Option<Value>,
    ) -> Result<Value, Error> {
        let mut relogged = false;
        let mut sign_retries = 2;
        loop {
            let token = self
                .token()
                .ok_or_else(|| Error::NotSignedIn(format!("fnos {method} {path}")))?;
            let (code, value) = self
                .call_once(&method, path, query, data.as_ref(), Some(&token))
                .await?;
            let what = || format!("fnos {method} {path}: code {code}");
            match code {
                0 => return Ok(value),
                CODE_INVALID_SIGN if sign_retries > 0 => sign_retries -= 1,
                CODE_AUTH_FAILED if !relogged => {
                    relogged = true;
                    let _one_at_a_time = self.relogin.lock().await;
                    // Someone else already signed in again: just retry.
                    let Some(previous) = self.session().filter(|s| s.token == token) else {
                        continue;
                    };
                    let password =
                        self.password.lock().expect("lock").clone().ok_or_else(|| {
                            Error::AuthRejected(format!(
                                "{}: token expired and no password to sign in again",
                                what()
                            ))
                        })?;
                    let refreshed = self.sign_in(&password).await?;
                    // Other calls (including indexing) still hold the old account.
                    // Only an explicit login may change its owner.
                    if refreshed.user_id != previous.user_id {
                        return Err(Error::AuthRejected("fnos relogin: account changed".into()));
                    }
                    *self.session.lock().expect("lock") = Some(refreshed);
                }
                CODE_AUTH_FAILED | CODE_PASSWORD_INCORRECT => {
                    return Err(Error::AuthRejected(what()))
                }
                _ => return Err(Error::ServerError(what())),
            }
        }
    }

    async fn get(&self, path: &str, query: &[(&str, String)]) -> Result<Value, Error> {
        self.call(reqwest::Method::GET, path, query, None).await
    }

    async fn post(&self, path: &str, data: Value) -> Result<Value, Error> {
        self.call(reqwest::Method::POST, path, &[], Some(data))
            .await
    }

    /// fnOS has no unauthenticated info endpoint; the web page confirms the line.
    pub async fn public_info(&self) -> Result<PublicInfo, Error> {
        net::send("fnos", self.http.get(self.url("/v", &[]))).await?;
        Ok(PublicInfo {
            server_id: String::new(),
            server_name: String::new(),
            version: String::new(),
            kind: ServerKind::Fnos,
        })
    }

    async fn sign_in(&self, password: &str) -> Result<Session, Error> {
        let data =
            json!({"app_name": "trimemedia-web", "username": self.username, "password": password});
        let (code, value) = self
            .call_once(&reqwest::Method::POST, "/login", &[], Some(&data), None)
            .await?;
        match code {
            0 => {}
            CODE_PASSWORD_INCORRECT | CODE_AUTH_FAILED => {
                return Err(Error::AuthRejected(String::new()))
            }
            _ => return Err(Error::ServerError(String::new())),
        }
        let token = json_str(&value["token"]).ok_or(Error::InvalidResponse(String::new()))?;
        // Keep the candidate private, even if verification fails or is cancelled.
        let (code, info) = self
            .call_once(&reqwest::Method::GET, "/user/info", &[], None, Some(&token))
            .await?;
        match code {
            0 => {}
            CODE_AUTH_FAILED | CODE_PASSWORD_INCORRECT => {
                return Err(Error::AuthRejected("fnos user/info: rejected".into()))
            }
            _ => return Err(Error::ServerError(format!("fnos user/info: code {code}"))),
        }
        Ok(Session {
            user_id: json_str(&info["guid"])
                .ok_or_else(|| Error::InvalidResponse("fnos user/info: missing guid".into()))?,
            token,
            device_id: self.identity.install_id.clone(),
        })
    }

    /// TV keyboards may add spaces: a rejected password retries trimmed.
    pub async fn login(&mut self, password: &str) -> Result<Session, Error> {
        let (session, password) = match self.sign_in(password).await {
            Err(Error::AuthRejected(_)) if password.trim() != password => {
                (self.sign_in(password.trim()).await?, password.trim())
            }
            other => (other?, password),
        };
        *self.password.get_mut().expect("lock") = Some(password.to_owned());
        *self.session.get_mut().expect("lock") = Some(session.clone());
        Ok(session)
    }

    async fn genre_names(&self) -> HashMap<i64, String> {
        if let Some(g) = self.genres.lock().expect("lock").clone() {
            return g;
        }
        let names: HashMap<i64, String> = match self.get("/tag/genres", &[]).await {
            Ok(Value::Array(list)) => list
                .iter()
                .filter_map(|g| Some((g["id"].as_i64()?, json_str(&g["value"])?)))
                .collect(),
            _ => return HashMap::new(),
        };
        *self.genres.lock().expect("lock") = Some(names.clone());
        names
    }

    /// Learn which series these episodes' seasons belong to.
    async fn learn_seasons(&self, rows: &[Value]) {
        let unknown: HashSet<String> = {
            let known = self.season_series.lock().expect("lock");
            rows.iter()
                .filter(|j| j["type"] == "Episode")
                .filter_map(|j| json_str(&j["parent_guid"]))
                .filter(|s| !known.contains_key(s))
                .collect()
        };
        for season in unknown {
            if let Ok(v) = self.get(&format!("/item/{}", encode(&season)), &[]).await {
                if let Some(parent) = json_str(&v["parent_guid"]) {
                    self.season_series
                        .lock()
                        .expect("lock")
                        .insert(season, parent);
                }
            }
        }
    }

    async fn parse_all(&self, rows: &[Value]) -> Result<Vec<MediaItem>, Error> {
        if rows.is_empty() {
            return Ok(Vec::new());
        }
        self.learn_seasons(rows).await;
        let genres = self.genre_names().await;
        let seasons = self.season_series.lock().expect("lock").clone();
        rows.iter()
            .map(|j| parse_item(j, &genres, &seasons).ok_or(Error::InvalidResponse(String::new())))
            .collect()
    }

    pub async fn libraries(&self) -> Result<Vec<MediaLibrary>, Error> {
        let list = self.get("/mediadb/list", &[]).await?;
        let entries = list
            .as_array()
            .ok_or_else(|| Error::InvalidResponse("fnos mediadb/list: expected list".into()))?;
        if entries
            .iter()
            .any(|d| d["category"].as_str().is_none_or(|s| s.trim().is_empty()))
        {
            return Err(Error::InvalidResponse(
                "fnos mediadb/list: missing category".into(),
            ));
        }
        entries
            .iter()
            .filter(|d| matches!(d["category"].as_str(), Some("Movie" | "TV")))
            .map(|d| {
                Ok(MediaLibrary {
                    id: json_str(&d["guid"]).ok_or_else(|| {
                        Error::InvalidResponse(
                            "fnos mediadb/list: video library missing guid".into(),
                        )
                    })?,
                    name: json_str(&d["title"]).unwrap_or_default(),
                    collection_type: Some(
                        if d["category"] == "Movie" {
                            "movies"
                        } else {
                            "tvshows"
                        }
                        .to_owned(),
                    ),
                    primary_image_tag: json_str(&d["poster"])
                        .or_else(|| d["posters"].get(0).and_then(json_str)),
                })
            })
            .collect()
    }

    fn list_query(library_id: Option<&str>, page: i32, size: i32) -> Value {
        json!({
            "ancestor_guid": library_id.unwrap_or(""),
            "parent_guid": "",
            "exclude_grouped_video": 1,
            "sort_type": "DESC",
            "sort_column": "create_time",
            "tags": {"type": ["Movie", "TV"]},
            "page": page,
            "page_size": size,
        })
    }

    pub(crate) async fn library_page(
        &self,
        library: &MediaLibrary,
        sort: crate::library::LibrarySort,
        start: i32,
        limit: i32,
    ) -> Result<(Vec<MediaItem>, i32), Error> {
        // fnOS accepts page numbers. For an unaligned start return the
        // remainder of this page, so the following request is aligned again.
        let page = start / limit + 1;
        let (column, order) = sort.fnos();
        let mut query = Self::list_query(Some(&library.id), page, limit);
        query["sort_column"] = column.into();
        query["sort_type"] = order.into();
        let data = self.post("/item/list", query).await?;
        let invalid = || Error::InvalidResponse("fnos: invalid library page".into());
        let total = json_i32(&data["total"]).ok_or_else(invalid)?;
        let rows = data["list"].as_array().ok_or_else(invalid)?;
        if rows.len() > limit as usize || (page * limit < total && rows.len() != limit as usize) {
            return Err(invalid());
        }
        let rows = rows.get((start % limit) as usize..).ok_or_else(invalid)?;
        Ok((self.parse_all(rows).await?, total))
    }

    /// Whole library, complete or an error. fnOS pages by page number.
    pub async fn library_items(&self, library_id: &str) -> Result<Vec<MediaItem>, Error> {
        self.all_pages("/item/list", Some(library_id)).await
    }

    /// The index sync: one library, page by page.
    pub(crate) async fn stream_library(
        &self,
        library_id: &str,
        sink: &mut PageSink<'_>,
    ) -> Result<(), Error> {
        self.stream_pages("/item/list", Some(library_id), sink)
            .await
    }

    /// Every favorite film and series, complete or an error.
    pub async fn favorites(&self) -> Result<Vec<MediaItem>, Error> {
        self.all_pages("/favorite/list", None).await
    }

    /// Continue Watching from the play history: partly watched only.
    pub async fn resume(&self, limit: i32) -> Result<Vec<MediaItem>, Error> {
        self.history(limit.clamp(1, 100) as usize, 0).await
    }

    /// 「最近看过」: the play history, films and episodes, newest first.
    pub async fn recently_played(&self, limit: i32) -> Result<Vec<MediaItem>, Error> {
        self.history(0, limit.clamp(1, 200) as usize).await
    }

    pub(crate) async fn watch_history(&self, limit: i32) -> Result<Vec<MediaItem>, Error> {
        let limit = limit.clamp(1, 100) as usize;
        self.history(limit, limit).await
    }

    /// Both feeds come from one snapshot. Select their union before looking up
    /// seasons, but preserve each feed's independent order and row limit.
    async fn history(
        &self,
        resume_limit: usize,
        recent_limit: usize,
    ) -> Result<Vec<MediaItem>, Error> {
        let Value::Array(rows) = self.get("/play/list", &[]).await? else {
            return Err(Error::InvalidResponse(
                "fnos play/list: expected list".into(),
            ));
        };
        let mut resume = Vec::new();
        let mut recent = Vec::new();
        let mut recent_count = 0;
        for row in rows {
            // Resume validates every row, even beyond the limit.
            if resume_limit > 0 && json_str(&row["guid"]).is_none() {
                return Err(Error::InvalidResponse(
                    "fnos play/list: missing guid".into(),
                ));
            }
            // An overlapping row counts toward both limits but is parsed once.
            let in_recent = recent_count < recent_limit
                && matches!(row["type"].as_str(), Some("Movie" | "Episode"));
            recent_count += usize::from(in_recent);
            if resume.len() < resume_limit && watch_state_seconds(&row).1 > 0 {
                resume.push(row);
            } else if in_recent {
                recent.push(row);
            }
            if resume_limit == 0 && recent_count == recent_limit {
                break;
            }
        }
        resume.extend(recent);
        self.parse_all(&resume).await
    }

    /// Films and series the server finds for `term`.
    pub async fn search(&self, term: &str, limit: i32) -> Result<Vec<MediaItem>, Error> {
        let list = self.get("/search/list", &[("q", term.to_owned())]).await?;
        let rows: Vec<Value> = match list {
            // Nothing found.
            Value::Null => Vec::new(),
            Value::Array(rows) => rows
                .into_iter()
                .filter(|r| matches!(r["type"].as_str(), Some("Movie" | "TV")))
                .take(limit.clamp(1, 200) as usize)
                .collect(),
            _ => {
                return Err(Error::InvalidResponse(
                    "fnos search/list: expected list".into(),
                ))
            }
        };
        self.parse_all(&rows).await
    }

    async fn all_pages(
        &self,
        path: &str,
        library_id: Option<&str>,
    ) -> Result<Vec<MediaItem>, Error> {
        let mut out = Collected::default();
        self.stream_pages(path, library_id, &mut |page| out.push(page))
            .await?;
        Ok(out.items)
    }

    async fn stream_pages(
        &self,
        path: &str,
        library_id: Option<&str>,
        sink: &mut PageSink<'_>,
    ) -> Result<(), Error> {
        let mut genres = None;
        let mut seen = HashSet::new();
        let (mut offset, mut expected_total, mut page) = (0, -1, 1);
        loop {
            if page > 1 {
                crate::index_gate::between_pages().await;
            }
            let mut d = self
                .post(path, Self::list_query(library_id, page, PAGE_SIZE))
                .await?;
            let invalid = |reason| {
                let message = format!("provider=fnos operation={path} page={page} offset={offset} expected={expected_total} reason={reason}");
                crate::log::emit(crate::log::Level::Warn, &message);
                Error::InvalidResponse(message)
            };
            let total = json_i32(&d["total"]).ok_or_else(|| invalid("invalid_total"))?;
            let Some(Value::Array(list)) = d.get_mut("list").map(Value::take) else {
                return Err(invalid("missing_list"));
            };
            let count = i32::try_from(list.len()).map_err(|_| invalid("page_too_large"))?;
            let next = viora_core::catalog::next_page(200, offset, expected_total, total, count)
                .map_err(|_| invalid("inconsistent_page"))?;
            // Page numbers only line up when every page but the last is full.
            if next.is_some() && count != PAGE_SIZE {
                return Err(invalid("short_page"));
            }
            // Movie/TV pages contain no episodes. Parse each page and drop
            // unneeded JSON fields before asking the server for another.
            if genres.is_none() && !list.is_empty() {
                genres = Some(self.genre_names().await);
            }
            let seasons = HashMap::new();
            let mut rows = Vec::with_capacity(list.len());
            for row in list {
                if !matches!(row["type"].as_str(), Some("Movie" | "TV")) {
                    return Err(invalid("unexpected_media_type"));
                }
                if !seen.insert(json_str(&row["guid"]).ok_or_else(|| invalid("missing_guid"))?) {
                    return Err(invalid("duplicate_guid"));
                }
                let item = parse_item(&row, genres.as_ref().expect("nonempty page"), &seasons)
                    .ok_or_else(|| invalid("invalid_item"))?;
                item.check_bounds()?;
                rows.push(item);
            }
            if !rows.is_empty() {
                sink(rows)?;
            }
            expected_total = total;
            match next {
                Some(n) => {
                    offset = n;
                    page += 1;
                }
                None => return Ok(()),
            }
        }
    }

    pub async fn latest(
        &self,
        library_id: Option<&str>,
        limit: i32,
    ) -> Result<Vec<MediaItem>, Error> {
        let d = self
            .post(
                "/item/list",
                Self::list_query(library_id, 1, limit.clamp(1, 100)),
            )
            .await?;
        self.parse_all(
            d["list"]
                .as_array()
                .ok_or(Error::InvalidResponse(String::new()))?,
        )
        .await
    }

    pub async fn item(&self, id: &str) -> Result<MediaItem, Error> {
        let j = self.get(&format!("/item/{}", encode(id)), &[]).await?;
        if !j.is_object() || j.as_object().is_some_and(|o| o.is_empty()) {
            return Err(Error::ItemUnavailable(String::new()));
        }
        if j["type"] == "Season" {
            if let Some(parent) = json_str(&j["parent_guid"]) {
                self.season_series
                    .lock()
                    .expect("lock")
                    .insert(id.to_owned(), parent);
            }
        }
        Ok(self.parse_all(std::slice::from_ref(&j)).await?.remove(0))
    }

    async fn season_rows(&self, series_id: &str) -> Result<Vec<Value>, Error> {
        let list = self
            .get(&format!("/season/list/{}", encode(series_id)), &[])
            .await?;
        let rows = list
            .as_array()
            .ok_or(Error::InvalidResponse(String::new()))?
            .clone();
        let mut map = self.season_series.lock().expect("lock");
        for j in &rows {
            if let Some(g) = json_str(&j["guid"]) {
                map.insert(g, series_id.to_owned());
            }
        }
        Ok(rows)
    }

    pub async fn chapters(&self, _id: &str) -> Result<Vec<crate::segments::ServerChapter>, Error> {
        Ok(vec![])
    }

    /// fnOS makes no seek-bar pictures.
    pub async fn previews(
        &self,
        _id: &str,
        _source_id: &str,
    ) -> Result<Option<crate::previews::Previews>, Error> {
        Ok(None)
    }

    /// fnOS exposes no intro/credits markers or chapters.
    pub async fn markers(&self, _id: &str) -> Result<crate::segments::ServerMarkers, Error> {
        Ok(crate::segments::ServerMarkers::default())
    }

    pub async fn seasons(&self, series_id: &str) -> Result<Vec<MediaItem>, Error> {
        let rows = self.season_rows(series_id).await?;
        self.parse_all(&rows).await
    }

    pub async fn episodes(
        &self,
        series_id: &str,
        season_id: Option<&str>,
    ) -> Result<Vec<MediaItem>, Error> {
        let seasons: Vec<String> = match season_id {
            Some(s) => {
                self.season_series
                    .lock()
                    .expect("lock")
                    .insert(s.to_owned(), series_id.to_owned());
                vec![s.to_owned()]
            }
            None => self
                .season_rows(series_id)
                .await?
                .iter()
                .filter_map(|j| json_str(&j["guid"]))
                .collect(),
        };
        let mut rows = Vec::new();
        for s in seasons {
            let list = self
                .get(&format!("/episode/list/{}", encode(&s)), &[])
                .await?;
            rows.extend(
                list.as_array()
                    .ok_or(Error::InvalidResponse(String::new()))?
                    .iter()
                    .filter(|j| j["type"] == "Episode")
                    .cloned(),
            );
        }
        self.parse_all(&rows).await
    }

    pub async fn next_up(&self, series_id: &str) -> Result<Option<MediaItem>, Error> {
        Ok(crate::models::next_regular(
            self.episodes(series_id, None).await?,
        ))
    }

    /// Versions from stream/list; the last played version comes first.
    pub async fn playback_info(
        &self,
        item_id: &str,
        _is_playback: bool,
    ) -> Result<PlaybackInfo, Error> {
        let d = self
            .get(&format!("/stream/list/{}", encode(item_id)), &[])
            .await?;
        let last = self
            .post("/play/info", json!({"item_guid": item_id}))
            .await
            .ok()
            .and_then(|v| json_str(&v["media_guid"]));
        // Group borrowed tracks once. Re-scanning and cloning all JSON arrays
        // for every file was quadratic on multi-version titles.
        let mut tracks = HashMap::<&str, [Vec<&Value>; 3]>::new();
        for (kind, field) in ["video_streams", "audio_streams", "subtitle_streams"]
            .iter()
            .enumerate()
        {
            if let Some(streams) = d[*field].as_array() {
                for stream in streams {
                    if let Some(guid) = stream["media_guid"].as_str() {
                        tracks.entry(guid).or_default()[kind].push(stream);
                    }
                }
            }
        }
        let empty = Default::default();
        let mut sources = Vec::new();
        for f in d["files"]
            .as_array()
            .ok_or(Error::InvalidResponse(String::new()))?
        {
            let Some(media) = json_str(&f["guid"]) else {
                continue;
            };
            if f["can_play"].is_number() && json_i64(&f["can_play"]) == Some(0) {
                continue;
            }
            let [video, audio, subtitles] = tracks.get(media.as_str()).unwrap_or(&empty);
            sources.push(source(item_id, f, &media, video, audio, subtitles));
        }
        if let Some(i) = last.and_then(|m| sources.iter().position(|s| s.id == m)) {
            let s = sources.remove(i);
            sources.insert(0, s);
        }
        Ok(PlaybackInfo {
            sources,
            play_session_id: Some(net::random_hex(1)),
        })
    }

    fn auth_headers(&self) -> Vec<Header> {
        let mut h = vec![
            Header {
                name: "User-Agent".into(),
                value: self.identity.user_agent.clone(),
            },
            Header {
                name: "Cookie".into(),
                value: "mode=relay".into(),
            },
        ];
        if let Some(t) = self.token() {
            h.push(Header {
                name: "Authorization".into(),
                value: t,
            });
        }
        h
    }

    /// NAS file via media/range. fnOS needs the token in a header here; the
    /// URL is this server's own and is not redirected elsewhere.
    pub fn stream_request(
        &self,
        source: &MediaSource,
        _play_session_id: Option<&str>,
    ) -> Result<PlaybackRequest, Error> {
        self.token().ok_or(Error::NotSignedIn(String::new()))?;
        let url = self.url(&format!("{API}/media/range/{}", encode(&source.id)), &[]);
        Ok(PlaybackRequest {
            url: url.into(),
            headers: self.auth_headers(),
        })
    }

    /// Server transcode to HLS (H.264/AAC stereo) through play/play, the web
    /// client's call: the video and default audio stream of `source`, at most
    /// 1080p and `max_bitrate`, starting at `start_ms`. The m3u8 lives on this
    /// server and needs the token (header and Trim-MC-token cookie).
    pub async fn transcode_request(
        &self,
        source: &MediaSource,
        max_bitrate: Option<i64>,
        start_ms: i64,
    ) -> Result<PlaybackRequest, Error> {
        let token = self.token().ok_or(Error::NotSignedIn(String::new()))?;
        let video = source.streams.iter().find(|s| s.kind == StreamKind::Video);
        let audio = source
            .streams
            .iter()
            .find(|s| s.kind == StreamKind::Audio && s.is_default)
            .or_else(|| source.streams.iter().find(|s| s.kind == StreamKind::Audio));
        let video_guid = video.and_then(|v| v.guid.clone()).ok_or_else(|| {
            Error::InvalidArgument(format!(
                "fnos transcode: source {} has no video stream",
                source.id
            ))
        })?;
        let (width, height) = match video.and_then(|v| Some((v.width?, v.height?))) {
            Some((w, h)) if w > 0 && h > 0 && h <= 1080 && w <= 1920 => (w, h),
            Some((w, h)) if w > 0 && h > 0 => {
                // Scale into 1920x1080, keeping the shape (even sizes for the encoder).
                let scale = (1920.0 / f64::from(w)).min(1080.0 / f64::from(h));
                let even = |x: f64| ((x / 2.0).round() as i32 * 2).max(2);
                (even(f64::from(w) * scale), even(f64::from(h) * scale))
            }
            _ => (1920, 1080),
        };
        let bitrate = max_bitrate
            .unwrap_or(FNOS_TRANSCODE_BITRATE)
            .min(source.bitrate.filter(|b| *b > 0).unwrap_or(i64::MAX))
            .max(1_000_000);
        // The web client asks stream first (it prepares the file); a failure there is not fatal.
        let _ = self
            .post(
                "/stream",
                json!({
                    "media_guid": source.id,
                    "ip": md5_hex(&self.username),
                    "header": {"User-Agent": [self.identity.user_agent]},
                    "level": 1,
                }),
            )
            .await;
        let data = self
            .post(
                "/play/play",
                json!({
                    "media_guid": source.id,
                    "video_guid": video_guid,
                    "video_encoder": "h264",
                    "resolution": format!("{width}x{height}"),
                    "bitrate": bitrate,
                    "startTimestamp": start_ms / 1000,
                    "audio_encoder": "aac",
                    "audio_guid": audio.and_then(|a| a.guid.clone()).unwrap_or_default(),
                    "subtitle_guid": "",
                    "channels": 2,
                    "forced_sdr": 1,
                }),
            )
            .await?;
        let link = json_str(&data["play_link"])
            .filter(|l| !l.is_empty())
            .ok_or_else(|| Error::InvalidResponse("fnos play/play: no play_link".into()))?;
        let url = if link.starts_with("http://") || link.starts_with("https://") {
            Url::parse(&link)
                .map_err(|_| Error::InvalidResponse("fnos play/play: bad play_link".into()))?
        } else {
            let (path, query) = link.split_once('?').unwrap_or((link.as_str(), ""));
            let mut url = self.url(
                path.strip_prefix(self.base.path().trim_end_matches('/'))
                    .unwrap_or(path),
                &[],
            );
            if !query.is_empty() {
                url.set_query(Some(query));
            }
            url
        };
        // Only this server's own address gets the token.
        if url.origin() != self.base.origin() {
            return Err(Error::InvalidResponse(
                "fnos play/play: play_link on another host".into(),
            ));
        }
        *self.transcode_link.lock().expect("lock") = Some(link);
        let mut headers = self.auth_headers();
        for h in &mut headers {
            if h.name == "Cookie" {
                h.value = format!("mode=relay; Trim-MC-token={token}");
            }
        }
        Ok(PlaybackRequest {
            url: url.into(),
            headers,
        })
    }

    /// The poster via sys/img, scaled to `max_width`. Needs the raw token in
    /// Authorization (no Authx), like the web client.
    pub fn image_request(&self, item: &MediaItem, max_width: u32) -> Option<PlaybackRequest> {
        self.image(item.primary_image_tag.as_deref(), max_width)
    }

    /// The backdrop via sys/img; None without one.
    pub fn backdrop_request(&self, item: &MediaItem, max_width: u32) -> Option<PlaybackRequest> {
        self.image(item.backdrop_image_tag.as_deref(), max_width)
    }

    fn image(&self, tag: Option<&str>, max_width: u32) -> Option<PlaybackRequest> {
        let tag = tag.filter(|t| !t.is_empty())?;
        self.token()?;
        let path = if tag.starts_with('/') {
            tag.to_owned()
        } else {
            format!("/{tag}")
        };
        let url = self.url(
            &format!("{API}/sys/img{path}"),
            &[("w", max_width.clamp(64, 1920).to_string())],
        );
        Some(PlaybackRequest {
            url: url.into(),
            headers: self.auth_headers(),
        })
    }

    /// External subtitle download; signed, so the host fetches it with these
    /// headers and hands the player a local file.
    pub fn subtitle_request(
        &self,
        _source: &MediaSource,
        stream: &MediaStream,
    ) -> Option<PlaybackRequest> {
        let path = stream
            .delivery_url
            .as_deref()
            .filter(|p| p.starts_with(API))?;
        self.token()?;
        let mut headers = self.auth_headers();
        headers.push(Header {
            name: "Authx".into(),
            value: authx(path, None, &[], nonce(), now_ms()),
        });
        Some(PlaybackRequest {
            url: self.url(path, &[]).into(),
            headers,
        })
    }

    /// fnOS has one play/record call for start, progress and stop (seconds).
    pub async fn report(
        &self,
        kind: ReportKind,
        source: &MediaSource,
        position_ms: i64,
        _play_session_id: Option<&str>,
        _paused: bool,
    ) -> Result<(), Error> {
        let link = self.transcode_link.lock().expect("lock").clone();
        let recorded = self
            .record_position(source, position_ms, link.as_deref())
            .await;
        if kind == ReportKind::Stopped {
            let running = {
                let mut running = self.transcode_link.lock().expect("lock");
                if *running == link {
                    running.take()
                } else {
                    None
                }
            };
            if let Some(link) = running {
                // Only release the encoder associated with this report.
                let _ = self
                    .post(
                        "/media/p",
                        json!({"req": "media.quit", "reqid": net::random_hex(8), "playLink": link}),
                    )
                    .await;
            }
        }
        recorded
    }

    /// A stop recovered from disk must not touch a new live transcode.
    pub(crate) async fn record_saved(
        &self,
        source: &MediaSource,
        position_ms: i64,
    ) -> Result<(), Error> {
        self.record_position(source, position_ms, None).await
    }

    async fn record_position(
        &self,
        source: &MediaSource,
        position_ms: i64,
        link: Option<&str>,
    ) -> Result<(), Error> {
        let seconds = u64::try_from(position_ms)
            .ok()
            .and_then(|ms| viora_core::report_times(ms).ok())
            .ok_or(Error::InvalidResponse(String::new()))?
            .fnos_seconds;
        let guid = |kind: StreamKind, default_only: bool| {
            let mut of_kind = source.streams.iter().filter(|s| s.kind == kind);
            let chosen = if default_only {
                source
                    .streams
                    .iter()
                    .find(|s| s.kind == kind && s.is_default)
                    .or_else(|| of_kind.next())
            } else {
                of_kind.next()
            };
            chosen.and_then(|s| s.guid.clone()).unwrap_or_default()
        };
        self.post(
            "/play/record",
            json!({
                "item_guid": source.item_id,
                "media_guid": source.id,
                "video_guid": guid(StreamKind::Video, false),
                "audio_guid": guid(StreamKind::Audio, true),
                "subtitle_guid": "",
                "play_link": link.unwrap_or_default(),
                "ts": seconds,
                "duration": source.runtime_ms.unwrap_or(0) / 1000,
            }),
        )
        .await
        .map(drop)
    }

    pub async fn set_played(&self, item_id: &str, played: bool) -> Result<(), Error> {
        let method = if played {
            reqwest::Method::POST
        } else {
            reqwest::Method::DELETE
        };
        self.call(
            method,
            "/item/watched",
            &[],
            Some(json!({"item_guid": item_id})),
        )
        .await
        .map(drop)
    }

    pub async fn set_favorite(&self, item_id: &str, favorite: bool) -> Result<(), Error> {
        let method = if favorite {
            reqwest::Method::PUT
        } else {
            reqwest::Method::DELETE
        };
        self.call(
            method,
            "/item/favorite",
            &[],
            Some(json!({"item_guid": item_id})),
        )
        .await
        .map(drop)
    }
}

fn range(v: &Value) -> VideoRange {
    let t = v["color_range_type"]
        .as_str()
        .unwrap_or_default()
        .to_ascii_lowercase();
    if v["dv_profile"].as_i64().unwrap_or(0) > 0 || t.contains("dolby") || t.contains("dovi") {
        VideoRange::DolbyVision
    } else if t.contains("hdr10+") || t.contains("hdr10plus") {
        VideoRange::Hdr10Plus
    } else if t.contains("hlg") {
        VideoRange::Hlg
    } else if t.contains("hdr") {
        VideoRange::Hdr10
    } else {
        VideoRange::Sdr
    }
}

fn source(
    item_id: &str,
    f: &Value,
    media: &str,
    video: &[&Value],
    audio: &[&Value],
    subs: &[&Value],
) -> MediaSource {
    let file = json_str(&f["file_name"]).unwrap_or_default();
    let container = file
        .rsplit_once('.')
        .map(|(_, e)| e.to_ascii_lowercase())
        .unwrap_or_default();
    let default_audio = audio
        .iter()
        .position(|a| json_flag(&a["is_default"]))
        .unwrap_or(0);
    let lang = |l: &Value| json_str(l).filter(|l| l != "und");
    let codec = |s: &Value| json_str(&s["codec_name"]).map(|c| c.to_ascii_lowercase());
    let duration = video
        .first()
        .or(audio.first())
        .and_then(|s| s["duration"].as_f64())
        .map(|d| (d * 1000.0).round())
        .filter(|d| *d > 0.0 && *d < i64::MAX as f64);
    let bitrate = video
        .iter()
        .chain(audio)
        .filter_map(|s| json_i64(&s["bps"]))
        .filter(|bps| *bps > 0)
        .try_fold(0_i64, i64::checked_add);
    let base = |s: &Value, kind| MediaStream {
        guid: json_str(&s["guid"]),
        index: json_i32(&s["index"]).unwrap_or(0),
        kind,
        codec: codec(s),
        language: None,
        title: json_str(&s["title"]),
        is_default: false,
        is_external: false,
        width: None,
        height: None,
        channels: None,
        bit_depth: None,
        frame_rate: None,
        range: VideoRange::Sdr,
        delivery_url: None,
    };
    let mut streams: Vec<MediaStream> = video
        .iter()
        .map(|v| MediaStream {
            width: json_i32(&v["width"]),
            height: json_i32(&v["height"]),
            bit_depth: json_i32(&v["bit_depth"]),
            frame_rate: json_str(&v["avg_frame_rate"])
                .or_else(|| json_str(&v["r_frame_rate"]))
                .and_then(|r| r.split(' ').next().and_then(|n| n.parse().ok())),
            range: range(v),
            ..base(v, StreamKind::Video)
        })
        .collect();
    streams.extend(audio.iter().enumerate().map(|(i, a)| MediaStream {
        language: lang(&a["language"]),
        is_default: i == default_audio,
        channels: json_i32(&a["channels"]),
        ..base(a, StreamKind::Audio)
    }));
    streams.extend(subs.iter().map(|s| {
        let external = json_flag(&s["is_external"]);
        MediaStream {
            codec: codec(s).or_else(|| json_str(&s["format"]).map(|c| c.to_ascii_lowercase())),
            language: lang(&s["language"]),
            is_default: json_flag(&s["is_default"]),
            is_external: external,
            delivery_url: if external {
                json_str(&s["guid"]).map(|g| format!("{API}/subtitle/dl/{g}"))
            } else {
                None
            },
            ..base(s, StreamKind::Subtitle)
        }
    }));
    MediaSource {
        id: media.to_owned(),
        item_id: item_id.to_owned(),
        container,
        name: (!file.is_empty()).then_some(file),
        size: json_i64(&f["size"]),
        bitrate: bitrate.filter(|b| *b > 0),
        runtime_ms: duration.map(|d| d as i64),
        is_remote: false,
        stream_key: None,
        streams,
    }
}

/// Watched flag and resume position, including the older play/list field names.
fn watch_state_seconds(j: &Value) -> (bool, i64) {
    let played = json_flag(if j["watched"].is_null() {
        &j["is_watched"]
    } else {
        &j["watched"]
    });
    let ts = if j["ts"].is_null() {
        &j["watched_ts"]
    } else {
        &j["ts"]
    };
    let seconds = if played { 0 } else { json_i64(ts).unwrap_or(0) };
    (played, seconds)
}

fn parse_item(
    j: &Value,
    genres: &HashMap<i64, String>,
    seasons: &HashMap<String, String>,
) -> Option<MediaItem> {
    let id = json_str(&j["guid"])?;
    let kind = match j["type"].as_str() {
        Some("Movie") => ItemKind::Movie,
        Some("TV") => ItemKind::Series,
        Some("Season") => ItemKind::Season,
        Some("Episode") => ItemKind::Episode,
        _ => ItemKind::Other,
    };
    let premiere = json_str(&j["release_date"]).or_else(|| json_str(&j["air_date"]));
    let year = premiere.as_deref().and_then(|d| d.get(..4)?.parse().ok());
    // duration = file length in seconds; runtime = catalog length in minutes
    let runtime_ms = match (
        json_i64(&j["duration"]).unwrap_or(0),
        json_i64(&j["runtime"]).unwrap_or(0),
    ) {
        (s, _) if s > 0 => Some(s.checked_mul(1000)?),
        (_, m) if m > 0 => Some(m.checked_mul(60_000)?),
        _ => None,
    };
    let (played, position_seconds) = watch_state_seconds(j);
    let position_ms = position_seconds.checked_mul(1000)?;
    let parent = json_str(&j["parent_guid"]);
    let number = json_i32(&j["season_number"]);
    let rating = j["vote_average"]
        .as_f64()
        .or_else(|| json_str(&j["vote_average"]).and_then(|s| s.parse().ok()));
    let image = |v: &Value| json_str(v).or_else(|| v.get(0).and_then(json_str));
    Some(MediaItem {
        name: json_str(&j["title"]).unwrap_or_default(),
        original_title: json_str(&j["original_title"]),
        kind,
        year,
        premiere_ms: premiere.as_deref().and_then(crate::time::parse_day_ms),
        logo_image_tag: None,
        genres: j["genres"]
            .as_array()
            .map(|g| {
                g.iter()
                    .filter_map(|n| genres.get(&n.as_i64()?).cloned())
                    .collect()
            })
            .unwrap_or_default(),
        overview: json_str(&j["overview"]),
        tmdb_id: None,
        imdb_id: json_str(&j["imdb_id"]),
        tvdb_id: None,
        added_ms: match &j["create_time"] {
            Value::Number(n) => n.as_i64().and_then(|t| {
                if t > 100_000_000_000 {
                    Some(t)
                } else {
                    t.checked_mul(1000)
                }
            }),
            Value::String(s) => crate::time::parse_iso_ms(s),
            _ => None,
        },
        runtime_ms,
        community_rating: rating.filter(|r| *r > 0.0),
        official_rating: None,
        primary_image_tag: image(&j["poster"]).or_else(|| image(&j["posters"])),
        backdrop_image_tag: image(&j["backdrops"]),
        user_data: Some(UserData {
            position_ms,
            played,
            favorite: json_flag(&j["is_favorite"]),
            last_played_ms: None,
        }),
        series_id: match kind {
            ItemKind::Season => parent.clone(),
            ItemKind::Episode => parent.as_ref().and_then(|p| seasons.get(p).cloned()),
            _ => None,
        },
        series_name: if kind == ItemKind::Episode {
            json_str(&j["tv_title"])
        } else {
            None
        },
        season_id: if kind == ItemKind::Episode {
            parent
        } else {
            None
        },
        season_number: if matches!(kind, ItemKind::Episode | ItemKind::Season) {
            number
        } else {
            None
        },
        episode_number: if kind == ItemKind::Episode {
            json_i32(&j["episode_number"])
        } else {
            None
        },
        child_count: json_i32(if kind == ItemKind::Season {
            &j["local_number_of_episodes"]
        } else {
            &j["local_number_of_seasons"]
        }),
        id,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn web_client_address_ending_in_v_reaches_the_api() {
        for address in ["http://nas:5666/v", "http://nas:5666/v/", "http://nas:5666"] {
            let c = FnosClient::new(address, "me", ClientIdentity::new("i", "TV", "1")).unwrap();
            assert_eq!(
                c.url("/v/api/v1/login", &[]).as_str(),
                "http://nas:5666/v/api/v1/login",
                "{address}"
            );
        }
    }

    #[test]
    fn signature_matches_the_web_client_formula() {
        let body = r#"{"a":1}"#;
        let got = authx(
            "/v/api/v1/login",
            Some(body),
            &[],
            123456,
            1_700_000_000_000,
        );
        let digest = md5_hex(body);
        let expected = md5_hex(&format!(
            "NDzZTVxnRKP8Z0jXg1VAMonaG8akvh_/v/api/v1/login_123456_1700000000000_{digest}_16CCEB3D-AB42-077D-36A1-F355324E4237"
        ));
        assert_eq!(
            got,
            format!("nonce=123456&timestamp=1700000000000&sign={expected}")
        );
        // GET: sorted, unencoded k=v pairs; nothing at all hashes the empty string.
        let q = [("q", "星际 穿越".to_owned()), ("a", "1".to_owned())];
        assert_eq!(payload_digest(None, &q), md5_hex("a=1&q=星际 穿越"));
        assert_eq!(
            payload_digest(None, &[]),
            "d41d8cd98f00b204e9800998ecf8427e"
        );
        assert!((100_000..1_000_000).contains(&nonce()));
    }
}
