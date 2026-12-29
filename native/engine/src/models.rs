//! Provider-neutral models handed to the UI.

/// A named place in a file, for the player's chapter menu.
#[derive(Clone, Debug, PartialEq, Eq, uniffi::Record)]
pub struct Chapter {
    pub name: String,
    pub start_ms: i64,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, uniffi::Enum)]
pub enum ServerKind {
    Emby,
    Jellyfin,
    Plex,
    Fnos,
}

impl ServerKind {
    /// The stable app's name for the kind (config files, account scopes).
    pub fn key(self) -> &'static str {
        match self {
            Self::Emby => "emby",
            Self::Jellyfin => "jellyfin",
            Self::Plex => "plex",
            Self::Fnos => "fnos",
        }
    }

    /// Unknown names are Emby, like the stable app.
    pub fn from_key(key: &str) -> Self {
        [Self::Jellyfin, Self::Plex, Self::Fnos]
            .into_iter()
            .find(|k| k.key() == key)
            .unwrap_or(Self::Emby)
    }
}

#[derive(Clone, Debug, PartialEq, Eq, uniffi::Record)]
pub struct PublicInfo {
    pub server_id: String,
    pub server_name: String,
    pub version: String,
    /// What the server says it is. Jellyfin reports ProductName "Jellyfin Server".
    pub kind: ServerKind,
}

/// A signed-in account. The token is a secret: the host stores it in the
/// platform credential store, never in logs or plain config.
#[derive(Clone, PartialEq, Eq, uniffi::Record)]
pub struct Session {
    pub user_id: String,
    pub token: String,
    pub device_id: String,
}

impl std::fmt::Debug for Session {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("Session")
            .field("user_id", &self.user_id)
            .field("token", &"<redacted>")
            .field("device_id", &self.device_id)
            .finish()
    }
}

#[derive(Clone, Debug, PartialEq, Eq, uniffi::Record)]
pub struct MediaLibrary {
    pub id: String,
    pub name: String,
    pub collection_type: Option<String>,
    pub primary_image_tag: Option<String>,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, serde::Serialize, serde::Deserialize, uniffi::Enum)]
pub enum ItemKind {
    Movie,
    Series,
    Season,
    Episode,
    Other,
}

#[derive(
    Clone, Debug, Default, PartialEq, serde::Serialize, serde::Deserialize, uniffi::Record,
)]
pub struct UserData {
    pub position_ms: i64,
    pub played: bool,
    pub favorite: bool,
    /// When it was last watched on that server (ms since epoch), if the server says.
    #[serde(default)]
    #[uniffi(default = None)]
    pub last_played_ms: Option<i64>,
}

#[derive(Clone, Debug, PartialEq, serde::Serialize, serde::Deserialize, uniffi::Record)]
pub struct MediaItem {
    pub id: String,
    pub name: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub original_title: Option<String>,
    pub kind: ItemKind,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub year: Option<i32>,
    pub genres: Vec<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub overview: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub tmdb_id: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub imdb_id: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub tvdb_id: Option<String>,
    /// When it reached the library; for a series, when its newest episode did.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub added_ms: Option<i64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub runtime_ms: Option<i64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub community_rating: Option<f64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub official_rating: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub primary_image_tag: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub backdrop_image_tag: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub user_data: Option<UserData>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub series_id: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub series_name: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub season_id: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub season_number: Option<i32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub episode_number: Option<i32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub child_count: Option<i32>,
    /// When it came out (midnight UTC of that day).
    #[uniffi(default = None)]
    #[serde(skip_serializing_if = "Option::is_none")]
    pub premiere_ms: Option<i64>,
    /// The title as a picture (Emby, Jellyfin: its tag; Plex: its path).
    #[uniffi(default = None)]
    #[serde(skip_serializing_if = "Option::is_none")]
    pub logo_image_tag: Option<String>,
}

#[derive(serde::Serialize, serde::Deserialize, Clone, Copy, Debug, PartialEq, Eq, uniffi::Enum)]
pub enum StreamKind {
    Video,
    Audio,
    Subtitle,
    Other,
}

#[derive(serde::Serialize, serde::Deserialize, Clone, Copy, Debug, PartialEq, Eq, uniffi::Enum)]
pub enum VideoRange {
    Sdr,
    Hdr10,
    Hdr10Plus,
    Hlg,
    DolbyVision,
}

#[derive(serde::Serialize, serde::Deserialize, Clone, Debug, PartialEq, uniffi::Record)]
pub struct MediaStream {
    pub index: i32,
    /// Provider stream id where it has one (fnOS reports progress with it).
    pub guid: Option<String>,
    pub kind: StreamKind,
    pub codec: Option<String>,
    pub language: Option<String>,
    pub title: Option<String>,
    pub is_default: bool,
    pub is_external: bool,
    pub width: Option<i32>,
    pub height: Option<i32>,
    pub channels: Option<i32>,
    pub bit_depth: Option<i32>,
    pub frame_rate: Option<f64>,
    pub range: VideoRange,
    /// Server-relative or absolute; resolve with `subtitle_request`.
    pub delivery_url: Option<String>,
}

/// One playable version of an item.
#[derive(serde::Serialize, serde::Deserialize, Clone, Debug, PartialEq, uniffi::Record)]
pub struct MediaSource {
    pub id: String,
    pub item_id: String,
    pub container: String,
    pub name: Option<String>,
    pub size: Option<i64>,
    pub bitrate: Option<i64>,
    pub runtime_ms: Option<i64>,
    pub is_remote: bool,
    /// Provider path for the file (Plex part key); None builds the default.
    pub stream_key: Option<String>,
    pub streams: Vec<MediaStream>,
}

#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct PlaybackInfo {
    pub sources: Vec<MediaSource>,
    pub play_session_id: Option<String>,
}

#[derive(Clone, Debug, PartialEq, Eq, uniffi::Record)]
pub struct Header {
    pub name: String,
    pub value: String,
}

/// Both the URL and headers may contain credentials (e.g. fnOS Authorization).
#[derive(Clone, PartialEq, Eq, uniffi::Record)]
pub struct PlaybackRequest {
    pub url: String,
    pub headers: Vec<Header>,
}

impl std::fmt::Debug for PlaybackRequest {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        // The URL may carry api_key.
        f.debug_struct("PlaybackRequest")
            .field("header_count", &self.headers.len())
            .finish_non_exhaustive()
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, uniffi::Enum)]
pub enum ReportKind {
    Start,
    Progress,
    Stopped,
}

/// A subtitle the media server can fetch with its own plugins.
#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct RemoteSubtitle {
    pub id: String,
    pub name: String,
    pub provider: String,
    pub format: Option<String>,
    pub language: Option<String>,
    pub downloads: Option<i64>,
    pub rating: Option<f64>,
}

/// In episode order, prefer a resumable regular episode (including a Plex
/// rewatch), otherwise the first one after the last played episode.
pub(crate) fn next_regular(episodes: Vec<MediaItem>) -> Option<MediaItem> {
    let mut next = None;
    for ep in episodes
        .into_iter()
        .filter(|e| e.season_number.unwrap_or(1) > 0)
    {
        match ep.user_data.as_ref() {
            Some(u) if u.position_ms > 0 => return Some(ep),
            Some(u) if u.played => next = None,
            _ if next.is_none() => next = Some(ep),
            _ => {}
        }
    }
    next
}
