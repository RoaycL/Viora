// Optional platform JNI bridge, compiled against the target JDK/NDK.
#include <jni.h>
#include <stdint.h>
#include <stdlib.h>
#include "viora_core.h"

int32_t viora_favorite_primary_from_java(JNIEnv *env, jbyteArray rows,
                                        jbyteArray primary) {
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
    int32_t count = viora_favorite_primary_v1(input, (uint32_t)size, result, out_cap);
    free(input);
    if (count > 0) {
        (*env)->SetByteArrayRegion(env, primary, 0, 2 * count, (const jbyte *)result);
        if ((*env)->ExceptionCheck(env))
            return -1;
    }
    return count;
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
