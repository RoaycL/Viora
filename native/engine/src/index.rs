//! Local index of every server's films and series (no episodes), for
//! instant search and for finding one title on every server
//! (docs/04-aggregation.md §1–§3). Lives in the same SQLite file as `Store`.
use std::collections::{HashMap, HashSet};
use std::sync::Arc;

use rusqlite::{params, OptionalExtension};
use viora_core::grouping::{group_server_copies, Kind, Title};

use crate::ffi::ServerAccount;
use crate::models::{ItemKind, MediaItem};
use crate::store::{storage, Store};
use crate::title::{normalize_title, title_initials, title_pinyin};
use crate::Error;

/// Latest additions considered per server before balancing.
const LATEST_PER_SERVER: i64 = 30;

/// Schema step added to `store::SCHEMA`.
pub(crate) const SCHEMA: &str = "
    CREATE TABLE index_items (
        server_id TEXT NOT NULL,
        item_id TEXT NOT NULL,
        kind TEXT NOT NULL,
        name TEXT NOT NULL,
        norm TEXT NOT NULL,
        initials TEXT NOT NULL,
        pinyin TEXT NOT NULL,
        year INTEGER,
        tmdb TEXT,
        imdb TEXT,
        tvdb TEXT,
        added_ms INTEGER,
        json TEXT NOT NULL,
        PRIMARY KEY (server_id, item_id)
    );
    CREATE INDEX index_items_tmdb ON index_items (tmdb);
    CREATE INDEX index_items_imdb ON index_items (imdb);
    CREATE INDEX index_items_tvdb ON index_items (tvdb);
    CREATE INDEX index_items_norm ON index_items (norm);
    CREATE INDEX index_items_added ON index_items (server_id, added_ms DESC);
    CREATE TABLE index_accounts (
        server_id TEXT PRIMARY KEY,
        account TEXT NOT NULL,
        synced_ms INTEGER
    );";

pub(crate) const SEARCH_INDEXES: &str = "
    DROP INDEX index_items_tmdb;
    DROP INDEX index_items_imdb;
    DROP INDEX index_items_tvdb;
    CREATE INDEX index_items_tmdb ON index_items (tmdb) WHERE tmdb IS NOT NULL;
    CREATE INDEX index_items_imdb ON index_items (imdb) WHERE imdb IS NOT NULL;
    CREATE INDEX index_items_tvdb ON index_items (tvdb) WHERE tvdb IS NOT NULL;
    CREATE INDEX index_items_initials ON index_items (initials)
        WHERE initials <> norm AND instr(initials, ' ') = 0;
    CREATE INDEX index_items_search ON index_items (added_ms, norm, initials, pinyin);";

/// One copy of a title on one server.
#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct ServerItem {
    pub server_id: String,
    pub item: MediaItem,
}

/// How many titles a server's index holds.
#[derive(Clone, Copy, Debug, PartialEq, Eq, uniffi::Record)]
pub struct IndexCounts {
    pub movies: u32,
    pub series: u32,
}

/// One title and its copies on every server, best copy first.
#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct AggregatedTitle {
    pub copies: Vec<ServerItem>,
}

fn kind_key(kind: ItemKind) -> &'static str {
    match kind {
        ItemKind::Movie => "movie",
        ItemKind::Series => "series",
        ItemKind::Season => "season",
        ItemKind::Episode => "episode",
        ItemKind::Other => "other",
    }
}

fn id(v: &Option<String>) -> Option<&str> {
    v.as_deref().map(str::trim).filter(|s| !s.is_empty())
}

struct Keyed {
    copy: ServerItem,
    norm: String,
}

fn title<'a>(it: &'a MediaItem, norm: &'a str, scope: &'a str) -> Title<'a> {
    Title {
        scope,
        item: &it.id,
        kind: match it.kind {
            ItemKind::Movie => Kind::Movie,
            ItemKind::Series => Kind::Series,
            ItemKind::Season => Kind::Season,
            ItemKind::Episode => Kind::Episode,
            ItemKind::Other => Kind::Other,
        },
        normalized: norm,
        year: it.year,
        ids: [id(&it.tmdb_id), id(&it.imdb_id), id(&it.tvdb_id)],
    }
}

#[uniffi::export]
pub fn same_title(a: MediaItem, b: MediaItem) -> bool {
    title(&a, &normalize_title(&a.name), "").matches(&title(&b, &normalize_title(&b.name), ""))
}

/// With complete TMDB coverage even the title text is irrelevant.
#[uniffi::export]
pub fn group_titles(items: Vec<ServerItem>) -> Vec<AggregatedTitle> {
    let need_names = items.iter().any(|c| id(&c.item.tmdb_id).is_none());
    group_keyed(
        items
            .into_iter()
            .map(|copy| Keyed {
                norm: if need_names {
                    normalize_title(&copy.item.name)
                } else {
                    String::new()
                },
                copy,
            })
            .collect(),
    )
}

fn group_keyed(items: Vec<Keyed>) -> Vec<AggregatedTitle> {
    let keys: Vec<_> = items
        .iter()
        .map(|k| title(&k.copy.item, &k.norm, &k.copy.server_id))
        .collect();
    let groups = group_server_copies(&keys);
    // Move each payload exactly once, in first-seen order. Avoid cloning artwork,
    // plot text or user data while grouping.
    let mut copies: Vec<_> = items.into_iter().map(|k| Some(k.copy)).collect();
    groups
        .into_iter()
        .map(|indices| AggregatedTitle {
            copies: indices
                .into_iter()
                .map(|i| copies[i].take().expect("unique copy index"))
                .collect(),
        })
        .collect()
}

/// Newest titles across servers, each server first guaranteed
/// `ceil(limit / servers)` places so a busy server can't push the rest out.
pub fn balanced_latest(newest_first: Vec<ServerItem>, limit: usize) -> Vec<AggregatedTitle> {
    balance(group_titles(newest_first), limit)
}

fn balance(groups: Vec<AggregatedTitle>, limit: usize) -> Vec<AggregatedTitle> {
    let servers: HashSet<&str> = groups
        .iter()
        .map(|g| g.copies[0].server_id.as_str())
        .collect();
    if servers.len() <= 1 {
        return groups.into_iter().take(limit).collect();
    }
    let quota = limit.div_ceil(servers.len());
    let mut used: HashMap<&str, usize> = HashMap::new();
    let mut picked = vec![false; groups.len()];
    let mut count = 0;
    for (i, g) in groups.iter().enumerate() {
        let n = used.entry(g.copies[0].server_id.as_str()).or_default();
        if count < limit && *n < quota {
            *n += 1;
            picked[i] = true;
            count += 1;
        }
    }
    for p in picked.iter_mut().filter(|p| !**p) {
        if count >= limit {
            break;
        }
        *p = true;
        count += 1;
    }
    groups
        .into_iter()
        .zip(picked)
        .filter_map(|(g, p)| p.then_some(g))
        .collect()
}

/// A row that no longer parses is a bug or a damaged file, not a miss.
fn row_item(r: &rusqlite::Row<'_>) -> rusqlite::Result<Keyed> {
    // All index queries project server_id, norm, json. Parse SQLite's borrowed
    // text while the row is live instead of copying a potentially long plot.
    let json = r.get_ref(2)?.as_str()?;
    let item = serde_json::from_str(json).map_err(|e| {
        rusqlite::Error::FromSqlConversionFailure(2, rusqlite::types::Type::Text, Box::new(e))
    })?;
    Ok(Keyed {
        copy: ServerItem {
            server_id: r.get(0)?,
            item,
        },
        norm: r.get(1)?,
    })
}

impl Store {
    fn index_query(&self, sql: &str, args: &[&dyn rusqlite::ToSql]) -> Result<Vec<Keyed>, Error> {
        let mut rows = {
            let db = self.conn();
            let mut stmt = db.prepare(sql).map_err(storage)?;
            let rows = stmt.query_map(args, row_item).map_err(storage)?;
            rows.collect::<Result<Vec<_>, _>>().map_err(storage)?
        };
        rows.retain(|r| crate::parental::keep(&r.copy.server_id, &r.copy.item));
        Ok(rows)
    }

    /// Writes fetched titles in one transaction, only while the account they
    /// were fetched with is still the bound one. `full` replaces the server's
    /// index (titles gone from the server go too); otherwise it adds/updates.
    /// Keys and JSON are worked out before the database is locked, so searches
    /// aren't held up by a sync.
    fn write_index(
        &self,
        server_id: &str,
        sync_id: i64,
        items: &mut [MediaItem],
        now_ms: i64,
        full: bool,
    ) -> Result<bool, Error> {
        let rows = items
            .iter_mut()
            .filter(|i| matches!(i.kind, ItemKind::Movie | ItemKind::Series))
            .map(|it| {
                // The index is shared by every viewer: no per-user progress in it.
                it.user_data = None;
                let json = serde_json::to_string(it)
                    .map_err(|e| Error::Storage(format!("item {} to JSON: {e}", it.id)))?;
                Ok((
                    &*it,
                    normalize_title(&it.name),
                    title_initials(&it.name),
                    title_pinyin(&it.name),
                    json,
                ))
            })
            .collect::<Result<Vec<_>, Error>>()?;
        let mut db = self.conn();
        let tx = db.transaction().map_err(storage)?;
        // Claim and write under the same transaction. A rebind or a newer request
        // invalidates this response even if both started in the same millisecond.
        let changed = tx.execute(
            "UPDATE index_accounts SET synced_ms = ?3, full_ms = CASE WHEN ?4 THEN ?3 ELSE full_ms END,
             sync_id = NULL WHERE server_id = ?1 AND sync_id = ?2",
            params![server_id, sync_id, now_ms, full],
        ).map_err(storage)?;
        if changed == 0 {
            return Ok(false);
        }
        if full {
            tx.execute("DELETE FROM index_items WHERE server_id = ?1", [server_id])
                .map_err(storage)?;
        }
        {
            let mut stmt = tx
                .prepare(
                    "INSERT OR REPLACE INTO index_items (server_id, item_id, kind, name, norm, initials, pinyin, year, tmdb, imdb, tvdb, added_ms, json)
                     VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13)",
                )
                .map_err(storage)?;
            for (it, norm, initials, pinyin, json) in &rows {
                stmt.execute(params![
                    server_id,
                    it.id,
                    kind_key(it.kind),
                    it.name,
                    norm,
                    initials,
                    pinyin,
                    it.year,
                    id(&it.tmdb_id),
                    id(&it.imdb_id),
                    id(&it.tvdb_id),
                    it.added_ms,
                    json,
                ])
                .map_err(storage)?;
            }
        }
        tx.commit().map_err(storage)?;
        Ok(true)
    }

    fn begin_sync(&self, server_id: &str, scope: &str) -> Result<SyncState, Error> {
        self.conn()
            .query_row(
                "UPDATE index_accounts SET sync_id = random() WHERE server_id = ?1 AND account = ?2
                 RETURNING synced_ms, full_ms, sync_id",
                params![server_id, scope],
                |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?)),
            )
            .optional()
            .map_err(storage)?
            .ok_or_else(|| Error::InvalidArgument(
                "sync_index: server_id and account_scope must match a pair in bind_index_accounts".into()
            ))
    }

    pub(crate) fn remove_index(db: &rusqlite::Connection, server_id: &str) -> rusqlite::Result<()> {
        db.execute("DELETE FROM index_items WHERE server_id = ?1", [server_id])?;
        db.execute(
            "DELETE FROM index_accounts WHERE server_id = ?1",
            [server_id],
        )?;
        Ok(())
    }
}

#[uniffi::export]
impl Store {
    /// Server id → `account_scope` for every signed-in server that keeps an
    /// index. Servers missing here, or now on another account, lose their index.
    pub fn bind_index_accounts(&self, accounts: HashMap<String, String>) -> Result<(), Error> {
        if accounts
            .iter()
            .any(|(s, a)| s.trim().is_empty() || a.trim().is_empty())
        {
            return Err(Error::InvalidArgument(
                "bind_index_accounts: server_id and account_scope cannot be blank".into(),
            ));
        }
        let mut db = self.conn();
        let tx = db.transaction().map_err(storage)?;
        let previous: HashMap<String, String> = {
            let mut stmt = tx
                .prepare("SELECT server_id, account FROM index_accounts")
                .map_err(storage)?;
            let rows = stmt
                .query_map([], |r| Ok((r.get(0)?, r.get(1)?)))
                .map_err(storage)?;
            rows.collect::<Result<_, _>>().map_err(storage)?
        };
        // Home and Search rebind even when nothing changed. DISTINCT scans
        // every title. Seek to the next server on the (server_id, ...) index
        // instead, including orphan rows that have no account to bind to.
        let known = {
            let mut stmt = tx
                .prepare(
                    "WITH RECURSIVE indexed(id) AS (
                         SELECT MIN(server_id) FROM index_items
                         UNION ALL
                         SELECT (SELECT MIN(server_id) FROM index_items WHERE server_id > indexed.id)
                         FROM indexed WHERE id IS NOT NULL
                     )
                     SELECT id FROM indexed WHERE id IS NOT NULL
                     UNION SELECT server_id FROM index_accounts",
                )
                .map_err(storage)?;
            let rows = stmt
                .query_map([], |r| r.get::<_, String>(0))
                .map_err(storage)?;
            rows.collect::<Result<Vec<_>, _>>().map_err(storage)?
        };
        for id in known {
            if !accounts.contains_key(&id) || accounts.get(&id) != previous.get(&id) {
                Self::remove_index(&tx, &id).map_err(storage)?;
            }
        }
        for (server, account) in &accounts {
            if previous.get(server) != Some(account) {
                tx.execute(
                    "INSERT OR REPLACE INTO index_accounts (server_id, account, synced_ms) VALUES (?1, ?2, NULL)",
                    params![server, account],
                )
                .map_err(storage)?;
            }
        }
        tx.commit().map_err(storage)
    }

    /// When the server's index was last rebuilt (ms since epoch); None = never.
    pub fn index_synced_at(&self, server_id: String) -> Result<Option<i64>, Error> {
        self.conn()
            .query_row(
                "SELECT synced_ms FROM index_accounts WHERE server_id = ?1",
                [server_id],
                |r| r.get(0),
            )
            .optional()
            .map(Option::flatten)
            .map_err(storage)
    }

    pub fn index_count(&self, server_id: String) -> Result<u32, Error> {
        self.conn()
            .query_row(
                "SELECT COUNT(*) FROM index_items WHERE server_id = ?1",
                [server_id],
                |r| r.get(0),
            )
            .map_err(storage)
    }

    /// Movies and series of one server, for its card.
    pub fn index_counts(&self, server_id: String) -> Result<IndexCounts, Error> {
        self.conn()
            .query_row(
                "SELECT COALESCE(SUM(kind = ?2), 0), COALESCE(SUM(kind = ?3), 0)
                 FROM index_items WHERE server_id = ?1",
                [
                    server_id.as_str(),
                    kind_key(ItemKind::Movie),
                    kind_key(ItemKind::Series),
                ],
                |r| {
                    Ok(IndexCounts {
                        movies: r.get(0)?,
                        series: r.get(1)?,
                    })
                },
            )
            .map_err(storage)
    }

    /// Chinese: normalized title contains the query. Latin letters: pinyin
    /// initials prefix, full pinyin or title contains it. Grouped by title.
    pub fn search_index(&self, query: String, limit: u32) -> Result<Vec<AggregatedTitle>, Error> {
        self.ranked_search(query, limit, None)
    }

    /// Apply the visible server set before both ranking limits. Empty means none.
    pub fn search_index_for(
        &self,
        query: String,
        limit: u32,
        servers: Vec<String>,
    ) -> Result<Vec<AggregatedTitle>, Error> {
        self.ranked_search(query, limit, Some(servers))
    }

    /// Every copy of this title on any server, itself included when indexed.
    pub fn index_matches(&self, item: MediaItem) -> Result<Vec<ServerItem>, Error> {
        let norm = normalize_title(&item.name);
        let probe = title(&item, &norm, "");
        let rows = self.index_query(
            "SELECT server_id, norm, json FROM index_items WHERE kind = ?1 AND
                (tmdb = ?2 OR imdb = ?3 OR tvdb = ?4 OR norm = ?5)",
            &[
                &kind_key(item.kind),
                &probe.ids[0],
                &probe.ids[1],
                &probe.ids[2],
                &(!norm.is_empty()).then_some(&norm),
            ],
        )?;
        Ok(rows
            .into_iter()
            .filter(|c| probe.matches(&title(&c.copy.item, &c.norm, "")))
            .map(|c| c.copy)
            .collect())
    }

    /// Library copies of a TMDB title (recommendations link straight to them).
    pub fn index_by_tmdb(
        &self,
        kind: ItemKind,
        tmdb_id: String,
        imdb_id: Option<String>,
    ) -> Result<Vec<ServerItem>, Error> {
        let tmdb = tmdb_id.trim();
        let imdb = id(&imdb_id);
        if tmdb.is_empty() && imdb.is_none() {
            return Err(Error::InvalidArgument(
                "index_by_tmdb: supply a TMDB or IMDb ID".into(),
            ));
        }
        self.index_query(
            "SELECT server_id, norm, json FROM index_items WHERE kind = ?1 AND
             (tmdb = ?2 OR (imdb = ?3 AND (tmdb IS NULL OR ?2 = '')))",
            &[&kind_key(kind), &tmdb, &imdb],
        )
        .map(|rows| rows.into_iter().map(|k| k.copy).collect())
    }

    /// Home "recently added": every server's newest, one entry per title, balanced.
    pub fn index_latest(&self, limit: u32) -> Result<Vec<AggregatedTitle>, Error> {
        self.latest_for(limit, None)
    }

    /// Only visible servers participate in the per-server quota.
    pub fn index_latest_for(
        &self,
        limit: u32,
        servers: Vec<String>,
    ) -> Result<Vec<AggregatedTitle>, Error> {
        self.latest_for(limit, Some(servers))
    }
}

fn server_filter(servers: Option<Vec<String>>) -> Result<Option<String>, Error> {
    servers
        .map(|ids| serde_json::to_string(&ids))
        .transpose()
        .map_err(|e| Error::Storage(format!("index server filter: {e}")))
}

impl Store {
    fn ranked_search(
        &self,
        query: String,
        limit: u32,
        servers: Option<Vec<String>>,
    ) -> Result<Vec<AggregatedTitle>, Error> {
        if !(1..=1000).contains(&limit) {
            return Err(Error::InvalidArgument(format!(
                "search_index: limit {limit} outside 1..=1000"
            )));
        }
        let norm = normalize_title(&query);
        if norm.is_empty() || servers.as_ref().is_some_and(Vec::is_empty) {
            return Ok(Vec::new());
        }
        // Only exact names and exact initials can outrank the newest N hits.
        // Seek those separately, then rank the union in the same snapshot as
        // the payload lookup. Both limits must break timestamp ties by rowid.
        // The initials index omits keys covered by norm and multi-readings
        // separated by spaces, which cannot equal a normalized query.
        // Check the owner only for actual hits. Keeping server_id off the
        // substring scan lets SQLite use the covering index even on a miss.
        let visible = server_filter(servers)?;
        let latin = norm.is_ascii().then_some(norm.as_str());
        let rows = self.index_query(
            "WITH visible AS (SELECT value FROM json_each(?4)), recent AS (
                SELECT rowid FROM index_items k WHERE ((?3 IS NOT NULL AND (
                    instr(pinyin, ?3) OR CASE instr(initials, ?3)
                        WHEN 0 THEN 0 WHEN 1 THEN 1 ELSE instr(initials, ' ' || ?3) END
                )) OR instr(norm, ?1))
                AND (?4 IS NULL OR (SELECT server_id FROM index_items o WHERE o.rowid = k.rowid) IN visible)
                ORDER BY added_ms DESC, rowid LIMIT ?2
             ), top AS (
                SELECT rowid AS id, norm = ?1 AS exact, initials = ?3 AS prefix, added_ms
                FROM index_items WHERE (norm = ?1 OR rowid IN recent
                    OR (initials = ?3 AND initials <> norm AND instr(initials, ' ') = 0))
                AND (?4 IS NULL OR server_id IN visible)
                ORDER BY exact DESC, prefix DESC, added_ms DESC, rowid LIMIT ?2
             )
             SELECT i.server_id, i.norm, i.json FROM top JOIN index_items i ON i.rowid = top.id
             ORDER BY top.exact DESC, top.prefix DESC, top.added_ms DESC, top.id",
            &[&norm, &limit, &latin, &visible],
        )?;
        Ok(group_keyed(rows))
    }

    fn latest_for(
        &self,
        limit: u32,
        servers: Option<Vec<String>>,
    ) -> Result<Vec<AggregatedTitle>, Error> {
        if !(1..=200).contains(&limit) {
            return Err(Error::InvalidArgument(format!(
                "index_latest: limit {limit} outside 1..=200"
            )));
        }
        if servers.as_ref().is_some_and(Vec::is_empty) {
            return Ok(Vec::new());
        }
        let visible = server_filter(servers)?;
        // Keep one snapshot while fetching just the newest rows per server.
        let rows = self.index_query(
            "SELECT i.server_id, i.norm, i.json FROM index_accounts a
             JOIN index_items i ON i.rowid IN (
                 SELECT rowid FROM index_items WHERE server_id = a.server_id
                 ORDER BY added_ms DESC LIMIT ?1
             )
             WHERE ?2 IS NULL OR a.server_id IN (SELECT value FROM json_each(?2))
             ORDER BY COALESCE(i.added_ms, 0) DESC, a.server_id, i.rowid",
            &[&LATEST_PER_SERVER, &visible],
        )?;
        Ok(balance(group_keyed(rows), limit as usize))
    }
}

/// Last sync, last full sync and one-use write ticket.
type SyncState = (Option<i64>, Option<i64>, i64);

/// What `sync_index` did.
#[derive(Clone, Debug, PartialEq, Eq, uniffi::Record)]
pub struct IndexSync {
    /// Every library was read and the index replaced (titles deleted on the
    /// server are gone); otherwise only titles saved since the last sync.
    pub full: bool,
    pub titles: u32,
    /// False after an account change or a newer sync request: nothing written.
    pub written: bool,
}

/// A full rebuild at least this often: incremental syncs never see deletions.
const FULL_EVERY_MS: i64 = 30 * 24 * 3600 * 1000;
/// Incremental syncs overlap the last one, against clock skew and slow saves.
const OVERLAP_MS: i64 = 5 * 60 * 1000;

/// Brings one server's index up to date. First time, after 30 days, with
/// `force_full`, or for providers that can't filter by date: every library,
/// all or nothing (a library that can't be read completely keeps the old
/// index). Otherwise one request for what changed since the last sync.
/// Bind the account first (`Store.bind_index_accounts`).
#[uniffi::export(async_runtime = "tokio")]
pub async fn sync_index(
    store: Arc<Store>,
    account: Arc<ServerAccount>,
    server_id: String,
    account_scope: String,
    force_full: bool,
) -> Result<IndexSync, Error> {
    let timer = std::time::Instant::now();
    let started = crate::net::now_ms();
    let (synced, full_at, sync_id) = store.begin_sync(&server_id, &account_scope)?;
    let failed = |stage: &str, e: &Error| {
        crate::log::emit(crate::log::Level::Warn, &format!(
            "operation=sync_index syncId={sync_id:x} stage={stage} elapsedMs={} outcome=failed errorCode={}",
            timer.elapsed().as_millis(), e.code()
        ));
    };
    let due = force_full
        || full_at.is_none_or(|t| t > started || started.saturating_sub(t) > FULL_EVERY_MS);
    let changed = match synced {
        Some(since) if !due && (0..=started).contains(&since) => account
            .changed_since(since - OVERLAP_MS)
            .await
            .inspect_err(|e| failed("changes", e))?,
        _ => None,
    };
    let (full, mut items) = match changed {
        Some(items) => (false, items),
        None => {
            let mut items = Vec::new();
            let mut seen = HashSet::new();
            for library in account
                .libraries()
                .await
                .inspect_err(|e| failed("libraries", e))?
            {
                for it in account
                    .library_items_unfiltered(&library)
                    .await
                    .inspect_err(|e| failed("items", e))?
                {
                    if matches!(it.kind, ItemKind::Movie | ItemKind::Series)
                        && seen.insert(it.id.clone())
                    {
                        items.push(it);
                    }
                }
            }
            (true, items)
        }
    };
    let written = store
        .write_index(&server_id, sync_id, &mut items, started, full)
        .inspect_err(|e| failed("commit", e))?;
    crate::log::emit(
        if written { crate::log::Level::Info } else { crate::log::Level::Warn },
        &format!(
            "operation=sync_index syncId={sync_id:x} stage=commit full={full} titles={} elapsedMs={} outcome={}",
            items.len(), timer.elapsed().as_millis(), if written { "written" } else { "superseded" },
        ),
    );
    Ok(IndexSync {
        full,
        titles: items.len() as u32,
        written,
    })
}

/// Integration tests write an index without a server.
#[doc(hidden)]
pub fn replace_for_test(
    store: &Store,
    server_id: &str,
    account: &str,
    items: &[MediaItem],
) -> bool {
    store
        .begin_sync(server_id, account)
        .and_then(|(_, _, sync_id)| {
            store.write_index(server_id, sync_id, &mut items.to_vec(), 1, true)
        })
        .unwrap_or(false)
}
