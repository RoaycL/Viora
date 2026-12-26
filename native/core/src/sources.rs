//! Rank only already-visible options for the current account/view generation.
use std::cmp::Reverse;
use std::collections::HashSet;

#[derive(Debug, Clone, Copy)]
pub struct Source<'a> {
    pub server: &'a str,
    pub account: &'a str,
    pub item: &'a str,
    pub version: &'a str,
    pub latency_ms: Option<u32>,
    /// 0 = other; 1 = 720p; 2 = 1080p; 3 = 4K.
    pub quality: u8,
    pub bitrate: u64,
}

impl<'a> Source<'a> {
    fn identity(&self) -> [&'a str; 4] {
        [self.server, self.account, self.item, self.version]
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Order<'a> {
    Quality,
    Speed,
    Server { pinned: &'a str },
}

/// The old pairwise "within 80ms" comparator isn't transitive. Sort each
/// priority group by measured delay first, then rank within anchored bands.
/// Invalid batches are rejected before mutating any element.
pub fn rank(
    rows: &mut [Source<'_>],
    order: Order<'_>,
    preferred: Option<&str>,
) -> Result<(), &'static str> {
    if preferred.is_some_and(|id| id.trim().is_empty())
        || matches!(order, Order::Server { pinned } if pinned.trim().is_empty())
    {
        return Err("preferred/pinned server ID must not be blank");
    }
    let mut seen = HashSet::with_capacity(rows.len());
    for row in rows.iter() {
        if row.quality > 3 {
            return Err("quality must be 0..=3");
        }
        let key = row.identity();
        if key.iter().any(|s| s.trim().is_empty()) {
            return Err("missing server/account/item/version identity");
        }
        if !seen.insert(key) {
            return Err("duplicate server/account/item/version identity");
        }
    }
    let group = |r: &Source<'_>| {
        (
            preferred != Some(r.server),
            matches!(order, Order::Server { pinned } if pinned != r.server),
            Reverse(if order == Order::Speed { 0 } else { r.quality }),
        )
    };
    // Unknown measurements form a separate last band, not a magic 99999 ms.
    rows.sort_unstable_by_key(|r| (group(r), r.latency_ms.is_none(), r.latency_ms));
    let mut rest = rows;
    while let Some(first) = rest.first() {
        let width = rest
            .iter()
            .take_while(|r| {
                group(r) == group(first)
                    && match (r.latency_ms, first.latency_ms) {
                        (Some(value), Some(anchor)) => value - anchor <= 80,
                        (None, None) => true,
                        _ => false,
                    }
            })
            .count();
        let (band, tail) = rest.split_at_mut(width);
        band.sort_unstable_by_key(|r| (Reverse(r.quality), Reverse(r.bitrate), r.identity()));
        rest = tail;
    }
    Ok(())
}
