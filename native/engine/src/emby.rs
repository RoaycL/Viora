//! Emby / Jellyfin client. Same requests and identity rules as the stable
//! app (lib/data/emby/emby_client.dart, lib/data/net/request_composer.dart);
//! paging completeness comes from `viora_core::catalog`.
mod trailers;

use crate::previews::{self, Bif, Previews, Tiles};
use crate::segments::{ServerChapter, ServerMarkers, ServerMediaSegment};
use std::collections::HashSet;
use std::sync::{Arc, Mutex};
use std::time::Duration;

use serde::Deserialize;
use serde_json::{json, Value};
use sha1::{Digest, Sha1};
use url::Url;
use viora_core::catalog;

use crate::index::{Collected, PageSink};
use crate::models::{
    Header, ItemKind, MediaItem, MediaLibrary, MediaSource, MediaStream, PlaybackInfo,
    PlaybackRequest, PublicInfo, ReportKind, ServerKind, Session, StreamKind, UserData, VideoRange,
};
use crate::net::{self, encode, json_str};
use crate::{ClientIdentity, Error};

const TICKS_PER_MS: i64 = 10_000;
/// Whole-library reads: Emby/Jellyfin rescan from the start for every StartIndex,
/// so 100-row pages made a 12k-title library 121 ever-slower requests.
const PAGE_LIMIT: i32 = catalog::MAX_PAGE_LIMIT;
/// 20 Mbit/s: 1080p H.264 on a home network.
const DEFAULT_TRANSCODE_BITRATE: i64 = 20_000_000;
const BASE_FIELDS: &str =
    "ProductionYear,PremiereDate,ProviderIds,Overview,Genres,CommunityRating,\
OfficialRating,DateCreated,DateLastMediaAdded,ChildCount,UserData,OriginalTitle,CriticRating";
const LIBRARY_TYPES: [Option<&str>; 6] = [
    None,
    Some("movies"),
    Some("tvshows"),
    Some("mixed"),
    Some("homevideos"),
    Some("boxsets"),
];

/// One server line (address) plus the account on it. Create a new client
/// whenever the line, account or identity changes; nothing is shared.
#[derive(Clone)]
pub struct EmbyClient {
    kind: ServerKind,
    base: Url,
    identity: ClientIdentity,
    username: String,
    device_id: String,
    /// Shared with clones (trickplay tiles): a fresh token reaches them too.
    session: Arc<Mutex<Option<Session>>>,
    /// Kept in memory only, to sign in again once when the token stops
    /// working (the stable app's 401 → login → retry).
    password: Arc<Mutex<Option<String>>>,
    /// One sign-in at a time: concurrent calls that all hit 401 must not
    /// each log in. Holds when the last automatic sign-in was tried.
    relogin: Arc<tokio::sync::Mutex<Option<std::time::Instant>>>,
    http: reqwest::Client,
}

impl EmbyClient {
    /// `address` is the user-entered line. Emby gets one `/emby` prefix,
    /// Jellyfin keeps its path. Credentials, query or fragment are refused.
    pub fn new(
        kind: ServerKind,
        address: &str,
        username: &str,
        identity: ClientIdentity,
    ) -> Result<Self, Error> {
        if !matches!(kind, ServerKind::Emby | ServerKind::Jellyfin) {
            return Err(Error::InvalidArgument(format!(
                "EmbyClient can't talk to {kind:?}"
            )));
        }
        let mut base = net::base_url(address)?;
        let mut path = base.path().trim_end_matches('/').to_owned();
        if kind == ServerKind::Emby && !path.to_ascii_lowercase().ends_with("/emby") {
            path.push_str("/emby");
        }
        base.set_path(&path);
        let device_id = device_id(kind, &base, username, &identity.install_id);
        let http = net::http_client(&identity, Duration::from_secs(20))?;
        Ok(Self {
            kind,
            base,
            identity,
            username: username.to_owned(),
            device_id,
            session: Arc::new(Mutex::new(None)),
            password: Arc::new(Mutex::new(None)),
            relogin: Arc::new(tokio::sync::Mutex::new(None)),
            http,
        })
    }

    /// Restore a session saved by the host (token from the credential store).
    pub fn with_session(mut self, user_id: &str, token: &str) -> Self {
        self.set_session(user_id, token);
        self
    }

    pub fn set_session(&mut self, user_id: &str, token: &str) {
        let mut session = self.session.lock().expect("lock");
        if session.as_ref().is_some_and(|s| s.user_id != user_id) {
            *self.password.lock().expect("lock") = None;
        }
        *session = Some(Session {
            user_id: user_id.to_owned(),
            token: token.to_owned(),
            device_id: self.device_id.clone(),
        });
    }

    pub fn session(&self) -> Option<Session> {
        self.session.lock().expect("lock").clone()
    }

    /// The password to sign in again with when a restored token stops working.
    pub fn remember_password(&self, password: &str) {
        *self.password.lock().expect("lock") = (!password.is_empty()).then(|| password.to_owned());
    }

    fn token(&self) -> Option<String> {
        self.session
            .lock()
            .expect("lock")
            .as_ref()
            .map(|s| s.token.clone())
    }

    pub fn device_id(&self) -> &str {
        &self.device_id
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

    /// `MediaBrowser Client="Viora", Device="…", DeviceId="…", Version="…"[, Token="…"]`
    fn authorization(&self, with_token: bool) -> String {
        let q = |v: &str| v.replace('"', "'");
        let mut parts = vec![
            format!("Client=\"{}\"", q(&self.identity.client_name)),
            format!("Device=\"{}\"", q(&self.identity.device_name)),
            format!("DeviceId=\"{}\"", q(&self.device_id)),
            format!("Version=\"{}\"", q(&self.identity.app_version)),
        ];
        if let (true, Some(token)) = (with_token, self.token()) {
            parts.push(format!("Token=\"{token}\""));
        }
        format!("MediaBrowser {}", parts.join(", "))
    }

    fn request(
        &self,
        method: reqwest::Method,
        url: Url,
        with_token: bool,
    ) -> reqwest::RequestBuilder {
        let header = match self.kind {
            ServerKind::Emby => "X-Emby-Authorization",
            _ => "Authorization",
        };
        let mut req = self
            .http
            .request(method, url)
            .header("Accept-Language", "zh-CN,zh;q=0.9")
            .header(header, self.authorization(with_token));
        if let (true, ServerKind::Emby, Some(token)) = (with_token, self.kind, self.token()) {
            req = req.header("X-Emby-Token", token);
        }
        req
    }

    pub(crate) fn provider(&self) -> &'static str {
        if self.kind == ServerKind::Emby {
            "emby"
        } else {
            "jellyfin"
        }
    }

    /// A 401/403 with a token signs in again once with the remembered
    /// password and repeats the request (the stable app's `_request`).
    async fn send(
        &self,
        method: reqwest::Method,
        path: &str,
        query: &[(&str, String)],
        body: Option<Value>,
        with_token: bool,
    ) -> Result<reqwest::Response, Error> {
        let token = with_token.then(|| self.token()).flatten();
        let first = self
            .send_once(method.clone(), path, query, body.clone(), with_token)
            .await;
        match (first, token) {
            // 401 only: a 403 is a permission (a hidden library, a disabled
            // feature), not an expired token, as in the stable app.
            (Err(Error::AuthRejected(e)), Some(token)) if e.contains("HTTP 401") => {
                if self.relogin(&token).await {
                    self.send_once(method, path, query, body, with_token).await
                } else {
                    Err(Error::AuthRejected(e))
                }
            }
            (other, _) => other,
        }
    }

    /// True when a newer token is in place: someone else's sign-in, or ours.
    /// The same user only (a different account must never slip in), at most
    /// once every 30 s so a revoked password can't turn into a login storm.
    async fn relogin(&self, failed: &str) -> bool {
        let Some(password) = self.password.lock().expect("lock").clone() else {
            return false;
        };
        let mut last = self.relogin.lock().await;
        let Some(current) = self.session() else {
            return false;
        };
        if current.token != failed {
            return true;
        }
        if last.is_some_and(|at| at.elapsed() < Duration::from_secs(30)) {
            return false;
        }
        *last = Some(std::time::Instant::now());
        let signed = match self.login_once(&password).await {
            Err(Error::AuthRejected(_)) if password.trim() != password => {
                self.login_once(password.trim()).await
            }
            other => other,
        };
        let ok = match signed {
            Ok(s) if s.user_id == current.user_id => {
                let mut session = self.session.lock().expect("lock");
                // An explicit login or restore meanwhile wins.
                if session.as_ref().is_some_and(|now| now.token == failed) {
                    *session = Some(s);
                }
                true
            }
            _ => false,
        };
        crate::log::emit(
            if ok {
                crate::log::Level::Info
            } else {
                crate::log::Level::Warn
            },
            &format!(
                "operation=signIn stage=relogin provider={} outcome={}",
                self.provider(),
                if ok { "ok" } else { "failed" }
            ),
        );
        ok
    }

    async fn send_once(
        &self,
        method: reqwest::Method,
        path: &str,
        query: &[(&str, String)],
        body: Option<Value>,
        with_token: bool,
    ) -> Result<reqwest::Response, Error> {
        // A bodiless POST still says Content-Length: 0; some servers and proxies
        // answer 411 Length Required otherwise.
        let empty_post = body.is_none() && method == reqwest::Method::POST;
        let mut req = self.request(method, self.url(path, query), with_token);
        if let Some(body) = body {
            req = req.json(&body);
        } else if empty_post {
            req = req.header(reqwest::header::CONTENT_LENGTH, "0");
        }
        net::send(self.provider(), req).await
    }

    /// JSON call decoded into `T`; a shape mismatch names the endpoint.
    async fn call<T: serde::de::DeserializeOwned>(
        &self,
        method: reqwest::Method,
        path: &str,
        query: &[(&str, String)],
        body: Option<Value>,
        with_token: bool,
    ) -> Result<T, Error> {
        let what = format!("{} {method} {path}", self.provider());
        let response = self.send(method, path, query, body, with_token).await?;
        let value = net::json(&what, response).await?;
        serde_json::from_value(value).map_err(|e| Error::InvalidResponse(format!("{what}: {e}")))
    }

    async fn get_json(&self, path: &str, query: &[(&str, String)]) -> Result<Value, Error> {
        self.call(reqwest::Method::GET, path, query, None, true)
            .await
    }

    fn user_id(&self) -> Result<String, Error> {
        self.session
            .lock()
            .expect("lock")
            .as_ref()
            .map(|s| s.user_id.clone())
            .ok_or(Error::NotSignedIn(String::new()))
    }

    /// Unauthenticated `/System/Info/Public`: confirms the line and server type.
    pub async fn public_info(&self) -> Result<PublicInfo, Error> {
        let raw: RawPublicInfo = self
            .call(
                reqwest::Method::GET,
                "/System/Info/Public",
                &[],
                None,
                false,
            )
            .await?;
        let id = raw
            .id
            .filter(|s| !s.is_empty())
            .ok_or(Error::InvalidResponse(String::new()))?;
        let jellyfin = raw
            .product_name
            .as_deref()
            .is_some_and(|p| p.to_ascii_lowercase().contains("jellyfin"));
        Ok(PublicInfo {
            server_id: id,
            server_name: raw.server_name.unwrap_or_default(),
            version: raw.version.unwrap_or_default(),
            kind: if jellyfin {
                ServerKind::Jellyfin
            } else {
                ServerKind::Emby
            },
        })
    }

    /// Password sign-in. TV on-screen keyboards sometimes add spaces around
    /// the password; a 401 with surrounding whitespace retries once trimmed.
    pub async fn login(&mut self, password: &str) -> Result<Session, Error> {
        let (result, used) = match self.login_once(password).await {
            Err(Error::AuthRejected(_)) if password.trim() != password => {
                (self.login_once(password.trim()).await, password.trim())
            }
            other => (other, password),
        };
        let session = result?;
        *self.session.lock().expect("lock") = Some(session.clone());
        self.remember_password(used);
        Ok(session)
    }

    async fn login_once(&self, password: &str) -> Result<Session, Error> {
        let body = json!({ "Username": self.username, "Pw": password });
        // Straight to send_once: a sign-in never signs in again itself.
        let what = format!("{} POST /Users/AuthenticateByName", self.provider());
        let response = self
            .send_once(
                reqwest::Method::POST,
                "/Users/AuthenticateByName",
                &[],
                Some(body),
                false,
            )
            .await?;
        let raw: RawAuth = serde_json::from_value(net::json(&what, response).await?)
            .map_err(|e| Error::InvalidResponse(format!("{what}: {e}")))?;
        match (raw.access_token, raw.user.and_then(|u| u.id)) {
            (Some(token), Some(user_id)) if !token.is_empty() && !user_id.is_empty() => {
                Ok(Session {
                    user_id,
                    token,
                    device_id: self.device_id.clone(),
                })
            }
            _ => Err(Error::InvalidResponse(String::new())),
        }
    }

    fn fields(&self) -> String {
        match self.kind {
            // Emby 4.8+ omits last-played data unless asked.
            ServerKind::Emby => format!("{BASE_FIELDS},UserDataPlayCount,UserDataLastPlayedDate"),
            _ => BASE_FIELDS.to_owned(),
        }
    }

    /// Video libraries only (music, books, live TV are left out).
    pub async fn libraries(&self) -> Result<Vec<MediaLibrary>, Error> {
        let path = format!("/Users/{}/Views", encode(&self.user_id()?));
        let data: RawPage<RawView> = self
            .call(reqwest::Method::GET, &path, &[], None, true)
            .await?;
        let invalid = |why| Error::InvalidResponse(format!("{} Views: {why}", self.provider()));
        let items = data.items.ok_or_else(|| invalid("missing Items"))?;
        if data
            .total_record_count
            .is_some_and(|n| usize::try_from(n) != Ok(items.len()))
        {
            return Err(invalid("TotalRecordCount disagrees with Items"));
        }
        items
            .into_iter()
            .filter(|v| LIBRARY_TYPES.contains(&v.collection_type.as_deref()))
            .map(|v| {
                Ok(MediaLibrary {
                    id: v
                        .id
                        .filter(|s| !s.trim().is_empty())
                        .ok_or_else(|| invalid("video library missing Id"))?,
                    name: v.name.unwrap_or_default(),
                    collection_type: v.collection_type,
                    primary_image_tag: v.image_tags.and_then(|t| t.primary),
                })
            })
            .collect()
    }

    fn image_query() -> [(&'static str, String); 2] {
        [
            ("EnableImageTypes", "Primary,Backdrop,Thumb,Logo".to_owned()),
            ("ImageTypeLimit", "1".to_owned()),
        ]
    }

    async fn item_list(
        &self,
        path: &str,
        query: &[(&str, String)],
    ) -> Result<(Vec<MediaItem>, Option<i32>), Error> {
        let page: RawPage<RawItem> = serde_json::from_value(self.get_json(path, query).await?)
            .map_err(|_| Error::InvalidResponse(String::new()))?;
        let items = parse_items(page.items.ok_or(Error::InvalidResponse(String::new()))?)?;
        Ok((items, page.total_record_count))
    }

    /// Continue Watching (one bounded page). Empty with a positive total is
    /// an incomplete response, not "nothing to continue".
    pub async fn resume(&self, limit: i32) -> Result<Vec<MediaItem>, Error> {
        let path = format!("/Users/{}/Items/Resume", encode(&self.user_id()?));
        let mut query = vec![
            ("Limit", limit.clamp(1, 100).to_string()),
            ("MediaTypes", "Video".to_owned()),
            ("Fields", self.fields()),
        ];
        query.extend(Self::image_query());
        let (items, total) = self.item_list(&path, &query).await?;
        if items.is_empty() && total.unwrap_or(0) > 0 {
            return Err(Error::InvalidResponse(String::new()));
        }
        Ok(items)
    }

    /// 「最近看过」: watched films and episodes, last played first (one page).
    pub async fn recently_played(&self, limit: i32) -> Result<Vec<MediaItem>, Error> {
        let path = format!("/Users/{}/Items", encode(&self.user_id()?));
        let mut query = vec![
            ("Recursive", "true".to_owned()),
            ("IncludeItemTypes", "Movie,Episode".to_owned()),
            ("Filters", "IsPlayed".to_owned()),
            ("SortBy", "DatePlayed".to_owned()),
            ("SortOrder", "Descending".to_owned()),
            ("Limit", limit.clamp(1, 200).to_string()),
            ("Fields", self.fields()),
        ];
        query.extend(Self::image_query());
        let (items, total) = self.item_list(&path, &query).await?;
        if items.is_empty() && total.unwrap_or(0) > 0 {
            return Err(Error::InvalidResponse(String::new()));
        }
        Ok(items)
    }

    /// Films and series whose name the server finds for `term`.
    pub async fn search(&self, term: &str, limit: i32) -> Result<Vec<MediaItem>, Error> {
        self.search_items("SearchTerm", term, limit).await
    }

    // Emby ItemsService.GetUsersByUseridItems accepts a comma-separated list
    // of provider.id pairs. A compatible server may ignore the parameter;
    // the caller must verify strong IDs in each returned row.
    pub(crate) async fn search_provider_ids(&self, ids: &str) -> Result<Vec<MediaItem>, Error> {
        self.search_items("AnyProviderIdEquals", ids, 20).await
    }

    async fn search_items(
        &self,
        filter: &str,
        value: &str,
        limit: i32,
    ) -> Result<Vec<MediaItem>, Error> {
        let path = format!("/Users/{}/Items", encode(&self.user_id()?));
        let mut query = vec![
            ("Recursive", "true".to_owned()),
            ("IncludeItemTypes", "Movie,Series".to_owned()),
            (filter, value.to_owned()),
            ("Limit", limit.clamp(1, 200).to_string()),
            ("Fields", self.fields()),
        ];
        query.extend(Self::image_query());
        Ok(self.item_list(&path, &query).await?.0)
    }

    /// Every favorite film and series, complete or an error: a list cut
    /// short (total changed, a repeated item) must not replace a good one.
    pub async fn favorites(&self) -> Result<Vec<MediaItem>, Error> {
        self.all_items(
            vec![
                ("Filters", "IsFavorite".into()),
                ("SortBy", "SortName".into()),
                ("SortOrder", "Ascending".into()),
            ],
            200,
        )
        .await
    }

    /// Recently added, optionally within one library.
    pub async fn latest(
        &self,
        library_id: Option<&str>,
        limit: i32,
    ) -> Result<Vec<MediaItem>, Error> {
        let path = format!("/Users/{}/Items/Latest", encode(&self.user_id()?));
        let mut query = vec![
            ("Limit", limit.clamp(1, 100).to_string()),
            ("Fields", self.fields()),
        ];
        if let Some(id) = library_id {
            query.push(("ParentId", id.to_owned()));
        }
        query.extend(Self::image_query());
        let rows: Vec<RawItem> = serde_json::from_value(self.get_json(&path, &query).await?)
            .map_err(|_| Error::InvalidResponse(String::new()))?;
        parse_items(rows)
    }

    /// One item. Some servers fail the single-item endpoint (5xx or slow,
    /// e.g. scanning extras on a network mount) while the list endpoint
    /// returns the same row, so a server-side failure retries by id.
    pub async fn item(&self, id: &str) -> Result<MediaItem, Error> {
        let path = format!("/Users/{}/Items/{}", encode(&self.user_id()?), encode(id));
        let query = [("Fields", self.fields())];
        let first = match self.get_json(&path, &query).await {
            Ok(v) => {
                let raw: RawItem =
                    serde_json::from_value(v).map_err(|_| Error::InvalidResponse(String::new()))?;
                return parse_item(raw).ok_or(Error::InvalidResponse(String::new()));
            }
            Err(e @ (Error::ServerError(_) | Error::Timeout(_) | Error::Transport(_))) => e,
            Err(e) => return Err(e),
        };
        let path = format!("/Users/{}/Items", encode(&self.user_id()?));
        match self
            .item_list(&path, &[("Ids", id.to_owned()), ("Fields", self.fields())])
            .await
        {
            Ok((items, _)) => items.into_iter().find(|i| i.id == id).ok_or(first),
            Err(_) => Err(first),
        }
    }

    /// Intro/credits markers: chapters (Emby 4.8+ marks IntroStart /
    /// IntroEnd / CreditsStart on them) and, on Jellyfin 10.10+, media
    /// segments (older Jellyfin answers 404/400: none).
    pub async fn markers(&self, id: &str) -> Result<ServerMarkers, Error> {
        let segments = async {
            if self.kind != ServerKind::Jellyfin {
                return Ok(Vec::new());
            }
            match self
                .get_json(&format!("/MediaSegments/{}", encode(id)), &[])
                .await
            {
                Ok(v) => Ok(v["Items"]
                    .as_array()
                    .map(Vec::as_slice)
                    .unwrap_or_default()
                    .iter()
                    .map(|s| ServerMediaSegment {
                        kind: s["Type"].as_str().unwrap_or_default().to_owned(),
                        start_ms: ticks_to_ms(s["StartTicks"].as_f64()).unwrap_or(0),
                        end_ms: ticks_to_ms(s["EndTicks"].as_f64()).unwrap_or(0),
                    })
                    .collect()),
                Err(Error::ItemUnavailable(_) | Error::InvalidArgument(_)) => Ok(Vec::new()),
                Err(e) => Err(e),
            }
        };
        let (chapters, media_segments) = tokio::join!(self.chapters(id), segments);
        Ok(ServerMarkers {
            media_segments: media_segments?,
            chapters: chapters?,
        })
    }

    pub async fn chapters(&self, id: &str) -> Result<Vec<ServerChapter>, Error> {
        let path = format!("/Users/{}/Items/{}", encode(&self.user_id()?), encode(id));
        let item = self
            .get_json(&path, &[("Fields", "Chapters".to_owned())])
            .await?;
        Ok(item["Chapters"]
            .as_array()
            .map(Vec::as_slice)
            .unwrap_or_default()
            .iter()
            .map(|c| ServerChapter {
                name: c["Name"].as_str().unwrap_or_default().to_owned(),
                start_ms: ticks_to_ms(c["StartPositionTicks"].as_f64()).unwrap_or(0),
                marker: c["MarkerType"].as_str().map(str::to_owned),
            })
            .collect())
    }

    /// Seek-bar pictures of one file; None when the server made none.
    pub async fn previews(&self, id: &str, source_id: &str) -> Result<Option<Previews>, Error> {
        if self.kind == ServerKind::Jellyfin {
            let path = format!("/Users/{}/Items/{}", encode(&self.user_id()?), encode(id));
            let item = self
                .get_json(&path, &[("Fields", "Trickplay".to_owned())])
                .await?;
            return Ok(Tiles::parse(&item["Trickplay"], source_id)
                .map(|tiles| Previews::tiles(self.clone(), id, source_id, tiles)));
        }
        let url = self.url(
            &format!("/Videos/{}/index.bif", encode(id)),
            &[
                ("Width", "320".to_owned()),
                ("MediaSourceId", source_id.to_owned()),
            ],
        );
        let request = self
            .request(reqwest::Method::GET, url, true)
            .timeout(previews::BIF_TIMEOUT);
        match net::send(self.provider(), request).await {
            Ok(r) => Ok(
                Bif::parse(net::bytes("emby previews", r, previews::MAX_BYTES).await?)
                    .map(Previews::bif),
            ),
            Err(Error::ItemUnavailable(_)) => Ok(None),
            Err(e) => Err(e),
        }
    }

    /// One JPEG of Jellyfin's trickplay pictures.
    pub(crate) async fn preview_sheet(
        &self,
        id: &str,
        source_id: &str,
        width: u32,
        sheet: u32,
    ) -> Result<Vec<u8>, Error> {
        let path = format!("/Videos/{}/Trickplay/{width}/{sheet}.jpg", encode(id));
        let query = [("MediaSourceId", source_id.to_owned())];
        let response = self
            .send(reqwest::Method::GET, &path, &query, None, true)
            .await?;
        net::bytes("jellyfin previews", response, previews::MAX_BYTES).await
    }

    pub async fn seasons(&self, series_id: &str) -> Result<Vec<MediaItem>, Error> {
        let path = format!("/Shows/{}/Seasons", encode(series_id));
        let query = [
            ("UserId", self.user_id()?.to_owned()),
            ("Fields", self.fields()),
        ];
        Ok(self.item_list(&path, &query).await?.0)
    }

    pub async fn episodes(
        &self,
        series_id: &str,
        season_id: Option<&str>,
    ) -> Result<Vec<MediaItem>, Error> {
        let path = format!("/Shows/{}/Episodes", encode(series_id));
        let mut query = vec![
            ("UserId", self.user_id()?.to_owned()),
            ("Fields", self.fields()),
        ];
        if let Some(id) = season_id {
            query.push(("SeasonId", id.to_owned()));
        }
        query.extend(Self::image_query());
        // Keep the original unbounded request for servers that return every
        // episode (including >1000) and omit TotalRecordCount. If a server
        // caps that response, never publish a partial list as a full season.
        let mut out = Vec::new();
        let mut seen = HashSet::new();
        let mut expected = -1;
        let mut offset = 0;
        loop {
            let page: RawPage<RawItem> = self
                .call(reqwest::Method::GET, &path, &query, None, true)
                .await?;
            let total = page.total_record_count;
            let count = page.items.as_ref().map_or(-1, |rows| rows.len() as i32);
            let invalid = |reason: &str| {
                Error::InvalidResponse(format!(
                    "{} Episodes offset={offset} count={count} total={total:?} expected={expected} reason={reason}",
                    self.provider()
                ))
            };
            if page.start_index.is_some_and(|start| start != offset) {
                return Err(invalid("wrong_offset"));
            }
            let rows = page.items.ok_or_else(|| invalid("missing_items"))?;
            if offset == 0 && total.is_none_or(|n| n == count) {
                return parse_items(rows);
            }
            let total = total.ok_or_else(|| invalid("missing_total"))?;
            let next = catalog::next_page_sized(200, offset, expected, total, count, PAGE_LIMIT)
                .map_err(|_| invalid("incomplete_page"))?;
            for item in parse_items(rows)? {
                if !seen.insert(item.id.clone()) {
                    return Err(invalid("duplicate_id"));
                }
                out.push(item);
            }
            let Some(start) = next else { return Ok(out) };
            if offset == 0 {
                query.push(("Limit", PAGE_LIMIT.to_string()));
            } else {
                query.pop();
            }
            expected = total;
            offset = start;
            query.push(("StartIndex", start.to_string()));
        }
    }

    /// The episode to continue a series with, if any.
    pub async fn next_up(&self, series_id: &str) -> Result<Option<MediaItem>, Error> {
        let query = [
            ("UserId", self.user_id()?.to_owned()),
            ("SeriesId", series_id.to_owned()),
            ("Fields", self.fields()),
        ];
        Ok(self
            .item_list("/Shows/NextUp", &query)
            .await?
            .0
            .into_iter()
            .next())
    }

    pub(crate) async fn versions_of(
        &self,
        ids: &[String],
    ) -> Result<(Vec<MediaItem>, Vec<MediaSource>), Error> {
        let path = format!("/Users/{}/Items", encode(&self.user_id()?));
        let query = [
            ("Ids", ids.join(",")),
            ("Fields", "MediaSources,MediaStreams,OfficialRating".into()),
        ];
        let page: RawPage<RawVersions> = self
            .call(reqwest::Method::GET, &path, &query, None, true)
            .await?;
        let rows = page.items.ok_or(Error::InvalidResponse(String::new()))?;
        Ok(parse_versions(ids, rows))
    }

    /// `is_playback`: true when actually starting playback (the server
    /// prepares a session); false to list versions on a detail page.
    pub async fn playback_info(
        &self,
        item_id: &str,
        is_playback: bool,
    ) -> Result<PlaybackInfo, Error> {
        let user = self.user_id()?.to_owned();
        let path = format!("/Items/{}/PlaybackInfo", encode(item_id));
        let query = [
            ("UserId", user.clone()),
            ("IsPlayback", is_playback.to_string()),
            ("AutoOpenLiveStream", is_playback.to_string()),
        ];
        let body = Some(json!({ "UserId": user }));
        let raw: RawPlaybackInfo = self
            .call(reqwest::Method::POST, &path, &query, body, true)
            .await?;
        // A missing MediaSources array is not an item with no versions.
        let sources = raw
            .media_sources
            .ok_or(Error::InvalidResponse(String::new()))?;
        let sources = sources
            .into_iter()
            .map(|s| parse_source(item_id, s))
            .collect::<Option<Vec<_>>>()
            .ok_or(Error::InvalidResponse(String::new()))?;
        Ok(PlaybackInfo {
            sources,
            play_session_id: raw.play_session_id,
        })
    }

    fn stream_headers(&self) -> Vec<Header> {
        vec![
            Header {
                name: "User-Agent".into(),
                value: self.identity.user_agent.clone(),
            },
            Header {
                name: "Accept-Language".into(),
                value: "zh-CN,zh;q=0.9".into(),
            },
        ]
    }

    /// The token for URLs a player fetches. Jellyfin 10.11+ turns the legacy
    /// `api_key` off by default and answers 401; `ApiKey` is the current name,
    /// and older servers only know `api_key`, so Jellyfin gets both.
    fn push_token(&self, query: &mut Vec<(&'static str, String)>, token: &str) {
        query.push(("api_key", token.to_owned()));
        if self.kind == ServerKind::Jellyfin {
            query.push(("ApiKey", token.to_owned()));
        }
    }

    /// Server-side transcode to HLS H.264/AAC stereo, for files the device
    /// cannot decode. `max_bitrate` caps the video; the server picks below it.
    /// Ending playback with a Stopped report lets the server stop the encode.
    pub fn transcode_request(
        &self,
        source: &MediaSource,
        play_session_id: Option<&str>,
        max_bitrate: Option<i64>,
        start_ms: i64,
    ) -> Result<PlaybackRequest, Error> {
        let token = &self.token().ok_or(Error::NotSignedIn(String::new()))?;
        let mut query = vec![
            ("MediaSourceId", source.id.clone()),
            ("DeviceId", self.device_id.clone()),
            ("VideoCodec", "h264".to_owned()),
            ("AudioCodec", "aac".to_owned()),
            ("TranscodingMaxAudioChannels", "2".to_owned()),
            ("SegmentContainer", "ts".to_owned()),
            ("MinSegments", "1".to_owned()),
            ("BreakOnNonKeyFrames", "True".to_owned()),
            (
                "MaxStreamingBitrate",
                max_bitrate.unwrap_or(DEFAULT_TRANSCODE_BITRATE).to_string(),
            ),
        ];
        let ticks = emby_ticks("start_ms", start_ms)?;
        if ticks > 0 {
            query.push(("StartTimeTicks", ticks.to_string()));
        }
        if let Some(id) = play_session_id {
            query.push(("PlaySessionId", id.to_owned()));
        }
        self.push_token(&mut query, token);
        let url = self.url(
            &format!("/Videos/{}/master.m3u8", encode(&source.item_id)),
            &query,
        );
        Ok(PlaybackRequest {
            url: url.into(),
            headers: self.stream_headers(),
        })
    }

    /// Direct play (Static=true, no transcoding). The token rides in the
    /// URL, never in headers.
    pub fn stream_request(
        &self,
        source: &MediaSource,
        play_session_id: Option<&str>,
    ) -> Result<PlaybackRequest, Error> {
        let token = &self.token().ok_or(Error::NotSignedIn(String::new()))?;
        let container = source
            .container
            .split(',')
            .next()
            .unwrap_or_default()
            .trim();
        let file = if container.is_empty() {
            "stream".to_owned()
        } else {
            format!("stream.{container}")
        };
        let mut query = vec![
            ("Static", "true".to_owned()),
            ("MediaSourceId", source.id.clone()),
            ("DeviceId", self.device_id.clone()),
        ];
        if let Some(id) = play_session_id {
            query.push(("PlaySessionId", id.to_owned()));
        }
        self.push_token(&mut query, token);
        let url = self.url(
            &format!("/Videos/{}/{file}", encode(&source.item_id)),
            &query,
        );
        Ok(PlaybackRequest {
            url: url.into(),
            headers: self.stream_headers(),
        })
    }

    /// The poster (Primary image) scaled by the server to `max_width`; None
    /// without an image. Emby / Jellyfin serve images without a token.
    pub fn image_request(&self, item: &MediaItem, max_width: u32) -> Option<PlaybackRequest> {
        self.image(
            item,
            item.primary_image_tag.as_deref(),
            "Primary",
            max_width,
        )
    }

    /// The first backdrop (wide fan art), scaled to `max_width`; None without one.
    pub fn backdrop_request(&self, item: &MediaItem, max_width: u32) -> Option<PlaybackRequest> {
        self.image(
            item,
            item.backdrop_image_tag.as_deref(),
            "Backdrop/0",
            max_width,
        )
    }

    /// The title as a transparent picture; None without one.
    pub fn logo_request(&self, item: &MediaItem, max_width: u32) -> Option<PlaybackRequest> {
        self.image(item, item.logo_image_tag.as_deref(), "Logo", max_width)
    }

    /// The signed-in user's picture; the server answers 404 when there is none.
    pub fn avatar_request(&self, max_width: u32) -> Option<PlaybackRequest> {
        let user = self.user_id().ok()?;
        let url = self.url(
            &format!("/Users/{}/Images/Primary", encode(&user)),
            &[
                ("maxWidth", max_width.clamp(64, 1920).to_string()),
                ("quality", "90".to_owned()),
            ],
        );
        Some(PlaybackRequest {
            url: url.into(),
            headers: self.stream_headers(),
        })
    }

    fn image(
        &self,
        item: &MediaItem,
        tag: Option<&str>,
        role: &str,
        max_width: u32,
    ) -> Option<PlaybackRequest> {
        let tag = tag.filter(|t| !t.is_empty())?;
        let url = self.url(
            &format!("/Items/{}/Images/{role}", encode(&item.id)),
            &[
                ("tag", tag.to_owned()),
                ("maxWidth", max_width.clamp(64, 1920).to_string()),
                ("quality", "90".to_owned()),
            ],
        );
        Some(PlaybackRequest {
            url: url.into(),
            headers: self.stream_headers(),
        })
    }

    /// External subtitle URL. api_key is added only for this server's own
    /// origin, never for a delivery URL on another host.
    pub fn subtitle_request(
        &self,
        source: &MediaSource,
        stream: &MediaStream,
    ) -> Option<PlaybackRequest> {
        let delivery = match stream.delivery_url.as_deref().filter(|d| !d.is_empty()) {
            Some(d) => d.to_owned(),
            None if stream.is_external => {
                let ext = match stream
                    .codec
                    .as_deref()
                    .unwrap_or_default()
                    .to_ascii_lowercase()
                    .as_str()
                {
                    "" | "subrip" => "srt".to_owned(),
                    c => c.to_owned(),
                };
                format!(
                    "/Videos/{}/{}/Subtitles/{}/Stream.{ext}",
                    encode(&source.item_id),
                    encode(&source.id),
                    stream.index
                )
            }
            None => return None,
        };
        let mut url = if delivery.starts_with("http://") || delivery.starts_with("https://") {
            Url::parse(&delivery).ok()?
        } else {
            self.on_api_base(&delivery)?
        };
        let own = url.host_str().map(str::to_ascii_lowercase)
            == self.base.host_str().map(str::to_ascii_lowercase)
            && url.port_or_known_default() == self.base.port_or_known_default()
            && url.scheme() == self.base.scheme();
        if let (true, Some(session)) = (own, self.session()) {
            if !url
                .query_pairs()
                .any(|(k, _)| k.eq_ignore_ascii_case("api_key"))
            {
                url.query_pairs_mut().append_pair("api_key", &session.token);
                if self.kind == ServerKind::Jellyfin {
                    url.query_pairs_mut().append_pair("ApiKey", &session.token);
                }
            }
        }
        Some(PlaybackRequest {
            url: url.into(),
            headers: self.stream_headers(),
        })
    }

    /// Joins a server-relative path; a path that already carries the API
    /// prefix (e.g. `/emby/Videos/…`) is not prefixed twice.
    fn on_api_base(&self, relative: &str) -> Option<Url> {
        let (path, query) = relative.split_once('?').unwrap_or((relative, ""));
        let path = if path.starts_with('/') {
            path.to_owned()
        } else {
            format!("/{path}")
        };
        let prefix = self.base.path().trim_end_matches('/');
        let lower = path.to_ascii_lowercase();
        let lp = prefix.to_ascii_lowercase();
        let has_prefix = !lp.is_empty() && (lower == lp || lower.starts_with(&format!("{lp}/")));
        let mut url = self.base.clone();
        url.set_path(&if has_prefix {
            path
        } else {
            format!("{prefix}{path}")
        });
        url.set_query((!query.is_empty()).then_some(query));
        Some(url)
    }

    /// Playback start / periodic progress / stop. An Err means the server
    /// did not confirm: keep a stop in the pending queue and resend later.
    pub async fn report(
        &self,
        kind: ReportKind,
        source: &MediaSource,
        position_ms: i64,
        play_session_id: Option<&str>,
        paused: bool,
    ) -> Result<(), Error> {
        let ticks = emby_ticks("position_ms", position_ms)?;
        let (path, event) = match kind {
            ReportKind::Start => ("/Sessions/Playing", None),
            ReportKind::Progress => ("/Sessions/Playing/Progress", Some("TimeUpdate")),
            ReportKind::Stopped => ("/Sessions/Playing/Stopped", None),
        };
        let mut body = json!({
            "ItemId": source.item_id,
            "MediaSourceId": source.id,
            "PositionTicks": ticks,
            "CanSeek": true,
            "IsPaused": paused,
            "PlayMethod": "DirectPlay",
        });
        if let Some(id) = play_session_id {
            body["PlaySessionId"] = json!(id);
        }
        if let Some(e) = event {
            body["EventName"] = json!(e);
        }
        self.user_id()?;
        self.send(reqwest::Method::POST, path, &[], Some(body), true)
            .await
            .map(drop)
    }

    pub async fn set_played(&self, item_id: &str, played: bool) -> Result<(), Error> {
        let path = format!(
            "/Users/{}/PlayedItems/{}",
            encode(&self.user_id()?),
            encode(item_id)
        );
        let method = if played {
            reqwest::Method::POST
        } else {
            reqwest::Method::DELETE
        };
        self.send(method, &path, &[], None, true).await.map(drop)
    }

    pub async fn set_favorite(&self, item_id: &str, favorite: bool) -> Result<(), Error> {
        let path = format!(
            "/Users/{}/FavoriteItems/{}",
            encode(&self.user_id()?),
            encode(item_id)
        );
        let method = if favorite {
            reqwest::Method::POST
        } else {
            reqwest::Method::DELETE
        };
        self.send(method, &path, &[], None, true).await.map(drop)
    }

    /// The server's own subtitle plugins (e.g. OpenSubtitles); `language`
    /// is a three-letter code (chi / eng). Most downloaded first.
    pub async fn search_subtitles(
        &self,
        item_id: &str,
        language: &str,
    ) -> Result<Vec<crate::models::RemoteSubtitle>, Error> {
        let path = format!(
            "/Items/{}/RemoteSearch/Subtitles/{}",
            encode(item_id),
            encode(language)
        );
        let j = self.get_json(&path, &[]).await?;
        let mut out: Vec<crate::models::RemoteSubtitle> = j
            .as_array()
            .map(|a| {
                a.iter()
                    .filter_map(|r| {
                        Some(crate::models::RemoteSubtitle {
                            id: json_str(&r["Id"])?,
                            name: json_str(&r["Name"]).unwrap_or_default(),
                            provider: json_str(&r["ProviderName"]).unwrap_or_default(),
                            format: json_str(&r["Format"]),
                            language: json_str(&r["ThreeLetterISOLanguageName"])
                                .or_else(|| json_str(&r["Language"])),
                            downloads: r["DownloadCount"].as_i64(),
                            rating: r["CommunityRating"].as_f64(),
                        })
                    })
                    .collect()
            })
            .unwrap_or_default();
        out.sort_by_key(|r| std::cmp::Reverse(r.downloads.unwrap_or(0)));
        Ok(out)
    }

    /// The server saves it next to the video; it then shows up as an
    /// external subtitle in the next playback info.
    pub async fn download_subtitle(&self, item_id: &str, subtitle_id: &str) -> Result<(), Error> {
        let path = format!(
            "/Items/{}/RemoteSearch/Subtitles/{}",
            encode(item_id),
            encode(subtitle_id)
        );
        self.send(reqwest::Method::POST, &path, &[], None, true)
            .await
            .map(drop)
    }

    pub(crate) async fn library_page(
        &self,
        library: &MediaLibrary,
        sort: crate::library::LibrarySort,
        start: i32,
        limit: i32,
    ) -> Result<(Vec<MediaItem>, i32), Error> {
        let path = format!("/Users/{}/Items", encode(&self.user_id()?));
        let (field, order) = sort.emby();
        let mut query = vec![
            ("ParentId", library.id.clone()),
            ("Recursive", "true".into()),
            ("IncludeItemTypes", "Movie,Series".into()),
            ("EnableTotalRecordCount", "true".into()),
            ("SortBy", field.into()),
            ("SortOrder", order.into()),
            ("StartIndex", start.to_string()),
            ("Limit", limit.to_string()),
            ("Fields", self.fields()),
        ];
        query.extend(Self::image_query());
        let page: RawPage<RawItem> = self
            .call(reqwest::Method::GET, &path, &query, None, true)
            .await?;
        let invalid =
            || Error::InvalidResponse("library: missing page data or wrong offset".into());
        if page.start_index.is_some_and(|n| n != start) {
            return Err(invalid());
        }
        Ok((
            parse_items(page.items.ok_or_else(invalid)?)?,
            page.total_record_count.ok_or_else(invalid)?,
        ))
    }

    /// Titles a server may add while one catalog read pages through it. A
    /// total that keeps climbing past this is not a scan settling down.
    pub(crate) const MAX_GROWTH: i32 = 1000;

    pub async fn library_items(&self, library_id: &str) -> Result<Vec<MediaItem>, Error> {
        let mut out = Collected::default();
        self.stream_library(library_id, &mut |page| out.push(page))
            .await?;
        Ok(out.items)
    }

    /// The index sync: one library, page by page.
    pub(crate) async fn stream_library(
        &self,
        library_id: &str,
        sink: &mut PageSink<'_>,
    ) -> Result<(), Error> {
        self.catalog(vec![("ParentId", library_id.to_owned())], sink)
            .await
    }

    /// Films and series saved since `since_ms`, across the account.
    pub async fn changed_since(&self, since_ms: i64) -> Result<Vec<MediaItem>, Error> {
        let mut out = Collected::default();
        self.stream_changed_since(since_ms, &mut |page| out.push(page))
            .await?;
        Ok(out.items)
    }

    pub(crate) async fn stream_changed_since(
        &self,
        since_ms: i64,
        sink: &mut PageSink<'_>,
    ) -> Result<(), Error> {
        self.catalog(
            vec![("MinDateLastSaved", crate::time::format_iso_ms(since_ms))],
            sink,
        )
        .await
    }

    async fn catalog(
        &self,
        mut query: Vec<(&str, String)>,
        sink: &mut PageSink<'_>,
    ) -> Result<(), Error> {
        query.extend([
            ("SortBy", "DateCreated,SortName".into()),
            ("SortOrder", "Descending".into()),
        ]);
        self.stream_items(query, PAGE_LIMIT, sink).await
    }

    async fn all_items(
        &self,
        query: Vec<(&str, String)>,
        limit: i32,
    ) -> Result<Vec<MediaItem>, Error> {
        let mut out = Collected::default();
        self.stream_items(query, limit, &mut |page| out.push(page))
            .await?;
        Ok(out.items)
    }

    /// The index and favorites both replace complete snapshots. A short page is
    /// fine, a shifted, truncated or overfull result must never be published.
    /// Each page reaches `sink` only after it passed every check.
    const INDEX_PAGE: i32 = 200;
    const INDEX_PAGE_MIN: i32 = 50;

    async fn stream_items(
        &self,
        mut query: Vec<(&str, String)>,
        limit: i32,
        sink: &mut PageSink<'_>,
    ) -> Result<(), Error> {
        let path = format!("/Users/{}/Items", encode(&self.user_id()?));
        query.extend([
            ("Recursive", "true".into()),
            ("IncludeItemTypes", "Movie,Series".into()),
            ("EnableTotalRecordCount", "true".into()),
            ("Fields", self.fields()),
        ]);
        query.extend(Self::image_query());
        let mut delivered = 0usize;
        let mut seen = HashSet::new();
        let favorites = query
            .iter()
            .any(|(k, v)| *k == "Filters" && v == "IsFavorite");
        let incremental = query.iter().any(|(k, _)| *k == "MinDateLastSaved");
        let max_rows = if favorites {
            catalog::MAX_ROWS
        } else {
            catalog::MAX_LIBRARY_ROWS
        };
        let (mut offset, mut expected) = (0, -1);
        let (mut repeated, mut grown_by) = (0u32, 0i32);
        // Index sync pages like the stable app: 200 rows, a pause between
        // pages, and half as many rows (down to 50) when the server answers
        // 5xx or times out, retried from the same place.
        let indexing = crate::index_gate::is_syncing() && !favorites;
        let mut limit = if indexing {
            limit.min(Self::INDEX_PAGE)
        } else {
            limit
        };
        loop {
            if offset > 0 {
                crate::index_gate::between_pages().await;
            }
            query.push(("Limit", limit.to_string()));
            query.push(("StartIndex", offset.to_string()));
            let page = self
                .call::<RawPage<RawItem>>(reqwest::Method::GET, &path, &query, None, true)
                .await;
            query.pop();
            query.pop();
            if indexing
                && limit > Self::INDEX_PAGE_MIN
                && matches!(page, Err(Error::ServerError(_) | Error::Timeout(_)))
            {
                limit = (limit / 2).max(Self::INDEX_PAGE_MIN);
                crate::log::emit(
                    crate::log::Level::Warn,
                    &format!(
                        "{} Items stage=page offset={offset} reason=overloaded nextLimit={limit}",
                        self.provider()
                    ),
                );
                tokio::time::sleep(crate::index_gate::PAGE_PAUSE * 3).await;
                continue;
            }
            let raw = page.as_ref().ok();
            let total = raw.and_then(|p| p.total_record_count);
            let count = raw.and_then(|p| p.items.as_ref()).map(Vec::len);
            // Only log numeric shape and internal reason codes. Never include
            // the URL, account, library, item ids or untrusted response text.
            let invalid = |reason: &str| {
                let mut detail = format!(
                    "{} Items stage=page offset={offset} total={} count={} limit={limit} max={max_rows} reason={reason}",
                    self.provider(),
                    total.map_or_else(|| "missing".into(), |n| n.to_string()),
                    count.map_or_else(|| "missing".into(), |n| n.to_string()),
                );
                if expected >= 0 {
                    detail.push_str(&format!(" expected={expected}"));
                }
                crate::log::emit(crate::log::Level::Warn, &detail);
                Error::InvalidResponse(detail)
            };
            let page = page.map_err(|e| match e {
                Error::InvalidResponse(_) => invalid("malformed_page"),
                other => other,
            })?;
            if page.start_index.is_some_and(|start| start != offset) {
                return Err(invalid("wrong_offset"));
            }
            let rows = page.items.ok_or_else(|| invalid("missing_items"))?;
            let count = i32::try_from(rows.len()).unwrap_or(i32::MAX);
            let next = match total {
                Some(total) => {
                    // Results are newest first, so a title the server adds while
                    // we page (a library scan, a metadata save) lands in front and
                    // only pushes rows down: the next page repeats the last row,
                    // which is skipped below, and nothing is missed. A shrinking
                    // total pulls rows up past us and still fails.
                    let grew = expected >= 0
                        && total > expected
                        && grown_by + (total - expected) <= Self::MAX_GROWTH;
                    let known = if grew { total } else { expected };
                    let checked = if favorites {
                        catalog::next_page_sized(200, offset, known, total, count, limit)
                    } else {
                        catalog::next_library_page(offset, known, total, count)
                    };
                    checked.map_err(|_| {
                        invalid(match total {
                            t if t < 0 => "invalid_total",
                            t if t > max_rows => "total_exceeds_limit",
                            t if expected >= 0 && expected != t => "total_changed",
                            _ => "invalid_count",
                        })
                    })?
                }
                // Some servers never report a favorites total. Keep following
                // short pages until an explicit empty page, with a hard row cap.
                None if expected == -1 && favorites => {
                    if count > limit || count > max_rows - offset {
                        return Err(invalid("invalid_count"));
                    }
                    (count != 0).then_some(offset + count)
                }
                None => return Err(invalid("missing_total")),
            };
            let repeated_before = repeated;
            let mut fresh = Vec::with_capacity(rows.len());
            for row in rows {
                match row.kind.as_deref() {
                    Some("Movie" | "Series") => {}
                    None | Some("") => return Err(invalid("missing_type")),
                    _ => return Err(invalid("unexpected_media_type")),
                }
                let item = parse_item(row).ok_or_else(|| invalid("missing_id"))?;
                // A row pushed across a page boundary, or one title listed by
                // two overlapping libraries in an account-wide query.
                if !seen.insert(item.id.clone()) {
                    repeated += 1;
                    continue;
                }
                item.check_bounds()?;
                fresh.push(item);
            }
            if expected >= 0 {
                grown_by += total.unwrap_or(expected).saturating_sub(expected).max(0);
            }
            // A server that ignores StartIndex repeats whole pages. A snapshot
            // (library, favorites) only tolerates as many repeats as titles the
            // server added meanwhile; an incremental read never deletes, so an
            // overlap across libraries is fine there.
            let page_repeated = repeated - repeated_before;
            if count > 0
                && i64::from(page_repeated) == i64::from(count)
                && page_repeated as i64 > i64::from(grown_by)
            {
                return Err(invalid("repeated_page"));
            }
            if !incremental && i64::from(repeated) > i64::from(grown_by) {
                return Err(invalid("duplicate_id"));
            }
            delivered += fresh.len();
            if !fresh.is_empty() {
                sink(fresh)?;
            }
            let Some(start) = next else {
                if repeated > 0 || grown_by > 0 {
                    crate::log::emit(
                        crate::log::Level::Info,
                        &format!(
                            "{} Items stage=done rows={} repeated={repeated} grownBy={grown_by}",
                            self.provider(),
                            delivered
                        ),
                    );
                }
                return Ok(());
            };
            expected = total.unwrap_or(expected);
            offset = start;
        }
    }
}

/// Install id + digest of type, host and username: re-adding the same
/// server keeps the same device on it (some servers cap devices per user).
fn device_id(kind: ServerKind, base: &Url, username: &str, install_id: &str) -> String {
    let kind = kind.key();
    let host = base.host_str().unwrap_or_default().to_ascii_lowercase();
    let input = format!("{kind}|{host}|{}", username.trim().to_lowercase());
    let digest = Sha1::digest(input.as_bytes());
    let hex: String = digest.iter().map(|b| format!("{b:02x}")).collect();
    format!("{install_id}-{}", &hex[..12])
}

fn emby_ticks(field: &str, ms: i64) -> Result<i64, Error> {
    viora_core::emby_report_ticks(ms).ok_or_else(|| {
        Error::InvalidArgument(format!(
            "{field} must be between 0 and {} ms for Emby/Jellyfin",
            i64::MAX / TICKS_PER_MS
        ))
    })
}

fn ticks_to_ms(ticks: Option<f64>) -> Option<i64> {
    ticks
        .filter(|t| t.is_finite() && *t >= 0.0)
        .map(|t| (t as i64) / TICKS_PER_MS)
}

fn parse_items(rows: Vec<RawItem>) -> Result<Vec<MediaItem>, Error> {
    rows.into_iter()
        .map(|r| parse_item(r).ok_or(Error::InvalidResponse(String::new())))
        .collect()
}

fn parse_range(raw: &RawStream) -> VideoRange {
    let r = raw
        .video_range_type
        .as_deref()
        .or(raw.video_range.as_deref())
        .unwrap_or_default()
        .to_ascii_lowercase();
    if r.contains("dovi") || r.contains("dolby") {
        VideoRange::DolbyVision
    } else if r.contains("hdr10plus") || r.contains("hdr10+") {
        VideoRange::Hdr10Plus
    } else if r.contains("hlg") {
        VideoRange::Hlg
    } else if r.contains("hdr") {
        VideoRange::Hdr10
    } else {
        VideoRange::Sdr
    }
}

fn parse_versions(ids: &[String], rows: Vec<RawVersions>) -> (Vec<MediaItem>, Vec<MediaSource>) {
    let mut items = Vec::new();
    let mut sources = Vec::new();
    for mut row in rows {
        let Some(item) = parse_item(row.item).filter(|i| ids.contains(&i.id)) else {
            continue;
        };
        let versions = row.media_sources.unwrap_or_default();
        // Item-level streams describe the main file, never every cut.
        let single = versions.len() == 1;
        for mut source in versions {
            if (single || source.id.as_ref() == Some(&item.id))
                && source.media_streams.as_ref().is_none_or(Vec::is_empty)
            {
                source.media_streams = row.media_streams.take();
            }
            if let Some(source) = parse_source(&item.id, source) {
                sources.push(source);
            }
        }
        items.push(item);
    }
    (items, sources)
}

fn parse_source(item_id: &str, raw: RawSource) -> Option<MediaSource> {
    let streams = raw
        .media_streams
        .unwrap_or_default()
        .into_iter()
        .map(|m| MediaStream {
            guid: None,
            range: parse_range(&m),
            index: m.index.unwrap_or(0),
            kind: match m.kind.as_deref() {
                Some("Video") => StreamKind::Video,
                Some("Audio") => StreamKind::Audio,
                Some("Subtitle") => StreamKind::Subtitle,
                _ => StreamKind::Other,
            },
            codec: m.codec,
            language: m.language,
            title: m.display_title.or(m.title),
            is_default: m.is_default.unwrap_or(false),
            is_external: m.is_external.unwrap_or(false),
            width: m.width,
            height: m.height,
            channels: m.channels,
            bit_depth: m.bit_depth,
            frame_rate: m.real_frame_rate.or(m.average_frame_rate),
            delivery_url: m.delivery_url,
        })
        .collect();
    Some(MediaSource {
        id: raw.id.filter(|s| !s.is_empty())?,
        item_id: item_id.to_owned(),
        container: raw.container.unwrap_or_default(),
        name: raw.name,
        size: raw.size.map(|v| v as i64),
        bitrate: raw.bitrate.map(|v| v as i64),
        runtime_ms: ticks_to_ms(raw.run_time_ticks),
        is_remote: raw.is_remote.unwrap_or(false),
        stream_key: None,
        streams,
    })
}

fn parse_item(raw: RawItem) -> Option<MediaItem> {
    let id = raw.id.filter(|s| !s.trim().is_empty())?;
    let kind = match raw.kind.as_deref() {
        Some("Movie") => ItemKind::Movie,
        Some("Series") => ItemKind::Series,
        Some("Season") => ItemKind::Season,
        Some("Episode") => ItemKind::Episode,
        _ => ItemKind::Other,
    };
    let provider = |key: &str| {
        raw.provider_ids.as_ref().and_then(|ids| {
            ids.iter()
                .find(|(k, _)| k.eq_ignore_ascii_case(key))
                .and_then(|(_, v)| v.as_str().map(str::to_owned))
                .filter(|v| !v.is_empty())
        })
    };
    Some(MediaItem {
        tmdb_id: provider("Tmdb"),
        imdb_id: provider("Imdb"),
        tvdb_id: provider("Tvdb"),
        added_ms: raw
            .date_last_media_added
            .as_deref()
            .and_then(crate::time::parse_iso_ms)
            .filter(|_| kind == ItemKind::Series)
            .or_else(|| {
                raw.date_created
                    .as_deref()
                    .and_then(crate::time::parse_iso_ms)
            }),
        id,
        name: raw.name.unwrap_or_default(),
        kind,
        year: raw.production_year.or_else(|| {
            raw.premiere_date
                .as_deref()
                .and_then(|d| d.get(..4)?.parse().ok())
        }),
        overview: raw.overview.filter(|s| !s.is_empty()),
        runtime_ms: ticks_to_ms(raw.run_time_ticks),
        community_rating: raw.community_rating,
        official_rating: raw.official_rating,
        primary_image_tag: raw.image_tags.as_ref().and_then(|t| t.primary.clone()),
        backdrop_image_tag: raw.backdrop_image_tags.and_then(|t| t.into_iter().next()),
        user_data: raw.user_data.map(|u| UserData {
            position_ms: ticks_to_ms(u.playback_position_ticks).unwrap_or(0),
            played: u.played.unwrap_or(false),
            favorite: u.is_favorite.unwrap_or(false),
            last_played_ms: u
                .last_played_date
                .as_deref()
                .and_then(crate::time::parse_iso_ms),
        }),
        original_title: raw.original_title.filter(|s| !s.is_empty()),
        genres: raw.genres.unwrap_or_default(),
        series_id: raw.series_id,
        series_name: raw.series_name,
        season_id: raw.season_id,
        season_number: raw.parent_index_number.or(if kind == ItemKind::Season {
            raw.index_number
        } else {
            None
        }),
        episode_number: if kind == ItemKind::Episode {
            raw.index_number
        } else {
            None
        },
        child_count: raw.child_count,
        premiere_ms: raw
            .premiere_date
            .as_deref()
            .and_then(crate::time::parse_day_ms),
        logo_image_tag: raw.image_tags.and_then(|t| t.logo),
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
struct RawPublicInfo {
    id: Option<String>,
    server_name: Option<String>,
    version: Option<String>,
    product_name: Option<String>,
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
struct RawAuth {
    access_token: Option<String>,
    user: Option<RawUser>,
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
struct RawUser {
    id: Option<String>,
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
struct RawPage<T> {
    start_index: Option<i32>,
    items: Option<Vec<T>>,
    total_record_count: Option<i32>,
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
struct RawImageTags {
    primary: Option<String>,
    logo: Option<String>,
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
struct RawView {
    id: Option<String>,
    name: Option<String>,
    collection_type: Option<String>,
    image_tags: Option<RawImageTags>,
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
struct RawUserData {
    playback_position_ticks: Option<f64>,
    played: Option<bool>,
    is_favorite: Option<bool>,
    last_played_date: Option<String>,
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
struct RawItem {
    id: Option<String>,
    name: Option<String>,
    #[serde(rename = "Type")]
    kind: Option<String>,
    production_year: Option<i32>,
    premiere_date: Option<String>,
    overview: Option<String>,
    provider_ids: Option<serde_json::Map<String, Value>>,
    run_time_ticks: Option<f64>,
    community_rating: Option<f64>,
    official_rating: Option<String>,
    image_tags: Option<RawImageTags>,
    backdrop_image_tags: Option<Vec<String>>,
    user_data: Option<RawUserData>,
    original_title: Option<String>,
    genres: Option<Vec<String>>,
    series_id: Option<String>,
    series_name: Option<String>,
    season_id: Option<String>,
    index_number: Option<i32>,
    parent_index_number: Option<i32>,
    child_count: Option<i32>,
    date_created: Option<String>,
    date_last_media_added: Option<String>,
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
struct RawVersions {
    #[serde(flatten)]
    item: RawItem,
    media_sources: Option<Vec<RawSource>>,
    media_streams: Option<Vec<RawStream>>,
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
struct RawPlaybackInfo {
    media_sources: Option<Vec<RawSource>>,
    play_session_id: Option<String>,
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
struct RawSource {
    id: Option<String>,
    container: Option<String>,
    name: Option<String>,
    size: Option<f64>,
    bitrate: Option<f64>,
    run_time_ticks: Option<f64>,
    is_remote: Option<bool>,
    media_streams: Option<Vec<RawStream>>,
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
struct RawStream {
    index: Option<i32>,
    #[serde(rename = "Type")]
    kind: Option<String>,
    codec: Option<String>,
    language: Option<String>,
    display_title: Option<String>,
    title: Option<String>,
    is_default: Option<bool>,
    is_external: Option<bool>,
    width: Option<i32>,
    height: Option<i32>,
    channels: Option<i32>,
    bit_depth: Option<i32>,
    real_frame_rate: Option<f64>,
    average_frame_rate: Option<f64>,
    video_range: Option<String>,
    video_range_type: Option<String>,
    delivery_url: Option<String>,
}

#[cfg(test)]
mod tests {
    use super::*;

    fn identity() -> ClientIdentity {
        ClientIdentity::new("install", "Living room", "0.18.0")
    }

    #[test]
    fn versions_of_keeps_streams_with_their_own_cut() {
        let rows = serde_json::from_value(json!([
            {"Id":"a", "Type":"Movie", "OfficialRating":"PG", "MediaSources":[
                {"Id":"alt"}, {"Id":"a"}, {"Id":"hd", "MediaStreams":[{"Type":"Video","Width":1920}]}
            ], "MediaStreams":[{"Type":"Video","Width":3840,"VideoRangeType":"HDR10"}]},
            {"Id":"b", "MediaSources":[{"Id":"file"}], "MediaStreams":[{"Type":"Video","Width":1280}]},
            {"Id":"extra", "MediaSources":[{"Id":"other"}]}
        ])).unwrap();
        let (items, sources) = parse_versions(&["a".into(), "b".into()], rows);
        assert_eq!(items[0].official_rating.as_deref(), Some("PG"));
        assert_eq!(sources.len(), 4);
        assert!(sources[0].streams.is_empty());
        assert_eq!(sources[1].streams[0].range, VideoRange::Hdr10);
        assert_eq!(sources[2].streams[0].width, Some(1920));
        assert_eq!(sources[2].streams[0].range, VideoRange::Sdr);
        assert_eq!(sources[3].item_id, "b");
        assert_eq!(sources[3].streams[0].width, Some(1280));
    }

    #[test]
    fn emby_gets_one_prefix_and_bad_addresses_are_refused() {
        let c =
            EmbyClient::new(ServerKind::Emby, "https://media.example/", "a", identity()).unwrap();
        assert_eq!(
            c.url("/System/Info/Public", &[]).as_str(),
            "https://media.example/emby/System/Info/Public"
        );
        let c = EmbyClient::new(
            ServerKind::Emby,
            "https://media.example/EMBY",
            "a",
            identity(),
        )
        .unwrap();
        assert_eq!(c.url("/x", &[]).path(), "/EMBY/x");
        let j = EmbyClient::new(
            ServerKind::Jellyfin,
            "http://10.0.0.2:8096/jf/",
            "a",
            identity(),
        )
        .unwrap();
        assert_eq!(
            j.url("/x", &[("A", "1 2".into())]).as_str(),
            "http://10.0.0.2:8096/jf/x?A=1+2"
        );
        for bad in [
            "ftp://x",
            "https://u:p@x",
            "https://x/?a=1",
            "https://x/#f",
            "not a url",
        ] {
            assert!(
                EmbyClient::new(ServerKind::Emby, bad, "a", identity()).is_err(),
                "{bad}"
            );
        }
    }

    #[test]
    fn device_id_is_stable_per_server_and_user() {
        let a = EmbyClient::new(
            ServerKind::Emby,
            "https://Media.Example",
            " Alice ",
            identity(),
        )
        .unwrap();
        let b = EmbyClient::new(
            ServerKind::Emby,
            "https://media.example/other",
            "alice",
            identity(),
        )
        .unwrap();
        let c = EmbyClient::new(
            ServerKind::Jellyfin,
            "https://media.example",
            "alice",
            identity(),
        )
        .unwrap();
        assert_eq!(a.device_id(), b.device_id());
        assert_ne!(a.device_id(), c.device_id());
        assert!(a.device_id().starts_with("install-"));
        assert_eq!(a.device_id().len(), "install-".len() + 12);
    }

    #[test]
    fn authorization_quotes_values_and_only_adds_token_when_asked() {
        let mut id = identity();
        id.device_name = "My \"TV\"".into();
        let c = EmbyClient::new(ServerKind::Jellyfin, "https://x", "a", id)
            .unwrap()
            .with_session("u", "secret");
        assert!(c
            .authorization(false)
            .starts_with("MediaBrowser Client=\"Viora\", Device=\"My 'TV'\""));
        assert!(!c.authorization(false).contains("secret"));
        assert!(c.authorization(true).ends_with("Token=\"secret\""));
        assert!(!format!("{:?}", c.session().unwrap()).contains("secret"));
    }
}
