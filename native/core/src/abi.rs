//! Fixed-width scalar ABI. No pointers to Rust state or platform objects cross
//! the boundary. The optional Favorites JNI shim borrows Java arrays only for
//! the current call, and no references are retained.
use crate::{local_resume_ms, seek_ms};
use std::ffi::c_void;

mod restricted;

#[no_mangle]
pub extern "C" fn viora_abi_version() -> u32 {
    1
}

#[no_mangle]
pub extern "C" fn viora_seek_ms_v1(base: i64, delta: i64, duration: i64) -> i64 {
    seek_ms(base, delta, duration)
}

#[no_mangle]
pub extern "C" fn viora_local_resume_ms_v1(stored: i64, duration: i64, seekable: i32) -> i64 {
    match seekable {
        0 | 1 => local_resume_ms(stored, duration, seekable == 1),
        _ => -1,
    }
}

/// Local files use platform-specific opaque file identities and storage. Keep
/// the transition and the write decision together in one scalar ABI call.
#[no_mangle]
pub extern "C" fn viora_bookmark_step_v1(phase: i32, event: i32, ms: i64) -> i32 {
    const READY: i32 = 0;
    const PLAYING: i32 = 1;
    const RESTART: i32 = 2;
    const ENDED: i32 = 3;
    const CLOSED: i32 = 4;
    const STORE: i32 = 8;
    const CLEAR: i32 = 16;
    if !(READY..=CLOSED).contains(&phase) || !(0..=4).contains(&event) {
        return -1;
    }
    match (phase, event) {
        (CLOSED, _) => CLOSED,
        (RESTART, 0) => PLAYING | CLEAR,
        (READY, 0) => PLAYING,
        // Zero can arrive while buffering or releasing. Only an explicit
        // seek or confirmed completion may erase a nonzero bookmark.
        (PLAYING, 1) if ms > 0 => PLAYING | STORE,
        (PLAYING, 2) if ms >= 0 => PLAYING | STORE,
        (_, 2) if ms == 0 => RESTART,
        (_, 2) if ms > 0 => READY,
        (PLAYING, 3) => ENDED | CLEAR,
        (PLAYING, 4) if ms > 0 => CLOSED | STORE,
        (_, 4) => CLOSED,
        _ => phase,
    }
}

#[no_mangle]
pub extern "system" fn Java_com_viora_nativeplayer_tv_RustCore_bookmarkStep(
    _: *mut c_void,
    _: *mut c_void,
    phase: i32,
    event: i32,
    ms: i64,
) -> i32 {
    viora_bookmark_step_v1(phase, event, ms)
}

#[cfg(test)]
mod bookmark_tests {
    use super::viora_bookmark_step_v1 as step;

    #[test]
    fn restart_is_not_committed_by_a_failed_open_or_transient_zero() {
        assert_eq!(step(0, 2, 0), 2);
        assert_eq!(step(2, 4, 700), 4);
        assert_eq!(step(2, 0, 0), 1 | 16);
        assert_eq!(step(1, 1, 0), 1);
        assert_eq!(step(1, 2, 0), 1 | 8);
        assert_eq!(step(1, 4, 0), 4);
        assert_eq!(step(1, 4, 700), 4 | 8);
    }

    #[test]
    fn late_callbacks_after_completion_cannot_recreate_a_bookmark() {
        assert_eq!(step(1, 3, -1), 3 | 16);
        assert_eq!(step(3, 1, 85_000), 3);
        assert_eq!(step(3, 4, 85_000), 4);
        for event in 0..=4 {
            assert_eq!(step(4, event, 85_000), 4);
        }
        assert_eq!(step(3, 2, 45_000), 0);
        assert_eq!(step(0, 1, 45_000), 0);
        assert_eq!(step(1, 99, 0), -1);
    }
}

#[no_mangle]
pub extern "C" fn viora_emby_select_v1(
    status: i32,
    provider_failure: i32,
    count: i32,
    requested_index: i32,
) -> i32 {
    crate::emby_playback::select_index(status, provider_failure, count, requested_index)
        .unwrap_or_else(|e| e as i32)
}

#[no_mangle]
pub extern "C" fn viora_report_ticks_v1(position_ms: i64) -> i64 {
    crate::emby_report_ticks(position_ms).unwrap_or(-1)
}

#[no_mangle]
pub extern "system" fn Java_com_viora_nativeplayer_tv_RustCore_abiVersion(
    _: *mut c_void,
    _: *mut c_void,
) -> i32 {
    viora_abi_version() as i32
}

#[no_mangle]
pub extern "system" fn Java_com_viora_nativeplayer_tv_RustCore_seekMs(
    _: *mut c_void,
    _: *mut c_void,
    base: i64,
    delta: i64,
    duration: i64,
) -> i64 {
    viora_seek_ms_v1(base, delta, duration)
}

#[no_mangle]
pub extern "system" fn Java_com_viora_nativeplayer_tv_RustCore_localResumeMs(
    _: *mut c_void,
    _: *mut c_void,
    stored: i64,
    duration: i64,
    seekable: u8,
) -> i64 {
    viora_local_resume_ms_v1(stored, duration, i32::from(seekable))
}

#[no_mangle]
pub extern "system" fn Java_com_viora_nativeplayer_tv_RustCore_embySelect(
    _: *mut c_void,
    _: *mut c_void,
    status: i32,
    provider_failure: i32,
    count: i32,
    requested_index: i32,
) -> i32 {
    viora_emby_select_v1(status, provider_failure, count, requested_index)
}

#[no_mangle]
pub extern "system" fn Java_com_viora_nativeplayer_tv_RustCore_embyReportTicks(
    _: *mut c_void,
    _: *mut c_void,
    position_ms: i64,
) -> i64 {
    viora_report_ticks_v1(position_ms)
}

/// Translate validated provider ticks into a seekable Media3 millisecond position.
/// -1 rejects the observation, 0 is an explicit start, and a positive value is a seek.
#[no_mangle]
pub extern "C" fn viora_provider_resume_ms_v1(ticks: i64, duration_ms: i64, seekable: i32) -> i64 {
    if ticks < 0 || !matches!(seekable, 0 | 1) {
        return -1;
    }
    if ticks == 0 {
        return 0;
    }
    let position = ticks / 10_000;
    if seekable == 1 && position > 0 && position < duration_ms {
        position
    } else {
        -1
    }
}

#[no_mangle]
pub extern "system" fn Java_com_viora_nativeplayer_tv_RustCore_providerResumeMs(
    _: *mut c_void,
    _: *mut c_void,
    ticks: i64,
    duration_ms: i64,
    seekable: u8,
) -> i64 {
    viora_provider_resume_ms_v1(ticks, duration_ms, i32::from(seekable))
}

#[cfg(test)]
mod provider_resume_tests {
    use super::viora_provider_resume_ms_v1 as classify;

    #[test]
    fn explicit_start_is_not_invalid_progress() {
        assert_eq!(classify(0, -1, 0), 0);
        assert_eq!(classify(-1, 500, 1), -1);
        assert_eq!(classify(0, 500, 2), -1);
        assert_eq!(classify(9_999, 500, 1), -1);
    }

    #[test]
    fn positive_resume_must_be_inside_known_seekable_duration() {
        assert_eq!(classify(2_500_000, 500, 1), 250);
        assert_eq!(classify(4_999_999, 500, 1), 499);
        assert_eq!(classify(5_000_000, 500, 1), -1);
        assert_eq!(classify(2_500_000, -1, 1), -1);
        assert_eq!(classify(2_500_000, 500, 0), -1);
        assert_eq!(classify(i64::MAX, 500, 1), -1);
    }
}

// Stable Flutter PlaybackSettings choice set. Invalid callers must not save it.
#[no_mangle]
pub extern "C" fn viora_preferred_seek_ms_v1(seconds: i32) -> i64 {
    match seconds {
        5 | 10 | 15 | 30 => i64::from(seconds) * 1000,
        _ => -1,
    }
}

#[no_mangle]
pub extern "system" fn Java_com_viora_nativeplayer_tv_RustCore_preferredSeekMs(
    _: *mut c_void,
    _: *mut c_void,
    seconds: i32,
) -> i64 {
    viora_preferred_seek_ms_v1(seconds)
}

#[cfg(test)]
mod preference_test {
    use super::*;

    #[test]
    fn keeps_the_original_four_values_and_rejects_invalid_input() {
        for seconds in [5, 10, 15, 30] {
            assert_eq!(
                viora_preferred_seek_ms_v1(seconds),
                i64::from(seconds) * 1000
            );
        }
        for seconds in [i32::MIN, -5, 0, 1, 11, 60, i32::MAX] {
            assert_eq!(viora_preferred_seek_ms_v1(seconds), -1);
        }
    }
}

#[no_mangle]
pub extern "C" fn viora_catalog_page_v1(
    status: i32,
    offset: i32,
    expected_total: i32,
    reported_total: i32,
    count: i32,
) -> i32 {
    crate::catalog::next_page(status, offset, expected_total, reported_total, count)
        .map(|next| next.unwrap_or(0))
        .unwrap_or_else(|e| e as i32)
}

#[no_mangle]
pub extern "system" fn Java_com_viora_nativeplayer_tv_RustCore_catalogPage(
    _: *mut c_void,
    _: *mut c_void,
    status: i32,
    offset: i32,
    expected_total: i32,
    reported_total: i32,
    count: i32,
) -> i32 {
    viora_catalog_page_v1(status, offset, expected_total, reported_total, count)
}

#[no_mangle]
pub extern "C" fn viora_resume_feed_shape_v1(status: i32, total: i32, count: i32) -> i32 {
    crate::catalog::resume_feed_shape(status, total, count)
        .map(|()| 0)
        .unwrap_or_else(|e| e as i32)
}

#[no_mangle]
pub extern "system" fn Java_com_viora_nativeplayer_tv_RustCore_resumeFeedShape(
    _: *mut c_void,
    _: *mut c_void,
    status: i32,
    total: i32,
    count: i32,
) -> i32 {
    viora_resume_feed_shape_v1(status, total, count)
}

#[cfg(test)]
mod resume_feed_tests {
    use super::viora_resume_feed_shape_v1 as shape;
    use crate::{catalog::MAX_ROWS, emby_playback::ResolveError};

    #[test]
    fn accepts_short_or_full_first_page_but_never_returns_a_next_offset() {
        for (total, count) in [(0, 0), (1, 1), (20, 20), (21, 1), (MAX_ROWS, 20)] {
            assert_eq!(shape(200, total, count), 0, "total={total} count={count}");
        }
    }

    #[test]
    fn missing_inconsistent_and_oversize_counts_are_not_empty_successes() {
        for (total, count) in [
            (-1, 0),
            (0, -1),
            (0, 1),
            (1, 0),
            (2, 3),
            (21, 21),
            (MAX_ROWS + 1, 1),
            (i32::MIN, i32::MIN),
            (i32::MAX, i32::MAX),
        ] {
            assert_eq!(
                shape(200, total, count),
                ResolveError::InvalidResponse as i32,
                "total={total} count={count}"
            );
        }
    }

    #[test]
    fn transport_failures_survive_even_when_counts_are_absent() {
        for (status, error) in [
            (-1, ResolveError::Timeout),
            (-2, ResolveError::Cancelled),
            (-3, ResolveError::Transport),
            (204, ResolveError::InvalidResponse),
            (206, ResolveError::InvalidResponse),
            (401, ResolveError::AuthRejected),
            (429, ResolveError::RateLimited),
            (503, ResolveError::ServerError),
        ] {
            assert_eq!(shape(status, 0, 0), error as i32);
            assert_eq!(shape(status, -1, -1), error as i32);
        }
    }
}

#[no_mangle]
pub extern "C" fn viora_playback_buffer_bytes_v1(
    requested_mib: i32,
    heap_bytes: i64,
    total_ram_bytes: i64,
    low_ram_device: i32,
    leanback: i32,
) -> i32 {
    if !matches!(low_ram_device, 0 | 1) || !matches!(leanback, 0 | 1) {
        return -1;
    }
    crate::playback_buffer_bytes(
        requested_mib,
        heap_bytes,
        total_ram_bytes,
        low_ram_device == 1,
        leanback == 1,
    )
    .unwrap_or(-1)
}

#[no_mangle]
pub extern "system" fn Java_com_viora_nativeplayer_tv_RustCore_playbackBufferBytes(
    _: *mut c_void,
    _: *mut c_void,
    requested_mib: i32,
    heap_bytes: i64,
    total_ram_bytes: i64,
    low_ram_device: u8,
    leanback: u8,
) -> i32 {
    viora_playback_buffer_bytes_v1(
        requested_mib,
        heap_bytes,
        total_ram_bytes,
        i32::from(low_ram_device),
        i32::from(leanback),
    )
}

#[no_mangle]
pub extern "C" fn viora_provider_draft_v1(provider_code: i32, label_utf8_bytes: i32) -> i32 {
    match crate::provider_config::validate_provider_draft_v1(provider_code, label_utf8_bytes) {
        Ok(_) => 0,
        Err(error) => error as i32,
    }
}

/// TV drafts carry only the type and strict UTF-8 label length.
#[no_mangle]
pub extern "system" fn Java_com_viora_nativeplayer_tv_RustCore_providerDraft(
    _: *mut c_void,
    _: *mut c_void,
    provider: i32,
    label_utf8_bytes: i32,
) -> i32 {
    viora_provider_draft_v1(provider, label_utf8_bytes)
}

/// Copies a public-discovery GET target into a caller-owned buffer.
/// No host, credentials or opaque Rust state cross the boundary.
///
/// # Safety
/// Non-null input and output spans must be valid for the supplied lengths.
/// Input must be readable and output must be writable during the call.
#[no_mangle]
pub unsafe extern "C" fn viora_public_info_target_v1(
    provider: i32,
    prefix: *const u8,
    prefix_len: u32,
    target: *mut u8,
    capacity: u32,
) -> i32 {
    // SAFETY: forwards the caller's buffer contract unchanged.
    unsafe {
        copy_provider_target(
            provider,
            prefix,
            prefix_len,
            target,
            capacity,
            ProviderTarget::Discovery,
        )
    }
}

/// Copies the origin-relative Emby/Jellyfin sign-in POST target only.
/// Does not receive or handle credentials, nor perform a network request.
///
/// # Safety
/// Non-null input and output spans must be valid for the supplied lengths.
/// Input must be readable and output must be writable during the call.
#[no_mangle]
pub unsafe extern "C" fn viora_login_target_v1(
    provider: i32,
    prefix: *const u8,
    prefix_len: u32,
    target: *mut u8,
    capacity: u32,
) -> i32 {
    // SAFETY: forwards the caller's buffer contract unchanged.
    unsafe {
        copy_provider_target(
            provider,
            prefix,
            prefix_len,
            target,
            capacity,
            ProviderTarget::Login,
        )
    }
}

/// Copies a read-only media-library target scoped to the signed-in user.
/// The host keeps the endpoint, identity and token bound to its session.
///
/// # Safety
/// Non-null input and output spans must be valid for the supplied lengths.
/// Inputs must be readable and output must be writable during the call.
#[no_mangle]
pub unsafe extern "C" fn viora_views_target_v1(
    provider: i32,
    prefix: *const u8,
    prefix_len: u32,
    user: *const u8,
    user_len: u32,
    target: *mut u8,
    capacity: u32,
) -> i32 {
    // SAFETY: the caller owns and supplies a readable user span.
    let Some(user_id) = (unsafe { provider_id(user, user_len) }) else {
        return -1;
    };
    // SAFETY: forwards the caller's prefix and target buffer contract unchanged.
    unsafe {
        copy_provider_target(
            provider,
            prefix,
            prefix_len,
            target,
            capacity,
            ProviderTarget::Views(user_id),
        )
    }
}

/// Copies one read-only library page target for the host's authenticated session.
///
/// # Safety
/// Non-null input and output spans must be valid for the supplied lengths.
/// Inputs must be readable and output must be writable during the call.
#[no_mangle]
pub unsafe extern "C" fn viora_items_target_v1(
    provider: i32,
    prefix: *const u8,
    prefix_len: u32,
    user: *const u8,
    user_len: u32,
    library: *const u8,
    library_len: u32,
    offset: i32,
    target: *mut u8,
    capacity: u32,
) -> i32 {
    // SAFETY: the caller owns and supplies both readable ID spans.
    let (Some(user_id), Some(library_id)) = (unsafe {
        (
            provider_id(user, user_len),
            provider_id(library, library_len),
        )
    }) else {
        return -1;
    };
    // SAFETY: forwards caller-owned prefix and target spans unchanged.
    unsafe {
        copy_provider_target(
            provider,
            prefix,
            prefix_len,
            target,
            capacity,
            ProviderTarget::Items(user_id, library_id, offset, None),
        )
    }
}

/// Copies the bounded origin-relative target for one advertised artwork role.
/// Role 1 is poster, role 2 is the first backdrop. Authentication and
/// current catalog/account ownership must be checked by the host on dispatch.
///
/// # Safety
/// Non-null inputs must be readable for their supplied lengths. The target
/// must be writable for capacity bytes and is not null-terminated.
#[no_mangle]
pub unsafe extern "C" fn viora_home_artwork_target_v1(
    provider: i32,
    prefix: *const u8,
    prefix_len: u32,
    user: *const u8,
    user_len: u32,
    item: *const u8,
    item_len: u32,
    role: i32,
    target: *mut u8,
    capacity: u32,
) -> i32 {
    use crate::emby_requests::HomeArtwork;
    let role = match role {
        1 => HomeArtwork::Poster,
        2 => HomeArtwork::Backdrop,
        _ => return -1,
    };
    // SAFETY: the caller owns and supplies both readable ID spans.
    let (Some(user_id), Some(item_id)) =
        (unsafe { (provider_id(user, user_len), provider_id(item, item_len)) })
    else {
        return -1;
    };
    // SAFETY: forwards caller-owned prefix and target spans unchanged.
    unsafe {
        copy_provider_target(
            provider,
            prefix,
            prefix_len,
            target,
            capacity,
            ProviderTarget::HomeArtwork(user_id, item_id, role),
        )
    }
}

/// Copies the origin-relative POST PlaybackInfo target for one selected item.
/// The caller retains the authenticated session and serializes its user ID.
///
/// # Safety
/// Non-null input and output spans must be valid for the supplied lengths.
/// Inputs must be readable and output must be writable during the call.
#[no_mangle]
pub unsafe extern "C" fn viora_playback_info_target_v1(
    provider: i32,
    prefix: *const u8,
    prefix_len: u32,
    user: *const u8,
    user_len: u32,
    item: *const u8,
    item_len: u32,
    target: *mut u8,
    capacity: u32,
) -> i32 {
    // SAFETY: both input spans are readable for the duration of this call.
    let (Some(user_id), Some(item_id)) =
        (unsafe { (provider_id(user, user_len), provider_id(item, item_len)) })
    else {
        return -1;
    };
    // SAFETY: forwards caller-owned prefix and target spans unchanged.
    unsafe {
        copy_provider_target(
            provider,
            prefix,
            prefix_len,
            target,
            capacity,
            ProviderTarget::PlaybackInfo(user_id, item_id),
        )
    }
}

/// Copies only the metadata POST target, without requesting playback or
/// opening live streams. The host binds credentials and the UserId body.
///
/// # Safety
/// Non-null input and output spans must be valid for the supplied lengths.
/// Inputs must be readable and output must be writable during the call.
#[no_mangle]
pub unsafe extern "C" fn viora_playback_metadata_target_v1(
    provider: i32,
    prefix: *const u8,
    prefix_len: u32,
    user: *const u8,
    user_len: u32,
    item: *const u8,
    item_len: u32,
    target: *mut u8,
    capacity: u32,
) -> i32 {
    // SAFETY: both input spans are readable for the duration of this call.
    let (Some(user_id), Some(item_id)) =
        (unsafe { (provider_id(user, user_len), provider_id(item, item_len)) })
    else {
        return -1;
    };
    // SAFETY: forwards caller-owned prefix and target spans unchanged.
    unsafe {
        copy_provider_target(
            provider,
            prefix,
            prefix_len,
            target,
            capacity,
            ProviderTarget::PlaybackMetadata(user_id, item_id),
        )
    }
}

/// Copies an origin-relative MP4 path only. The host binds the selected
/// source, account and transport to the same trusted metadata receipt.
///
/// # Safety
/// Non-null inputs must be readable and the output writable for their lengths.
#[no_mangle]
pub unsafe extern "C" fn viora_direct_mp4_path_v1(
    provider: i32,
    prefix: *const u8,
    prefix_len: u32,
    item: *const u8,
    item_len: u32,
    target: *mut u8,
    capacity: u32,
) -> i32 {
    // SAFETY: caller supplies a readable item span for the duration of the call.
    let Some(item) = (unsafe { provider_id(item, item_len) }) else {
        return -1;
    };
    // SAFETY: forwards the caller's prefix and target spans unchanged.
    unsafe {
        copy_provider_target(
            provider,
            prefix,
            prefix_len,
            target,
            capacity,
            ProviderTarget::DirectMp4(item),
        )
    }
}

/// Copies the synthetic direct-play MP4 path using the selected source and
/// required playback session. Authentication never crosses this ABI.
///
/// # Safety
/// Non-null input and output spans must be valid for the supplied lengths.
/// Inputs must be readable and output must be writable during the call.
#[no_mangle]
pub unsafe extern "C" fn viora_fixture_stream_target_v1(
    provider: i32,
    prefix: *const u8,
    prefix_len: u32,
    user: *const u8,
    user_len: u32,
    item: *const u8,
    item_len: u32,
    source: *const u8,
    source_len: u32,
    session: *const u8,
    session_len: u32,
    target: *mut u8,
    capacity: u32,
) -> i32 {
    // SAFETY: inputs are readable for the duration of this call.
    let (Some(user), Some(item), Some(source), Some(session)) = (unsafe {
        (
            provider_id(user, user_len),
            provider_id(item, item_len),
            provider_id(source, source_len),
            provider_id(session, session_len),
        )
    }) else {
        return -1;
    };
    // SAFETY: forwards caller-owned prefix and target spans unchanged.
    unsafe {
        copy_provider_target(
            provider,
            prefix,
            prefix_len,
            target,
            capacity,
            ProviderTarget::FixtureStream(user, item, source, session),
        )
    }
}

/// Copies a read-only, user-scoped detail target. The host owns TLS, account,
/// row identity and cancellation; this neither reads a server nor starts playback.
///
/// # Safety
/// Inputs must be readable for their lengths; output must be writable for capacity.
#[no_mangle]
pub unsafe extern "C" fn viora_item_detail_target_v1(
    provider: i32,
    prefix: *const u8,
    prefix_len: u32,
    user: *const u8,
    user_len: u32,
    item: *const u8,
    item_len: u32,
    target: *mut u8,
    capacity: u32,
) -> i32 {
    // SAFETY: the caller provides readable user and item spans.
    let (Some(user), Some(item)) =
        (unsafe { (provider_id(user, user_len), provider_id(item, item_len)) })
    else {
        return -1;
    };
    // SAFETY: forwards caller-owned prefix and target spans unchanged.
    unsafe {
        copy_provider_target(
            provider,
            prefix,
            prefix_len,
            target,
            capacity,
            ProviderTarget::Detail(user, item),
        )
    }
}

/// Validates the decoded Id on the original detail request's response. This does
/// not validate the JSON object or the host's account/page/selection generation.
///
/// # Safety
/// On HTTP 200, non-null input spans must be readable for their supplied lengths.
#[no_mangle]
pub unsafe extern "C" fn viora_item_detail_reply_v1(
    status: i32,
    requested: *const u8,
    requested_len: u32,
    returned: *const u8,
    returned_len: u32,
) -> i32 {
    if let Err(error) = crate::emby_playback::classify_status(status) {
        return error as i32;
    }
    // SAFETY: the caller supplies readable spans; helper bounds lengths before reading.
    let (expected, actual) = unsafe {
        (
            provider_id(requested, requested_len),
            provider_id(returned, returned_len),
        )
    };
    crate::emby_requests::check_detail_id(status, expected, actual)
        .map_or_else(|e| e as i32, |()| 0)
}

/// Copies one account- and item-specific resume readback target without I/O or credentials.
///
/// # Safety
/// Non-null input and output spans must be valid for the supplied lengths.
/// Inputs must be readable and output must be writable during the call.
#[no_mangle]
pub unsafe extern "C" fn viora_progress_target_v1(
    provider: i32,
    prefix: *const u8,
    prefix_len: u32,
    user: *const u8,
    user_len: u32,
    item: *const u8,
    item_len: u32,
    target: *mut u8,
    capacity: u32,
) -> i32 {
    // SAFETY: the caller provides readable user and item spans.
    let (Some(user), Some(item)) =
        (unsafe { (provider_id(user, user_len), provider_id(item, item_len)) })
    else {
        return -1;
    };
    // SAFETY: forwards caller-owned prefix and target spans unchanged.
    unsafe {
        copy_provider_target(
            provider,
            prefix,
            prefix_len,
            target,
            capacity,
            ProviderTarget::Progress(user, item),
        )
    }
}

/// Copies the stop-report target only. The host binds the authenticated playback and body.
///
/// # Safety
/// The non-null spans must be valid for the supplied lengths, with writable output.
#[no_mangle]
pub unsafe extern "C" fn viora_stopped_target_v1(
    provider: i32,
    prefix: *const u8,
    prefix_len: u32,
    target: *mut u8,
    capacity: u32,
) -> i32 {
    // SAFETY: forwards caller-owned prefix and target spans unchanged.
    unsafe {
        copy_provider_target(
            provider,
            prefix,
            prefix_len,
            target,
            capacity,
            ProviderTarget::Stopped,
        )
    }
}

unsafe fn provider_id<'a>(ptr: *const u8, len: u32) -> Option<&'a str> {
    if !(1..=256).contains(&len) || ptr.is_null() {
        return None;
    }
    // SAFETY: ptr is readable for len bytes for the duration of the FFI call.
    std::str::from_utf8(unsafe { std::slice::from_raw_parts(ptr, len as usize) }).ok()
}

enum ProviderTarget<'a> {
    Discovery,
    Login,
    Views(&'a str),
    Items(&'a str, &'a str, i32, Option<&'static str>),
    HomeArtwork(&'a str, &'a str, crate::emby_requests::HomeArtwork),
    PlaybackInfo(&'a str, &'a str),
    PlaybackMetadata(&'a str, &'a str),
    DirectMp4(&'a str),
    Progress(&'a str, &'a str),
    Detail(&'a str, &'a str),
    Stopped,
    FixtureStream(&'a str, &'a str, &'a str, &'a str),
}

unsafe fn copy_provider_target(
    provider: i32,
    prefix: *const u8,
    prefix_len: u32,
    target: *mut u8,
    capacity: u32,
    operation: ProviderTarget<'_>,
) -> i32 {
    use crate::emby_requests::Endpoint;
    use crate::provider_config::ProviderRouteV1;

    let provider = match provider {
        1 => "emby",
        2 => "jellyfin",
        _ => return -1,
    };
    if prefix_len > 2048 || (prefix_len > 0 && prefix.is_null()) {
        return -1;
    }
    // SAFETY: the caller supplies a readable input span of prefix_len bytes.
    let input = if prefix_len == 0 {
        &[]
    } else {
        unsafe { std::slice::from_raw_parts(prefix, prefix_len as usize) }
    };
    let Ok(path) = std::str::from_utf8(input) else {
        return -1;
    };
    let Ok(route) = ProviderRouteV1::validate(provider, &["line"], Some("line")) else {
        return -1;
    };
    let Ok(endpoint) = Endpoint::new(&route, "server", "line", path) else {
        return -1;
    };
    let path = match operation {
        ProviderTarget::DirectMp4(item) => endpoint.direct_mp4_path(item),
        ProviderTarget::Stopped => Ok(endpoint.stopped_target()),
        ProviderTarget::Discovery => endpoint
            .public_info()
            .check(&endpoint)
            .map(|wire| wire.target.clone()),
        ProviderTarget::Login => endpoint
            .login()
            .check(&endpoint)
            .map(|wire| wire.target.clone()),
        ProviderTarget::Items(user, library, offset, cap) => endpoint
            .account(
                "0000000000000000000000000000000000000000000000000000000000000000",
                user,
            )
            .and_then(|account| {
                account
                    .items(library, offset, cap)?
                    .check(&account)
                    .map(|wire| wire.target.clone())
            }),
        ProviderTarget::HomeArtwork(user, item, role) => endpoint
            .account(
                "0000000000000000000000000000000000000000000000000000000000000000",
                user,
            )
            .and_then(|account| {
                account
                    .home_artwork(item, role)?
                    .check(&account)
                    .map(|wire| wire.target.clone())
            }),
        ProviderTarget::PlaybackMetadata(user, item) => endpoint
            .account(
                "0000000000000000000000000000000000000000000000000000000000000000",
                user,
            )
            .and_then(|account| account.playback_metadata_target(item)),
        ProviderTarget::PlaybackInfo(user, item) => endpoint
            .account(
                "0000000000000000000000000000000000000000000000000000000000000000",
                user,
            )
            .and_then(|account| {
                account
                    .playback_info(item, None)?
                    .check(&account)
                    .map(|wire| wire.target.clone())
            }),
        ProviderTarget::Detail(user, item) => endpoint
            .account(
                "0000000000000000000000000000000000000000000000000000000000000000",
                user,
            )
            .and_then(|account| {
                account
                    .detail(item)?
                    .check(&account)
                    .map(|wire| wire.target.clone())
            }),
        ProviderTarget::Progress(user, item) => endpoint
            .account(
                "0000000000000000000000000000000000000000000000000000000000000000",
                user,
            )
            .and_then(|account| {
                account
                    .progress(item)?
                    .check(&account)
                    .map(|wire| wire.target.clone())
            }),
        ProviderTarget::FixtureStream(user, item, source, session) => endpoint
            .account(
                "0000000000000000000000000000000000000000000000000000000000000000",
                user,
            )
            .and_then(|account| {
                account.stream_target(item, source, Some(session), "mp4", "viora-loopback")
            }),
        ProviderTarget::Views(user) => endpoint
            .account(
                "0000000000000000000000000000000000000000000000000000000000000000",
                user,
            )
            .and_then(|account| {
                account
                    .views()
                    .check(&account)
                    .map(|wire| wire.target.clone())
            }),
    };
    let Ok(path) = path else {
        return -1;
    };
    let bytes = path.as_bytes();
    if target.is_null() || (capacity as usize) < bytes.len() {
        return -2;
    }
    // SAFETY: the caller supplies a writable span of capacity bytes. The
    // allocation backing bytes is distinct from both caller-owned spans.
    unsafe { std::ptr::copy_nonoverlapping(bytes.as_ptr(), target, bytes.len()) };
    bytes.len() as i32
}

#[cfg(test)]
mod discovery_test {
    use super::{
        viora_items_target_v1, viora_login_target_v1, viora_public_info_target_v1,
        viora_views_target_v1,
    };

    #[test]
    fn direct_mp4_is_a_single_encoded_item_path_without_query_or_session() {
        fn path(provider: i32, prefix: &[u8], item: &[u8], out: &mut [u8]) -> i32 {
            // SAFETY: all spans are backed by live slices with disjoint output.
            unsafe {
                super::viora_direct_mp4_path_v1(
                    provider,
                    prefix.as_ptr(),
                    prefix.len() as u32,
                    item.as_ptr(),
                    item.len() as u32,
                    out.as_mut_ptr(),
                    out.len() as u32,
                )
            }
        }
        for (provider, prefix, base) in [
            (1, "", "/emby"),
            (1, "/x y/Emby/", "/x%20y/Emby"),
            (2, "/影/", "/%E5%BD%B1"),
            (2, "", ""),
        ] {
            let expected = format!("{base}/Videos/%C3%A9%3F%23%26%3D~2/stream.mp4");
            let mut out = vec![0xAA; expected.len() + 1];
            let item = "é?#&=~2".as_bytes();
            let call = |out: &mut [u8]| path(provider, prefix.as_bytes(), item, out);
            assert_eq!(call(&mut out[..expected.len() - 1]), -2);
            assert!(out.iter().all(|&b| b == 0xAA));
            assert_eq!(call(&mut out[..expected.len()]), expected.len() as i32);
            assert!(out.starts_with(expected.as_bytes()));
            assert_eq!(out[expected.len()], 0xAA);
        }
        let mut out = [0xAA; 1024];
        for bad in [
            b"".as_slice(),
            b".",
            b"..",
            b"a/b",
            b"a\\b",
            b"%2F",
            b"\xff",
            b"a\0",
            &[b'x'; 257],
        ] {
            assert_eq!(path(1, b"", bad, &mut out), -1);
        }
        assert_eq!(path(2, b"//elsewhere", b"id", &mut out), -1);
        assert_eq!(path(3, b"", b"id", &mut out), -1);
        assert!(out.iter().all(|&b| b == 0xAA));
    }

    #[test]
    fn playback_target_keeps_item_and_user_separate() {
        use super::viora_playback_info_target_v1;

        let mut out = [0xAA; 256];
        let item = b"film?1";
        let user = b"who&me";
        let mut query = |id: &[u8], capacity| unsafe {
            viora_playback_info_target_v1(
                1,
                b"/p".as_ptr(),
                2,
                user.as_ptr(),
                user.len() as u32,
                id.as_ptr(),
                id.len() as u32,
                out.as_mut_ptr(),
                capacity,
            )
        };
        assert_eq!(query(b"../movie", 256), -1);
        assert_eq!(query(item, 2), -2);
        let n = query(item, 256) as usize;
        assert_eq!(
            &out[..n],
            b"/p/emby/Items/film%3F1/PlaybackInfo?UserId=who%26me&IsPlayback=true&AutoOpenLiveStream=true"
        );
        assert_eq!(out[n], 0xAA);
    }

    #[test]
    fn metadata_target_bounds_are_utf8_bytes_and_invalid_inputs_never_write() {
        fn call(provider: i32, prefix: &[u8], user: &[u8], item: &[u8], out: &mut [u8]) -> i32 {
            // SAFETY: every span is derived from a live slice, with disjoint output.
            unsafe {
                super::viora_playback_metadata_target_v1(
                    provider,
                    prefix.as_ptr(),
                    prefix.len() as u32,
                    user.as_ptr(),
                    user.len() as u32,
                    item.as_ptr(),
                    item.len() as u32,
                    out.as_mut_ptr(),
                    out.len() as u32,
                )
            }
        }

        let prefix = format!("/{}", "x".repeat(255)).repeat(8);
        let id = "é".repeat(128);
        let mut out = [0xAA; 8192];
        for bad in [
            b"".as_slice(),
            b"../x",
            b"%2F",
            b".",
            b"a\0b",
            b"\xff",
            &[b'x'; 257],
        ] {
            assert_eq!(call(1, b"", bad, b"item", &mut out), -1);
            assert_eq!(call(2, b"", b"user", bad, &mut out), -1);
        }
        for bad in ["//host", "/?query", "/%2E", &format!("{prefix}/")] {
            assert_eq!(call(1, bad.as_bytes(), b"u", b"i", &mut out), -1);
        }
        assert_eq!(call(3, b"", b"u", b"i", &mut out), -1);
        assert!(out.iter().all(|&b| b == 0xAA));

        let encoded = "%C3%A9".repeat(128);
        let expected = format!(
            "{prefix}/emby/Items/{encoded}/PlaybackInfo?UserId={encoded}&IsPlayback=false&AutoOpenLiveStream=false"
        );
        let n = call(1, prefix.as_bytes(), id.as_bytes(), id.as_bytes(), &mut out);
        assert_eq!(n as usize, expected.len());
        assert!(out.starts_with(expected.as_bytes()));
        assert_eq!(out[expected.len()], 0xAA);
    }

    #[test]
    fn items_target_encodes_library_and_uses_bounded_offset() {
        for (provider, base) in [(1, "/p/emby"), (2, "/p")] {
            let mut out = [0xAA; 768];
            let mut call = |library: &str, offset, capacity| unsafe {
                viora_items_target_v1(
                    provider,
                    b"/p".as_ptr(),
                    2,
                    b"user".as_ptr(),
                    4,
                    library.as_ptr(),
                    library.len() as u32,
                    offset,
                    out.as_mut_ptr(),
                    capacity,
                )
            };
            assert_eq!(call("one", -1, 768), -1);
            assert_eq!(call("one", 100_000, 768), -1);
            assert_eq!(call("", 0, 768), -1);
            assert_eq!(call("a&Limit=3", 2, 2), -2);
            let n = call("a&Limit=3", 2, 768) as usize;
            let target = std::str::from_utf8(&out[..n]).unwrap();
            assert!(target.starts_with(&format!("{base}/Users/user/Items?ParentId=a%26Limit%3D3&")));
            assert!(target.contains("&StartIndex=2&Limit=100&"));
            assert_eq!(out[n], 0xAA);
        }
    }

    #[test]
    fn views_target_encodes_user_as_one_segment_and_rejects_invalid_ids() {
        let mut out = [0xAA; 96];
        let mut call = |user: &str| unsafe {
            viora_views_target_v1(
                1,
                b"/p".as_ptr(),
                2,
                user.as_ptr(),
                user.len() as u32,
                out.as_mut_ptr(),
                96,
            )
        };
        assert_eq!(call("../other"), -1);
        assert_eq!(call("id%2Fother"), -1);
        assert_eq!(call(""), -1);
        let len = call("用户?").try_into().unwrap();
        assert_eq!(&out[..len], b"/p/emby/Users/%E7%94%A8%E6%88%B7%3F/Views");
        assert_eq!(out[len], 0xAA);
    }

    #[test]
    fn login_target_keeps_reverse_proxy_prefix_and_never_partially_writes() {
        for (provider, prefix, want) in [
            (1, "/house", "/house/emby/Users/AuthenticateByName"),
            (1, "/house/EMBY", "/house/EMBY/Users/AuthenticateByName"),
            (2, "/媒体", "/%E5%AA%92%E4%BD%93/Users/AuthenticateByName"),
            (2, "", "/Users/AuthenticateByName"),
        ] {
            let mut dst = [0xAA; 96];
            let call = |dst: &mut [u8], capacity| unsafe {
                viora_login_target_v1(
                    provider,
                    prefix.as_ptr(),
                    prefix.len() as u32,
                    dst.as_mut_ptr(),
                    capacity,
                )
            };
            assert_eq!(call(&mut dst, want.len() as u32 - 1), -2);
            assert_eq!(dst, [0xAA; 96]);
            assert_eq!(call(&mut dst, want.len() as u32), want.len() as i32);
            assert_eq!(&dst[..want.len()], want.as_bytes());
            assert_eq!(dst[want.len()], 0xAA);
        }

        let mut dst = [0xAA; 96];
        let bad = b"/../unsafe";
        let len = unsafe {
            viora_login_target_v1(1, bad.as_ptr(), bad.len() as u32, dst.as_mut_ptr(), 96)
        };
        assert_eq!(len, -1);
        assert_eq!(dst, [0xAA; 96]);
    }

    #[test]
    fn copies_exact_target_and_leaves_output_untouched_on_error() {
        let mut dst = [0xAA; 96];
        for (provider, prefix, want) in [
            (1, "/media", "/media/emby/System/Info/Public"),
            (1, "/media/EMBY", "/media/EMBY/System/Info/Public"),
            (2, "/媒体", "/%E5%AA%92%E4%BD%93/System/Info/Public"),
            (2, "", "/System/Info/Public"),
        ] {
            dst.fill(0xAA);
            let len = unsafe {
                viora_public_info_target_v1(
                    provider,
                    prefix.as_ptr(),
                    prefix.len() as u32,
                    dst.as_mut_ptr(),
                    dst.len() as u32,
                )
            };
            assert_eq!(len as usize, want.len());
            assert_eq!(&dst[..want.len()], want.as_bytes());
            assert_eq!(dst[want.len()], 0xAA);
        }
        dst.fill(0xAA);
        for (provider, prefix, capacity, error) in [
            (3, b"/media".as_slice(), 96, -1),
            (1, b"/a/../b".as_slice(), 96, -1),
            (1, b"/a%2fb".as_slice(), 96, -1),
            (2, b"/\xff".as_slice(), 96, -1),
            (1, b"/media".as_slice(), 2, -2),
        ] {
            let n = unsafe {
                viora_public_info_target_v1(
                    provider,
                    prefix.as_ptr(),
                    prefix.len() as u32,
                    dst.as_mut_ptr(),
                    capacity,
                )
            };
            assert_eq!(n, error);
            assert_eq!(dst, [0xAA; 96]);
        }
    }
}

/// Return source indices only after verifying the entire catalog snapshot.
///
/// # Safety
/// Non-null input must span input_len readable bytes for the call. If output
/// is needed, non-null out must span out_capacity writable bytes.
#[no_mangle]
pub unsafe extern "C" fn viora_search_snapshot_v1(
    input: *const u8,
    input_len: u32,
    out: *mut u8,
    out_capacity: u32,
) -> i32 {
    if input.is_null() || !(4..=crate::search::MAX_BYTES).contains(&(input_len as usize)) {
        return -1;
    }
    let bytes = unsafe { std::slice::from_raw_parts(input, input_len as usize) };
    let Some(indices) = crate::search::indices(bytes) else {
        return -1;
    };
    if indices.is_empty() {
        return 0;
    }
    let written = indices.len() * 2;
    if out.is_null() || (out_capacity as usize) < written {
        return -2;
    }
    // A C caller may supply uninitialized, byte-aligned storage.
    for (slot, index) in indices.iter().enumerate() {
        unsafe {
            out.add(2 * slot)
                .cast::<u16>()
                .write_unaligned(index.to_le())
        };
    }
    indices.len() as i32
}

/// Choose only among the supplied snapshot of supported text tracks.
///
/// # Safety
/// Non-null rows must span len readable, immutable bytes for this call.
#[no_mangle]
pub unsafe extern "C" fn viora_pick_subtitle_v1(pref: i32, rows: *const u8, len: u32) -> i32 {
    if rows.is_null() || !(2..=crate::subtitles::MAX_BYTES).contains(&(len as usize)) {
        return -1;
    }
    let bytes = unsafe { std::slice::from_raw_parts(rows, len as usize) };
    crate::subtitles::pick(pref, bytes).unwrap_or(-1)
}

/// Return grouped primary rows from one prevalidated Favorites snapshot.
///
/// # Safety
/// Non-null input must span len readable bytes. If output is needed,
/// primary must span capacity writable bytes.
#[no_mangle]
pub unsafe extern "C" fn viora_favorite_primary_v1(
    rows: *const u8,
    len: u32,
    primary: *mut u8,
    capacity: u32,
) -> i32 {
    if rows.is_null() || !(2..=crate::favorites::MAX_FAVORITE_BYTES).contains(&(len as usize)) {
        return -1;
    }
    let Some(indices) = crate::favorites::primary_indices(unsafe {
        std::slice::from_raw_parts(rows, len as usize)
    }) else {
        return -1;
    };
    if indices.is_empty() {
        return 0;
    }
    let written = indices.len() * 2;
    if primary.is_null() || (capacity as usize) < written {
        return -2;
    }
    let target = unsafe { std::slice::from_raw_parts_mut(primary, written) };
    let count = indices.len() as i32;
    for (index, dest) in indices.into_iter().zip(target.as_chunks_mut::<2>().0) {
        dest.copy_from_slice(&(index as u16).to_le_bytes());
    }
    count
}

#[cfg(all(feature = "favorite-jni", target_os = "android"))]
extern "C" {
    fn viora_catalog_items_from_java(
        env: *mut c_void,
        provider: i32,
        prefix: *mut c_void,
        user: *mut c_void,
        library: *mut c_void,
        offset: i32,
    ) -> *mut c_void;
    fn viora_direct_mp4_from_java(
        env: *mut c_void,
        provider: i32,
        prefix: *mut c_void,
        item: *mut c_void,
    ) -> *mut c_void;
    fn viora_playback_metadata_from_java(
        env: *mut c_void,
        provider: i32,
        prefix: *mut c_void,
        account: *mut c_void,
        item: *mut c_void,
    ) -> *mut c_void;
    fn viora_provider_target_from_java(
        env: *mut c_void,
        provider: i32,
        step: i32,
        prefix: *mut c_void,
        account: *mut c_void,
    ) -> *mut c_void;
    fn viora_pick_subtitle_from_java(env: *mut c_void, pref: i32, rows: *mut c_void) -> i32;
    fn viora_search_snapshot_from_java(
        env: *mut c_void,
        input: *mut c_void,
        matches: *mut c_void,
    ) -> i32;
    fn viora_favorite_primary_from_java(
        env: *mut c_void,
        rows: *mut c_void,
        primary: *mut c_void,
    ) -> i32;
}

#[cfg(all(feature = "favorite-jni", target_os = "android"))]
/// # Safety
/// The VM supplies its current JNI environment and valid Java array references.
#[no_mangle]
pub unsafe extern "system" fn Java_com_viora_nativeplayer_tv_RustCore_searchSnapshot(
    env: *mut c_void,
    _: *mut c_void,
    input: *mut c_void,
    matches: *mut c_void,
) -> i32 {
    unsafe { viora_search_snapshot_from_java(env, input, matches) }
}

#[cfg(all(feature = "favorite-jni", target_os = "android"))]
/// # Safety
/// The VM supplies its current JNI environment and valid Java array references.
#[no_mangle]
pub unsafe extern "system" fn Java_com_viora_nativeplayer_tv_RustCore_favoritePrimary(
    env: *mut c_void,
    _: *mut c_void,
    rows: *mut c_void,
    primary: *mut c_void,
) -> i32 {
    unsafe { viora_favorite_primary_from_java(env, rows, primary) }
}

#[cfg(all(feature = "favorite-jni", target_os = "android"))]
/// # Safety
/// The VM supplies its current JNI environment and a valid byte array reference.
#[no_mangle]
pub unsafe extern "system" fn Java_com_viora_nativeplayer_tv_RustCore_pickSubtitle(
    env: *mut c_void,
    _: *mut c_void,
    pref: i32,
    rows: *mut c_void,
) -> i32 {
    unsafe { viora_pick_subtitle_from_java(env, pref, rows) }
}

#[cfg(all(feature = "favorite-jni", target_os = "android"))]
/// # Safety
/// The VM supplies its current JNI environment and valid Java byte arrays.
#[no_mangle]
pub unsafe extern "system" fn Java_com_viora_nativeplayer_tv_ProviderPaths_target(
    env: *mut c_void,
    _: *mut c_void,
    provider: i32,
    step: i32,
    prefix: *mut c_void,
    account: *mut c_void,
) -> *mut c_void {
    unsafe { viora_provider_target_from_java(env, provider, step, prefix, account) }
}

#[cfg(all(feature = "favorite-jni", target_os = "android"))]
/// # Safety
/// The VM supplies its current JNI environment and valid Java byte arrays.
#[no_mangle]
pub unsafe extern "system" fn Java_com_viora_nativeplayer_tv_ProviderPaths_playbackMetadataTarget(
    env: *mut c_void,
    _: *mut c_void,
    provider: i32,
    prefix: *mut c_void,
    account: *mut c_void,
    item: *mut c_void,
) -> *mut c_void {
    unsafe { viora_playback_metadata_from_java(env, provider, prefix, account, item) }
}

/// One bounded synthetic media read, never a download restart or append.
#[no_mangle]
pub extern "C" fn viora_media_range_status_v1(
    status: i32,
    want_first: i64,
    want_last: i64,
    expected_total: i64,
    got_first: i64,
    got_last: i64,
    got_total: i64,
    content_length: i64,
    strong_match: i32,
    received: i64,
    clean_eof: i32,
) -> i32 {
    crate::download_range::media_status(
        status,
        (want_first, want_last, expected_total),
        (got_first, got_last, got_total),
        content_length,
        strong_match,
        received,
        clean_eof,
    )
}

#[cfg(all(feature = "favorite-jni", target_os = "android"))]
/// # Safety
/// The VM supplies its current JNI environment and valid Java byte arrays.
#[no_mangle]
pub unsafe extern "system" fn Java_com_viora_nativeplayer_tv_ProviderPaths_catalogItemsTarget(
    env: *mut c_void,
    _: *mut c_void,
    provider: i32,
    prefix: *mut c_void,
    user: *mut c_void,
    library: *mut c_void,
    offset: i32,
) -> *mut c_void {
    unsafe { viora_catalog_items_from_java(env, provider, prefix, user, library, offset) }
}

/// Validate a one-byte representation probe or exact slice; never reads a body
/// or grants playback. The host owns the authenticated scope, lease and I/O.
///
/// # Safety
/// Non-null ETag spans of 2–256 bytes must be readable during the call.
/// No references are retained; a malformed or missing tag cannot authorize I/O.
#[no_mangle]
pub unsafe extern "C" fn viora_verified_media_range_status_v1(
    status: i32,
    want_first: i64,
    want_last: i64,
    expected_total: i64,
    got_first: i64,
    got_last: i64,
    got_total: i64,
    content_length: i64,
    expected_etag: *const u8,
    expected_etag_len: u32,
    got_etag: *const u8,
    got_etag_len: u32,
    received: i64,
    clean_eof: i32,
) -> i32 {
    crate::download_range::verified_media_status(
        status,
        (want_first, want_last, expected_total),
        (got_first, got_last, got_total),
        content_length,
        |bootstrap| {
            // SAFETY: the caller owns these readable spans for this call.
            let Some(got) = (unsafe { strong_media_tag(got_etag, got_etag_len) }) else {
                return false;
            };
            if bootstrap {
                return expected_etag.is_null() && expected_etag_len == 0;
            }
            // SAFETY: same readable-span contract as for the received tag.
            unsafe { strong_media_tag(expected_etag, expected_etag_len) == Some(got) }
        },
        received,
        clean_eof,
    )
}

unsafe fn strong_media_tag<'a>(tag: *const u8, len: u32) -> Option<&'a [u8]> {
    if tag.is_null() || !(2..=256).contains(&len) {
        return None;
    }
    // SAFETY: the caller guarantees exactly this readable byte span.
    let bytes = unsafe { std::slice::from_raw_parts(tag, len as usize) };
    let [b'"', inner @ .., b'"'] = bytes else {
        return None;
    };
    // ASCII subset of RFC etagc. Do not trim, unquote or case-fold.
    inner
        .iter()
        .all(|b| matches!(b, 0x21 | 0x23..=0x7e))
        .then_some(bytes)
}

/// Scalar transfer facts only. No result grants permission to play a file.
#[no_mangle]
pub extern "C" fn viora_range_status_v1(
    status: i32,
    partial: i64,
    expected_total: i64,
    start: i64,
    end: i64,
    range_total: i64,
    content_length: i64,
    strong_match: i32,
    received: i64,
    complete: i32,
) -> i32 {
    use crate::{download_range::Response, emby_playback::ResolveError};
    if !matches!(strong_match, 0 | 1) {
        return ResolveError::InvalidResponse as i32;
    }
    let body = match (received, complete) {
        (-1, 0) => None,
        (0.., 0 | 1) => Some((received, complete == 1)),
        _ => return ResolveError::InvalidResponse as i32,
    };
    let range = (start, end, range_total);
    Response {
        status,
        partial,
        expected_total,
        content_range: (range != (-1, -1, -1)).then_some(range),
        content_length,
        strong_match: strong_match == 1,
    }
    .decide(body)
    .map_or_else(|err| err, |plan| plan as i32)
}

#[no_mangle]
pub extern "system" fn Java_com_viora_nativeplayer_tv_RustCore_rangeStatus(
    _: *mut c_void,
    _: *mut c_void,
    status: i32,
    partial: i64,
    expected_total: i64,
    start: i64,
    end: i64,
    range_total: i64,
    content_length: i64,
    strong_match: i32,
    received: i64,
    complete: i32,
) -> i32 {
    viora_range_status_v1(
        status,
        partial,
        expected_total,
        start,
        end,
        range_total,
        content_length,
        strong_match,
        received,
        complete,
    )
}

#[cfg(all(feature = "favorite-jni", target_os = "android"))]
/// # Safety
/// The VM supplies its current JNI environment and valid Java byte arrays.
#[no_mangle]
pub unsafe extern "system" fn Java_com_viora_nativeplayer_tv_ProviderPaths_directMp4Path(
    env: *mut c_void,
    _: *mut c_void,
    provider: i32,
    prefix: *mut c_void,
    item: *mut c_void,
) -> *mut c_void {
    unsafe { viora_direct_mp4_from_java(env, provider, prefix, item) }
}

// Scalar only: the host owns origins, headers and response bytes.
#[no_mangle]
pub extern "system" fn Java_com_viora_nativeplayer_tv_FixtureMediaRange_mediaRangeStatus(
    _: *mut c_void,
    _: *mut c_void,
    status: i32,
    want_first: i64,
    want_last: i64,
    expected_total: i64,
    got_first: i64,
    got_last: i64,
    got_total: i64,
    content_length: i64,
    strong_match: i32,
    received: i64,
    clean_eof: i32,
) -> i32 {
    viora_media_range_status_v1(
        status,
        want_first,
        want_last,
        expected_total,
        got_first,
        got_last,
        got_total,
        content_length,
        strong_match,
        received,
        clean_eof,
    )
}

/// Scalar restart facts only. IDs and verified file handles stay on the host.
#[no_mangle]
pub extern "C" fn viora_offline_status_v1(
    identity: i32,
    saved: i32,
    received: i64,
    total: i64,
    observed: i32,
    bytes: i64,
    verified: i32,
) -> i32 {
    use crate::downloads::{reconcile_owned, File, Offline, Saved};
    let status = match identity {
        0 => Offline::WrongCopy,
        2 => Offline::InvalidIdentity,
        1 => {
            if received < 0 || bytes < 0 || total < -1 {
                return -3;
            }
            let state = match saved {
                0 => Saved::Queued,
                1 => Saved::Downloading,
                2 => Saved::Paused,
                3 => Saved::Failed,
                4 => Saved::Done { received },
                _ => return -8,
            };
            let file = match (observed, verified) {
                (0, 0) if bytes == 0 => File::Missing,
                (1, 0) if bytes == 0 => File::Unavailable,
                (2, 0) => File::Part(bytes),
                (3, 0 | 1) => File::Final {
                    bytes,
                    verified: verified == 1,
                },
                _ => return -8,
            };
            reconcile_owned(state, (total != -1).then_some(total), file)
        }
        _ => return -8,
    };
    match status {
        Offline::Ready { .. } => 1,
        Offline::Paused { .. } => 2,
        Offline::Failed { .. } => 3,
        Offline::WrongCopy => -1,
        Offline::InvalidIdentity => -2,
        Offline::InvalidSize => -3,
        Offline::Missing => -4,
        Offline::Unavailable => -5,
        Offline::Unverified => -6,
        Offline::Uncommitted => -7,
    }
}

#[no_mangle]
pub extern "system" fn Java_com_viora_nativeplayer_tv_RustCore_offlineStatus(
    _: *mut c_void,
    _: *mut c_void,
    identity: i32,
    saved: i32,
    received: i64,
    total: i64,
    observed: i32,
    bytes: i64,
    verified: i32,
) -> i32 {
    viora_offline_status_v1(identity, saved, received, total, observed, bytes, verified)
}

#[cfg(test)]
mod offline_status_tests {
    use super::viora_offline_status_v1 as status;

    #[test]
    fn only_an_exact_verified_final_can_be_ready() {
        let n = i64::MAX;
        assert_eq!(status(1, 4, n, n, 3, n, 1), 1);
        assert_eq!(status(1, 4, n, n, 3, n - 1, 1), -3);
        assert_eq!(status(1, 4, n, -1, 3, n, 1), -6);
        assert_eq!(status(1, 4, n, n, 3, n, 0), -6);
        assert_eq!(status(1, 4, n, n, 2, n, 0), -7);
        assert_eq!(status(1, 4, n, n, 0, 0, 0), -4);
        assert_eq!(status(1, 4, n, n, 1, 0, 0), -5);
        assert_eq!(status(0, 4, n, n, 3, n, 1), -1);
        assert_eq!(status(2, 4, n, n, 3, n, 1), -2);
        for saved in 0..=3 {
            assert_eq!(status(1, saved, n, n, 3, n, 1), -7);
            assert_eq!(
                status(1, saved, 0, n, 2, n, 0),
                if saved == 3 { 3 } else { 2 }
            );
        }
    }

    #[test]
    fn reject_unknown_or_contradictory_scalar_facts() {
        for invalid in [-1, 5, i32::MAX] {
            assert_eq!(status(invalid, 4, 2, 2, 3, 2, 1), -8);
            assert_eq!(status(1, invalid, 2, 2, 3, 2, 1), -8);
            assert_eq!(status(1, 4, 2, 2, invalid, 2, 1), -8);
            assert_eq!(status(1, 4, 2, 2, 3, 2, invalid), -8);
        }
        assert_eq!(status(1, 4, 2, 2, 2, 2, 1), -8);
        assert_eq!(status(1, 4, 2, 2, 0, 2, 0), -8);
        assert_eq!(status(1, 4, 2, 2, 3, -1, 1), -3);
        assert_eq!(status(1, 0, -1, -1, 2, 2, 0), -3);
        assert_eq!(status(1, 4, 2, i64::MIN, 3, 2, 1), -3);
    }
}

#[cfg(test)]
#[test]
fn home_artwork_abi_only_writes_a_complete_valid_path() {
    let (prefix, user, item) = (b"/nas/", b"owned", b"title");
    let mut out = [0xAu8; 256];
    let call = |role, target: &mut [u8]| {
        // SAFETY: all spans borrow valid Rust slices for the duration of the call.
        unsafe {
            viora_home_artwork_target_v1(
                2,
                prefix.as_ptr(),
                prefix.len() as u32,
                user.as_ptr(),
                user.len() as u32,
                item.as_ptr(),
                item.len() as u32,
                role,
                target.as_mut_ptr(),
                target.len() as u32,
            )
        }
    };
    assert_eq!(call(9, &mut out), -1);
    assert_eq!(call(1, &mut out[..24]), -2);
    assert_eq!(out, [0xA; 256]);
    let count = call(2, &mut out);
    assert!(count > 0);
    assert_eq!(
        &out[..count as usize],
        b"/nas/Items/title/Images/Backdrop/0?MaxWidth=1920&MaxHeight=1080&Format=Jpg"
    );
}
