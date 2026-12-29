//! Read-only measurements for the host's resources event. SQLite's process
//! counters include other connections. The per-connection values overlap them.
use super::Store;
use rusqlite::ffi;

#[derive(Debug, uniffi::Record)]
pub struct SqliteMemory {
    pub used_bytes: i64,
    pub peak_bytes: i64,
    pub busy: bool,
    pub cache_bytes: Option<i64>,
    pub schema_bytes: Option<i64>,
    pub statement_bytes: Option<i64>,
    pub cache_hits: Option<i64>,
    pub cache_misses: Option<i64>,
}

#[uniffi::export]
impl Store {
    /// Never wait for a database write just to report diagnostics. A missing
    /// connection measurement is different from a cache with zero pages.
    pub fn sqlite_memory(&self) -> SqliteMemory {
        let db = self.db.try_lock().ok();
        let status = |op| {
            let connection = db.as_ref()?;
            let (mut current, mut high) = (0, 0);
            // SAFETY: the store mutex pins this open connection for the entire
            // call. Both outputs are valid i64s. Never reset shared counters.
            let result = unsafe {
                ffi::sqlite3_db_status64(connection.handle(), op, &mut current, &mut high, 0)
            };
            (result == ffi::SQLITE_OK).then_some(current)
        };
        // SAFETY: thread-safe SQLite global queries, no pointers or resets.
        let (used_bytes, peak_bytes) =
            unsafe { (ffi::sqlite3_memory_used(), ffi::sqlite3_memory_highwater(0)) };
        SqliteMemory {
            used_bytes,
            peak_bytes,
            busy: db.is_none(),
            cache_bytes: status(ffi::SQLITE_DBSTATUS_CACHE_USED),
            schema_bytes: status(ffi::SQLITE_DBSTATUS_SCHEMA_USED),
            statement_bytes: status(ffi::SQLITE_DBSTATUS_STMT_USED),
            cache_hits: status(ffi::SQLITE_DBSTATUS_CACHE_HIT),
            cache_misses: status(ffi::SQLITE_DBSTATUS_CACHE_MISS),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn diagnostics_are_available_inside_a_write_without_waiting_or_resetting_peaks() {
        let store = Store::in_memory().unwrap();
        let before = store.sqlite_memory();
        assert!(before.cache_bytes.is_some_and(|bytes| bytes > 0));
        let mut conn = store.conn();
        let tx = conn.transaction().unwrap();
        tx.execute_batch("CREATE TABLE probe AS SELECT zeroblob(1048576) AS data")
            .unwrap();
        let busy = store.sqlite_memory();
        assert!(busy.busy && busy.cache_bytes.is_none());
        assert!(busy.used_bytes > 0 && busy.peak_bytes >= busy.used_bytes);
        tx.rollback().unwrap();
        // Rolling back DDL invalidates SQLite's schema until the next read.
        assert!(!conn.table_exists(None, "probe").unwrap());
        drop(conn);
        let after = store.sqlite_memory();
        assert!(!after.busy && after.peak_bytes >= busy.peak_bytes);
        assert!(after.schema_bytes.unwrap() > 0 && after.statement_bytes.is_some());
        assert!(after.cache_hits.unwrap() >= before.cache_hits.unwrap());
        assert!(after.cache_misses.is_some());
    }
}
