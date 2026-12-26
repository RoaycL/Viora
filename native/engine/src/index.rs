//! Local index of every server's films and series (no episodes), for
//! instant search and for finding one title on every server
//! (docs/04-aggregation.md §1–§3). Lives in the same SQLite file as `Store`.
use std::collections::{HashMap, HashSet};
use std::sync::Arc;

use rusqlite::{params, OptionalExtension};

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

/// A copy with its normalized title worked out once: normalizing
/// (traditional → simplified and friends) dominates grouping otherwise.
pub(crate) struct Keyed {
    pub copy: ServerItem,
    pub norm: String,
}

impl Keyed {
    fn new(copy: ServerItem) -> Self {
        let norm = normalize_title(&copy.item.name);
        Self { copy, norm }
    }
}

/// Same title (docs/04-aggregation.md §3): TMDB, IMDb, TVDB first; ids
/// that both have and differ mean different titles; with no shared id,
/// the normalized name and year (±1).
fn same(a: &MediaItem, a_norm: &str, b: &MediaItem, b_norm: &str) -> bool {
    if a.kind != b.kind {
        return false;
    }
    for (x, y) in [
        (&a.tmdb_id, &b.tmdb_id),
        (&a.imdb_id, &b.imdb_id),
        (&a.tvdb_id, &b.tvdb_id),
    ] {
        if let (Some(x), Some(y)) = (id(x), id(y)) {
            return x == y;
        }
    }
    // A title of only symbols normalizes to nothing: that matches nothing.
    !a_norm.is_empty()
        && a_norm == b_norm
        && !matches!((a.year, b.year), (Some(x), Some(y)) if (x - y).abs() > 1)
}

#[uniffi::export]
pub fn same_title(a: MediaItem, b: MediaItem) -> bool {
    same(&a, &normalize_title(&a.name), &b, &normalize_title(&b.name))
}

/// Every title that could be the same as `it` shares one of these keys.
fn match_keys(k: &Keyed) -> Vec<String> {
    let it = &k.copy.item;
    let kind = kind_key(it.kind);
    let mut keys = Vec::with_capacity(4);
    for (tag, v) in [('t', &it.tmdb_id), ('i', &it.imdb_id), ('v', &it.tvdb_id)] {
        if let Some(v) = id(v) {
            keys.push(format!("{tag}{kind}:{v}"));
        }
    }
    keys.push(format!("n{kind}:{}", k.norm));
    keys
}

/// Groups copies of the same title, keeping the input order. Only compares
/// against groups sharing a key, so thousands of results stay fast on a TV.
#[uniffi::export]
pub fn group_titles(items: Vec<ServerItem>) -> Vec<AggregatedTitle> {
    group_keyed(items.into_iter().map(Keyed::new).collect())
}

pub(crate) fn group_keyed(items: Vec<Keyed>) -> Vec<AggregatedTitle> {
    let mut groups: Vec<Vec<Keyed>> = Vec::new();
    let mut by_key: HashMap<String, Vec<usize>> = HashMap::new();
    let mut seen: HashSet<(String, String)> = HashSet::new();
    for it in items {
        if !seen.insert((it.copy.server_id.clone(), it.copy.item.id.clone())) {
            continue;
        }
        let keys = match_keys(&it);
        let found = keys.iter().find_map(|k| {
            by_key.get(k)?.iter().copied().find(|g| {
                groups[*g]
                    .iter()
                    .any(|c| same(&c.copy.item, &c.norm, &it.copy.item, &it.norm))
            })
        });
        let g = match found {
            Some(g) => {
                groups[g].push(it);
                g
            }
            None => {
                groups.push(vec![it]);
                groups.len() - 1
            }
        };
        for k in keys {
            let list = by_key.entry(k).or_default();
            if !list.contains(&g) {
                list.push(g);
            }
        }
    }
    groups
        .into_iter()
        .map(|g| AggregatedTitle {
            copies: g.into_iter().map(|k| k.copy).collect(),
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
    let json: String = r.get("json")?;
    let item = serde_json::from_str(&json).map_err(|e| {
        rusqlite::Error::FromSqlConversionFailure(0, rusqlite::types::Type::Text, Box::new(e))
    })?;
    Ok(Keyed {
        copy: ServerItem {
            server_id: r.get("server_id")?,
            item,
        },
        norm: r.get("norm")?,
    })
}

impl Store {
    fn index_query(&self, sql: &str, args: &[&dyn rusqlite::ToSql]) -> Result<Vec<Keyed>, Error> {
        let db = self.conn();
        let mut stmt = db.prepare(sql).map_err(storage)?;
        let rows = stmt.query_map(args, row_item).map_err(storage)?;
        rows.collect::<Result<_, _>>().map_err(storage)
    }

    /// Writes fetched titles in one transaction, only while the account they
    /// were fetched with is still the bound one. `full` replaces the server's
    /// index (titles gone from the server go too); otherwise it adds/updates.
    /// Keys and JSON are worked out before the database is locked, so searches
    /// aren't held up by a sync.
    pub(crate) fn write_index(
        &self,
        server_id: &str,
        account: &str,
        items: &[MediaItem],
        now_ms: i64,
        full: bool,
    ) -> Result<bool, Error> {
        let rows = items
            .iter()
            .filter(|i| matches!(i.kind, ItemKind::Movie | ItemKind::Series))
            .map(|it| {
                // The index is shared by every viewer: no per-user progress in it.
                let stored = MediaItem {
                    user_data: None,
                    ..it.clone()
                };
                let json = serde_json::to_string(&stored)
                    .map_err(|e| Error::Storage(format!("item {} to JSON: {e}", it.id)))?;
                Ok((
                    it,
                    normalize_title(&it.name),
                    title_initials(&it.name),
                    title_pinyin(&it.name),
                    json,
                ))
            })
            .collect::<Result<Vec<_>, Error>>()?;
        let mut db = self.conn();
        let tx = db.transaction().map_err(storage)?;
        let bound: Option<String> = tx
            .query_row(
                "SELECT account FROM index_accounts WHERE server_id = ?1",
                [server_id],
                |r| r.get(0),
            )
            .optional()
            .map_err(storage)?;
        if bound.as_deref() != Some(account) {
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
        let sql = if full {
            "UPDATE index_accounts SET synced_ms = ?2, full_ms = ?2 WHERE server_id = ?1"
        } else {
            "UPDATE index_accounts SET synced_ms = ?2 WHERE server_id = ?1"
        };
        tx.execute(sql, params![server_id, now_ms])
            .map_err(storage)?;
        tx.commit().map_err(storage)?;
        Ok(true)
    }

    fn sync_state(&self, server_id: &str) -> Result<Option<SyncState>, Error> {
        self.conn()
            .query_row(
                "SELECT synced_ms, full_ms, account FROM index_accounts WHERE server_id = ?1",
                [server_id],
                |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?)),
            )
            .optional()
            .map_err(storage)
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
        let stale: HashSet<String> = {
            let mut stmt = tx
                .prepare("SELECT DISTINCT server_id FROM index_items")
                .map_err(storage)?;
            let rows = stmt
                .query_map([], |r| r.get::<_, String>(0))
                .map_err(storage)?;
            rows.collect::<Result<HashSet<_>, _>>()
                .map_err(storage)?
                .into_iter()
                .chain(previous.keys().cloned())
                .filter(|id| accounts.get(id) != previous.get(id) || !accounts.contains_key(id))
                .collect()
        };
        for id in &stale {
            Self::remove_index(&tx, id).map_err(storage)?;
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
        let norm = normalize_title(&query);
        if norm.is_empty() {
            return Ok(Vec::new());
        }
        let limit = i64::from(limit.clamp(1, 1000));
        // Rank on the narrow columns first and only then load the top rows'
        // JSON: sorting every match with its JSON attached was most of the cost.
        let ranked = if norm.chars().all(|c| c.is_ascii_alphanumeric()) {
            "SELECT rowid FROM index_items
             WHERE initials LIKE ?1 || '%' OR initials LIKE '% ' || ?1 || '%' OR pinyin LIKE '%' || ?1 || '%' OR norm LIKE '%' || ?1 || '%'
             ORDER BY (norm = ?1) DESC, (initials = ?1) DESC, added_ms DESC LIMIT ?2"
        } else {
            "SELECT rowid FROM index_items WHERE norm LIKE '%' || ?1 || '%'
             ORDER BY (norm = ?1) DESC, added_ms DESC LIMIT ?2"
        };
        let ids: Vec<i64> = {
            let db = self.conn();
            let mut stmt = db.prepare_cached(ranked).map_err(storage)?;
            let rows = stmt
                .query_map(params![norm, limit], |r| r.get(0))
                .map_err(storage)?;
            rows.collect::<Result<_, _>>().map_err(storage)?
        };
        let rows = {
            let db = self.conn();
            let mut stmt = db
                .prepare_cached("SELECT * FROM index_items WHERE rowid = ?1")
                .map_err(storage)?;
            ids.iter()
                .map(|id| stmt.query_row([id], row_item))
                .collect::<Result<Vec<_>, _>>()
                .map_err(storage)?
        };
        let rows = rows
            .into_iter()
            .filter(|r| crate::parental::keep(&r.copy.server_id, &r.copy.item))
            .collect();
        Ok(group_keyed(rows))
    }

    /// Every copy of this title on any server, itself included when indexed.
    pub fn index_matches(&self, item: MediaItem) -> Result<Vec<ServerItem>, Error> {
        let norm = normalize_title(&item.name);
        let rows = self.index_query(
            "SELECT * FROM index_items WHERE kind = ?1 AND (
                (tmdb IS NOT NULL AND tmdb = ?2) OR (imdb IS NOT NULL AND imdb = ?3)
                OR (tvdb IS NOT NULL AND tvdb = ?4) OR (norm = ?5 AND norm <> ''))",
            &[
                &kind_key(item.kind),
                &id(&item.tmdb_id),
                &id(&item.imdb_id),
                &id(&item.tvdb_id),
                &norm,
            ],
        )?;
        Ok(rows
            .into_iter()
            .filter(|c| same(&item, &norm, &c.copy.item, &c.norm))
            .map(|c| c.copy)
            .filter(|c| crate::parental::keep(&c.server_id, &c.item))
            .collect())
    }

    /// Library copies of a TMDB title (recommendations link straight to them).
    pub fn index_by_tmdb(
        &self,
        kind: ItemKind,
        tmdb_id: String,
        imdb_id: Option<String>,
    ) -> Result<Vec<ServerItem>, Error> {
        self.index_query(
            "SELECT * FROM index_items WHERE kind = ?1 AND (tmdb = ?2 OR (imdb IS NOT NULL AND imdb = ?3))",
            &[&kind_key(kind), &tmdb_id, &id(&imdb_id)],
        )
        .map(|rows| {
            rows.into_iter()
                .map(|k| k.copy)
                .filter(|c| crate::parental::keep(&c.server_id, &c.item))
                .collect()
        })
    }

    /// Home "recently added": every server's newest, one entry per title, balanced.
    pub fn index_latest(&self, limit: u32) -> Result<Vec<AggregatedTitle>, Error> {
        let servers: Vec<String> = {
            let db = self.conn();
            let mut stmt = db
                .prepare("SELECT DISTINCT server_id FROM index_items")
                .map_err(storage)?;
            let rows = stmt.query_map([], |r| r.get(0)).map_err(storage)?;
            rows.collect::<Result<_, _>>().map_err(storage)?
        };
        let mut rows = Vec::new();
        for s in &servers {
            rows.extend(self.index_query(
                "SELECT * FROM index_items WHERE server_id = ?1 ORDER BY added_ms DESC LIMIT ?2",
                &[s, &LATEST_PER_SERVER],
            )?);
        }
        rows.retain(|r| crate::parental::keep(&r.copy.server_id, &r.copy.item));
        rows.sort_by_key(|r| std::cmp::Reverse(r.copy.item.added_ms.unwrap_or(0)));
        Ok(balance(group_keyed(rows), limit.clamp(1, 200) as usize))
    }
}

/// (last sync, last full sync, bound account) of one server.
type SyncState = (Option<i64>, Option<i64>, String);

/// What `sync_index` did.
#[derive(Clone, Debug, PartialEq, Eq, uniffi::Record)]
pub struct IndexSync {
    /// Every library was read and the index replaced (titles deleted on the
    /// server are gone); otherwise only titles saved since the last sync.
    pub full: bool,
    pub titles: u32,
    /// False when the account was rebound during the sync: nothing written.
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
    let started = crate::net::now_ms();
    let (synced, full_at) = match store.sync_state(&server_id)? {
        Some((synced, full_at, bound)) if bound == account_scope => (synced, full_at),
        Some(_) => {
            return Err(Error::InvalidArgument(format!(
                "server {server_id} is bound to another account; call bind_index_accounts with this scope first"
            )))
        }
        None => {
            return Err(Error::InvalidArgument(format!(
                "server {server_id} has no index account; call bind_index_accounts first"
            )))
        }
    };
    let due = force_full || full_at.is_none_or(|t| started - t > FULL_EVERY_MS);
    let changed = match synced {
        Some(since) if !due => account.changed_since(since - OVERLAP_MS).await?,
        _ => None,
    };
    let (full, items) = match changed {
        Some(items) => (false, items),
        None => {
            let mut items = Vec::new();
            let mut seen = HashSet::new();
            for library in account.libraries().await? {
                for it in account.library_items_unfiltered(&library.id).await? {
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
    let written = store.write_index(&server_id, &account_scope, &items, started, full)?;
    crate::log::emit(
        crate::log::Level::Info,
        &format!(
            "index {server_id}: {} sync, {} titles, {} ms{}",
            if full { "full" } else { "incremental" },
            items.len(),
            crate::net::now_ms() - started,
            if written {
                ""
            } else {
                ", not written (account changed)"
            }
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
        .write_index(server_id, account, items, 1, true)
        .unwrap_or(false)
}
