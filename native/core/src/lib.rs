//! Native media policy only. No media bytes, network, UI, persistent store or account secrets.
mod abi;
pub mod catalog;
mod download_range;
pub mod downloads;
pub mod emby_playback;
pub mod emby_requests;
mod favorites;
pub mod grouping;
pub mod profile_policy;
pub mod progress;
pub mod provider_config;
mod search;
pub mod segments;
pub mod sources;
mod subtitles;

/// Media3 target from stable Android ExoController. The choice is in MiB;
/// heap and total device RAM are bytes. Zero total RAM means unavailable.
/// This is an allocation target, not a request to eagerly allocate a buffer.
pub fn playback_buffer_bytes(
    requested_mib: i32,
    heap_bytes: i64,
    total_ram_bytes: i64,
    low_ram_device: bool,
    leanback: bool,
) -> Option<i32> {
    const MIB: i64 = 1 << 20;
    if !matches!(requested_mib, 64 | 256 | 512 | 1024 | 2048)
        || heap_bytes <= 0
        || total_ram_bytes < 0
    {
        return None;
    }
    // Match the platform's (maxMemory * fraction).toLong(). Keep 2 GiB wide
    // until the last clamp: converting to the player's signed Int first wraps.
    let heap_limit = (heap_bytes as f64 * if leanback { 0.25 } else { 0.4 }) as i64;
    let mut target = (i64::from(requested_mib) * MIB).min(heap_limit);
    if low_ram_device || (1..=2560 * MIB).contains(&total_ram_bytes) {
        target = target.min(96 * MIB);
    }
    // Stable playback applies this floor *after* heap/low-RAM limits.
    Some(target.clamp(32 * MIB, i64::from(i32::MAX)) as i32)
}

/// Native engines can report negative position while preparing and negative
/// duration for unknown length. Only *overshooting* seeks move back one second.
pub fn seek_ms(base_ms: i64, delta_ms: i64, duration_ms: i64) -> i64 {
    let target = base_ms.max(0).saturating_add(delta_ms).max(0);
    if duration_ms >= 0 && target > duration_ms {
        (duration_ms - 1_000).max(0)
    } else {
        target
    }
}

/// Reopening a local file is not the same as comparing server records.
pub fn local_resume_ms(stored_ms: i64, duration_ms: i64, seekable: bool) -> i64 {
    if seekable && stored_ms > 0 && (duration_ms < 0 || stored_ms < duration_ms) {
        stored_ms
    } else {
        0
    }
}

/// None = timeout/no refresh. Timestamps are UTC ms, never playback positions.
#[derive(Debug, Clone, Copy)]
pub struct ServerProgress {
    pub position_ms: u64,
    pub played: bool,
    pub at_ms: Option<u64>,
}

/// Explicit start positions bypass the server. Cross-server state can only be
/// replaced by a strictly newer observation, including a rewind or completion.
pub fn resume_ms(
    start_ms: u64,
    resume: bool,
    carried_at_ms: Option<u64>,
    fresh: Option<ServerProgress>,
) -> u64 {
    let Some(row) = fresh.filter(|_| resume) else {
        return start_ms;
    };
    if let Some(carried) = carried_at_ms {
        if row.at_ms.is_none_or(|at| at <= carried) {
            return start_ms;
        }
        if row.played {
            return 0;
        }
    } else if row.position_ms == 0 && !row.played {
        return start_ms;
    }
    row.position_ms
}

/// Wire times, never narrowed to i32. Reject values which cannot be encoded.
#[derive(Debug, PartialEq, Eq)]
pub struct ReportTimes {
    pub emby_jellyfin_ticks: i64,
    pub plex_ms: String,
    pub fnos_seconds: u64,
}

pub fn report_times(position_ms: u64) -> Result<ReportTimes, &'static str> {
    let ticks = i64::try_from(position_ms)
        .ok()
        .and_then(emby_report_ticks)
        .ok_or("position_ms exceeds the Emby/Jellyfin signed tick range")?;
    Ok(ReportTimes {
        emby_jellyfin_ticks: ticks,
        plex_ms: position_ms.to_string(),
        fnos_seconds: position_ms / 1_000,
    })
}

pub(crate) fn emby_report_ticks(position_ms: i64) -> Option<i64> {
    if position_ms < 0 {
        return None;
    }
    position_ms.checked_mul(10_000)
}
