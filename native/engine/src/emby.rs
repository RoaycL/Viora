//! Emby / Jellyfin client. Same requests and identity rules as the stable
//! app (lib/data/emby/emby_client.dart, lib/data/net/request_composer.dart);
//! paging completeness comes from `viora_core::catalog::next_page`.
use std::collections::HashSet;
use std::time::Duration;

use serde::Deserialize;
use serde_json::{json, Value};
use sha1::{Digest, Sha1};
use url::Url;

use crate::error::check_status;
use crate::models::{
    Header, ItemKind, Library, MediaItem, MediaSource, MediaStream, PlaybackInfo, PlaybackRequest,
    PublicInfo, ReportKind, ServerKind, Session, StreamKind, UserData, VideoRange,
};
use crate::{ClientIdentity, Error};

const TICKS_PER_MS: i64 = 10_000;
const PAGE_LIMIT: i32 = 100;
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
pub struct EmbyClient {
    kind: ServerKind,
    base: Url,
    identity: ClientIdentity,
    username: String,
    device_id: String,
    session: Option<Session>,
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
            return Err(Error::InvalidAddress);
        }
        let mut base = Url::parse(address.trim()).map_err(|_| Error::InvalidAddress)?;
        if !matches!(base.scheme(), "http" | "https")
            || base.host_str().is_none_or(str::is_empty)
            || !base.username().is_empty()
            || base.password().is_some()
            || base.query().is_some()
            || base.fragment().is_some()
        {
            return Err(Error::InvalidAddress);
        }
        let mut path = base.path().trim_end_matches('/').to_owned();
        if kind == ServerKind::Emby && !path.to_ascii_lowercase().ends_with("/emby") {
            path.push_str("/emby");
        }
        base.set_path(&path);
        let device_id = device_id(kind, &base, username, &identity.install_id);
        let http = reqwest::Client::builder()
            .connect_timeout(Duration::from_secs(8))
            .timeout(Duration::from_secs(20))
            .user_agent(identity.user_agent.clone())
            // Never forward API credentials to another origin.
            .redirect(reqwest::redirect::Policy::none())
            .build()
            .map_err(|_| Error::Transport)?;
        Ok(Self {
            kind,
            base,
            identity,
            username: username.to_owned(),
            device_id,
            session: None,
            http,
        })
    }

    /// Restore a session saved by the host (token from the credential store).
    pub fn with_session(mut self, user_id: &str, token: &str) -> Self {
        self.set_session(user_id, token);
        self
    }

    pub fn set_session(&mut self, user_id: &str, token: &str) {
        self.session = Some(Session {
            user_id: user_id.to_owned(),
            token: token.to_owned(),
            device_id: self.device_id.clone(),
        });
    }

    pub fn session(&self) -> Option<&Session> {
        self.session.as_ref()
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
        if let (true, Some(s)) = (with_token, &self.session) {
            parts.push(format!("Token=\"{}\"", s.token));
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
        if let (true, ServerKind::Emby, Some(s)) = (with_token, self.kind, &self.session) {
            req = req.header("X-Emby-Token", &s.token);
        }
        req
    }

    async fn get_json(&self, path: &str, query: &[(&str, String)]) -> Result<Value, Error> {
        let response = self
            .request(reqwest::Method::GET, self.url(path, query), true)
            .send()
            .await?;
        check_status(response.status().as_u16())?;
        response.json().await.map_err(|_| Error::InvalidResponse)
    }

    async fn send(
        &self,
        method: reqwest::Method,
        path: &str,
        query: &[(&str, String)],
        body: Option<Value>,
    ) -> Result<reqwest::Response, Error> {
        let mut req = self.request(method, self.url(path, query), true);
        if let Some(body) = body {
            req = req.json(&body);
        }
        let response = req.send().await?;
        check_status(response.status().as_u16())?;
        Ok(response)
    }

    fn user_id(&self) -> Result<&str, Error> {
        self.session
            .as_ref()
            .map(|s| s.user_id.as_str())
            .ok_or(Error::NotSignedIn)
    }

    /// Unauthenticated `/System/Info/Public`: confirms the line and server type.
    pub async fn public_info(&self) -> Result<PublicInfo, Error> {
        let response = self
            .request(
                reqwest::Method::GET,
                self.url("/System/Info/Public", &[]),
                false,
            )
            .send()
            .await?;
        check_status(response.status().as_u16())?;
        let raw: RawPublicInfo = response.json().await.map_err(|_| Error::InvalidResponse)?;
        let id = raw
            .id
            .filter(|s| !s.is_empty())
            .ok_or(Error::InvalidResponse)?;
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
    pub async fn login(&mut self, password: &str) -> Result<&Session, Error> {
        let result = match self.login_once(password).await {
            Err(Error::AuthRejected) if password.trim() != password => {
                self.login_once(password.trim()).await
            }
            other => other,
        };
        self.session = Some(result?);
        Ok(self.session.as_ref().expect("just set"))
    }

    async fn login_once(&self, password: &str) -> Result<Session, Error> {
        let response = self
            .request(
                reqwest::Method::POST,
                self.url("/Users/AuthenticateByName", &[]),
                false,
            )
            .json(&json!({ "Username": self.username, "Pw": password }))
            .send()
            .await?;
        check_status(response.status().as_u16())?;
        let raw: RawAuth = response.json().await.map_err(|_| Error::InvalidResponse)?;
        match (raw.access_token, raw.user.and_then(|u| u.id)) {
            (Some(token), Some(user_id)) if !token.is_empty() && !user_id.is_empty() => {
                Ok(Session {
                    user_id,
                    token,
                    device_id: self.device_id.clone(),
                })
            }
            _ => Err(Error::InvalidResponse),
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
    pub async fn libraries(&self) -> Result<Vec<Library>, Error> {
        let path = format!("/Users/{}/Views", encode(self.user_id()?));
        let data: RawPage<RawView> = serde_json::from_value(self.get_json(&path, &[]).await?)
            .map_err(|_| Error::InvalidResponse)?;
        let items = data.items.ok_or(Error::InvalidResponse)?;
        Ok(items
            .into_iter()
            .filter(|v| LIBRARY_TYPES.contains(&v.collection_type.as_deref()))
            .filter_map(|v| {
                Some(Library {
                    id: v.id.filter(|s| !s.is_empty())?,
                    name: v.name.unwrap_or_default(),
                    collection_type: v.collection_type,
                    primary_image_tag: v.image_tags.and_then(|t| t.primary),
                })
            })
            .collect())
    }

    async fn items_page(&self, parent_id: &str, start: i32) -> Result<(Vec<RawItem>, i32), Error> {
        let path = format!("/Users/{}/Items", encode(self.user_id()?));
        let query = [
            ("ParentId", parent_id.to_owned()),
            ("Recursive", "true".to_owned()),
            ("IncludeItemTypes", "Movie,Series".to_owned()),
            ("StartIndex", start.to_string()),
            ("Limit", PAGE_LIMIT.to_string()),
            ("SortBy", "DateCreated,SortName".to_owned()),
            ("SortOrder", "Descending".to_owned()),
            ("Fields", self.fields()),
            ("EnableImageTypes", "Primary,Backdrop,Thumb,Logo".to_owned()),
            ("ImageTypeLimit", "1".to_owned()),
        ];
        let page: RawPage<RawItem> = serde_json::from_value(self.get_json(&path, &query).await?)
            .map_err(|_| Error::InvalidResponse)?;
        // A missing list or total is never an empty library.
        let items = page.items.ok_or(Error::InvalidResponse)?;
        let total = page.total_record_count.ok_or(Error::InvalidResponse)?;
        Ok((items, total))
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
            .map_err(|_| Error::InvalidResponse)?;
        let items = parse_items(page.items.ok_or(Error::InvalidResponse)?)?;
        Ok((items, page.total_record_count))
    }

    /// Continue Watching (one bounded page). Empty with a positive total is
    /// an incomplete response, not "nothing to continue".
    pub async fn resume(&self, limit: i32) -> Result<Vec<MediaItem>, Error> {
        let path = format!("/Users/{}/Items/Resume", encode(self.user_id()?));
        let mut query = vec![
            ("Limit", limit.clamp(1, 100).to_string()),
            ("MediaTypes", "Video".to_owned()),
            ("Fields", self.fields()),
        ];
        query.extend(Self::image_query());
        let (items, total) = self.item_list(&path, &query).await?;
        if items.is_empty() && total.unwrap_or(0) > 0 {
            return Err(Error::InvalidResponse);
        }
        Ok(items)
    }

    /// Recently added, optionally within one library.
    pub async fn latest(
        &self,
        library_id: Option<&str>,
        limit: i32,
    ) -> Result<Vec<MediaItem>, Error> {
        let path = format!("/Users/{}/Items/Latest", encode(self.user_id()?));
        let mut query = vec![
            ("Limit", limit.clamp(1, 100).to_string()),
            ("Fields", self.fields()),
        ];
        if let Some(id) = library_id {
            query.push(("ParentId", id.to_owned()));
        }
        query.extend(Self::image_query());
        let rows: Vec<RawItem> = serde_json::from_value(self.get_json(&path, &query).await?)
            .map_err(|_| Error::InvalidResponse)?;
        parse_items(rows)
    }

    /// One item. Some servers fail the single-item endpoint (5xx or slow,
    /// e.g. scanning extras on a network mount) while the list endpoint
    /// returns the same row, so a server-side failure retries by id.
    pub async fn item(&self, id: &str) -> Result<MediaItem, Error> {
        let path = format!("/Users/{}/Items/{}", encode(self.user_id()?), encode(id));
        let query = [("Fields", self.fields())];
        let first = match self.get_json(&path, &query).await {
            Ok(v) => {
                let raw: RawItem = serde_json::from_value(v).map_err(|_| Error::InvalidResponse)?;
                return parse_item(raw).ok_or(Error::InvalidResponse);
            }
            Err(e @ (Error::ServerError | Error::Timeout | Error::Transport)) => e,
            Err(e) => return Err(e),
        };
        let path = format!("/Users/{}/Items", encode(self.user_id()?));
        match self
            .item_list(&path, &[("Ids", id.to_owned()), ("Fields", self.fields())])
            .await
        {
            Ok((items, _)) => items.into_iter().find(|i| i.id == id).ok_or(first),
            Err(_) => Err(first),
        }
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
        Ok(self.item_list(&path, &query).await?.0)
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
        let response = self
            .send(
                reqwest::Method::POST,
                &path,
                &query,
                Some(json!({ "UserId": user })),
            )
            .await?;
        let raw: RawPlaybackInfo = response.json().await.map_err(|_| Error::InvalidResponse)?;
        // A missing MediaSources array is not an item with no versions.
        let sources = raw.media_sources.ok_or(Error::InvalidResponse)?;
        let sources = sources
            .into_iter()
            .map(|s| parse_source(item_id, s))
            .collect::<Option<Vec<_>>>()
            .ok_or(Error::InvalidResponse)?;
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

    /// Direct play (Static=true, no transcoding). The token rides in the
    /// URL, never in headers.
    pub fn stream_request(
        &self,
        source: &MediaSource,
        play_session_id: Option<&str>,
    ) -> Result<PlaybackRequest, Error> {
        let token = &self.session.as_ref().ok_or(Error::NotSignedIn)?.token;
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
        query.push(("api_key", token.clone()));
        let url = self.url(
            &format!("/Videos/{}/{file}", encode(&source.item_id)),
            &query,
        );
        Ok(PlaybackRequest {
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
        if let (true, Some(session)) = (own, &self.session) {
            if !url
                .query_pairs()
                .any(|(k, _)| k.eq_ignore_ascii_case("api_key"))
            {
                url.query_pairs_mut().append_pair("api_key", &session.token);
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
        let ticks = u64::try_from(position_ms)
            .ok()
            .and_then(|ms| viora_core::report_times(ms).ok())
            .ok_or(Error::InvalidResponse)?
            .emby_jellyfin_ticks;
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
        self.send(reqwest::Method::POST, path, &[], Some(body))
            .await
            .map(drop)
    }

    pub async fn set_played(&self, item_id: &str, played: bool) -> Result<(), Error> {
        let path = format!(
            "/Users/{}/PlayedItems/{}",
            encode(self.user_id()?),
            encode(item_id)
        );
        let method = if played {
            reqwest::Method::POST
        } else {
            reqwest::Method::DELETE
        };
        self.send(method, &path, &[], None).await.map(drop)
    }

    pub async fn set_favorite(&self, item_id: &str, favorite: bool) -> Result<(), Error> {
        let path = format!(
            "/Users/{}/FavoriteItems/{}",
            encode(self.user_id()?),
            encode(item_id)
        );
        let method = if favorite {
            reqwest::Method::POST
        } else {
            reqwest::Method::DELETE
        };
        self.send(method, &path, &[], None).await.map(drop)
    }

    /// The whole library, or an error. Only a complete, duplicate-free set
    /// of pages with a stable total is returned, so a caller may replace its
    /// last known-good snapshot with it.
    pub async fn library_items(&self, library_id: &str) -> Result<Vec<MediaItem>, Error> {
        let mut staged = Vec::new();
        let mut seen = HashSet::new();
        let mut offset = 0;
        let mut expected_total = -1;
        loop {
            let (rows, total) = self.items_page(library_id, offset).await?;
            let count = i32::try_from(rows.len()).map_err(|_| Error::InvalidResponse)?;
            let next = viora_core::catalog::next_page(200, offset, expected_total, total, count)?;
            for row in rows {
                let item = parse_item(row).ok_or(Error::InvalidResponse)?;
                if !seen.insert(item.id.clone()) {
                    return Err(Error::InvalidResponse);
                }
                staged.push(item);
            }
            expected_total = total;
            match next {
                Some(n) => offset = n,
                None => return Ok(staged),
            }
        }
    }
}

/// Install id + digest of type, host and username: re-adding the same
/// server keeps the same device on it (some servers cap devices per user).
fn device_id(kind: ServerKind, base: &Url, username: &str, install_id: &str) -> String {
    let kind = match kind {
        ServerKind::Emby => "emby",
        ServerKind::Jellyfin => "jellyfin",
        ServerKind::Plex => "plex",
        ServerKind::Fnos => "fnos",
    };
    let host = base.host_str().unwrap_or_default().to_ascii_lowercase();
    let input = format!("{kind}|{host}|{}", username.trim().to_lowercase());
    let digest = Sha1::digest(input.as_bytes());
    let hex: String = digest.iter().map(|b| format!("{b:02x}")).collect();
    format!("{install_id}-{}", &hex[..12])
}

fn ticks_to_ms(ticks: Option<f64>) -> Option<i64> {
    ticks
        .filter(|t| t.is_finite() && *t >= 0.0)
        .map(|t| (t as i64) / TICKS_PER_MS)
}

/// One path segment. Ids come from the server and must not add path parts.
fn encode(segment: &str) -> String {
    url::form_urlencoded::byte_serialize(segment.as_bytes())
        .collect::<String>()
        .replace('+', "%20")
}

fn parse_items(rows: Vec<RawItem>) -> Result<Vec<MediaItem>, Error> {
    rows.into_iter()
        .map(|r| parse_item(r).ok_or(Error::InvalidResponse))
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
    let id = raw.id.filter(|s| !s.is_empty())?;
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
            .and_then(crate::legacy::parse_iso_ms)
            .filter(|_| kind == ItemKind::Series)
            .or_else(|| {
                raw.date_created
                    .as_deref()
                    .and_then(crate::legacy::parse_iso_ms)
            }),
        id,
        name: raw.name.unwrap_or_default(),
        kind,
        year: raw.production_year,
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
    items: Option<Vec<T>>,
    total_record_count: Option<i32>,
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
struct RawImageTags {
    primary: Option<String>,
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
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
struct RawItem {
    id: Option<String>,
    name: Option<String>,
    #[serde(rename = "Type")]
    kind: Option<String>,
    production_year: Option<i32>,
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
