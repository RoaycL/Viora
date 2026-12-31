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
    /// TMDB, IMDb, TVDB. None means absent.
    pub ids: [Option<&'a str>; 3],
}

/// Some(false) on any conflict, even if another shared ID agrees. None
/// means the providers have no comparable ID, so title and year may help.
pub fn compare_ids(a: [Option<&str>; 3], b: [Option<&str>; 3]) -> Option<bool> {
    let mut matched = None;
    for (left, right) in a.into_iter().zip(b) {
        if let (Some(x), Some(y)) = (left, right) {
            if x != y {
                return Some(false);
            }
            matched = Some(true);
        }
    }
    matched
}

impl<'a> Title<'a> {
    fn keys(self, original: &'a str) -> impl Iterator<Item = (Kind, usize, &'a str)> {
        self.ids
            .into_iter()
            .enumerate()
            .filter_map(move |(i, id)| id.map(|s| (self.kind, i, s)))
            .chain(
                [self.normalized, original]
                    .into_iter()
                    .filter(|s| !s.is_empty())
                    .map(move |s| (self.kind, 3, s)),
            )
    }

    pub fn matches(&self, other: &Self) -> bool {
        if self.kind != other.kind {
            return false;
        }
        if let Some(same) = compare_ids(self.ids, other.ids) {
            return same;
        }
        !self.normalized.is_empty()
            && self.normalized == other.normalized
            && self
                .year
                .zip(other.year)
                .is_none_or(|(a, b)| a.abs_diff(b) <= 1)
    }
}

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
    Ok(group(rows, true, &[]))
}

/// The live feeds can repeat the same server item with conflicting metadata
/// (local index followed by a network response). Keep its first occurrence
/// across the snapshot. IDs have already been normalized by the provider.
pub fn group_server_copies(rows: &[Title<'_>]) -> Vec<Vec<usize>> {
    group(rows, false, &[])
}

/// Display names and original titles are interchangeable normalized aliases.
pub fn group_server_copies_with_aliases(rows: &[Title<'_>], aliases: &[String]) -> Vec<Vec<usize>> {
    group(rows, false, aliases)
}

fn group(rows: &[Title<'_>], per_group: bool, aliases: &[String]) -> Vec<Vec<usize>> {
    // The direct path is valid only when every row has the same non-empty
    // set of providers. A secondary ID conflict must split even a TMDB hit.
    if let Some(first) = rows.first() {
        let mask = first.ids.map(|id| id.is_some());
        if !mask.contains(&true) || rows.iter().any(|r| r.ids.map(|id| id.is_some()) != mask) {
            return group_by_alias(rows, per_group, aliases);
        }
    }
    let mut index = HashMap::with_capacity(rows.len());
    let mut seen = HashSet::with_capacity(rows.len());
    let mut groups: Vec<Vec<usize>> = Vec::new();
    for (i, row) in rows.iter().enumerate() {
        let key = (row.kind, row.ids);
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

// An incoming copy has already matched a provider or normalized name key.
// Check it against the entire group, so an incomplete middle row cannot
// bridge different IDs or an arbitrarily long sequence of neighboring years.
#[derive(Default)]
struct Identity<'a> {
    ids: [Option<&'a str>; 3],
    years: Option<(i32, i32)>,
}

impl<'a> Identity<'a> {
    fn accepts(&self, row: &Title<'_>) -> bool {
        compare_ids(self.ids, row.ids).unwrap_or_else(|| {
            self.years
                .zip(row.year)
                .is_none_or(|((min, max), y)| min.abs_diff(y) <= 1 && max.abs_diff(y) <= 1)
        })
    }

    fn include(&mut self, row: &Title<'a>) {
        for (slot, value) in self.ids.iter_mut().zip(row.ids) {
            *slot = slot.or(value);
        }
        if let Some(year) = row.year {
            let (min, max) = self.years.unwrap_or((year, year));
            self.years = Some((min.min(year), max.max(year)));
        }
    }
}

// Do not union existing groups. Preserve ID precedence and first-seen order.
fn group_by_alias(rows: &[Title<'_>], per_group: bool, aliases: &[String]) -> Vec<Vec<usize>> {
    let mut groups: Vec<Vec<usize>> = Vec::new();
    let mut identities = Vec::<Identity>::new();
    let mut index: HashMap<_, Vec<usize>> = HashMap::new();
    let mut seen = HashSet::with_capacity(rows.len());
    // A TMDB miss can only match a group without TMDB. Avoid walking
    // every same-name remake when none has such a copy.
    let mut weak = HashSet::new();
    for (i, row) in rows.iter().enumerate() {
        let original = aliases.get(i).map_or("", String::as_str);
        let group = row
            .keys(original)
            .filter(|k| row.ids[0].is_none() || k.1 == 0 || weak.contains(k))
            .find_map(|key| {
                index
                    .get(&key)?
                    .iter()
                    .copied()
                    .find(|&g| identities[g].accepts(row))
            })
            .unwrap_or(groups.len());
        if !seen.insert((per_group.then_some(group), row.scope, row.item)) {
            continue;
        }
        let new_group = group == groups.len();
        if new_group {
            groups.push(Vec::new());
            identities.push(Identity::default());
        }
        groups[group].push(i);
        identities[group].include(row);
        for key in row.keys(original) {
            if identities[group].ids[0].is_none() {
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
