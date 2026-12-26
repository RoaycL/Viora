package com.viora.nativeplayer.tv

import android.content.Context
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Paint
import android.view.View
import uniffi.viora_engine.DanmakuComment
import uniffi.viora_engine.DanmakuMode

/**
 * Draws one episode's danmaku over the video, following the player's clock.
 * Scrolling comments take the first free lane in the top [area] of the screen
 * (dropped when every lane is busy, like the stable app); top and bottom
 * comments hold still for [FIXED_MS]. The engine already filtered them.
 */
internal class DanmakuView(context: Context) : View(context) {
    /** Player position in ms; null while nothing plays. */
    var clock: (() -> Long?)? = null

    /** Every other frame is enough: 精简模式, for boxes that can't draw over a 4K film sixty times a second. */
    var half = false

    /** Later by this much (negative = earlier), from the viewer's per-season choice. */
    var shiftMs = 0L

    var area = 0.5f
    var crossingMs = 9_000L
    var showFixed = true

    /** Font size in 1920-wide design pixels (stable app: 34). */
    var fontSize = 34f

    var comments: List<DanmakuComment> = emptyList()
        set(value) {
            field = value
            reset(Long.MIN_VALUE)
            invalidate()
        }

    var running = false
        set(value) {
            field = value
            if (value) postInvalidateOnAnimation()
        }

    private class Live(val comment: DanmakuComment, val width: Float, val lane: Int, val shownAt: Long)

    private val fill = Paint(Paint.ANTI_ALIAS_FLAG).apply { isFakeBoldText = true }
    private val stroke = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        style = Paint.Style.STROKE
        color = Color.BLACK
        isFakeBoldText = true
    }
    private val scrolling = ArrayList<Live>()
    private val top = ArrayList<Live>()
    private val bottom = ArrayList<Live>()
    private var next = 0
    private var last = Long.MIN_VALUE

    init {
        alpha = 0.85f
        isFocusable = false
        importantForAccessibility = IMPORTANT_FOR_ACCESSIBILITY_NO
    }

    /** Forget what is on screen and continue from [at] (after a seek or a new list). */
    private fun reset(at: Long) {
        scrolling.clear()
        top.clear()
        bottom.clear()
        last = at
        next = if (at == Long.MIN_VALUE) 0 else firstAtOrAfter(at - SHOW_LATE_MS)
    }

    private fun firstAtOrAfter(ms: Long): Int {
        var lo = 0
        var hi = comments.size
        while (lo < hi) {
            val mid = (lo + hi) ushr 1
            if (comments[mid].timeMs < ms) lo = mid + 1 else hi = mid
        }
        return lo
    }

    override fun onDraw(canvas: Canvas) {
        super.onDraw(canvas)
        val raw = clock?.invoke()
        if (raw == null || comments.isEmpty() || width == 0) {
            // Nothing to draw: look again now and then.
            if (running) postInvalidateDelayed(250)
            return
        }
        val now = raw - shiftMs
        if (last == Long.MIN_VALUE || now < last - 500 || now > last + 2_000) reset(now)
        last = now

        val size = fontSize * width / 1920f
        fill.textSize = size
        stroke.textSize = size
        stroke.strokeWidth = (size / 12f).coerceAtLeast(2f)
        val lineHeight = size * 1.35f
        val scrollLanes = ((height * area) / lineHeight).toInt().coerceAtLeast(1)
        val fixedLanes = ((height * 0.25f) / lineHeight).toInt().coerceAtLeast(1)

        // Admit what is due; one frame admits at most a screenful.
        var admitted = 0
        while (next < comments.size && comments[next].timeMs <= now && admitted < scrollLanes * 2) {
            val c = comments[next++]
            if (now - c.timeMs > SHOW_LATE_MS) continue
            admitted++
            val w = fill.measureText(c.text)
            when (c.mode) {
                DanmakuMode.SCROLL -> freeScrollLane(scrollLanes, now)?.let { scrolling += Live(c, w, it, now) }
                DanmakuMode.TOP -> if (showFixed) freeFixedLane(top, fixedLanes, now)?.let { top += Live(c, w, it, now) }
                DanmakuMode.BOTTOM -> if (showFixed) freeFixedLane(bottom, fixedLanes, now)?.let { bottom += Live(c, w, it, now) }
            }
        }

        scrolling.removeAll { x(it, now) + it.width < 0 }
        top.removeAll { now - it.shownAt > FIXED_MS }
        bottom.removeAll { now - it.shownAt > FIXED_MS }
        val ascent = -fill.ascent()
        for (live in scrolling) draw(canvas, live, x(live, now), live.lane * lineHeight + ascent)
        for (live in top) draw(canvas, live, (width - live.width) / 2, live.lane * lineHeight + ascent)
        for (live in bottom) draw(canvas, live, (width - live.width) / 2, height - (live.lane + 1) * lineHeight + ascent)
        if (running) again()
    }

    private fun again() {
        if (scrolling.isEmpty() && top.isEmpty() && bottom.isEmpty()) postInvalidateDelayed(100)
        else if (half) postInvalidateDelayed(HALF_MS)
        else postInvalidateOnAnimation()
    }

    /** Right edge at shownAt, fully gone after [crossingMs]. */
    private fun x(live: Live, now: Long): Float =
        width - (now - live.shownAt).toFloat() / crossingMs * (width + live.width)

    /** A lane whose newest comment has fully entered with a gap behind it. */
    private fun freeScrollLane(lanes: Int, now: Long): Int? {
        val gap = width * 0.03f
        for (lane in 0 until lanes) {
            val tail = scrolling.lastOrNull { it.lane == lane }
            if (tail == null || x(tail, now) + tail.width < width - gap) return lane
        }
        return null
    }

    private fun freeFixedLane(list: List<Live>, lanes: Int, now: Long): Int? =
        (0 until lanes).firstOrNull { lane -> list.none { it.lane == lane && now - it.shownAt <= FIXED_MS } }

    private fun draw(canvas: Canvas, live: Live, x: Float, y: Float) {
        fill.color = Color.rgb((live.comment.color shr 16).toInt() and 0xFF, (live.comment.color shr 8).toInt() and 0xFF, live.comment.color.toInt() and 0xFF)
        canvas.drawText(live.comment.text, x, y, stroke)
        canvas.drawText(live.comment.text, x, y, fill)
    }

    private companion object {
        const val FIXED_MS = 4_000L

        /** With the wait for the next frame this gives about thirty a second. */
        const val HALF_MS = 20L

        /** A comment more than this late (after a seek) is skipped, not shown. */
        const val SHOW_LATE_MS = 1_000L
    }
}
