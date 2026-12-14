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

#ifdef __cplusplus
}
#endif
#endif
