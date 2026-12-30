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

    @Test fun serverPlayerPreviewNeverWrapsOrCommitsAfterCancellation() {
        val seek = TvSeekPreview(30_000)
        assertEquals(Long.MAX_VALUE - 1_000, seek.step(Long.MAX_VALUE - 2, Long.MAX_VALUE, 1, false, 0))
        assertEquals(8_301_034_833_169_298_226L, seek.tenth(9, Long.MAX_VALUE))
        assertNull(seek.tenth(0, 120_000))
        assertEquals(8_301_034_833_169_298_226L, seek.pending)
        assertEquals(0L, seek.tenth(9, 600))
        assertEquals(60_000L, seek.tenth(5, 120_000))
        assertEquals(60_000L, seek.pending)
        seek.take() // Home/Stop while the debounce timer is still pending.
        assertNull(seek.pending)
        assertNull(seek.take())
        assertNull(seek.step(500, 120_000, 1, true, 50))
        assertEquals(30_500L, seek.step(500, 120_000, 1, false, 60))
    }

    @Test fun serverPlayerAcceleratesFromTheHeldKeyAndIgnoresLateRepeats() {
        val seek = TvSeekPreview()
        seek.step(0, 1_000_000, 1, false, 0)
        assertEquals(listOf(6_000L, 24_000L, 60_000L), listOf(500L, 2_000L, 5_000L).map { at ->
            val before = seek.step(0, 1_000_000, 1, true, at - 100)!!
            seek.step(0, 1_000_000, 1, true, at)!! - before
        })
        seek.release(1)
        assertNull(seek.step(0, 1_000_000, 1, true, 5_100))
    }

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
        back.press(0, 111, 1, 0, true)
        assertFalse(back.system(0, 4))
        assertFalse(back.confirmExit(0))
        repeat(10) { back.press(50L * it, 111, 1, 0, false) }
        assertFalse(back.system(799, 4))
        assertTrue(back.release(799, 111, 1, 0, false))
        assertFalse(back.release(800, 111, 1, 0, false))
        back.press(810, 4, 1, 810, true)
        assertTrue(back.release(811, 4, 1, 810, false))
        assertTrue(back.confirmExit(811))
        back.reset()
        assertTrue(back.system(820, 4))
        assertFalse(back.confirmExit(820))
        assertFalse(back.confirmExit(2_820))
        assertTrue(back.confirmExit(4_819))
        back.press(5_000, 4, 1, 5_000, true)
        assertTrue(back.release(5_001, 4, 1, 5_000, false))
        assertTrue(back.system(5_351, 4))
    }

    @Test fun systemBackCompletesAnInFlightPlatformPressOnlyOnce() {
        val back = TvBack()
        back.press(100, 4, -1, 100, true)
        assertTrue(back.system(101, 4))
        assertFalse(back.system(102, 4))
        assertFalse(back.release(103, 4, -1, 100, true))
        assertFalse(back.release(104, 4, -1, 100, false))
        back.press(110, 4, -1, 110, true)
        assertTrue(back.system(111, 4))
        assertFalse(back.release(112, 4, -1, 110, true))
    }

    @Test fun aBackReleaseNeverNavigatesAnActivityThatDidNotReceiveItsPress() {
        val player = TvBack()
        val home = TvBack()
        player.press(10, 4, 1, 10, true)
        assertFalse(home.release(11, 4, 1, 10, false))
        assertFalse(home.system(12, 4))
        assertFalse(player.release(13, 4, 2, 10, false))
        assertFalse(player.release(14, 4, 1, 10, true))
        assertFalse(player.release(15, 4, 1, 10, false))
        home.press(20, 4, 1, 20, true)
        assertTrue(home.release(21, 4, 1, 20, false))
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
