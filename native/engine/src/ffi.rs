//! Binding surface for the native apps (Kotlin via UniFFI, C# via
//! uniffi-bindgen-cs). Thin wrappers only; behavior lives in the modules.
use std::sync::Arc;

use tokio::sync::RwLock;

use crate::emby::EmbyClient;
use crate::models::{
    Library, MediaItem, MediaSource, MediaStream, PlaybackInfo, PlaybackRequest, PublicInfo,
    ReportKind, ServerKind, Session,
};
use crate::{ClientIdentity, Error};

/// One Emby/Jellyfin line and account. Create a new one when the address,
/// account or identity changes.
#[derive(uniffi::Object)]
pub struct EmbyAccount {
    client: RwLock<EmbyClient>,
}

#[uniffi::export(async_runtime = "tokio")]
impl EmbyAccount {
    #[uniffi::constructor]
    pub fn new(
        kind: ServerKind,
        address: String,
        username: String,
        identity: ClientIdentity,
    ) -> Result<Arc<Self>, Error> {
        let client = EmbyClient::new(kind, &address, &username, identity)?;
        Ok(Arc::new(Self {
            client: RwLock::new(client),
        }))
    }

    /// Restore a saved session (token from the platform credential store).
    pub async fn restore(&self, user_id: String, token: String) {
        self.client.write().await.set_session(&user_id, &token);
    }

    pub async fn device_id(&self) -> String {
        self.client.read().await.device_id().to_owned()
    }

    pub async fn public_info(&self) -> Result<PublicInfo, Error> {
        self.client.read().await.public_info().await
    }

    pub async fn login(&self, password: String) -> Result<Session, Error> {
        self.client.write().await.login(&password).await.cloned()
    }

    pub async fn libraries(&self) -> Result<Vec<Library>, Error> {
        self.client.read().await.libraries().await
    }

    /// Complete library or an error; never a partial list.
    pub async fn library_items(&self, library_id: String) -> Result<Vec<MediaItem>, Error> {
        self.client.read().await.library_items(&library_id).await
    }

    pub async fn resume(&self, limit: i32) -> Result<Vec<MediaItem>, Error> {
        self.client.read().await.resume(limit).await
    }

    pub async fn latest(
        &self,
        library_id: Option<String>,
        limit: i32,
    ) -> Result<Vec<MediaItem>, Error> {
        self.client
            .read()
            .await
            .latest(library_id.as_deref(), limit)
            .await
    }

    pub async fn item(&self, id: String) -> Result<MediaItem, Error> {
        self.client.read().await.item(&id).await
    }

    pub async fn seasons(&self, series_id: String) -> Result<Vec<MediaItem>, Error> {
        self.client.read().await.seasons(&series_id).await
    }

    pub async fn episodes(
        &self,
        series_id: String,
        season_id: Option<String>,
    ) -> Result<Vec<MediaItem>, Error> {
        self.client
            .read()
            .await
            .episodes(&series_id, season_id.as_deref())
            .await
    }

    pub async fn next_up(&self, series_id: String) -> Result<Option<MediaItem>, Error> {
        self.client.read().await.next_up(&series_id).await
    }

    pub async fn playback_info(
        &self,
        item_id: String,
        is_playback: bool,
    ) -> Result<PlaybackInfo, Error> {
        self.client
            .read()
            .await
            .playback_info(&item_id, is_playback)
            .await
    }

    pub async fn stream_request(
        &self,
        source: MediaSource,
        play_session_id: Option<String>,
    ) -> Result<PlaybackRequest, Error> {
        self.client
            .read()
            .await
            .stream_request(&source, play_session_id.as_deref())
    }

    pub async fn subtitle_request(
        &self,
        source: MediaSource,
        stream: MediaStream,
    ) -> Option<PlaybackRequest> {
        self.client.read().await.subtitle_request(&source, &stream)
    }

    pub async fn report(
        &self,
        kind: ReportKind,
        source: MediaSource,
        position_ms: i64,
        play_session_id: Option<String>,
        paused: bool,
    ) -> Result<(), Error> {
        let client = self.client.read().await;
        client
            .report(
                kind,
                &source,
                position_ms,
                play_session_id.as_deref(),
                paused,
            )
            .await
    }

    pub async fn set_played(&self, item_id: String, played: bool) -> Result<(), Error> {
        self.client.read().await.set_played(&item_id, played).await
    }

    pub async fn set_favorite(&self, item_id: String, favorite: bool) -> Result<(), Error> {
        self.client
            .read()
            .await
            .set_favorite(&item_id, favorite)
            .await
    }
}
