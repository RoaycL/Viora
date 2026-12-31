//! Which saved servers are out of reach right now (the stable app's
//! `ServerReachability`). A server that times out, can't be connected to or
//! answers with a gateway error is skipped by Home, search and aggregation
//! instead of making every page wait for its timeout again. The app re-checks
//! it in the background, quickly at first and then less often (30 s up to
//! 30 min), and immediately when the network changes or the app comes back.
//!
//! Each entry remembers the connection it was measured for (`target`: kind,
//! lines, proxy, account). An edited server is no longer considered offline.
//! Nothing is persisted: every launch starts with all servers reachable.

use std::collections::HashMap;
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

/// Re-check intervals after the 1st, 2nd, ... failed check.
const RETRY: [Duration; 7] = [
    Duration::from_secs(30),
    Duration::from_secs(60),
    Duration::from_secs(120),
    Duration::from_secs(300),
    Duration::from_secs(600),
    Duration::from_secs(1200),
    Duration::from_secs(1800),
];

/// A due check that never reports back is handed out again after this long.
const CHECK_LEASE: Duration = Duration::from_secs(60);

struct Entry {
    target: String,
    failures: usize,
    retry_at: Instant,
    checking: bool,
}

/// Shared by every page of one app session.
#[derive(uniffi::Object, Default)]
pub struct ServerReachability {
    entries: Mutex<HashMap<String, Entry>>,
}

impl ServerReachability {
    fn lock(&self) -> std::sync::MutexGuard<'_, HashMap<String, Entry>> {
        self.entries.lock().unwrap_or_else(|e| e.into_inner())
    }

    fn offline_at(&self, server_id: &str, target: &str) -> bool {
        let mut map = self.lock();
        match map.get(server_id) {
            Some(e) if e.target == target => true,
            Some(_) => {
                map.remove(server_id);
                false
            }
            None => false,
        }
    }

    fn failure_at(&self, server_id: &str, target: &str, now: Instant) -> bool {
        self.mark(server_id, target, now, now + RETRY[0], 1)
    }

    fn suspect_at(&self, server_id: &str, target: &str, now: Instant) -> bool {
        self.mark(server_id, target, now, now, 0)
    }

    fn mark(
        &self,
        server_id: &str,
        target: &str,
        now: Instant,
        first: Instant,
        failures: usize,
    ) -> bool {
        let mut map = self.lock();
        match map.get_mut(server_id) {
            Some(e) if e.target == target => {
                // Page reads that fail while a server is already offline don't
                // push the next check out; only failed checks do.
                if e.checking && failures > 0 {
                    e.failures += 1;
                    e.checking = false;
                    e.retry_at = now + RETRY[(e.failures - 1).min(RETRY.len() - 1)];
                }
                false
            }
            _ => {
                map.insert(
                    server_id.to_owned(),
                    Entry {
                        target: target.to_owned(),
                        failures,
                        retry_at: first,
                        checking: false,
                    },
                );
                true
            }
        }
    }

    fn due_at(&self, now: Instant) -> Vec<String> {
        let mut map = self.lock();
        let mut due: Vec<(Instant, String)> = Vec::new();
        for (id, e) in map.iter_mut() {
            if e.retry_at <= now {
                e.checking = true;
                e.retry_at = now + CHECK_LEASE;
                due.push((e.retry_at, id.clone()));
            }
        }
        due.sort();
        due.into_iter().map(|(_, id)| id).collect()
    }

    fn recheck_all_at(&self, now: Instant) {
        for e in self.lock().values_mut() {
            e.failures = 0;
            e.checking = false;
            e.retry_at = now;
        }
    }
}

#[uniffi::export]
impl ServerReachability {
    #[uniffi::constructor]
    pub fn new() -> Arc<Self> {
        Arc::new(Self::default())
    }

    /// True while this server, at this connection, is known to be unreachable:
    /// skip it. A different `target` (edited server) forgets the old state.
    pub fn offline(&self, server_id: String, target: String) -> bool {
        self.offline_at(&server_id, &target)
    }

    /// A check of an offline server (or an explicit speed test) failed: the
    /// next check waits longer. True when the server has just become offline.
    pub fn report_failure(&self, server_id: String, target: String) -> bool {
        self.failure_at(&server_id, &target, Instant::now())
    }

    /// A page request timed out or couldn't connect: skip the server from now
    /// on and check it right away (`due` returns it at once). A failed check
    /// then waits 30 s, 1 min, ... True when the server has just become offline.
    pub fn report_suspect(&self, server_id: String, target: String) -> bool {
        self.suspect_at(&server_id, &target, Instant::now())
    }

    /// The server answered. True when it was offline until now.
    pub fn report_success(&self, server_id: String) -> bool {
        self.lock().remove(&server_id).is_some()
    }

    /// Offline servers whose next check is due, oldest first. Each is handed
    /// out once; report the check's result with `report_success` or
    /// `report_failure`.
    pub fn due(&self) -> Vec<String> {
        self.due_at(Instant::now())
    }

    /// The network changed or the app came back: check every offline server
    /// now and restart their intervals from the shortest.
    pub fn recheck_all(&self) {
        self.recheck_all_at(Instant::now());
    }

    /// Every offline server id.
    pub fn offline_ids(&self) -> Vec<String> {
        let mut ids: Vec<String> = self.lock().keys().cloned().collect();
        ids.sort();
        ids
    }

    /// The server was removed or signed out.
    pub fn forget(&self, server_id: String) {
        self.lock().remove(&server_id);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn s(x: &str) -> String {
        x.to_owned()
    }

    #[test]
    fn failure_marks_offline_until_success() {
        let r = ServerReachability::default();
        assert!(!r.offline(s("a"), s("t")));
        assert!(r.report_failure(s("a"), s("t")));
        assert!(!r.report_failure(s("a"), s("t")), "already offline");
        assert!(r.offline(s("a"), s("t")));
        assert!(!r.offline(s("b"), s("t")));
        assert!(r.report_success(s("a")));
        assert!(!r.offline(s("a"), s("t")));
        assert!(!r.report_success(s("a")));
    }

    #[test]
    fn edited_server_is_forgotten() {
        let r = ServerReachability::default();
        r.report_failure(s("a"), s("old"));
        assert!(!r.offline(s("a"), s("new")));
        assert!(r.offline_ids().is_empty());
    }

    #[test]
    fn checks_back_off_and_page_failures_do_not_delay() {
        let r = ServerReachability::default();
        let t0 = Instant::now();
        r.failure_at("a", "t", t0);
        assert!(r.due_at(t0 + Duration::from_secs(29)).is_empty());
        // A page read failing meanwhile doesn't move the check.
        r.failure_at("a", "t", t0 + Duration::from_secs(10));
        let t1 = t0 + Duration::from_secs(30);
        assert_eq!(r.due_at(t1), vec![s("a")]);
        assert!(r.due_at(t1).is_empty(), "handed out once");
        // The check failed: next one a minute later, then two.
        r.failure_at("a", "t", t1);
        assert!(r.due_at(t1 + Duration::from_secs(59)).is_empty());
        let t2 = t1 + Duration::from_secs(60);
        assert_eq!(r.due_at(t2), vec![s("a")]);
        r.failure_at("a", "t", t2);
        assert!(r.due_at(t2 + Duration::from_secs(119)).is_empty());
        assert_eq!(r.due_at(t2 + Duration::from_secs(120)), vec![s("a")]);
    }

    #[test]
    fn interval_caps_at_thirty_minutes() {
        let r = ServerReachability::default();
        let mut t = Instant::now();
        r.failure_at("a", "t", t);
        for _ in 0..12 {
            t += Duration::from_secs(1800);
            assert_eq!(r.due_at(t), vec![s("a")]);
            r.failure_at("a", "t", t);
        }
        assert!(r.due_at(t + Duration::from_secs(1799)).is_empty());
        assert_eq!(r.due_at(t + Duration::from_secs(1800)), vec![s("a")]);
    }

    #[test]
    fn lost_check_is_handed_out_again() {
        let r = ServerReachability::default();
        let t0 = Instant::now();
        r.failure_at("a", "t", t0);
        let t1 = t0 + Duration::from_secs(30);
        assert_eq!(r.due_at(t1), vec![s("a")]);
        assert_eq!(r.due_at(t1 + CHECK_LEASE), vec![s("a")]);
    }

    #[test]
    fn recheck_all_is_due_now_and_restarts_intervals() {
        let r = ServerReachability::default();
        let t0 = Instant::now();
        r.failure_at("a", "t", t0);
        r.failure_at("b", "t", t0);
        r.recheck_all_at(t0);
        let mut due = r.due_at(t0);
        due.sort();
        assert_eq!(due, vec![s("a"), s("b")]);
        r.failure_at("a", "t", t0);
        assert!(r.due_at(t0 + Duration::from_secs(29)).is_empty());
        assert_eq!(r.due_at(t0 + Duration::from_secs(30)), vec![s("a")]);
    }

    #[test]
    fn suspect_is_checked_at_once_then_backs_off() {
        let r = ServerReachability::default();
        let t0 = Instant::now();
        assert!(r.suspect_at("a", "t", t0));
        assert!(r.offline(s("a"), s("t")));
        assert!(!r.suspect_at("a", "t", t0), "already offline");
        assert_eq!(r.due_at(t0), vec![s("a")]);
        // Another page read failing while the check runs changes nothing.
        r.suspect_at("a", "t", t0);
        r.failure_at("a", "t", t0);
        assert!(r.due_at(t0 + Duration::from_secs(29)).is_empty());
        assert_eq!(r.due_at(t0 + Duration::from_secs(30)), vec![s("a")]);
        assert!(r.report_success(s("a")));
        assert!(!r.offline(s("a"), s("t")));
    }
}
