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
use crate::models::{ItemKind, Library, MediaItem, PublicInfo, ServerKind, Session, UserData};
use crate::{ClientIdentity, Error};

const TICKS_PER_MS: i64 = 10_000;
const PAGE_LIMIT: i32 = 100;
const BASE_FIELDS: &str =
    "ProductionYear,PremiereDate,ProviderIds,Overview,Genres,CommunityRating,\
OfficialRating,DateCreated,ChildCount,UserData,OriginalTitle,CriticRating";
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
        let path = format!("/Users/{}/Views", self.user_id()?);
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
        let path = format!("/Users/{}/Items", self.user_id()?);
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
