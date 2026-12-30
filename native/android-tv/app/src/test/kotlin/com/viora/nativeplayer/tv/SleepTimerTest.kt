package com.viora.nativeplayer.tv

import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class SleepTimerTest {
    @Test fun onlyMinutesFollowHandoffAndExpiryBlocksAutoplayUntilReset() {
        var now = 0L
        val timer = SleepTimer { now }
        timer.after(15)
        now = 899_999
        timer.handoff()
        assertTrue(timer.timed)
        assertFalse(timer.expire(ended = true))
        now++
        assertTrue(timer.expire())
        assertFalse(timer.active)
        assertFalse(timer.expire())
        timer.handoff()
        assertTrue(timer.stopped)
        timer.afterThis()
        assertFalse(timer.stopped)
        timer.handoff()
        assertFalse(timer.active)
        assertFalse(timer.expire(ended = true))
    }

    @Test fun endOfItemStopsOnceAndExitClearsAllPlans() {
        val timer = SleepTimer { 0L }
        timer.afterThis()
        assertFalse(timer.expire())
        assertTrue(timer.expire(ended = true))
        assertTrue(timer.stopped)
        assertFalse(timer.expire(ended = true))
        timer.after(30)
        assertFalse(timer.stopped)
        timer.clear()
        assertFalse(timer.active)
        assertFalse(timer.stopped)
    }
}
