//! Local storage: one SQLite file per install. Servers, settings, local
//! play times and unsent stop reports. Passwords and tokens never land here;
//! they stay in the platform credential store (Windows Credential Manager,
//! Android Keystore) and are handed to `ServerAccount::restore`.
mod memory;
pub use memory::SqliteMemory;

use std::collections::HashMap;
use std::collections::HashSet;
use std::sync::{Arc, Mutex};

use rusqlite::{params, Connection, OptionalExtension, TransactionBehavior};
use serde_json::Value;
use sha2::{Digest, Sha256};

use crate::models::ServerKind;
use crate::Error;

/// Local play times kept per install, like the stable app.
const HISTORY_LIMIT: i64 = 500;

// First-run migration spans SQLite and the platform vault. Keep only the IDs
// inserted by this attempt, never the passwords, tokens or vault contents.
const IMPORT_OWNERS: &str = "local.stable_import_owners";

const SCHEMA: &[&str] = &[
    // 1
    "CREATE TABLE servers (
        id TEXT PRIMARY KEY,
        position INTEGER NOT NULL,
        kind TEXT NOT NULL,
        name TEXT NOT NULL,
        lines TEXT NOT NULL,
        active_line_id TEXT,
        username TEXT NOT NULL,
        user_id TEXT,
        user_agent TEXT,
        adult INTEGER NOT NULL,
        aggregate INTEGER NOT NULL,
        index_enabled INTEGER NOT NULL,
        note TEXT,
        last_access_ms INTEGER,
        movie_count INTEGER,
        series_count INTEGER
    );
    CREATE TABLE settings (key TEXT PRIMARY KEY, value TEXT NOT NULL);
    CREATE TABLE play_history (
        account TEXT NOT NULL,
        item_id TEXT NOT NULL,
        played_at_ms INTEGER NOT NULL,
        PRIMARY KEY (account, item_id)
    );
    CREATE INDEX play_history_time ON play_history (played_at_ms);
    CREATE TABLE pending_reports (
        account TEXT NOT NULL,
        item_id TEXT NOT NULL,
        server_id TEXT NOT NULL,
        source_id TEXT NOT NULL,
        position_ms INTEGER NOT NULL,
        at_ms INTEGER NOT NULL,
        play_session_id TEXT,
        PRIMARY KEY (account, item_id)
    );",
    // 2
    crate::index::SCHEMA,
    // 3
    "ALTER TABLE index_accounts ADD COLUMN full_ms INTEGER",
    // 4: intro/credits lookups (hashed keys, times only)
    "CREATE TABLE segment_cache (key TEXT PRIMARY KEY, fetched_ms INTEGER NOT NULL, candidates TEXT NOT NULL)",
    // 5: TMDB replies (public metadata, no key in the cache key)
    "CREATE TABLE tmdb_cache (key TEXT PRIMARY KEY, fetched_ms INTEGER NOT NULL, body TEXT NOT NULL)",
    // 6: external ratings (hashed keys, parsed scores only, never a key)
    "CREATE TABLE ratings_cache (key TEXT PRIMARY KEY, fetched_ms INTEGER NOT NULL, data TEXT NOT NULL)",
    // 7: offline downloads (no stream address: it may carry a token)
    "CREATE TABLE downloads (
        id TEXT PRIMARY KEY,
        server_id TEXT NOT NULL,
        account TEXT NOT NULL,
        item TEXT NOT NULL,
        source TEXT NOT NULL,
        path TEXT NOT NULL,
        state TEXT NOT NULL,
        received INTEGER NOT NULL,
        total INTEGER,
        error TEXT,
        position_ms INTEGER NOT NULL,
        played INTEGER NOT NULL,
        progress_ms INTEGER,
        added_ms INTEGER NOT NULL
    )",
    // 8: identify the most recent index request even across concurrent connections.
    "ALTER TABLE index_accounts ADD COLUMN sync_id INTEGER",
    // 9: local resume survives an ACK. Existing Flutter stops are still pending.
    "ALTER TABLE pending_reports ADD COLUMN revision TEXT NOT NULL DEFAULT '';
     UPDATE pending_reports SET revision='legacy-' || hex(randomblob(16));
     ALTER TABLE pending_reports ADD COLUMN duration_ms INTEGER;
     ALTER TABLE pending_reports ADD COLUMN ended INTEGER NOT NULL DEFAULT 0;
     ALTER TABLE play_history ADD COLUMN resume_ms INTEGER",
    // 10: skip absent external IDs and scan only search keys, newest first.
    crate::index::SEARCH_INDEXES,
    // 11: distinguish completed plays from rewinds to zero, and index original titles.
    "ALTER TABLE play_history ADD COLUMN played INTEGER NOT NULL DEFAULT 0;
     ALTER TABLE index_items ADD COLUMN original_norm TEXT;
     CREATE INDEX index_items_original ON index_items(original_norm) WHERE original_norm IS NOT NULL;",
    // 12: paths are derived locally. No resumable URL or request headers here.
    "ALTER TABLE downloads ADD COLUMN attachments TEXT NOT NULL DEFAULT '[]'",
];

#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct ServerLine {
    pub id: String,
    pub name: String,
    pub url: String,
    pub proxied: bool,
    pub latency_ms: Option<i32>,
}

#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct ServerRecord {
    pub id: String,
    pub kind: ServerKind,
    pub name: String,
    pub lines: Vec<ServerLine>,
    /// None = pick the fastest line.
    pub active_line_id: Option<String>,
    pub username: String,
    pub user_id: Option<String>,
    pub user_agent: Option<String>,
    pub adult: bool,
    pub aggregate: bool,
    pub index_enabled: bool,
    pub note: Option<String>,
    pub last_access_ms: Option<i64>,
    pub movie_count: Option<i32>,
    pub series_count: Option<i32>,
}

impl ServerRecord {
    fn same_login(&self, other: &Self) -> bool {
        self.kind == other.kind
            && self.username == other.username
            && self.user_id == other.user_id
            && self.active_line_id == other.active_line_id
            && self.lines.len() == other.lines.len()
            && self
                .lines
                .iter()
                .zip(&other.lines)
                .all(|(a, b)| a.id == b.id && a.url == b.url && a.proxied == b.proxied)
    }
}

#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct PendingReport {
    pub server_id: String,
    /// `account_scope` of the account that played; another account never resends it.
    pub account: String,
    pub item_id: String,
    pub source_id: String,
    pub position_ms: i64,
    pub at_ms: i64,
    pub play_session_id: Option<String>,
}

/// A secret the old app kept. `value` comes from the old config file (old
/// versions, or a broken keystore) or from the entries of the old app's
/// credential store the host read; None when neither had it.
#[derive(Clone, PartialEq, uniffi::Record)]
pub struct LegacySecret {
    pub server_id: Option<String>,
    /// password | token | webdav_password | webdav_passphrase | opensubtitles_password |
    /// tmdb_api_key | assrt_token | danmaku_servers (a JSON array; these three have no vault key) |
    /// segments.<provider> | ratings.<provider> (the name is the key in our vault too)
    pub field: String,
    pub vault_key: String,
    pub value: Option<String>,
}

impl std::fmt::Debug for LegacySecret {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("LegacySecret")
            .field("server_id", &self.server_id)
            .field("field", &self.field)
            .field("vault_key", &self.vault_key)
            .field("value", &self.value.as_ref().map(|_| "<redacted>"))
            .finish()
    }
}

#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct ImportSummary {
    pub servers_added: u32,
    /// Already in the store (same id): left as they are.
    pub servers_skipped: u32,
    pub settings: u32,
    pub play_times: u32,
    pub pending_reports: u32,
    pub secrets: Vec<LegacySecret>,
}

/// Same account identity as the stable app (lib/data/cache/account_scope.dart):
/// sha256 of the JSON array [server id, type, username, user id].
#[uniffi::export]
pub fn account_scope(
    server_id: String,
    kind: ServerKind,
    username: String,
    user_id: Option<String>,
) -> String {
    let value = serde_json::json!([server_id, kind.key(), username, user_id]);
    Sha256::digest(value.to_string().as_bytes())
        .iter()
        .map(|b| format!("{b:02x}"))
        .collect()
}

pub(crate) fn storage(e: rusqlite::Error) -> Error {
    Error::Storage(e.to_string())
}

fn lines_json(lines: &[ServerLine]) -> String {
    Value::Array(
        lines
            .iter()
            .map(|l| serde_json::json!({"id": l.id, "name": l.name, "url": l.url, "proxied": l.proxied, "latencyMs": l.latency_ms}))
            .collect(),
    )
    .to_string()
}

pub(crate) fn parse_lines(v: &Value) -> Vec<ServerLine> {
    v.as_array()
        .map(|a| {
            a.iter()
                .filter_map(|l| {
                    Some(ServerLine {
                        id: l["id"].as_str()?.to_owned(),
                        name: l["name"].as_str().unwrap_or("线路").to_owned(),
                        url: l["url"].as_str()?.to_owned(),
                        proxied: l["proxied"].as_bool().unwrap_or(false),
                        latency_ms: l["latencyMs"].as_i64().and_then(|n| i32::try_from(n).ok()),
                    })
                })
                .collect()
        })
        .unwrap_or_default()
}

#[derive(uniffi::Object)]
pub struct Store {
    db: Mutex<Connection>,
    pub(crate) downloads: Mutex<std::sync::Weak<crate::downloads::Downloads>>,
}

impl Store {
    /// SQLite normally recycles the WAL after its automatic checkpoint. A bulk
    /// index refresh can leave hundreds of MiB allocated to a mostly idle file.
    /// Never wait on another reader, or turn a committed sync into an error.
    pub(crate) fn trim_index_wal(&self, sync_id: Option<i64>) {
        Self::trim_wal(&self.conn(), sync_id);
    }

    pub(crate) fn trim_wal(db: &Connection, sync_id: Option<i64>) {
        let Some(path) = db.path().filter(|p| !p.is_empty()) else {
            return;
        };
        let wal = format!("{path}-wal");
        let bytes = std::fs::metadata(&wal).map_or(0, |m| m.len());
        if bytes < 8 * 1024 * 1024 {
            return;
        }
        let start = std::time::Instant::now();
        let checkpoint = || -> rusqlite::Result<(i32, i32, i32)> {
            let timeout: u32 = db.query_row("PRAGMA busy_timeout", [], |r| r.get(0))?;
            db.busy_timeout(std::time::Duration::ZERO)?;
            let result = db.query_row("PRAGMA main.wal_checkpoint(TRUNCATE)", [], |r| {
                Ok((r.get(0)?, r.get(1)?, r.get(2)?))
            });
            db.busy_timeout(std::time::Duration::from_millis(timeout.into()))?;
            result
        };
        let (outcome, frames, copied) = match checkpoint() {
            Ok((0, frames, copied)) => ("truncated", frames, copied),
            Ok((_, frames, copied)) => ("busy", frames, copied),
            Err(_) => ("failed", -1, -1),
        };
        let after = std::fs::metadata(wal).map_or(0, |m| m.len());
        let operation = match sync_id {
            Some(id) => format!("sync_index syncId={id:x}"),
            None => "remove_index".to_owned(),
        };
        crate::log::emit(
            if outcome == "truncated" { crate::log::Level::Info } else { crate::log::Level::Warn },
            &format!("operation={operation} stage=checkpoint outcome={outcome} walBytes={bytes} remainingBytes={after} frames={frames} copied={copied} elapsedMs={}", start.elapsed().as_millis()),
        );
    }

    fn schema_version(db: &Connection) -> Result<usize, Error> {
        let version: i64 = db
            .query_row("PRAGMA user_version", [], |r| r.get(0))
            .map_err(storage)?;
        if version < 0 {
            return Err(Error::Storage(format!(
                "store.open: invalid schema {version}"
            )));
        }
        let known = SCHEMA.len() as i64;
        if version > known {
            // Written by a newer Viora: don't touch it.
            return Err(Error::Storage(format!(
                "store.open: database schema {version} is newer than supported version {known}"
            )));
        }
        Ok(version as usize)
    }

    fn open_connection(mut db: Connection) -> Result<Arc<Self>, Error> {
        db.execute_batch(
            "PRAGMA busy_timeout=3000; PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON;",
        )
        .map_err(storage)?;
        if Self::schema_version(&db)? < SCHEMA.len() {
            // Another opener may finish the upgrade while we wait for the
            // writer. Re-read the version under the lock before running DDL.
            let tx = db
                .transaction_with_behavior(TransactionBehavior::Immediate)
                .map_err(storage)?;
            let version = Self::schema_version(&tx)?;
            for step in &SCHEMA[version..] {
                tx.execute_batch(step).map_err(storage)?;
            }
            if version < 11 {
                let mut titles = tx.prepare("SELECT rowid, json_extract(json,'$.original_title') FROM index_items
                    WHERE json_valid(json) AND json_extract(json,'$.original_title') IS NOT NULL ORDER BY rowid").map_err(storage)?;
                let mut write = tx
                    .prepare("UPDATE index_items SET original_norm=?1 WHERE rowid=?2")
                    .map_err(storage)?;
                let mut rows = titles.query([]).map_err(storage)?;
                while let Some(row) = rows.next().map_err(storage)? {
                    let norm =
                        crate::title::normalize_title(&row.get::<_, String>(1).map_err(storage)?);
                    if !norm.is_empty() {
                        write
                            .execute(params![norm, row.get::<_, i64>(0).map_err(storage)?])
                            .map_err(storage)?;
                    }
                }
            }
            tx.pragma_update(None, "user_version", SCHEMA.len() as i64)
                .map_err(storage)?;
            tx.commit().map_err(storage)?;
        }
        Ok(Arc::new(Self {
            db: Mutex::new(db),
            downloads: Mutex::default(),
        }))
    }

    pub(crate) fn conn(&self) -> std::sync::MutexGuard<'_, Connection> {
        self.db.lock().unwrap_or_else(|e| e.into_inner())
    }

    fn row_server(r: &rusqlite::Row<'_>) -> rusqlite::Result<ServerRecord> {
        let lines: String = r.get("lines")?;
        Ok(ServerRecord {
            id: r.get("id")?,
            kind: ServerKind::from_key(&r.get::<_, String>("kind")?),
            name: r.get("name")?,
            lines: parse_lines(&serde_json::from_str(&lines).unwrap_or(Value::Null)),
            active_line_id: r.get("active_line_id")?,
            username: r.get("username")?,
            user_id: r.get("user_id")?,
            user_agent: r.get("user_agent")?,
            adult: r.get("adult")?,
            aggregate: r.get("aggregate")?,
            index_enabled: r.get("index_enabled")?,
            note: r.get("note")?,
            last_access_ms: r.get("last_access_ms")?,
            movie_count: r.get("movie_count")?,
            series_count: r.get("series_count")?,
        })
    }

    pub(crate) fn read_setting(db: &Connection, key: String) -> Result<Option<String>, Error> {
        db.query_row("SELECT value FROM settings WHERE key = ?1", [key], |r| {
            r.get(0)
        })
        .optional()
        .map_err(storage)
    }

    pub(crate) fn write_setting(
        db: &Connection,
        key: String,
        value: Option<String>,
    ) -> Result<(), Error> {
        match value {
            Some(v) => db.execute(
                "INSERT INTO settings (key, value) VALUES (?1, ?2) ON CONFLICT(key) DO UPDATE SET value = excluded.value",
                params![key, v],
            ),
            None => db.execute("DELETE FROM settings WHERE key = ?1", [key]),
        }
        .map(drop)
        .map_err(storage)
    }

    pub(crate) fn read_servers(db: &Connection) -> Result<Vec<ServerRecord>, Error> {
        let mut stmt = db
            .prepare("SELECT * FROM servers ORDER BY position, id")
            .map_err(storage)?;
        let rows = stmt.query_map([], Self::row_server).map_err(storage)?;
        rows.collect::<Result<_, _>>().map_err(storage)
    }

    fn read_server(db: &Connection, id: &str) -> Result<Option<ServerRecord>, Error> {
        db.query_row(
            "SELECT * FROM servers WHERE id = ?1",
            [id],
            Self::row_server,
        )
        .optional()
        .map_err(storage)
    }

    pub(crate) fn delete_server(tx: &rusqlite::Transaction<'_>, id: &str) -> Result<(), Error> {
        tx.execute("DELETE FROM servers WHERE id = ?1", [id])
            .map_err(storage)?;
        tx.execute("DELETE FROM pending_reports WHERE server_id = ?1", [id])
            .map_err(storage)?;
        // A later re-add of this ID must not inherit the interrupted import.
        tx.execute(
            "UPDATE settings SET value = (SELECT json_group_array(value)
               FROM json_each(settings.value) WHERE value <> ?1) WHERE key = ?2",
            params![id, IMPORT_OWNERS],
        )
        .map_err(storage)?;
        Self::remove_index(tx, id).map_err(storage)
    }

    pub(crate) fn insert_server(
        db: &Connection,
        s: &ServerRecord,
        replace: bool,
    ) -> rusqlite::Result<usize> {
        let verb = if replace {
            "INSERT INTO"
        } else {
            "INSERT OR IGNORE INTO"
        };
        let sql = format!(
            "{verb} servers (id, position, kind, name, lines, active_line_id, username, user_id, user_agent,
                adult, aggregate, index_enabled, note, last_access_ms, movie_count, series_count)
             VALUES (?1, COALESCE((SELECT position FROM servers WHERE id = ?1), (SELECT COALESCE(MAX(position) + 1, 0) FROM servers)),
                ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13, ?14, ?15)
             {}",
            if replace {
                "ON CONFLICT(id) DO UPDATE SET kind=excluded.kind, name=excluded.name, lines=excluded.lines,
                 active_line_id=excluded.active_line_id, username=excluded.username, user_id=excluded.user_id,
                 user_agent=excluded.user_agent, adult=excluded.adult, aggregate=excluded.aggregate,
                 index_enabled=excluded.index_enabled, note=excluded.note, last_access_ms=excluded.last_access_ms,
                 movie_count=excluded.movie_count, series_count=excluded.series_count"
            } else {
                ""
            }
        );
        db.execute(
            &sql,
            params![
                s.id,
                s.kind.key(),
                s.name,
                lines_json(&s.lines),
                s.active_line_id,
                s.username,
                s.user_id,
                s.user_agent,
                s.adult,
                s.aggregate,
                s.index_enabled,
                s.note,
                s.last_access_ms,
                s.movie_count,
                s.series_count
            ],
        )
    }

    fn insert_play_time(
        db: &Connection,
        account: &str,
        item_id: &str,
        at_ms: i64,
    ) -> rusqlite::Result<()> {
        db.execute(
            "INSERT INTO play_history (account, item_id, played_at_ms) VALUES (?1, ?2, ?3)
             ON CONFLICT(account, item_id) DO UPDATE SET played_at_ms = MAX(played_at_ms, excluded.played_at_ms)",
            params![account, item_id, at_ms],
        )?;
        Ok(())
    }

    pub(crate) fn trim_history(db: &Connection) -> rusqlite::Result<()> {
        db.execute(
            "DELETE FROM play_history WHERE rowid NOT IN
             (SELECT rowid FROM play_history ORDER BY played_at_ms DESC LIMIT ?1)",
            params![HISTORY_LIMIT],
        )?;
        Ok(())
    }

    fn insert_report(db: &Connection, r: &PendingReport, replace: bool) -> rusqlite::Result<usize> {
        let conflict = if replace {
            "DO UPDATE SET server_id=excluded.server_id, source_id=excluded.source_id,
             position_ms=excluded.position_ms, at_ms=excluded.at_ms, play_session_id=excluded.play_session_id,
             revision=excluded.revision
             WHERE pending_reports.revision LIKE 'legacy-%' AND excluded.at_ms >= pending_reports.at_ms"
        } else {
            "DO NOTHING"
        };
        db.execute(
            &format!(
                "INSERT INTO pending_reports (account, item_id, server_id, source_id, position_ms, at_ms, play_session_id, revision)
                 VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, 'legacy-' || hex(randomblob(16))) ON CONFLICT(account, item_id) {conflict}"
            ),
            params![r.account, r.item_id, r.server_id, r.source_id, r.position_ms, r.at_ms, r.play_session_id],
        )
    }
}

#[uniffi::export]
impl Store {
    /// Opens (or creates) the database at `path` and brings its schema up to date.
    #[uniffi::constructor]
    pub fn open(path: String) -> Result<Arc<Self>, Error> {
        Self::open_connection(Connection::open(path).map_err(storage)?)
    }

    /// For tests and previews: nothing is written to disk.
    #[uniffi::constructor]
    pub fn in_memory() -> Result<Arc<Self>, Error> {
        Self::open_connection(Connection::open_in_memory().map_err(storage)?)
    }

    pub fn servers(&self) -> Result<Vec<ServerRecord>, Error> {
        Self::read_servers(&self.conn())
    }

    pub fn server(&self, id: String) -> Result<Option<ServerRecord>, Error> {
        Self::read_server(&self.conn(), &id)
    }

    /// Adds a server at the end of the list, or updates it in place.
    pub fn save_server(&self, server: ServerRecord) -> Result<(), Error> {
        Self::insert_server(&self.conn(), &server, true)
            .map(drop)
            .map_err(storage)
    }

    /// Also drops its unsent reports; the host deletes its secrets.
    pub fn remove_server(&self, id: String) -> Result<(), Error> {
        let mut db = self.conn();
        let tx = db.transaction().map_err(storage)?;
        Self::delete_server(&tx, &id)?;
        tx.commit().map_err(storage)?;
        drop(db);
        self.trim_index_wal(None);
        Ok(())
    }

    /// New order of the listed ids; servers left out keep their place after them.
    pub fn reorder_servers(&self, ids: Vec<String>) -> Result<(), Error> {
        let mut db = self.conn();
        let tx = db.transaction().map_err(storage)?;
        let rest: Vec<String> = {
            let mut stmt = tx
                .prepare("SELECT id FROM servers ORDER BY position, id")
                .map_err(storage)?;
            let all = stmt.query_map([], |r| r.get(0)).map_err(storage)?;
            let listed: HashSet<&String> = ids.iter().collect();
            all.collect::<Result<Vec<String>, _>>()
                .map_err(storage)?
                .into_iter()
                .filter(|id| !listed.contains(id))
                .collect()
        };
        for (i, id) in ids.iter().chain(&rest).enumerate() {
            tx.execute(
                "UPDATE servers SET position = ?1 WHERE id = ?2",
                params![i as i64, id],
            )
            .map_err(storage)?;
        }
        tx.commit().map_err(storage)
    }

    /// Setting values are JSON text; the host owns their shape.
    pub fn setting(&self, key: String) -> Result<Option<String>, Error> {
        Self::read_setting(&self.conn(), key)
    }

    /// `None` deletes the setting.
    pub fn set_setting(&self, key: String, value: Option<String>) -> Result<(), Error> {
        if value.is_some() && matches!(key.as_str(), "stable.imported" | "tv.stable_imported") {
            let mut db = self.conn();
            let tx = db.transaction().map_err(storage)?;
            Self::write_setting(&tx, key, value)?;
            Self::write_setting(&tx, IMPORT_OWNERS.into(), None)?;
            return tx.commit().map_err(storage);
        }
        Self::write_setting(&self.conn(), key, value)
    }

    /// Fixed per install, so servers don't count Viora as a new device each time.
    pub fn device_id(&self) -> Result<String, Error> {
        let db = self.conn();
        let existing: Option<String> = db
            .query_row(
                "SELECT value FROM settings WHERE key = 'device_id'",
                [],
                |r| r.get(0),
            )
            .optional()
            .map_err(storage)?;
        if let Some(id) = existing.filter(|s| !s.is_empty()) {
            return Ok(id);
        }
        // Another connection may have initialized it after the read.
        db.query_row(
            "INSERT INTO settings (key, value) VALUES ('device_id', ?1)
             ON CONFLICT(key) DO UPDATE SET value = COALESCE(NULLIF(value, ''), excluded.value)
             RETURNING value",
            [crate::net::random_hex(2)],
            |r| r.get(0),
        )
        .map_err(storage)
    }

    /// Local last-played time, for servers whose resume list has none.
    pub fn record_played(&self, account: String, item_id: String, at_ms: i64) -> Result<(), Error> {
        let mut db = self.conn();
        let tx = db.transaction().map_err(storage)?;
        Self::insert_play_time(&tx, &account, &item_id, at_ms).map_err(storage)?;
        Self::trim_history(&tx).map_err(storage)?;
        tx.commit().map_err(storage)
    }

    pub fn last_played(&self, account: String, item_id: String) -> Result<Option<i64>, Error> {
        self.conn()
            .query_row(
                "SELECT played_at_ms FROM play_history WHERE account = ?1 AND item_id = ?2",
                params![account, item_id],
                |r| r.get(0),
            )
            .optional()
            .map_err(storage)
    }

    /// Saved before the stop report is sent; removed once the server has it.
    pub fn save_pending_report(&self, report: PendingReport) -> Result<(), Error> {
        Self::insert_report(&self.conn(), &report, true)
            .map(drop)
            .map_err(storage)
    }

    pub fn remove_pending_report(&self, account: String, item_id: String) -> Result<(), Error> {
        self.conn()
            .execute(
                "DELETE FROM pending_reports WHERE account = ?1 AND item_id = ?2 AND revision LIKE 'legacy-%'",
                params![account, item_id],
            )
            .map(drop)
            .map_err(storage)
    }

    pub fn pending_reports(&self) -> Result<Vec<PendingReport>, Error> {
        let db = self.conn();
        let mut stmt = db
            .prepare(
                "SELECT server_id, account, item_id, source_id, position_ms, at_ms, play_session_id
                 FROM pending_reports ORDER BY at_ms",
            )
            .map_err(storage)?;
        let rows = stmt
            .query_map([], |r| {
                Ok(PendingReport {
                    server_id: r.get(0)?,
                    account: r.get(1)?,
                    item_id: r.get(2)?,
                    source_id: r.get(3)?,
                    position_ms: r.get(4)?,
                    at_ms: r.get(5)?,
                    play_session_id: r.get(6)?,
                })
            })
            .map_err(storage)?;
        rows.collect::<Result<_, _>>().map_err(storage)
    }

    /// Reads the stable app's shared_preferences file (Windows JSON or
    /// Android XML) and copies what is not here yet. The old file is never
    /// written; running it again adds nothing twice. `vault` is what the host
    /// could read of the old app's credential store (flutter_secure_storage).
    pub fn import_flutter_prefs(
        &self,
        contents: String,
        vault: HashMap<String, String>,
    ) -> Result<ImportSummary, Error> {
        let invalid = |section: &str| {
            Error::InvalidResponse(format!(
                "import_flutter_prefs: malformed {section}, no changes saved"
            ))
        };
        let prefs = crate::legacy::read_prefs(&contents).ok_or_else(|| invalid("preferences"))?;
        // A missing section is normal. A present but damaged section must not
        // be marked imported by the host, or the next startup cannot retry.
        let section = |key: &str, valid: fn(&Value) -> bool| -> Result<Option<Value>, Error> {
            prefs
                .get(key)
                .map(|encoded| {
                    serde_json::from_str(encoded)
                        .ok()
                        .filter(valid)
                        .ok_or_else(|| invalid(key))
                })
                .transpose()
        };
        let config = section("viora.config.v1", Value::is_object)?.unwrap_or(Value::Null);
        if config.get("servers").is_some_and(|v| !v.is_array()) {
            return Err(invalid("viora.config.v1.servers"));
        }
        let history = section("viora.playHistory.v1", Value::is_object)?;
        let pending = section("viora.pendingPlayReports.v1", Value::is_array)?;
        let mut summary = ImportSummary {
            servers_added: 0,
            servers_skipped: 0,
            settings: 0,
            play_times: 0,
            pending_reports: 0,
            secrets: Vec::new(),
        };
        let mut db = self.conn();
        let tx = db
            .transaction_with_behavior(TransactionBehavior::Immediate)
            .map_err(storage)?;
        let migrating = (Self::read_setting(&tx, "stable.migration.pending".into())?.as_deref()
            == Some("settings")
            && Self::read_setting(&tx, "stable.imported".into())?.is_none())
            || (Self::read_setting(&tx, "local.stable_import_pending".into())?.as_deref()
                == Some("1")
                && Self::read_setting(&tx, "tv.stable_imported".into())?.is_none());
        let mut retry: Option<HashSet<String>> = Self::read_setting(&tx, IMPORT_OWNERS.into())?
            .map(|text| {
                serde_json::from_str(&text).map_err(|_| {
                    Error::Storage("import_flutter_prefs: invalid migration state".into())
                })
            })
            .transpose()?;
        let mut added = Vec::new();
        for (s, secrets) in crate::legacy::servers(&config) {
            if let Some(owners) = &mut retry {
                // A previous transaction already populated the servers. Never
                // reinsert one which has since been deleted or changed.
                summary.servers_skipped += 1;
                if migrating
                    && owners.remove(&s.id)
                    && Self::read_server(&tx, &s.id)?.is_some_and(|saved| saved.same_login(&s))
                {
                    summary.secrets.extend(secrets);
                }
            } else if Self::insert_server(&tx, &s, false).map_err(storage)? == 1 {
                added.push(s.id);
                summary.servers_added += 1;
                summary.secrets.extend(secrets);
            } else {
                summary.servers_skipped += 1;
            }
        }
        if migrating && retry.is_none() {
            Self::write_setting(
                &tx,
                IMPORT_OWNERS.into(),
                Some(serde_json::json!(added).to_string()),
            )?;
        }
        let mut sections = crate::legacy::settings(&config, &mut summary.secrets);
        sections.extend(crate::legacy::update_settings(&prefs));
        sections.extend(crate::legacy::segments(
            &prefs,
            &vault,
            &mut summary.secrets,
        ));
        sections.extend(crate::legacy::ratings(&vault, &mut summary.secrets));
        // The journal and all of these records commit together. A retry must
        // not re-add settings, bookmarks or reports removed since that commit.
        if retry.is_none() {
            for (key, value) in sections {
                summary.settings += tx
                    .execute(
                        "INSERT OR IGNORE INTO settings (key, value) VALUES (?1, ?2)",
                        params![key, value],
                    )
                    .map_err(storage)? as u32;
            }
            if let Some(Value::Object(times)) = history {
                for (key, ms) in times {
                    let (Some(rest), Some(ms)) = (key.strip_prefix("v2/"), ms.as_i64()) else {
                        continue;
                    };
                    let Some((account, item)) = rest.split_once('/') else {
                        continue;
                    };
                    Self::insert_play_time(&tx, account, item, ms).map_err(storage)?;
                    summary.play_times += 1;
                }
                Self::trim_history(&tx).map_err(storage)?;
            }
            if let Some(Value::Array(list)) = pending {
                for r in list.iter().filter_map(crate::legacy::pending_report) {
                    summary.pending_reports +=
                        Self::insert_report(&tx, &r, false).map_err(storage)? as u32;
                }
            }
        }
        tx.commit().map_err(storage)?;
        for secret in summary.secrets.iter_mut().filter(|s| s.value.is_none()) {
            secret.value = vault
                .get(&secret.vault_key)
                .filter(|v| !v.is_empty())
                .cloned();
        }
        Ok(summary)
    }
}
