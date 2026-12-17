// Shared Linux JVM/Android Debug bridge. Never part of the Release JNI library.
#include <jni.h>
#include <stdint.h>
#include "viora_core.h"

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
