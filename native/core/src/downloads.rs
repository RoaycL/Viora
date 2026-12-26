//! Reconcile one offline record on restart, not an active transfer. The host
//! enforces visibility, checks nested item/source ownership before flattening
//! the index, and rechecks the selection generation after inspecting storage.
//! No paths, credentials, file operations or permission to delete/rename here.

/// Opaque IDs, including the stable server-bound account scope. Do not join
/// them with a separator or substitute a different version of the same item.
#[derive(Clone, Copy, PartialEq, Eq)]
pub struct Key<'a> {
    pub server: &'a str,
    pub account: &'a str,
    pub item: &'a str,
    pub source: &'a str,
}

#[derive(Clone, Copy, PartialEq, Eq)]
pub enum Saved {
    Queued,
    Downloading,
    Paused,
    Failed,
    /// Only a committed record carries an authoritative received count.
    Done {
        received: i64,
    },
}

/// Inspect the exact selected copy in app-owned storage. Report missing
/// only on confirmed absence, not a stat failure or an unmounted volume.
#[derive(Clone, Copy)]
pub enum File {
    Missing,
    Unavailable,
    Part(i64),
    /// The host checks integrity/ownership on the same open file that would
    /// be played. Existence, a matching name or length alone is not proof.
    Final {
        bytes: i64,
        verified: bool,
    },
}

#[must_use]
#[derive(Debug, PartialEq, Eq)]
pub enum Offline {
    /// The only outcome that counts as completed or permits offline play.
    Ready {
        bytes: i64,
    },
    Paused {
        received: i64,
    },
    Failed {
        received: i64,
    },
    WrongCopy,
    InvalidIdentity,
    InvalidSize,
    Missing,
    Unavailable,
    Unverified,
    /// A crash may leave a rename and index write out of sync.
    Uncommitted,
}

/// `total` is the persisted transfer length, not a UI percentage or the
/// Content-Length of a single range. The host must check conversions to i64.
/// No addition, rounding, or clamping can turn a partial file into a full one.
pub fn reconcile(
    selected: Key<'_>,
    recorded: Key<'_>,
    state: Saved,
    total: Option<i64>,
    file: File,
) -> Offline {
    use Offline::*;
    if selected != recorded {
        return WrongCopy;
    }
    if [
        recorded.server,
        recorded.account,
        recorded.item,
        recorded.source,
    ]
    .iter()
    .any(|id| id.is_empty() || id.trim() != *id || id.chars().any(char::is_control))
    {
        return InvalidIdentity;
    }
    reconcile_owned(state, total, file)
}

// Scalar hosts compare and validate the IDs locally before calling the ABI.
// An identity result must never be inferred from a file name or byte count.
pub(crate) fn reconcile_owned(state: Saved, total: Option<i64>, file: File) -> Offline {
    use Offline::*;
    if total.is_some_and(|n| n <= 0) {
        return InvalidSize;
    }
    match (state, file) {
        (_, File::Unavailable) => Unavailable,
        (Saved::Done { .. }, File::Missing) => Missing,
        (Saved::Done { received }, File::Final { bytes, verified }) => {
            if bytes <= 0 || received != bytes || total.is_some_and(|n| n != bytes) {
                InvalidSize
            } else if !verified || total.is_none() {
                Unverified
            } else {
                Ready { bytes }
            }
        }
        (Saved::Done { .. }, File::Part(_)) | (_, File::Final { .. }) => Uncommitted,
        (_, partial @ (File::Part(_) | File::Missing)) => {
            // Like downloads.dart, use the actual .part length, not a stale
            // progress sample. Even 100% still needs separate finalization.
            let received = if let File::Part(n) = partial { n } else { 0 };
            if received < 0 || total.is_some_and(|n| received > n) {
                InvalidSize
            } else if state == Saved::Failed {
                Failed { received }
            } else {
                Paused { received }
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use Offline::*;

    const KEY: Key<'_> = Key {
        server: "one",
        account: "scope",
        item: "film",
        source: "v1",
    };
    const DONE: Saved = Saved::Done { received: 4000 };
    const FINAL: File = File::Final {
        bytes: 4000,
        verified: true,
    };

    #[test]
    fn same_title_is_not_the_same_download() {
        for other in [
            Key {
                server: "two",
                ..KEY
            },
            Key {
                account: "guest",
                ..KEY
            },
            Key {
                item: "other",
                ..KEY
            },
            Key {
                source: "v2",
                ..KEY
            },
        ] {
            assert_eq!(reconcile(KEY, other, DONE, Some(4000), FINAL), WrongCopy);
            assert_eq!(
                reconcile(KEY, other, Saved::Paused, None, File::Part(5)),
                WrongCopy
            );
        }
        let blank = Key {
            account: " ",
            ..KEY
        };
        assert_eq!(
            reconcile(blank, blank, DONE, Some(4000), FINAL),
            InvalidIdentity
        );
    }

    #[test]
    fn restart_uses_durable_part_and_does_not_restart_the_queue() {
        for state in [Saved::Queued, Saved::Downloading, Saved::Paused] {
            assert_eq!(
                reconcile(KEY, KEY, state, None, File::Part(70)),
                Paused { received: 70 }
            );
            assert_eq!(
                reconcile(KEY, KEY, state, Some(80), File::Missing),
                Paused { received: 0 }
            );
            assert_eq!(
                reconcile(KEY, KEY, state, None, File::Unavailable),
                Unavailable
            );
        }
        assert_eq!(
            reconcile(KEY, KEY, Saved::Failed, Some(80), File::Part(70)),
            Failed { received: 70 }
        );
    }

    #[test]
    fn neither_side_of_a_crash_during_rename_can_promote_a_partial() {
        let full = File::Part(4000);
        assert_eq!(
            reconcile(KEY, KEY, Saved::Paused, Some(4000), full),
            Paused { received: 4000 }
        );
        assert_eq!(reconcile(KEY, KEY, DONE, Some(4000), full), Uncommitted);
        assert_eq!(
            reconcile(KEY, KEY, Saved::Paused, Some(4000), FINAL),
            Uncommitted
        );
        assert_eq!(
            reconcile(KEY, KEY, DONE, Some(4000), FINAL),
            Ready { bytes: 4000 }
        );
    }

    #[test]
    fn finished_index_does_not_mask_storage_or_integrity_failures() {
        assert_eq!(
            reconcile(KEY, KEY, DONE, Some(4000), File::Missing),
            Missing
        );
        assert_eq!(
            reconcile(KEY, KEY, DONE, Some(4000), File::Unavailable),
            Unavailable
        );
        let replaced = File::Final {
            bytes: 4000,
            verified: false,
        };
        assert_eq!(reconcile(KEY, KEY, DONE, Some(4000), replaced), Unverified);
        assert_eq!(reconcile(KEY, KEY, DONE, None, FINAL), Unverified);
    }

    #[test]
    fn all_counts_must_agree_without_wrapping_or_rounding() {
        for n in [i64::MIN, -1, 0, 3999, 4001, i64::MAX] {
            let file = File::Final {
                bytes: n,
                verified: true,
            };
            assert_eq!(reconcile(KEY, KEY, DONE, Some(4000), file), InvalidSize);
            assert_eq!(
                reconcile(KEY, KEY, Saved::Done { received: n }, Some(4000), FINAL),
                InvalidSize
            );
            assert_eq!(reconcile(KEY, KEY, DONE, Some(n), FINAL), InvalidSize);
        }
        assert_eq!(
            reconcile(KEY, KEY, Saved::Paused, Some(4000), File::Part(4001)),
            InvalidSize
        );
        assert_eq!(
            reconcile(KEY, KEY, Saved::Paused, None, File::Part(-1)),
            InvalidSize
        );
        let n = i64::MAX;
        let file = File::Final {
            bytes: n,
            verified: true,
        };
        assert_eq!(
            reconcile(KEY, KEY, Saved::Done { received: n }, Some(n - 1), file),
            InvalidSize
        );
        assert_eq!(
            reconcile(KEY, KEY, Saved::Done { received: n }, Some(n), file),
            Ready { bytes: n }
        );
    }
}
