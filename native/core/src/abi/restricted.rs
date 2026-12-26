//! Pure, tightening-only library operations. Not an authority, network client or profile loader.
use super::{copy_provider_target, provider_id, ProviderTarget};
use crate::{
    catalog,
    profile_policy::{restricted_cap, restricted_visible},
};

/// # Safety
/// Non-null spans must be valid for their declared lengths; output must not alias inputs.
/// Only capacities 1..=8192 are supported. Any such output is cleared before validation.
#[no_mangle]
pub unsafe extern "C" fn viora_restricted_items_target_v1(
    version: u32,
    provider: i32,
    prefix: *const u8,
    prefix_len: u32,
    user: *const u8,
    user_len: u32,
    library: *const u8,
    library_len: u32,
    offset: i32,
    age: i32,
    target: *mut u8,
    capacity: u32,
) -> i32 {
    if target.is_null() || !(1..=8192).contains(&capacity) {
        return -2;
    }
    unsafe { std::ptr::write_bytes(target, 0, capacity as usize) };
    let Some(cap) = u8::try_from(age).ok().and_then(restricted_cap) else {
        return -1;
    };
    if version != 1 {
        return -1;
    }
    let (Some(user), Some(library)) = (unsafe {
        (
            provider_id(user, user_len),
            provider_id(library, library_len),
        )
    }) else {
        return -1;
    };
    unsafe {
        copy_provider_target(
            provider,
            prefix,
            prefix_len,
            target,
            capacity,
            ProviderTarget::Items(user, library, offset, Some(cap)),
        )
    }
}

/// First validate the original page shape. A zero mask is not the last page.
fn page(
    age: i32,
    block: i32,
    start: i32,
    expected: i32,
    total: i32,
    count: i32,
    data: &[u8],
) -> Option<[u8; 24]> {
    let age = u8::try_from(age).ok()?;
    restricted_cap(age)?;
    let block = match block {
        0 => false,
        1 => true,
        _ => return None,
    };
    let next = catalog::next_page(200, start, expected, total, count)
        .ok()?
        .unwrap_or(-1);
    let mut rows = data;
    let mut mask = [0u64; 2];
    for i in 0..count as usize {
        let (len, rest) = rows.split_at_checked(2)?;
        let n = u16::from_le_bytes([len[0], len[1]]);
        let (rating, tail) = if n == u16::MAX {
            (None, rest)
        } else {
            if n > 256 {
                return None;
            }
            let (rating, tail) = rest.split_at_checked(usize::from(n))?;
            (Some(std::str::from_utf8(rating).ok()?), tail)
        };
        rows = tail;
        if restricted_visible(age, block, rating).ok()? {
            mask[i / 64] |= 1 << (i % 64);
        }
    }
    if !rows.is_empty() {
        return None;
    }
    let mut out = [0u8; 24];
    out[0..4].copy_from_slice(&1u32.to_le_bytes());
    out[4..8].copy_from_slice(&next.to_le_bytes());
    out[8..16].copy_from_slice(&mask[0].to_le_bytes());
    out[16..24].copy_from_slice(&mask[1].to_le_bytes());
    Some(out)
}

/// # Safety
/// Non-null input and output spans must be valid, nonoverlapping and live during the call.
/// Writes a single fixed little-endian record; short spans are cleared, never overrun.
#[no_mangle]
pub unsafe extern "C" fn viora_restricted_page_v1(
    version: u32,
    age: i32,
    block: i32,
    start: i32,
    expected: i32,
    total: i32,
    count: i32,
    ratings: *const u8,
    bytes: u32,
    out: *mut u8,
    capacity: u32,
) -> i32 {
    if out.is_null() || capacity == 0 {
        return -2;
    }
    unsafe { std::ptr::write_bytes(out, 0, capacity.min(24) as usize) };
    if capacity != 24 {
        return -2;
    }
    if version != 1 || bytes > 25800 || (bytes != 0 && ratings.is_null()) {
        return -1;
    }
    let input = if bytes == 0 {
        &[][..]
    } else {
        unsafe { std::slice::from_raw_parts(ratings, bytes as usize) }
    };
    let Some(record) = page(age, block, start, expected, total, count, input) else {
        return -1;
    };
    unsafe { std::ptr::copy_nonoverlapping(record.as_ptr(), out, 24) };
    24
}

#[cfg(test)]
mod tests;
