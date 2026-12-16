//! One known-length download. The host checks the ownership, generation and
//! committed prefix; this does not replace restart reconciliation in downloads.
use crate::emby_playback::{classify_status, ResolveError};

const INVALID: i32 = ResolveError::InvalidResponse as i32;
const VALIDATOR_MISMATCH: i32 = -12;
const INCOMPLETE_BODY: i32 = -13;
const UNSATISFIABLE: i32 = -14;

#[repr(i32)]
pub(crate) enum Decision {
    StageFresh = 1,
    StageAppend = 2,
    VerifyWholeFile = 3,
}

pub(crate) struct Response {
    pub status: i32,
    pub partial: i64,
    pub expected_total: i64,
    pub content_range: Option<(i64, i64, i64)>,
    pub content_length: i64,
    pub strong_match: bool,
}

impl Response {
    /// None is preflight; afterwards count this response's body, not the
    /// cumulative file. Recheck the same headers even on clean EOF.
    pub fn decide(self, body: Option<(i64, bool)>) -> Result<Decision, i32> {
        // A 416 cannot prove the local copy is current, even for an equal size.
        match self.status {
            416 => return Err(UNSATISFIABLE),
            206 => (),
            status => classify_status(status).map_err(|err| err as i32)?,
        }
        let total = self.expected_total;
        if total <= 0 || !(0..=total).contains(&self.partial) || self.content_length <= 0 {
            return Err(INVALID);
        }
        let plan = match (self.status, self.content_range) {
            // The server may ignore Range or fail If-Range. Preserve the old
            // prefix and stage the full representation separately.
            (200, None) if self.content_length == total => Decision::StageFresh,
            // Only a single open-ended request, bytes=partial-, is supported.
            (206, Some((first, last, size)))
                if self.partial > 0
                    && first == self.partial
                    && size == total
                    && last.checked_add(1) == Some(total)
                    && first.checked_add(self.content_length) == Some(total) =>
            {
                if !self.strong_match {
                    return Err(VALIDATOR_MISMATCH);
                }
                Decision::StageAppend
            }
            _ => return Err(INVALID),
        };
        match body {
            None => Ok(plan),
            Some((bytes, true)) if bytes == self.content_length => Ok(Decision::VerifyWholeFile),
            Some(_) => Err(INCOMPLETE_BODY),
        }
    }
}

#[cfg(test)]
mod tests {
    use crate::abi::viora_range_status_v1 as status;

    #[test]
    fn only_a_strongly_bound_exact_suffix_can_extend_the_prefix() {
        let resume = |start, end, total, len, matched, bytes, done| {
            status(
                206, 1024, 2507, start, end, total, len, matched, bytes, done,
            )
        };
        assert_eq!(resume(1024, 2506, 2507, 1483, 1, -1, 0), 2);
        assert_eq!(resume(1024, 2506, 2507, 1483, 1, 1483, 1), 3);
        for (bytes, done) in [(-1, 0), (1483, 1)] {
            assert_eq!(resume(1024, 2506, 2507, 1483, 0, bytes, done), -12);
            assert_eq!(resume(1024, 2506, 2507, 1483, 2, bytes, done), -9);
            for (first, last, total, len) in [
                (-1, -1, -1, 1483),
                (1023, 2506, 2507, 1484),
                (1025, 2506, 2507, 1482),
                (1024, 2505, 2507, 1482),
                (1024, 2507, 2507, 1484),
                (1024, 2506, 2508, 1483),
                (1024, 2506, 2507, 1482),
                (1024, 2506, 2507, -1),
            ] {
                assert_eq!(resume(first, last, total, len, 1, bytes, done), -9);
            }
        }
        assert_eq!(status(206, 0, 4, 0, 3, 4, 4, 1, 4, 1), -9);
    }

    #[test]
    fn ignored_range_always_stages_fresh_and_never_counts_the_old_prefix() {
        for partial in [0, 1024, 2507] {
            assert_eq!(status(200, partial, 2507, -1, -1, -1, 2507, 0, -1, 0), 1);
            assert_eq!(status(200, partial, 2507, -1, -1, -1, 2507, 0, 2507, 1), 3);
        }
        assert_eq!(status(200, 1024, 2507, -1, -1, -1, 2507, 1, 1483, 1), -13);
        assert_eq!(status(200, 1024, 2507, -1, -1, -1, 1483, 1, -1, 0), -9);
        assert_eq!(status(200, 1024, 2507, 0, 2506, 2507, 2507, 1, -1, 0), -9);
    }

    #[test]
    fn interruption_even_after_the_last_byte_does_not_verify() {
        for (received, done) in [(0, 0), (1, 1), (3, 1), (2, 0)] {
            assert_eq!(status(206, 1, 3, 1, 2, 3, 2, 1, received, done), -13);
        }
        for (received, done) in [(-1, 1), (-2, 0), (2, 2)] {
            assert_eq!(status(206, 1, 3, 1, 2, 3, 2, 1, received, done), -9);
        }
        for (failure, verdict) in [(-1, -2), (-2, -3), (-3, -4), (302, -9), (503, -8)] {
            assert_eq!(status(failure, 1, 3, 1, 2, 3, 2, 1, 2, 1), verdict);
        }
    }

    #[test]
    fn unsatisfiable_range_cannot_promote_a_stale_or_equal_length_copy() {
        for size in [-1, 1023, 1024, 2507] {
            assert_eq!(status(416, 1024, 1024, -1, -1, size, 0, 0, -1, 0), -14);
            assert_eq!(status(416, 1024, 2507, -1, -1, size, 0, 1, 0, 1), -14);
        }
    }

    #[test]
    fn inclusive_last_byte_and_prefix_arithmetic_never_wrap() {
        let n = i64::MAX;
        let last = |end, len| status(206, n - 1, n, n - 1, end, n, len, 1, len, 1);
        assert_eq!(last(n - 1, 1), 3);
        assert_eq!(last(n, 1), -9);
        assert_eq!(last(n - 1, 2), -9);
        for (prefix, size) in [(-1, 4), (5, 4), (0, 0), (0, -1)] {
            assert_eq!(status(200, prefix, size, -1, -1, -1, size, 0, -1, 0), -9);
        }
    }
}
