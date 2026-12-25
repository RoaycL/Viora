//! Offline downloads, same behaviour as the stable app
//! (lib/data/download/downloads.dart): the original file (direct stream,
//! no transcode), one at a time on one connection, pause / resume with
//! HTTP Range into `<file>.part`, optional speed limit, paused while a
//! player is open and resumed after, and offline progress kept per
//! download. The list lives in SQLite; the stream address (which may carry
//! a token) is only held in memory, so after a restart the host passes it
//! again to resume.
use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use rusqlite::OptionalExtension;
use tokio::sync::Notify;

use crate::log::{self, Level};
use crate::models::{ItemKind, MediaItem, MediaSource, PlaybackRequest};
use crate::net::now_ms;
use crate::store::{storage, Store};
use crate::Error;

/// Speed limit choices (MB/s); 0 = unlimited.
pub const SPEED_LIMITS: [u32; 5] = [0, 2, 5, 10, 20];
const SAVE_EVERY_MS: u128 = 5000;
const NOTIFY_EVERY_MS: u128 = 500;
const THROTTLE_SLICE: Duration = Duration::from_millis(200);

#[derive(Clone, Copy, Debug, PartialEq, Eq, uniffi::Enum)]
pub enum DownloadState {
    Queued,
    Downloading,
    Paused,
    Done,
    Failed,
}

impl DownloadState {
    fn key(self) -> &'static str {
        match self {
            Self::Queued => "queued",
            Self::Downloading => "downloading",
            Self::Paused => "paused",
            Self::Done => "done",
            Self::Failed => "failed",
        }
    }

    fn parse(s: &str) -> Self {
        match s {
            "queued" => Self::Queued,
            "downloading" => Self::Downloading,
            "done" => Self::Done,
            "failed" => Self::Failed,
            _ => Self::Paused,
        }
    }
}

#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct DownloadEntry {
    /// `account/item/source`.
    pub id: String,
    pub server_id: String,
    /// `account_scope`: another account on the same server never shares it.
    pub account: String,
    /// Kept so the player needs no server when offline.
    pub item: MediaItem,
    pub source: MediaSource,
    /// The finished file; `<path>.part` while downloading.
    pub path: String,
    pub state: DownloadState,
    pub received: i64,
    pub total: Option<i64>,
    pub error: Option<String>,
    /// Watched offline; resent to the server later as a pending report.
    pub position_ms: i64,
    pub played: bool,
    pub progress_ms: Option<i64>,
    pub added_ms: i64,
}

/// Told when the list or a download's progress changes (at most twice a second).
#[uniffi::export(with_foreign)]
pub trait DownloadListener: Send + Sync {
    fn changed(&self);
}

/// `剧名 S1E2 标题 [条目 ID].扩展名`, without characters file systems refuse.
#[uniffi::export]
pub fn download_file_name(item: MediaItem, source: MediaSource) -> String {
    let ext = source
        .container
        .split(',')
        .next()
        .unwrap_or_default()
        .trim()
        .to_owned();
    let mut parts = Vec::new();
    if item.kind == ItemKind::Episode {
        if let Some(s) = &item.series_name {
            parts.push(s.clone());
        }
        if let (Some(s), Some(e)) = (item.season_number, item.episode_number) {
            parts.push(format!("S{s}E{e}"));
        }
    }
    parts.push(item.name.clone());
    let joined: String = parts
        .join(" ")
        .chars()
        .map(|c| {
            if "\\/:*?\"<>|".contains(c) || (c as u32) < 0x20 {
                ' '
            } else {
                c
            }
        })
        .collect();
    let safe = joined.split_whitespace().collect::<Vec<_>>().join(" ");
    let short: String = if safe.chars().count() > 80 {
        safe.chars().take(80).collect::<String>().trim().to_owned()
    } else {
        safe
    };
    format!(
        "{short} [{}].{}",
        item.id,
        if ext.is_empty() { "mkv" } else { &ext }
    )
}

fn part(path: &str) -> PathBuf {
    PathBuf::from(format!("{path}.part"))
}

fn file_len(path: &Path) -> i64 {
    std::fs::metadata(path).map(|m| m.len() as i64).unwrap_or(0)
}

struct Active {
    id: String,
    cancel: Arc<AtomicBool>,
    wake: Arc<Notify>,
    received: i64,
    total: Option<i64>,
}

#[derive(Default)]
struct Inner {
    requests: HashMap<String, PlaybackRequest>,
    active: Option<Active>,
    hold: bool,
    pause_while_playing: bool,
    /// The active download stopped to make way for playback.
    yielding: bool,
    speed_limit: u32,
}

#[derive(uniffi::Object)]
pub struct Downloads {
    store: Arc<Store>,
    dir: PathBuf,
    inner: Mutex<Inner>,
    listener: Mutex<Option<Arc<dyn DownloadListener>>>,
    http: reqwest::Client,
}

impl Downloads {
    fn lock(&self) -> std::sync::MutexGuard<'_, Inner> {
        self.inner.lock().unwrap_or_else(|e| e.into_inner())
    }

    fn notify(&self) {
        let l = self
            .listener
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .clone();
        if let Some(l) = l {
            l.changed();
        }
    }

    fn row(r: &rusqlite::Row<'_>) -> rusqlite::Result<DownloadEntry> {
        let item: String = r.get("item")?;
        let source: String = r.get("source")?;
        let bad = |e: serde_json::Error| {
            rusqlite::Error::FromSqlConversionFailure(0, rusqlite::types::Type::Text, Box::new(e))
        };
        let state: String = r.get("state")?;
        Ok(DownloadEntry {
            id: r.get("id")?,
            server_id: r.get("server_id")?,
            account: r.get("account")?,
            item: serde_json::from_str(&item).map_err(bad)?,
            source: serde_json::from_str(&source).map_err(bad)?,
            path: r.get("path")?,
            state: DownloadState::parse(&state),
            received: r.get("received")?,
            total: r.get("total")?,
            error: r.get("error")?,
            position_ms: r.get("position_ms")?,
            played: r.get::<_, i64>("played")? != 0,
            progress_ms: r.get("progress_ms")?,
            added_ms: r.get("added_ms")?,
        })
    }

    fn all(&self) -> Result<Vec<DownloadEntry>, Error> {
        let db = self.store.conn();
        let mut stmt = db
            .prepare("SELECT * FROM downloads ORDER BY added_ms, id")
            .map_err(storage)?;
        let rows = stmt.query_map([], Self::row).map_err(storage)?;
        // A row that no longer decodes is skipped, not fatal.
        Ok(rows.filter_map(Result::ok).collect())
    }

    fn get(&self, id: &str) -> Option<DownloadEntry> {
        self.store
            .conn()
            .query_row("SELECT * FROM downloads WHERE id = ?1", [id], Self::row)
            .optional()
            .ok()
            .flatten()
    }

    fn set_state(&self, id: &str, state: DownloadState, error: Option<&str>) {
        let done = self.store.conn().execute(
            "UPDATE downloads SET state = ?2, error = ?3 WHERE id = ?1",
            rusqlite::params![id, state.key(), error],
        );
        if let Err(e) = done {
            log::emit(Level::Warn, &format!("downloads: {e}"));
        }
    }

    fn set_progress(&self, id: &str, received: i64, total: Option<i64>) {
        let _ = self.store.conn().execute(
            "UPDATE downloads SET received = ?2, total = ?3 WHERE id = ?1",
            rusqlite::params![id, received, total],
        );
    }

    fn unique_path(&self, name: &str) -> Result<String, Error> {
        let (base, ext) = match name.rfind('.') {
            Some(i) if i > 0 => (&name[..i], &name[i..]),
            _ => (name, ""),
        };
        let used: Vec<String> = self
            .all()?
            .into_iter()
            .map(|e| e.path.to_lowercase())
            .collect();
        for n in 1.. {
            let file = if n == 1 {
                format!("{base}{ext}")
            } else {
                format!("{base} ({n}){ext}")
            };
            let path = self.dir.join(file).to_string_lossy().into_owned();
            if used.contains(&path.to_lowercase())
                || Path::new(&path).exists()
                || part(&path).exists()
            {
                continue;
            }
            return Ok(path);
        }
        unreachable!()
    }

    /// Starts the next queued download when nothing runs and no player holds us.
    fn pump(self: &Arc<Self>) {
        let next = {
            let inner = self.lock();
            if inner.active.is_some() || (inner.hold && inner.pause_while_playing) {
                return;
            }
            drop(inner);
            self.all().unwrap_or_default().into_iter().find(|e| {
                self.get(&e.id)
                    .is_some_and(|x| x.state == DownloadState::Queued)
            })
        };
        let Some(entry) = next else { return };
        let mut inner = self.lock();
        let Some(request) = inner.requests.get(&entry.id).cloned() else {
            drop(inner);
            // Nothing to fetch it with since the restart: the host resumes it.
            self.set_state(&entry.id, DownloadState::Paused, None);
            self.notify();
            return self.pump();
        };
        let Ok(handle) = tokio::runtime::Handle::try_current() else {
            return;
        };
        let cancel = Arc::new(AtomicBool::new(false));
        let wake = Arc::new(Notify::new());
        inner.active = Some(Active {
            id: entry.id.clone(),
            cancel: cancel.clone(),
            wake: wake.clone(),
            received: entry.received,
            total: entry.total,
        });
        drop(inner);
        let this = self.clone();
        handle.spawn(async move {
            let result = this.run(&entry, &request, &cancel, &wake).await;
            let yielding = {
                let mut inner = this.lock();
                inner.active = None;
                std::mem::take(&mut inner.yielding)
            };
            match result {
                Ok(()) => {}
                Err(_) if cancel.load(Ordering::SeqCst) => {
                    // Made way for playback: back in the queue. A user pause stays paused.
                    if this
                        .get(&entry.id)
                        .is_some_and(|e| e.state == DownloadState::Downloading)
                    {
                        let state = if yielding {
                            DownloadState::Queued
                        } else {
                            DownloadState::Paused
                        };
                        this.set_state(&entry.id, state, None);
                    }
                }
                Err(e) => {
                    log::emit(Level::Warn, &format!("download {}: {e}", entry.item.id));
                    if this
                        .get(&entry.id)
                        .is_some_and(|x| x.state == DownloadState::Downloading)
                    {
                        this.set_state(&entry.id, DownloadState::Failed, Some(&e));
                    }
                }
            }
            this.notify();
            this.pump();
        });
    }

    async fn run(
        &self,
        entry: &DownloadEntry,
        request: &PlaybackRequest,
        cancel: &AtomicBool,
        wake: &Notify,
    ) -> Result<(), String> {
        self.set_state(&entry.id, DownloadState::Downloading, None);
        self.notify();
        let part_path = part(&entry.path);
        let mut start = file_len(&part_path);
        let get = |from: i64| {
            let mut req = self.http.get(&request.url);
            for h in &request.headers {
                req = req.header(&h.name, &h.value);
            }
            if from > 0 {
                req = req.header("Range", format!("bytes={from}-"));
            }
            req.send()
        };
        let sent = |r: reqwest::Result<reqwest::Response>| {
            r.map_err(|e| format!("连接失败：{}", e.without_url()))
        };
        let mut response = sent(get(start).await)?;
        let mut status = response.status().as_u16();
        // 416: the .part already holds everything (finished, not yet renamed)
        // or no longer matches the server's file.
        if status == 416 {
            let full = response
                .headers()
                .get("content-range")
                .and_then(|v| v.to_str().ok())
                .and_then(|v| v.rsplit('/').next())
                .and_then(|n| n.trim().parse::<i64>().ok())
                .or(entry.total);
            if start > 0 && full == Some(start) {
                return self.finish(entry, start);
            }
            start = 0;
            response = sent(get(0).await)?;
            status = response.status().as_u16();
            if status == 416 {
                return Err("服务器拒绝了下载请求（416）".into());
            }
        }
        if status >= 400 {
            return Err(format!("服务器返回 HTTP {status}"));
        }
        if (300..400).contains(&status) {
            return Err(format!("服务器要求跳转（HTTP {status}），没有跟随"));
        }
        // No Range support (200 instead of 206): start over.
        if start > 0 && status != 206 {
            start = 0;
        }
        let total = response
            .content_length()
            .map(|l| start + l as i64)
            .or(entry.total);
        let mut file = std::fs::OpenOptions::new()
            .create(true)
            .write(true)
            .append(start > 0)
            .truncate(start == 0)
            .open(&part_path)
            .map_err(|e| format!("无法写入文件：{e}"))?;
        let mut received = start;
        self.set_progress(&entry.id, received, total);
        let mut last_notify = Instant::now();
        let mut last_save = Instant::now();
        let mut clock = Instant::now();
        let mut got: u64 = 0;
        let mut base_limit = self.lock().speed_limit;
        loop {
            let chunk = tokio::select! {
                c = response.chunk() => c.map_err(|e| format!("连接中断：{}", e.without_url()))?,
                () = wake.notified() => None,
            };
            if cancel.load(Ordering::SeqCst) {
                let _ = std::io::Write::flush(&mut file);
                self.set_progress(&entry.id, received, total);
                return Err("已暂停".into());
            }
            let Some(chunk) = chunk else { break };
            std::io::Write::write_all(&mut file, &chunk)
                .map_err(|e| format!("写入文件失败：{e}"))?;
            received += chunk.len() as i64;
            if let Some(a) = self.lock().active.as_mut() {
                a.received = received;
                a.total = total;
            }
            let limit = self.lock().speed_limit;
            // A new limit counts from now, not from bytes received at the old one.
            if limit != base_limit {
                base_limit = limit;
                got = 0;
                clock = Instant::now();
            }
            if limit > 0 {
                got += chunk.len() as u64;
                let due = Duration::from_micros(got * 1_000_000 / (u64::from(limit) << 20));
                // Short sleeps so a pause, a player or a new limit takes effect at once.
                while !cancel.load(Ordering::SeqCst) && self.lock().speed_limit == limit {
                    let ahead = due.saturating_sub(clock.elapsed());
                    if ahead <= Duration::from_millis(20) {
                        break;
                    }
                    tokio::time::sleep(ahead.min(THROTTLE_SLICE)).await;
                }
            }
            if last_notify.elapsed().as_millis() > NOTIFY_EVERY_MS {
                last_notify = Instant::now();
                self.notify();
            }
            if last_save.elapsed().as_millis() > SAVE_EVERY_MS {
                last_save = Instant::now();
                self.set_progress(&entry.id, received, total);
            }
        }
        std::io::Write::flush(&mut file).map_err(|e| format!("写入文件失败：{e}"))?;
        drop(file);
        self.set_progress(&entry.id, received, total);
        if total.is_some_and(|t| received < t) {
            return Err("连接中断，下载不完整".into());
        }
        self.finish(entry, received)
    }

    /// `.part` becomes the real file.
    fn finish(&self, entry: &DownloadEntry, size: i64) -> Result<(), String> {
        let _ = std::fs::remove_file(&entry.path);
        std::fs::rename(part(&entry.path), &entry.path)
            .map_err(|e| format!("无法完成文件：{e}"))?;
        self.store
            .conn()
            .execute(
                "UPDATE downloads SET state = 'done', error = NULL, received = ?2, total = ?2 WHERE id = ?1",
                rusqlite::params![entry.id, size],
            )
            .map_err(|e| e.to_string())?;
        self.lock().requests.remove(&entry.id);
        Ok(())
    }

    fn stop_active(&self, id: Option<&str>, yielding: bool) {
        let mut inner = self.lock();
        let hit = inner
            .active
            .as_ref()
            .filter(|a| id.is_none_or(|i| a.id == i))
            .map(|a| (a.cancel.clone(), a.wake.clone()));
        if let Some((cancel, wake)) = hit {
            if yielding {
                inner.yielding = true;
            }
            cancel.store(true, Ordering::SeqCst);
            wake.notify_one();
        }
    }
}

#[uniffi::export(async_runtime = "tokio")]
impl Downloads {
    /// `dir` holds the files (Windows: Downloads\Viora; Android: the app's
    /// external files dir). Interrupted downloads come back paused with
    /// what their `.part` holds; finished ones whose file is gone are dropped.
    #[uniffi::constructor]
    pub fn new(store: Arc<Store>, dir: String) -> Result<Arc<Self>, Error> {
        let dir = PathBuf::from(dir);
        std::fs::create_dir_all(&dir).map_err(|e| Error::Storage(format!("download dir: {e}")))?;
        let http = crate::net::client_builder()
            .connect_timeout(Duration::from_secs(15))
            .read_timeout(Duration::from_secs(60))
            .redirect(reqwest::redirect::Policy::none())
            .build()
            .map_err(|e| Error::Transport(format!("HTTP client: {e}")))?;
        let this = Arc::new(Self {
            store,
            dir,
            inner: Mutex::new(Inner {
                pause_while_playing: true,
                ..Inner::default()
            }),
            listener: Mutex::new(None),
            http,
        });
        for e in this.all()? {
            if e.state == DownloadState::Done {
                if !Path::new(&e.path).exists() {
                    let _ = this
                        .store
                        .conn()
                        .execute("DELETE FROM downloads WHERE id = ?1", [&e.id]);
                }
            } else {
                this.set_progress(&e.id, file_len(&part(&e.path)), e.total);
                if matches!(e.state, DownloadState::Queued | DownloadState::Downloading) {
                    this.set_state(&e.id, DownloadState::Paused, None);
                }
            }
        }
        Ok(this)
    }

    pub fn set_listener(&self, listener: Option<Arc<dyn DownloadListener>>) {
        *self.listener.lock().unwrap_or_else(|e| e.into_inner()) = listener;
    }

    /// Every download, oldest first, with live progress for the running one.
    pub fn entries(&self) -> Result<Vec<DownloadEntry>, Error> {
        let mut all = self.all()?;
        let inner = self.lock();
        if let Some(a) = &inner.active {
            if let Some(e) = all.iter_mut().find(|e| e.id == a.id) {
                e.received = a.received;
                e.total = a.total;
            }
        }
        Ok(all)
    }

    /// Adds and starts it (an existing unfinished one resumes). `request`
    /// is `ServerAccount.stream_request` for this source.
    pub async fn add(
        self: Arc<Self>,
        server_id: String,
        account: String,
        item: MediaItem,
        source: MediaSource,
        request: PlaybackRequest,
    ) -> Result<DownloadEntry, Error> {
        let id = format!("{account}/{}/{}", item.id, source.id);
        if let Some(existing) = self.get(&id) {
            if existing.state != DownloadState::Done {
                self.clone().resume(id.clone(), request).await?;
            }
            return self
                .get(&id)
                .ok_or_else(|| Error::Storage("download vanished".into()));
        }
        let mut stored = source.clone();
        // External subtitle addresses can carry tokens and don't work offline.
        stored.streams.retain(|s| !s.is_external);
        let path = self.unique_path(&download_file_name(item.clone(), source.clone()))?;
        let entry = DownloadEntry {
            id: id.clone(),
            server_id,
            account,
            item,
            source: stored,
            path,
            state: DownloadState::Queued,
            received: 0,
            total: source.size,
            error: None,
            position_ms: 0,
            played: false,
            progress_ms: None,
            added_ms: now_ms(),
        };
        let item_json =
            serde_json::to_string(&entry.item).map_err(|e| Error::Storage(e.to_string()))?;
        let source_json =
            serde_json::to_string(&entry.source).map_err(|e| Error::Storage(e.to_string()))?;
        self.store
            .conn()
            .execute(
                "INSERT INTO downloads (id, server_id, account, item, source, path, state, received,
                 total, error, position_ms, played, progress_ms, added_ms)
                 VALUES (?1, ?2, ?3, ?4, ?5, ?6, 'queued', 0, ?7, NULL, 0, 0, NULL, ?8)",
                rusqlite::params![
                    entry.id,
                    entry.server_id,
                    entry.account,
                    item_json,
                    source_json,
                    entry.path,
                    entry.total,
                    entry.added_ms
                ],
            )
            .map_err(storage)?;
        self.lock().requests.insert(id, request);
        self.notify();
        self.pump();
        Ok(entry)
    }

    pub fn pause(&self, id: String) {
        if self
            .get(&id)
            .is_some_and(|e| e.state != DownloadState::Done)
        {
            self.set_state(&id, DownloadState::Paused, None);
            self.stop_active(Some(&id), false);
            self.notify();
        }
    }

    /// Queues it again with a fresh stream request.
    pub async fn resume(
        self: Arc<Self>,
        id: String,
        request: PlaybackRequest,
    ) -> Result<(), Error> {
        let Some(e) = self.get(&id) else {
            return Err(Error::InvalidArgument(format!("no download {id}")));
        };
        if matches!(e.state, DownloadState::Done | DownloadState::Downloading) {
            return Ok(());
        }
        self.lock().requests.insert(id.clone(), request);
        self.set_state(&id, DownloadState::Queued, None);
        self.notify();
        self.pump();
        Ok(())
    }

    /// Deletes the download and its files.
    pub fn remove(&self, id: String) -> Result<(), Error> {
        self.stop_active(Some(&id), false);
        let Some(e) = self.get(&id) else {
            return Ok(());
        };
        self.store
            .conn()
            .execute("DELETE FROM downloads WHERE id = ?1", [&id])
            .map_err(storage)?;
        self.lock().requests.remove(&id);
        for p in [PathBuf::from(&e.path), part(&e.path)] {
            if p.exists() {
                if let Err(err) = std::fs::remove_file(&p) {
                    log::emit(Level::Warn, &format!("downloads: delete: {err}"));
                }
            }
        }
        self.notify();
        Ok(())
    }

    /// The finished download of this item (this version when given) for
    /// this account, if its file is still there.
    pub fn playable(
        &self,
        server_id: String,
        item_id: String,
        account: String,
        source_id: Option<String>,
    ) -> Option<DownloadEntry> {
        self.all().ok()?.into_iter().find(|e| {
            e.server_id == server_id
                && e.item.id == item_id
                && e.account == account
                && e.state == DownloadState::Done
                && source_id.as_ref().is_none_or(|s| *s == e.source.id)
                && Path::new(&e.path).exists()
        })
    }

    /// Any state, this version first.
    pub fn find(
        &self,
        server_id: String,
        item_id: String,
        account: String,
        source_id: Option<String>,
    ) -> Option<DownloadEntry> {
        let all: Vec<DownloadEntry> = self
            .entries()
            .ok()?
            .into_iter()
            .filter(|e| e.server_id == server_id && e.item.id == item_id && e.account == account)
            .collect();
        all.iter()
            .find(|e| source_id.as_ref() == Some(&e.source.id))
            .or(all.first())
            .cloned()
    }

    /// Where the player stopped on a downloaded item.
    pub fn record_progress(
        &self,
        server_id: String,
        item_id: String,
        account: String,
        position_ms: i64,
        played: bool,
    ) -> Result<(), Error> {
        let changed = self
            .store
            .conn()
            .execute(
                "UPDATE downloads SET position_ms = ?4, played = ?5, progress_ms = ?6
                 WHERE server_id = ?1 AND account = ?3 AND state = 'done'
                 AND json_extract(item, '$.id') = ?2",
                rusqlite::params![
                    server_id,
                    item_id,
                    account,
                    if played { 0 } else { position_ms.max(0) },
                    i64::from(played),
                    now_ms()
                ],
            )
            .map_err(storage)?;
        if changed > 0 {
            self.notify();
        }
        Ok(())
    }

    /// MB/s, one of `download_speed_limits`; 0 = unlimited. Device-only.
    pub fn set_speed_limit(&self, mbps: u32) {
        self.lock().speed_limit = mbps;
    }

    pub fn speed_limit(&self) -> u32 {
        self.lock().speed_limit
    }

    /// Default on: an open player pauses the download, which resumes after.
    pub async fn set_pause_while_playing(self: Arc<Self>, on: bool) {
        let playing = {
            let mut inner = self.lock();
            inner.pause_while_playing = on;
            inner.hold
        };
        self.clone().set_playing(playing).await;
    }

    /// The host calls this when a player opens (true) and closes (false).
    pub async fn set_playing(self: Arc<Self>, playing: bool) {
        let holds = {
            let mut inner = self.lock();
            inner.hold = playing;
            playing && inner.pause_while_playing
        };
        if holds {
            self.stop_active(None, true);
        } else {
            self.pump();
        }
        self.notify();
    }

    /// Something is waiting for the player to close (the page says so).
    pub fn waiting_for_playback(&self) -> bool {
        let holds = {
            let inner = self.lock();
            inner.hold && inner.pause_while_playing
        };
        holds
            && self
                .entries()
                .unwrap_or_default()
                .iter()
                .any(|e| matches!(e.state, DownloadState::Queued | DownloadState::Downloading))
    }
}

#[uniffi::export]
pub fn download_speed_limits() -> Vec<u32> {
    SPEED_LIMITS.to_vec()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn file_names_are_safe_and_carry_the_id() {
        let item: MediaItem = serde_json::from_value(serde_json::json!({
            "id": "e1", "name": "Pilot: A/B", "original_title": null, "kind": "Episode", "year": null,
            "genres": [], "overview": null, "tmdb_id": null, "imdb_id": null, "tvdb_id": null,
            "added_ms": null, "runtime_ms": null, "community_rating": null, "official_rating": null,
            "primary_image_tag": null, "backdrop_image_tag": null, "user_data": null,
            "series_id": "s", "series_name": "Show", "season_id": null, "season_number": 1,
            "episode_number": 2, "child_count": null
        }))
        .unwrap();
        let source: MediaSource = serde_json::from_value(serde_json::json!({
            "id": "m", "item_id": "e1", "container": "mkv,webm", "name": null, "size": null,
            "bitrate": null, "runtime_ms": null, "is_remote": false, "stream_key": null, "streams": []
        }))
        .unwrap();
        assert_eq!(
            download_file_name(item, source),
            "Show S1E2 Pilot A B [e1].mkv"
        );
    }
}
