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
