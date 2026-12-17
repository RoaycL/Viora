package com.viora.nativeplayer.tv

import java.io.File

/** A serialized writer's exact native record; absent and materialized defaults are distinct. */
internal data class NativeSeekState(val raw: String?, val seconds: Int, val generation: Any, val modifiedMillis: Long, val directory: File)
internal enum class SeekImportResult { SAVED, UNCHANGED, STALE, UNREADABLE, CANCELLED, FAILED }

/** A preview is one use. Cancelling and the atomic rename compete for the same permit. */
internal class SeekImportAttempt(val before: NativeSeekState, val after: Int) {
    private enum class Phase { PREVIEW, CONFIRMED, CANCELLED, CONSUMED }
    private var phase = Phase.PREVIEW

    init { require(after in listOf(5, 10, 15, 30)) }

    @Synchronized fun confirm(): Boolean {
        if (phase != Phase.PREVIEW) return false
        phase = Phase.CONFIRMED
        return true
    }

    @Synchronized fun cancel() {
        if (phase != Phase.CONSUMED) phase = Phase.CANCELLED
    }

    @Synchronized fun preflight(current: NativeSeekState?): SeekImportResult? {
        if (phase != Phase.CONFIRMED) return SeekImportResult.CANCELLED
        val reason = when {
            current == null -> SeekImportResult.UNREADABLE
            current != before -> SeekImportResult.STALE
            after == current.seconds -> SeekImportResult.UNCHANGED
            else -> null
        }
        if (reason != null) phase = Phase.CONSUMED
        return reason
    }

    @Synchronized fun publish(rename: () -> Unit): Boolean {
        if (phase != Phase.CONFIRMED) return false
        phase = Phase.CONSUMED
        // Only the same-directory rename, not the read or fsync, holds this lock.
        rename()
        return true
    }

    @Synchronized fun cancelled(): Boolean = phase == Phase.CANCELLED
}
