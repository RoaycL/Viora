//! A non-secret, read-only projection of an authoritative profile. This module does
//! not locate or parse a legacy preferences file, read a vault, or unlock child mode.
//! The host must invalidate before *beginning* a profile reload/change, serialize
//! policy checks with dispatch/display, and remove stale rows on invalidation.
use crate::{catalog, provider_config::Provider};
use std::sync::Arc;

#[derive(Clone, Copy, PartialEq, Eq)]
pub struct Id([u8; 16]);

impl Id {
    /// Canonical old newId()/native Guid "N" text, not platform GUID byte order.
    pub fn parse(s: &str) -> Option<Self> {
        if s.len() != 32
            || !s
                .bytes()
                .all(|b| b.is_ascii_digit() || (b'a'..=b'f').contains(&b))
        {
            return None;
        }
        let mut v = [0; 16];
        for (i, byte) in v.iter_mut().enumerate() {
            *byte = u8::from_str_radix(&s[i * 2..i * 2 + 2], 16).ok()?;
        }
        (v != [0; 16]).then_some(Self(v))
    }
}

/// Association from the authoritative application, never matched by display name,
/// hostname, username, or the ordinal of a visible row.
#[derive(Clone, Copy, PartialEq, Eq)]
pub struct Binding {
    pub legacy: Id,
    pub draft: Id,
    pub provider: Provider,
}
pub struct SourceFlag {
    pub binding: Binding,
    pub adult: Option<bool>,
}
pub struct Projection<'a> {
    pub profile: Id,
    pub enabled: Option<bool>,
    pub max_age: Option<u8>,
    pub block_unrated: Option<bool>,
    pub sources: &'a [SourceFlag],
}
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum PolicyError {
    Unknown,
    InvalidProjection,
    Stale,
    SourceUnavailable,
    InvalidPage,
}
#[derive(Clone)]
pub struct Ticket {
    profile: Id,
    marker: Arc<()>,
}
pub struct SourceGrant {
    marker: Arc<()>,
    slot: usize,
}
#[derive(Clone, Copy)]
struct Rules {
    enabled: bool,
    max_age: u8,
    block_unrated: bool,
}
struct Snapshot {
    ticket: Ticket,
    rules: Rules,
    sources: Vec<(Binding, bool)>,
}
#[derive(Default)]
pub struct PolicyGate {
    pending: Option<Ticket>,
    live: Option<Snapshot>,
}

impl PolicyGate {
    pub fn lock(&mut self) {
        self.pending = None;
        self.live = None;
    }
    pub fn begin_load(&mut self, profile: Id) -> Ticket {
        self.lock();
        let ticket = Ticket {
            profile,
            marker: Arc::new(()),
        };
        self.pending = Some(ticket.clone());
        ticket
    }
    /// A failed or ambiguous projection consumes this ticket and leaves the
    /// profile locked. A late result must never destroy a newer valid profile.
    pub fn install(&mut self, ticket: &Ticket, p: Projection<'_>) -> Result<(), PolicyError> {
        if !self
            .pending
            .as_ref()
            .is_some_and(|t| Arc::ptr_eq(&t.marker, &ticket.marker))
        {
            return Err(PolicyError::Stale);
        }
        self.pending = None;
        let (Some(enabled), Some(max_age @ (7 | 12 | 16)), Some(block_unrated)) =
            (p.enabled, p.max_age, p.block_unrated)
        else {
            return Err(PolicyError::InvalidProjection);
        };
        // Native draft store supports 32 sources. Never truncate or guess a mapping.
        if p.profile != ticket.profile || p.sources.len() > 32 {
            return Err(PolicyError::InvalidProjection);
        }
        let mut sources: Vec<(Binding, bool)> = Vec::with_capacity(p.sources.len());
        for src in p.sources {
            let adult = src.adult.ok_or(PolicyError::InvalidProjection)?;
            if sources
                .iter()
                .any(|(k, _)| k.legacy == src.binding.legacy || k.draft == src.binding.draft)
            {
                return Err(PolicyError::InvalidProjection);
            }
            sources.push((src.binding, adult));
        }
        self.live = Some(Snapshot {
            ticket: ticket.clone(),
            rules: Rules {
                enabled,
                max_age,
                block_unrated,
            },
            sources,
        });
        Ok(())
    }
    /// Call before rendering the source or initiating probe/login/Views. A hidden
    /// adult source and an unbound source are deliberately indistinguishable.
    pub fn authorize(&self, profile: Id, binding: Binding) -> Result<SourceGrant, PolicyError> {
        let live = self.live.as_ref().ok_or(PolicyError::Unknown)?;
        if live.ticket.profile != profile {
            return Err(PolicyError::SourceUnavailable);
        }
        let slot = live
            .sources
            .iter()
            .position(|(b, adult)| {
                *b == binding
                    && matches!(b.provider, Provider::Emby | Provider::Jellyfin)
                    && (!live.rules.enabled || !adult)
            })
            .ok_or(PolicyError::SourceUnavailable)?;
        Ok(SourceGrant {
            marker: live.ticket.marker.clone(),
            slot,
        })
    }
    fn rules(&self, grant: &SourceGrant, binding: Binding) -> Result<Rules, PolicyError> {
        let live = self.live.as_ref().ok_or(PolicyError::Stale)?;
        if !Arc::ptr_eq(&live.ticket.marker, &grant.marker)
            || !live
                .sources
                .get(grant.slot)
                .is_some_and(|(key, _)| *key == binding)
        {
            return Err(PolicyError::Stale);
        }
        Ok(live.rules)
    }
    /// Checked value for the existing Account::items max_rating argument. A stale
    /// grant is an error, NOT equivalent to the unrestricted Ok(None).
    pub fn server_cap(
        &self,
        grant: &SourceGrant,
        binding: Binding,
    ) -> Result<Option<&'static str>, PolicyError> {
        let r = self.rules(grant, binding)?;
        if r.enabled {
            restricted_cap(r.max_age)
                .map(Some)
                .ok_or(PolicyError::InvalidProjection)
        } else {
            Ok(None)
        }
    }
    /// Only for a successful validated Movie/Series page. The host separately
    /// binds server/account/response identity, JSON, order, and echoed StartIndex.
    /// Input is one rating per original returned row, never a prefiltered slice.
    pub fn page(
        &self,
        grant: &SourceGrant,
        binding: Binding,
        raw: RawPage<'_>,
    ) -> Result<Visibility, PolicyError> {
        let rules = self.rules(grant, binding)?;
        let count = i32::try_from(raw.ratings.len()).map_err(|_| PolicyError::InvalidPage)?;
        let next = catalog::next_page(200, raw.offset, raw.expected_total, raw.total, count)
            .map_err(|_| PolicyError::InvalidPage)?;
        let mut visible = Vec::with_capacity(raw.ratings.len());
        for (i, rating) in raw.ratings.iter().enumerate() {
            if rating.is_some_and(|r| r.len() > 256 || r.chars().any(char::is_control)) {
                return Err(PolicyError::InvalidPage);
            }
            if !rules.enabled
                || rating
                    .and_then(rating_age)
                    .map_or(!rules.block_unrated, |age| age <= rules.max_age)
            {
                visible.push(i);
            }
        }
        Ok(Visibility {
            marker: grant.marker.clone(),
            slot: grant.slot,
            next,
            visible,
            raw_count: count,
        })
    }
}
pub struct RawPage<'a> {
    pub offset: i32,
    pub expected_total: i32,
    pub total: i32,
    pub ratings: &'a [Option<&'a str>],
}
pub struct Visibility {
    marker: Arc<()>,
    slot: usize,
    next: Option<i32>,
    visible: Vec<usize>,
    raw_count: i32,
}
impl Visibility {
    /// After asynchronous work, recheck the exact authority and selected source.
    /// The next raw offset advances even if EVERY title on this page was hidden.
    pub fn current<'a>(
        &'a self,
        gate: &PolicyGate,
        grant: &SourceGrant,
        binding: Binding,
    ) -> Result<(i32, Option<i32>, &'a [usize]), PolicyError> {
        gate.rules(grant, binding)?;
        if !Arc::ptr_eq(&self.marker, &grant.marker) || self.slot != grant.slot {
            return Err(PolicyError::Stale);
        }
        Ok((self.raw_count, self.next, &self.visible))
    }
}

// Pinned old app_config.dart ratingAge. A stricter projection rejects malformed
// fields rather than letting them silently turn into an unrestricted profile.
pub(crate) fn restricted_cap(age: u8) -> Option<&'static str> {
    match age {
        7 => Some("G"),
        12 => Some("PG"),
        16 => Some("PG-13"),
        _ => None,
    }
}

fn normalized(input: &str) -> String {
    input
        .trim_matches(|c: char| c.is_whitespace() || c == '\u{feff}')
        .to_uppercase()
        .replace(' ', "")
}
fn without_region(s: &str) -> &str {
    let bytes = s.as_bytes();
    if bytes.len() > 3
        && bytes[2] == b'-'
        && bytes[..2].iter().all(u8::is_ascii_uppercase)
        && !matches!(&bytes[..2], b"TV" | b"PG" | b"NC")
    {
        &s[3..]
    } else {
        s
    }
}
fn named_age(r: &str) -> Option<u8> {
    Some(match r {
        "G" | "TV-Y" | "TV-G" | "U" | "ALL" | "E" | "APPROVED" => 0,
        "TV-Y7" | "TV-Y7-FV" => 7,
        "PG" | "TV-PG" | "UC" => 8,
        "PG-13" | "TV-14" => 13,
        "M" | "MA15+" => 15,
        "R" | "TV-MA" => 17,
        "NC-17" | "X" | "XXX" | "AO" | "R18" | "R18+" | "R-18" => 18,
        _ => return None,
    })
}
/// Minimum age for a rating label (G → 0, PG-13 → 13, FSK-16 → 16, ...); None when unknown.
pub fn rating_age(input: &str) -> Option<u8> {
    let text = normalized(input);
    let r = without_region(&text);
    named_age(r).or_else(|| {
        let tail = &r.as_bytes()[r.as_bytes().iter().position(u8::is_ascii_digit)?..];
        let first = tail[0] - b'0';
        Some(
            tail.get(1)
                .filter(|c| c.is_ascii_digit())
                .map_or(first, |c| first * 10 + (c - b'0')),
        )
    })
}

/// A tightening-only wire projection: never trust incidental digits from a mixed
/// label as a child's minimum age. Old stored-profile behavior stays unchanged.
pub(crate) fn restricted_visible(
    age: u8,
    block_unrated: bool,
    input: Option<&str>,
) -> Result<bool, ()> {
    restricted_cap(age).ok_or(())?;
    let Some(input) = input else {
        return Ok(!block_unrated);
    };
    if input.len() > 256 || input.chars().any(char::is_control) {
        return Err(());
    }
    // A provider-supplied nonempty label is not an explicit "unrated" declaration.
    // Fold ASCII case only, and trim outer ASCII spaces, not arbitrary invisible
    // Unicode or embedded characters. Unknown classifications are never low ratings.
    let text = input.trim_matches(' ').to_ascii_uppercase();
    if matches!(
        text.as_str(),
        "" | "NR" | "UNRATED" | "NOT RATED" | "NOTRATED"
    ) {
        return Ok(!block_unrated);
    }
    // A namespace is not interchangeable with the unqualified vocabulary: in
    // particular a regional "M" must never inherit a guessed minimum age.
    let regional = text.split_once('-').filter(|(region, _)| {
        region.len() == 2
            && region.bytes().all(|b| b.is_ascii_uppercase())
            && !matches!(*region, "TV" | "PG" | "NC")
    });
    // FSK has its own five-element vocabulary. Prefix removal must never route
    // into the generic age parser, e.g. FSK-2 or FSK-07+ is not a classification.
    let fsk = |code: &str| match code {
        "0" => Some(0),
        "6" => Some(6),
        "12" => Some(12),
        "16" => Some(16),
        "18" => Some(18),
        _ => None,
    };
    // Unqualified marks use only the explicit movie/TV vocabulary below. Old
    // E/APPROVED/ALL/M/UC are ambiguous, not verified minimum-age labels.
    let movie_tv = |code: &str| match code {
        "G" | "PG" | "PG-13" | "R" | "NC-17" | "TV-Y" | "TV-Y7" | "TV-Y7-FV" | "TV-G" | "TV-PG"
        | "TV-14" | "TV-MA" => named_age(code),
        _ => None,
    };
    let min = if let Some((region, code)) = regional {
        match (region, code) {
            ("US", _) => movie_tv(code),
            ("GB", "U" | "PG") => named_age(code),
            ("GB", "12") => Some(12),
            ("GB", "15") => Some(15),
            ("GB", "18") => Some(18),
            ("DE", _) => fsk(code.strip_prefix("FSK-").unwrap_or(code)),
            ("JP", "G") => Some(0),
            ("JP", "PG12") => Some(12),
            ("JP", "R15+") => Some(15),
            ("JP", "R18+") => Some(18),
            _ => None,
        }
    } else if let Some(code) = text.strip_prefix("FSK-") {
        fsk(code)
    } else {
        movie_tv(&text).or_else(|| {
            let numeric = text.strip_suffix('+').unwrap_or(&text);
            // Canonical unqualified age: 0..99, optionally '+', no leading zero.
            if (1..=2).contains(&numeric.len())
                && (numeric.len() == 1 || !numeric.starts_with('0'))
                && numeric.bytes().all(|b| b.is_ascii_digit())
            {
                numeric.parse::<u8>().ok()
            } else {
                None
            }
        })
    };
    match min {
        Some(value) => Ok(value <= age),
        None if text.chars().any(char::is_numeric) => Err(()),
        None => Ok(false),
    }
}

#[cfg(test)]
mod tests;
