//! Viora shared engine. Owns everything below the UI that both native apps
//! need: media-server clients, aggregation, persistence and sync. The
//! Windows (WinUI) and Android TV (Kotlin) apps only draw UI, handle input
//! and drive the system video player.
//!
//! Pure decisions (paging completeness, resume, seek, segments, ...) live in
//! `viora-core`; this crate performs the I/O around them.
pub mod danmaku;
pub mod downloads;
pub mod emby;
mod error;
pub mod ffi;
pub mod fnos;
pub mod index;
pub mod index_gate;
pub mod lan_sync;
mod legacy;
mod legacy_media;
pub mod library;
pub mod lines;
pub mod local_stream;
pub mod log;
pub mod models;
pub mod net;
pub mod parental;
pub mod playback;
pub mod plex;
pub mod previews;
pub mod qr;
pub mod ratings;
pub mod reachability;
pub mod segments;
pub mod settings_sync;
pub mod store;
pub mod subtitles;
pub mod sync_payload;
pub mod time;
pub mod title;
pub mod tmdb;
pub mod update;
pub mod webdav;

uniffi::setup_scaffolding!("viora_engine");

pub use error::EngineError;
/// Short alias used inside the crate and by Rust callers.
pub use error::EngineError as Error;
pub use legacy_media::SegmentMark;

/// Identity sent to media servers. `install_id` is the per-install random id
/// (the stable app's `config.deviceId`); never derived from hardware.
#[derive(Clone, Debug, PartialEq, Eq, uniffi::Record)]
pub struct ClientIdentity {
    pub client_name: String,
    pub device_name: String,
    pub install_id: String,
    pub app_version: String,
    pub user_agent: String,
}

impl ClientIdentity {
    pub fn new(install_id: &str, device_name: &str, app_version: &str) -> Self {
        Self {
            client_name: "Viora".to_owned(),
            device_name: device_name.to_owned(),
            install_id: install_id.to_owned(),
            app_version: app_version.to_owned(),
            user_agent: format!("Viora/{app_version}"),
        }
    }
}
