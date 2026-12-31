//! Plex client. Same requests as the stable app (lib/data/plex/plex_client.dart):
//! plex.tv sign-in or plex.tv/link PIN, then the server's own access token
//! from plex.tv resources (needed for shared servers), falling back to the
//! account token.
use crate::previews::{self, Bif, Previews};
use crate::segments::{ServerChapter, ServerMarkers, ServerMediaSegment};
use std::collections::HashSet;
use std::time::Duration;

use serde_json::Value;
use sha1::{Digest, Sha1};
use url::Url;

use crate::index::{Collected, PageSink};
use crate::log::{self, Level};
use crate::models::{
    Header, ItemKind, MediaItem, MediaLibrary, MediaSource, MediaStream, PlaybackInfo,
    PlaybackRequest, PublicInfo, ReportKind, ServerKind, Session, StreamKind, UserData, VideoRange,
};
use crate::net::{self, encode, json_i32, json_str};
use crate::{ClientIdentity, Error};

const PAGE_LIMIT: i32 = 100;

/// plex.tv/link code shown on the TV; poll `check_pin` with `id`.
#[derive(Clone, Debug, PartialEq, Eq, uniffi::Record)]
pub struct PlexPin {
    pub id: i64,
    pub code: String,
}

pub struct PlexClient {
    base: Url,
    plex_tv: Url,
    identity: ClientIdentity,
    username: String,
    client_id: String,
    session: Option<Session>,
    http: reqwest::Client,
}

fn http(identity: &ClientIdentity) -> Result<reqwest::Client, Error> {
    net::http_client(identity, Duration::from_secs(20))
}

/// One JSON request, logged and status-checked.
async fn fetch(req: reqwest::RequestBuilder) -> Result<Value, Error> {
    let response = net::send("plex", req).await?;
    net::json("plex", response).await
}

fn plex_tv_url(plex_tv: Option<&str>, path: &str) -> Result<Url, Error> {
    let base = net::base_url(plex_tv.unwrap_or("https://plex.tv"))?;
    base.join(path)
        .map_err(|e| Error::InvalidArgument(format!("plex.tv path {path:?}: {e}")))
}

fn identity_headers(identity: &ClientIdentity, platform: &str) -> Vec<(&'static str, String)> {
    vec![
        (
            "X-Plex-Client-Identifier",
            format!("{}-plex", identity.install_id),
        ),
        ("X-Plex-Product", identity.client_name.clone()),
        ("X-Plex-Version", identity.app_version.clone()),
        ("X-Plex-Device-Name", identity.device_name.clone()),
        ("X-Plex-Device", identity.device_name.clone()),
        ("X-Plex-Platform", platform.to_owned()),
        ("Accept", "application/json".to_owned()),
    ]
}

fn platform() -> &'static str {
    if cfg!(target_os = "android") {
        "Android"
    } else if cfg!(windows) {
        "Windows"
    } else {
        std::env::consts::OS
    }
}

/// Request a plex.tv/link PIN (4 characters, entered on another device).
pub async fn create_pin(
    identity: &ClientIdentity,
    plex_tv: Option<&str>,
) -> Result<PlexPin, Error> {
    let mut url = plex_tv_url(plex_tv, "/api/v2/pins")?;
    url.query_pairs_mut().append_pair("strong", "false");
    let mut req = http(identity)?.post(url);
    for (k, v) in identity_headers(identity, platform()) {
        req = req.header(k, v);
    }
    let v = fetch(req).await?;
    match (v["id"].as_i64(), json_str(&v["code"])) {
        (Some(id), Some(code)) => Ok(PlexPin { id, code }),
        _ => Err(Error::InvalidResponse("plex.tv pin: no id or code".into())),
    }
}

/// The account token once the user entered the code; None while waiting.
/// An expired PIN is `ItemUnavailable`.
pub async fn check_pin(
    identity: &ClientIdentity,
    id: i64,
    plex_tv: Option<&str>,
) -> Result<Option<String>, Error> {
    let url = plex_tv_url(plex_tv, &format!("/api/v2/pins/{id}"))?;
    let mut req = http(identity)?.get(url);
    for (k, v) in identity_headers(identity, platform()) {
        req = req.header(k, v);
    }
    Ok(json_str(&fetch(req).await?["authToken"]))
}

impl PlexClient {
    /// `username` empty means `password` passed to `login` is an account
    /// token (from plex.tv/link or pasted X-Plex-Token).
    pub fn new(address: &str, username: &str, identity: ClientIdentity) -> Result<Self, Error> {
        Ok(Self {
            base: net::base_url(address)?,
            plex_tv: Url::parse("https://plex.tv").expect("valid"),
            client_id: format!("{}-plex", identity.install_id),
            http: http(&identity)?,
            identity,
            username: username.trim().to_owned(),
            session: None,
        })
    }

    /// Tests point plex.tv at a loopback server.
    pub fn with_plex_tv(mut self, plex_tv: &str) -> Result<Self, Error> {
        self.plex_tv = net::base_url(plex_tv)?;
        Ok(self)
    }

    pub fn with_session(mut self, user_id: &str, token: &str) -> Self {
        self.set_session(user_id, token);
        self
    }

    pub fn set_session(&mut self, user_id: &str, token: &str) {
        self.session = Some(Session {
            user_id: user_id.to_owned(),
            token: token.to_owned(),
            device_id: self.client_id.clone(),
        });
    }

    pub fn session(&self) -> Option<&Session> {
        self.session.as_ref()
    }

    pub fn device_id(&self) -> &str {
        &self.client_id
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

    fn with_identity(
        &self,
        mut req: reqwest::RequestBuilder,
        token: Option<&str>,
    ) -> reqwest::RequestBuilder {
        for (k, v) in identity_headers(&self.identity, platform()) {
            req = req.header(k, v);
        }
        if let Some(t) = token {
            req = req.header("X-Plex-Token", t);
        }
        req
    }

    async fn get(&self, path: &str, query: &[(&str, String)], auth: bool) -> Result<Value, Error> {
        let token = if auth {
            Some(
                self.session
                    .as_ref()
                    .ok_or(Error::NotSignedIn(String::new()))?
                    .token
                    .as_str(),
            )
        } else {
            None
        };
        fetch(self.with_identity(self.http.get(self.url(path, query)), token)).await
    }

    async fn container(&self, path: &str, query: &[(&str, String)]) -> Result<Value, Error> {
        let mut v = self.get(path, query, true).await?;
        match v.get_mut("MediaContainer").map(Value::take) {
            Some(c @ Value::Object(_)) => Ok(c),
            _ => Err(Error::InvalidResponse(format!(
                "plex GET {path}: no MediaContainer"
            ))),
        }
    }

    pub async fn public_info(&self) -> Result<PublicInfo, Error> {
        let v = self.get("/identity", &[], false).await?;
        let c = &v["MediaContainer"];
        let id = json_str(&c["machineIdentifier"]).ok_or(Error::InvalidResponse(String::new()))?;
        let mut info = PublicInfo {
            server_id: id,
            server_name: String::new(),
            version: json_str(&c["version"]).unwrap_or_default(),
            kind: ServerKind::Plex,
        };
        // The server name needs a signed-in request.
        if self.session.is_some() {
            if let Ok(root) = self.container("/", &[]).await {
                info.server_name = json_str(&root["friendlyName"]).unwrap_or_default();
            }
        }
        Ok(info)
    }

    fn plex_tv_request(
        &self,
        method: reqwest::Method,
        path: &str,
    ) -> Result<reqwest::RequestBuilder, Error> {
        let url = self
            .plex_tv
            .join(path)
            .map_err(|e| Error::InvalidArgument(format!("plex.tv path {path:?}: {e}")))?;
        Ok(self.with_identity(self.http.request(method, url), None))
    }

    /// Username + password (2FA: the 6-digit code appended to the password),
    /// or an account token when the username is empty. Then the server's own
    /// access token, verified against /library/sections.
    pub async fn login(&mut self, password: &str) -> Result<&Session, Error> {
        let (account_token, user_id) = if self.username.is_empty() {
            let token = password.trim();
            if token.is_empty() {
                return Err(Error::AuthRejected(String::new()));
            }
            // The token is the credential: its digest names the account.
            let digest: String = Sha1::digest(token.as_bytes())
                .iter()
                .map(|b| format!("{b:02x}"))
                .collect();
            (token.to_owned(), format!("token-{}", &digest[..12]))
        } else {
            let req = self
                .plex_tv_request(reqwest::Method::POST, "/users/sign_in.json")?
                .form(&[
                    ("user[login]", self.username.as_str()),
                    ("user[password]", password),
                ]);
            // plex.tv answers a wrong password with 422.
            let v = match fetch(req).await {
                Err(e) if e.to_string().contains("-> HTTP 422") => {
                    return Err(Error::AuthRejected(
                        "plex.tv: wrong username or password".into(),
                    ))
                }
                other => other?,
            };
            let user = &v["user"];
            let token =
                json_str(&user["authToken"]).ok_or(Error::InvalidResponse(String::new()))?;
            let id = json_str(&user["id"])
                .or_else(|| json_str(&user["uuid"]))
                .unwrap_or_else(|| self.username.to_lowercase());
            (token, id)
        };
        // Owned servers accept the account token too; shared ones need their own.
        let server_token = match self.server_access_token(&account_token).await {
            Ok(Some(t)) => t,
            Ok(None) => account_token,
            Err(e) => {
                log::emit(
                    Level::Warn,
                    &format!("plex: no server token from plex.tv, trying the account token ({e})"),
                );
                account_token
            }
        };
        let previous = self.session.take();
        self.set_session(&user_id, &server_token);
        if let Err(e) = self.container("/library/sections", &[]).await {
            self.session = previous;
            return Err(e);
        }
        Ok(self.session.as_ref().expect("just set"))
    }

    async fn server_access_token(&self, account_token: &str) -> Result<Option<String>, Error> {
        let identity = self.get("/identity", &[], false).await?;
        let machine =
            json_str(&identity["MediaContainer"]["machineIdentifier"]).ok_or_else(|| {
                Error::InvalidResponse("plex GET /identity: no machineIdentifier".into())
            })?;
        let req = self
            .plex_tv_request(
                reqwest::Method::GET,
                "/api/v2/resources?includeHttps=1&includeRelay=1",
            )?
            .header("X-Plex-Token", account_token);
        let list = fetch(req).await?;
        let list = list
            .as_array()
            .ok_or_else(|| Error::InvalidResponse("plex.tv resources: not a list".into()))?;
        Ok(list
            .iter()
            .find(|r| json_str(&r["clientIdentifier"]).as_deref() == Some(machine.as_str()))
            .and_then(|r| json_str(&r["accessToken"])))
    }

    async fn sections(&self) -> Result<Vec<Section>, Error> {
        let c = self.container("/library/sections", &[]).await?;
        let dirs = c["Directory"]
            .as_array()
            .ok_or_else(|| invalid("sections", "missing_directory"))?;
        if dirs
            .iter()
            .any(|d| d["type"].as_str().is_none_or(|t| t.trim().is_empty()))
        {
            return Err(invalid("sections", "missing_type"));
        }
        if c.get("size")
            .is_some_and(|v| v.as_u64() != Some(dirs.len() as u64))
        {
            return Err(invalid("sections", "wrong_size"));
        }
        dirs.iter()
            .filter(|d| matches!(d["type"].as_str(), Some("movie" | "show")))
            .map(|d| {
                Ok(Section {
                    key: json_str(&d["key"]).ok_or_else(|| {
                        Error::InvalidResponse(
                            "plex library/sections: video library missing key".into(),
                        )
                    })?,
                    title: json_str(&d["title"]).unwrap_or_default(),
                    movies: d["type"] == "movie",
                    composite: json_str(&d["composite"]),
                })
            })
            .collect()
    }

    pub async fn libraries(&self) -> Result<Vec<MediaLibrary>, Error> {
        Ok(self
            .sections()
            .await?
            .into_iter()
            .map(|s| MediaLibrary {
                id: s.key,
                name: s.title,
                collection_type: Some(if s.movies { "movies" } else { "tvshows" }.to_owned()),
                primary_image_tag: s.composite,
            })
            .collect())
    }

    pub(crate) async fn library_page(
        &self,
        library: &MediaLibrary,
        sort: crate::library::LibrarySort,
        start: i32,
        limit: i32,
    ) -> Result<(Vec<MediaItem>, i32), Error> {
        let path = format!("/library/sections/{}/all", encode(&library.id));
        let query = [
            ("type", Self::section_kind(library)?.into()),
            ("sort", sort.plex().into()),
            ("includeGuids", "1".into()),
            ("X-Plex-Container-Start", start.to_string()),
            ("X-Plex-Container-Size", limit.to_string()),
        ];
        let c = self.container(&path, &query).await?;
        if c.get("offset").is_some_and(|v| json_i32(v) != Some(start)) {
            return Err(invalid("library", "wrong_offset"));
        }
        let total = json_i32(&c["totalSize"]).ok_or_else(|| invalid("library", "invalid_total"))?;
        let items = metadata(&c)?
            .iter()
            .map(|row| parse_item(row).ok_or_else(|| invalid("library", "missing_key")))
            .collect::<Result<_, _>>()?;
        Ok((items, total))
    }

    fn section_kind(library: &MediaLibrary) -> Result<&'static str, Error> {
        match library.collection_type.as_deref() {
            Some("movies") => Ok("1"),
            Some("tvshows") => Ok("2"),
            _ => Err(Error::InvalidResponse("plex: unknown section type".into())),
        }
    }

    /// Whole section, complete or an error (same paging rules as Emby).
    pub async fn library_items(&self, library_id: &str) -> Result<Vec<MediaItem>, Error> {
        let library = self
            .libraries()
            .await?
            .into_iter()
            .find(|s| s.id == library_id)
            .ok_or(Error::ItemUnavailable(String::new()))?;
        self.section_items(&library).await
    }

    /// Sync already has the authenticated section list, including its media types.
    pub(crate) async fn section_items(
        &self,
        library: &MediaLibrary,
    ) -> Result<Vec<MediaItem>, Error> {
        let mut out = Collected::default();
        self.stream_section(library, &mut |page| out.push(page))
            .await?;
        Ok(out.items)
    }

    /// The index sync: one section, page by page.
    pub(crate) async fn stream_section(
        &self,
        library: &MediaLibrary,
        sink: &mut PageSink<'_>,
    ) -> Result<(), Error> {
        let path = format!("/library/sections/{}/all", encode(&library.id));
        let kind = Self::section_kind(library)?;
        let mut seen = HashSet::new();
        let (mut offset, mut expected_total) = (0, -1);
        loop {
            if offset > 0 {
                crate::index_gate::between_pages().await;
            }
            let query = [
                ("type", kind.to_owned()),
                ("sort", "addedAt:desc".to_owned()),
                ("includeGuids", "1".to_owned()),
                ("X-Plex-Container-Start", offset.to_string()),
                ("X-Plex-Container-Size", PAGE_LIMIT.to_string()),
            ];
            let c = self.container(&path, &query).await?;
            let fail = |reason| {
                invalid(
                    &format!("page offset={offset} expected={expected_total}"),
                    reason,
                )
            };
            if c.get("offset").is_some_and(|v| json_i32(v) != Some(offset)) {
                return Err(fail("wrong_offset"));
            }
            let total = json_i32(&c["totalSize"]).ok_or_else(|| fail("invalid_total"))?;
            let rows = metadata(&c)?;
            let count = i32::try_from(rows.len()).map_err(|_| fail("page_too_large"))?;
            let next = viora_core::catalog::next_page(200, offset, expected_total, total, count)
                .map_err(|_| fail("inconsistent_page"))?;
            let mut staged = Vec::with_capacity(rows.len());
            for row in rows {
                let item = parse_item(row).ok_or_else(|| fail("missing_key"))?;
                if !matches!(item.kind, ItemKind::Movie | ItemKind::Series) {
                    return Err(fail("unexpected_media_type"));
                }
                if !seen.insert(item.id.clone()) {
                    return Err(fail("duplicate_key"));
                }
                item.check_bounds()?;
                staged.push(item);
            }
            if !staged.is_empty() {
                sink(staged)?;
            }
            expected_total = total;
            match next {
                Some(n) => offset = n,
                None => return Ok(()),
            }
        }
    }

    /// Continue Watching: only partly watched items (Plex also lists
    /// unstarted next episodes). Older servers fall back to On Deck.
    pub async fn resume(&self, limit: i32) -> Result<Vec<MediaItem>, Error> {
        let limit = limit.clamp(1, 100);
        let page = [
            ("X-Plex-Container-Start", "0".to_owned()),
            ("X-Plex-Container-Size", (limit * 2).to_string()),
        ];
        let c = match self.container("/hubs/continueWatching/items", &page).await {
            Err(Error::ItemUnavailable(_) | Error::InvalidResponse(_)) => {
                self.container("/library/onDeck", &page).await?
            }
            other => other?,
        };
        Ok(metadata(&c)?
            .iter()
            .filter_map(parse_item)
            .filter(|i| i.user_data.as_ref().is_some_and(|u| u.position_ms > 0))
            .take(limit as usize)
            .collect())
    }

    /// 「最近看过」: watched films and episodes across sections, last viewed first.
    pub async fn recently_played(&self, limit: i32) -> Result<Vec<MediaItem>, Error> {
        let limit = limit.clamp(1, 200);
        let mut found: Vec<(i64, MediaItem)> = Vec::new();
        for section in self.sections().await? {
            let path = format!("/library/sections/{}/all", encode(&section.key));
            let query = [
                ("type", if section.movies { "1" } else { "4" }.to_owned()),
                ("viewCount>>", "0".to_owned()),
                ("sort", "lastViewedAt:desc".to_owned()),
                ("includeGuids", "1".to_owned()),
                ("X-Plex-Container-Start", "0".to_owned()),
                ("X-Plex-Container-Size", limit.to_string()),
            ];
            let c = self.container(&path, &query).await?;
            for row in metadata(&c)? {
                if let Some(item) = parse_item(row) {
                    found.push((row["lastViewedAt"].as_i64().unwrap_or(0), item));
                }
            }
        }
        found.sort_by_key(|(at, _)| std::cmp::Reverse(*at));
        Ok(found
            .into_iter()
            .take(limit as usize)
            .map(|(_, i)| i)
            .collect())
    }

    /// Films and series whose title contains `term`, from every section.
    pub async fn search(&self, term: &str, limit: i32) -> Result<Vec<MediaItem>, Error> {
        let limit = limit.clamp(1, 200);
        let mut found = Vec::new();
        for section in self.sections().await? {
            let path = format!("/library/sections/{}/all", encode(&section.key));
            let query = [
                ("type", if section.movies { "1" } else { "2" }.to_owned()),
                ("title", term.to_owned()),
                ("includeGuids", "1".to_owned()),
                ("X-Plex-Container-Start", "0".to_owned()),
                ("X-Plex-Container-Size", limit.to_string()),
            ];
            let c = self.container(&path, &query).await?;
            found.extend(metadata(&c)?.iter().filter_map(parse_item));
        }
        found.truncate(limit as usize);
        Ok(found)
    }

    /// Recently added; episodes and seasons are shown as their series.
    pub async fn latest(
        &self,
        library_id: Option<&str>,
        limit: i32,
    ) -> Result<Vec<MediaItem>, Error> {
        let limit = limit.clamp(1, 100);
        let path = match library_id {
            Some(id) => format!("/library/sections/{}/recentlyAdded", encode(id)),
            None => "/library/recentlyAdded".to_owned(),
        };
        let query = [
            ("includeGuids", "1".to_owned()),
            ("X-Plex-Container-Start", "0".to_owned()),
            ("X-Plex-Container-Size", (limit * 3).to_string()),
        ];
        let c = self.container(&path, &query).await?;
        let mut seen = HashSet::new();
        Ok(metadata(&c)?
            .iter()
            .filter(|j| {
                matches!(
                    j["type"].as_str(),
                    Some("movie" | "show" | "season" | "episode")
                )
            })
            .filter_map(as_series)
            .filter(|i| seen.insert(i.id.clone()))
            .take(limit as usize)
            .collect())
    }

    async fn metadata_of(&self, id: &str) -> Result<Value, Error> {
        let c = self
            .container(
                &format!("/library/metadata/{}", encode(id)),
                &[("includeGuids", "1".to_owned())],
            )
            .await?;
        metadata(&c)?
            .first()
            .cloned()
            .ok_or(Error::ItemUnavailable(String::new()))
    }

    pub async fn item(&self, id: &str) -> Result<MediaItem, Error> {
        parse_item(&self.metadata_of(id).await?).ok_or(Error::InvalidResponse(String::new()))
    }

    /// Plex intro/credits markers and chapters, in one metadata read.
    pub async fn markers(&self, id: &str) -> Result<ServerMarkers, Error> {
        let c = self
            .container(
                &format!("/library/metadata/{}", encode(id)),
                &[
                    ("includeMarkers", "1".to_owned()),
                    ("includeChapters", "1".to_owned()),
                ],
            )
            .await?;
        let Some(item) = metadata(&c)?.first() else {
            return Err(Error::ItemUnavailable(String::new()));
        };
        let rows = |key: &str| {
            item[key]
                .as_array()
                .map(Vec::as_slice)
                .unwrap_or_default()
                .to_vec()
        };
        let offset = |v: &Value| v.as_i64().unwrap_or(0);
        Ok(ServerMarkers {
            media_segments: rows("Marker")
                .iter()
                .filter_map(|m| {
                    let kind = match m["type"].as_str()? {
                        "intro" => "Intro",
                        "credits" => "Outro",
                        _ => return None,
                    };
                    Some(ServerMediaSegment {
                        kind: kind.to_owned(),
                        start_ms: offset(&m["startTimeOffset"]),
                        end_ms: offset(&m["endTimeOffset"]),
                    })
                })
                .collect(),
            chapters: rows("Chapter")
                .iter()
                .map(|c| ServerChapter {
                    name: c["tag"].as_str().unwrap_or_default().to_owned(),
                    start_ms: offset(&c["startTimeOffset"]),
                    marker: None,
                })
                .collect(),
        })
    }

    pub async fn chapters(&self, id: &str) -> Result<Vec<ServerChapter>, Error> {
        Ok(self.markers(id).await?.chapters)
    }

    /// Plex's "video preview thumbnails" of one part, a BIF; None without them.
    pub async fn previews(&self, _id: &str, part: &str) -> Result<Option<Previews>, Error> {
        let token = &self
            .session
            .as_ref()
            .ok_or(Error::NotSignedIn(String::new()))?
            .token;
        let url = self.url(&format!("/library/parts/{}/indexes/sd", encode(part)), &[]);
        let request = self
            .with_identity(self.http.get(url), Some(token))
            .timeout(previews::BIF_TIMEOUT);
        match net::send("plex", request).await {
            Ok(r) => Ok(
                Bif::parse(net::bytes("plex previews", r, previews::MAX_BYTES).await?)
                    .map(Previews::bif),
            ),
            Err(Error::ItemUnavailable(_) | Error::InvalidArgument(_)) => Ok(None),
            Err(e) => Err(e),
        }
    }

    pub async fn seasons(&self, series_id: &str) -> Result<Vec<MediaItem>, Error> {
        let path = format!("/library/metadata/{}/children", encode(series_id));
        let c = self
            .container(&path, &[("includeGuids", "1".to_owned())])
            .await?;
        Ok(metadata(&c)?
            .iter()
            .filter(|j| j["type"] == "season")
            .filter_map(parse_item)
            .collect())
    }

    pub async fn episodes(
        &self,
        series_id: &str,
        season_id: Option<&str>,
    ) -> Result<Vec<MediaItem>, Error> {
        let path = match season_id {
            Some(s) => format!("/library/metadata/{}/children", encode(s)),
            None => format!("/library/metadata/{}/allLeaves", encode(series_id)),
        };
        let c = self
            .container(&path, &[("includeGuids", "1".to_owned())])
            .await?;
        Ok(metadata(&c)?
            .iter()
            .filter(|j| j["type"] == "episode")
            .filter_map(parse_item)
            .collect())
    }

    /// A partly watched episode; else the first unwatched after the last
    /// watched one; else the first regular episode (specials skipped).
    pub async fn next_up(&self, series_id: &str) -> Result<Option<MediaItem>, Error> {
        Ok(crate::models::next_regular(
            self.episodes(series_id, None).await?,
        ))
    }

    pub(crate) async fn versions_of(
        &self,
        ids: &[String],
    ) -> Result<(Vec<MediaItem>, Vec<MediaSource>), Error> {
        let keys = ids
            .iter()
            .map(|id| encode(id))
            .collect::<Vec<_>>()
            .join(",");
        let c = self
            .container(&format!("/library/metadata/{keys}"), &[])
            .await?;
        let mut items = Vec::new();
        let mut sources = Vec::new();
        for row in metadata(&c)? {
            let Some(item) = parse_item(row).filter(|i| ids.contains(&i.id)) else {
                continue;
            };
            if let Some(media) = row["Media"].as_array() {
                sources.extend(media.iter().filter_map(|m| parse_source(&item.id, m)));
            }
            items.push(item);
        }
        Ok((items, sources))
    }

    /// Versions come from the item's Media list; the session id is local.
    pub async fn playback_info(
        &self,
        item_id: &str,
        _is_playback: bool,
    ) -> Result<PlaybackInfo, Error> {
        let j = self.metadata_of(item_id).await?;
        let media = j["Media"]
            .as_array()
            .ok_or(Error::InvalidResponse(String::new()))?;
        let sources = media
            .iter()
            .filter(|m| m["Part"].as_array().is_some_and(|p| !p.is_empty()))
            .map(|m| parse_source(item_id, m))
            .collect::<Option<Vec<_>>>()
            .ok_or(Error::InvalidResponse(String::new()))?;
        Ok(PlaybackInfo {
            sources,
            play_session_id: Some(net::random_hex(1)),
        })
    }

    fn stream_headers(&self) -> Vec<Header> {
        vec![Header {
            name: "User-Agent".into(),
            value: self.identity.user_agent.clone(),
        }]
    }

    /// Server-side transcode to HLS (MPEG-TS, H.264/AAC stereo) through the
    /// universal transcoder, starting at `start_ms`. Plex picks the version by
    /// its position among the item's Media, so this reads the metadata once.
    pub async fn transcode_request(
        &self,
        source: &MediaSource,
        play_session_id: Option<&str>,
        max_bitrate: Option<i64>,
        start_ms: i64,
    ) -> Result<PlaybackRequest, Error> {
        let token = self
            .session
            .as_ref()
            .ok_or(Error::NotSignedIn(String::new()))?
            .token
            .clone();
        let meta = self.metadata_of(&source.item_id).await?;
        let media_index = meta["Media"]
            .as_array()
            .and_then(|media| {
                media.iter().position(|m| {
                    json_str(&m["Part"][0]["id"]).as_deref() == Some(source.id.as_str())
                })
            })
            .ok_or_else(|| {
                Error::ItemUnavailable(format!(
                    "plex transcode: part {} is no longer on item {}",
                    source.id, source.item_id
                ))
            })?;
        let session = play_session_id.map_or_else(|| net::random_hex(1), str::to_owned);
        let kbps = max_bitrate.unwrap_or(20_000_000) / 1000;
        let mut query = vec![
            ("path", format!("/library/metadata/{}", source.item_id)),
            ("mediaIndex", media_index.to_string()),
            ("partIndex", "0".to_owned()),
            ("protocol", "hls".to_owned()),
            ("fastSeek", "1".to_owned()),
            ("directPlay", "0".to_owned()),
            ("directStream", "1".to_owned()),
            ("directStreamAudio", "0".to_owned()),
            ("videoQuality", "100".to_owned()),
            ("maxVideoBitrate", kbps.to_string()),
            ("subtitles", "none".to_owned()),
            ("offset", (start_ms / 1000).to_string()),
            ("session", session.clone()),
            ("X-Plex-Session-Identifier", session),
            (
                "X-Plex-Client-Profile-Extra",
                "add-transcode-target(type=videoProfile&context=streaming&protocol=hls\
                 &container=mpegts&videoCodec=h264&audioCodec=aac)+add-limitation(scope=videoAudioCodec\
                 &scopeName=aac&type=upperBound&name=audio.channels&value=2)"
                    .to_owned(),
            ),
        ];
        query.extend(
            identity_headers(&self.identity, platform())
                .into_iter()
                .filter(|(name, _)| name.starts_with("X-Plex-")),
        );
        query.push(("X-Plex-Token", token));
        let url = self.url("/video/:/transcode/universal/start.m3u8", &query);
        Ok(PlaybackRequest {
            url: url.into(),
            headers: self.stream_headers(),
        })
    }

    pub fn stream_request(
        &self,
        source: &MediaSource,
        _play_session_id: Option<&str>,
    ) -> Result<PlaybackRequest, Error> {
        let token = &self
            .session
            .as_ref()
            .ok_or(Error::NotSignedIn(String::new()))?
            .token;
        let container = source
            .container
            .split(',')
            .next()
            .unwrap_or_default()
            .trim();
        let key = source.stream_key.clone().unwrap_or_else(|| {
            let ext = if container.is_empty() {
                String::new()
            } else {
                format!(".{container}")
            };
            format!("/library/parts/{}/0/file{ext}", encode(&source.id))
        });
        let url = self.url(&key, &[("X-Plex-Token", token.clone())]);
        Ok(PlaybackRequest {
            url: url.into(),
            headers: self.stream_headers(),
        })
    }

    /// The poster through Plex's photo transcoder, scaled to `max_width`.
    pub fn image_request(&self, item: &MediaItem, max_width: u32) -> Option<PlaybackRequest> {
        self.photo(item.primary_image_tag.as_deref(), max_width, 3, 2)
    }

    /// The fan art (`art`) through the photo transcoder, 16:9.
    pub fn backdrop_request(&self, item: &MediaItem, max_width: u32) -> Option<PlaybackRequest> {
        self.photo(item.backdrop_image_tag.as_deref(), max_width, 9, 16)
    }

    /// The title as a transparent picture (`clearLogo`), at most twice as wide as high.
    pub fn logo_request(&self, item: &MediaItem, max_width: u32) -> Option<PlaybackRequest> {
        self.photo(item.logo_image_tag.as_deref(), max_width, 1, 2)
    }

    fn photo(
        &self,
        path: Option<&str>,
        max_width: u32,
        num: u32,
        den: u32,
    ) -> Option<PlaybackRequest> {
        let path = path.filter(|t| t.starts_with('/'))?;
        let token = &self.session.as_ref()?.token;
        let w = max_width.clamp(64, 1920);
        let url = self.url(
            "/photo/:/transcode",
            &[
                ("width", w.to_string()),
                ("height", (w * num / den).to_string()),
                ("minSize", "1".to_owned()),
                ("upscale", "0".to_owned()),
                ("url", path.to_owned()),
                ("X-Plex-Token", token.clone()),
            ],
        );
        Some(PlaybackRequest {
            url: url.into(),
            headers: self.stream_headers(),
        })
    }

    pub fn subtitle_request(
        &self,
        _source: &MediaSource,
        stream: &MediaStream,
    ) -> Option<PlaybackRequest> {
        let key = stream
            .delivery_url
            .as_deref()
            .filter(|k| k.starts_with('/'))?;
        let token = &self.session.as_ref()?.token;
        let url = self.url(key, &[("X-Plex-Token", token.clone())]);
        Some(PlaybackRequest {
            url: url.into(),
            headers: self.stream_headers(),
        })
    }

    /// Plex timeline: the server marks watched at 90% by itself.
    pub async fn report(
        &self,
        kind: ReportKind,
        source: &MediaSource,
        position_ms: i64,
        play_session_id: Option<&str>,
        paused: bool,
    ) -> Result<(), Error> {
        let time = u64::try_from(position_ms)
            .ok()
            .and_then(|ms| viora_core::report_times(ms).ok())
            .ok_or(Error::InvalidResponse(String::new()))?
            .plex_ms;
        let state = match (kind, paused) {
            (ReportKind::Stopped, _) => "stopped",
            (_, true) => "paused",
            _ => "playing",
        };
        let mut query = vec![
            ("ratingKey", source.item_id.clone()),
            ("key", format!("/library/metadata/{}", source.item_id)),
            ("state", state.to_owned()),
            ("time", time),
            ("duration", source.runtime_ms.unwrap_or(0).to_string()),
        ];
        if let Some(id) = play_session_id {
            query.push(("X-Plex-Session-Identifier", id.to_owned()));
        }
        self.get("/:/timeline", &query, true)
            .await
            .map(drop)
            .or_else(|e| match e {
                // timeline often answers with an empty or XML body
                Error::InvalidResponse(_) => Ok(()),
                e => Err(e),
            })
    }

    pub async fn set_played(&self, item_id: &str, played: bool) -> Result<(), Error> {
        let path = if played {
            "/:/scrobble"
        } else {
            "/:/unscrobble"
        };
        let query = [
            ("identifier", "com.plexapp.plugins.library".to_owned()),
            ("key", item_id.to_owned()),
        ];
        self.get(path, &query, true)
            .await
            .map(drop)
            .or_else(|e| match e {
                Error::InvalidResponse(_) => Ok(()),
                e => Err(e),
            })
    }
}

struct Section {
    key: String,
    title: String,
    movies: bool,
    composite: Option<String>,
}

fn invalid(stage: &str, reason: &str) -> Error {
    let detail = format!("provider=plex stage={stage} reason={reason}");
    log::emit(Level::Warn, &detail);
    Error::InvalidResponse(detail)
}

// A genuine empty Plex page can omit Metadata. A malformed page must never
// turn into a successful empty or partial history/index and replace a snapshot.
fn metadata(container: &Value) -> Result<&[Value], Error> {
    let size = container.get("size");
    let total = container.get("totalSize");
    let rows = match container.get("Metadata") {
        Some(Value::Array(rows)) => rows.as_slice(),
        None if size.or(total).and_then(Value::as_u64) == Some(0) => &[],
        _ => return Err(invalid("metadata", "missing_array")),
    };
    if size.is_some_and(|n| n.as_u64() != Some(rows.len() as u64))
        || total.is_some_and(|n| {
            n.as_u64()
                .is_none_or(|t| t < rows.len() as u64 || (t > 0 && rows.is_empty()))
        })
    {
        return Err(invalid("metadata", "inconsistent_count"));
    }
    if rows.iter().any(|r| {
        !matches!(&r["ratingKey"], Value::Number(_))
            && r["ratingKey"].as_str().is_none_or(|s| s.trim().is_empty())
    }) {
        return Err(invalid("metadata", "missing_key"));
    }
    Ok(rows)
}

fn as_series(j: &Value) -> Option<MediaItem> {
    let parent = match j["type"].as_str() {
        Some("episode") if !j["grandparentRatingKey"].is_null() => serde_json::json!({
            "ratingKey": j["grandparentRatingKey"], "type": "show", "title": j["grandparentTitle"],
            "thumb": j["grandparentThumb"], "art": j["grandparentArt"],
            "contentRating": j["contentRating"], "addedAt": j["addedAt"],
        }),
        Some("season") if !j["parentRatingKey"].is_null() => serde_json::json!({
            "ratingKey": j["parentRatingKey"], "type": "show", "title": j["parentTitle"],
            "thumb": j["parentThumb"], "art": j["art"], "year": j["parentYear"],
            "contentRating": if j["contentRating"].is_null() { &j["parentContentRating"] } else { &j["contentRating"] },
            "addedAt": j["addedAt"],
        }),
        _ => return parse_item(j),
    };
    parse_item(&parent)
}

fn parse_item(j: &Value) -> Option<MediaItem> {
    let id = json_str(&j["ratingKey"])?;
    let kind = match j["type"].as_str() {
        Some("movie") => ItemKind::Movie,
        Some("show") => ItemKind::Series,
        Some("season") => ItemKind::Season,
        Some("episode") => ItemKind::Episode,
        _ => ItemKind::Other,
    };
    let guid = |scheme: &str| {
        j["Guid"].as_array()?.iter().find_map(|g| {
            let id = g["id"].as_str()?;
            id.strip_prefix(scheme)?
                .strip_prefix("://")
                .map(str::to_owned)
        })
    };
    let offset = j["viewOffset"].as_i64().unwrap_or(0);
    let played = if matches!(kind, ItemKind::Series | ItemKind::Season) {
        let leaves = j["leafCount"].as_i64().unwrap_or(0);
        leaves > 0 && j["viewedLeafCount"].as_i64().unwrap_or(0) >= leaves
    } else {
        j["viewCount"].as_i64().unwrap_or(0) > 0
    };
    let released = json_str(&j["originallyAvailableAt"]).unwrap_or_default();
    let first = |keys: &[&str]| keys.iter().find_map(|k| json_str(&j[*k]));
    Some(MediaItem {
        id,
        name: json_str(&j["title"]).unwrap_or_default(),
        original_title: json_str(&j["originalTitle"]),
        kind,
        year: json_i32(&j["year"]).or_else(|| released.get(..4)?.parse().ok()),
        premiere_ms: crate::time::parse_day_ms(&released),
        logo_image_tag: j["Image"].as_array().and_then(|all| {
            let logo = all.iter().find(|i| i["type"] == "clearLogo")?;
            json_str(&logo["url"])
        }),
        genres: j["Genre"]
            .as_array()
            .map(|g| g.iter().filter_map(|t| json_str(&t["tag"])).collect())
            .unwrap_or_default(),
        overview: json_str(&j["summary"]),
        tmdb_id: guid("tmdb"),
        imdb_id: guid("imdb"),
        tvdb_id: guid("tvdb"),
        added_ms: j["addedAt"].as_i64().and_then(|s| s.checked_mul(1000)),
        runtime_ms: j["duration"].as_i64(),
        community_rating: j["audienceRating"]
            .as_f64()
            .or_else(|| j["rating"].as_f64()),
        official_rating: first(&[
            "contentRating",
            "grandparentContentRating",
            "parentContentRating",
        ]),
        primary_image_tag: first(&["thumb", "parentThumb", "grandparentThumb"]),
        backdrop_image_tag: first(&["art", "grandparentArt", "parentArt"]),
        user_data: Some(UserData {
            position_ms: offset,
            played,
            favorite: false,
            last_played_ms: j["lastViewedAt"].as_i64().and_then(|s| s.checked_mul(1000)),
        }),
        series_id: json_str(if kind == ItemKind::Season {
            &j["parentRatingKey"]
        } else {
            &j["grandparentRatingKey"]
        }),
        series_name: json_str(if kind == ItemKind::Season {
            &j["parentTitle"]
        } else {
            &j["grandparentTitle"]
        }),
        season_id: if kind == ItemKind::Episode {
            json_str(&j["parentRatingKey"])
        } else {
            None
        },
        season_number: match kind {
            ItemKind::Episode => json_i32(&j["parentIndex"]),
            ItemKind::Season => json_i32(&j["index"]),
            _ => None,
        },
        episode_number: if kind == ItemKind::Episode {
            json_i32(&j["index"])
        } else {
            None
        },
        child_count: json_i32(if kind == ItemKind::Season {
            &j["leafCount"]
        } else {
            &j["childCount"]
        }),
    })
}

/// One Plex `Media` (version); its id is the first Part's id. A version
/// split into several files can only play the first one.
fn parse_source(item_id: &str, m: &Value) -> Option<MediaSource> {
    let parts = m["Part"].as_array()?;
    let part = parts.first()?;
    let streams = part["Stream"]
        .as_array()
        .map(|s| s.as_slice())
        .unwrap_or_default()
        .iter()
        .enumerate()
        .filter_map(|(i, s)| {
            let kind = match s["streamType"].as_i64() {
                Some(1) => StreamKind::Video,
                Some(2) => StreamKind::Audio,
                Some(3) => StreamKind::Subtitle,
                _ => return None,
            };
            let trc = s["colorTrc"]
                .as_str()
                .unwrap_or_default()
                .to_ascii_lowercase();
            let range = if s["DOVIPresent"] == true {
                VideoRange::DolbyVision
            } else if trc == "smpte2084" {
                VideoRange::Hdr10
            } else if trc == "arib-std-b67" {
                VideoRange::Hlg
            } else {
                VideoRange::Sdr
            };
            let key = json_str(&s["key"]);
            let codec = s["codec"]
                .as_str()
                .map(|c| match c.to_ascii_lowercase().as_str() {
                    "dca" => "dts".to_owned(),
                    c => c.to_owned(),
                });
            Some(MediaStream {
                guid: json_str(&s["id"]),
                index: json_i32(&s["index"])
                    .or_else(|| json_i32(&s["id"]))
                    .unwrap_or(i as i32),
                kind,
                codec,
                language: json_str(&s["languageCode"]).or_else(|| json_str(&s["language"])),
                title: json_str(&s["displayTitle"]).or_else(|| json_str(&s["title"])),
                is_default: s["default"] == true || s["selected"] == true,
                is_external: kind == StreamKind::Subtitle && key.is_some(),
                width: json_i32(&s["width"]),
                height: json_i32(&s["height"]),
                channels: json_i32(&s["channels"]),
                bit_depth: json_i32(&s["bitDepth"]),
                frame_rate: s["frameRate"].as_f64(),
                range,
                delivery_url: if kind == StreamKind::Subtitle {
                    key
                } else {
                    None
                },
            })
        })
        .collect();
    let file_name = part["file"]
        .as_str()
        .and_then(|f| f.rsplit(['/', '\\']).next());
    let mut name: Vec<String> = json_str(&m["title"])
        .or(file_name.map(str::to_owned))
        .into_iter()
        .collect();
    if parts.len() > 1 {
        name.push(format!("共 {} 段，只能播放第 1 段", parts.len()));
    }
    Some(MediaSource {
        id: json_str(&part["id"])?,
        item_id: item_id.to_owned(),
        container: json_str(&part["container"])
            .or_else(|| json_str(&m["container"]))
            .unwrap_or_default(),
        name: (!name.is_empty()).then(|| name.join(" · ")),
        size: part["size"].as_i64(),
        bitrate: m["bitrate"]
            .as_i64()
            .filter(|b| *b > 0)
            .and_then(|b| b.checked_mul(1000)),
        runtime_ms: if parts.len() > 1 {
            part["duration"].as_i64()
        } else {
            m["duration"].as_i64().or(part["duration"].as_i64())
        },
        is_remote: false,
        stream_key: json_str(&part["key"]),
        streams,
    })
}
