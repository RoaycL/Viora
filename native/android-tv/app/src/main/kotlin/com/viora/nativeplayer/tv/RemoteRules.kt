package com.viora.nativeplayer.tv

/**
 * Flutter PlayerPage._seekBy / _holdDelta. Key times use Android uptime, not wall time.
 * Pending time is a preview, never a bookmark. Only the player can confirm a seek.
 */
internal class TvSeekPreview(
    private val incrementMs: Long = 10_000L,
    private val target: (Long, Long, Long) -> Long = { from, by, duration ->
        // The server player always leaves the last second. A long duration must not wrap to zero.
        val base = from.coerceAtLeast(0L)
        val to = if (by > Long.MAX_VALUE - base) Long.MAX_VALUE else base + by
        to.coerceIn(0L, duration.coerceAtLeast(1_000L) - 1_000L)
    },
) {
    companion object { const val DEBOUNCE_MS = 800L }

    init { require(incrementMs > 0) { "TV seek step must be positive in milliseconds" } }

    var pending: Long? = null
        private set
    private var direction = 0
    private var pressedAt = 0L
    private var lastAt = 0L

    fun step(positionMs: Long, durationMs: Long, sign: Int, repeat: Boolean, nowMs: Long): Long? {
        require(sign == 1 || sign == -1) { "seek direction must be -1 or +1" }
        val increment = if (!repeat) {
            direction = sign
            pressedAt = nowMs
            incrementMs
        } else {
            // Ignore a delayed repeat from the previous button after reversal or release.
            if (direction != sign || nowMs < lastAt) return null
            val speed = when {
                nowMs - pressedAt < 1_500L -> 60L
                nowMs - pressedAt < 4_000L -> 240L
                else -> 960L
            }
            (speed * (nowMs - lastAt).coerceAtMost(250L)).coerceIn(1_000L, 60_000L)
        }
        lastAt = nowMs
        return target(pending ?: positionMs, increment * sign, durationMs).also { pending = it }
    }

    fun release(sign: Int) {
        if (direction == sign) direction = 0
    }

    fun tenth(digit: Int, durationMs: Long): Long? {
        require(digit in 0..9) { "TV seek digit must be 0..9" }
        if (digit == 0 || durationMs <= 0L) return null
        direction = 0
        // Avoid overflowing the multiplication with malformed or very long durations.
        return target(0, durationMs / 10 * digit + durationMs % 10 * digit / 10, durationMs).also { pending = it }
    }

    fun take(): Long? = pending.also {
        pending = null
        direction = 0
    }
}

internal fun previewClock(ms: Long): String {
    val seconds = ms / 1_000
    val hours = seconds / 3_600
    val mm = (seconds / 60 % 60).toString().padStart(2, '0')
    val ss = (seconds % 60).toString().padStart(2, '0')
    return if (hours > 0) "$hours:$mm:$ss" else "$mm:$ss"
}

/** A second physical press is intentional; only the system echo of a key is deduplicated. */
internal class TvBack {
    private var lastKey: Long? = null
    private var armed: Long? = null

    private data class Press(val code: Int, val device: Int, val downAt: Long)
    private var pending: Press? = null

    fun press(nowMs: Long, code: Int, device: Int, downAt: Long, firstDown: Boolean) {
        lastKey = nowMs
        if (firstDown) pending = Press(code, device, downAt)
    }

    fun release(nowMs: Long, code: Int, device: Int, downAt: Long, cancelled: Boolean): Boolean {
        lastKey = nowMs
        if (pending != Press(code, device, downAt)) return false
        pending = null
        return !cancelled
    }

    fun system(nowMs: Long, platformBackCode: Int): Boolean {
        if (pending?.code == platformBackCode) {
            // Android can commit Back through the system callback before delivering
            // a cancelled UP. Let that callback complete the press exactly once.
            pending = null
            lastKey = nowMs
            return true
        }
        return lastKey?.let { nowMs - it >= 350 } ?: true
    }

    fun confirmExit(nowMs: Long): Boolean {
        val exit = armed?.let { nowMs - it in 0L until 2_000L } ?: false
        armed = if (exit) null else nowMs
        return exit
    }

    fun disarmExit() { armed = null }

    fun reset() {
        lastKey = null
        pending = null
        disarmExit()
    }
}
