//! Local index of every server's films and series (no episodes), for
//! instant search and for finding one title on every server
//! (docs/04-aggregation.md §1–§3). Lives in the same SQLite file as `Store`.
use std::collections::{HashMap, HashSet};
use std::sync::Arc;

use rusqlite::{params, OptionalExtension};

use crate::ffi::ServerAccount;
use crate::models::{ItemKind, MediaItem};
use crate::store::Store;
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

/// One title and its copies on every server, best copy first.
#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct AggregatedTitle {
    pub copies: Vec<ServerItem>,
}

fn storage(_: rusqlite::Error) -> Error {
    Error::Storage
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

/// Same title (docs/04-aggregation.md §3): TMDB, IMDb, TVDB first; ids
/// that both have and differ mean different titles; with no shared id,
/// the normalized name and year (±1).
pub fn same(a: &MediaItem, b: &MediaItem) -> bool {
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
    if normalize_title(&a.name) != normalize_title(&b.name) {
        return false;
    }
    !matches!((a.year, b.year), (Some(x), Some(y)) if (x - y).abs() > 1)
}

#[uniffi::export]
pub fn same_title(a: MediaItem, b: MediaItem) -> bool {
    same(&a, &b)
}

/// Every title that could be the same as `it` shares one of these keys.
fn match_keys(it: &MediaItem) -> Vec<String> {
    let k = kind_key(it.kind);
    let mut keys = Vec::with_capacity(4);
    if let Some(v) = id(&it.tmdb_id) {
        keys.push(format!("t{k}:{v}"));
    }
    if let Some(v) = id(&it.imdb_id) {
        keys.push(format!("i{k}:{v}"));
    }
    if let Some(v) = id(&it.tvdb_id) {
        keys.push(format!("v{k}:{v}"));
    }
    keys.push(format!("n{k}:{}", normalize_title(&it.name)));
    keys
}

/// Groups copies of the same title, keeping the input order. Only compares
/// against groups sharing a key, so thousands of results stay fast on a TV.
#[uniffi::export]
pub fn group_titles(items: Vec<ServerItem>) -> Vec<AggregatedTitle> {
    let mut groups: Vec<AggregatedTitle> = Vec::new();
    let mut by_key: HashMap<String, Vec<usize>> = HashMap::new();
    let mut seen: HashSet<(String, String)> = HashSet::new();
    for it in items {
        if !seen.insert((it.server_id.clone(), it.item.id.clone())) {
            continue;
        }
        let keys = match_keys(&it.item);
        let found = keys.iter().find_map(|k| {
            by_key
                .get(k)?
                .iter()
                .copied()
                .find(|g| groups[*g].copies.iter().any(|c| same(&c.item, &it.item)))
        });
        let g = match found {
            Some(g) => {
                groups[g].copies.push(it);
                g
            }
            None => {
                groups.push(AggregatedTitle { copies: vec![it] });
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
}

/// Newest titles across servers, each server first guaranteed
/// `ceil(limit / servers)` places so a busy server can't push the rest out.
pub fn balanced_latest(newest_first: Vec<ServerItem>, limit: usize) -> Vec<AggregatedTitle> {
    let groups = group_titles(newest_first);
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
        if count >= limit {
            break;
        }
        let n = used.entry(g.copies[0].server_id.as_str()).or_default();
        if *n < quota {
            *n += 1;
            picked[i] = true;
            count += 1;
        }
    }
    for p in picked.iter_mut() {
        if count >= limit {
            break;
        }
        if !*p {
            *p = true;
            count += 1;
        }
    }
    groups
        .into_iter()
        .zip(picked)
        .filter(|(_, p)| *p)
        .map(|(g, _)| g)
        .collect()
}

fn row_item(r: &rusqlite::Row<'_>) -> rusqlite::Result<Option<ServerItem>> {
    let json: String = r.get("json")?;
    Ok(serde_json::from_str(&json).ok().map(|item| ServerItem {
        server_id: r.get("server_id").unwrap_or_default(),
        item,
    }))
}

impl Store {
    fn index_query(
        &self,
        sql: &str,
        args: &[&dyn rusqlite::ToSql],
    ) -> Result<Vec<ServerItem>, Error> {
        let db = self.conn();
        let mut stmt = db.prepare(sql).map_err(storage)?;
        let rows = stmt.query_map(args, row_item).map_err(storage)?;
        let mut out = Vec::new();
        for r in rows {
            out.extend(r.map_err(storage)?);
        }
        Ok(out)
    }

    /// Replaces a server's whole index in one transaction, only while the
    /// account it was fetched with is still the bound one.
    pub(crate) fn replace_index(
        &self,
        server_id: &str,
        account: &str,
        items: &[MediaItem],
        now_ms: i64,
    ) -> Result<bool, Error> {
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
        tx.execute("DELETE FROM index_items WHERE server_id = ?1", [server_id])
            .map_err(storage)?;
        {
            let mut stmt = tx
                .prepare(
                    "INSERT OR REPLACE INTO index_items (server_id, item_id, kind, name, norm, initials, pinyin, year, tmdb, imdb, tvdb, added_ms, json)
                     VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13)",
                )
                .map_err(storage)?;
            for it in items
                .iter()
                .filter(|i| matches!(i.kind, ItemKind::Movie | ItemKind::Series))
            {
                // The index is shared by every viewer: no per-user progress in it.
                let stored = MediaItem {
                    user_data: None,
                    ..it.clone()
                };
                stmt.execute(params![
                    server_id,
                    it.id,
                    kind_key(it.kind),
                    it.name,
                    normalize_title(&it.name),
                    title_initials(&it.name),
                    title_pinyin(&it.name),
                    it.year,
                    id(&it.tmdb_id),
                    id(&it.imdb_id),
                    id(&it.tvdb_id),
                    it.added_ms,
                    serde_json::to_string(&stored).map_err(|_| Error::Storage)?,
                ])
                .map_err(storage)?;
            }
        }
        tx.execute(
            "UPDATE index_accounts SET synced_ms = ?2 WHERE server_id = ?1",
            params![server_id, now_ms],
        )
        .map_err(storage)?;
        tx.commit().map_err(storage)?;
        Ok(true)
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

    /// Chinese: normalized title contains the query. Latin letters: pinyin
    /// initials prefix, full pinyin or title contains it. Grouped by title.
    pub fn search_index(&self, query: String, limit: u32) -> Result<Vec<AggregatedTitle>, Error> {
        let norm = normalize_title(&query);
        if norm.is_empty() {
            return Ok(Vec::new());
        }
        let limit = i64::from(limit.clamp(1, 1000));
        let like = format!("%{norm}%");
        let rows = if norm.chars().all(|c| c.is_ascii_alphanumeric()) {
            let prefix = format!("{norm}%");
            self.index_query(
                "SELECT * FROM index_items WHERE initials LIKE ?1 OR initials LIKE ?5 OR pinyin LIKE ?2 OR norm LIKE ?2
                 ORDER BY (norm = ?3) DESC, (initials = ?3) DESC, added_ms DESC LIMIT ?4",
                &[&prefix, &like, &norm, &limit, &format!("% {norm}%")],
            )?
        } else {
            self.index_query(
                "SELECT * FROM index_items WHERE norm LIKE ?1 ORDER BY (norm = ?2) DESC, added_ms DESC LIMIT ?3",
                &[&like, &norm, &limit],
            )?
        };
        Ok(group_titles(rows))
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
        Ok(rows.into_iter().filter(|c| same(&item, &c.item)).collect())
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
        rows.sort_by_key(|r| std::cmp::Reverse(r.item.added_ms.unwrap_or(0)));
        Ok(balanced_latest(rows, limit.clamp(1, 200) as usize))
    }
}

/// Rebuilds one server's index from its libraries. All or nothing: a
/// library that can't be read completely leaves the old index in place.
/// Returns the number of titles, or None when the account changed meanwhile.
#[uniffi::export(async_runtime = "tokio")]
pub async fn sync_index(
    store: Arc<Store>,
    account: Arc<ServerAccount>,
    server_id: String,
    account_scope: String,
) -> Result<Option<u32>, Error> {
    let mut items = Vec::new();
    let mut seen = HashSet::new();
    for library in account.libraries().await? {
        for it in account.library_items(library.id).await? {
            if matches!(it.kind, ItemKind::Movie | ItemKind::Series) && seen.insert(it.id.clone()) {
                items.push(it);
            }
        }
    }
    let now = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.as_millis() as i64)
        .unwrap_or(0);
    let written = store.replace_index(&server_id, &account_scope, &items, now)?;
    Ok(written.then_some(items.len() as u32))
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
        .replace_index(server_id, account, items, 1)
        .unwrap_or(false)
}
