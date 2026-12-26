//! Operate on one serial event stream per player. Resolve network replies on
//! the owner thread or reacquire its lock after I/O; never lock across I/O.
use std::collections::BTreeMap;
use std::sync::Arc;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Event {
    Playing,
    Sample(u64),
    Seek(u64),
    Stop,
    Ended { duration_ms: u64 },
}

#[derive(Debug, PartialEq, Eq)]
pub struct Stop {
    /// Hosts bind this token to stable (account, item, source) at open time.
    pub generation: u64,
    pub position_ms: u64,
    /// True for natural completion only; host still checks autoplay policy.
    pub ended: bool,
}

#[derive(Default, PartialEq)]
enum Phase {
    #[default]
    Closed,
    Opening,
    Playing,
}

#[derive(Default)]
pub struct Sessions {
    generation: u64,
    position_ms: u64,
    phase: Phase,
}

impl Sessions {
    /// Capture the returned token before subscribing to any callbacks.
    /// The old stop must be sent using its own identity, not the new source.
    pub fn open(&mut self, start_ms: u64) -> Result<(u64, Option<Stop>), &'static str> {
        let next = self
            .generation
            .checked_add(1)
            .ok_or("session generation exhausted; replace player")?;
        let stop = self.finish(false);
        self.generation = next;
        self.position_ms = start_ms;
        self.phase = Phase::Opening;
        Ok((next, stop))
    }

    /// Reject stale callbacks and duplicates. A sample of zero can be a
    /// shutdown side effect; only an explicit seek can reset the bookmark.
    pub fn apply(&mut self, generation: u64, event: Event) -> Option<Stop> {
        if self.phase == Phase::Closed || generation != self.generation {
            return None;
        }
        match event {
            Event::Playing => self.phase = Phase::Playing,
            Event::Sample(ms) if self.phase == Phase::Playing && ms > 0 => self.position_ms = ms,
            Event::Seek(ms) if self.phase == Phase::Playing => self.position_ms = ms,
            Event::Stop => return self.finish(false),
            Event::Ended { duration_ms } => {
                if duration_ms > 0 {
                    self.position_ms = duration_ms;
                }
                return self.finish(true);
            }
            _ => {}
        }
        None
    }

    fn finish(&mut self, ended: bool) -> Option<Stop> {
        let was_playing = std::mem::take(&mut self.phase) == Phase::Playing;
        was_playing.then_some(Stop {
            generation: self.generation,
            position_ms: self.position_ms,
            ended,
        })
    }
}

/// Pending stop identity = (server-bound account scope, item), not a delimited
/// string or position. A live ticket owns the revision it actually sent. Equal
/// position after a second exit is still a new revision (no ABA).
#[derive(Default)]
pub struct PendingStops(BTreeMap<(String, String), Arc<u64>>);

pub struct Ticket {
    key: (String, String),
    revision: Arc<u64>,
}

/// Evidence after an ambiguous Emby/Jellyfin stop POST, never permission to
/// acknowledge or resend. Another session can write the same position.
#[must_use]
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum StopReadback {
    SamePosition,
    DifferentPosition,
    Unavailable,
    InvalidObservedTicks,
    UnencodablePosition,
    WrongOwner,
    NotCurrent,
}

impl Ticket {
    pub fn position_ms(&self) -> u64 {
        *self.revision
    }
}

impl PendingStops {
    pub fn put(&mut self, scope: &str, item: &str, position_ms: u64) -> Result<(), &'static str> {
        if scope.trim().is_empty() || item.trim().is_empty() {
            return Err("empty account scope or item");
        }
        self.0
            .insert((scope.into(), item.into()), Arc::new(position_ms));
        Ok(())
    }

    /// Capture before I/O. This snapshot neither authorizes a retry nor
    /// replaces durable storage. Keep it across an ambiguous write and GET.
    pub fn begin(&self, scope: &str, item: &str) -> Option<Ticket> {
        let key = (scope.into(), item.into());
        Some(Ticket {
            revision: self.0.get(&key)?.clone(),
            key,
        })
    }

    fn is_current(&self, ticket: &Ticket) -> bool {
        self.0
            .get(&ticket.key)
            .is_some_and(|r| Arc::ptr_eq(r, &ticket.revision))
    }

    /// After an unknown write, consume its original ticket without changing
    /// the queue. Supply the fresh GET's server-bound account scope and item,
    /// not the current UI selection. The host must reject stale operations.
    /// None means no usable observation; zero is an explicit server value.
    pub fn observe_emby_stop(
        &self,
        ticket: Ticket,
        scope: &str,
        item: &str,
        observed_ticks: Option<i64>,
    ) -> StopReadback {
        use StopReadback as R;
        if ticket.key.0 != scope || ticket.key.1 != item {
            return R::WrongOwner;
        }
        if !self.is_current(&ticket) {
            return R::NotCurrent;
        }
        let Some(sent_ticks) = i64::try_from(ticket.position_ms())
            .ok()
            .and_then(crate::emby_report_ticks)
        else {
            return R::UnencodablePosition;
        };
        match observed_ticks {
            None => R::Unavailable,
            Some(ticks) if ticks < 0 => R::InvalidObservedTicks,
            Some(ticks) if ticks == sent_ticks => R::SamePosition,
            Some(_) => R::DifferentPosition,
        }
    }

    /// Only for a confirmed write. False if superseded or already confirmed.
    pub fn acknowledge(&mut self, ticket: Ticket) -> bool {
        if self.is_current(&ticket) {
            self.0.remove(&ticket.key);
            true
        } else {
            false
        }
    }

    pub fn pending(&self) -> impl Iterator<Item = (&str, &str, u64)> {
        self.0
            .iter()
            .map(|((scope, item), pos)| (scope.as_str(), item.as_str(), **pos))
    }
}
