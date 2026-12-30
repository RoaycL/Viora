//! Per-file binding for the core skip controller. No player handles or I/O.
use super::{skip_segment, SegmentType, SkipSegment};
use crate::models::{ItemKind, MediaItem};
use std::sync::{Arc, Mutex};
use viora_core::segments::{self as rules, ActionKind, PlaybackStep, SkipController};

#[derive(Clone, Copy, uniffi::Enum)]
pub enum SegmentMode {
    Auto,
    Button,
    Off,
}

impl From<SegmentMode> for rules::SkipMode {
    fn from(mode: SegmentMode) -> Self {
        match mode {
            SegmentMode::Auto => Self::Auto,
            SegmentMode::Button => Self::Button,
            SegmentMode::Off => Self::Off,
        }
    }
}

impl From<SkipSegment> for rules::Segment {
    fn from(s: SkipSegment) -> Self {
        Self {
            kind: match s.kind {
                SegmentType::Intro => rules::SegmentKind::Intro,
                SegmentType::Credits => rules::SegmentKind::Credits,
                SegmentType::Recap => rules::SegmentKind::Recap,
                SegmentType::Preview => rules::SegmentKind::Preview,
            },
            start_ms: s.start_ms,
            end_ms: s.end_ms,
            provider: s.provider,
            confidence: s.confidence,
        }
    }
}

#[derive(uniffi::Record)]
pub struct SkipAction {
    pub segment: SkipSegment,
    pub next_episode: bool,
    pub automatic: bool,
}

#[derive(uniffi::Record)]
pub struct SegmentDecision {
    /// A start correction or a retry. Do not activate the action again.
    pub seek_ms: Option<i64>,
    pub action: Option<SkipAction>,
}

#[derive(uniffi::Object)]
pub struct SegmentSession(Mutex<SkipController>);

#[uniffi::export]
impl SegmentSession {
    #[uniffi::constructor]
    pub fn new(
        item: Option<MediaItem>,
        intro: SegmentMode,
        recap: SegmentMode,
        credits: SegmentMode,
        first_episode_exception: bool,
    ) -> Arc<Self> {
        let query = rules::Query {
            kind: if item.as_ref().is_some_and(|i| i.kind == ItemKind::Episode) {
                rules::MediaKind::Episode
            } else {
                rules::MediaKind::Movie
            },
            season: item.as_ref().and_then(|i| i.season_number),
            episode: item.as_ref().and_then(|i| i.episode_number),
            duration_ms: 0,
        };
        let settings = rules::SkipSettings {
            intro: intro.into(),
            recap: recap.into(),
            credits: credits.into(),
            first_episode_exception,
        };
        Arc::new(Self(Mutex::new(SkipController::new(
            query, settings, false,
        ))))
    }

    pub fn set_segments(&self, segments: Vec<SkipSegment>) {
        self.0
            .lock()
            .unwrap()
            .set_segments(segments.into_iter().map(Into::into).collect());
    }

    pub fn auto_intro(&self) -> Option<SkipSegment> {
        self.0
            .lock()
            .unwrap()
            .auto_intro_at_start()
            .cloned()
            .map(skip_segment)
    }

    pub fn start(&self, target_ms: i64, intro: Option<SkipSegment>) {
        self.0
            .lock()
            .unwrap()
            .start(target_ms, intro.map(Into::into));
    }

    pub fn poll(
        &self,
        position_ms: i64,
        duration_ms: i64,
        playing: bool,
        now_ms: i64,
        has_next: Option<bool>,
    ) -> SegmentDecision {
        let (seek_ms, action) =
            match self
                .0
                .lock()
                .unwrap()
                .poll(position_ms, duration_ms, playing, now_ms, has_next)
            {
                PlaybackStep::Wait => (None, None),
                PlaybackStep::Seek(ms) => (Some(ms), None),
                PlaybackStep::Offer(a) => (
                    None,
                    Some(SkipAction {
                        segment: skip_segment(a.segment),
                        next_episode: a.kind == ActionKind::NextEpisode,
                        automatic: a.automatic,
                    }),
                ),
            };
        SegmentDecision { seek_ms, action }
    }

    pub fn activate(&self, action: SkipAction, now_ms: i64) {
        self.0.lock().unwrap().activate(
            rules::SkipAction {
                segment: action.segment.into(),
                kind: if action.next_episode {
                    ActionKind::NextEpisode
                } else {
                    ActionKind::Seek
                },
                automatic: action.automatic,
            },
            now_ms,
        );
    }

    pub fn ignore_segment(&self, segment: SkipSegment) {
        self.0.lock().unwrap().mark_handled(&rules::SkipAction {
            segment: segment.into(),
            kind: ActionKind::Seek,
            automatic: false,
        });
    }

    pub fn manual_seek(&self) {
        self.0.lock().unwrap().manual_seek();
    }

    pub fn seek_failed(&self) {
        self.0.lock().unwrap().seek_failed();
    }
}
