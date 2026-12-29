package com.viora.nativeplayer.tv

import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import kotlinx.coroutines.yield
import org.junit.Assert.assertEquals
import org.junit.Test

class DownloadHoldsTest {
    @Test
    fun closingBeforePauseCompletesStillResumesDownloads() = runBlocking {
        val calls = mutableListOf<Boolean>()
        withTimeout(5_000) {
            val owner = Any()
            val holds = DownloadHolds(this)
            val started = CompletableDeferred<Unit>()
            val finish = CompletableDeferred<Unit>()
            holds.set(owner, true) {
                started.complete(Unit)
                finish.await()
                calls += it
            }
            started.await()
            holds.set(owner, false) { calls += it }
            yield() // An unordered resume would finish before the blocked pause.
            finish.complete(Unit)
        }
        assertEquals(listOf(true, false), calls)
    }

    @Test
    fun decoderRestartAndOldActivityExitCannotResumeANewerPlayer() = runBlocking {
        val calls = mutableListOf<Boolean>()
        val old = Any()
        val next = Any()
        coroutineScope {
            val holds = DownloadHolds(this)
            fun set(owner: Any, active: Boolean) = holds.set(owner, active) { calls += it }
            set(old, true)
            set(old, true)
            set(next, true)
            set(old, false)
            set(old, false)
            yield()
            assertEquals(listOf(true), calls)
            set(next, false)
        }
        assertEquals(listOf(true, false), calls)
    }
}
