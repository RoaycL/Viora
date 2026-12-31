//! Offline downloads, same behaviour as the stable app
//! (lib/data/download/downloads.dart): the original file (direct stream,
//! no transcode), one at a time on one connection, pause / resume with
//! validated HTTP Range into `<file>.part`, optional speed limit, paused while a
//! player is open and resumed after, and offline progress kept per
//! download. The list lives in SQLite; the stream address (which may carry
//! a token) is only held in memory, so after a restart the host passes it
//! again to resume.
use std::collections::{HashMap, HashSet};
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use rusqlite::OptionalExtension;
use tokio::sync::oneshot;

use crate::log::{self, Level};
use crate::models::{ItemKind, MediaItem, MediaSource, PlaybackRequest};
use crate::net::{
    imf_fixdate, now_ms, response_etag, response_modified, single_modified, strong_etag,
};
use crate::store::{storage, Store};
use crate::Error;

mod attachments;
pub use attachments::{AttachmentRole, AttachmentState, DownloadAttachment, DownloadSelection};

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

    fn parse(s: &str) -> rusqlite::Result<Self> {
        Ok(match s {
            "queued" => Self::Queued,
            "downloading" => Self::Downloading,
            "done" => Self::Done,
            "failed" => Self::Failed,
            "paused" => Self::Paused,
            _ => {
                return Err(rusqlite::Error::FromSqlConversionFailure(
                    6,
                    rusqlite::types::Type::Text,
                    "unknown download state".into(),
                ));
            }
        })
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
    /// Only meaningful while Downloading. Orders live callbacks and async list snapshots.
    pub progress_seq: u64,
    pub attachments: Vec<DownloadAttachment>,
}

impl DownloadEntry {
    fn complete(&self) -> bool {
        self.state == DownloadState::Done
            && self.source.item_id == self.item.id
            && self.received > 0
            && self.total == Some(self.received)
            && crate::parental::keep(&self.account, &self.item)
    }

    fn playable(&self) -> bool {
        self.complete() && file_len(Path::new(&self.path)) == Ok(self.received)
    }
}

impl Store {
    // Recheck the row when the player is ready. File I/O belongs to the
    // earlier worker lookup, not the UI thread that claims a run.
    pub(crate) fn check_download(
        &self,
        id: &str,
        server: &str,
        scope: &str,
        source: &MediaSource,
    ) -> Result<(), Error> {
        let entry = self
            .conn()
            .query_row("SELECT * FROM downloads WHERE id=?1", [id], Downloads::row)
            .optional()
            .map_err(storage)?;
        if entry.is_some_and(|e| {
            e.server_id == server
                && e.account == scope
                && e.item.id == source.item_id
                && e.source.id == source.id
                && e.complete()
        }) {
            Ok(())
        } else {
            Err(Error::ItemUnavailable(
                "playback: download no longer matches this account, item and version".into(),
            ))
        }
    }
}

// A normal play must not start a downloader or require a writable download directory.
#[uniffi::export]
impl Store {
    pub fn playable_download(
        &self,
        server_id: String,
        item_id: String,
        account: String,
        source_id: Option<String>,
    ) -> Option<DownloadEntry> {
        Downloads::copies(self, &server_id, &account, &item_id)
            .inspect_err(|e| Downloads::log_failure("lookup", e))
            .ok()?
            .into_iter()
            .find(|e| source_id.as_ref().is_none_or(|s| *s == e.source.id) && e.playable())
            .map(|mut e| {
                if e.validate_attachments(false) {
                    self.mark_corrupt(&e);
                }
                e
            })
    }

    /// Local fallback when the server cannot list this series. Check files outside the DB lock.
    pub fn downloaded_episodes(
        &self,
        server_id: String,
        account: String,
        series_id: String,
    ) -> Result<Vec<MediaItem>, Error> {
        self.downloaded_for_series(server_id, account, vec![series_id])
    }

    /// The calendar can cover hundreds of series. Filter the download table
    /// once per account, instead of scanning its JSON once per series.
    pub fn downloaded_for_series(
        &self,
        server_id: String,
        account: String,
        series_ids: Vec<String>,
    ) -> Result<Vec<MediaItem>, Error> {
        if series_ids.is_empty() {
            return Ok(Vec::new());
        }
        let keys = serde_json::to_string(&series_ids).map_err(|e| Error::Storage(e.to_string()))?;
        let rows = {
            let db = self.conn();
            let mut stmt = db
                .prepare(
                    "SELECT * FROM downloads WHERE server_id=?1 AND account=?2 AND state='done'
                AND json_extract(item,'$.series_id') IN (SELECT value FROM json_each(?3))
                ORDER BY progress_ms DESC, added_ms, id",
                )
                .map_err(storage)?;
            let entries = stmt
                .query_map(rusqlite::params![server_id, account, keys], Downloads::row)
                .map_err(storage)?;
            entries.collect::<Result<Vec<_>, _>>().map_err(storage)?
        };
        let mut seen = HashSet::new();
        Ok(rows
            .into_iter()
            .filter(|e| {
                e.item.kind == ItemKind::Episode
                    && crate::parental::keep(&account, &e.item)
                    && e.playable()
                    && seen.insert(e.item.id.clone())
            })
            .map(|mut e| {
                if let Some(at) = e.progress_ms {
                    let data = e.item.user_data.get_or_insert(crate::models::UserData {
                        position_ms: 0,
                        played: false,
                        favorite: false,
                        last_played_ms: None,
                    });
                    if data.last_played_ms.is_none_or(|last| last <= at) {
                        data.played = e.played;
                        data.position_ms = e.position_ms;
                        data.last_played_ms = Some(at);
                    }
                }
                e.item
            })
            .collect())
    }

    /// Only after a confirmed server mark. Don't let an old offline stop
    /// undo it on the next read or reconnect, or erase a newer viewing.
    pub fn confirm_episode_played(
        &self,
        server_id: String,
        account: String,
        item: MediaItem,
        started_ms: i64,
    ) -> Result<(), Error> {
        if item.kind != ItemKind::Episode
            || item.id.is_empty()
            || item.series_id.is_none()
            || account.is_empty()
            || server_id.is_empty()
            || started_ms <= 0
        {
            return Err(Error::InvalidArgument(
                "expected an account and a confirmed episode".into(),
            ));
        }
        let at = started_ms.min(now_ms());
        let mut db = self.conn();
        let tx = db.transaction().map_err(storage)?;
        for entry in Downloads::copies_in(&tx, &server_id, &account, &item.id)? {
            if entry.state == DownloadState::Done
                && entry.progress_ms.is_none_or(|t| t <= at)
                && entry.item.series_id == item.series_id
                && crate::index::matches_download_item(item.clone(), entry.item)
            {
                tx.execute(
                    "UPDATE downloads SET position_ms=0, played=1, progress_ms=?1 WHERE id=?2",
                    rusqlite::params![at, entry.id],
                )
                .map_err(storage)?;
            }
        }
        tx.execute(
            "UPDATE play_history SET resume_ms=0, played=1, played_at_ms=?3
             WHERE account=?1 AND item_id=?2 AND played_at_ms<=?3",
            rusqlite::params![account, item.id, at],
        )
        .map_err(storage)?;
        tx.execute("DELETE FROM pending_reports WHERE account=?1 AND item_id=?2 AND at_ms<=?3 AND server_id=?4",
            rusqlite::params![account, item.id, at, server_id]).map_err(storage)?;
        tx.commit().map_err(storage)
    }
}

/// Told when the list or a download's progress changes (at most twice a second).
#[uniffi::export(with_foreign)]
pub trait DownloadListener: Send + Sync {
    fn changed(&self);
    /// Transfer-only event. The task and its state have not changed.
    fn progress(
        &self,
        id: String,
        added_ms: i64,
        progress_seq: u64,
        received: i64,
        total: Option<i64>,
    );
}

/// `剧名 S1E2 标题 [条目 ID].扩展名`, without characters file systems refuse.
#[uniffi::export]
pub fn download_file_name(item: MediaItem, source: MediaSource) -> String {
    file_name(&item, &source)
}

fn file_name(item: &MediaItem, source: &MediaSource) -> String {
    let ext = source
        .container
        .split(',')
        .next()
        .map(str::trim)
        .filter(|s| (1..=16).contains(&s.len()) && s.bytes().all(|b| b.is_ascii_alphanumeric()))
        .unwrap_or("mkv");
    let mut parts = Vec::new();
    if item.kind == ItemKind::Episode {
        parts.extend(item.series_name.clone());
        if let (Some(s), Some(e)) = (item.season_number, item.episode_number) {
            parts.push(format!("S{s}E{e}"));
        }
    }
    parts.push(item.name.clone());
    // Both title and ID come from the server. Keep space for the ID,
    // collision suffix and ".part" on byte-limited filesystems.
    let clean = |text: &str, max: usize| {
        let safe = text.replace(|c: char| c.is_control() || "\\/:*?\"<>|".contains(c), " ");
        let safe = safe.split_whitespace().collect::<Vec<_>>().join(" ");
        safe[..safe.floor_char_boundary(max)].trim().to_string()
    };
    let id = clean(&item.id, 64);
    let title = clean(&parts.join(" "), 208 - id.len());
    format!(
        "{} [{id}].{ext}",
        title.chars().take(80).collect::<String>().trim()
    )
}

fn part(path: &str) -> PathBuf {
    PathBuf::from(format!("{path}.part"))
}

fn file_len(path: &Path) -> Result<i64, Error> {
    match std::fs::metadata(path) {
        Ok(m) if m.is_file() => {
            i64::try_from(m.len()).map_err(|_| Error::Storage("download exceeds i64".into()))
        }
        Ok(_) => Err(Error::Storage("expected a regular download file".into())),
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => Ok(0),
        Err(e) => Err(Error::Storage(format!("download metadata: {e}"))),
    }
}

fn interrupted(e: reqwest::Error) -> String {
    format!("连接中断：{}", e.without_url())
}

// A media endpoint can return a login page or a JSON error with HTTP 200,
// even as application/octet-stream. Check before truncating an existing part.
async fn media_head(response: &mut reqwest::Response, start: i64) -> Result<Vec<u8>, String> {
    let status = response.status().as_u16();
    let invalid =
        || format!("HTTP {status} 返回的是网页、错误信息或播放列表，请检查登录状态和片源");
    for value in response.headers().get_all("content-type") {
        let raw = value.to_str().unwrap_or_default();
        let mime = raw
            .split_once(';')
            .map_or(raw, |(m, _)| m)
            .trim()
            .to_ascii_lowercase();
        if mime == "text/html"
            || mime.ends_with("mpegurl")
            || ["/xml", "+xml", "/json", "+json"]
                .iter()
                .any(|ext| mime.ends_with(ext))
        {
            return Err(invalid());
        }
    }

    const SNIFF: usize = 512;
    fn sample(head: &[u8]) -> &[u8] {
        let bytes = &head[..head.len().min(SNIFF)];
        bytes
            .strip_prefix(b"\xef\xbb\xbf")
            .unwrap_or(bytes)
            .trim_ascii_start()
    }

    let mut head = Vec::new();
    while head.len() < SNIFF {
        let Some(chunk) = response.chunk().await.map_err(interrupted)? else {
            break;
        };
        head.extend_from_slice(&chunk);
        // Only buffer ambiguous starts (including a split BOM). Never infer
        // content from the middle of a validated file.
        if start > 0
            || !matches!(
                sample(&head).first(),
                None | Some(b'<' | b'{' | b'[' | b'#' | 0xef)
            )
        {
            return Ok(head);
        }
    }

    let text = sample(&head);
    if text.is_empty() {
        return Err(format!("HTTP {status} 未返回文件内容"));
    }
    if matches!(text.first(), Some(b'{' | b'[')) {
        match serde_json::from_slice::<serde::de::IgnoredAny>(text) {
            Err(e) if !e.is_eof() => {}
            _ => return Err(invalid()),
        }
    }
    let markup = text.starts_with(b"<")
        && text
            .iter()
            .all(|b| !b.is_ascii_control() || b.is_ascii_whitespace());
    if markup
        || text
            .get(..7)
            .is_some_and(|s| s.eq_ignore_ascii_case(b"#extm3u"))
    {
        return Err(invalid());
    }
    Ok(head)
}

/// Validate the single open-ended Range *before* opening the part file.
/// A partial response's Content-Length counts the suffix, not the file.
fn download_span(
    response: &reqwest::Response,
    from: i64,
    expected: Option<i64>,
) -> Result<(i64, Option<i64>), String> {
    let status = response.status().as_u16();
    let expected = expected.filter(|&n| n > 0);
    let invalid = || {
        format!(
            "HTTP {status} 下载范围或长度不符（请求起点 {from}，预期总长 {}）",
            expected.map_or_else(|| "未知".to_string(), |n| n.to_string())
        )
    };
    let start = match status {
        200 => 0,
        206 if from > 0 => from,
        _ => return Err(format!("服务器未返回所需的文件（HTTP {status}）")),
    };
    let mut ranges = response.headers().get_all("content-range").iter();
    let length = response
        .content_length()
        .map(|n| i64::try_from(n).map_err(|_| invalid()))
        .transpose()?;
    let total = if let Some(range) = ranges.next() {
        let (unit, range) = range
            .to_str()
            .ok()
            .and_then(|v| v.split_once(' '))
            .ok_or_else(invalid)?;
        let (span, size) = range.split_once('/').ok_or_else(invalid)?;
        let (first, last) = span.split_once('-').ok_or_else(invalid)?;
        let number = |s: &str| {
            s.bytes()
                .all(|b| b.is_ascii_digit())
                .then(|| s.parse::<i64>().ok())
                .flatten()
                .ok_or_else(invalid)
        };
        let total = number(size)?;
        if !unit.eq_ignore_ascii_case("bytes")
            || ranges.next().is_some()
            || number(first)? != start
            || total <= start
            || number(last)? != total - 1
            || length.is_some_and(|len| len != total - start)
        {
            return Err(invalid());
        }
        Some(total)
    } else if status == 206 {
        return Err(invalid());
    } else {
        length
    };
    if total == Some(0) || expected.zip(total).is_some_and(|(a, b)| a != b) {
        return Err(invalid());
    }
    let total = total.or(expected);
    // Close-delimited HTTP/1.x cannot distinguish a truncated file from EOF.
    if total.is_none()
        && response.version() < reqwest::Version::HTTP_2
        && !response
            .headers()
            .get("transfer-encoding")
            .is_some_and(|v| v.as_bytes().eq_ignore_ascii_case(b"chunked"))
    {
        return Err(format!("HTTP {status} 缺少可验证的下载长度"));
    }
    Ok((start, total))
}

fn validate_request(req: &PlaybackRequest) -> Result<(), Error> {
    if !url::Url::parse(&req.url)
        .is_ok_and(|u| matches!(u.scheme(), "http" | "https") && u.has_host())
    {
        return Err(Error::InvalidAddress(
            "download requires an HTTP(S) stream URL".into(),
        ));
    }
    if req
        .headers
        .iter()
        .any(|h| h.name.eq_ignore_ascii_case("range") || h.name.eq_ignore_ascii_case("if-range"))
    {
        return Err(Error::InvalidArgument(
            "download manages Range and If-Range; omit both headers".into(),
        ));
    }
    Ok(())
}

struct Active {
    id: String,
    cancel: Option<oneshot::Sender<()>>,
    received: i64,
    total: Option<i64>,
}

#[derive(Default)]
struct Inner {
    requests: HashMap<String, PlaybackRequest>,
    active: Option<Active>,
    hold: bool,
    pause_while_playing: bool,
    speed_limit: u32,
    last_added_ms: i64,
    progress_seq: u64,
}

impl Inner {
    fn update_progress(&self, entries: &mut [DownloadEntry]) {
        if let Some(a) = self.active.as_ref().filter(|a| a.cancel.is_some()) {
            if let Some(e) = entries.iter_mut().find(|e| e.id == a.id) {
                e.progress_seq = self.progress_seq;
                e.received = a.received;
                e.total = a.total;
            }
        }
    }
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

    fn listener(&self) -> Option<Arc<dyn DownloadListener>> {
        self.listener
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .clone()
    }

    pub(crate) fn notify(&self) {
        if let Some(l) = self.listener() {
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
        let mut entry = DownloadEntry {
            id: r.get("id")?,
            server_id: r.get("server_id")?,
            account: r.get("account")?,
            item: serde_json::from_str(&item).map_err(bad)?,
            source: serde_json::from_str(&source).map_err(bad)?,
            path: r.get("path")?,
            state: DownloadState::parse(&state)?,
            received: r.get("received")?,
            total: r.get("total")?,
            error: r.get("error")?,
            position_ms: r.get("position_ms")?,
            played: r.get::<_, i64>("played")? != 0,
            progress_ms: r.get("progress_ms")?,
            added_ms: r.get("added_ms")?,
            progress_seq: 0,
            // A damaged optional manifest must never prevent playing the video.
            attachments: serde_json::from_str(&r.get::<_, String>("attachments")?)
                .unwrap_or_default(),
        };
        entry.attachment_paths();
        Ok(entry)
    }

    fn all(&self) -> Result<Vec<DownloadEntry>, Error> {
        let db = self.store.conn();
        let mut stmt = db
            .prepare("SELECT * FROM downloads ORDER BY added_ms, id")
            .map_err(storage)?;
        let rows = stmt.query_map([], Self::row).map_err(storage)?;
        rows.collect::<Result<_, _>>().map_err(storage)
    }

    /// Both native and migrated rows use account/item/source as the primary key.
    /// '/' is immediately followed by '0' in SQLite BINARY order. Restrict the
    /// query to that prefix, then check the fields (IDs may themselves contain '/').
    fn copies(
        store: &Store,
        server: &str,
        account: &str,
        item: &str,
    ) -> Result<Vec<DownloadEntry>, Error> {
        Self::copies_in(&store.conn(), server, account, item)
    }

    fn copies_in(
        db: &rusqlite::Connection,
        server: &str,
        account: &str,
        item: &str,
    ) -> Result<Vec<DownloadEntry>, Error> {
        let mut stmt = db.prepare(
            "SELECT * FROM downloads WHERE id >= ?1 AND id < ?2 AND server_id = ?3 AND account = ?4
             AND json_extract(item, '$.id') = ?5 ORDER BY added_ms, id",
        ).map_err(storage)?;
        let rows = stmt
            .query_map(
                rusqlite::params![
                    format!("{account}/{item}/"),
                    format!("{account}/{item}0"),
                    server,
                    account,
                    item
                ],
                Self::row,
            )
            .map_err(storage)?;
        rows.collect::<Result<Vec<_>, _>>().map_err(storage)
    }

    fn log_failure(stage: &str, e: &Error) {
        log::emit(
            Level::Error,
            &format!(
                "operation=download stage={stage} outcome=failed errorCode={}",
                e.code()
            ),
        );
    }

    fn get(&self, id: &str) -> Result<Option<DownloadEntry>, Error> {
        self.store
            .conn()
            .query_row("SELECT * FROM downloads WHERE id = ?1", [id], Self::row)
            .optional()
            .map_err(storage)
    }

    fn set_state(&self, id: &str, state: DownloadState) -> Result<(), Error> {
        self.store
            .conn()
            .execute(
                "UPDATE downloads SET state = ?2, error = NULL WHERE id = ?1 AND state != 'done'",
                rusqlite::params![id, state.key()],
            )
            .map_err(storage)?;
        Ok(())
    }

    fn set_progress(&self, id: &str, received: i64, total: Option<i64>) -> Result<(), Error> {
        self.store
            .conn()
            .execute(
                "UPDATE downloads SET received = ?2, total = ?3 WHERE id = ?1",
                rusqlite::params![id, received, total],
            )
            .map_err(storage)?;
        Ok(())
    }

    fn unique_path(&self, name: &str) -> Result<String, Error> {
        let (base, ext) = match name.rfind('.') {
            Some(i) if i > 0 => (&name[..i], &name[i..]),
            _ => (name, ""),
        };
        let used: HashSet<String> = {
            let db = self.store.conn();
            let mut stmt = db.prepare("SELECT path FROM downloads").map_err(storage)?;
            let rows = stmt
                .query_map([], |r| Ok(r.get::<_, String>(0)?.to_lowercase()))
                .map_err(storage)?;
            rows.collect::<Result<_, _>>().map_err(storage)?
        };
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

    // Serialize claiming a row with pause/remove/add. Call the host only
    // after releasing the lock: listeners can reenter the queue immediately.
    fn pump(self: &Arc<Self>) {
        if let Err(e) = self.start_next() {
            Self::log_failure("claim", &e);
        }
        self.notify();
    }

    fn start_next(self: &Arc<Self>) -> Result<(), Error> {
        let mut inner = self.lock();
        if inner.active.is_some() || (inner.hold && inner.pause_while_playing) {
            return Ok(());
        }
        // Keep validators private to the stored source JSON. Older clients ignore them.
        let Some((entry, part_etag, part_modified)) = self
            .store
            .conn()
            .query_row(
                "SELECT *, json_extract(source, '$.part_etag') AS part_etag,
                         json_extract(source, '$.part_modified') AS part_modified FROM downloads
                 WHERE state = 'queued' ORDER BY added_ms, id LIMIT 1",
                [],
                |r| {
                    Ok((
                        Self::row(r)?,
                        r.get::<_, Option<String>>("part_etag")?,
                        r.get::<_, Option<String>>("part_modified")?,
                    ))
                },
            )
            .optional()
            .map_err(storage)?
        else {
            return Ok(());
        };
        let Some(request) = inner.requests.get(&entry.id).cloned() else {
            self.set_state(&entry.id, DownloadState::Paused)?;
            return Err(Error::InvalidArgument(
                "missing stream request; resume the download".into(),
            ));
        };
        let handle = tokio::runtime::Handle::try_current()
            .map_err(|_| Error::InvalidArgument("downloads require a Tokio runtime".into()))?;
        self.set_state(&entry.id, DownloadState::Downloading)?;
        let (tx, rx) = oneshot::channel();
        inner.progress_seq += 1;
        inner.active = Some(Active {
            id: entry.id.clone(),
            cancel: Some(tx),
            received: entry.received,
            total: entry.total,
        });
        let this = self.clone();
        handle.spawn(async move {
            let started = Instant::now();
            // Cancellation must also interrupt DNS, headers and throttle sleeps.
            let result = tokio::select! {
                biased;
                _ = rx => Err("已暂停".to_owned()),
                r = this.run(&entry, &request, part_etag.as_deref(), part_modified.as_deref()) => r,
            };
            let error = {
                let mut inner = this.lock();
                let Some(active) = inner.active.take() else {
                    return;
                };
                // A cancelled worker no longer owns the row. The user may
                // already have removed it and added another with the same id.
                if active.cancel.is_none() {
                    None
                } else if let Err((stage, message)) = result
                    .map_err(|e| ("transfer", e))
                    .and_then(|n| this.finish(&entry, n).map_err(|e| ("publish", e)))
                {
                    // Keep the user-facing reason on the row, out of the host log.
                    let saved = this.save_active(&active, DownloadState::Failed, Some(&message));
                    Some((stage, saved.err()))
                } else {
                    inner.requests.remove(&entry.id);
                    None
                }
            };
            if let Some((stage, save_error)) = error {
                if let Some(db) = save_error {
                    Self::log_failure("save_error", &db);
                }
                log::emit(
                    Level::Warn,
                    &format!(
                        "operation=download stage={stage} elapsedMs={} outcome=failed",
                        started.elapsed().as_millis()
                    ),
                );
            }
            this.pump();
        });
        Ok(())
    }

    async fn run(
        &self,
        entry: &DownloadEntry,
        request: &PlaybackRequest,
        part_etag: Option<&str>,
        part_modified: Option<&str>,
    ) -> Result<i64, String> {
        let part_path = part(&entry.path);
        let offset = file_len(&part_path).map_err(|e| e.to_string())?;
        let etag = part_etag.filter(|v| strong_etag(v));
        let validator = etag
            .or_else(|| part_modified.filter(|v| imf_fixdate(v).is_some()))
            .filter(|_| offset > 0);
        let get = |if_range: Option<&str>| {
            let mut req = self.http.get(&request.url);
            for h in &request.headers {
                req = req.header(&h.name, &h.value);
            }
            if let Some(value) = if_range {
                req = req
                    .header("Range", format!("bytes={offset}-"))
                    .header("If-Range", value);
            }
            req.send()
        };
        let sent = |r: reqwest::Result<reqwest::Response>| {
            r.map_err(|e| format!("连接失败：{}", e.without_url()))
        };
        let mut response = sent(get(validator).await)?;
        // Some servers ignore If-Range and return 206 for a different file.
        // A 416 never authenticates a local prefix, even if the sizes match.
        let mut from = if validator.is_some() { offset } else { 0 };
        let response_validator = if etag.is_some() {
            response_etag
        } else {
            single_modified
        };
        if from > 0
            && (response.status() == 416
                || response.status() == 206 && response_validator(&response) != validator)
        {
            drop(response);
            from = 0;
            response = sent(get(None).await)?;
        }
        // A full replacement can have a new length. Only the original media
        // size is authoritative for it, not a previous HTTP Content-Length.
        let expected = if response.status() == 200 {
            entry.source.size
        } else {
            entry.total
        };
        let (start, total) = download_span(&response, from, expected)?;
        let mut first = Some(media_head(&mut response, start).await?);
        let tag = response_etag(&response);
        let modified = if tag.is_some() {
            None
        } else if start > 0 {
            // The matching Last-Modified was already strong, even if this 206 omits Date.
            part_modified
        } else {
            response_modified(&response)
        };
        if offset > 0 && start == 0 {
            let reason = if validator.is_none() {
                "no_validator"
            } else {
                "range_not_confirmed"
            };
            log::emit(
                Level::Info,
                &format!("operation=download stage=resume outcome=restart reason={reason}"),
            );
        }
        let mut received = start;
        let mut file = {
            let mut inner = self.lock();
            let active = inner
                .active
                .as_mut()
                .filter(|a| a.cancel.is_some())
                .ok_or("已暂停")?;
            let file = std::fs::OpenOptions::new()
                .create(start == 0)
                .write(true)
                .append(start > 0)
                .truncate(start == 0)
                .open(&part_path)
                .map_err(|e| format!("无法写入文件：{e}"))?;
            if start > 0
                && file
                    .metadata()
                    .map_err(|e| format!("无法读取临时文件：{e}"))?
                    .len()
                    != start as u64
            {
                return Err("临时文件长度发生变化，请重新下载".into());
            }
            active.received = received;
            active.total = total;
            inner.progress_seq += 1;
            // Bind the validator before writing any bytes so a restart cannot mix versions.
            self.store
                .conn()
                .execute(
                    "UPDATE downloads SET received=?2, total=?3,
                     source=json_set(source,'$.part_etag',?4,'$.part_modified',?5) WHERE id=?1",
                    rusqlite::params![entry.id, received, total, tag, modified],
                )
                .map_err(|e| e.to_string())?;
            file
        };
        let mut last_notify = Instant::now();
        let mut last_save = Instant::now();
        let mut clock = Instant::now();
        let mut got: u64 = 0;
        let mut base_limit = self.lock().speed_limit;
        while let Some(chunk) = match first.take() {
            Some(head) => Some(head.into()),
            None => response.chunk().await.map_err(interrupted)?,
        } {
            received = received
                .checked_add(chunk.len() as i64)
                .filter(|&n| total.is_none_or(|t| n <= t))
                .ok_or("响应超出声明的下载长度")?;
            std::io::Write::write_all(&mut file, &chunk)
                .map_err(|e| format!("写入文件失败：{e}"))?;
            let (limit, seq) = {
                let mut inner = self.lock();
                let active = inner
                    .active
                    .as_mut()
                    .filter(|a| a.cancel.is_some())
                    .ok_or("已暂停")?;
                active.received = received;
                if last_save.elapsed().as_millis() > SAVE_EVERY_MS {
                    last_save = Instant::now();
                    self.set_progress(&entry.id, received, total)
                        .map_err(|e| e.to_string())?;
                }
                inner.progress_seq += 1;
                (inner.speed_limit, inner.progress_seq)
            };
            // A new limit counts from now, not from bytes received at the old one.
            if limit != base_limit {
                base_limit = limit;
                got = 0;
                clock = Instant::now();
            }
            if limit > 0 {
                got += chunk.len() as u64;
                let due = Duration::from_secs_f64(got as f64 / (u64::from(limit) << 20) as f64);
                // Short sleeps so a pause, a player or a new limit takes effect at once.
                while self.lock().speed_limit == limit {
                    let ahead = due.saturating_sub(clock.elapsed());
                    if ahead <= Duration::from_millis(20) {
                        break;
                    }
                    tokio::time::sleep(ahead.min(THROTTLE_SLICE)).await;
                }
            }
            if last_notify.elapsed().as_millis() > NOTIFY_EVERY_MS {
                last_notify = Instant::now();
                if let Some(listener) = self.listener() {
                    listener.progress(entry.id.clone(), entry.added_ms, seq, received, total);
                }
            }
        }
        std::io::Write::flush(&mut file).map_err(|e| format!("写入文件失败：{e}"))?;
        if received <= 0 || total.is_some_and(|t| received != t) {
            return Err(format!(
                "下载不完整，收到 {received} 字节，预期 {} 字节",
                total.unwrap_or(1)
            ));
        }
        Ok(received)
    }

    /// `.part` becomes the real file.
    fn finish(&self, entry: &DownloadEntry, size: i64) -> Result<(), String> {
        if Path::new(&entry.path).exists() {
            return Err("目标文件已存在，未覆盖".into());
        }
        if file_len(&part(&entry.path)).map_err(|e| e.to_string())? != size {
            return Err("临时文件长度发生变化，未完成下载".into());
        }
        std::fs::rename(part(&entry.path), &entry.path)
            .map_err(|e| format!("无法完成文件：{e}"))?;
        self.store
            .conn()
            .execute(
                "UPDATE downloads SET state = 'done', error = NULL, received = ?2, total = ?2,
                 source=json_remove(source,'$.part_etag','$.part_modified') WHERE id = ?1",
                rusqlite::params![entry.id, size],
            )
            .map_err(|e| e.to_string())?;
        Ok(())
    }

    fn enqueue(
        self: Arc<Self>,
        server_id: String,
        account: String,
        item: MediaItem,
        source: MediaSource,
        request: PlaybackRequest,
        only_new: bool,
    ) -> Result<Option<DownloadEntry>, Error> {
        if [&server_id, &account, &item.id, &source.id]
            .iter()
            .any(|id| id.trim().is_empty())
            || source.item_id != item.id
        {
            return Err(Error::InvalidArgument(
                "download needs a server, account, item and a source belonging to that item".into(),
            ));
        }
        validate_request(&request)?;
        let id = format!("{account}/{}/{}", item.id, source.id);
        let mut inner = self.lock();
        if only_new && !Self::copies(&self.store, &server_id, &account, &item.id)?.is_empty() {
            return Ok(None);
        }
        if let Some(mut existing) = self.get(&id)? {
            if existing.server_id != server_id
                || existing.item.id != item.id
                || existing.source.id != source.id
                || existing.account != account
            {
                return Err(Error::InvalidArgument(
                    "download ID belongs to another account, item or source".into(),
                ));
            }
            if !matches!(
                existing.state,
                DownloadState::Done | DownloadState::Downloading
            ) {
                self.set_state(&id, DownloadState::Queued)?;
                inner.requests.insert(id, request);
                existing.state = DownloadState::Queued;
                existing.error = None;
                drop(inner);
                self.start_next()?;
                self.notify();
            }
            return Ok(Some(existing));
        }
        let total = source.size.filter(|&s| s > 0);
        let mut stored = source;
        // External subtitle addresses can carry tokens and don't work offline.
        stored.streams.retain(|s| !s.is_external);
        for stream in &mut stored.streams {
            stream.delivery_url = None;
        }
        if stored
            .stream_key
            .as_ref()
            .is_some_and(|s| s.contains("://") || s.contains('?'))
        {
            stored.stream_key = None;
        }
        let path = self.unique_path(&file_name(&item, &stored))?;
        // A removed job can be re-added with the same ID within one clock tick.
        inner.last_added_ms = now_ms().max(inner.last_added_ms.saturating_add(1));
        let entry = DownloadEntry {
            id: id.clone(),
            server_id,
            account,
            item,
            source: stored,
            path,
            state: DownloadState::Queued,
            received: 0,
            total,
            error: None,
            position_ms: 0,
            played: false,
            progress_ms: None,
            added_ms: inner.last_added_ms,
            progress_seq: 0,
            attachments: Vec::new(),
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
        inner.requests.insert(id, request);
        drop(inner);
        self.start_next()?;
        self.notify();
        Ok(Some(entry))
    }

    fn remove_checked(
        &self,
        id: String,
        expected: Option<(i64, DownloadState)>,
    ) -> Result<bool, Error> {
        let mut inner = self.lock();
        let Some(e) = self.get(&id)? else {
            return Ok(false);
        };
        if expected.is_some_and(|key| key != (e.added_ms, e.state)) {
            return Ok(false);
        }
        self.store
            .conn()
            .execute("DELETE FROM downloads WHERE id = ?1", [&id])
            .map_err(storage)?;
        if let Some(a) = inner.active.as_mut().filter(|a| a.id == id) {
            drop(a.cancel.take());
        }
        inner.requests.remove(&id);
        let path = if e.state == DownloadState::Done {
            PathBuf::from(&e.path)
        } else {
            part(&e.path)
        };
        let result = match std::fs::remove_file(path) {
            Err(e) if e.kind() != std::io::ErrorKind::NotFound => {
                Err(Error::Storage(format!("download file removal: {e}")))
            }
            _ => Ok(()),
        };
        drop(inner);
        e.delete_attachments();
        self.notify();
        result.map(|_| true)
    }

    fn update_hold(self: &Arc<Self>, playing: Option<bool>, pause: Option<bool>) {
        let mut inner = self.lock();
        inner.hold = playing.unwrap_or(inner.hold);
        inner.pause_while_playing = pause.unwrap_or(inner.pause_while_playing);
        if inner.hold && inner.pause_while_playing {
            if let Some(a) = inner.active.as_mut() {
                if let Err(e) = self.stop_active(a, DownloadState::Queued) {
                    drop(inner);
                    Self::log_failure("hold", &e);
                    return;
                }
            }
        }
        drop(inner);
        self.pump();
    }

    fn stop_active(&self, a: &mut Active, state: DownloadState) -> Result<(), Error> {
        if a.cancel.is_none() {
            return Ok(());
        }
        self.save_active(a, state, None)?;
        drop(a.cancel.take()); // dropping the sole sender wakes the transfer
        Ok(())
    }

    fn save_active(
        &self,
        a: &Active,
        state: DownloadState,
        error: Option<&str>,
    ) -> Result<(), Error> {
        self.store.conn().execute(
            "UPDATE downloads SET state = ?2, received = ?3, total = ?4, error = ?5 WHERE id = ?1",
            rusqlite::params![a.id, state.key(), a.received, a.total, error],
        ).map_err(storage)?;
        Ok(())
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
        let existing = this.all()?;
        this.lock().last_added_ms = existing.last().map_or(0, |row| row.added_ms);
        for mut e in existing {
            if e.validate_attachments(true) {
                this.persist_attachments(&e)?;
            }
            if e.state == DownloadState::Done {
                if !Path::new(&e.path)
                    .try_exists()
                    .map_err(|e| Error::Storage(format!("download metadata: {e}")))?
                {
                    this.store
                        .conn()
                        .execute("DELETE FROM downloads WHERE id = ?1", [&e.id])
                        .map_err(storage)?;
                    e.delete_attachments();
                }
            } else {
                this.set_progress(&e.id, file_len(&part(&e.path))?, e.total)?;
                if matches!(e.state, DownloadState::Queued | DownloadState::Downloading) {
                    this.set_state(&e.id, DownloadState::Paused)?;
                }
            }
        }
        *this
            .store
            .downloads
            .lock()
            .unwrap_or_else(|e| e.into_inner()) = Arc::downgrade(&this);
        Ok(this)
    }

    pub fn set_listener(&self, listener: Option<Arc<dyn DownloadListener>>) {
        *self.listener.lock().unwrap_or_else(|e| e.into_inner()) = listener;
    }

    /// Every download, oldest first, with live progress for the running one.
    pub fn entries(&self) -> Result<Vec<DownloadEntry>, Error> {
        let inner = self.lock();
        let mut all = self.all()?;
        inner.update_progress(&mut all);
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
        self.enqueue(server_id, account, item, source, request, false)?
            .ok_or_else(|| Error::ItemUnavailable("下载任务已更改".into()))
    }

    /// A bulk selection never resumes, pauses or replaces an existing job,
    /// even when it arrived after the preview was confirmed.
    pub async fn add_new(
        self: Arc<Self>,
        server_id: String,
        account: String,
        item: MediaItem,
        source: MediaSource,
        request: PlaybackRequest,
    ) -> Result<bool, Error> {
        Ok(self
            .enqueue(server_id, account, item, source, request, true)?
            .is_some())
    }

    pub fn pause(&self, id: String) {
        let result = {
            let mut inner = self.lock();
            if let Some(a) = inner
                .active
                .as_mut()
                .filter(|a| a.id == id && a.cancel.is_some())
            {
                self.stop_active(a, DownloadState::Paused)
            } else {
                self.set_state(&id, DownloadState::Paused)
            }
        };
        if let Err(e) = result {
            Self::log_failure("pause", &e);
        }
        self.notify();
    }

    /// Queues it again with a fresh stream request.
    pub async fn resume(
        self: Arc<Self>,
        id: String,
        request: PlaybackRequest,
    ) -> Result<(), Error> {
        validate_request(&request)?;
        let mut inner = self.lock();
        let Some(e) = self.get(&id)? else {
            return Err(Error::InvalidArgument(
                "no such download; call add first".into(),
            ));
        };
        if matches!(e.state, DownloadState::Done | DownloadState::Downloading) {
            return Ok(());
        }
        self.set_state(&id, DownloadState::Queued)?;
        inner.requests.insert(id, request);
        drop(inner);
        self.start_next()?;
        self.notify();
        Ok(())
    }

    /// Deletes the download and its files.
    pub fn remove(&self, id: String) -> Result<(), Error> {
        self.remove_checked(id, None).map(|_| ())
    }

    /// Delete only the incarnation and state the user acted on. A completed
    /// file requires fresh confirmation, even if the job was just transferring.
    pub fn remove_if_current(
        &self,
        id: String,
        added_ms: i64,
        state: DownloadState,
    ) -> Result<bool, Error> {
        self.remove_checked(id, Some((added_ms, state)))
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
        self.store
            .playable_download(server_id, item_id, account, source_id)
    }

    /// Any state, this version first.
    pub fn find(
        &self,
        server_id: String,
        item_id: String,
        account: String,
        source_id: Option<String>,
    ) -> Option<DownloadEntry> {
        let inner = self.lock();
        let mut copies = Self::copies(&self.store, &server_id, &account, &item_id)
            .inspect_err(|e| Self::log_failure("lookup", e))
            .ok()?;
        inner.update_progress(&mut copies);
        copies
            .into_iter()
            .min_by_key(|e| source_id.as_ref() != Some(&e.source.id))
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
        let changed = save_progress(
            &self.store.conn(),
            &server_id,
            &item_id,
            &account,
            position_ms,
            played,
        )?;
        if changed {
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
        self.update_hold(None, Some(on));
    }

    /// The host calls this when a player opens (true) and closes (false).
    pub async fn set_playing(self: Arc<Self>, playing: bool) {
        self.update_hold(Some(playing), None);
    }

    /// Something is waiting for the player to close (the page says so).
    pub fn waiting_for_playback(&self) -> bool {
        let holds = {
            let inner = self.lock();
            inner.hold && inner.pause_while_playing
        };
        if !holds {
            return false;
        }
        let waiting = self.store.conn().query_row(
            "SELECT EXISTS(SELECT 1 FROM downloads WHERE state IN ('queued','downloading'))",
            [],
            |row| row.get(0),
        );
        waiting.unwrap_or_else(|e| {
            Self::log_failure("waiting", &storage(e));
            false
        })
    }
}

#[uniffi::export]
pub fn download_speed_limits() -> Vec<u32> {
    SPEED_LIMITS.to_vec()
}

pub(crate) fn save_progress(
    db: &rusqlite::Connection,
    server_id: &str,
    item_id: &str,
    account: &str,
    position_ms: i64,
    played: bool,
) -> Result<bool, Error> {
    let changed = db
        .execute(
            "UPDATE downloads SET position_ms = ?4, played = ?5, progress_ms = ?6
                 WHERE server_id = ?1 AND account = ?3 AND state = 'done'
                 AND id >= ?7 AND id < ?8 AND json_extract(item, '$.id') = ?2",
            rusqlite::params![
                server_id,
                item_id,
                account,
                if played { 0 } else { position_ms.max(0) },
                i64::from(played),
                now_ms(),
                format!("{account}/{item_id}/"),
                format!("{account}/{item_id}0")
            ],
        )
        .map_err(storage)?;
    Ok(changed > 0)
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
