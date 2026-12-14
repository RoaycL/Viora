package com.viora.nativeplayer.tv

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Test

class RemoteRulesTest {
    @Before fun loadCore() = RustCore.checkAbi()

    private val preview = TvSeekPreview(target = RustCore::seekMs)

    @Test fun rapidTapsUsePreviewNotStalePlayerPositionAndCommitOnce() {
        assertEquals(800L, TvSeekPreview.DEBOUNCE_MS)
        assertEquals(11_000L, preview.step(1_000, -1, 1, false, 0))
        preview.release(1)
        assertEquals(21_000L, preview.step(1_100, -1, 1, false, 100))
        assertEquals(11_000L, preview.step(1_200, -1, -1, false, 200))
        assertEquals(11_000L, preview.take())
        assertNull(preview.take())
    }

    @Test fun repeatUsesTimeThresholdsAndCapsAnInputQueueStall() {
        preview.step(0, -1, 1, false, 0)
        // +250*60; then +1*240 with a 1 s floor at 1500 ms.
        assertEquals(25_000L, preview.step(0, -1, 1, true, 1_499))
        assertEquals(26_000L, preview.step(0, -1, 1, true, 1_500))
        assertEquals(35_600L, preview.step(0, -1, 1, true, 1_540))
        assertEquals(95_600L, preview.step(0, -1, 1, true, 3_960))
        assertEquals(134_000L, preview.step(0, -1, 1, true, 4_000))
        assertEquals(194_000L, preview.step(0, -1, 1, true, 9_000))
    }

    @Test fun reversedReleasedAndRetiredRepeatsCannotResurrectASeek() {
        assertNull(preview.step(0, -1, 1, true, 10))
        preview.step(6_000, -1, 1, false, 20)
        preview.step(6_000, -1, -1, false, 50)
        assertNull(preview.step(0, -1, -1, true, 49))
        assertNull(preview.step(0, -1, 1, true, 60))
        preview.release(-1)
        assertNull(preview.step(0, -1, -1, true, 70))
        assertEquals(6_000L, preview.take())
        assertNull(preview.step(0, -1, 1, true, 80))
        assertEquals(0L, preview.step(5, 850, 1, false, 90))
    }

    @Test fun tvDigitSeekReplacesPreviewAndDoesNotOverflowOrSeekUnknownDuration() {
        preview.step(3_000, -1, 1, false, 10)
        assertEquals(6_172L, preview.tenth(5, 12_345))
        assertNull(preview.tenth(9, -1))
        assertEquals(6_172L, preview.take())
        assertEquals(8_301_034_833_169_298_226L, preview.tenth(9, Long.MAX_VALUE))
        assertEquals("00:09", previewClock(9_999))
        assertEquals("59:59", previewClock(3_599_999))
        assertEquals("1:00:00", previewClock(3_600_000))
    }

    @Test fun heldBackSystemEchoAndDeliberateDoubleBackAreDifferent() {
        val back = TvBack()
        assertTrue(back.key(0, true))
        assertFalse(back.confirmExit(0))
        repeat(10) { assertFalse(back.key(50L * it, false)) }
        assertFalse(back.system(799))
        assertTrue(back.key(799, true))
        assertTrue(back.confirmExit(799))
        back.reset()
        assertTrue(back.system(810))
        assertFalse(back.confirmExit(810))
        assertFalse(back.confirmExit(2_810))
        assertTrue(back.confirmExit(4_809))
        assertTrue(back.key(5_000, true))
        assertTrue(back.system(5_350))
    }

    @Test fun stableStepsAreValidatedAndChangeTheFirstRemotePress() {
        for (seconds in listOf(5, 10, 15, 30)) {
            val step = RustCore.preferredSeekMs(seconds)
            assertEquals(seconds * 1000L, step)
            val configured = TvSeekPreview(step, RustCore::seekMs)
            assertEquals(40_000L + step, configured.step(40_000, 200_000, 1, false, 100L))
        }
        assertEquals(-1L, RustCore.preferredSeekMs(60))
        assertEquals(-1L, RustCore.preferredSeekMs(Int.MIN_VALUE))
    }
}
