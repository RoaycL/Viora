#ifndef VIORA_CORE_H
#define VIORA_CORE_H
#include <stdint.h>
#ifdef __cplusplus
extern "C" {
#endif

/* C calling convention. Require the exact ABI version before binding v1. */
uint32_t viora_abi_version(void);
/* Negative duration = unknown. Negative engine base = 0. Signed delta. */
int64_t viora_seek_ms_v1(int64_t base_ms, int64_t delta_ms, int64_t duration_ms);
/* seekable must be 0/1; returns -1 otherwise. Never seek to a negative result. */
int64_t viora_local_resume_ms_v1(int64_t stored_ms, int64_t duration_ms, int32_t seekable);

/* Status: HTTP code, -1 timeout, -2 cancelled or -3 transport. Count -1
 * means invalid body, 0 empty array. Requested index -2 defaults, -1 missing.
 * Returns zero-based index or negative ResolveError (emby_playback.rs). */
int32_t viora_emby_select_v1(int32_t status, int32_t provider_failure, int32_t count, int32_t requested_index);
/* -1 totals/count mean missing. Initial page uses expected_total -1. Returns
 * 0 for complete, a strictly advancing offset, or a negative ResolveError. */
int32_t viora_catalog_page_v1(int32_t status, int32_t offset, int32_t expected_total,
                              int32_t reported_total, int32_t count);
/* Continue Watching first page only. HTTP 200, total 0..100000, raw count
 * 0..min(20,total) before filtering; count is zero iff total is zero. Use -1
 * for missing numbers. Returns 0 on success or a negative ResolveError. */
int32_t viora_resume_feed_shape_v1(int32_t status, int32_t total, int32_t count);
/* Returns -1 for negative/overflowing input. */
int64_t viora_report_ticks_v1(int64_t position_ms);
/* Convert nonnegative 100 ns ticks to ms. Zero means start; a positive
 * result must be seekable and before duration_ms. Invalid observations: -1. */
int64_t viora_provider_resume_ms_v1(int64_t ticks, int64_t duration_ms, int32_t seekable);

/* Supported seconds: 5, 10, 15, 30. Returns milliseconds, or -1. */
int64_t viora_preferred_seek_ms_v1(int32_t seconds);
/* Android Media3 target in bytes, -1 for invalid input (never pass -1 on
 * to the player). Choices: 64/256/512/1024/2048 MiB, default 256 on absence.
 * Positive heap, total RAM >= 0 (unknown = 0), boolean flags must be 0/1. */
int32_t viora_playback_buffer_bytes_v1(int32_t requested_mib, int64_t heap_bytes,
                                       int64_t total_ram_bytes, int32_t low_ram_device,
                                       int32_t leanback);
/* Metadata draft only, not a connection or route. Provider codes: Emby 1,
 * Jellyfin 2, Plex 3, fnOS 4. Host checks normal UTF-8, trimming and control
 * characters; only the trimmed UTF-8 byte length crosses this boundary.
 * 0 valid, -1 unknown provider, -2 label length outside 1–256 bytes. */
int32_t viora_provider_draft_v1(int32_t provider_code, int32_t label_utf8_bytes);

/* UTF-8 prefix up to 2048 bytes; host rejects encoded separators before
 * decoding. Provider codes: Emby 1, Jellyfin 2. Caller owns readable input
 * and writable output spans. Returns bytes written (no trailing NUL),
 * -1 invalid input or -2 short/absent output; never writes on failure. */
int32_t viora_public_info_target_v1(int32_t provider, const uint8_t *prefix,
                                    uint32_t prefix_len, uint8_t *target, uint32_t capacity);
/* Same span and error contract, for POST /Users/AuthenticateByName. */
int32_t viora_login_target_v1(int32_t provider, const uint8_t *prefix,
                               uint32_t prefix_len, uint8_t *target, uint32_t capacity);

/* Same span and error contract; user is a readable UTF-8 ID (1–256 bytes). */
int32_t viora_views_target_v1(int32_t provider, const uint8_t *prefix,
                               uint32_t prefix_len, const uint8_t *user,
                               uint32_t user_len, uint8_t *target, uint32_t capacity);

/* Same span and error contract, with UTF-8 account/library IDs and a bounded
 * StartIndex. Use only initial offset 0 or the next-page ABI result. */
int32_t viora_items_target_v1(int32_t provider, const uint8_t *prefix,
                               uint32_t prefix_len, const uint8_t *user,
                               uint32_t user_len, const uint8_t *library,
                               uint32_t library_len, int32_t offset,
                               uint8_t *target, uint32_t capacity);

/* Same span and error contract; user and item are UTF-8 IDs (1–256 bytes). */
int32_t viora_playback_info_target_v1(int32_t provider, const uint8_t *prefix,
                                      uint32_t prefix_len, const uint8_t *user,
                                      uint32_t user_len, const uint8_t *item,
                                      uint32_t item_len, uint8_t *target, uint32_t capacity);

/* Fixture-only MP4 target; all four UTF-8 IDs are required (1–256 bytes). */
int32_t viora_fixture_stream_target_v1(int32_t provider, const uint8_t *prefix,
                                        uint32_t prefix_len, const uint8_t *user,
                                        uint32_t user_len, const uint8_t *item,
                                        uint32_t item_len, const uint8_t *source,
                                        uint32_t source_len, const uint8_t *session,
                                        uint32_t session_len, uint8_t *target, uint32_t capacity);

/* Same span contract as playback info; read progress for the account/item. */
int32_t viora_progress_target_v1(int32_t provider, const uint8_t *prefix,
                                 uint32_t prefix_len, const uint8_t *user,
                                 uint32_t user_len, const uint8_t *item,
                                 uint32_t item_len, uint8_t *target, uint32_t capacity);

/* Same span contract as login; build the Sessions/Playing/Stopped target. */
int32_t viora_stopped_target_v1(int32_t provider, const uint8_t *prefix,
                                uint32_t prefix_len, uint8_t *target, uint32_t capacity);

#ifdef __cplusplus
}
#endif
#endif
