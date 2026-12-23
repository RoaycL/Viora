//! Binding surface for the native apps (Kotlin via UniFFI, C# via
//! uniffi-bindgen-cs). One `ServerAccount` type for every provider, so the
//! UI never branches on the server kind. Behavior lives in the modules.
use std::sync::Arc;

use tokio::sync::RwLock;

use crate::emby::EmbyClient;
use crate::fnos::FnosClient;
use crate::models::{
    Library, MediaItem, MediaSource, MediaStream, PlaybackInfo, PlaybackRequest, PublicInfo,
    ReportKind, ServerKind, Session,
};
use crate::plex::{PlexClient, PlexPin};
use crate::{ClientIdentity, Error};

enum Client {
    Emby(EmbyClient),
    Plex(PlexClient),
    Fnos(FnosClient),
}

/// Calls the same method on whichever client this account holds.
macro_rules! dispatch {
    ($client:expr, $c:ident => $body:expr) => {
        match $client {
            Client::Emby($c) => $body,
            Client::Plex($c) => $body,
            Client::Fnos($c) => $body,
        }
    };
}

/// One server line and account. Create a new one when the address,
/// account or identity changes.
#[derive(uniffi::Object)]
pub struct ServerAccount {
    client: RwLock<Client>,
}

#[uniffi::export(async_runtime = "tokio")]
impl ServerAccount {
    /// For Plex, an empty `username` means `login` receives an account token.
    #[uniffi::constructor]
    pub fn new(
        kind: ServerKind,
        address: String,
        username: String,
        identity: ClientIdentity,
    ) -> Result<Arc<Self>, Error> {
        let client = match kind {
            ServerKind::Emby | ServerKind::Jellyfin => {
                Client::Emby(EmbyClient::new(kind, &address, &username, identity)?)
            }
            ServerKind::Plex => Client::Plex(PlexClient::new(&address, &username, identity)?),
            ServerKind::Fnos => Client::Fnos(FnosClient::new(&address, &username, identity)?),
        };
        Ok(Arc::new(Self {
            client: RwLock::new(client),
        }))
    }

    /// Restore a saved session (token from the platform credential store).
    pub async fn restore(&self, user_id: String, token: String) {
        dispatch!(&mut *self.client.write().await, c => c.set_session(&user_id, &token))
    }

    pub async fn device_id(&self) -> String {
        dispatch!(&*self.client.read().await, c => c.device_id().to_owned())
    }

    pub async fn public_info(&self) -> Result<PublicInfo, Error> {
        dispatch!(&*self.client.read().await, c => c.public_info().await)
    }

    // Emby/Plex lend the session, fnOS returns it owned.
    #[allow(clippy::map_clone)]
    pub async fn login(&self, password: String) -> Result<Session, Error> {
        dispatch!(&mut *self.client.write().await, c => c.login(&password).await.map(|s| s.clone()))
    }

    pub async fn libraries(&self) -> Result<Vec<Library>, Error> {
        dispatch!(&*self.client.read().await, c => c.libraries().await)
    }

    /// Complete library or an error; never a partial list.
    pub async fn library_items(&self, library_id: String) -> Result<Vec<MediaItem>, Error> {
        dispatch!(&*self.client.read().await, c => c.library_items(&library_id).await)
    }

    pub async fn resume(&self, limit: i32) -> Result<Vec<MediaItem>, Error> {
        dispatch!(&*self.client.read().await, c => c.resume(limit).await)
    }

    pub async fn latest(
        &self,
        library_id: Option<String>,
        limit: i32,
    ) -> Result<Vec<MediaItem>, Error> {
        dispatch!(&*self.client.read().await, c => c.latest(library_id.as_deref(), limit).await)
    }

    pub async fn item(&self, id: String) -> Result<MediaItem, Error> {
        dispatch!(&*self.client.read().await, c => c.item(&id).await)
    }

    pub async fn seasons(&self, series_id: String) -> Result<Vec<MediaItem>, Error> {
        dispatch!(&*self.client.read().await, c => c.seasons(&series_id).await)
    }

    pub async fn episodes(
        &self,
        series_id: String,
        season_id: Option<String>,
    ) -> Result<Vec<MediaItem>, Error> {
        dispatch!(&*self.client.read().await, c => c.episodes(&series_id, season_id.as_deref()).await)
    }

    pub async fn next_up(&self, series_id: String) -> Result<Option<MediaItem>, Error> {
        dispatch!(&*self.client.read().await, c => c.next_up(&series_id).await)
    }

    pub async fn playback_info(
        &self,
        item_id: String,
        is_playback: bool,
    ) -> Result<PlaybackInfo, Error> {
        dispatch!(&*self.client.read().await, c => c.playback_info(&item_id, is_playback).await)
    }

    pub async fn stream_request(
        &self,
        source: MediaSource,
        play_session_id: Option<String>,
    ) -> Result<PlaybackRequest, Error> {
        dispatch!(&*self.client.read().await, c => c.stream_request(&source, play_session_id.as_deref()))
    }

    pub async fn subtitle_request(
        &self,
        source: MediaSource,
        stream: MediaStream,
    ) -> Option<PlaybackRequest> {
        dispatch!(&*self.client.read().await, c => c.subtitle_request(&source, &stream))
    }

    /// Err on Stopped means unconfirmed: keep it queued and resend later.
    pub async fn report(
        &self,
        kind: ReportKind,
        source: MediaSource,
        position_ms: i64,
        play_session_id: Option<String>,
        paused: bool,
    ) -> Result<(), Error> {
        let session = play_session_id.as_deref();
        dispatch!(&*self.client.read().await, c => c.report(kind, &source, position_ms, session, paused).await)
    }

    pub async fn set_played(&self, item_id: String, played: bool) -> Result<(), Error> {
        dispatch!(&*self.client.read().await, c => c.set_played(&item_id, played).await)
    }

    /// Plex servers have no favorites: `Unsupported`.
    pub async fn set_favorite(&self, item_id: String, favorite: bool) -> Result<(), Error> {
        match &*self.client.read().await {
            Client::Emby(c) => c.set_favorite(&item_id, favorite).await,
            Client::Plex(_) => Err(Error::Unsupported),
            Client::Fnos(c) => c.set_favorite(&item_id, favorite).await,
        }
    }
}

/// plex.tv/link: show `code` on screen, then poll `plex_check_pin`.
#[uniffi::export(async_runtime = "tokio")]
pub async fn plex_create_pin(identity: ClientIdentity) -> Result<PlexPin, Error> {
    crate::plex::create_pin(&identity, None).await
}

/// The account token once linked (pass it to `login` with an empty username).
#[uniffi::export(async_runtime = "tokio")]
pub async fn plex_check_pin(identity: ClientIdentity, id: i64) -> Result<Option<String>, Error> {
    crate::plex::check_pin(&identity, id, None).await
}
