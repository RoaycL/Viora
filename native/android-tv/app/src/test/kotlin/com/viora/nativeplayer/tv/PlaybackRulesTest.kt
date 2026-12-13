package com.viora.nativeplayer.tv

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class PlaybackRulesTest {
    @Test fun pickerCannotInjectPathsOrStreams() {
        assertTrue(isDocument("content", "com.android.externalstorage.documents"))
        for (scheme in listOf(null, "file", "http", "https", "rtsp", "data")) {
            assertFalse(isDocument(scheme, "host"))
        }
        assertFalse(isDocument("content", null))
        assertFalse(isDocument("content", " "))
    }

    // playback-contract-v1: only seekAndReport.positionMs is needed by the local player.
    @Test fun seekClampsOvershootButNotExactEnd() {
        assertEquals(6_543_219L, seekTarget(6_543_200, 19, 7_200_000))
        assertEquals(0L, seekTarget(123, -10_000, 7_200_000))
        assertEquals(0L, seekTarget(100, 10_000, 850))
        assertEquals(19_000L, seekTarget(12_000, 10_000, 20_000))
        assertEquals(20_000L, seekTarget(10_000, 10_000, 20_000))
    }

    @Test fun unknownDurationDoesNotRewindOrOverflow() {
        assertEquals(999L, seekTarget(1, 998, -1))
        assertEquals(10_000L, seekTarget(-1, 10_000, Long.MIN_VALUE + 1))
        assertEquals(Long.MAX_VALUE, seekTarget(Long.MAX_VALUE - 2, 10_000, -1))
    }
}
