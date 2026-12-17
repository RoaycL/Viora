//! Known-length HTTP ranges. Downloads may restart; isolated media reads must
//! match exactly. The host checks ownership, generation and header integrity.
use crate::emby_playback::{classify_status, ResolveError};

const INVALID: i32 = ResolveError::InvalidResponse as i32;
const VALIDATOR_MISMATCH: i32 = -12;
const INCOMPLETE_BODY: i32 = -13;
const UNSATISFIABLE: i32 = -14;

/// One inclusive slice of a pinned synthetic MP4. Header preflight (1)
/// permits a bounded read, not delivery. Only a complete response returns 2.
pub(crate) fn media_status(
    status: i32,
    wanted: (i64, i64, i64),
    got: (i64, i64, i64),
    content_length: i64,
    strong_match: i32,
    received: i64,
    clean_eof: i32,
) -> i32 {
    let status = partial_status(status);
    if status != 0 {
        return status;
    }
    if !(256 * 1024 + 1..=2 * 1024 * 1024).contains(&wanted.2)
        || !exact_slice(wanted, got, content_length)
    {
        return INVALID;
    }
    match strong_match {
        1 => (),
        0 => return VALIDATOR_MISMATCH,
        _ => return INVALID,
    }
    media_body_status(content_length, received, clean_eof)
}

/// Host holds the generation-scoped lease. Only a strict 0–0 probe may
/// learn the total; every later slice is checked against the pinned total.
pub(crate) fn verified_media_status(
    status: i32,
    wanted: (i64, i64, i64),
    got: (i64, i64, i64),
    content_length: i64,
    check_tag: impl FnOnce(bool) -> bool,
    received: i64,
    clean_eof: i32,
) -> i32 {
    let status = partial_status(status);
    if status != 0 {
        return status;
    }
    let bootstrap = wanted.2 == 0;
    let wanted = if bootstrap {
        if (wanted.0, wanted.1) != (0, 0) {
            return INVALID;
        }
        (0, 0, got.2)
    } else {
        wanted
    };
    if !exact_slice(wanted, got, content_length) {
        return INVALID;
    }
    if !check_tag(bootstrap) {
        return VALIDATOR_MISMATCH;
    }
    media_body_status(content_length, received, clean_eof)
}

fn partial_status(status: i32) -> i32 {
    match status {
        206 => 0,
        416 => UNSATISFIABLE,
        // Even a successful 200 is not a selected range.
        other => classify_status(other).map_or_else(|err| err as i32, |_| INVALID),
    }
}

fn exact_slice(wanted: (i64, i64, i64), got: (i64, i64, i64), length: i64) -> bool {
    let (first, last, total) = wanted;
    total > 0
        && first >= 0
        && last < total
        && got == wanted
        && (1..=64 * 1024).contains(&length)
        && first.checked_add(length - 1) == Some(last)
}

fn media_body_status(content_length: i64, received: i64, clean_eof: i32) -> i32 {
    match (received, clean_eof) {
        (-1, 0) => 1,
        (n, 1) if n == content_length => 2,
        (0.., 0 | 1) => INCOMPLETE_BODY,
        _ => INVALID,
    }
}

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
    use crate::abi::{viora_media_range_status_v1 as media, viora_range_status_v1 as status};

    #[test]
    fn media_accepts_exact_first_interior_and_final_slices_only() {
        for total in [262_145, 2_097_152] {
            for (first, len) in [
                (0, 1),
                (0, 65536),
                (15, 8),
                (total - 65536, 65536),
                (total - 1, 1),
            ] {
                let last = first + len - 1;
                let read = |a, b, size, declared, actual, eof| {
                    media(
                        206, first, last, total, a, b, size, declared, 1, actual, eof,
                    )
                };
                assert_eq!(read(first, last, total, len, -1, 0), 1);
                assert_eq!(read(first, last, total, len, len, 1), 2);
                for (received, eof) in [(-1, 0), (len, 1)] {
                    assert_eq!(read(first + 1, last + 1, total, len, received, eof), -9);
                    assert_eq!(read(first, last + 1, total, len, received, eof), -9);
                    assert_eq!(read(first, last, total - 1, len, received, eof), -9);
                    assert_eq!(read(first, last, total, len - 1, received, eof), -9);
                }
            }
        }
    }

    #[test]
    fn media_cannot_fall_back_or_verify_a_short_overlong_or_interrupted_body() {
        let read = |code, matched, bytes, eof| {
            media(code, 0, 7, 300000, 0, 7, 300000, 8, matched, bytes, eof)
        };
        for (bytes, eof) in [(-1, 0), (8, 1)] {
            for (code, expected) in [
                (200, -9),
                (302, -9),
                (401, -5),
                (416, -14),
                (503, -8),
                (-1, -2),
                (-2, -3),
                (-3, -4),
            ] {
                assert_eq!(read(code, 1, bytes, eof), expected);
            }
            assert_eq!(read(206, 0, bytes, eof), -12);
            assert_eq!(read(206, 2, bytes, eof), -9);
        }
        for (bytes, eof) in [(0, 1), (7, 1), (9, 1), (8, 0), (i64::MAX, 1)] {
            assert_eq!(read(206, 1, bytes, eof), -13);
        }
        for (bytes, eof) in [(-1, 1), (-2, 0), (8, 2)] {
            assert_eq!(read(206, 1, bytes, eof), -9);
        }
    }

    #[test]
    fn media_rejects_invalid_requests_even_if_the_server_echoes_them() {
        for (first, last, total, len) in [
            (0, 0, 262144, 1),
            (0, 0, 2097153, 1),
            (0, 65536, 300000, 65537),
            (-1, 0, 300000, 2),
            (7, 6, 300000, 0),
            (300000, 300000, 300000, 1),
            (i64::MAX, i64::MIN, 300000, 2),
            (0, 0, 300000, i64::MIN),
        ] {
            assert_eq!(
                media(206, first, last, total, first, last, total, len, 1, -1, 0),
                -9
            );
        }
    }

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
