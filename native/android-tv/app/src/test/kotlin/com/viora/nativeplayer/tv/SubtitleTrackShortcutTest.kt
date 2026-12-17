package com.viora.nativeplayer.tv

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class SubtitleTrackShortcutTest {
    @Test fun offCyclesThroughEveryAvailableTrackAndWraps() {
        assertEquals(0, nextSubtitleIndex(3, false, emptySet(), emptySet()))
        assertEquals(1, nextSubtitleIndex(3, false, emptySet(), setOf(0)))
        assertEquals(2, nextSubtitleIndex(3, false, emptySet(), setOf(1)))
        assertEquals(SUBTITLE_CYCLE_OFF, nextSubtitleIndex(3, false, emptySet(), setOf(2)))
        assertEquals(0, nextSubtitleIndex(1, true, emptySet(), emptySet()))
        assertEquals(SUBTITLE_CYCLE_OFF, nextSubtitleIndex(1, false, emptySet(), setOf(0)))
    }

    @Test fun exactPendingSelectionAndExplicitOffWinOverRendererLag() {
        assertEquals(2, nextSubtitleIndex(3, false, setOf(1), setOf(0)))
        assertEquals(SUBTITLE_CYCLE_OFF, nextSubtitleIndex(3, false, setOf(2), setOf(0)))
        assertEquals(0, nextSubtitleIndex(3, true, setOf(2), setOf(0)))
        assertEquals(0, nextSubtitleIndex(3, false, setOf(SUBTITLE_CYCLE_OFF), setOf(2)))
    }

    @Test fun boundsAndAmbiguousChoicesDoNotInventAnEffectiveTrack() {
        assertNull(nextSubtitleIndex(0, false, emptySet(), emptySet()))
        assertNull(nextSubtitleIndex(129, true, emptySet(), emptySet()))
        assertNull(nextSubtitleIndex(2, false, setOf(2), emptySet()))
        assertNull(nextSubtitleIndex(2, false, emptySet(), setOf(-1)))
        assertNull(nextSubtitleIndex(2, false, setOf(0, 1), emptySet()))
        assertNull(nextSubtitleIndex(2, false, emptySet(), setOf(0, 1)))
        assertEquals(SUBTITLE_CYCLE_OFF, nextSubtitleIndex(2, false, setOf(0, 1), setOf(1)))
    }
}
