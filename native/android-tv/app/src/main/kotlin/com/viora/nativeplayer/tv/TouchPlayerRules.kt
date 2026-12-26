package com.viora.nativeplayer.tv

import kotlin.math.roundToLong

/** Two canvas units per dp. Only very small split-screen windows need a smaller scale. */
internal object TouchPlayerLayout {
    const val BUTTON = 96
    const val BOTTOM = 16
    const val EDGE = 24
    const val GAP = 16

    fun scale(width: Int, height: Int, density: Float) = minOf(density / 2f, width / 640f, height / 560f)

    /** The timeline has a finger-sized target, but only its thumb needs to clear the subtitles. */
    fun captionInset(panelHeight: Int?) =
        BOTTOM + (panelHeight ?: (BUTTON + BUTTON / 2 + 16)) + GAP
}

/** A finger previews a position. Only the matching release may send it to Media3. */
internal class TouchPlayerSeek {
    private var base = 0L
    private var duration = 0L
    var target: Long? = null
        private set

    fun begin(positionMs: Long, durationMs: Long) {
        duration = durationMs.coerceAtLeast(0)
        base = positionMs.coerceIn(0, duration)
        target = null
    }

    fun slide(fraction: Float): Long? {
        if (duration == 0L || !fraction.isFinite()) return finish(false)
        val span = (duration / 4.0).coerceIn(90_000.0, 600_000.0)
        val delta = (fraction.coerceIn(-1f, 1f) * span).roundToLong()
        // Overshooting the end shouldn't immediately start the next episode.
        val at = if (delta > duration - base) (duration - 1_000L).coerceAtLeast(0) else (base + delta).coerceAtLeast(0)
        return at.also { target = it }
    }

    fun scrub(fraction: Float): Long? {
        if (duration == 0L || !fraction.isFinite()) return finish(false)
        return (fraction.toDouble().coerceIn(0.0, 1.0) * duration).roundToLong().coerceAtMost(duration).also { target = it }
    }

    fun finish(commit: Boolean): Long? {
        val at = target
        duration = 0
        target = null
        return if (commit) at else null
    }
}
