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
/* Local bookmark phases 0 ready, 1 playing, 2 pending restart, 3 ended, 4 closed.
 * Events 0 playing, 1 sample, 2 seek, 3 ended, 4 stop. Missing position = -1.
 * Result -1 rejects bad codes. Otherwise bits 0..2 hold the next phase,
 * bit 3 stores ms, bit 4 clears the bookmark, neither leaves it unchanged. */
int32_t viora_bookmark_step_v1(int32_t phase, int32_t event, int64_t ms);

/* One identity-encoded download. Host binds the committed prefix (partial)
 * and known positive expected_total to the same server/account/item/source.
 * Request bytes=partial- only if partial > 0. Recheck durable prefix on retry;
 * an interrupted response's received count is not a committed offset.
 * Require a single positive Content-Length; reject duplicate, malformed or
 * multipart ranges. Content-Range bytes start-end/total inclusive; use three
 * -1s only when absent. strong_match=1 only for the exact same strong ETag
 * as sent in If-Range, else 0. Status: HTTP, -1 timeout, -2 cancel, -3 I/O.
 * Preflight (received=-1, complete=0): 1 stage fresh (even after Range),
 * 2 append suffix. Cap writes at content_length. Recheck identical facts
 * with actual body bytes, complete=1 only on clean EOF, 0 on interruption.
 * 3 means check whole-file digest, length and generation before atomic
 * promotion; NEVER permission to play. Failures: negative ResolveError,
 * -12 validator mismatch, -13 body mismatch/interrupted, -14 HTTP 416. */
int32_t viora_range_status_v1(int32_t status, int64_t partial, int64_t expected_total,
                             int64_t start, int64_t end, int64_t range_total,
                             int64_t content_length, int32_t strong_match,
                             int64_t received, int32_t complete);

/* One synthetic HTTPS MP4 read, NOT a download. Host pins the same origin,
 * authorization, source, total (256 KiB < total <= 2 MiB) and strong ETag.
 * No redirects, retries, Transfer-Encoding, multipart or duplicate/coalesced
 * headers. Require video/mp4, absent or identity Content-Encoding and single
 * Content-Range (bytes, inclusive), Content-Length and ETag. strong_match=1
 * only for the exact pinned quoted strong ETag, 0 otherwise. Status as above.
 * Preflight with received=-1 and clean_eof=0: 1 permits reading at most the
 * requested span (1..65536 bytes). Recheck identical headers with actual
 * byte count and clean_eof=1 only on clean HTTP EOF, 0 on interruption.
 * 2 = exact 206 response only; host still checks digest and current owner.
 * Negative ResolveError (-9 includes 200/redirect or malformed range),
 * -12 validator mismatch, -13 incomplete/overlong body, -14 HTTP 416. */
int32_t viora_media_range_status_v1(int32_t status, int64_t want_first, int64_t want_last,
                                   int64_t expected_total, int64_t got_first, int64_t got_last,
                                   int64_t got_total, int64_t content_length, int32_t strong_match,
                                   int64_t received, int32_t clean_eof);

/* Stateless HTTPS media evidence, not a lease or playback permission.
 * Apply the same HTTP/header, status/EOF and host ownership rules as
 * media_range_status_v1. Hosts must issue exactly one authenticated 0–0
 * probe per new lease with no If-Range: expected_total=0 and expected_etag
 * NULL/0. Require a positive got_total and stage no more than one byte.
 * Only after result 2 may the host bind got_total and got_etag to the live
 * scope; always discard the probe byte. Later reads require a positive
 * expected_total (up to INT64_MAX) and an exact match to that pinned total
 * and strong tag. Reject and retire on failure, never switch representation
 * or fall back to 200/Last-Modified. Tag spans are borrowed, ASCII quoted
 * strong entities with 2–256 bytes including quotes, no NUL termination.
 * Result 1: stage 1..65536 bytes only. Result 2: exact body at clean EOF;
 * the host must still recheck active ownership at byte publication. */
int32_t viora_verified_media_range_status_v1(
    int32_t status, int64_t want_first, int64_t want_last, int64_t expected_total,
    int64_t got_first, int64_t got_last, int64_t got_total, int64_t content_length,
    const uint8_t *expected_etag, uint32_t expected_etag_len,
    const uint8_t *got_etag, uint32_t got_etag_len, int64_t received, int32_t clean_eof);

/* Offline restart observation, no file I/O. Host checks exact server,
 * account, item and source (identity: 0 mismatch, 1 match, 2 invalid).
 * saved: 0 queued, 1 downloading, 2 paused, 3 failed, 4 done.
 * received >= 0 is authoritative only for done. total: -1 unknown or > 0.
 * observed: 0 absent or 1 inaccessible (bytes=0), 2 part, 3 final.
 * verified: 1 only on host-verified final contents, 0 otherwise.
 * Returns 1 ready (the ONLY playable result), 2 paused, 3 failed;
 * -1 wrong copy, -2 invalid identity, -3 invalid size, -4 missing,
 * -5 unavailable, -6 unverified, -7 uncommitted, -8 bad arguments. */
int32_t viora_offline_status_v1(int32_t identity, int32_t saved, int64_t received,
                                int64_t total, int32_t observed, int64_t bytes,
                                int32_t verified);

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
/* Initial subtitle preference: 0 auto (default), 1 zhHans, 2 zhHant,
 * 3 English, 4 off. Caller owns a readable snapshot of supported tracks:
 * LE u16 count <=128, each row u8 external (0/1), then language and title
 * each as LE u16 byte length (0..256) followed by strict UTF-8. No trailing
 * bytes. Entire packet <=65536 bytes, including the count (empty: 00 00).
 * Returns -1 invalid (apply nothing), 0 unchanged (auto or no match),
 * 1 disable, 2+i choose zero-based input row i. Never a player track ID. */
int32_t viora_pick_subtitle_v1(int32_t pref, const uint8_t *rows, uint32_t len);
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

/* Tightening-only, no account/profile authorization. No secrets or IO. Both
 * require version=1 and age=7/12/16. Distinct live input and output spans.
 * Target returns positive byte length, -1 invalid input, -2 invalid capacity.
 * A valid target span of 1..8192 bytes is cleared even on failure. */
int32_t viora_restricted_items_target_v1(uint32_t version, int32_t provider,
    const uint8_t *prefix, uint32_t prefix_len, const uint8_t *user, uint32_t user_len,
    const uint8_t *library, uint32_t library_len, int32_t offset, int32_t age,
    uint8_t *target, uint32_t capacity);
/* Ratings: count little-endian uint16 lengths each followed by strict UTF-8
 * (<=256 bytes); FFFF=explicit null without payload. count<=100, bytes<=25800.
 * block_unrated=0 admits only explicit unrated forms as unrated: explicit null, empty,
 * NR, UNRATED, NOT RATED or NOTRATED (ASCII case-insensitive, outer ASCII spaces ignored).
 * Other unknown nonempty classifications are hidden; malformed mixed numeric
 * labels or invalid UTF-8/control data reject the whole page without partial rows.
 * The host must reject missing/misspelled/duplicates, not encode them as null.
 * Accepted named labels and US/DE/GB/JP codes use explicit vocabularies.
 * Bare canonical numeric age is 0..99 (optional +, no leading zero); FSK and
 * DE/DE-FSK admit only exact 0/6/12/16/18, never this generic numeric grammar.
 * block_unrated must be 0 or 1. Result: 24 on success, -1 invalid data,
 * -2 invalid output. Capacity must be exactly 24; the first min(capacity,24)
 * writable bytes are cleared before validation. Little-endian layout:
 * u32 version=1, i32 next RAW offset (-1=end), u64 low/u64 high visible
 * masks (bit i for original row i). No title, credential or handle is returned. */
int32_t viora_restricted_page_v1(uint32_t version, int32_t age, int32_t block_unrated,
    int32_t start, int32_t expected_total, int32_t total, int32_t count,
    const uint8_t *ratings, uint32_t bytes, uint8_t *out, uint32_t capacity);

// Authenticated Home artwork request target (role 1 poster, 2 first backdrop).
// Positive byte count on success, -1 invalid input, -2 output too short.
// The host checks account/catalog ownership and TLS before attaching auth.
int32_t viora_home_artwork_target_v1(int32_t provider, const uint8_t *prefix,
                                    uint32_t prefix_len, const uint8_t *user,
                                    uint32_t user_len, const uint8_t *item,
                                    uint32_t item_len, int32_t role,
                                    uint8_t *target, uint32_t capacity);

/* Same span and error contract; user and item are UTF-8 IDs (1–256 bytes). */
int32_t viora_playback_info_target_v1(int32_t provider, const uint8_t *prefix,
                                      uint32_t prefix_len, const uint8_t *user,
                                      uint32_t user_len, const uint8_t *item,
                                      uint32_t item_len, uint8_t *target, uint32_t capacity);

/* Same spans and status as playback_info. Metadata-only POST, IsPlayback
 * and AutoOpenLiveStream both false. Only the host handles auth and body. */
int32_t viora_playback_metadata_target_v1(int32_t provider, const uint8_t *prefix,
                                          uint32_t prefix_len, const uint8_t *user,
                                          uint32_t user_len, const uint8_t *item,
                                          uint32_t item_len, uint8_t *target, uint32_t capacity);

/* Same span and error contract; decoded prefix and UTF-8 item (1–256 bytes).
 * Returns only /.../Videos/{encoded item}/stream.mp4. No query, origin,
 * credentials or session. Host must bind to the selected metadata receipt. */
int32_t viora_direct_mp4_path_v1(int32_t provider, const uint8_t *prefix,
                                 uint32_t prefix_len, const uint8_t *item,
                                 uint32_t item_len, uint8_t *target, uint32_t capacity);

/* Fixture-only MP4 target; all four UTF-8 IDs are required (1–256 bytes). */
int32_t viora_fixture_stream_target_v1(int32_t provider, const uint8_t *prefix,
                                        uint32_t prefix_len, const uint8_t *user,
                                        uint32_t user_len, const uint8_t *item,
                                        uint32_t item_len, const uint8_t *source,
                                        uint32_t source_len, const uint8_t *session,
                                        uint32_t session_len, uint8_t *target, uint32_t capacity);

/* Read-only item metadata for an authenticated account. Same buffer result
 * contract as progress; this does not request playback, sources, or a stream. */
int32_t viora_item_detail_target_v1(int32_t provider, const uint8_t *prefix,
                                    uint32_t prefix_len, const uint8_t *user,
                                    uint32_t user_len, const uint8_t *item,
                                    uint32_t item_len, uint8_t *target, uint32_t capacity);

/* Compare the returned UTF-8 Id to the original request's opaque item ID.
 * Returns 0 on exact match; -9 for invalid/missing/mismatched IDs; otherwise
 * the usual negative provider status (including -3 for cancellation).
 * For non-200 status no identifier buffers are read. The host still checks
 * bounded JSON, server/account, current selection generation and cancellation. */
int32_t viora_item_detail_reply_v1(int32_t status, const uint8_t *requested,
                                   uint32_t requested_len, const uint8_t *returned,
                                   uint32_t returned_len);

/* Same span contract as playback info; read progress for the account/item. */
int32_t viora_progress_target_v1(int32_t provider, const uint8_t *prefix,
                                 uint32_t prefix_len, const uint8_t *user,
                                 uint32_t user_len, const uint8_t *item,
                                 uint32_t item_len, uint8_t *target, uint32_t capacity);

/* Same span contract as login; build the Sessions/Playing/Stopped target. */
int32_t viora_stopped_target_v1(int32_t provider, const uint8_t *prefix,
                                uint32_t prefix_len, uint8_t *target, uint32_t capacity);

/* Search one complete, authorized catalog snapshot, not the server.
 * Input <=262144 bytes. LE u16 query byte length (0..256), query, LE u16
 * count (0..1000), then each LE u16 title byte length (1..512) and title.
 * Strict UTF-8, no trailing data. Fold fullwidth ASCII and U+3000, trim,
 * then lowercase. Blank query returns zero after full input validation.
 * Returns up to 100 zero-based LE u16 indices: exact matches first, then
 * substrings, stable within each group. Use only with the same snapshot.
 * Capacity in bytes. Caller owns both spans. -1 invalid input, -2 short
 * or absent required output; no writes on error or zero matches. */
int32_t viora_search_snapshot_v1(const uint8_t *input, uint32_t input_len,
                                 uint8_t *out, uint32_t out_capacity);

/* Single prevalidated account, <=1000 rows and <=256 KiB of input.
 * Wire: LE u16 count; per row u8 kind (1 Movie/2 Series), LE u16 year
 * (0 unknown), then five LE u16 lengths, each followed by its UTF-8 field:
 * item, normalized title, TMDb, IMDb, TVDb. Only IDs may be absent (length 0).
 * Returns count of LE u16 primary indices, -1 malformed, -2 output short.
 * Capacity is bytes. Caller owns both spans; no writes on failure. */
int32_t viora_favorite_primary_v1(const uint8_t *rows, uint32_t len,
                                  uint8_t *primary, uint32_t capacity);

#ifdef __cplusplus
}
#endif
#endif
