//! Shared Emby/Jellyfin pagination decisions. The host stages rows privately;
//! only a Complete result may replace the last known-good snapshot.

use crate::emby_playback::{classify_status, ResolveError};
pub const MAX_ROWS: i32 = 100_000;
/// A full or incremental Emby/Jellyfin movie and series snapshot is held in
/// memory until all pages are verified. Keep a finite cap for that path alone.
pub const MAX_LIBRARY_ROWS: i32 = 500_000;
pub(crate) const PAGE_LIMIT: i32 = 100;
/// Largest page a caller may ask for with [`next_page_sized`].
pub const MAX_PAGE_LIMIT: i32 = 1000;

/// Returns None for a verified end, or Some(next StartIndex). Errors use the same
/// transport reasons as PlaybackInfo. Missing total/count is never empty.
pub fn next_page(
    status: i32,
    offset: i32,
    expected_total: i32,
    reported_total: i32,
    count: i32,
) -> Result<Option<i32>, ResolveError> {
    next_page_sized(
        status,
        offset,
        expected_total,
        reported_total,
        count,
        PAGE_LIMIT,
    )
}

/// [`next_page`] for callers that ask for pages of `limit` rows (at most
/// [`MAX_PAGE_LIMIT`]). Servers that scan from the start on every page make
/// small pages quadratic, so whole-library reads use large ones.
pub fn next_page_sized(
    status: i32,
    offset: i32,
    expected_total: i32,
    reported_total: i32,
    count: i32,
    limit: i32,
) -> Result<Option<i32>, ResolveError> {
    classify_status(status)?;
    checked_page(
        offset,
        expected_total,
        reported_total,
        count,
        limit,
        MAX_ROWS,
    )
}

/// A successfully fetched catalog page. Other feeds and the legacy ABI keep
/// their original row ceiling even when they request larger pages.
pub fn next_library_page(
    offset: i32,
    expected_total: i32,
    reported_total: i32,
    count: i32,
) -> Result<Option<i32>, ResolveError> {
    checked_page(
        offset,
        expected_total,
        reported_total,
        count,
        MAX_PAGE_LIMIT,
        MAX_LIBRARY_ROWS,
    )
}

fn checked_page(
    offset: i32,
    expected_total: i32,
    reported_total: i32,
    count: i32,
    limit: i32,
    max_rows: i32,
) -> Result<Option<i32>, ResolveError> {
    if !(1..=MAX_PAGE_LIMIT).contains(&limit)
        || !(0..=max_rows).contains(&reported_total)
        || !(0..=reported_total).contains(&offset)
        || !(0..=limit).contains(&count)
        || (if offset == 0 {
            expected_total != -1
        } else {
            expected_total != reported_total
        })
    {
        return Err(ResolveError::InvalidResponse);
    }
    let end = offset + count;
    if end > reported_total || (count == 0 && offset != 0) || (count == 0 && reported_total != 0) {
        return Err(ResolveError::InvalidResponse);
    }
    Ok((end != reported_total).then_some(end))
}

/// Continue Watching is one bounded first page, not the full paginated library.
/// Validate the raw item count before hosts filter individual progress records.
pub(crate) fn resume_feed_shape(status: i32, total: i32, count: i32) -> Result<(), ResolveError> {
    next_page(status, 0, -1, total, count)?;
    if count > 20 {
        return Err(ResolveError::InvalidResponse);
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn only_catalog_reads_accept_large_totals_and_still_require_a_verified_end() {
        let cap = MAX_LIBRARY_ROWS;
        let invalid = Err(ResolveError::InvalidResponse);
        assert_eq!(next_page(200, 0, -1, MAX_ROWS + 1, 100), invalid);
        assert_eq!(next_page_sized(200, 0, -1, MAX_ROWS + 1, 200, 200), invalid);
        assert_eq!(next_library_page(0, -1, cap, 1000), Ok(Some(1000)));
        assert_eq!(next_library_page(cap - 1, cap, cap, 1), Ok(None));
        assert_eq!(next_library_page(cap - 1, cap, cap, 0), invalid);
        assert_eq!(next_library_page(0, -1, cap + 1, 1000), invalid);
        assert_eq!(next_library_page(0, -1, cap, 1001), invalid);
        assert_eq!(next_library_page(1000, cap, cap - 1, 1000), invalid);
        assert_eq!(next_library_page(0, -1, -1, 0), invalid);
    }

    #[test]
    fn sized_pages_accept_up_to_their_limit_only() {
        assert_eq!(
            next_page_sized(200, 0, -1, 2500, 1000, 1000),
            Ok(Some(1000))
        );
        assert_eq!(next_page_sized(200, 2000, 2500, 2500, 500, 1000), Ok(None));
        assert_eq!(
            next_page_sized(200, 0, -1, 2500, 1001, 1000),
            Err(ResolveError::InvalidResponse)
        );
        for bad in [i32::MIN, -1, 0, MAX_PAGE_LIMIT + 1] {
            assert_eq!(
                next_page_sized(200, 0, -1, 1, 1, bad),
                Err(ResolveError::InvalidResponse)
            );
        }
        assert_eq!(
            next_page_sized(200, 0, -1, 9000, 5000, 5000),
            Err(ResolveError::InvalidResponse)
        );
        assert_eq!(
            next_page(200, 0, -1, 2500, 101),
            Err(ResolveError::InvalidResponse)
        );
    }

    #[test]
    fn continues_after_server_returns_short_page() {
        assert_eq!(next_page(200, 0, -1, 175, 37), Ok(Some(37)));
        assert_eq!(next_page(200, 37, 175, 175, 100), Ok(Some(137)));
        assert_eq!(next_page(200, 137, 175, 175, 38), Ok(None));
    }

    #[test]
    fn only_explicit_first_page_with_zero_total_can_clear_snapshot() {
        assert_eq!(next_page(200, 0, -1, 0, 0), Ok(None));
        for (offset, expected, reported, count) in [
            (0, -1, -1, 0),
            (0, -1, 0, -1),
            (0, -1, 3, 0),
            (2, 3, 3, 0),
            (3, 3, 3, 0),
        ] {
            assert_eq!(
                next_page(200, offset, expected, reported, count),
                Err(ResolveError::InvalidResponse)
            );
        }
    }

    #[test]
    fn changing_totals_invalid_offsets_and_oversize_are_rejected() {
        for (offset, expected, reported, count) in [
            (2, 3, 4, 1),
            (2, 4, 3, 1),
            (2, 3, -1, 1),
            (2, 3, 3, 2),
            (-1, -1, 2, 1),
            (0, -1, 101, 101),
            (0, -1, i32::MAX, 0),
            (i32::MAX, i32::MAX, i32::MAX, i32::MAX),
        ] {
            assert_eq!(
                next_page(200, offset, expected, reported, count),
                Err(ResolveError::InvalidResponse)
            );
        }
    }

    #[test]
    fn transport_error_does_not_become_an_empty_library() {
        for (status, error) in [
            (401, ResolveError::AuthRejected),
            (429, ResolveError::RateLimited),
            (-1, ResolveError::Timeout),
            (-2, ResolveError::Cancelled),
            (-3, ResolveError::Transport),
        ] {
            assert_eq!(next_page(status, 0, -1, 0, 0), Err(error));
        }
    }
}
