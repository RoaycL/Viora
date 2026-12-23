//! Provider-neutral models handed to the UI.

#[derive(Clone, Copy, Debug, PartialEq, Eq, uniffi::Enum)]
pub enum ServerKind {
    Emby,
    Jellyfin,
    Plex,
    Fnos,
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
pub struct Library {
    pub id: String,
    pub name: String,
    pub collection_type: Option<String>,
    pub primary_image_tag: Option<String>,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, uniffi::Enum)]
pub enum ItemKind {
    Movie,
    Series,
    Season,
    Episode,
    Other,
}

#[derive(Clone, Debug, Default, PartialEq, uniffi::Record)]
pub struct UserData {
    pub position_ms: i64,
    pub played: bool,
    pub favorite: bool,
}

#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct MediaItem {
    pub id: String,
    pub name: String,
    pub kind: ItemKind,
    pub year: Option<i32>,
    pub overview: Option<String>,
    pub tmdb_id: Option<String>,
    pub imdb_id: Option<String>,
    pub runtime_ms: Option<i64>,
    pub community_rating: Option<f64>,
    pub official_rating: Option<String>,
    pub primary_image_tag: Option<String>,
    pub backdrop_image_tag: Option<String>,
    pub user_data: Option<UserData>,
}
