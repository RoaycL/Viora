//! Binding surface for the native apps (Kotlin via UniFFI, C# via
//! uniffi-bindgen-cs). Thin wrappers only; behavior lives in the modules.
use std::sync::Arc;

use tokio::sync::RwLock;

use crate::emby::EmbyClient;
use crate::models::{Library, MediaItem, PublicInfo, ServerKind, Session};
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
}
