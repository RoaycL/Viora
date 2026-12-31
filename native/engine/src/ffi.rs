//! Binding surface for the native apps (Kotlin via UniFFI, C# via
//! uniffi-bindgen-cs). One `ServerAccount` type for every provider, so the
//! UI never branches on the server kind. Arguments are checked here, before
//! any request, and every failure is logged with the operation that failed.
use std::collections::HashSet;
use std::sync::{Arc, OnceLock};

use tokio::sync::RwLock;

use crate::emby::EmbyClient;
use crate::fnos::FnosClient;
use crate::index::PageSink;
use crate::library::{LibraryPage, LibrarySort};
use crate::log::{self, Level};
use crate::models::{
    Chapter, ItemKind, MediaItem, MediaLibrary, MediaSource, MediaStream, PlaybackInfo,
    PlaybackRequest, PublicInfo, ReportKind, ServerKind, Session,
};
use crate::plex::{PlexClient, PlexPin};
use crate::segments::{self, Lookup, SegmentConfig, SegmentResult};
use crate::store::Store;
use crate::{ClientIdentity, Error};

pub(crate) enum Client {
    Emby(EmbyClient),
    Plex(PlexClient),
    Fnos(FnosClient),
}

/// Calls the same method on whichever client this account holds; a
/// failure is logged and named `provider.op`.
macro_rules! dispatch {
    ($client:expr, $op:expr, $c:ident => $body:expr) => {{
        let client = $client;
        let name = client.name();
        let result = match client {
            Client::Emby($c) => $body,
            Client::Plex($c) => $body,
            Client::Fnos($c) => $body,
        };
        traced(name, $op, result)
    }};
}

impl Client {
    fn subtitle(&self, source: &MediaSource, stream: &MediaStream) -> Option<PlaybackRequest> {
        match self {
            Client::Emby(c) => c.subtitle_request(source, stream),
            Client::Plex(c) => c.subtitle_request(source, stream),
            Client::Fnos(c) => c.subtitle_request(source, stream),
        }
    }

    fn name(&self) -> &'static str {
        match self {
            Client::Emby(c) => c.provider(),
            Client::Plex(_) => "plex",
            Client::Fnos(_) => "fnos",
        }
    }

    pub(crate) async fn search(&self, term: &str, limit: i32) -> Result<Vec<MediaItem>, Error> {
        dispatch!(self, "search", c => c.search(term, limit).await)
    }

    pub(crate) async fn search_provider_ids(&self, ids: &str) -> Result<Vec<MediaItem>, Error> {
        let Client::Emby(c) = self else {
            return Ok(Vec::new());
        };
        let reply = c.search_provider_ids(ids).await;
        match reply {
            // Older servers can reject this optional filter.
            Err(Error::InvalidArgument(_) | Error::ItemUnavailable(_)) => Ok(Vec::new()),
            other => traced(self.name(), "search_provider_ids", other),
        }
    }

    async fn resume(&self, limit: i32) -> Result<Vec<MediaItem>, Error> {
        dispatch!(self, "resume", c => c.resume(limit).await)
    }

    async fn recently_played(&self, limit: i32) -> Result<Vec<MediaItem>, Error> {
        dispatch!(self, "recently_played", c => c.recently_played(limit).await)
    }
}

fn traced<T>(provider: &str, op: &str, result: Result<T, Error>) -> Result<T, Error> {
    result.map_err(|e| {
        let e = e.context(&format!("{provider}.{op}"));
        log::emit(
            Level::Warn,
            &format!(
                "operation={op} provider={provider} outcome=failed errorCode={}",
                e.code()
            ),
        );
        e
    })
}

/// An id the server gave us; blank would address a list instead of an item.
fn id_arg(name: &str, value: &str) -> Result<(), Error> {
    if value.trim().is_empty() {
        return Err(Error::InvalidArgument(format!("{name} is empty")));
    }
    Ok(())
}

fn chapter_menu(all: Vec<segments::ServerChapter>) -> Vec<Chapter> {
    let mut out: Vec<Chapter> = all
        .into_iter()
        .filter(|c| {
            !matches!(
                c.marker.as_deref(),
                Some("IntroStart" | "IntroEnd" | "CreditsStart")
            )
        })
        .map(|c| Chapter {
            name: c.name.trim().to_owned(),
            start_ms: c.start_ms.max(0),
        })
        .collect();
    out.sort_by_key(|c| c.start_ms);
    out.dedup_by_key(|c| c.start_ms);
    if out.len() < 2 {
        out.clear();
    }
    out
}

fn limit_arg(limit: i32) -> Result<(), Error> {
    if !(1..=100).contains(&limit) {
        return Err(Error::InvalidArgument(format!(
            "limit {limit} is outside 1..=100"
        )));
    }
    Ok(())
}

/// One server line and account. Create a new one when the address,
/// account or identity changes.
#[derive(uniffi::Object)]
pub struct ServerAccount {
    client: RwLock<Client>,
    ratings_scope: OnceLock<String>,
    address: String,
    kind: ServerKind,
    username: String,
}

impl Drop for ServerAccount {
    fn drop(&mut self) {
        self.forget_ratings();
    }
}

impl ServerAccount {
    fn user_id(client: &Client) -> Option<String> {
        match client {
            Client::Emby(c) => c.session().map(|s| s.user_id.clone()),
            Client::Plex(c) => c.session().map(|s| s.user_id.clone()),
            Client::Fnos(c) => c.session().map(|s| s.user_id),
        }
    }

    // Plex and fnOS reuse the device ID across servers. A marker read must
    // belong to the current server and signed-in user, including after restore.
    fn segment_scope(&self, client: &Client) -> String {
        crate::store::account_scope(
            self.address.clone(),
            self.kind,
            self.username.clone(),
            Self::user_id(client),
        )
    }

    fn verify_owner(&self, client: &Client, server: &str, scope: &str) -> Result<(), Error> {
        let user = Self::user_id(client);
        if user.is_none() {
            return Err(Error::NotSignedIn("a signed-in account is required".into()));
        }
        if crate::store::account_scope(server.into(), self.kind, self.username.clone(), user)
            != scope
        {
            return Err(Error::InvalidArgument(
                "account_scope does not match the signed-in account and server_id".into(),
            ));
        }
        Ok(())
    }

    pub(crate) fn playback_owner(&self, server: &str, scope: &str) -> Result<(), Error> {
        let client = self
            .client
            .try_read()
            .map_err(|_| Error::Cancelled("account is changing".into()))?;
        self.verify_owner(&client, server, scope)
    }

    // Hold the same client read guard through validation and delivery. A login
    // cannot redirect an already queued stop to the new account.
    pub(crate) async fn deliver(&self, event: &crate::playback::Delivery<'_>) -> Result<(), Error> {
        let client = self.client.read().await;
        self.verify_owner(&client, event.server, event.scope)?;
        if let Client::Fnos(c) = &*client {
            if event.replay {
                return traced(
                    "fnos",
                    "replay",
                    c.record_saved(event.source, event.position_ms).await,
                );
            }
        }
        dispatch!(&*client, "report", c => c.report(event.kind, event.source, event.position_ms, event.session, event.paused).await)
    }

    /// A server object can be reused for another login. Reads and resets
    /// below run under the corresponding client read and write guards.
    fn scope(&self) -> &str {
        self.ratings_scope.get_or_init(|| crate::net::random_hex(2))
    }

    fn forget_ratings(&self) {
        if let Some(scope) = self.ratings_scope.get() {
            crate::parental::forget(scope);
        }
    }

    // One read guard for every term and the optional ID query. A restore
    // must not mix results from different users into a single list.
    pub(crate) async fn copy_client(&self) -> tokio::sync::RwLockReadGuard<'_, Client> {
        self.client.read().await
    }

    pub(crate) fn kids(&self, items: Vec<MediaItem>) -> Vec<MediaItem> {
        crate::parental::filter(self.scope(), items)
    }

    /// Check ownership before taking a sync ticket. Hold one read guard across
    /// the provider calls so restore/login cannot mix two users in a snapshot.
    pub(crate) async fn index_client(
        &self,
        server: &str,
        scope: &str,
    ) -> Result<tokio::sync::RwLockReadGuard<'_, Client>, Error> {
        id_arg("sync_index server_id", server)?;
        let client = self.client.read().await;
        self.verify_owner(&client, server, scope)
            .map_err(|e| e.context("sync_index"))?;
        Ok(client)
    }
}

impl Client {
    pub(crate) async fn libraries(&self) -> Result<Vec<MediaLibrary>, Error> {
        dispatch!(self, "libraries", c => c.libraries().await)
    }

    async fn library_page(
        &self,
        library: &MediaLibrary,
        sort: LibrarySort,
        start: i32,
        limit: i32,
    ) -> Result<(Vec<MediaItem>, i32), Error> {
        dispatch!(self, "library_page", c => c.library_page(library, sort, start, limit).await)
    }

    /// The whole library without kids-mode filtering: the index keeps every
    /// title and filters when it is read.
    pub(crate) async fn library_items_unfiltered(
        &self,
        library: &MediaLibrary,
    ) -> Result<Vec<MediaItem>, Error> {
        let result = match self {
            Client::Emby(c) => c.library_items(&library.id).await,
            Client::Plex(c) => c.section_items(library).await,
            Client::Fnos(c) => c.library_items(&library.id).await,
        };
        traced(self.name(), "library_items", result)
    }

    /// Index sync: one library, page by page into `sink`.
    pub(crate) async fn stream_library(
        &self,
        library: &MediaLibrary,
        sink: &mut PageSink<'_>,
    ) -> Result<(), Error> {
        let result = match self {
            Client::Emby(c) => c.stream_library(&library.id, sink).await,
            Client::Plex(c) => c.stream_section(library, sink).await,
            Client::Fnos(c) => c.stream_library(&library.id, sink).await,
        };
        traced(self.name(), "library_items", result)
    }

    /// Index sync: items saved since `since_ms` across the account into
    /// `sink`. False when the provider can't filter by date (then sync reads
    /// every library).
    pub(crate) async fn stream_changed_since(
        &self,
        since_ms: i64,
        sink: &mut PageSink<'_>,
    ) -> Result<bool, Error> {
        match self {
            Client::Emby(c) => traced(
                c.provider(),
                "changed_since",
                c.stream_changed_since(since_ms, sink).await.map(|()| true),
            ),
            Client::Plex(_) | Client::Fnos(_) => Ok(false),
        }
    }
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
        if identity.install_id.trim().is_empty() {
            return Err(Error::InvalidArgument(
                "identity.install_id is empty: use Store.device_id()".into(),
            ));
        }
        if kind != ServerKind::Plex && username.trim().is_empty() {
            return Err(Error::InvalidArgument(format!(
                "{} needs a username",
                kind.key()
            )));
        }
        let client = match kind {
            ServerKind::Emby | ServerKind::Jellyfin => {
                Client::Emby(EmbyClient::new(kind, &address, &username, identity)?)
            }
            ServerKind::Plex => Client::Plex(PlexClient::new(&address, &username, identity)?),
            ServerKind::Fnos => Client::Fnos(FnosClient::new(&address, &username, identity)?),
        };
        Ok(Arc::new(Self {
            client: RwLock::new(client),
            ratings_scope: OnceLock::new(),
            address,
            kind,
            username,
        }))
    }

    /// Restore a saved session (token from the platform credential store).
    pub async fn restore(&self, user_id: String, token: String) -> Result<(), Error> {
        id_arg("user_id", &user_id)?;
        id_arg("token", &token)?;
        let mut client = self.client.write().await;
        if Self::user_id(&client).as_deref() != Some(&user_id) {
            self.forget_ratings();
        }
        match &mut *client {
            Client::Emby(c) => c.set_session(&user_id, &token),
            Client::Plex(c) => c.set_session(&user_id, &token),
            Client::Fnos(c) => c.set_session(&user_id, &token),
        }
        Ok(())
    }

    /// The saved password, so a restored session whose token stops working
    /// signs in again by itself (Emby, Jellyfin, fnOS) instead of failing
    /// until the user signs in by hand. Memory only; `login` keeps it too.
    pub async fn remember_password(&self, password: String) {
        // A read guard: an index sync holds one for minutes, and a waiting
        // writer would stall every other call on this account meanwhile.
        match &*self.client.read().await {
            Client::Emby(c) => c.remember_password(&password),
            Client::Fnos(c) => c.remember_password(&password),
            Client::Plex(_) => {}
        }
    }

    /// The session in use now: after an automatic sign-in it differs from the
    /// one restored, and the host saves it for the next start.
    pub async fn session(&self) -> Option<Session> {
        match &*self.client.read().await {
            Client::Emby(c) => c.session(),
            Client::Plex(c) => c.session().cloned(),
            Client::Fnos(c) => c.session(),
        }
    }

    pub async fn device_id(&self) -> String {
        match &*self.client.read().await {
            Client::Emby(c) => c.device_id().to_owned(),
            Client::Plex(c) => c.device_id().to_owned(),
            Client::Fnos(c) => c.device_id().to_owned(),
        }
    }

    pub async fn public_info(&self) -> Result<PublicInfo, Error> {
        dispatch!(&*self.client.read().await, "public_info", c => c.public_info().await)
    }

    /// Holds the account for the length of the sign-in: other calls on it wait.
    // Emby/Plex lend the session, fnOS returns it owned.
    #[allow(clippy::map_clone)]
    pub async fn login(&self, password: String) -> Result<Session, Error> {
        let mut client = self.client.write().await;
        let previous = Self::user_id(&client);
        let signed =
            dispatch!(&mut *client, "login", c => c.login(&password).await.map(|s| s.clone()))?;
        if previous.as_deref() != Some(&signed.user_id) {
            self.forget_ratings();
        }
        Ok(signed)
    }

    pub async fn libraries(&self) -> Result<Vec<MediaLibrary>, Error> {
        self.client.read().await.libraries().await
    }

    /// Complete library or an error; never a partial list.
    pub async fn library_items(&self, library_id: String) -> Result<Vec<MediaItem>, Error> {
        id_arg("library_id", &library_id)?;
        let client = self.client.read().await;
        dispatch!(&*client, "library_items", c => c.library_items(&library_id).await)
            .map(|v| self.kids(v))
    }

    /// Start at zero. Small libraries return as one local-sort snapshot.
    /// Continue larger ones with next_start and the same server sort.
    pub async fn library_page(
        &self,
        library: MediaLibrary,
        sort: LibrarySort,
        start: i32,
        limit: i32,
    ) -> Result<LibraryPage, Error> {
        id_arg("library_id", &library.id)?;
        limit_arg(limit)?;
        if !(0..viora_core::catalog::MAX_LIBRARY_ROWS).contains(&start) {
            return Err(Error::InvalidArgument("invalid library offset".into()));
        }
        let client = self.client.read().await;
        let result = crate::library::browse(
            start,
            limit,
            |offset| client.library_page(&library, sort, offset, limit),
            |items| self.kids(items),
        )
        .await;
        // Unsupported ordering is a capability issue. Transport failures must
        // remain retryable and must never trigger an unbounded fallback.
        if start == 0 && matches!(result, Err(Error::Unsupported(_))) {
            let items = client.library_items_unfiltered(&library).await?;
            return Ok(LibraryPage {
                total: items.len() as i32,
                items: self.kids(items),
                next_start: None,
                paged: false,
            });
        }
        result
    }

    pub async fn resume(&self, limit: i32) -> Result<Vec<MediaItem>, Error> {
        limit_arg(limit)?;
        let client = self.client.read().await;
        Ok(self.kids(client.resume(limit).await?))
    }

    pub async fn latest(
        &self,
        library_id: Option<String>,
        limit: i32,
    ) -> Result<Vec<MediaItem>, Error> {
        limit_arg(limit)?;
        if let Some(id) = &library_id {
            id_arg("library_id", id)?;
        }
        let client = self.client.read().await;
        dispatch!(&*client, "latest", c => c.latest(library_id.as_deref(), limit).await)
            .map(|v| self.kids(v))
    }

    /// 「最近看过」: watched films and episodes, last played first.
    pub async fn recently_played(&self, limit: i32) -> Result<Vec<MediaItem>, Error> {
        limit_arg(limit)?;
        let client = self.client.read().await;
        Ok(self.kids(client.recently_played(limit).await?))
    }

    /// Continue Watching followed by Recently Played, up to `limit` each.
    /// Each visible ID appears once, with the resume entry taking precedence.
    pub async fn watch_history(&self, limit: i32) -> Result<Vec<MediaItem>, Error> {
        limit_arg(limit)?;
        let client = self.client.read().await;
        let items = if let Client::Fnos(c) = &*client {
            traced(client.name(), "watch_history", c.watch_history(limit).await)?
        } else {
            let (mut resume, recent) =
                tokio::try_join!(client.resume(limit), client.recently_played(limit))?;
            resume.extend(recent);
            resume
        };
        let mut visible = self.kids(items);
        let mut seen = HashSet::with_capacity(visible.len());
        visible.retain(|item| seen.insert(item.id.clone()));
        Ok(visible)
    }

    /// Every favorite, complete or an error. Plex servers have none (empty).
    pub async fn favorites(&self) -> Result<Vec<MediaItem>, Error> {
        let client = self.client.read().await;
        let result = match &*client {
            Client::Emby(c) => c.favorites().await,
            Client::Plex(_) => Ok(vec![]),
            Client::Fnos(c) => c.favorites().await,
        };
        traced(client.name(), "favorites", result).map(|v| self.kids(v))
    }

    /// Films and series the server itself finds by name: for what the local
    /// index doesn't have (switched off, or not read yet).
    pub async fn search(&self, query: String, limit: i32) -> Result<Vec<MediaItem>, Error> {
        limit_arg(limit)?;
        let term = query.trim();
        if term.is_empty() {
            return Ok(vec![]);
        }
        let client = self.client.read().await;
        client.search(term, limit).await.map(|v| self.kids(v))
    }

    pub async fn item(&self, id: String) -> Result<MediaItem, Error> {
        id_arg("id", &id)?;
        dispatch!(&*self.client.read().await, "item", c => c.item(&id).await)
    }

    /// Local-only startup probe. Never fetch the series, markers or providers.
    pub async fn cached_segments(
        &self,
        store: Arc<Store>,
        item: MediaItem,
        source_id: String,
        duration_ms: i64,
        config: SegmentConfig,
    ) -> Result<Vec<segments::SkipSegment>, Error> {
        id_arg("item.id", &item.id)?;
        let Some(lookup) = Lookup::new(&item, &item, duration_ms) else {
            return Ok(vec![]);
        };
        let client = self.client.read().await;
        let account = self.segment_scope(&client);
        Ok(segments::cached(&store, &config, &lookup, &account, &source_id)?.unwrap_or_default())
    }

    /// Intro / recap / credits / preview times for one file, from the server's
    /// markers, the online databases and chapter names (see `segments`).
    /// Ask after playback starts; it answers within the timeout either way.
    /// `duration_ms` is the length of the file being played.
    pub async fn segments(
        &self,
        store: Arc<Store>,
        item: MediaItem,
        source_id: String,
        duration_ms: i64,
        config: SegmentConfig,
    ) -> Result<SegmentResult, Error> {
        id_arg("item.id", &item.id)?;
        if duration_ms < 0 {
            return Err(Error::InvalidArgument(format!(
                "duration_ms {duration_ms} < 0"
            )));
        }
        if config.timeout_ms < 0 {
            return Err(Error::InvalidArgument(format!(
                "timeout_ms {} < 0",
                config.timeout_ms
            )));
        }
        let client = self.client.read().await;
        // The databases know a series by the series' ids, not the episode's.
        let online = config.providers.iter().any(|p| p.enabled);
        let title = match (&item.kind, &item.series_id) {
            (ItemKind::Episode, Some(series)) if online && !series.trim().is_empty() => {
                let read = dispatch!(&*client, "item", c => c.item(series).await);
                read.ok()
                    .filter(|title| title.kind == ItemKind::Series && title.id == *series)
                    .unwrap_or_else(|| MediaItem {
                        tmdb_id: None,
                        imdb_id: None,
                        ..item.clone()
                    })
            }
            (ItemKind::Episode, _) => MediaItem {
                tmdb_id: None,
                imdb_id: None,
                ..item.clone()
            },
            _ => item.clone(),
        };
        let Some(lookup) = Lookup::new(&item, &title, duration_ms) else {
            return Ok(SegmentResult {
                segments: Vec::new(),
                failures: Vec::new(),
                from_cache: false,
            });
        };
        let account = self.segment_scope(&client);
        let markers = async { dispatch!(&*client, "markers", c => c.markers(&item.id).await) };
        segments::resolve(
            &store,
            &config,
            &lookup,
            &account,
            &source_id,
            concat!("Viora/", env!("CARGO_PKG_VERSION")),
            markers,
        )
        .await
    }

    pub async fn seasons(&self, series_id: String) -> Result<Vec<MediaItem>, Error> {
        id_arg("series_id", &series_id)?;
        let client = self.client.read().await;
        dispatch!(&*client, "seasons", c => c.seasons(&series_id).await).map(|v| self.kids(v))
    }

    pub async fn episodes(
        &self,
        series_id: String,
        season_id: Option<String>,
    ) -> Result<Vec<MediaItem>, Error> {
        id_arg("series_id", &series_id)?;
        if let Some(id) = &season_id {
            id_arg("season_id", id)?;
        }
        let client = self.client.read().await;
        dispatch!(&*client, "episodes", c => c.episodes(&series_id, season_id.as_deref()).await)
            .map(|v| self.kids(v))
    }

    pub async fn next_up(&self, series_id: String) -> Result<Option<MediaItem>, Error> {
        id_arg("series_id", &series_id)?;
        let client = self.client.read().await;
        dispatch!(&*client, "next_up", c => c.next_up(&series_id).await)
            .map(|n| n.filter(|i| crate::parental::keep(self.scope(), i)))
    }

    /// A static stream for a local trailer only. Keep the account locked from
    /// discovery through URL creation. Previews never start a playback session.
    pub async fn local_trailer(&self, item_id: String) -> Result<Option<PlaybackRequest>, Error> {
        id_arg("item_id", &item_id)?;
        let client = self.client.read().await;
        let Client::Emby(c) = &*client else {
            return Ok(None);
        };
        let result = tokio::time::timeout(
            std::time::Duration::from_secs(5),
            c.local_trailer(&item_id, self.scope()),
        )
        .await
        .unwrap_or_else(|_| Err(Error::Timeout("trailer lookup exceeded 5s".into())));
        traced(client.name(), "local_trailer", result)
    }

    /// One metadata read for a shelf. Never prepare playback or open live streams.
    pub async fn versions_of(&self, item_ids: Vec<String>) -> Result<Vec<MediaSource>, Error> {
        if item_ids.is_empty() {
            return Ok(vec![]);
        }
        if item_ids.len() > 50 {
            return Err(Error::InvalidArgument("at most 50 item_ids".into()));
        }
        for id in &item_ids {
            id_arg("item_id", id)?;
            if id.contains(',') {
                return Err(Error::InvalidArgument("item_id contains a comma".into()));
            }
        }
        let client = self.client.read().await;
        let result = match &*client {
            Client::Emby(c) => c.versions_of(&item_ids).await,
            Client::Plex(c) => c.versions_of(&item_ids).await,
            // fnOS would need a separate stream/list read for every card.
            Client::Fnos(_) => return Err(Error::Unsupported("fnos batch versions".into())),
        };
        let (items, mut sources) = match result {
            Err(Error::ItemUnavailable(_)) => return Ok(vec![]),
            other => traced(client.name(), "versions_of", other)?,
        };
        let allowed: HashSet<_> = self.kids(items).into_iter().map(|i| i.id).collect();
        sources.retain(|s| allowed.contains(&s.item_id));
        Ok(sources)
    }

    pub async fn playback_info(
        &self,
        item_id: String,
        is_playback: bool,
    ) -> Result<PlaybackInfo, Error> {
        id_arg("item_id", &item_id)?;
        dispatch!(&*self.client.read().await, "playback_info", c => c.playback_info(&item_id, is_playback).await)
    }

    pub async fn stream_request(
        &self,
        source: MediaSource,
        play_session_id: Option<String>,
    ) -> Result<PlaybackRequest, Error> {
        id_arg("source.id", &source.id)?;
        id_arg("source.item_id", &source.item_id)?;
        dispatch!(&*self.client.read().await, "stream_request", c => c.stream_request(&source, play_session_id.as_deref()))
    }

    /// HLS transcode (H.264/AAC stereo) for a source the device cannot
    /// decode, starting at `start_ms` (the stream itself then starts at 0).
    /// Emby, Jellyfin, Plex and fnOS (play/play).
    pub async fn transcode_request(
        &self,
        source: MediaSource,
        play_session_id: Option<String>,
        max_bitrate: Option<i64>,
        start_ms: i64,
    ) -> Result<PlaybackRequest, Error> {
        id_arg("source.id", &source.id)?;
        id_arg("source.item_id", &source.item_id)?;
        if start_ms < 0 {
            return Err(Error::InvalidArgument(
                "transcode_request: start_ms must be >= 0".into(),
            ));
        }
        if max_bitrate.is_some_and(|b| b <= 0) {
            return Err(Error::InvalidArgument(
                "transcode_request: max_bitrate must be > 0 or omitted".into(),
            ));
        }
        let client = self.client.read().await;
        let result = match &*client {
            Client::Emby(c) => {
                c.transcode_request(&source, play_session_id.as_deref(), max_bitrate, start_ms)
            }
            Client::Plex(c) => {
                c.transcode_request(&source, play_session_id.as_deref(), max_bitrate, start_ms)
                    .await
            }
            Client::Fnos(c) => c.transcode_request(&source, max_bitrate, start_ms).await,
        };
        traced(client.name(), "transcode_request", result)
    }

    /// The item's poster scaled to about `max_width` pixels; None without one.
    /// Headers (fnOS: its token) go with the request, like a stream.
    pub async fn image_request(&self, item: MediaItem, max_width: u32) -> Option<PlaybackRequest> {
        match &*self.client.read().await {
            Client::Emby(c) => c.image_request(&item, max_width),
            Client::Plex(c) => c.image_request(&item, max_width),
            Client::Fnos(c) => c.image_request(&item, max_width),
        }
    }

    /// The title as a transparent picture; None where the server has none.
    pub async fn logo_request(&self, item: MediaItem, max_width: u32) -> Option<PlaybackRequest> {
        match &*self.client.read().await {
            Client::Emby(c) => c.logo_request(&item, max_width),
            Client::Plex(c) => c.logo_request(&item, max_width),
            Client::Fnos(_) => None,
        }
    }

    /// The signed-in user's picture on this server (it may answer 404 when
    /// there is none); None on Plex and fnOS.
    pub async fn avatar_request(&self, max_width: u32) -> Option<PlaybackRequest> {
        match &*self.client.read().await {
            Client::Emby(c) => c.avatar_request(max_width),
            Client::Plex(_) | Client::Fnos(_) => None,
        }
    }

    /// The item's wide backdrop (fan art) scaled to about `max_width`; None without one.
    pub async fn backdrop_request(
        &self,
        item: MediaItem,
        max_width: u32,
    ) -> Option<PlaybackRequest> {
        match &*self.client.read().await {
            Client::Emby(c) => c.backdrop_request(&item, max_width),
            Client::Plex(c) => c.backdrop_request(&item, max_width),
            Client::Fnos(c) => c.backdrop_request(&item, max_width),
        }
    }

    /// None when the stream is not an external subtitle this server serves.
    pub async fn subtitle_request(
        &self,
        source: MediaSource,
        stream: MediaStream,
    ) -> Option<PlaybackRequest> {
        self.client.read().await.subtitle(&source, &stream)
    }

    /// One result per input track, in order. Track indices can be sparse or
    /// repeated, and one missing delivery URL must not shift the other tracks.
    pub async fn subtitle_requests(&self, source: MediaSource) -> Vec<Option<PlaybackRequest>> {
        let client = self.client.read().await;
        source
            .streams
            .iter()
            .map(|stream| match stream.kind {
                crate::models::StreamKind::Subtitle if stream.is_external => {
                    client.subtitle(&source, stream)
                }
                _ => None,
            })
            .collect()
    }

    /// Err on Stopped means unconfirmed: keep it queued (`Store.save_pending_report`) and resend later.
    pub async fn report(
        &self,
        kind: ReportKind,
        source: MediaSource,
        position_ms: i64,
        play_session_id: Option<String>,
        paused: bool,
    ) -> Result<(), Error> {
        id_arg("source.item_id", &source.item_id)?;
        if position_ms < 0 {
            return Err(Error::InvalidArgument(format!(
                "position_ms {position_ms} is negative"
            )));
        }
        let session = play_session_id.as_deref();
        dispatch!(&*self.client.read().await, "report", c => c.report(kind, &source, position_ms, session, paused).await)
    }

    pub async fn set_played(&self, item_id: String, played: bool) -> Result<(), Error> {
        id_arg("item_id", &item_id)?;
        dispatch!(&*self.client.read().await, "set_played", c => c.set_played(&item_id, played).await)
    }

    /// Pictures for the seek bar; None when the server made none (or can't).
    pub async fn previews(
        &self,
        item_id: String,
        source_id: String,
    ) -> Result<Option<Arc<crate::previews::Previews>>, Error> {
        id_arg("item_id", &item_id)?;
        id_arg("source_id", &source_id)?;
        dispatch!(&*self.client.read().await, "previews", c => c.previews(&item_id, &source_id).await)
            .map(|p| p.map(Arc::new))
    }

    /// A file's chapters in order, one per moment, without Emby's intro and
    /// credits marks; empty when there are fewer than two.
    pub async fn chapters(&self, item_id: String) -> Result<Vec<Chapter>, Error> {
        id_arg("item_id", &item_id)?;
        let all =
            dispatch!(&*self.client.read().await, "chapters", c => c.chapters(&item_id).await)?;
        Ok(chapter_menu(all))
    }

    /// Subtitles the server's plugins can find; Plex and fnOS have none (empty).
    pub async fn search_subtitles(
        &self,
        item_id: String,
        language: String,
    ) -> Result<Vec<crate::models::RemoteSubtitle>, Error> {
        id_arg("item_id", &item_id)?;
        if language.len() != 3 || !language.bytes().all(|b| b.is_ascii_alphabetic()) {
            return Err(Error::InvalidArgument(format!(
                "language {language:?} is not a three-letter code"
            )));
        }
        let client = self.client.read().await;
        let result = match &*client {
            Client::Emby(c) => c.search_subtitles(&item_id, &language).await,
            Client::Plex(_) | Client::Fnos(_) => Ok(vec![]),
        };
        traced(client.name(), "search_subtitles", result)
    }

    /// The server downloads it next to the video; reload playback info to see it.
    pub async fn download_subtitle(
        &self,
        item_id: String,
        subtitle_id: String,
    ) -> Result<(), Error> {
        id_arg("item_id", &item_id)?;
        id_arg("subtitle_id", &subtitle_id)?;
        let client = self.client.read().await;
        let result = match &*client {
            Client::Emby(c) => c.download_subtitle(&item_id, &subtitle_id).await,
            Client::Plex(_) | Client::Fnos(_) => Err(Error::Unsupported(
                "this server can't fetch subtitles itself".into(),
            )),
        };
        traced(client.name(), "download_subtitle", result)
    }

    /// `download_subtitle`, then the new external stream of `source` once the
    /// server lists it (asked for a few seconds). None when it doesn't yet:
    /// the file is on the server and shows up the next time this is played.
    pub async fn fetch_subtitle(
        &self,
        source: MediaSource,
        subtitle_id: String,
    ) -> Result<Option<MediaStream>, Error> {
        self.download_subtitle(source.item_id.clone(), subtitle_id)
            .await?;
        for attempt in 0..5 {
            if attempt > 0 {
                tokio::time::sleep(std::time::Duration::from_secs(1)).await;
            }
            let info = self.playback_info(source.item_id.clone(), false).await?;
            let added = info
                .sources
                .into_iter()
                .find(|s| s.id == source.id)
                .and_then(|now| {
                    now.streams.into_iter().rfind(|s| {
                        s.kind == crate::models::StreamKind::Subtitle
                            && s.is_external
                            && !source
                                .streams
                                .iter()
                                .any(|old| old.kind == s.kind && old.index == s.index)
                    })
                });
            if added.is_some() {
                return Ok(added);
            }
        }
        Ok(None)
    }

    /// Plex servers have no favorites: `Unsupported`.
    pub async fn set_favorite(&self, item_id: String, favorite: bool) -> Result<(), Error> {
        id_arg("item_id", &item_id)?;
        let client = self.client.read().await;
        let result = match &*client {
            Client::Emby(c) => c.set_favorite(&item_id, favorite).await,
            Client::Plex(_) => Err(Error::Unsupported(
                "Plex has no favorites; hide the button for Plex".into(),
            )),
            Client::Fnos(c) => c.set_favorite(&item_id, favorite).await,
        };
        traced(client.name(), "set_favorite", result)
    }
}

/// plex.tv/link: show `code` on screen, then poll `plex_check_pin`.
#[uniffi::export(async_runtime = "tokio")]
pub async fn plex_create_pin(identity: ClientIdentity) -> Result<PlexPin, Error> {
    traced(
        "plex",
        "create_pin",
        crate::plex::create_pin(&identity, None).await,
    )
}

/// The account token once linked (pass it to `login` with an empty username).
#[uniffi::export(async_runtime = "tokio")]
pub async fn plex_check_pin(identity: ClientIdentity, id: i64) -> Result<Option<String>, Error> {
    traced(
        "plex",
        "check_pin",
        crate::plex::check_pin(&identity, id, None).await,
    )
}
