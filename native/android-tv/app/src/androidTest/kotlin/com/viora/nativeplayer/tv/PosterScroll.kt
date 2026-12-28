package com.viora.nativeplayer.tv

import android.app.Instrumentation
import android.content.Intent
import android.os.Build
import android.os.Bundle
import android.os.SystemClock
import android.view.FrameMetrics
import android.view.KeyEvent
import java.util.Locale

/** -e posterScroll run. Validate that the keys actually move the wall. Timing is diagnostic only. */
object PosterScroll {
    fun run(instrumentation: Instrumentation): Bundle {
        val lines = StringBuilder()
        var ok = true
        for (mode in listOf("no-images", "disk", "posters")) {
            try {
                lines.appendLine("VIORA_POSTER_SCROLL $mode " + pass(instrumentation, mode))
            } catch (t: Throwable) {
                lines.appendLine("VIORA_POSTER_SCROLL $mode failed: ${t.javaClass.simpleName}: ${t.message}")
                ok = false
            }
        }
        return Bundle().apply {
            putString(Instrumentation.REPORT_KEY_STREAMRESULT, lines.toString())
            putBoolean("ok", ok)
        }
    }

    private fun pass(instrumentation: Instrumentation, mode: String): String {
        val intent = Intent(Intent.ACTION_MAIN)
            .setClassName(instrumentation.targetContext, PosterProbeActivity::class.java.name)
            .putExtra("mode", mode)
            .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_CLEAR_TASK)
        val activity = instrumentation.startActivitySync(intent) as PosterProbeActivity
        try {
            fun position(): Int {
                var at = -1
                instrumentation.runOnMainSync { at = activity.position }
                return at
            }
            // A non-TV image can still be in touch mode at launch.
            instrumentation.sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_LEFT)
            val timeout = SystemClock.uptimeMillis() + 10_000
            while (position() != 0 && SystemClock.uptimeMillis() < timeout) {
                instrumentation.runOnMainSync { activity.focusFirst() }
                SystemClock.sleep(50)
            }
            check(position() == 0) { "first card not focused" }
            SystemClock.sleep(1_500)
            val start = SystemClock.uptimeMillis()
            instrumentation.runOnMainSync { activity.recording = true }
            fun press(code: Int, times: Int) = repeat(times) {
                val next = SystemClock.uptimeMillis() + 50
                instrumentation.sendKeyDownUpSync(code)
                SystemClock.sleep((next - SystemClock.uptimeMillis()).coerceAtLeast(0))
            }
            press(KeyEvent.KEYCODE_DPAD_DOWN, 60)
            val down = position()
            press(KeyEvent.KEYCODE_DPAD_RIGHT, 2)
            val right = position()
            press(KeyEvent.KEYCODE_DPAD_UP, 40)
            val elapsed = SystemClock.uptimeMillis() - start
            SystemClock.sleep(750)
            instrumentation.runOnMainSync { activity.recording = false }
            var shown = false
            val settled = SystemClock.uptimeMillis() + 5_000
            do {
                instrumentation.runOnMainSync { shown = activity.focusedHasPicture }
                if (shown || mode == "no-images") break
                SystemClock.sleep(50)
            } while (SystemClock.uptimeMillis() < settled)
            val progress = "moves=${activity.moves}/102 path=0/$down/$right/${activity.position} " +
                "scroll=${activity.furthest}/${activity.offset}px keys=${elapsed}ms shown=$shown fetch=${activity.fetched} lostReports=${activity.lostReports}"
            // Seven columns. A wall that swallowed keys or never painted a poster is not a valid sample.
            check(activity.frames.isNotEmpty() && activity.moves == 102 && down == 420 && right == 422 &&
                activity.position == 142 && activity.offset in 1 until activity.furthest &&
                shown == (mode != "no-images") && (activity.fetched.get() > 0) == (mode == "posters")) { progress }
            return report(activity.frames) + " " + progress
        } finally {
            instrumentation.runOnMainSync { activity.finish() }
            instrumentation.waitForIdleSync()
        }
    }

    private fun report(frames: List<FrameMetrics>): String {
        fun times(vararg metrics: Int) = frames.map { frame -> metrics.sumOf { frame.getMetric(it) } }.filter { it >= 0 }.sorted()
        fun List<Long>.pct(p: Int) = if (isEmpty()) "n/a" else
            "%.1fms".format(Locale.ROOT, this[(size - 1) * p / 100] / 1e6)
        val total = times(FrameMetrics.TOTAL_DURATION)
        val ui = times(FrameMetrics.INPUT_HANDLING_DURATION, FrameMetrics.ANIMATION_DURATION,
            FrameMetrics.LAYOUT_MEASURE_DURATION, FrameMetrics.DRAW_DURATION)
        return buildString {
            append("frames=${total.size} p50=${total.pct(50)} p90=${total.pct(90)} p99=${total.pct(99)} >100ms=${total.count { it > 100_000_000 }}")
            append(" ui90=${ui.pct(90)} ui99=${ui.pct(99)} ui>16.7ms=${ui.count { it > 16_700_000 }}")
            append(" delay90=${times(FrameMetrics.UNKNOWN_DELAY_DURATION).pct(90)} swap90=${times(FrameMetrics.SWAP_BUFFERS_DURATION).pct(90)}")
            if (Build.VERSION.SDK_INT >= 31) {
                val valid = frames.filter { it.getMetric(FrameMetrics.DEADLINE) > 0 }
                append(" gpu90=${times(FrameMetrics.GPU_DURATION).pct(90)}")
                append(" late=${valid.count { it.getMetric(FrameMetrics.TOTAL_DURATION) > it.getMetric(FrameMetrics.DEADLINE) }}/${valid.size}")
            }
        }
    }
}
