//! Intro / recap / credits / preview skipping. Same rules as the stable
//! Flutter player:
//! - validation and per-type provider priority: lib/domain/usecases/segment_resolver.dart
//! - skip decisions: lib/player/segment_skip_controller.dart
//! - manual marks: lib/player/manual_segments.dart
//! - server markers and chapter names: lib/data/segments/server_provider.dart
//!
//! Policy only. The host fetches each provider (bounded, concurrently), keeps
//! the cache and settings, and seeks the player. Times are milliseconds.
use std::collections::{BTreeMap, HashSet};

#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash, PartialOrd, Ord)]
pub enum SegmentKind {
    Intro,
    Recap,
    Credits,
    Preview,
}

impl SegmentKind {
    /// Selection order; `Selection::decided` counts settled kinds in this order.
    pub const ALL: [SegmentKind; 4] = [Self::Intro, Self::Recap, Self::Credits, Self::Preview];
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum MediaKind {
    Movie,
    Episode,
}

/// Lookup metadata for one playable file. TV IDs identify the series.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Query {
    pub kind: MediaKind,
    pub season: Option<i32>,
    pub episode: Option<i32>,
    pub duration_ms: i64,
}

impl Query {
    pub fn has_episode(&self) -> bool {
        matches!((self.season, self.episode), (Some(s), Some(e)) if s >= 0 && e > 0)
    }

    /// Without a positive duration (or an exact episode) nothing is fetched.
    pub fn can_lookup(&self) -> bool {
        self.duration_ms > 0 && (self.kind == MediaKind::Movie || self.has_episode())
    }

    fn is_first_episode(&self) -> bool {
        self.kind == MediaKind::Episode && self.season == Some(1) && self.episode == Some(1)
    }
}

/// Unvalidated provider data. `end_ms: None` means the end of this file.
#[derive(Clone, Debug, PartialEq)]
pub struct Candidate {
    pub kind: SegmentKind,
    pub start_ms: i64,
    pub end_ms: Option<i64>,
    /// Provider id the data claims; it must match the provider that returned it.
    pub provider: String,
    pub confidence: f64,
    pub reference_duration_ms: Option<i64>,
}

impl Candidate {
    pub fn new(provider: &str, kind: SegmentKind, start_ms: i64, end_ms: Option<i64>) -> Self {
        Self {
            kind,
            start_ms,
            end_ms,
            provider: provider.to_owned(),
            confidence: 1.0,
            reference_duration_ms: None,
        }
    }
}

#[derive(Clone, Debug, PartialEq)]
pub struct Segment {
    pub kind: SegmentKind,
    pub start_ms: i64,
    pub end_ms: i64,
    pub provider: String,
    pub confidence: f64,
}

impl Segment {
    /// Half-open: the end position is already past the segment.
    pub fn contains(&self, position_ms: i64) -> bool {
        position_ms >= self.start_ms && position_ms < self.end_ms
    }

    fn key(&self) -> (SegmentKind, i64, i64) {
        (self.kind, self.start_ms, self.end_ms)
    }
}

const SECOND: i64 = 1_000;

/// Rejects impossible or implausible data; halves confidence when the
/// provider measured a file that differs by more than 30 s.
pub fn validate(candidate: &Candidate, duration_ms: i64) -> Option<Segment> {
    let start = candidate.start_ms;
    let end = candidate.end_ms.unwrap_or(duration_ms);
    if duration_ms <= 0 || start < 0 || start >= end || end > duration_ms {
        return None;
    }
    if candidate.end_ms.is_none()
        && !matches!(candidate.kind, SegmentKind::Credits | SegmentKind::Preview)
    {
        return None;
    }
    let mut confidence = candidate.confidence;
    if !confidence.is_finite() || !(0.0..=1.0).contains(&confidence) {
        return None;
    }
    if let Some(reference) = candidate.reference_duration_ms {
        if reference <= 0 {
            return None;
        }
        if (reference - duration_ms).abs() > 30 * SECOND {
            confidence *= 0.5;
        }
    }
    if confidence < 0.4 {
        return None;
    }
    match candidate.kind {
        SegmentKind::Intro => {
            let length = end - start;
            // Same integer comparison as Dart: start > duration * 0.4.
            if !(5 * SECOND..=180 * SECOND).contains(&length)
                || start as f64 > duration_ms as f64 * 0.4
            {
                return None;
            }
        }
        SegmentKind::Credits => {
            if (start as f64) < duration_ms as f64 * 0.6 || duration_ms - end > 300 * SECOND {
                return None;
            }
        }
        SegmentKind::Recap | SegmentKind::Preview => {}
    }
    Some(Segment {
        kind: candidate.kind,
        start_ms: start,
        end_ms: end,
        provider: candidate.provider.clone(),
        confidence,
    })
}

/// Result of merging provider replies.
#[derive(Clone, Debug, PartialEq)]
pub struct Selection {
    /// Kinds (in `SegmentKind::ALL` order) whose higher-priority providers
    /// have all replied. A host may publish early once this grows.
    pub decided: usize,
    /// Validated segments, sorted by start.
    pub segments: Vec<Segment>,
}

/// `providers[i]` is the id of the provider whose reply is `replies[i]`
/// (`None` = not replied yet; a failure or timeout is `Some(&[])`). Array order
/// is priority. Per kind, the first provider with valid data wins; its
/// non-overlapping segments are kept, preferring higher confidence.
pub fn select(providers: &[&str], replies: &[Option<&[Candidate]>], duration_ms: i64) -> Selection {
    let (decided, winners) = select_candidates(providers, replies, duration_ms);
    Selection {
        decided,
        segments: winners.into_iter().map(|(_, segment)| segment).collect(),
    }
}

/// Return the settled count and each approved segment paired with the exact
/// input it came from. Equal time ranges need not have the same confidence,
/// reference duration or open-endedness.
pub fn select_candidates<'a>(
    providers: &[&str],
    replies: &[Option<&'a [Candidate]>],
    duration_ms: i64,
) -> (usize, Vec<(&'a Candidate, Segment)>) {
    let mut segments = Vec::new();
    let mut decided = 0;
    for kind in SegmentKind::ALL {
        let mut settled = true;
        for (id, reply) in providers.iter().zip(replies) {
            let Some(reply) = reply else {
                settled = false;
                break;
            };
            let mut valid: Vec<(&Candidate, Segment)> = reply
                .iter()
                .filter(|c| c.kind == kind && c.provider == *id)
                .filter_map(|c| validate(c, duration_ms).map(|s| (c, s)))
                .collect();
            if valid.is_empty() {
                continue;
            }
            valid.sort_by(|a, b| b.1.confidence.total_cmp(&a.1.confidence));
            // Accepted intervals are disjoint and half open. Only the last
            // start before this end can overlap if its end exceeds our start.
            let mut kept = BTreeMap::new();
            for (candidate, segment) in valid {
                if kept
                    .range(..segment.end_ms)
                    .next_back()
                    .is_some_and(|(_, &end)| end > segment.start_ms)
                {
                    continue;
                }
                kept.insert(segment.start_ms, segment.end_ms);
                segments.push((candidate, segment));
            }
            break;
        }
        if settled {
            decided += 1;
        }
    }
    segments.sort_by_key(|(_, s)| s.start_ms);
    (decided, segments)
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Failure {
    Timeout,
    Unauthorized,
    RateLimited,
    Unavailable,
    InvalidResponse,
}

/// HTTP error status from a segment provider. Any failure keeps the result
/// out of the cache so a transient error never becomes a negative entry.
pub fn failure_for_status(status: u16) -> Failure {
    match status {
        401 | 403 => Failure::Unauthorized,
        429 => Failure::RateLimited,
        _ => Failure::Unavailable,
    }
}

const HOUR_MS: i64 = 3_600 * SECOND;

/// A cache entry stores the raw candidates (null ends, unpenalized
/// confidence). Empty results live one hour, others seven days. Any candidate
/// that no longer validates against this exact file forces a fresh lookup.
pub fn cached_segments(
    age_ms: i64,
    candidates: &[Candidate],
    duration_ms: i64,
) -> Option<Vec<Segment>> {
    let ttl = if candidates.is_empty() {
        HOUR_MS
    } else {
        7 * 24 * HOUR_MS
    };
    if !(0..ttl).contains(&age_ms) {
        return None;
    }
    let mut segments = Vec::with_capacity(candidates.len());
    for candidate in candidates {
        segments.push(validate(candidate, duration_ms)?);
    }
    Some(segments)
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum SkipMode {
    Auto,
    Button,
    Off,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct SkipSettings {
    pub intro: SkipMode,
    pub recap: SkipMode,
    pub credits: SkipMode,
    /// S1E1 intros show a button instead of auto-skipping.
    pub first_episode_exception: bool,
}

impl Default for SkipSettings {
    /// Stable defaults: intro auto, recap button, credits auto, S1E1 exception on.
    fn default() -> Self {
        Self {
            intro: SkipMode::Auto,
            recap: SkipMode::Button,
            credits: SkipMode::Auto,
            first_episode_exception: true,
        }
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum ActionKind {
    Seek,
    NextEpisode,
}

#[derive(Clone, Debug, PartialEq)]
pub struct SkipAction {
    pub segment: Segment,
    pub kind: ActionKind,
    /// false = show a skip button.
    pub automatic: bool,
}

impl SkipAction {
    pub fn target_ms(&self) -> i64 {
        self.segment.end_ms
    }
}

#[derive(Clone, Debug)]
enum Landing {
    Start {
        target_ms: i64,
        intro: Option<Segment>,
    },
    Skip(SkipAction),
}

#[derive(Clone, Debug)]
struct PendingSeek {
    landing: Landing,
    attempts: u8,
    retry_at: i64,
}

#[derive(Debug, PartialEq)]
pub enum PlaybackStep {
    Wait,
    Seek(i64),
    Offer(SkipAction),
}

/// Engine-independent decisions, called on each position event. Create one
/// per episode/source so handled state cannot leak into the next file.
#[derive(Clone, Debug)]
pub struct SkipController {
    query: Query,
    settings: SkipSettings,
    has_next_episode: bool,
    segments: Vec<Segment>,
    handled: HashSet<(SegmentKind, i64, i64)>,
    manual_retry: HashSet<(SegmentKind, i64, i64)>,
    pending: Option<PendingSeek>,
}

impl SkipController {
    pub fn new(query: Query, settings: SkipSettings, has_next_episode: bool) -> Self {
        Self {
            query,
            settings,
            has_next_episode,
            segments: Vec::new(),
            handled: HashSet::new(),
            manual_retry: HashSet::new(),
            pending: None,
        }
    }

    pub fn set_segments(&mut self, segments: Vec<Segment>) {
        self.segments = segments;
    }

    pub fn segments(&self) -> &[Segment] {
        &self.segments
    }

    pub fn at(&self, position_ms: i64) -> Option<SkipAction> {
        for segment in &self.segments {
            if !segment.contains(position_ms) || self.handled.contains(&segment.key()) {
                continue;
            }
            let mut mode = match segment.kind {
                SegmentKind::Intro => self.settings.intro,
                SegmentKind::Recap => self.settings.recap,
                SegmentKind::Credits => self.settings.credits,
                SegmentKind::Preview => SkipMode::Off,
            };
            if mode == SkipMode::Off {
                continue;
            }
            if self.manual_retry.contains(&segment.key()) {
                mode = SkipMode::Button;
            }
            if segment.kind == SegmentKind::Intro
                && self.query.is_first_episode()
                && self.settings.first_episode_exception
                && mode == SkipMode::Auto
            {
                mode = SkipMode::Button;
            }
            // Bounded credits may lead to a post-credit scene: only advance
            // when the validated credits run to the end of the file.
            let next = segment.kind == SegmentKind::Credits
                && segment.end_ms == self.query.duration_ms
                && self.has_next_episode;
            return Some(SkipAction {
                segment: segment.clone(),
                kind: if next {
                    ActionKind::NextEpisode
                } else {
                    ActionKind::Seek
                },
                automatic: mode == SkipMode::Auto,
            });
        }
        None
    }

    /// Unhandled credits that will auto-advance: nothing after them plays, so
    /// the host need not prefetch past their start.
    pub fn auto_next_credits(&self) -> Option<&Segment> {
        if !self.has_next_episode || self.settings.credits != SkipMode::Auto {
            return None;
        }
        self.segments.iter().find(|s| {
            s.kind == SegmentKind::Credits
                && s.end_ms == self.query.duration_ms
                && !self.handled.contains(&s.key())
                && !self.manual_retry.contains(&s.key())
        })
    }

    /// An auto-skipped intro starting within the first second: playback from
    /// the beginning may open directly at its end.
    pub fn auto_intro_at_start(&self) -> Option<&Segment> {
        self.segments.iter().find(|s| {
            s.kind == SegmentKind::Intro
                && s.start_ms <= SECOND
                && self
                    .at(s.start_ms)
                    .is_some_and(|a| a.automatic && a.kind == ActionKind::Seek && a.segment == **s)
        })
    }

    pub fn mark_handled(&mut self, action: &SkipAction) {
        self.handled.insert(action.segment.key());
    }

    /// Call on every decoder open. The startup intro is already handled, even
    /// if the user later seeks back into it. Only a missed start reopens it.
    pub fn start(&mut self, target_ms: i64, intro: Option<Segment>) {
        if let Some(s) = &intro {
            self.handled.insert(s.key());
        }
        self.pending = (target_ms > 3 * SECOND).then_some(PendingSeek {
            landing: Landing::Start { target_ms, intro },
            attempts: 0,
            retry_at: 0,
        });
    }

    pub fn manual_seek(&mut self) {
        self.pending = None;
    }

    pub fn activate(&mut self, action: SkipAction, now_ms: i64) {
        self.mark_handled(&action);
        self.pending = (action.kind == ActionKind::Seek).then_some(PendingSeek {
            landing: Landing::Skip(action),
            attempts: 1,
            retry_at: now_ms.saturating_add(1500),
        });
    }

    /// A rejected segment command goes directly to the manual fallback.
    /// Start corrections remain bounded by their own retry budget.
    pub fn seek_failed(&mut self) {
        if let Some(PendingSeek {
            landing: Landing::Skip(action),
            ..
        }) = &self.pending
        {
            let action = action.clone();
            self.pending = None;
            self.retry(&action);
        }
    }

    /// Only feed actual decoder positions and monotonic time. None means the
    /// episode list is still loading, not that this is the last episode.
    pub fn poll(
        &mut self,
        position_ms: i64,
        duration_ms: i64,
        playing: bool,
        now_ms: i64,
        has_next: Option<bool>,
    ) -> PlaybackStep {
        use PlaybackStep::*;
        if duration_ms <= 0 {
            return Wait;
        }
        if let Some(pending) = &mut self.pending {
            match &pending.landing {
                Landing::Start { target_ms, intro } if position_ms < target_ms - 3 * SECOND => {
                    if !playing || position_ms < SECOND || now_ms < pending.retry_at {
                        return Wait;
                    }
                    if pending.attempts < 2 {
                        pending.attempts += 1;
                        pending.retry_at = now_ms.saturating_add(2 * SECOND);
                        return Seek(*target_ms);
                    }
                    if let Some(s) = intro.clone() {
                        self.unmark_handled(&s);
                    }
                }
                Landing::Skip(action)
                    if action.segment.contains(position_ms)
                        && position_ms < action.target_ms() - SECOND =>
                {
                    if now_ms < pending.retry_at {
                        return Wait;
                    }
                    if pending.attempts < 4 {
                        pending.attempts += 1;
                        pending.retry_at = now_ms.saturating_add(1500);
                        return Seek(action.target_ms());
                    }
                    self.seek_failed();
                }
                _ => {}
            }
            self.pending = None;
        }
        self.query.duration_ms = duration_ms;
        self.has_next_episode = has_next.unwrap_or(false);
        match self.at(position_ms) {
            Some(a) if a.segment.kind == SegmentKind::Credits && has_next.is_none() => Wait,
            Some(a) => Offer(a),
            None => Wait,
        }
    }

    /// The skip did not actually take effect: decide again with the original mode.
    pub fn unmark_handled(&mut self, segment: &Segment) {
        self.handled.remove(&segment.key());
    }

    /// An automatic skip failed: offer it again as a button, never loop.
    pub fn retry(&mut self, action: &SkipAction) {
        let key = action.segment.key();
        self.handled.remove(&key);
        self.manual_retry.insert(key);
    }
}

/// User-marked intro/credits. Episodes share one mark per series + season;
/// credits are stored as distance from the end so slightly different episode
/// lengths still line up.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct ManualMark {
    pub intro_start_ms: Option<i64>,
    pub intro_end_ms: Option<i64>,
    pub credits_from_end_ms: Option<i64>,
}

impl ManualMark {
    pub fn is_empty(&self) -> bool {
        self.intro_end_ms.is_none() && self.credits_from_end_ms.is_none()
    }

    pub fn segments_for(&self, duration_ms: i64) -> Vec<Segment> {
        let mut list = Vec::new();
        let manual = |kind, start_ms, end_ms| Segment {
            kind,
            start_ms,
            end_ms,
            provider: "manual".to_owned(),
            confidence: 1.0,
        };
        let intro_end = self.intro_end_ms;
        if let Some(end) = intro_end.filter(|&e| e > 0 && e < duration_ms) {
            let start = self
                .intro_start_ms
                .filter(|&s| (0..end).contains(&s))
                .unwrap_or(0);
            list.push(manual(SegmentKind::Intro, start, end));
        }
        if let Some(from_end) = self
            .credits_from_end_ms
            .filter(|&f| f > 0 && f < duration_ms)
        {
            let start = duration_ms - from_end;
            // Credits cannot start before the marked intro ends.
            if intro_end.is_none_or(|end| start > end) {
                list.push(manual(SegmentKind::Credits, start, duration_ms));
            }
        }
        list
    }
}

/// Storage key: series + season for episodes, the title for movies.
pub fn manual_mark_key(title_key: &str, query: &Query) -> String {
    match query.kind {
        MediaKind::Episode => format!("{title_key}#s{}", query.season.unwrap_or(0)),
        MediaKind::Movie => title_key.to_owned(),
    }
}

/// Manual marks replace resolved segments of the same kind; others stay.
pub fn merge_manual(resolved: Vec<Segment>, manual: Vec<Segment>) -> Vec<Segment> {
    if manual.is_empty() {
        return resolved;
    }
    let kinds: HashSet<SegmentKind> = manual.iter().map(|m| m.kind).collect();
    let mut merged: Vec<Segment> = resolved
        .into_iter()
        .filter(|s| !kinds.contains(&s.kind))
        .chain(manual)
        .collect();
    merged.sort_by_key(|s| s.start_ms);
    merged
}

/// Jellyfin media segment (already converted from ticks).
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct ServerMediaSegment {
    pub kind: String,
    pub start_ms: i64,
    pub end_ms: i64,
}

/// Emby chapter: `marker` is IntroStart / IntroEnd / CreditsStart, or
/// Chapter / none for an ordinary chapter.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct ServerChapter {
    pub name: String,
    pub start_ms: i64,
    pub marker: Option<String>,
}

/// Provider id `server`: highest priority.
pub const SERVER_PROVIDER: &str = "server";
/// Provider id `chapters`: chapter-name fallback, lowest priority.
pub const CHAPTERS_PROVIDER: &str = "chapters";

/// Server rounding may push an end slightly past the file; pull it back.
fn clamp_end(end_ms: i64, duration_ms: i64) -> i64 {
    if end_ms > duration_ms && end_ms - duration_ms < 5 * SECOND {
        duration_ms
    } else {
        end_ms
    }
}

/// Jellyfin 10.10+ media segments first; otherwise Emby 4.8+ chapter markers.
pub fn server_candidates(
    media_segments: &[ServerMediaSegment],
    chapters: &[ServerChapter],
    duration_ms: i64,
) -> Vec<Candidate> {
    let out: Vec<Candidate> = media_segments
        .iter()
        .filter_map(|s| {
            let kind = match s.kind.to_lowercase().as_str() {
                "intro" => SegmentKind::Intro,
                "outro" => SegmentKind::Credits,
                "recap" => SegmentKind::Recap,
                "preview" => SegmentKind::Preview,
                _ => return None,
            };
            let end = clamp_end(s.end_ms, duration_ms);
            Some(Candidate::new(SERVER_PROVIDER, kind, s.start_ms, Some(end)))
        })
        .collect();
    if !out.is_empty() {
        return out;
    }
    let at = |marker: &str| {
        chapters
            .iter()
            .find(|c| {
                c.marker
                    .as_deref()
                    .is_some_and(|m| m.eq_ignore_ascii_case(marker))
            })
            .map(|c| c.start_ms)
    };
    let mut out = Vec::new();
    if let (Some(start), Some(end)) = (at("IntroStart"), at("IntroEnd")) {
        out.push(Candidate::new(
            SERVER_PROVIDER,
            SegmentKind::Intro,
            start,
            Some(end),
        ));
    }
    if let Some(start) = at("CreditsStart") {
        out.push(Candidate::new(
            SERVER_PROVIDER,
            SegmentKind::Credits,
            start,
            None,
        ));
    }
    out
}

const INTRO_NAMES: &[&str] = &[
    "op",
    "opening",
    "intro",
    "introduction",
    "片头",
    "片頭",
    "オープニング",
];
const CREDITS_NAMES: &[&str] = &[
    "ed",
    "ending",
    "end credits",
    "credits",
    "outro",
    "片尾",
    "エンディング",
];
const RECAP_NAMES: &[&str] = &["recap", "previously", "前情提要", "前情回顾", "前回"];
const PREVIEW_NAMES: &[&str] = &["preview", "next episode", "预告", "次回予告"];

/// `^\s*(words)` and, when `bounded`, followed by whitespace, an ASCII digit,
/// the end, or one of `:：-_` (the Flutter expressions, case-insensitive).
fn name_matches(name: &str, words: &[&str], bounded: bool) -> bool {
    let lowered = name.trim_start().to_lowercase();
    words.iter().any(|word| {
        let Some(rest) = lowered.strip_prefix(word) else {
            return false;
        };
        !bounded
            || rest.chars().next().is_none_or(|c| {
                c.is_whitespace() || c.is_ascii_digit() || matches!(c, ':' | '：' | '-' | '_')
            })
    })
}

fn chapter_kind(name: &str) -> Option<SegmentKind> {
    if name_matches(name, INTRO_NAMES, true) {
        Some(SegmentKind::Intro)
    } else if name_matches(name, CREDITS_NAMES, true) {
        Some(SegmentKind::Credits)
    } else if name_matches(name, RECAP_NAMES, false) {
        Some(SegmentKind::Recap)
    } else if name_matches(name, PREVIEW_NAMES, false) {
        Some(SegmentKind::Preview)
    } else {
        None
    }
}

/// Fallback from ordinary chapter names (confidence 0.6). A named chapter runs
/// to the next chapter; credits/preview as the last chapter run to the end.
pub fn chapter_name_candidates(chapters: &[ServerChapter]) -> Vec<Candidate> {
    let mut plain: Vec<&ServerChapter> = chapters
        .iter()
        .filter(|c| {
            c.marker
                .as_deref()
                .is_none_or(|m| m.eq_ignore_ascii_case("chapter"))
        })
        .collect();
    plain.sort_by_key(|c| c.start_ms);
    let mut out = Vec::new();
    for (i, chapter) in plain.iter().enumerate() {
        let Some(kind) = chapter_kind(&chapter.name) else {
            continue;
        };
        let next = plain.get(i + 1).map(|c| c.start_ms);
        if next.is_none() && matches!(kind, SegmentKind::Intro | SegmentKind::Recap) {
            continue;
        }
        let mut candidate = Candidate::new(CHAPTERS_PROVIDER, kind, chapter.start_ms, next);
        candidate.confidence = 0.6;
        out.push(candidate);
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    const EPISODE: Query = Query {
        kind: MediaKind::Episode,
        season: Some(1),
        episode: Some(2),
        duration_ms: 3_000_000,
    };

    fn c(provider: &str, kind: SegmentKind, start_s: i64, end_s: Option<i64>) -> Candidate {
        Candidate::new(provider, kind, start_s * SECOND, end_s.map(|e| e * SECOND))
    }

    fn seg(kind: SegmentKind, start_s: i64, end_s: i64, provider: &str) -> Segment {
        Segment {
            kind,
            start_ms: start_s * SECOND,
            end_ms: end_s * SECOND,
            provider: provider.to_owned(),
            confidence: 1.0,
        }
    }

    fn valid(
        kind: SegmentKind,
        start: i64,
        end: Option<i64>,
        confidence: f64,
        reference: Option<i64>,
    ) -> Option<Segment> {
        let mut candidate = c("source", kind, start, end);
        candidate.confidence = confidence;
        candidate.reference_duration_ms = reference.map(|r| r * SECOND);
        validate(&candidate, EPISODE.duration_ms)
    }

    #[test]
    fn validation_covers_intro_length_location_credits_boundary_and_confidence() {
        use SegmentKind::*;
        assert!(valid(Intro, -1, Some(60), 1.0, None).is_none());
        assert!(valid(Intro, 0, Some(4), 1.0, None).is_none());
        assert!(valid(Intro, 0, Some(5), 1.0, None).is_some());
        assert!(valid(Intro, 0, Some(180), 1.0, None).is_some());
        assert!(valid(Intro, 0, Some(181), 1.0, None).is_none());
        assert!(valid(Intro, 1201, Some(1261), 1.0, None).is_none());
        assert!(valid(Recap, 50, Some(50), 1.0, None).is_none());
        assert!(valid(Recap, 50, Some(3100), 1.0, None).is_none());
        assert!(valid(Recap, 0, None, 1.0, None).is_none());
        assert!(valid(Credits, 1799, Some(3000), 1.0, None).is_none());
        assert!(valid(Credits, 1800, Some(2700), 1.0, None).is_some());
        assert!(valid(Credits, 1800, Some(2699), 1.0, None).is_none());
        assert_eq!(
            valid(Credits, 2850, None, 1.0, None).unwrap().end_ms,
            EPISODE.duration_ms
        );
        assert!(valid(Intro, 0, Some(60), f64::NAN, None).is_none());
        assert!(valid(Intro, 0, Some(60), 0.39, None).is_none());
        assert!(valid(Intro, 0, Some(60), 0.4, None).is_some());
        assert!(valid(Intro, 0, Some(60), 0.7, Some(3031)).is_none());
        assert_eq!(
            valid(Intro, 0, Some(60), 0.8, Some(3031))
                .unwrap()
                .confidence,
            0.4
        );
        assert_eq!(
            valid(Intro, 0, Some(60), 0.7, Some(3030))
                .unwrap()
                .confidence,
            0.7
        );
        assert!(validate(&c("x", Intro, 0, Some(60)), 0).is_none());
    }

    #[test]
    fn per_type_priority_fills_holes_and_retains_multiple_disjoint_recaps() {
        use SegmentKind::*;
        let user = [c("user", Intro, 0, Some(60))];
        let server = [
            c("server", Intro, 5, Some(75)),
            c("server", Recap, 65, Some(100)),
            c("server", Recap, 110, Some(130)),
        ];
        let introdb = [c("introdb", Credits, 2850, None)];
        let result = select(
            &["user", "server", "introdb"],
            &[Some(&user), Some(&server), Some(&introdb)],
            EPISODE.duration_ms,
        );
        let providers: Vec<&str> = result
            .segments
            .iter()
            .map(|s| s.provider.as_str())
            .collect();
        assert_eq!(providers, ["user", "server", "server", "introdb"]);
        assert_eq!(result.segments.last().unwrap().end_ms, EPISODE.duration_ms);
        assert_eq!(result.decided, 4);
    }

    #[test]
    fn invalid_high_priority_intervals_fall_back_and_spoofed_provider_never_wins() {
        use SegmentKind::*;
        let first = [
            c("user", Intro, 0, Some(60)),
            c("theintrodb", Intro, 0, Some(200)),
        ];
        let second = [c("introdb", Intro, 10, Some(70))];
        let result = select(
            &["theintrodb", "introdb"],
            &[Some(&first), Some(&second)],
            EPISODE.duration_ms,
        );
        assert_eq!(result.segments.len(), 1);
        assert_eq!(result.segments[0].provider, "introdb");
    }

    #[test]
    fn overlapping_versions_from_one_provider_keep_the_most_confident() {
        let mut low = c("p", SegmentKind::Intro, 0, Some(60));
        low.confidence = 0.5;
        let high = c("p", SegmentKind::Intro, 10, Some(70));
        let reply = [low, high];
        let result = select(&["p"], &[Some(&reply)], EPISODE.duration_ms);
        assert_eq!(result.segments.len(), 1);
        assert_eq!(result.segments[0].start_ms, 10 * SECOND);
    }

    #[test]
    fn touching_windows_survive_but_a_lower_confidence_bridge_does_not() {
        let intro = |a, b| c("p", SegmentKind::Intro, a, Some(b));
        let mut bridge = intro(0, 120);
        bridge.confidence = 0.6;
        let reply = [bridge, intro(90, 120), intro(30, 90), intro(0, 30)];
        let (_, chosen) = select_candidates(&["p"], &[Some(&reply)], EPISODE.duration_ms);
        assert_eq!(chosen.len(), 3);
        for ((original, segment), expected) in chosen.iter().zip(reply[1..].iter().rev()) {
            assert!(std::ptr::eq(*original, expected));
            assert_eq!(segment.start_ms, expected.start_ms);
        }
    }

    #[test]
    fn decided_segments_publish_before_a_slow_lower_priority_provider() {
        let server = [c("server", SegmentKind::Intro, 10, Some(70))];
        let partial = select(
            &["server", "theintrodb"],
            &[Some(&server), None],
            EPISODE.duration_ms,
        );
        // Intro settled by the top provider; other kinds still wait.
        assert_eq!(partial.decided, 1);
        assert_eq!(partial.segments.len(), 1);
        let slow = [
            c("theintrodb", SegmentKind::Intro, 0, Some(50)),
            c("theintrodb", SegmentKind::Credits, 2900, None),
        ];
        let done = select(
            &["server", "theintrodb"],
            &[Some(&server), Some(&slow)],
            EPISODE.duration_ms,
        );
        let got: Vec<(SegmentKind, &str)> = done
            .segments
            .iter()
            .map(|s| (s.kind, s.provider.as_str()))
            .collect();
        assert_eq!(
            got,
            [
                (SegmentKind::Intro, "server"),
                (SegmentKind::Credits, "theintrodb")
            ]
        );
    }

    #[test]
    fn lower_priority_results_wait_for_a_pending_higher_provider() {
        let fast = [c("theintrodb", SegmentKind::Intro, 0, Some(50))];
        let pending = select(
            &["server", "theintrodb"],
            &[None, Some(&fast)],
            EPISODE.duration_ms,
        );
        assert_eq!(pending.decided, 0);
        assert!(pending.segments.is_empty());
        let after = select(
            &["server", "theintrodb"],
            &[Some(&[]), Some(&fast)],
            EPISODE.duration_ms,
        );
        assert_eq!(after.segments[0].provider, "theintrodb");
    }

    #[test]
    fn http_failures_map_to_categories() {
        assert_eq!(failure_for_status(401), Failure::Unauthorized);
        assert_eq!(failure_for_status(403), Failure::Unauthorized);
        assert_eq!(failure_for_status(429), Failure::RateLimited);
        assert_eq!(failure_for_status(503), Failure::Unavailable);
    }

    #[test]
    fn cache_keeps_raw_null_end_and_short_ttl_for_empty_results() {
        let raw = [c("introdb", SegmentKind::Credits, 2850, None)];
        let day = 24 * HOUR_MS;
        assert_eq!(
            cached_segments(6 * day, &raw, 3_000_000).unwrap()[0].end_ms,
            3_000_000
        );
        // Same duration bucket, different exact file: null end follows the file.
        assert_eq!(
            cached_segments(0, &raw, 3_004_000).unwrap()[0].end_ms,
            3_004_000
        );
        assert!(cached_segments(7 * day, &raw, 3_000_000).is_none());
        assert!(cached_segments(-1, &raw, 3_000_000).is_none());
        assert!(cached_segments(HOUR_MS - 1, &[], 3_000_000).is_some());
        assert!(cached_segments(HOUR_MS, &[], 3_000_000).is_none());
        // A boundary that no longer fits this file forces a lookup.
        let intro = [c("p", SegmentKind::Intro, 0, Some(60))];
        assert!(cached_segments(0, &intro, 50_000).is_none());
    }

    #[test]
    fn queries_without_duration_or_exact_episode_are_not_looked_up() {
        assert!(EPISODE.can_lookup());
        assert!(!Query {
            episode: None,
            ..EPISODE
        }
        .can_lookup());
        assert!(!Query {
            episode: Some(0),
            ..EPISODE
        }
        .can_lookup());
        assert!(!Query {
            duration_ms: 0,
            ..EPISODE
        }
        .can_lookup());
        let movie = Query {
            kind: MediaKind::Movie,
            season: None,
            episode: None,
            duration_ms: 1,
        };
        assert!(movie.can_lookup());
    }

    fn controller(
        settings: SkipSettings,
        query: Query,
        next: bool,
        segments: Vec<Segment>,
    ) -> SkipController {
        let mut c = SkipController::new(query, settings, next);
        c.set_segments(segments);
        c
    }

    fn with(f: impl FnOnce(&mut SkipSettings)) -> SkipSettings {
        let mut s = SkipSettings::default();
        f(&mut s);
        s
    }

    fn intro() -> Segment {
        seg(SegmentKind::Intro, 10, 70, "theintrodb")
    }
    fn recap() -> Segment {
        seg(SegmentKind::Recap, 0, 10, "introdb")
    }
    fn credits() -> Segment {
        seg(SegmentKind::Credits, 2880, 3000, "publicmetadb")
    }

    #[test]
    fn button_mode_uses_half_open_intervals_and_off_never_offers() {
        let c = controller(
            with(|s| s.intro = SkipMode::Button),
            EPISODE,
            false,
            vec![intro()],
        );
        assert!(c.at(9_000).is_none());
        assert!(!c.at(10_000).unwrap().automatic);
        assert!(c.at(70_000).is_none());
        let off = controller(
            with(|s| s.intro = SkipMode::Off),
            EPISODE,
            false,
            vec![intro()],
        );
        assert!(off.at(20_000).is_none());
        let preview = controller(
            SkipSettings::default(),
            EPISODE,
            false,
            vec![seg(SegmentKind::Preview, 0, 30, "p")],
        );
        assert!(preview.at(5_000).is_none());
    }

    #[test]
    fn start_checks_only_real_playback_and_reopens_a_missed_intro() {
        use PlaybackStep::*;
        let s = seg(SegmentKind::Intro, 1, 60, "manual");
        let mut c = controller(SkipSettings::default(), EPISODE, false, vec![s.clone()]);
        let tick = |c: &mut SkipController, pos, playing, now| {
            c.poll(pos, EPISODE.duration_ms, playing, now, Some(false))
        };
        c.start(600_000, None);
        assert_eq!(tick(&mut c, 999, true, 0), Wait);
        assert_eq!(tick(&mut c, 1000, false, 1), Wait);
        assert_eq!(tick(&mut c, 1000, true, 2), Seek(600_000));
        assert_eq!(tick(&mut c, 597_000, true, 3), Wait);
        assert!(matches!(tick(&mut c, 2000, true, 3000), Offer(_)));
        c.start(600_000, None);
        c.manual_seek();
        assert!(matches!(tick(&mut c, 2000, true, 4000), Offer(_)));
        c.start(s.end_ms, Some(s));
        assert_eq!(tick(&mut c, 1000, true, 0), Seek(60_000));
        assert_eq!(tick(&mut c, 2000, true, 1999), Wait);
        assert_eq!(tick(&mut c, 3000, true, 2000), Seek(60_000));
        assert_eq!(tick(&mut c, 4000, true, 3999), Wait);
        assert!(matches!(tick(&mut c, 5000, true, 4000), Offer(a) if a.automatic));
    }

    #[test]
    fn skip_retries_four_times_including_first_and_rejection_never_loops() {
        use PlaybackStep::*;
        let mut c = controller(SkipSettings::default(), EPISODE, false, vec![intro()]);
        let tick = |c: &mut SkipController, now| {
            c.poll(20_000, EPISODE.duration_ms, true, now, Some(false))
        };
        c.activate(c.at(20_000).unwrap(), 0);
        for now in [1500, 3000, 4500] {
            assert_eq!(tick(&mut c, now - 1), Wait);
            assert_eq!(tick(&mut c, now), Seek(70_000));
        }
        assert_eq!(tick(&mut c, 5999), Wait);
        let Offer(button) = tick(&mut c, 6000) else {
            panic!()
        };
        assert!(!button.automatic);
        c.activate(button, 6001);
        c.seek_failed();
        assert!(matches!(tick(&mut c, 6002), Offer(a) if !a.automatic));
        c.activate(c.at(20_000).unwrap(), 6003);
        assert_eq!(c.poll(69_000, EPISODE.duration_ms, true, 6004, None), Wait);
        assert_eq!(tick(&mut c, 9000), Wait);
    }

    #[test]
    fn credits_wait_for_neighbours_but_intro_does_not() {
        use PlaybackStep::*;
        let mut c = controller(
            SkipSettings::default(),
            EPISODE,
            false,
            vec![intro(), credits()],
        );
        assert!(matches!(c.poll(20_000, 3_000_000, true, 0, None), Offer(_)));
        assert_eq!(c.poll(2_940_000, 3_000_000, true, 0, None), Wait);
        assert!(
            matches!(c.poll(2_940_000, 3_000_000, true, 1, Some(true)), Offer(a) if a.kind == ActionKind::NextEpisode)
        );
        assert!(
            matches!(c.poll(2_940_000, 3_000_000, true, 2, Some(false)), Offer(a) if a.kind == ActionKind::Seek)
        );
    }

    #[test]
    fn auto_intro_and_recap_seek_once_with_independent_modes() {
        let settings = with(|s| s.recap = SkipMode::Auto);
        let mut c = controller(settings, EPISODE, false, vec![recap(), intro()]);
        let action = c.at(20_000).unwrap();
        assert!(action.automatic);
        assert_eq!(action.kind, ActionKind::Seek);
        assert_eq!(action.target_ms(), 70_000);
        c.mark_handled(&action);
        assert!(c.at(21_000).is_none());
        assert_eq!(c.at(5_000).unwrap().segment.kind, SegmentKind::Recap);
        c.unmark_handled(&action.segment);
        assert!(c.at(21_000).unwrap().automatic);
    }

    #[test]
    fn first_episode_exception_shows_intro_button_but_recap_still_auto_skips() {
        let first = Query {
            episode: Some(1),
            ..EPISODE
        };
        let settings = with(|s| s.recap = SkipMode::Auto);
        let c = controller(settings, first, false, vec![recap(), intro()]);
        assert!(!c.at(20_000).unwrap().automatic);
        assert!(c.at(5_000).unwrap().automatic);
        let disabled = controller(
            SkipSettings {
                first_episode_exception: false,
                ..settings
            },
            first,
            false,
            vec![intro()],
        );
        assert!(disabled.at(20_000).unwrap().automatic);
        let later = controller(
            settings,
            Query {
                season: Some(2),
                ..first
            },
            false,
            vec![intro()],
        );
        assert!(later.at(20_000).unwrap().automatic);
    }

    #[test]
    fn credits_advance_only_with_a_next_episode_and_credits_to_file_end() {
        let settings = SkipSettings::default();
        let mut next = controller(settings, EPISODE, true, vec![credits()]);
        assert_eq!(next.at(2_940_000).unwrap().kind, ActionKind::NextEpisode);
        let last = controller(settings, EPISODE, false, vec![credits()]);
        assert_eq!(last.at(2_940_000).unwrap().kind, ActionKind::Seek);
        let bounded = seg(SegmentKind::Credits, 2880, 2940, "introdb");
        next.set_segments(vec![bounded]);
        let action = next.at(2_880_000).unwrap();
        assert_eq!(action.kind, ActionKind::Seek);
        assert_eq!(action.target_ms(), 2_940_000);
    }

    #[test]
    fn a_failed_automatic_action_becomes_a_manual_retry_and_never_loops() {
        let mut c = controller(SkipSettings::default(), EPISODE, false, vec![intro()]);
        let action = c.at(20_000).unwrap();
        c.mark_handled(&action);
        c.retry(&action);
        assert!(!c.at(21_000).unwrap().automatic);
    }

    #[test]
    fn opening_intro_at_start_only_for_auto_and_not_first_episode() {
        let opening = seg(SegmentKind::Intro, 0, 85, "manual");
        let auto = SkipSettings::default();
        let c = controller(auto, EPISODE, false, vec![opening.clone()]);
        assert_eq!(c.auto_intro_at_start(), Some(&opening));
        // Cold open before the intro: do not skip the beginning.
        assert!(controller(auto, EPISODE, false, vec![intro()])
            .auto_intro_at_start()
            .is_none());
        let button = with(|s| s.intro = SkipMode::Button);
        assert!(controller(button, EPISODE, false, vec![opening.clone()])
            .auto_intro_at_start()
            .is_none());
        let first = Query {
            episode: Some(1),
            ..EPISODE
        };
        assert!(controller(auto, first, false, vec![opening])
            .auto_intro_at_start()
            .is_none());
    }

    #[test]
    fn prefetch_limit_only_for_credits_that_will_auto_advance() {
        let auto = SkipSettings::default();
        let mut c = controller(auto, EPISODE, true, vec![credits()]);
        assert_eq!(c.auto_next_credits(), Some(&credits()));
        let action = c.at(2_940_000).unwrap();
        c.mark_handled(&action);
        assert!(c.auto_next_credits().is_none());
        assert!(controller(auto, EPISODE, false, vec![credits()])
            .auto_next_credits()
            .is_none());
        let button = with(|s| s.credits = SkipMode::Button);
        assert!(controller(button, EPISODE, true, vec![credits()])
            .auto_next_credits()
            .is_none());
    }

    #[test]
    fn manual_credits_follow_distance_from_end_and_intro_defaults_to_zero() {
        let mark = ManualMark {
            intro_start_ms: None,
            intro_end_ms: Some(90_000),
            credits_from_end_ms: Some(120_000),
        };
        let a = mark.segments_for(2_400_000);
        assert_eq!((a[0].start_ms, a[0].end_ms), (0, 90_000));
        assert_eq!((a[1].start_ms, a[1].end_ms), (2_280_000, 2_400_000));
        let b = mark.segments_for(2_460_000);
        assert_eq!(b[1].start_ms, 2_340_000);
        // Credits cannot start before the intro ends; out-of-range values drop.
        let clash = ManualMark {
            intro_end_ms: Some(100_000),
            credits_from_end_ms: Some(150_000),
            ..mark
        };
        assert_eq!(clash.segments_for(200_000).len(), 1);
        for start in [i64::MIN, -1, 90_000, 95_000] {
            let invalid = ManualMark {
                intro_start_ms: Some(start),
                ..mark
            };
            assert_eq!(invalid.segments_for(2_400_000), a);
        }
        assert!(ManualMark::default().is_empty());
        assert!(ManualMark {
            intro_end_ms: Some(10),
            ..Default::default()
        }
        .segments_for(10)
        .is_empty());
    }

    #[test]
    fn manual_keys_share_a_season_and_manual_marks_replace_same_kind() {
        assert_eq!(manual_mark_key("show", &EPISODE), "show#s1");
        assert_eq!(
            manual_mark_key(
                "show",
                &Query {
                    season: None,
                    ..EPISODE
                }
            ),
            "show#s0"
        );
        let movie = Query {
            kind: MediaKind::Movie,
            season: None,
            episode: None,
            duration_ms: 1,
        };
        assert_eq!(manual_mark_key("film", &movie), "film");
        let resolved = vec![recap(), intro(), credits()];
        let manual = vec![seg(SegmentKind::Intro, 0, 90, "manual")];
        let merged = merge_manual(resolved.clone(), manual);
        let got: Vec<(SegmentKind, &str)> = merged
            .iter()
            .map(|s| (s.kind, s.provider.as_str()))
            .collect();
        assert_eq!(
            got,
            [
                (SegmentKind::Recap, "introdb"),
                (SegmentKind::Intro, "manual"),
                (SegmentKind::Credits, "publicmetadb")
            ]
        );
        assert_eq!(merge_manual(resolved.clone(), Vec::new()), resolved);
    }

    fn chapter(name: &str, start_s: i64, marker: Option<&str>) -> ServerChapter {
        ServerChapter {
            name: name.to_owned(),
            start_ms: start_s * SECOND,
            marker: marker.map(str::to_owned),
        }
    }

    #[test]
    fn server_media_segments_win_over_emby_chapter_markers() {
        let media = [
            ServerMediaSegment {
                kind: "Intro".into(),
                start_ms: 5_000,
                end_ms: 65_000,
            },
            ServerMediaSegment {
                kind: "Outro".into(),
                start_ms: 2_900_000,
                end_ms: 3_003_000,
            },
            ServerMediaSegment {
                kind: "Commercial".into(),
                start_ms: 0,
                end_ms: 1,
            },
        ];
        let got = server_candidates(&media, &[chapter("x", 0, Some("IntroStart"))], 3_000_000);
        assert_eq!(got.len(), 2);
        assert_eq!(got[1].kind, SegmentKind::Credits);
        assert_eq!(got[1].end_ms, Some(3_000_000), "rounded end is clamped");
        let far = [ServerMediaSegment {
            kind: "outro".into(),
            start_ms: 2_900_000,
            end_ms: 3_005_000,
        }];
        assert_eq!(
            server_candidates(&far, &[], 3_000_000)[0].end_ms,
            Some(3_005_000)
        );
    }

    #[test]
    fn emby_markers_need_both_intro_ends_and_credits_run_to_the_end() {
        let chapters = [
            chapter("", 0, Some("Chapter")),
            chapter("", 10, Some("introstart")),
            chapter("", 70, Some("IntroEnd")),
            chapter("", 2850, Some("CreditsStart")),
        ];
        let got = server_candidates(&[], &chapters, 3_000_000);
        assert_eq!(
            got,
            [
                c(SERVER_PROVIDER, SegmentKind::Intro, 10, Some(70)),
                c(SERVER_PROVIDER, SegmentKind::Credits, 2850, None),
            ]
        );
        let half = server_candidates(&[], &chapters[..2], 3_000_000);
        assert!(half.is_empty());
    }

    #[test]
    fn chapter_names_detect_kinds_with_word_boundaries() {
        assert_eq!(chapter_kind("OP"), Some(SegmentKind::Intro));
        assert_eq!(chapter_kind("  Opening Theme"), Some(SegmentKind::Intro));
        assert_eq!(chapter_kind("op2"), Some(SegmentKind::Intro));
        assert_eq!(chapter_kind("片头：歌曲"), Some(SegmentKind::Intro));
        assert_eq!(chapter_kind("Introduction"), Some(SegmentKind::Intro));
        assert_eq!(chapter_kind("Operation"), None);
        assert_eq!(chapter_kind("Editor's cut"), None);
        assert_eq!(chapter_kind("ED"), Some(SegmentKind::Credits));
        assert_eq!(chapter_kind("End Credits"), Some(SegmentKind::Credits));
        assert_eq!(chapter_kind("片尾"), Some(SegmentKind::Credits));
        assert_eq!(chapter_kind("Previously on"), Some(SegmentKind::Recap));
        assert_eq!(chapter_kind("前情提要"), Some(SegmentKind::Recap));
        assert_eq!(chapter_kind("Preview"), Some(SegmentKind::Preview));
        assert_eq!(chapter_kind("次回予告"), Some(SegmentKind::Preview));
        assert_eq!(chapter_kind("Chapter 3"), None);
    }

    #[test]
    fn chapter_names_run_to_next_chapter_and_skip_markers() {
        let chapters = [
            chapter("Part A", 90, None),
            chapter("Opening", 0, Some("Chapter")),
            chapter("Intro", 10, Some("IntroStart")),
            chapter("Ending", 2850, None),
        ];
        let got = chapter_name_candidates(&chapters);
        assert_eq!(got.len(), 2);
        assert_eq!(
            (got[0].kind, got[0].start_ms, got[0].end_ms),
            (SegmentKind::Intro, 0, Some(90_000))
        );
        assert_eq!((got[1].kind, got[1].end_ms), (SegmentKind::Credits, None));
        assert_eq!(got[0].confidence, 0.6);
        // An intro as the last chapter has no end and is dropped.
        assert!(chapter_name_candidates(&[chapter("OP", 0, None)]).is_empty());
    }
}
