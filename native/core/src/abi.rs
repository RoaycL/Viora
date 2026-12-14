//! Fixed-width scalar ABI. No pointers to Rust state or platform objects cross
//! the boundary. The JNI entry points do not call the VM or retain references.
use crate::{local_resume_ms, seek_ms};
use std::ffi::c_void;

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
