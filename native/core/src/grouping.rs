//! Group one visible search snapshot. Return input indices, preserving first
//! appearance of both titles and their different server copies.
use std::collections::{HashMap, HashSet};

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum Kind {
    Movie,
    Series,
    Season,
    Episode,
    Other,
}

#[derive(Debug, Clone, Copy)]
pub struct Title<'a> {
    /// Opaque server + account scope. Never a URL or an access token.
    pub scope: &'a str,
    pub item: &'a str,
    pub kind: Kind,
    pub normalized: &'a str,
    pub year: Option<i32>,
    /// TMDB, IMDb, TVDB in precedence order. None means absent.
    pub ids: [Option<&'a str>; 3],
}

impl<'a> Title<'a> {
    fn keys(self) -> impl Iterator<Item = (Kind, usize, &'a str)> {
        self.ids
            .into_iter()
            .chain([(!self.normalized.is_empty()).then_some(self.normalized)])
            .enumerate()
            .filter_map(move |(i, id)| id.map(|s| (self.kind, i, s)))
    }

    pub fn matches(&self, other: &Self) -> bool {
        if self.kind != other.kind {
            return false;
        }
        for (left, right) in self.ids.into_iter().zip(other.ids) {
            if let (Some(a), Some(b)) = (left, right) {
                return a == b;
            }
        }
        !self.normalized.is_empty()
            && self.normalized == other.normalized
            && self
                .year
                .zip(other.year)
                .is_none_or(|(a, b)| a.abs_diff(b) <= 1)
    }
}

/// With complete TMDB coverage every pair is decided by kind + TMDB. Only
/// mixed snapshots need the full alias search; do not shortcut an incomplete
/// row, which can link two otherwise conflicting groups via a weaker key.
pub fn group_titles(rows: &[Title<'_>]) -> Result<Vec<Vec<usize>>, &'static str> {
    for row in rows {
        if row.scope.trim().is_empty() || row.item.trim().is_empty() {
            return Err("missing account scope or item ID");
        }
        if row
            .ids
            .iter()
            .flatten()
            .any(|s| s.is_empty() || s.trim() != *s)
        {
            return Err("provider IDs must be trimmed; use None for missing values");
        }
    }
    Ok(group(rows, true))
}

/// The live feeds can repeat the same server item with conflicting metadata
/// (local index followed by a network response). Keep its first occurrence
/// across the snapshot. IDs have already been normalized by the provider.
pub fn group_server_copies(rows: &[Title<'_>]) -> Vec<Vec<usize>> {
    group(rows, false)
}

fn group(rows: &[Title<'_>], per_group: bool) -> Vec<Vec<usize>> {
    if !rows.iter().all(|r| r.ids[0].is_some()) {
        return group_by_alias(rows, per_group);
    }
    let mut index = HashMap::with_capacity(rows.len());
    let mut seen = HashSet::with_capacity(rows.len());
    let mut groups: Vec<Vec<usize>> = Vec::new();
    for (i, row) in rows.iter().enumerate() {
        let key = (row.kind, row.ids[0]);
        if seen.insert((per_group.then_some(key), row.scope, row.item)) {
            let group = *index.entry(key).or_insert(groups.len());
            if group == groups.len() {
                groups.push(Vec::new());
            }
            groups[group].push(i);
        }
    }
    groups
}

// Mirror media_index.dart groupTitles. Do not combine buckets into a union:
// ID precedence, alias arrival order, and first-matching copy are observable.
fn group_by_alias(rows: &[Title<'_>], per_group: bool) -> Vec<Vec<usize>> {
    let mut groups: Vec<Vec<usize>> = Vec::new();
    let mut index: HashMap<_, Vec<usize>> = HashMap::new();
    let mut seen = HashSet::with_capacity(rows.len());
    // A TMDB miss can only match a copy without TMDB, via a shared weaker
    // key. Avoid walking every same-name remake when none has such a copy.
    let mut weak = HashSet::new();
    for (i, row) in rows.iter().enumerate() {
        let direct = row.ids[0].and_then(|id| index.get(&(row.kind, 0, id))?.first().copied());
        let group = direct
            .or_else(|| {
                if row.ids[0].is_some() && !row.keys().skip(1).any(|k| weak.contains(&k)) {
                    return None;
                }
                row.keys().find_map(|key| {
                    index
                        .get(&key)?
                        .iter()
                        .copied()
                        .find(|&g| groups[g].iter().any(|&j| row.matches(&rows[j])))
                })
            })
            .unwrap_or(groups.len());
        if !seen.insert((per_group.then_some(group), row.scope, row.item)) {
            continue;
        }
        let new_group = group == groups.len();
        if new_group {
            groups.push(Vec::new());
        }
        groups[group].push(i);
        for key in row.keys() {
            if row.ids[0].is_none() {
                weak.insert(key);
            }
            let hits = index.entry(key).or_default();
            if new_group || !hits.contains(&group) {
                hits.push(group);
            }
        }
    }
    groups
}

#[cfg(test)]
mod tests;
