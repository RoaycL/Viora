package com.viora.nativeplayer.tv

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class TouchPlayerRulesTest {
    private val seek = TouchPlayerSeek()

    @Test fun phonesAndTabletsKeepFingerSizedControlsAndSubtitleSpaceWithEpisodesOpen() {
        for ((width, height, density) in listOf(
            Triple(640, 1280, 2f), Triple(1280, 640, 2f), Triple(2340, 1080, 3f),
            Triple(2560, 1600, 2f), Triple(1600, 2560, 2f),
        )) {
            val scale = TouchPlayerLayout.scale(width, height, density)
            val button = TouchPlayerLayout.BUTTON
            assertEquals(48f, button * scale / density, 0.01f)
            val controls = 2 * button + 3 * (120 + 8) + 2 * TouchPlayerLayout.EDGE
            assertTrue(controls * scale <= width)
            val header = 12 + button
            val normal = header + TouchPlayerLayout.captionInset(null)
            val episodes = header + TouchPlayerLayout.captionInset(350)
            assertTrue((height - normal * scale) / density >= 170f)
            assertTrue((height - episodes * scale) / density >= 75f)
        }
    }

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
