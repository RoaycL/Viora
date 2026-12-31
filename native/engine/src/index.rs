//! Local index of every server's films and series (no episodes), for
//! instant search and for finding one title on every server
//! (docs/04-aggregation.md §1–§3). Lives in the same SQLite file as `Store`.
use std::collections::{HashMap, HashSet};
use std::sync::Arc;

use rusqlite::{params, OptionalExtension};
use viora_core::grouping::{compare_ids, group_server_copies_with_aliases, Kind, Title};

use crate::ffi::ServerAccount;
use crate::models::{ItemKind, MediaItem};
use crate::store::{storage, Store};
use crate::title::{normalize_title, title_initials, title_pinyin};
use crate::Error;

/// Latest additions considered per server before balancing.
const LATEST_PER_SERVER: i64 = 30;

// Whole-catalog reads the UI keeps in memory (library browsing fallback,
// favorites). The index sync streams pages instead and has no such cap.
// Row counts alone do not bound long descriptions or all libraries combined.
const SNAPSHOT_LIMIT: usize = 384 * 1024 * 1024;
/// Commit a progress line every this many pages of a sync.
const PROGRESS_PAGES: u32 = 50;

impl MediaItem {
    fn heap_bytes(&self) -> usize {
        self.id.capacity()
            + self.name.capacity()
            + self.genres.capacity() * std::mem::size_of::<String>()
            + self.genres.iter().map(String::capacity).sum::<usize>()
            + [
                &self.original_title,
                &self.overview,
                &self.tmdb_id,
                &self.imdb_id,
                &self.tvdb_id,
                &self.official_rating,
                &self.primary_image_tag,
                &self.backdrop_image_tag,
                &self.series_id,
                &self.series_name,
                &self.season_id,
                &self.logo_image_tag,
            ]
            .into_iter()
            .flatten()
            .map(String::capacity)
            .sum::<usize>()
    }

    /// One title that could only be a broken or hostile response. Checked
    /// before pinyin expansion multiplies a long name.
    pub(crate) fn check_bounds(&self) -> Result<(), Error> {
        if self.name.len() > 16 * 1024 || self.id.len() > 64 * 1024 {
            return Err(catalog_too_large(
                std::mem::size_of::<Self>() + self.heap_bytes(),
            ));
        }
        Ok(())
    }

    pub(crate) fn charge_catalog(&self, bytes: &mut usize) -> Result<(), Error> {
        self.check_bounds()?;
        *bytes += std::mem::size_of::<Self>() + self.heap_bytes();
        if *bytes > SNAPSHOT_LIMIT {
            return Err(catalog_too_large(*bytes));
        }
        Ok(())
    }
}

fn catalog_too_large(bytes: usize) -> Error {
    let reason = format!("operation=catalog stage=prepare reason=catalog_too_large snapshotBytes={bytes} max={SNAPSHOT_LIMIT}");
    crate::log::emit(crate::log::Level::Warn, &reason);
    Error::InvalidResponse(reason)
}

/// Receives each validated page of a catalog read, in order. An error stops
/// the read and is returned by it.
pub(crate) type PageSink<'a> = dyn FnMut(Vec<MediaItem>) -> Result<(), Error> + Send + 'a;

/// A whole catalog in memory, bounded by [`SNAPSHOT_LIMIT`].
#[derive(Default)]
pub(crate) struct Collected {
    pub(crate) items: Vec<MediaItem>,
    bytes: usize,
}

impl Collected {
    pub(crate) fn push(&mut self, page: Vec<MediaItem>) -> Result<(), Error> {
        for item in &page {
            item.charge_catalog(&mut self.bytes)?;
        }
        self.items.extend(page);
        Ok(())
    }
}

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

/// Detail lookup follows the same provider conflict rules as search.
/// Compare names only when neither side has an ID in common to compare.
#[derive(Clone, uniffi::Record)]
pub struct TitleProbe {
    pub kind: ItemKind,
    pub name: String,
    pub original_title: Option<String>,
    pub year: Option<i32>,
    pub tmdb_id: Option<String>,
    pub imdb_id: Option<String>,
    pub tvdb_id: Option<String>,
}

impl TitleProbe {
    fn names(&self) -> [String; 2] {
        [
            normalize_title(&self.name),
            normalize_title(self.original_title.as_deref().unwrap_or_default()),
        ]
    }

    fn ids(&self) -> [Option<&str>; 3] {
        [id(&self.tmdb_id), id(&self.imdb_id), id(&self.tvdb_id)]
    }

    fn provider_filter(&self) -> String {
        ["tmdb", "imdb", "tvdb"]
            .into_iter()
            .zip(self.ids())
            .filter_map(|(provider, raw)| {
                let value = raw?;
                let digits = if provider == "imdb" {
                    value.strip_prefix("tt")?
                } else {
                    value
                };
                (digits.bytes().all(|b| b.is_ascii_digit())
                    && digits.parse::<u64>().is_ok_and(|n| n > 0))
                .then(|| format!("{provider}.{value}"))
            })
            .collect::<Vec<_>>()
            .join(",")
    }

    fn matches(&self, item: &MediaItem, names: &[String; 2]) -> bool {
        if item.kind != self.kind || !matches!(item.kind, ItemKind::Movie | ItemKind::Series) {
            return false;
        }
        if let Some(same) = compare_ids(self.ids(), item_ids(item)) {
            return same;
        }
        self.year
            .zip(item.year)
            .is_none_or(|(a, b)| a.abs_diff(b) <= 1)
            && name_match(item, names)
    }
}

pub(crate) fn item_ids(item: &MediaItem) -> [Option<&str>; 3] {
    [id(&item.tmdb_id), id(&item.imdb_id), id(&item.tvdb_id)]
}

fn name_match(item: &MediaItem, names: &[String; 2]) -> bool {
    std::iter::once(&item.name)
        .chain(&item.original_title)
        .any(|title| {
            let name = normalize_title(title);
            !name.is_empty() && names.contains(&name)
        })
}

/// Apply after merging visible local and live results. An incomplete probe
/// cannot choose between conflicting identities by server response order.
#[uniffi::export]
pub fn confirmed_copies(probe: TitleProbe, mut candidates: Vec<ServerItem>) -> Vec<ServerItem> {
    let names = probe.names();
    let mut seen = HashSet::new();
    candidates.retain(|c| {
        probe.matches(&c.item, &names) && seen.insert((c.server_id.clone(), c.item.id.clone()))
    });
    let mut known = probe.ids();
    let mut years = probe.year.map(|year| (year, year));
    let mut weak = false;
    for c in &candidates {
        let incoming = item_ids(&c.item);
        if compare_ids(known, incoming) == Some(false) {
            // Only the caller knows which local entry was explicitly opened.
            // Do not lend its position or version choices to either side.
            return Vec::new();
        }
        weak |= compare_ids(probe.ids(), incoming).is_none();
        if let Some(year) = c.item.year {
            let (min, max) = years.unwrap_or((year, year));
            years = Some((min.min(year), max.max(year)));
        }
        for (slot, value) in known.iter_mut().zip(incoming) {
            *slot = slot.or(value);
        }
    }
    if weak && years.is_some_and(|(min, max)| min.abs_diff(max) > 1) {
        candidates.retain(|c| compare_ids(probe.ids(), item_ids(&c.item)) == Some(true));
    }
    candidates
}

#[uniffi::export(async_runtime = "tokio")]
impl ServerAccount {
    /// Keep a successful term (including a valid empty result). If all
    /// attempted searches failed, the UI must be able to retry this server.
    pub async fn search_copies(&self, probe: TitleProbe) -> Result<Vec<MediaItem>, Error> {
        use tokio::time::{timeout_at, Duration, Instant};
        if !matches!(probe.kind, ItemKind::Movie | ItemKind::Series) {
            return Ok(Vec::new());
        }
        let name = probe.name.trim();
        let original = id(&probe.original_title)
            .filter(|s| *s != name)
            .unwrap_or_default();
        let deadline = Instant::now() + Duration::from_secs(8);
        let timeout = |_| Error::Timeout("operation=search_copies deadlineMs=8000".into());
        let client = timeout_at(deadline, self.copy_client())
            .await
            .map_err(timeout)?;
        let search = async |term: &str| {
            if term.is_empty() {
                return None;
            }
            Some(
                timeout_at(deadline, client.search(term, 20))
                    .await
                    .unwrap_or_else(|e| Err(timeout(e))),
            )
        };
        let (first, second) = tokio::join!(search(name), search(original));
        let mut results = match (first, second) {
            (Some(Ok(mut a)), Some(Ok(b))) => {
                a.extend(b);
                a
            }
            (Some(Ok(rows)), _) | (_, Some(Ok(rows))) => rows,
            (Some(Err(error)), _) | (_, Some(Err(error))) => return Err(error),
            (None, None) => return Ok(Vec::new()),
        };
        let names = probe.names();
        let mut seen = HashSet::new();
        results.retain(|it| probe.matches(it, &names) && seen.insert(it.id.clone()));
        results = self.kids(results);
        // Only retry a valid empty match. Share the same deadline, and do
        // not assume every Jellyfin endpoint implements Emby's ID filter.
        if results.is_empty() && Instant::now() < deadline {
            let filter = probe.provider_filter();
            if !filter.is_empty() {
                results = timeout_at(deadline, client.search_provider_ids(&filter))
                    .await
                    .map_err(timeout)??;
                seen.clear();
                results.retain(|it| {
                    it.kind == probe.kind
                        && compare_ids(probe.ids(), item_ids(it)) == Some(true)
                        && seen.insert(it.id.clone())
                });
                results = self.kids(results);
            }
        }
        Ok(results)
    }
}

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
    // Seasons and episodes need parent and sequence evidence which a title
    // key cannot provide. Keep those rows separate in a mixed search feed.
    let is_title = matches!(it.kind, ItemKind::Movie | ItemKind::Series);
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
        normalized: if is_title { norm } else { "" },
        year: it.year,
        ids: if is_title { item_ids(it) } else { [None; 3] },
    }
}

fn match_items(a: &MediaItem, b: &MediaItem, playback: bool, same_series: bool) -> bool {
    if a.kind != b.kind {
        return false;
    }
    let ids = compare_ids(item_ids(a), item_ids(b));
    if a.kind == ItemKind::Episode {
        let season = a.season_number.unwrap_or(1);
        return season >= 0
            && season == b.season_number.unwrap_or(1)
            && a.episode_number.is_some_and(|e| e > 0)
            && a.episode_number == b.episode_number
            && ids.unwrap_or(same_series);
    }
    if !matches!(a.kind, ItemKind::Movie | ItemKind::Series) {
        return false;
    }
    if let Some(same) = ids {
        return same;
    }
    let years = a.year.zip(b.year);
    if playback && !years.is_some_and(|(x, y)| x == y && (1..=9999).contains(&x))
        || years.is_some_and(|(x, y)| x.abs_diff(y) > 1)
    {
        return false;
    }
    name_match(
        b,
        &[
            normalize_title(&a.name),
            normalize_title(a.original_title.as_deref().unwrap_or_default()),
        ],
    )
}

#[uniffi::export]
pub fn same_title(a: MediaItem, b: MediaItem) -> bool {
    match_items(&a, &b, false, false)
}

/// A stricter test for automatic handover and resume. Only pass same_series
/// when the parents have been identified, never just because S/E agree.
#[uniffi::export]
pub fn same_playback_item(a: MediaItem, b: MediaItem, same_series: bool) -> bool {
    match_items(&a, &b, true, same_series)
}

/// Check an automatic local fallback within the same server and account.
/// An item ID may be reused after a library rebuild. Reject known conflicts
/// without making legacy downloads depend on complete provider metadata.
#[uniffi::export]
pub fn matches_download_item(item: MediaItem, saved: MediaItem) -> bool {
    if item.id != saved.id || compare_ids(item_ids(&item), item_ids(&saved)) == Some(false) {
        return false;
    }
    if item.kind != ItemKind::Episode && saved.kind != ItemKind::Episode {
        return true;
    }
    item.kind == saved.kind
        && id(&item.series_id)
            .zip(id(&saved.series_id))
            .is_none_or(|(a, b)| a == b)
        && item
            .season_number
            .zip(saved.season_number)
            .is_none_or(|(a, b)| a == b)
        && item
            .episode_number
            .zip(saved.episode_number)
            .is_none_or(|(a, b)| a == b)
}

/// Scope episode keys to their server and account in the caller. Per-episode
/// provider IDs do not identify a series. Empty means insufficient evidence.
#[uniffi::export]
pub fn playback_title_key(item: MediaItem) -> String {
    if item.kind == ItemKind::Episode {
        return match id(&item.series_id) {
            Some(series) => format!("episode:series:{series}"),
            None if !item.id.trim().is_empty() => format!("episode:item:{}", item.id),
            None => String::new(),
        };
    }
    if !matches!(item.kind, ItemKind::Movie | ItemKind::Series) {
        return String::new();
    }
    let kind = kind_key(item.kind);
    for (provider, value) in ["tmdb", "imdb", "tvdb"].into_iter().zip(item_ids(&item)) {
        if let Some(value) = value {
            return format!("{kind}:{provider}:{value}");
        }
    }
    let Some(year) = item.year.filter(|y| (1..=9999).contains(y)) else {
        return String::new();
    };
    for raw in std::iter::once(&item.name).chain(&item.original_title) {
        let name = normalize_title(raw);
        if !name.is_empty() {
            return format!("{kind}:year:{year}:{name}");
        }
    }
    String::new()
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
    let aliases = if keys.iter().any(|k| k.ids[0].is_none())
        && items.iter().any(|k| k.copy.item.original_title.is_some())
    {
        items
            .iter()
            .zip(&keys)
            .map(|(k, key)| {
                if matches!(key.kind, Kind::Movie | Kind::Series) {
                    if let Some(original) = &k.copy.item.original_title {
                        return normalize_title(original);
                    }
                }
                String::new()
            })
            .collect::<Vec<_>>()
    } else {
        Vec::new()
    };
    let groups = group_server_copies_with_aliases(&keys, &aliases);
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

// Keep only columns used by SQL once the JSON owns the rest of the metadata.
struct IndexRow {
    item_id: String,
    kind: ItemKind,
    name: String,
    original_norm: Option<String>,
    year: Option<i32>,
    tmdb_id: Option<String>,
    imdb_id: Option<String>,
    tvdb_id: Option<String>,
    added_ms: Option<i64>,
    json: Box<str>,
}

impl IndexRow {
    fn new(mut item: MediaItem) -> Result<Self, Error> {
        item.user_data = None; // Per-user progress is not shared across viewers.
        let json = serde_json::to_string(&item)
            .map_err(|e| Error::Storage(format!("index item to JSON: {e}")))?;
        Ok(Self {
            item_id: item.id,
            kind: item.kind,
            name: item.name,
            original_norm: id(&item.original_title)
                .map(normalize_title)
                .filter(|s| !s.is_empty()),
            year: item.year,
            tmdb_id: item.tmdb_id,
            imdb_id: item.imdb_id,
            tvdb_id: item.tvdb_id,
            added_ms: item.added_ms,
            json: json.into_boxed_str(),
        })
    }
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

    /// A separate connection for a sync's writes on file databases. In WAL
    /// mode settings, history and playback keep reading the previous snapshot
    /// meanwhile. In-memory stores (tests) write through the main connection.
    fn open_index_writer(&self) -> Result<Option<rusqlite::Connection>, Error> {
        // Hold the main mutex only to obtain the file name.
        let Some(path) = self
            .conn()
            .path()
            .filter(|p| !p.is_empty())
            .map(str::to_owned)
        else {
            return Ok(None);
        };
        let writer = rusqlite::Connection::open_with_flags(
            path,
            rusqlite::OpenFlags::SQLITE_OPEN_READ_WRITE,
        )
        .map_err(storage)?;
        writer
            .busy_timeout(std::time::Duration::from_secs(3))
            .map_err(storage)?;
        // Only this WAL writer updates a rebuildable catalog. Keep FULL on
        // the main connection (playback, settings) and on rollback journals.
        let mode: String = writer
            .query_row("PRAGMA journal_mode", [], |row| row.get(0))
            .map_err(storage)?;
        writer
            .execute_batch(if mode == "wal" {
                "PRAGMA synchronous=NORMAL; PRAGMA foreign_keys=ON;"
            } else {
                "PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON;"
            })
            .map_err(storage)?;
        Ok(Some(writer))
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
        // Immediate: it reads before it writes, and a deferred transaction
        // can't take the write lock once another connection committed (WAL
        // answers SQLITE_BUSY at once, without the busy timeout).
        let tx = db
            .transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)
            .map_err(storage)?;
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
        let mut removed = false;
        for id in known {
            if !accounts.contains_key(&id) || accounts.get(&id) != previous.get(&id) {
                Self::remove_index(&tx, &id).map_err(storage)?;
                removed = true;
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
        tx.commit().map_err(storage)?;
        drop(db);
        if removed {
            self.trim_index_wal(None);
        }
        Ok(())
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

    /// Explicit, offline maintenance. The host must check free space and pause
    /// index writers first. Never hold the foreground mutex across a rewrite.
    /// Returns the number of legacy payloads rewritten, not bytes reclaimed.
    pub fn compact_index(&self) -> Result<u64, Error> {
        let path = self
            .conn()
            .path()
            .filter(|p| !p.is_empty())
            .ok_or_else(|| {
                Error::InvalidArgument("compact_index: requires a database file".into())
            })?
            .to_owned();
        let db = rusqlite::Connection::open_with_flags(
            path,
            rusqlite::OpenFlags::SQLITE_OPEN_READ_WRITE,
        )
        .map_err(storage)?;
        db.busy_timeout(std::time::Duration::ZERO)
            .map_err(storage)?;
        let checkpoint = || {
            let busy: bool = db
                .query_row("PRAGMA main.wal_checkpoint(TRUNCATE)", [], |r| r.get(0))
                .map_err(storage)?;
            if busy {
                return Err(Error::Storage(
                    "compact_index: 数据库正在使用，请稍后重试".into(),
                ));
            }
            Ok(())
        };
        checkpoint()?;
        // JSON Merge Patch removes null keys without touching strings,
        // arrays, IDs, image tags, or other tables. Keep the write atomic.
        let rows = db
            .execute(
                r#"UPDATE index_items SET json=json_patch('{}',json)
               WHERE instr(json, '":null') AND json <> json_patch('{}',json)"#,
                [],
            )
            .map_err(|e| storage(e).context("compact_index stage=payload"))?;
        if rows != 0 {
            checkpoint()?;
        }
        db.execute_batch("VACUUM main")
            .map_err(|e| storage(e).context("compact_index stage=vacuum"))?;
        checkpoint()?;
        Ok(rows as u64)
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

    /// The caller verifies the active account's index binding. No name
    /// search or rank limit may hide the series of the playing episode.
    pub fn index_item(
        &self,
        server_id: String,
        item_id: String,
    ) -> Result<Option<MediaItem>, Error> {
        if server_id.trim().is_empty() || item_id.trim().is_empty() {
            return Err(Error::InvalidArgument(
                "index_item requires a server ID and item ID".into(),
            ));
        }
        Ok(self.index_query(
            "SELECT server_id, norm, json FROM index_items WHERE server_id = ?1 AND item_id = ?2",
            &[&server_id, &item_id],
        )?.pop().map(|r| r.copy.item))
    }

    /// Every copy of this title on any server, itself included when indexed.
    pub fn index_matches(&self, item: MediaItem) -> Result<Vec<ServerItem>, Error> {
        self.index_copies(TitleProbe {
            kind: item.kind,
            name: item.name,
            original_title: item.original_title,
            year: item.year,
            tmdb_id: item.tmdb_id,
            imdb_id: item.imdb_id,
            tvdb_id: item.tvdb_id,
        })
    }

    /// Same matching rule for existing index rows and live results.
    pub fn index_copies(&self, probe: TitleProbe) -> Result<Vec<ServerItem>, Error> {
        let names = probe.names();
        let rows = self.index_query(
            "SELECT server_id, norm, json FROM index_items WHERE kind = ?1 AND
                (tmdb = ?2 OR imdb = ?3 OR tvdb = ?4 OR norm IN (?5, ?6) OR original_norm IN (?5, ?6))",
            &[&kind_key(probe.kind), &id(&probe.tmdb_id), &id(&probe.imdb_id), &id(&probe.tvdb_id),
              &(!names[0].is_empty()).then_some(&names[0]), &(!names[1].is_empty()).then_some(&names[1])],
        )?;
        Ok(rows
            .into_iter()
            .map(|row| row.copy)
            .filter(|c| probe.matches(&c.item, &names))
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
             ((tmdb = ?2 AND (?3 IS NULL OR imdb IS NULL OR imdb = ?3))
                  OR (imdb = ?3 AND (tmdb IS NULL OR ?2 = '')))",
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

/// Older builds wrote every absent optional field as null. Don't rewrite a
/// whole library on upgrade just to change its encoding.
fn same_json(previous: &str, json: &str) -> bool {
    previous == json
        || (previous.contains("\":null")
            && serde_json::from_str::<MediaItem>(previous)
                .and_then(|v| serde_json::to_string(&v))
                .is_ok_and(|compact| compact == json))
}

/// Writes one server's catalog a page at a time, so a sync holds one page
/// in memory however large the library is (as the Flutter app did). Each
/// page commits on its own under the sync ticket: a newer sync or an account
/// rebind stops this one at its next page. Titles the server no longer lists
/// are deleted only after every library was read completely, so a failed
/// read keeps every old title (plus the new ones written so far).
struct IndexWriter<'a> {
    store: &'a Store,
    server_id: &'a str,
    sync_id: i64,
    writer: Option<rusqlite::Connection>,
    /// Item ids read so far: drops a title listed by two libraries, and
    /// tells a full sync what to keep.
    seen: HashSet<Box<str>>,
    titles: u32,
    written: usize,
    pages: u32,
    superseded: bool,
    timer: std::time::Instant,
}

impl<'a> IndexWriter<'a> {
    fn new(store: &'a Store, server_id: &'a str, sync_id: i64) -> Result<Self, Error> {
        Ok(Self {
            store,
            server_id,
            sync_id,
            writer: store.open_index_writer()?,
            seen: HashSet::new(),
            titles: 0,
            written: 0,
            pages: 0,
            superseded: false,
            timer: std::time::Instant::now(),
        })
    }

    fn with_db<R>(&mut self, f: impl FnOnce(&mut rusqlite::Connection) -> R) -> R {
        match &mut self.writer {
            Some(db) => f(db),
            None => f(&mut self.store.conn()),
        }
    }

    fn live(db: &rusqlite::Connection, server_id: &str, sync_id: i64) -> rusqlite::Result<bool> {
        db.query_row(
            "SELECT EXISTS(SELECT 1 FROM index_accounts WHERE server_id = ?1 AND sync_id = ?2)",
            params![server_id, sync_id],
            |r| r.get(0),
        )
    }

    fn superseded(&mut self) -> Error {
        self.superseded = true;
        Error::Cancelled("sync_index superseded".into())
    }

    /// Stage only rows that differ; transliteration is costly for polyphones,
    /// so it runs outside the write transaction and only for those rows.
    fn page(&mut self, items: Vec<MediaItem>) -> Result<(), Error> {
        if self.superseded {
            return Err(self.superseded());
        }
        let mut rows = Vec::with_capacity(items.len());
        for item in items {
            if !matches!(item.kind, ItemKind::Movie | ItemKind::Series) {
                continue;
            }
            // Providers already checked titles against `check_bounds`.
            if !self.seen.insert(item.id.as_str().into()) {
                continue;
            }
            let row = IndexRow::new(item)?;
            if row.json.len() > 16 * 1024 * 1024 {
                return Err(catalog_too_large(row.json.len()));
            }
            rows.push(row);
        }
        self.titles += rows.len() as u32;
        let (server_id, sync_id) = (self.server_id, self.sync_id);
        let live = self
            .with_db(|db| -> rusqlite::Result<bool> {
                if !Self::live(db, server_id, sync_id)? {
                    return Ok(false);
                }
                let mut stmt = db.prepare_cached(
                    "SELECT json FROM index_items WHERE server_id = ?1 AND item_id = ?2",
                )?;
                for row in &mut rows {
                    let mut found = stmt.query(params![server_id, row.item_id])?;
                    if let Some(previous) = found.next()? {
                        if same_json(previous.get_ref(0)?.as_str()?, &row.json) {
                            row.json = Box::default();
                        }
                    }
                }
                Ok(true)
            })
            .map_err(storage)?;
        if !live {
            return Err(self.superseded());
        }
        rows.retain(|r| !r.json.is_empty());
        let changes: Vec<_> = rows
            .into_iter()
            .map(|row| {
                let norm = normalize_title(&row.name);
                let initials = title_initials(&row.name);
                let pinyin = title_pinyin(&row.name);
                (row, norm, initials, pinyin)
            })
            .collect();
        let written = self
            .with_db(|db| -> rusqlite::Result<Option<usize>> {
                let tx = db.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
                if !Self::live(&tx, server_id, sync_id)? {
                    return Ok(None);
                }
                let mut written = 0;
                {
                    let mut stmt = tx.prepare_cached(
                        "INSERT INTO index_items (server_id,item_id,kind,name,norm,initials,pinyin,year,tmdb,imdb,tvdb,added_ms,json,original_norm)
                         VALUES (?1,?2,?3,?4,?5,?6,?7,?8,?9,?10,?11,?12,?13,?14)
                         ON CONFLICT(server_id,item_id) DO UPDATE SET
                           kind=excluded.kind, name=excluded.name, norm=excluded.norm, original_norm=excluded.original_norm,
                           initials=excluded.initials, pinyin=excluded.pinyin, year=excluded.year,
                           tmdb=excluded.tmdb, imdb=excluded.imdb, tvdb=excluded.tvdb,
                           added_ms=excluded.added_ms, json=excluded.json
                         WHERE index_items.json <> excluded.json",
                    )?;
                    for (it, norm, initials, pinyin) in &changes {
                        written += stmt.execute(params![
                            server_id,
                            it.item_id,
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
                            it.json.as_ref(),
                            it.original_norm,
                        ])?;
                    }
                }
                tx.commit()?;
                Store::trim_wal(db, Some(sync_id));
                Ok(Some(written))
            })
            .map_err(storage)?;
        let Some(written) = written else {
            return Err(self.superseded());
        };
        self.written += written;
        self.pages += 1;
        if self.pages.is_multiple_of(PROGRESS_PAGES) {
            crate::log::emit(crate::log::Level::Info, &format!(
                "operation=sync_index syncId={sync_id:x} stage=page pages={} titles={} writtenRows={} elapsedMs={}",
                self.pages, self.titles, self.written, self.timer.elapsed().as_millis()
            ));
        }
        Ok(())
    }

    /// Publish the sync: delete what a complete full read no longer listed,
    /// then record the time. None when a newer sync took over.
    fn finish(&mut self, now_ms: i64, full: bool) -> Result<Option<(usize, usize)>, Error> {
        if self.superseded {
            return Ok(None);
        }
        let (server_id, sync_id) = (self.server_id, self.sync_id);
        let seen = std::mem::take(&mut self.seen);
        let removed = if full {
            // Only ids: the primary key index covers this without reading JSON.
            self.with_db(|db| -> rusqlite::Result<Vec<String>> {
                let mut stmt =
                    db.prepare("SELECT item_id FROM index_items WHERE server_id = ?1")?;
                let mut rows = stmt.query([server_id])?;
                let mut removed = Vec::new();
                while let Some(row) = rows.next()? {
                    let key = row.get_ref(0)?.as_str()?;
                    if !seen.contains(key) {
                        removed.push(key.to_owned());
                    }
                }
                Ok(removed)
            })
            .map_err(storage)?
        } else {
            Vec::new()
        };
        drop(seen);
        let mut deleted = 0;
        // Small transactions keep the WAL short when a whole library left.
        for chunk in removed.chunks(2000) {
            let done = self
                .with_db(|db| -> rusqlite::Result<Option<usize>> {
                    let tx =
                        db.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
                    if !Self::live(&tx, server_id, sync_id)? {
                        return Ok(None);
                    }
                    let mut n = 0;
                    {
                        let mut delete = tx.prepare_cached(
                            "DELETE FROM index_items WHERE server_id = ?1 AND item_id = ?2",
                        )?;
                        for key in chunk {
                            n += delete.execute(params![server_id, key])?;
                        }
                    }
                    tx.commit()?;
                    Store::trim_wal(db, Some(sync_id));
                    Ok(Some(n))
                })
                .map_err(storage)?;
            match done {
                Some(n) => deleted += n,
                None => return Ok(None),
            }
        }
        let changed = self
            .with_db(|db| {
                let changed = db.execute(
                    "UPDATE index_accounts SET synced_ms = ?3, full_ms = CASE WHEN ?4 THEN ?3 ELSE full_ms END,
                     sync_id = NULL WHERE server_id = ?1 AND sync_id = ?2",
                    params![server_id, sync_id, now_ms, full],
                );
                Store::trim_wal(db, Some(sync_id));
                changed
            })
            .map_err(storage)?;
        Ok((changed > 0).then_some((self.written, deleted)))
    }
}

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
/// page by page. Titles the server no longer lists are removed only when
/// every library was read completely; a failed read keeps the old titles.
/// Otherwise one request for what changed since the last sync.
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
    let failure = |id: Option<i64>, stage: &str, e: &Error| {
        let id = id.map_or_else(|| "pending".into(), |v| format!("{v:x}"));
        crate::log::emit(crate::log::Level::Warn, &format!(
            "operation=sync_index syncId={id} stage={stage} elapsedMs={} outcome=failed errorCode={}",
            timer.elapsed().as_millis(), e.code()
        ));
    };
    let client = account
        .index_client(&server_id, &account_scope)
        .await
        .inspect_err(|e| failure(None, "owner", e))?;
    let started = crate::net::now_ms();
    let (synced, full_at, sync_id) = store
        .begin_sync(&server_id, &account_scope)
        .inspect_err(|e| failure(None, "begin", e))?;
    let failed = |stage: &str, e: &Error| failure(Some(sync_id), stage, e);
    let due = force_full
        || full_at.is_none_or(|t| t > started || started.saturating_sub(t) > FULL_EVERY_MS);
    let mut writer =
        IndexWriter::new(&store, &server_id, sync_id).inspect_err(|e| failed("begin", e))?;
    let read = crate::index_gate::syncing(async {
        let mut sink = |page: Vec<MediaItem>| writer.page(page);
        if let Some(since) = synced.filter(|s| !due && (0..=started).contains(s)) {
            if client
                .stream_changed_since(since - OVERLAP_MS, &mut sink)
                .await
                .map_err(|e| ("changes", e))?
            {
                return Ok(false);
            }
        }
        let libraries = client.libraries().await.map_err(|e| ("libraries", e))?;
        for library in libraries {
            client
                .stream_library(&library, &mut sink)
                .await
                .map_err(|e| ("items", e))?;
        }
        Ok::<_, (&str, Error)>(true)
    })
    .await;
    drop(client);
    let full = match read {
        Ok(full) => full,
        Err(_) if writer.superseded => due,
        Err((stage, e)) => {
            failed(stage, &e);
            return Err(e);
        }
    };
    let result = writer
        .finish(started, full)
        .inspect_err(|e| failed("commit", e))?;
    let written = result.is_some();
    let (updates, deleted) = result.unwrap_or_default();
    crate::log::emit(
        if written { crate::log::Level::Info } else { crate::log::Level::Warn },
        &format!(
            "operation=sync_index syncId={sync_id:x} stage=commit full={full} titles={} pages={} writtenRows={updates} deletedRows={deleted} elapsedMs={} outcome={}",
            writer.titles, writer.pages, timer.elapsed().as_millis(), if written { "written" } else { "superseded" },
        ),
    );
    Ok(IndexSync {
        full,
        titles: writer.titles,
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
            let mut writer = IndexWriter::new(store, server_id, sync_id)?;
            writer.page(items.to_vec())?;
            writer.finish(1, true).map(|r| r.is_some())
        })
        .unwrap_or(false)
}

#[cfg(test)]
mod budget_tests {
    use super::*;

    fn movie(id: &str) -> MediaItem {
        serde_json::from_value(serde_json::json!({
            "id":id, "name":"Movie", "kind": ItemKind::Movie, "genres":[]
        }))
        .unwrap()
    }

    #[test]
    fn a_reused_library_id_does_not_select_a_conflicting_download() {
        let mut episode = movie("1");
        episode.kind = ItemKind::Episode;
        episode.series_id = Some("show".into());
        episode.season_number = Some(2);
        episode.episode_number = Some(3);
        episode.tmdb_id = Some("54".into());
        episode.tvdb_id = Some("71".into());
        let matches = |copy| matches_download_item(episode.clone(), copy);
        assert!(!matches(movie("1")));
        let mut old = episode.clone();
        old.season_number = None;
        assert!(matches(old.clone()));
        old.episode_number = Some(4);
        assert!(!matches(old.clone()));
        old.episode_number = None;
        old.tvdb_id = Some("72".into());
        assert!(!matches(old.clone()));
        old.tvdb_id = None;
        old.series_id = Some("other".into());
        assert!(!matches(old));
    }

    fn ids(store: &Store) -> Vec<String> {
        let db = store.conn();
        let mut stmt = db
            .prepare("SELECT item_id FROM index_items ORDER BY item_id")
            .unwrap();
        let rows = stmt.query_map([], |r| r.get(0)).unwrap();
        rows.collect::<Result<_, _>>().unwrap()
    }

    #[test]
    fn pages_commit_as_they_arrive_and_only_a_finished_full_read_deletes() {
        let path = std::env::temp_dir().join(format!("catalog-{}.db", crate::net::random_hex(8)));
        let store = Store::open(path.to_string_lossy().into()).unwrap();
        store
            .bind_index_accounts([("s".into(), "a".into())].into())
            .unwrap();
        let ticket = || store.begin_sync("s", "a").unwrap().2;
        assert!(replace_for_test(
            &store,
            "s",
            "a",
            &[movie("old"), movie("kept")]
        ));

        // A read that fails after its first page: new titles stay, nothing is
        // deleted and the last full sync time is unchanged.
        let mut writer = IndexWriter::new(&store, "s", ticket()).unwrap();
        writer.page(vec![movie("kept"), movie("new")]).unwrap();
        assert_eq!(writer.written, 1, "an unchanged row is not rewritten");
        drop(writer);
        assert_eq!(ids(&store), ["kept", "new", "old"]);
        assert_eq!(store.index_synced_at("s".into()).unwrap(), Some(1));

        // Pages from two libraries listing the same title count it once.
        let mut writer = IndexWriter::new(&store, "s", ticket()).unwrap();
        writer.page(vec![movie("kept")]).unwrap();
        writer.page(vec![movie("kept"), movie("new")]).unwrap();
        assert_eq!(writer.titles, 2);
        assert_eq!(writer.finish(5, true).unwrap(), Some((0, 1)));
        assert_eq!(ids(&store), ["kept", "new"]);
        assert_eq!(store.index_synced_at("s".into()).unwrap(), Some(5));
        drop(store);
        for suffix in ["", "-wal", "-shm"] {
            let _ = std::fs::remove_file(format!("{}{suffix}", path.display()));
        }
    }

    #[test]
    fn a_newer_sync_stops_the_older_one_at_its_next_page() {
        let store = Store::in_memory().unwrap();
        store
            .bind_index_accounts([("s".into(), "a".into())].into())
            .unwrap();
        let first = store.begin_sync("s", "a").unwrap().2;
        let mut old = IndexWriter::new(&store, "s", first).unwrap();
        old.page(vec![movie("1")]).unwrap();
        let mut newer =
            IndexWriter::new(&store, "s", store.begin_sync("s", "a").unwrap().2).unwrap();
        assert!(matches!(
            old.page(vec![movie("2")]),
            Err(Error::Cancelled(_))
        ));
        assert_eq!(old.finish(2, true).unwrap(), None);
        newer.page(vec![movie("3")]).unwrap();
        assert_eq!(newer.finish(3, true).unwrap(), Some((1, 1)));
        assert_eq!(ids(&store), ["3"]);
    }

    #[test]
    fn catalog_byte_limit_counts_descriptions_and_rejects_long_titles_before_expansion() {
        let mut item = movie("k");
        item.overview = Some("x".repeat(2048));
        let mut bytes = SNAPSHOT_LIMIT - 1024;
        assert!(item.charge_catalog(&mut bytes).is_err());
        item.name = "长".repeat(16 * 1024);
        assert!(item.charge_catalog(&mut 0).is_err());
    }
}
