//! Background index sync goes easy on the server, like the stable app's
//! `IndexSyncController`: a short pause between pages, smaller pages after
//! the server chokes, and no paging at all while something is playing
//! (`IndexSyncGate`: playback gets the bandwidth, the NAS its disks).
//! Only code running inside `sync_index` is slowed; the same paging used
//! by library pages and favorites runs at full speed.
use std::sync::atomic::{AtomicU32, AtomicU64, Ordering};
use std::time::Duration;

tokio::task_local! {
    static SYNCING: ();
}

static HOLDS: AtomicU32 = AtomicU32::new(0);
static HELD_SINCE_MS: AtomicU64 = AtomicU64::new(0);

/// Pause between two index pages.
pub(crate) const PAGE_PAUSE: Duration = Duration::from_millis(400);
/// A held gate stops pausing after this long: a player that crashed without
/// releasing must not stop indexing for the rest of the run.
const MAX_HOLD_MS: u64 = 4 * 3600 * 1000;

/// A player opened: index sync stops before its next page.
#[uniffi::export]
pub fn hold_index_sync() {
    if HOLDS.fetch_add(1, Ordering::SeqCst) == 0 {
        HELD_SINCE_MS.store(crate::net::now_ms().max(0) as u64, Ordering::SeqCst);
    }
}

/// The player closed: index sync carries on from the page it stopped at.
/// Two players overlap briefly when the next episode starts: holds count.
#[uniffi::export]
pub fn release_index_sync() {
    let mut n = HOLDS.load(Ordering::SeqCst);
    while n > 0 {
        match HOLDS.compare_exchange(n, n - 1, Ordering::SeqCst, Ordering::SeqCst) {
            Ok(_) => return,
            Err(now) => n = now,
        }
    }
}

fn held() -> bool {
    if HOLDS.load(Ordering::SeqCst) == 0 {
        return false;
    }
    let since = HELD_SINCE_MS.load(Ordering::SeqCst);
    (crate::net::now_ms().max(0) as u64).saturating_sub(since) < MAX_HOLD_MS
}

/// Runs `work` as index sync: the paging inside it is paced.
pub(crate) async fn syncing<F: std::future::Future>(work: F) -> F::Output {
    SYNCING.scope((), work).await
}

pub(crate) fn is_syncing() -> bool {
    SYNCING.try_with(|_| ()).is_ok()
}

/// Before an index page after the first: pause, and wait while playing.
pub(crate) async fn between_pages() {
    if !is_syncing() {
        return;
    }
    tokio::time::sleep(PAGE_PAUSE).await;
    if held() {
        crate::log::emit(
            crate::log::Level::Info,
            "operation=sync_index stage=paused reason=playback",
        );
        while held() {
            tokio::time::sleep(Duration::from_secs(1)).await;
        }
        crate::log::emit(
            crate::log::Level::Info,
            "operation=sync_index stage=resumed",
        );
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[tokio::test]
    async fn only_sync_is_paced_and_a_hold_waits_for_its_release() {
        // Outside sync: no pause even while held.
        hold_index_sync();
        let t = std::time::Instant::now();
        between_pages().await;
        assert!(t.elapsed() < Duration::from_millis(100));

        let waiting = tokio::spawn(syncing(async {
            let t = std::time::Instant::now();
            between_pages().await;
            t.elapsed()
        }));
        tokio::time::sleep(Duration::from_millis(1200)).await;
        assert!(!waiting.is_finished());
        release_index_sync();
        // Extra releases never underflow into "held".
        release_index_sync();
        let waited = waiting.await.unwrap();
        assert!(waited >= Duration::from_millis(1200));
        assert!(!held());
    }
}
