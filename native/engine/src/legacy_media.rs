//! Read the final Viora 0.17 offline catalogue and season marks without
//! modifying the originals. Hosts provide trusted locations, never paths
//! discovered in the index, and call this on an I/O worker after importing servers.
use std::collections::HashSet;
use std::fs;
use std::io::Read;
use std::path::Path;

use rusqlite::{params, Connection, OptionalExtension, TransactionBehavior};
use serde_json::{json, Value};
use viora_core::grouping::compare_ids;

use crate::index::item_ids;
use crate::models::{
    ItemKind, MediaItem, MediaSource, MediaStream, ServerKind, StreamKind, UserData, VideoRange,
};
use crate::store::{account_scope, storage, Store};
use crate::title::normalize_title;
use crate::Error;

const IMPORTED: &str = "stable.localMedia.v1";
const MARKS: &str = "player.manualSegments";

fn read(path: &str) -> Result<Option<String>, Error> {
    const MAX: u64 = 32 << 20;
    let file = match fs::File::open(path) {
        Ok(f) => f,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(None),
        Err(e) => return Err(Error::Storage(format!("legacy media: open {:?}", e.kind()))),
    };
    let mut raw = String::new();
    file.take(MAX + 1)
        .read_to_string(&mut raw)
        .map_err(|e| Error::Storage(format!("legacy media: read {:?}", e.kind())))?;
    if raw.len() as u64 > MAX {
        return Err(Error::InvalidResponse(
            "legacy media index exceeds 32 MiB".into(),
        ));
    }
    Ok(Some(raw))
}

fn owner(db: &Connection, server: &str) -> Result<Option<String>, Error> {
    db.query_row(
        "SELECT kind, username, user_id FROM servers WHERE id=?1 AND length(trim(user_id))>0",
        [server],
        |r| {
            Ok(account_scope(
                server.to_owned(),
                ServerKind::from_key(&r.get::<_, String>(0)?),
                r.get(1)?,
                r.get(2)?,
            ))
        },
    )
    .optional()
    .map_err(storage)
}

#[derive(Clone, Debug, Default, PartialEq, uniffi::Record)]
pub struct SegmentMark {
    pub intro_start_ms: Option<i64>,
    pub intro_end_ms: Option<i64>,
    pub credits_from_end_ms: Option<i64>,
}

fn marks(db: &Connection) -> Result<serde_json::Map<String, Value>, Error> {
    Ok(Store::read_setting(db, MARKS.into())?
        .and_then(|raw| serde_json::from_str(&raw).ok())
        .unwrap_or_default())
}

// The online databases identify a series by its parent, never by an
// episode's provider IDs. The parent must belong to the active login.
fn mark_title(
    db: &Connection,
    server: &str,
    account: Option<&str>,
    item: MediaItem,
) -> Result<Option<MediaItem>, Error> {
    if item.kind == ItemKind::Movie {
        return Ok(Some(item));
    }
    let (ItemKind::Episode, Some(series), Some(account)) = (item.kind, item.series_id, account)
    else {
        return Ok(None);
    };
    let raw: Option<String> = db
        .query_row(
            "SELECT i.json FROM index_items i JOIN index_accounts a USING (server_id)
         WHERE i.server_id=?1 AND i.item_id=?2 AND a.account=?3 AND i.kind='series'",
            params![server, series, account],
            |r| r.get(0),
        )
        .optional()
        .map_err(storage)?;
    let Some(raw) = raw else { return Ok(None) };
    let title: MediaItem = serde_json::from_str(&raw)
        .map_err(|_| Error::Storage("legacy mark: invalid series metadata".into()))?;
    Ok((title.kind == ItemKind::Series && title.id == series).then_some(title))
}

fn work_key(title: &MediaItem, season: &str) -> Option<String> {
    let kind = match title.kind {
        ItemKind::Movie => "movie",
        ItemKind::Series => "series",
        _ => return None,
    };
    for (provider, id) in ["tmdb", "imdb", "tvdb"].into_iter().zip(item_ids(title)) {
        if let Some(id) = id {
            return Some(format!("{provider}:{kind}:{id}{season}"));
        }
    }
    let year = title.year.map(|n| n.to_string()).unwrap_or_default();
    let name = normalize_title(&title.name);
    (!name.is_empty()).then(|| format!("title:{kind}:{name}:{year}{season}"))
}

struct MarkKeys {
    keys: Vec<String>,
    ids: [Option<String>; 3],
}

// Read the old per-server key until the first edit. Name-only marks have
// no owner or reliable identity, so leave them stored but never auto-apply
// them to a remake. An edit with no parent ID stays in the current account.
fn mark_keys(
    db: &Connection,
    server: &str,
    item: MediaItem,
    all: &serde_json::Map<String, Value>,
) -> Result<MarkKeys, Error> {
    let account = owner(db, server)?;
    let episode = item.kind == ItemKind::Episode;
    let series = item.series_id.as_deref().filter(|s| !s.trim().is_empty());
    let season = if episode {
        item.season_number.filter(|s| *s >= 0)
    } else {
        None
    };
    let suffix = season.map(|s| format!("#s{s}")).unwrap_or_default();
    let (kind, id) = if episode && season.is_some() && series.is_some() {
        ("series", series.unwrap_or_default())
    } else if episode {
        ("episode", item.id.as_str())
    } else {
        ("movie", item.id.as_str())
    };
    let local = format!("local:{}", json!([server, account, kind, id, season]));
    let old = format!("{server}/{id}{suffix}");
    let title = mark_title(db, server, account.as_deref(), item)?;
    let mut ids = title
        .as_ref()
        .map(item_ids)
        .unwrap_or_default()
        .map(|id| id.map(str::to_owned));
    let mut keys = Vec::new();
    if (!episode || kind == "series") && ids.iter().any(Option::is_some) {
        if let Some(key) = title.as_ref().and_then(|title| work_key(title, &suffix)) {
            keys.push(key);
        }
    }
    keys.push(local);
    if kind != "episode" {
        keys.push(old);
    }
    // A common TMDB key cannot override evidence of a different IMDb or
    // TVDB identity. Keep the conflicting mark intact on save and clear.
    keys.retain(|key| {
        let Some(stored) = all.get(key).and_then(|m| m["providerIds"].as_array()) else {
            return true;
        };
        let known = std::array::from_fn(|i| stored.get(i).and_then(Value::as_str));
        if compare_ids(ids.each_ref().map(|s| s.as_deref()), known) == Some(false) {
            return false;
        }
        for (slot, value) in ids.iter_mut().zip(known) {
            if slot.is_none() {
                *slot = value.map(str::to_owned);
            }
        }
        true
    });
    Ok(MarkKeys { keys, ids })
}

#[uniffi::export]
impl Store {
    pub fn legacy_mark_key(
        &self,
        server_id: String,
        item: MediaItem,
    ) -> Result<Option<String>, Error> {
        let db = self.conn();
        let account = owner(&db, &server_id)?;
        let season = if item.kind == ItemKind::Episode {
            format!("#s{}", item.season_number.unwrap_or(0))
        } else {
            String::new()
        };
        let title = mark_title(&db, &server_id, account.as_deref(), item)?;
        Ok(title.as_ref().and_then(|title| work_key(title, &season)))
    }

    pub fn segment_mark(&self, server_id: String, item: MediaItem) -> Result<SegmentMark, Error> {
        let db = self.conn();
        let all = marks(&db)?;
        let MarkKeys { keys, .. } = mark_keys(&db, &server_id, item, &all)?;
        let Some(mark) = keys
            .iter()
            .find_map(|k| all.get(k).filter(|v| v.is_object()))
        else {
            return Ok(SegmentMark::default());
        };
        Ok(SegmentMark {
            intro_start_ms: mark["introStart"].as_i64(),
            intro_end_ms: mark["introEnd"].as_i64(),
            credits_from_end_ms: mark["creditsFromEnd"].as_i64(),
        })
    }

    pub fn save_segment_mark(
        &self,
        server_id: String,
        item: MediaItem,
        mark: SegmentMark,
    ) -> Result<(), Error> {
        let mut db = self.conn();
        let tx = db
            .transaction_with_behavior(TransactionBehavior::Immediate)
            .map_err(storage)?;
        let mut all = marks(&tx)?;
        let MarkKeys { keys, ids } = mark_keys(&tx, &server_id, item, &all)?;
        for key in &keys {
            all.remove(key);
        }
        // A start alone is a valid in-progress edit.
        if mark != SegmentMark::default() {
            all.insert(
                keys.first().ok_or_else(|| Error::InvalidArgument("item identity conflicts with stored mark".into()))?.clone(),
                json!({"introStart":mark.intro_start_ms,
                "introEnd":mark.intro_end_ms,"creditsFromEnd":mark.credits_from_end_ms,"providerIds":ids}),
            );
        }
        Store::write_setting(&tx, MARKS.into(), Some(Value::Object(all).to_string()))?;
        tx.commit().map_err(storage)
    }

    pub fn segment_mark_count(&self) -> Result<i32, Error> {
        Ok(marks(&self.conn())?.len() as i32)
    }

    pub fn clear_segment_marks(&self) -> Result<(), Error> {
        self.set_setting(MARKS.into(), None)
    }

    pub fn import_legacy_media(
        &self,
        prefs_path: String,
        index_path: String,
        roots: Vec<String>,
    ) -> Result<Option<String>, Error> {
        if self.setting(IMPORTED.into())?.is_some() {
            return Ok(None);
        }
        let prefs = read(&prefs_path)?;
        let index = read(&index_path)?;
        if prefs.is_none() && index.is_none() {
            return Ok(None);
        }
        let invalid =
            |name: &str| Error::InvalidResponse(format!("legacy media: malformed {name}"));
        let marks = match prefs {
            Some(raw) => crate::legacy::read_prefs(&raw)
                .ok_or_else(|| invalid("preferences"))?
                .remove("viora.manualSegments.v1")
                .map(|s| serde_json::from_str::<serde_json::Map<String, Value>>(&s))
                .transpose()
                .map_err(|_| invalid("manual marks"))?
                .unwrap_or_default(),
            None => Default::default(),
        };
        let entries = index
            .map(|raw| serde_json::from_str::<Vec<Value>>(raw.trim_start_matches('\u{feff}')))
            .transpose()
            .map_err(|_| invalid("downloads.json"))?
            .unwrap_or_default();
        let mut skipped = entries.len();
        // Do all external filesystem I/O before acquiring the SQLite writer.
        let mut downloads = Vec::new();
        for candidate in entries.iter().filter_map(|row| download(row, &roots)) {
            if candidate.file_matches()? {
                downloads.push(candidate);
            }
        }
        let mut db = self.conn();
        let tx = db
            .transaction_with_behavior(TransactionBehavior::Immediate)
            .map_err(storage)?;
        if tx
            .execute(
                "INSERT OR IGNORE INTO settings (key,value) VALUES (?1,'1')",
                [IMPORTED],
            )
            .map_err(storage)?
            == 0
        {
            return Ok(None);
        }
        let mut added = 0;
        let mut paths = {
            let mut q = tx.prepare("SELECT path FROM downloads").map_err(storage)?;
            let rows = q
                .query_map([], |r| Ok(r.get::<_, String>(0)?.to_lowercase()))
                .map_err(storage)?;
            rows.collect::<Result<HashSet<_>, _>>().map_err(storage)?
        };
        for d in downloads {
            if owner(&tx, &d.server_id)?.as_ref() != Some(&d.account)
                || !paths.insert(d.path.to_lowercase())
            {
                continue;
            }
            added += tx.execute(
                "INSERT OR IGNORE INTO downloads (id, server_id, account, item, source, path, state,
                 received, total, position_ms, played, progress_ms, added_ms)
                 VALUES (?1,?2,?3,?4,?5,?6,'done',?7,?7,?8,?9,?10,?11)",
                params![d.id,d.server_id,d.account,d.item,d.source,d.path,d.size,d.position,d.played,d.progress,d.added],
            ).map_err(storage)?;
        }
        skipped -= added;
        let mut count = 0;
        if !marks.is_empty() {
            let mut all = tx
                .query_row("SELECT value FROM settings WHERE key=?1", [MARKS], |r| {
                    r.get::<_, String>(0)
                })
                .optional()
                .map_err(storage)?
                .map(|s| serde_json::from_str::<serde_json::Map<String, Value>>(&s))
                .transpose()
                .map_err(|_| invalid("native marks"))?
                .unwrap_or_default();
            for (key, value) in marks {
                let end = value["introEnd"].as_i64().filter(|n| *n > 0);
                let start = value["introStart"]
                    .as_i64()
                    .filter(|n| *n >= 0 && end.is_some_and(|e| *n < e));
                let tail = value["creditsFromEnd"].as_i64().filter(|n| *n > 0);
                if key.contains('/')
                    || !matches!(
                        key.split(':').next(),
                        Some("title" | "tmdb" | "imdb" | "tvdb")
                    )
                    || (end.is_none() && tail.is_none())
                {
                    skipped += 1;
                    continue;
                }
                if !all.contains_key(&key) {
                    all.insert(
                        key,
                        json!({"introStart":start,"introEnd":end,"creditsFromEnd":tail}),
                    );
                    count += 1;
                }
            }
            if count > 0 {
                tx.execute(
                    "INSERT OR REPLACE INTO settings (key,value) VALUES (?1,?2)",
                    params![MARKS, Value::Object(all).to_string()],
                )
                .map_err(storage)?;
            }
        }
        tx.commit().map_err(storage)?;
        drop(db);
        if added > 0 {
            let queue = self
                .downloads
                .lock()
                .unwrap_or_else(|e| e.into_inner())
                .upgrade();
            if let Some(queue) = queue {
                queue.notify();
            }
        }
        if count + added + skipped == 0 {
            return Ok(None);
        }
        let mut msg = format!("已导入旧版手动标记 {count} 条、离线下载 {added} 个");
        if skipped > 0 {
            msg.push_str(&format!(
                "。跳过 {skipped} 条重复、未完成或无法核实的记录，原文件保留"
            ));
        }
        Ok(Some(msg))
    }
}

struct Offline {
    id: String,
    server_id: String,
    account: String,
    item: String,
    source: String,
    path: String,
    size: i64,
    position: i64,
    played: bool,
    progress: Option<i64>,
    added: i64,
}

impl Offline {
    // Only treat a missing entry as deleted if its parent is accessible. An offline
    // volume must leave the one-time import uncommitted so the next launch can retry.
    fn file_matches(&self) -> Result<bool, Error> {
        let file = Path::new(&self.path);
        let Some(dir) = file.parent() else {
            return Ok(false);
        };
        let metadata = |path: &Path| match fs::symlink_metadata(path) {
            Ok(meta) => Ok(Some(meta)),
            Err(e)
                if e.kind() == std::io::ErrorKind::NotFound
                    && path.parent().is_some_and(Path::is_dir) =>
            {
                Ok(None)
            }
            Err(e) => Err(Error::Storage(format!(
                "legacy media: metadata {:?}",
                e.kind()
            ))),
        };
        if !metadata(dir)?.is_some_and(|m| m.is_dir()) {
            return Ok(false);
        }
        Ok(metadata(file)?.is_some_and(|m| m.is_file() && m.len() == self.size as u64))
    }
}

fn text(s: &Value) -> Option<String> {
    s.as_str()
        .filter(|s| !s.trim().is_empty())
        .map(str::to_owned)
}

fn int(s: &Value) -> Option<i32> {
    s.as_i64()?.try_into().ok()
}

fn stream(s: &Value) -> Option<MediaStream> {
    Some(MediaStream {
        index: int(&s["index"])?,
        guid: None,
        kind: match s["type"].as_str()?.to_ascii_lowercase().as_str() {
            "audio" => StreamKind::Audio,
            "video" => StreamKind::Video,
            "subtitle" => StreamKind::Subtitle,
            _ => StreamKind::Other,
        },
        codec: text(&s["codec"]),
        language: text(&s["language"]),
        title: text(&s["title"]),
        is_default: s["default"] == true,
        is_external: false,
        width: int(&s["width"]),
        height: int(&s["height"]),
        channels: int(&s["channels"]),
        bit_depth: int(&s["bitDepth"]),
        frame_rate: s["frameRate"].as_f64(),
        range: match s["range"].as_str() {
            Some("hdr10") => VideoRange::Hdr10,
            Some("hdr10Plus") => VideoRange::Hdr10Plus,
            Some("hlg") => VideoRange::Hlg,
            Some("dolbyVision") => VideoRange::DolbyVision,
            _ => VideoRange::Sdr,
        },
        delivery_url: None,
    })
}

// Reconstruct only fields used by offline playback. Never copy an old error,
// network address, subtitle delivery URL or an unknown JSON field into SQLite.
fn download(row: &Value, roots: &[String]) -> Option<Offline> {
    if row["state"] != "done" {
        return None;
    }
    let server_id = text(&row["server"])?;
    let account = text(&row["account"])?;
    let it = &row["item"];
    let src = &row["source"];
    let id = text(&it["id"])?;
    let version = text(&src["id"])?;
    if it["s"] != server_id || src["server"] != server_id || src["item"] != id {
        return None;
    }
    let path = text(&row["path"])?;
    let file = Path::new(&path);
    let dir = file.parent()?;
    if !file.is_absolute() || !roots.iter().any(|root| Path::new(root) == dir) {
        return None;
    }
    let name = file.file_name()?.to_str()?;
    let (stem, ext) = name.rsplit_once('.')?;
    if name.contains(['\\', ':'])
        || ext.len() > 16
        || ext.is_empty()
        || !ext.bytes().all(|b| b.is_ascii_alphanumeric())
        || ext.eq_ignore_ascii_case("part")
    {
        return None;
    }
    let base = stem
        .rsplit_once(" (")
        .filter(|(_, suffix)| {
            suffix
                .strip_suffix(')')
                .and_then(|n| n.parse::<u32>().ok())
                .is_some_and(|n| n >= 2)
        })
        .map_or(stem, |(base, _)| base);
    if !base.ends_with(&format!(" [{id}]")) {
        return None;
    }
    let size = row["received"].as_i64()?;
    if size <= 0 || row["total"].as_i64() != Some(size) {
        return None;
    }
    let runtime = src["duration"]
        .as_i64()
        .or_else(|| it["rt"].as_i64())
        .filter(|n| *n > 0);
    let position = row["pos"]
        .as_i64()
        .unwrap_or(0)
        .clamp(0, runtime.unwrap_or(i64::MAX));
    let played = row["played"] == true;
    let progress = row["progressAt"].as_i64();
    let item = MediaItem {
        id: id.clone(),
        name: text(&it["n"])?,
        original_title: text(&it["o"]),
        kind: match it["k"].as_i64()? {
            0 => ItemKind::Movie,
            3 => ItemKind::Episode,
            _ => return None,
        },
        year: int(&it["y"]),
        genres: it["g"]
            .as_array()
            .into_iter()
            .flatten()
            .filter_map(text)
            .collect(),
        overview: text(&it["ov"]),
        tmdb_id: text(&it["t"]),
        imdb_id: text(&it["i"]),
        tvdb_id: text(&it["v"]),
        added_ms: it["d"].as_i64(),
        runtime_ms: runtime,
        community_rating: it["r"].as_f64(),
        official_rating: text(&it["or"]),
        primary_image_tag: None,
        backdrop_image_tag: None,
        logo_image_tag: None,
        user_data: Some(UserData {
            position_ms: position,
            played,
            favorite: it["fv"] == true,
            last_played_ms: progress,
        }),
        series_id: text(&it["si"]),
        series_name: text(&it["sn"]),
        season_id: text(&it["ss"]),
        season_number: int(&it["sx"]),
        episode_number: int(&it["ex"]),
        child_count: int(&it["c"]),
        premiere_ms: it["pd"].as_i64(),
    };
    let source = MediaSource {
        id: version.clone(),
        item_id: id.clone(),
        container: ext.to_owned(),
        name: text(&src["name"]),
        size: Some(size),
        bitrate: src["bitrate"].as_i64(),
        runtime_ms: runtime,
        is_remote: false,
        stream_key: None,
        streams: src["streams"]
            .as_array()
            .into_iter()
            .flatten()
            .filter(|s| s["isExternal"] != true)
            .filter_map(stream)
            .collect(),
    };
    Some(Offline {
        id: format!("{account}/{id}/{version}"),
        server_id,
        account,
        item: serde_json::to_string(&item).ok()?,
        source: serde_json::to_string(&source).ok()?,
        path,
        size,
        position,
        played,
        progress,
        added: row["added"].as_i64().unwrap_or(0),
    })
}
