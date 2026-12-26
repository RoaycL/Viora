package com.viora.nativeplayer.tv

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Test

class ResumeRulesTest {
    @Before fun loadCore() = RustCore.checkAbi()

    @Test fun keyDistinguishesProviderAndFileReplacementWithoutRecordingPath() {
        val source = "content://disk-a/video/demo.mp4"
        val key = resumeKey(source, 321, 123)
        assertTrue(key.matches(Regex("[0-9a-f]{64}")))
        assertEquals(key, resumeKey(source, 321, 123))
        assertNotEquals(key, resumeKey(source.replace("disk-a", "disk-b"), 321, 123))
        assertNotEquals(key, resumeKey(source, 999, 123))
        assertNotEquals(key, resumeKey(source, 321, 124))
        assertNotEquals(key, resumeKey(source, null, null))
    }

    @Test fun rejectNonSeekableAndInvalidBookmarksWithoutRoundingMilliseconds() {
        assertEquals(0L, RustCore.localResumeMs(-1, 100, true))
        assertEquals(0L, RustCore.localResumeMs(99, 100, false))
        assertEquals(0L, RustCore.localResumeMs(100, 100, true))
        assertEquals(0L, RustCore.localResumeMs(101, 100, true))
        assertEquals(99L, RustCore.localResumeMs(99, 100, true))
        assertEquals(99L, RustCore.localResumeMs(99, -1, true))
    }

    @Test fun nonSeekableFallbackCannotOverwriteOrClearPriorProgress() {
        val writes = mutableListOf<Long>()
        val stored = ResumeSession(45_000) { writes.add(it) }
        val temporary = stored.forPlayback(seekable = false)
        temporary.playing()
        temporary.sample(3_210)
        temporary.ended()
        temporary.stop(8_000)
        assertTrue(writes.isEmpty())
        assertEquals(45_000L, stored.positionMs)
    }

    @Test fun canceledOrFailedStartOverKeepsOldProgressUntilPlaying() {
        val writes = mutableListOf<Long>()
        val failed = ResumeSession(12_345) { writes.add(it) }
        failed.seek(0)
        failed.stop(1)
        failed.playing()
        assertTrue(writes.isEmpty())

        val restarted = ResumeSession(12_345) { writes.add(it) }
        restarted.seek(0)
        restarted.playing()
        restarted.stop(400)
        assertEquals(listOf(0L, 400L), writes)
    }

    @Test fun zeroNoiseDoesNotEraseProgressButExplicitSeekDoes() {
        val writes = mutableListOf<Long>()
        val session = ResumeSession(0) { writes.add(it) }
        session.sample(99)
        session.playing()
        session.sample(42_001)
        session.sample(0)
        session.sample(-1)
        assertEquals(listOf(42_001L), writes)
        session.seek(0)
        session.stop(0)
        assertEquals(listOf(42_001L, 0L), writes)
    }

    @Test fun lateOldPlayerCannotOverwriteNewerRewindOrStop() {
        val writes = mutableListOf<Long>()
        val old = ResumeSession(0) { writes.add(it) }
        old.playing()
        old.sample(3_000)
        old.stop(12_000)
        val next = ResumeSession(12_000) { writes.add(it) }
        next.playing()
        next.seek(4_000)
        old.playing()
        old.sample(20_000)
        old.seek(0)
        old.ended()
        old.stop(10_000)
        next.stop(4_123)
        assertEquals(listOf(3_000L, 12_000L, 4_000L, 4_123L), writes)
    }

    @Test fun endClearsOnceAndReleaseCannotRecreateTheBookmark() {
        val writes = mutableListOf<Long>()
        val session = ResumeSession(1_000) { writes.add(it) }
        session.playing()
        session.ended()
        session.ended()
        session.sample(10_000)
        session.stop(10_000)
        assertEquals(listOf(0L), writes)
    }

    @Test fun repeatedCheckpointsAndUnknownFinalPositionCannotLoseOrDuplicateWrites() {
        val writes = mutableListOf<Long>()
        val session = ResumeSession(42_000) { writes.add(it) }
        session.playing()
        repeat(5) { session.sample(42_000) }
        session.seek(1_234)
        session.sample(1_234)
        session.stop(Long.MIN_VALUE)
        session.seek(0)
        session.sample(42_500)
        assertEquals(listOf(1_234L), writes)
        assertEquals(1_234L, session.positionMs)
    }

    @Test fun completedVideoOnlyResumesSavingAfterASeekAndPlayback() {
        val writes = mutableListOf<Long>()
        val session = ResumeSession(9_000) { writes.add(it) }
        session.playing()
        session.ended()
        session.playing()
        session.sample(9_999)
        session.seek(0)
        session.sample(9_999)
        session.playing()
        session.stop(2_345)
        assertEquals(listOf(0L, 2_345L), writes)
    }
}
