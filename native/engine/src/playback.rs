//! The native hosts supply confirmed player positions. SQLite is the handoff
//! between a synchronous player callback and asynchronous, retryable delivery.
use std::collections::VecDeque;
use std::sync::{Arc, Mutex, Weak};
use std::time::{Duration, Instant};

use rusqlite::{params, OptionalExtension};

use crate::ffi::ServerAccount;
use crate::log::{self, Level};
use crate::models::{MediaSource, ReportKind, UserData};
use crate::net::{now_ms, random_hex};
use crate::store::{storage, Store};
use crate::Error;

const REPORT_INTERVAL: Duration = Duration::from_secs(10);
const MAX_REPLAY_AGE: i64 = 3 * 24 * 60 * 60 * 1000;

fn played_after_pending(last_played_ms: i64, pending_ms: i64) -> bool {
    // Allow two minutes of clock skew between the device and the server.
    last_played_ms.saturating_sub(pending_ms) > 2 * 60 * 1000
}

pub(crate) struct Delivery<'a> {
    pub server: &'a str,
    pub scope: &'a str,
    pub source: &'a MediaSource,
    pub session: Option<&'a str>,
    pub kind: ReportKind,
    pub position_ms: i64,
    pub paused: bool,
    pub replay: bool,
}

#[derive(Clone)]
struct Event {
    kind: ReportKind,
    position: i64,
    duration: Option<i64>,
    paused: bool,
    revision: String,
}

#[derive(Default)]
struct State {
    owner: u64,
    active: bool,
    last: Option<(i64, bool)>,
    sent_at: Option<Instant>,
    queue: VecDeque<Event>,
    stop_error: Option<Error>,
}

// Two windows or two handles on the same file must share a delivery lock.
// A stalled server never holds the SQLite mutex or another title's lock.
struct Lane {
    key: (String, String, String),
    state: Mutex<State>,
    network: tokio::sync::Mutex<()>,
}

impl Lane {
    fn get(store: &Store, scope: &str, item: &str) -> Arc<Self> {
        static LANES: Mutex<Vec<Weak<Lane>>> = Mutex::new(Vec::new());
        let path = store
            .conn()
            .path()
            .filter(|s| !s.is_empty())
            .map(String::from)
            .unwrap_or_else(|| format!("memory:{store:p}"));
        let key = (path, scope.to_owned(), item.to_owned());
        let mut lanes = LANES.lock().unwrap_or_else(|e| e.into_inner());
        lanes.retain(|lane| lane.strong_count() != 0);
        if let Some(lane) = lanes
            .iter()
            .filter_map(Weak::upgrade)
            .find(|lane| lane.key == key)
        {
            return lane;
        }
        let lane = Arc::new(Self {
            key,
            state: Mutex::default(),
            network: tokio::sync::Mutex::new(()),
        });
        lanes.push(Arc::downgrade(&lane));
        lane
    }

    fn state(&self) -> std::sync::MutexGuard<'_, State> {
        self.state.lock().unwrap_or_else(|e| e.into_inner())
    }
}

#[derive(uniffi::Object)]
pub struct PlaybackRun {
    store: Arc<Store>,
    lane: Arc<Lane>,
    order: u64,
    id: String,
    server: String,
    scope: String,
    account: Option<Arc<ServerAccount>>,
    source: MediaSource,
    session: Option<String>,
    download: Option<String>,
}

impl Drop for PlaybackRun {
    fn drop(&mut self) {
        let mut state = self.lane.state();
        if state.owner == self.order {
            state.active = false;
            state.queue.clear();
        }
    }
}

fn required(field: &str, value: &str) -> Result<(), Error> {
    if value.trim().is_empty() {
        return Err(Error::InvalidArgument(format!(
            "playback: {field} cannot be blank"
        )));
    }
    Ok(())
}

fn valid_position(ms: i64) -> Result<(), Error> {
    viora_core::emby_report_ticks(ms).map(drop).ok_or_else(|| {
        Error::InvalidArgument(format!(
            "playback: position_ms must be 0..={}",
            i64::MAX / 10_000
        ))
    })
}

#[derive(uniffi::Record)]
pub struct ResumeCopy {
    pub account_scope: String,
    pub item_id: String,
    pub remote: Option<UserData>,
    pub selected: bool,
    /// Duration of the file, falling back to the server item's duration.
    pub runtime_ms: Option<i64>,
}

/// A different cut can share a title and episode number. Allow small differences
/// in credits (5% of the shorter cut, at most two minutes). Servers that omit
/// duration still get bookmark sharing, bounded by any duration we do know.
#[uniffi::export]
pub fn compatible_resume(
    position_ms: i64,
    from_runtime_ms: Option<i64>,
    to_runtime_ms: Option<i64>,
) -> bool {
    if viora_core::emby_report_ticks(position_ms).is_none() {
        return false;
    }
    let from = from_runtime_ms.filter(|&ms| ms > 0);
    let to = to_runtime_ms.filter(|&ms| ms > 0);
    if from.is_some_and(|ms| position_ms >= ms) || to.is_some_and(|ms| position_ms >= ms) {
        return false;
    }
    match (from, to) {
        (Some(a), Some(b)) => (a - b).abs() <= (a.min(b) / 20).min(120_000),
        _ => true,
    }
}

#[uniffi::export(async_runtime = "tokio")]
impl Store {
    /// One real player run. Preparing a stream alone never supersedes the current run.
    pub fn open_playback(
        self: Arc<Self>,
        server_id: String,
        account_scope: String,
        account: Option<Arc<ServerAccount>>,
        source: MediaSource,
        play_session_id: Option<String>,
        download_id: Option<String>,
    ) -> Result<Arc<PlaybackRun>, Error> {
        required("server_id", &server_id)?;
        required("account_scope", &account_scope)?;
        required("source.item_id", &source.item_id)?;
        required("source.id", &source.id)?;
        if let Some(a) = &account {
            a.playback_owner(&server_id, &account_scope)?;
        } else if download_id.is_none() {
            return Err(Error::InvalidArgument(
                "open_playback: missing account or download".into(),
            ));
        }
        if let Some(id) = &download_id {
            required("download_id", id)?;
            self.check_download(id, &server_id, &account_scope, &source)?;
        }
        static NEXT: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(1);
        let lane = Lane::get(&self, &account_scope, &source.item_id);
        Ok(Arc::new(PlaybackRun {
            store: self,
            lane,
            order: NEXT.fetch_add(1, std::sync::atomic::Ordering::Relaxed),
            id: random_hex(1),
            server: server_id,
            scope: account_scope,
            account,
            source,
            session: play_session_id.or_else(|| download_id.as_ref().map(|_| random_hex(2))),
            download: download_id,
        }))
    }

    /// Explicit seeks bypass this default. A newer remote play wins, including completion.
    pub fn resume_position(
        &self,
        account_scope: String,
        item_id: String,
        remote: Option<UserData>,
    ) -> Result<i64, Error> {
        self.resume_point(&account_scope, &item_id, remote.as_ref())
            .map(|p| p.0)
    }

    /// Overlay an unconfirmed or newer local play on a history/resume feed.
    /// Zero alone is not evidence that the viewer completed the item.
    pub fn local_play(
        &self,
        account_scope: String,
        item_id: String,
        remote: Option<UserData>,
    ) -> Result<Option<UserData>, Error> {
        let (position_ms, at, _, local) =
            self.resume_point(&account_scope, &item_id, remote.as_ref())?;
        Ok(local.map(|played| UserData {
            position_ms,
            played,
            favorite: remote.is_some_and(|r| r.favorite),
            last_played_ms: Some(at),
        }))
    }

    /// Among compatible versions use the freshest viewing, then the selected
    /// copy, then the furthest. An empty, undated item is not a completed play.
    pub fn resume_across(&self, copies: Vec<ResumeCopy>) -> Result<i64, Error> {
        let target = copies
            .iter()
            .find(|c| c.selected)
            .and_then(|c| c.runtime_ms);
        let mut best = (0, false, 0);
        for copy in copies {
            let (position, at, recorded_runtime, _) =
                self.resume_point(&copy.account_scope, &copy.item_id, copy.remote.as_ref())?;
            if !compatible_resume(position, recorded_runtime.or(copy.runtime_ms), target) {
                continue;
            }
            let watched = at > 0 || position > 0 || copy.remote.is_some_and(|r| r.played);
            best = best.max((at.max(0), copy.selected && watched, position));
        }
        Ok(best.2)
    }

    /// Retry durable stops for this authenticated account after connection or restart.
    pub async fn replay_playback(
        &self,
        server_id: String,
        account_scope: String,
        account: Arc<ServerAccount>,
    ) -> Result<i32, Error> {
        required("server_id", &server_id)?;
        account.playback_owner(&server_id, &account_scope)?;
        self.replay(&server_id, &account_scope, &account).await
    }
}

#[uniffi::export]
impl PlaybackRun {
    /// Commit before returning. True asks the host to schedule flush without delaying playback.
    pub fn record(
        &self,
        kind: ReportKind,
        position_ms: i64,
        paused: bool,
        ended: bool,
    ) -> Result<bool, Error> {
        self.record_sample(kind, position_ms, paused, ended.then_some(true), None)
    }

    /// Prefer the actual file length measured by the decoder over catalog metadata.
    pub fn record_stop(
        &self,
        position_ms: i64,
        ended: bool,
        duration_ms: Option<i64>,
    ) -> Result<bool, Error> {
        self.record_sample(
            ReportKind::Stopped,
            position_ms,
            false,
            ended.then_some(true),
            duration_ms,
        )
    }

    /// An explicit A/B replay remains resumable even in the last 10% of the file.
    pub fn record_loop_stop(
        &self,
        position_ms: i64,
        duration_ms: Option<i64>,
    ) -> Result<bool, Error> {
        self.record_sample(
            ReportKind::Stopped,
            position_ms,
            false,
            Some(false),
            duration_ms,
        )
    }
}

fn watched(position: i64, duration: Option<i64>) -> bool {
    // ceil(0.9 * duration), without floating-point rounding or overflow.
    duration.is_some_and(|ms| ms > 0 && position >= ms - ms / 10)
}

impl PlaybackRun {
    fn record_sample(
        &self,
        kind: ReportKind,
        position_ms: i64,
        paused: bool,
        completion: Option<bool>,
        measured: Option<i64>,
    ) -> Result<bool, Error> {
        valid_position(position_ms)?;
        let stop = kind == ReportKind::Stopped;
        if completion == Some(true) && !stop {
            return Err(Error::InvalidArgument(
                "playback: ended requires STOPPED".into(),
            ));
        }
        let mut state = self.lane.state();
        let first = state.owner != self.order;
        if state.owner > self.order || (!first && !state.active) {
            return Err(Error::Cancelled(
                "playback: session has ended or been superseded".into(),
            ));
        }
        if !first && kind == ReportKind::Start {
            return Err(Error::InvalidArgument("playback: duplicate START".into()));
        }
        if !first && !stop && state.last == Some((position_ms, paused)) {
            return Ok(false);
        }
        let revision = random_hex(2);
        let duration = measured
            .filter(|&ms| ms > 0)
            .or(self.source.runtime_ms)
            .filter(|&ms| ms > 0);
        let ended = completion.unwrap_or_else(|| stop && watched(position_ms, duration));
        let position = if ended {
            duration.unwrap_or(position_ms)
        } else {
            position_ms
        };
        valid_position(position)?;
        let downloads_changed = self.persist(&revision, position, ended, kind, duration)?;
        if first {
            *state = State {
                owner: self.order,
                ..State::default()
            };
        }
        state.active = !stop;
        let pause_changed = state.last.is_some_and(|(_, was)| was != paused);
        state.last = Some((position_ms, paused));
        // A detached download still has a durable stop. Replay owns delivery
        // until an authenticated account is available again.
        let flush = self.account.is_some()
            && Self::enqueue(
                &mut state,
                Event {
                    kind,
                    position,
                    duration,
                    paused,
                    revision,
                },
                pause_changed,
            );
        drop(state);
        if downloads_changed {
            // Listeners may re-enter both playback and the downloader.
            let downloads = self
                .store
                .downloads
                .lock()
                .unwrap_or_else(|e| e.into_inner())
                .upgrade();
            if let Some(downloads) = downloads {
                downloads.notify();
            }
        }
        Ok(flush)
    }
}

#[uniffi::export(async_runtime = "tokio")]
impl PlaybackRun {
    /// Drain in callback order even if host tasks started in reverse order.
    pub async fn flush(&self) -> Result<(), Error> {
        let Some(account) = &self.account else {
            return Ok(());
        };
        let _send = self.lane.network.lock().await;
        let mut failed = None;
        loop {
            let event = {
                let state = self.lane.state();
                if state.owner != self.order {
                    return Ok(());
                }
                if let Some(error) = &state.stop_error {
                    return Err(error.clone());
                }
                // A host task can be cancelled during delivery. Do not lose the
                // queued stop (or report success to a later flush) in that case.
                state.queue.front().cloned()
            };
            let Some(event) = event else {
                return failed.map_or(Ok(()), Err);
            };
            let began = Instant::now();
            let stop = event.kind == ReportKind::Stopped;
            let mut measured;
            let source = if event.duration == self.source.runtime_ms {
                &self.source
            } else {
                measured = self.source.clone();
                measured.runtime_ms = event.duration;
                &measured
            };
            let result = account
                .deliver(&Delivery {
                    server: &self.server,
                    scope: &self.scope,
                    source,
                    session: self.session.as_deref(),
                    kind: event.kind,
                    position_ms: event.position,
                    paused: event.paused,
                    replay: false,
                })
                .await
                .and_then(|()| {
                    if stop {
                        self.store.ack(
                            &self.scope,
                            &self.source.item_id,
                            &event.revision,
                            false,
                        )?;
                    }
                    Ok(())
                });
            let stage = event.kind;
            {
                let mut state = self.lane.state();
                // Progress may have been coalesced or the source switched
                // while the network request was outstanding.
                if state.owner == self.order
                    && state
                        .queue
                        .front()
                        .is_some_and(|head| head.revision == event.revision)
                {
                    state.queue.pop_front();
                    if stop {
                        state.stop_error = result.as_ref().err().cloned();
                    }
                }
            }
            if let Err(e) = result {
                log::emit(Level::Warn, &format!("operation=playback sessionId={} stage={stage:?} outcome=failed errorCode={} elapsedMs={}", self.id, e.code(), began.elapsed().as_millis()));
                if stop {
                    return Err(e);
                }
                failed = Some(e);
            } else if stop {
                log::emit(Level::Info, &format!("operation=playback sessionId={} stage=Stopped outcome=confirmed elapsedMs={}", self.id, began.elapsed().as_millis()));
                return Ok(());
            }
        }
    }
}

impl PlaybackRun {
    fn enqueue(state: &mut State, event: Event, pause_changed: bool) -> bool {
        let progress = event.kind == ReportKind::Progress;
        if progress
            && !pause_changed
            && state
                .sent_at
                .is_some_and(|at| at.elapsed() < REPORT_INTERVAL)
        {
            return false;
        }
        if progress
            && state
                .queue
                .back()
                .is_some_and(|e| e.kind == ReportKind::Progress)
        {
            state.queue.pop_back();
        }
        state.queue.push_back(event);
        state.sent_at = Some(Instant::now());
        true
    }

    fn persist(
        &self,
        revision: &str,
        position: i64,
        ended: bool,
        kind: ReportKind,
        duration: Option<i64>,
    ) -> Result<bool, Error> {
        let mut db = self.store.conn();
        let now = now_ms();
        let item = &self.source.item_id;
        let resume = if ended { 0 } else { position };
        let tx = db.transaction().map_err(storage)?;
        if let Some(id) = &self.download {
            // Opening a downloaded file alone does not undo a completed viewing.
            if kind == ReportKind::Start {
                return Ok(false);
            }
            let changed = tx
                .execute(
                    "UPDATE downloads SET position_ms=?1, played=?2, progress_ms=?3
                 WHERE id=?4 AND account=?5 AND server_id=?6 AND state='done'
                 AND json_extract(item,'$.id')=?7 AND json_extract(source,'$.id')=?8",
                    params![
                        resume,
                        ended,
                        now,
                        id,
                        self.scope,
                        self.server,
                        item,
                        self.source.id
                    ],
                )
                .map_err(storage)?;
            if changed != 1 {
                return Err(Error::ItemUnavailable(
                    "playback: download no longer matches this account, item and version".into(),
                ));
            }
        }

        tx.execute(
            "INSERT INTO play_history(account,item_id,played_at_ms,resume_ms,played) VALUES (?1,?2,?3,?4,?5)
             ON CONFLICT(account,item_id) DO UPDATE SET played_at_ms=excluded.played_at_ms,resume_ms=excluded.resume_ms,played=excluded.played",
            params![self.scope, item, now, resume, ended],
        ).map_err(storage)?;
        tx.execute(
            "INSERT OR REPLACE INTO pending_reports(account,item_id,server_id,source_id,position_ms,at_ms,
             play_session_id,revision,duration_ms,ended) VALUES (?1,?2,?3,?4,?5,?6,?7,?8,?9,?10)",
            params![self.scope, item, self.server, self.source.id, position, now, self.session,
                    revision, duration, ended],
        ).map_err(storage)?;
        if kind != ReportKind::Progress {
            Store::trim_history(&tx).map_err(storage)?;
        }
        // A local file updated its exact version above. Only streaming stops
        // propagate the item bookmark to all of its downloaded versions.
        let changed = self.download.is_none()
            && kind == ReportKind::Stopped
            && crate::downloads::save_progress(
                &tx,
                &self.server,
                item,
                &self.scope,
                resume,
                ended,
            )?;
        tx.commit().map_err(storage)?;
        Ok(self.download.is_some() || changed)
    }
}

#[test]
fn completion_boundary_requires_a_known_positive_duration() {
    assert!(!watched(899, Some(1000)));
    assert!(watched(900, Some(1000)));
    assert!(!watched(900, Some(1001)));
    assert!(watched(901, Some(1001)));
    for unknown in [None, Some(0), Some(-1)] {
        assert!(!watched(999, unknown));
    }
}

struct Saved {
    item: String,
    source: String,
    session: Option<String>,
    position: i64,
    at: i64,
    duration: Option<i64>,
    revision: String,
}

impl Store {
    fn resume_point(
        &self,
        account_scope: &str,
        item_id: &str,
        remote: Option<&UserData>,
    ) -> Result<(i64, i64, Option<i64>, Option<bool>), Error> {
        required("account_scope", account_scope)?;
        required("item_id", item_id)?;
        // A history row may only have a timestamp, especially after an import.
        // Read it in this snapshot even when the position comes from the server.
        let local = self
            .conn()
            .query_row(
                "SELECT CASE WHEN ended THEN 0 ELSE position_ms END, at_ms, 1, duration_ms, ended FROM pending_reports
             WHERE account=?1 AND item_id=?2
             UNION ALL SELECT resume_ms, played_at_ms, 0, NULL, played FROM play_history
             WHERE account=?1 AND item_id=?2 LIMIT 1",
                params![account_scope, item_id],
                |r| {
                    Ok((
                        r.get::<_, Option<i64>>(0)?,
                        r.get::<_, i64>(1)?,
                        r.get::<_, bool>(2)?,
                        r.get::<_, Option<i64>>(3)?.filter(|&ms| ms > 0),
                        r.get::<_, bool>(4)?,
                    ))
                },
            )
            .optional()
            .map_err(storage)?;
        let remote_ms = remote
            .filter(|r| !r.played)
            .map_or(0, |r| r.position_ms.max(0));
        if let Some((Some(ms), at, pending, runtime, played)) = local {
            let prefer = match remote.and_then(|r| r.last_played_ms) {
                Some(time) => time <= at,
                // Servers without a last-played time can return an empty
                // progress row for a just-restored bookmark.
                None => {
                    pending
                        || remote.is_none_or(|r| !r.played && r.position_ms == 0)
                        || now_ms().saturating_sub(at) <= 60_000
                }
            };
            if prefer {
                valid_position(ms)?;
                return Ok((ms, at, runtime, Some(played)));
            }
        }
        valid_position(remote_ms)?;
        let time = match remote.and_then(|r| r.last_played_ms) {
            Some(at) => at,
            None if remote_ms > 0 => local.map_or(0, |(_, at, _, _, _)| at),
            _ => 0,
        };
        Ok((remote_ms, time, None, None))
    }

    fn ack(&self, scope: &str, item: &str, revision: &str, superseded: bool) -> Result<(), Error> {
        let mut db = self.conn();
        let tx = db.transaction().map_err(storage)?;
        let removed = tx
            .execute(
                "DELETE FROM pending_reports WHERE account=?1 AND item_id=?2 AND revision=?3",
                params![scope, item, revision],
            )
            .map_err(storage)?;
        if superseded && removed == 1 {
            tx.execute(
                "UPDATE play_history SET resume_ms=NULL, played=0 WHERE account=?1 AND item_id=?2",
                params![scope, item],
            )
            .map_err(storage)?;
        }
        tx.commit().map_err(storage)
    }

    fn saved(&self, server: &str, scope: &str) -> Result<Vec<Saved>, Error> {
        let db = self.conn();
        let mut stmt = db
            .prepare(
                "SELECT item_id,source_id,play_session_id,position_ms,at_ms,duration_ms,revision
             FROM pending_reports WHERE server_id=?1 AND account=?2 ORDER BY at_ms DESC",
            )
            .map_err(storage)?;
        let rows = stmt
            .query_map(params![server, scope], |r| {
                Ok(Saved {
                    item: r.get(0)?,
                    source: r.get(1)?,
                    session: r.get(2)?,
                    position: r.get(3)?,
                    at: r.get(4)?,
                    duration: r.get(5)?,
                    revision: r.get(6)?,
                })
            })
            .map_err(storage)?;
        rows.collect::<Result<_, _>>().map_err(storage)
    }

    async fn replay(
        &self,
        server: &str,
        scope: &str,
        account: &ServerAccount,
    ) -> Result<i32, Error> {
        let mut sent = 0;
        let mut failed = None;
        for saved in self.saved(server, scope)? {
            let started = Instant::now();
            let (level, status) = match self.replay_one(server, scope, account, &saved).await {
                Ok(outcome) => {
                    if outcome == "confirmed" {
                        sent += 1;
                    }
                    (Level::Info, format!("outcome={outcome}"))
                }
                Err(e) => {
                    let status = format!("outcome=failed errorCode={}", e.code());
                    failed = Some(e);
                    (Level::Warn, status)
                }
            };
            log::emit(
                level,
                &format!(
                    "operation=playback stage=replay {status} elapsedMs={}",
                    started.elapsed().as_millis()
                ),
            );
        }
        failed.map_or(Ok(sent), Err)
    }

    async fn replay_one(
        &self,
        server: &str,
        scope: &str,
        account: &ServerAccount,
        saved: &Saved,
    ) -> Result<&'static str, Error> {
        let lane = Lane::get(self, scope, &saved.item);
        let _send = lane.network.lock().await;
        let current = || -> Result<bool, Error> {
            // A scheduled live stop still owns delivery until its flush starts.
            let state = lane.state();
            if state.active || !state.queue.is_empty() {
                return Ok(false);
            }
            self.conn().query_row(
                "SELECT EXISTS(SELECT 1 FROM pending_reports WHERE account=?1 AND item_id=?2 AND revision=?3 AND at_ms=?4)",
                params![scope, saved.item, saved.revision, saved.at], |r|r.get(0),
            ).map_err(storage)
        };
        if !current()? {
            return Ok("superseded");
        }
        if now_ms().saturating_sub(saved.at) > MAX_REPLAY_AGE {
            self.ack(scope, &saved.item, &saved.revision, false)?;
            return Ok("expired");
        }
        valid_position(saved.position)?;
        required("source_id", &saved.source)?;
        let remote = account.item(saved.item.clone()).await?;
        if remote.id != saved.item {
            return Err(Error::InvalidResponse(
                "replay: item identity changed".into(),
            ));
        }
        // Recheck after the network round trip. A local user may already be watching again.
        account.playback_owner(server, scope)?;
        if !current()? {
            return Ok("superseded");
        }
        if remote
            .user_data
            .as_ref()
            .and_then(|u| u.last_played_ms)
            .is_some_and(|t| played_after_pending(t, saved.at))
        {
            self.ack(scope, &saved.item, &saved.revision, true)?;
            return Ok("remote_newer");
        }
        // Persist no stream URLs, headers, titles, tokens or track payloads.
        let source = MediaSource {
            item_id: saved.item.clone(),
            id: saved.source.clone(),
            runtime_ms: saved.duration.or(remote.runtime_ms),
            container: String::new(),
            name: None,
            size: None,
            bitrate: None,
            is_remote: false,
            stream_key: None,
            streams: vec![],
        };
        account
            .deliver(&Delivery {
                server,
                scope,
                source: &source,
                session: saved.session.as_deref(),
                kind: ReportKind::Stopped,
                position_ms: saved.position,
                paused: false,
                replay: true,
            })
            .await?;
        self.ack(scope, &saved.item, &saved.revision, false)?;
        Ok("confirmed")
    }
}

#[test]
fn replay_tolerates_up_to_two_minutes_of_clock_skew() {
    let pending = 1_000_000;
    assert!(!played_after_pending(pending - 1, pending));
    assert!(!played_after_pending(pending + 1, pending));
    assert!(!played_after_pending(pending + 120_000, pending));
    assert!(played_after_pending(pending + 120_001, pending));
}
