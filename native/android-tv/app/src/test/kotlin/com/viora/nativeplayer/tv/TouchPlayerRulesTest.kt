package com.viora.nativeplayer.tv

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class TouchPlayerRulesTest {
    private val seek = TouchPlayerSeek()

    @Test fun rotationOrSecondFingerCancelsEvenIfTheOldReleaseIsDelivered() {
        seek.begin(33_000, 120_000)
        assertEquals(78_000L, seek.slide(0.5f))
        assertNull(seek.finish(false))
        assertNull(seek.target)
        assertNull(seek.slide(1f))
        assertNull(seek.finish(true))
    }

    @Test fun horizontalDragUsesOneAnchorAndCommitsOnlyTheFinalTargetOnce() {
        seek.begin(300_000, 800_000)
        assertEquals(400_000L, seek.slide(0.5f))
        assertEquals(250_000L, seek.slide(-0.25f))
        assertEquals(250_000L, seek.finish(true))
        assertNull(seek.finish(true))
        seek.begin(900_000L, 7_200_000L)
        assertEquals(1_500_000L, seek.slide(1f))
    }

    @Test fun timelineSeekIsAbsoluteAndNeverCarriesIntoAnUnseekableStream() {
        seek.begin(132_000, 800_000)
        assertEquals(600_000L, seek.scrub(0.75f))
        seek.begin(0, -1)
        assertNull(seek.scrub(0.5f))
        assertNull(seek.finish(true))
        seek.begin(0, 800_000)
        seek.scrub(0.5f)
        assertNull(seek.scrub(Float.NaN))
        assertNull(seek.finish(true))
    }

    @Test fun overshootCannotOverflowOrProduceNegativePositions() {
        seek.begin(Long.MAX_VALUE - 1, Long.MAX_VALUE)
        assertEquals(Long.MAX_VALUE - 1_000L, seek.slide(1f))
        seek.begin(501, 502)
        assertEquals(0L, seek.slide(1f))
        assertEquals(0L, seek.slide(-1f))
        assertEquals(502L, seek.scrub(1.25f))
    }
}
