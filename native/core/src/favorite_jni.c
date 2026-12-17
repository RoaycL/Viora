// Optional platform JNI bridge, compiled against the target JDK/NDK.
#include <jni.h>
#include <stdint.h>
#include <stdlib.h>
#include "viora_core.h"

typedef int32_t (*SelectIndices)(const uint8_t *, uint32_t, uint8_t *, uint32_t);

static int32_t indices_from_java(JNIEnv *env, jbyteArray rows, jbyteArray primary,
                                 SelectIndices select_indices) {
    if (env == NULL || rows == NULL)
        return -1;
    jsize size = (*env)->GetArrayLength(env, rows);
    if (size < 2 || size > 256 * 1024)
        return -1;
    jsize capacity = primary == NULL ? 0 : (*env)->GetArrayLength(env, primary);
    uint8_t *input = malloc((size_t)size);
    if (input == NULL)
        return -1;
    (*env)->GetByteArrayRegion(env, rows, 0, size, (jbyte *)input);
    if ((*env)->ExceptionCheck(env)) {
        free(input);
        return -1;
    }
    uint8_t result[2 * 1000];
    uint32_t out_cap = capacity > (jsize)sizeof(result) ? sizeof(result) : (uint32_t)capacity;
    int32_t count = select_indices(input, (uint32_t)size, result, out_cap);
    free(input);
    if (count > 0) {
        if ((uint32_t)count > out_cap / 2)
            return -1;
        (*env)->SetByteArrayRegion(env, primary, 0, 2 * count, (const jbyte *)result);
        if ((*env)->ExceptionCheck(env))
            return -1;
    }
    return count;
}

int32_t viora_favorite_primary_from_java(JNIEnv *env, jbyteArray rows,
                                        jbyteArray primary) {
    return indices_from_java(env, rows, primary, viora_favorite_primary_v1);
}

int32_t viora_search_snapshot_from_java(JNIEnv *env, jbyteArray input,
                                       jbyteArray matches) {
    return indices_from_java(env, input, matches, viora_search_snapshot_v1);
}

int32_t viora_pick_subtitle_from_java(JNIEnv *env, jint pref, jbyteArray rows) {
    if (env == NULL || rows == NULL)
        return -1;
    jsize size = (*env)->GetArrayLength(env, rows);
    if (size < 2 || size > 65536)
        return -1;
    uint8_t *input = malloc((size_t)size);
    if (input == NULL)
        return -1;
    (*env)->GetByteArrayRegion(env, rows, 0, size, (jbyte *)input);
    int32_t result = (*env)->ExceptionCheck(env)
        ? -1 : viora_pick_subtitle_v1(pref, input, (uint32_t)size);
    free(input);
    return result;
}

static jbyteArray target_to_java(JNIEnv *env, const uint8_t *out, uint32_t capacity, int32_t size) {
    if (size <= 0 || (uint32_t)size > capacity)
        return NULL;
    jbyteArray result = (*env)->NewByteArray(env, size);
    if (result)
        (*env)->SetByteArrayRegion(env, result, 0, size, (const jbyte *)out);
    return result;
}

// Only the decoded reverse-proxy prefix and, for Views, the current opaque
// account ID cross JNI. No host, credentials, server response, or token.
jbyteArray viora_provider_target_from_java(JNIEnv *env, jint provider, jint step,
                                          jbyteArray prefix, jbyteArray account) {
    if (env == NULL || prefix == NULL || (step == 2) != (account != NULL))
        return NULL;
    jsize n = (*env)->GetArrayLength(env, prefix);
    jsize m = account ? (*env)->GetArrayLength(env, account) : 0;
    if (n > 2048 || m > 256)
        return NULL;
    uint8_t path[2048], user[256], out[7168]; // 3 * (2048 + 256) plus fixed path
    if (n > 0)
        (*env)->GetByteArrayRegion(env, prefix, 0, n, (jbyte *)path);
    if ((*env)->ExceptionCheck(env))
        return NULL;
    if (m > 0)
        (*env)->GetByteArrayRegion(env, account, 0, m, (jbyte *)user);
    if ((*env)->ExceptionCheck(env))
        return NULL;
    int32_t size;
    switch (step) {
        case 0:
            size = viora_public_info_target_v1(provider, path, (uint32_t)n, out, sizeof out);
            break;
        case 1:
            size = viora_login_target_v1(provider, path, (uint32_t)n, out, sizeof out);
            break;
        case 2:
            size = viora_views_target_v1(provider, path, (uint32_t)n, user, (uint32_t)m, out, sizeof out);
            break;
        default:
            return NULL;
    }
    return target_to_java(env, out, sizeof out, size);
}

jbyteArray viora_playback_metadata_from_java(JNIEnv *env, jint provider, jbyteArray prefix,
                                             jbyteArray account, jbyteArray item) {
    if (env == NULL || prefix == NULL || account == NULL || item == NULL)
        return NULL;
    jsize n = (*env)->GetArrayLength(env, prefix);
    jsize m = (*env)->GetArrayLength(env, account);
    jsize k = (*env)->GetArrayLength(env, item);
    if (n > 2048 || m <= 0 || m > 256 || k <= 0 || k > 256)
        return NULL;
    uint8_t path[2048], user[256], id[256], out[7936]; // percent-encoded prefix, two IDs and fixed suffix
    if (n > 0)
        (*env)->GetByteArrayRegion(env, prefix, 0, n, (jbyte *)path);
    if ((*env)->ExceptionCheck(env))
        return NULL;
    (*env)->GetByteArrayRegion(env, account, 0, m, (jbyte *)user);
    if ((*env)->ExceptionCheck(env))
        return NULL;
    (*env)->GetByteArrayRegion(env, item, 0, k, (jbyte *)id);
    if ((*env)->ExceptionCheck(env))
        return NULL;
    int32_t size = viora_playback_metadata_target_v1(
        provider, path, (uint32_t)n, user, (uint32_t)m, id, (uint32_t)k, out, sizeof out);
    return target_to_java(env, out, sizeof out, size);
}

jbyteArray viora_direct_mp4_from_java(JNIEnv *env, jint provider, jbyteArray prefix, jbyteArray item) {
    if (env == NULL || prefix == NULL || item == NULL)
        return NULL;
    jsize n = (*env)->GetArrayLength(env, prefix);
    jsize k = (*env)->GetArrayLength(env, item);
    if (n > 2048 || k <= 0 || k > 256)
        return NULL;
    uint8_t path[2048], id[256], out[7168];
    if (n > 0)
        (*env)->GetByteArrayRegion(env, prefix, 0, n, (jbyte *)path);
    if ((*env)->ExceptionCheck(env))
        return NULL;
    (*env)->GetByteArrayRegion(env, item, 0, k, (jbyte *)id);
    if ((*env)->ExceptionCheck(env))
        return NULL;
    int32_t size = viora_direct_mp4_path_v1(provider, path, (uint32_t)n, id, (uint32_t)k, out, sizeof out);
    return target_to_java(env, out, sizeof out, size);
}

jbyteArray viora_catalog_items_from_java(JNIEnv *env, jint provider, jbyteArray prefix,
                                         jbyteArray user, jbyteArray library, jint offset) {
    if (env == NULL || prefix == NULL || user == NULL || library == NULL)
        return NULL;
    jsize n = (*env)->GetArrayLength(env, prefix);
    jsize m = (*env)->GetArrayLength(env, user);
    jsize k = (*env)->GetArrayLength(env, library);
    if (n > 2048 || m <= 0 || m > 256 || k <= 0 || k > 256)
        return NULL;
    uint8_t path[2048], account[256], id[256], out[8704];
    if (n > 0)
        (*env)->GetByteArrayRegion(env, prefix, 0, n, (jbyte *)path);
    if ((*env)->ExceptionCheck(env))
        return NULL;
    (*env)->GetByteArrayRegion(env, user, 0, m, (jbyte *)account);
    if ((*env)->ExceptionCheck(env))
        return NULL;
    (*env)->GetByteArrayRegion(env, library, 0, k, (jbyte *)id);
    if ((*env)->ExceptionCheck(env))
        return NULL;
    int32_t size = viora_items_target_v1(
        provider, path, (uint32_t)n, account, (uint32_t)m, id, (uint32_t)k, offset, out, sizeof out);
    return target_to_java(env, out, sizeof out, size);
}

#ifndef __ANDROID__
// JVM tests link the same array bridge to the host Rust C ABI. On Android,
// the cdylib exports this name via Rust instead (its linker export list).
JNIEXPORT jbyteArray JNICALL Java_com_viora_nativeplayer_tv_ProviderPaths_target(
    JNIEnv *env, jobject self, jint provider, jint step, jbyteArray prefix, jbyteArray account) {
    (void)self;
    return viora_provider_target_from_java(env, provider, step, prefix, account);
}

JNIEXPORT jbyteArray JNICALL Java_com_viora_nativeplayer_tv_ProviderPaths_playbackMetadataTarget(
    JNIEnv *env, jobject self, jint provider, jbyteArray prefix, jbyteArray account, jbyteArray item) {
    (void)self;
    return viora_playback_metadata_from_java(env, provider, prefix, account, item);
}

JNIEXPORT jbyteArray JNICALL Java_com_viora_nativeplayer_tv_ProviderPaths_directMp4Path(
    JNIEnv *env, jobject self, jint provider, jbyteArray prefix, jbyteArray item) {
    (void)self;
    return viora_direct_mp4_from_java(env, provider, prefix, item);
}

JNIEXPORT jbyteArray JNICALL Java_com_viora_nativeplayer_tv_ProviderPaths_catalogItemsTarget(
    JNIEnv *env, jobject self, jint provider, jbyteArray prefix, jbyteArray user, jbyteArray library, jint offset) {
    (void)self;
    return viora_catalog_items_from_java(env, provider, prefix, user, library, offset);
}

// Host tests only: no Android JNI or application surface for this rehearsal.
JNIEXPORT jint JNICALL Java_com_viora_nativeplayer_tv_VerifiedRepresentationNative_classify(
    JNIEnv *env, jobject self, jint status, jlong want_first, jlong want_last, jlong expected_total,
    jlong got_first, jlong got_last, jlong got_total, jlong content_length,
    jbyteArray expected_etag, jbyteArray got_etag, jlong received, jint clean_eof) {
    (void)self;
    if (env == NULL)
        return -9;
    jsize expected_size = expected_etag == NULL ? 0 : (*env)->GetArrayLength(env, expected_etag);
    jsize got_size = got_etag == NULL ? 0 : (*env)->GetArrayLength(env, got_etag);
    uint8_t expected_bytes[256], got_bytes[256];
    if ((expected_etag != NULL && expected_size == 0) ||
        expected_size > (jsize)sizeof expected_bytes || got_size > (jsize)sizeof got_bytes)
        return -12;
    if (expected_size > 0)
        (*env)->GetByteArrayRegion(env, expected_etag, 0, expected_size, (jbyte *)expected_bytes);
    if ((*env)->ExceptionCheck(env))
        return -12;
    if (got_size > 0)
        (*env)->GetByteArrayRegion(env, got_etag, 0, got_size, (jbyte *)got_bytes);
    if ((*env)->ExceptionCheck(env))
        return -12;
    return viora_verified_media_range_status_v1(status, want_first, want_last, expected_total,
        got_first, got_last, got_total, content_length,
        expected_size == 0 ? NULL : expected_bytes, (uint32_t)expected_size,
        got_size == 0 ? NULL : got_bytes, (uint32_t)got_size, received, clean_eof);
}
#endif
