package com.viora.nativeplayer.tv

import android.app.Instrumentation
import android.content.Intent
import android.os.Bundle
import android.os.SystemClock
import android.view.KeyEvent

/**
 * Holds DPAD keys over the engine poster wall (like a remote's key repeat, 20
 * presses a second: down through the list, then right and back up) and reports
 * frame times. Run with `-e posterScroll run`. Report only: an emulator's numbers
 * compare builds, they are not a real TV box's.
 */
object PosterScroll {
    /** Two passes: posters off (the device's own cost for the grid and focus moves), then on. */
    fun run(instrumentation: Instrumentation): Bundle {
        val plain = pass(instrumentation, images = false)
        val posters = pass(instrumentation, images = true)
        return Bundle().apply {
            putString(Instrumentation.REPORT_KEY_STREAMRESULT,
                "${plain.getString(Instrumentation.REPORT_KEY_STREAMRESULT)}${posters.getString(Instrumentation.REPORT_KEY_STREAMRESULT)}")
            putBoolean("ok", plain.getBoolean("ok") && posters.getBoolean("ok"))
        }
    }

    private fun pass(instrumentation: Instrumentation, images: Boolean): Bundle {
        val result = Bundle()
        val label = if (images) "posters" else "no-images"
        try {
            val intent = Intent(Intent.ACTION_MAIN)
                .setClassName(instrumentation.targetContext, PosterProbeActivity::class.java.name)
                .putExtra(PosterProbeActivity.EXTRA_IMAGES, images)
                .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_CLEAR_TASK)
            val activity = instrumentation.startActivitySync(intent) as PosterProbeActivity
            instrumentation.waitForIdleSync()
            SystemClock.sleep(2_000) // first screen of posters decoded
            activity.recording = true
            fun press(code: Int, times: Int) = repeat(times) {
                instrumentation.sendKeyDownUpSync(code)
                SystemClock.sleep(50)
            }
            press(KeyEvent.KEYCODE_DPAD_DOWN, 100)
            press(KeyEvent.KEYCODE_DPAD_RIGHT, 2)
            press(KeyEvent.KEYCODE_DPAD_UP, 60)
            SystemClock.sleep(500)
            activity.recording = false
            val ms = activity.frames().map { it / 1_000_000.0 }.sorted()
            fun pct(p: Double) = if (ms.isEmpty()) 0.0 else ms[((ms.size - 1) * p).toInt()]
            val slow = ms.count { it > 16.7 }
            val frozen = ms.count { it > 100 }
            val line = "VIORA_POSTER_SCROLL $label frames=${ms.size} slow(>16.7ms)=$slow (${if (ms.isEmpty()) 0 else slow * 100 / ms.size}%) " +
                "frozen(>100ms)=$frozen p50=%.1fms p90=%.1fms p99=%.1fms".format(pct(0.5), pct(0.9), pct(0.99))
            result.putString(Instrumentation.REPORT_KEY_STREAMRESULT, line + "\n")
            result.putBoolean("ok", ms.isNotEmpty())
            activity.finish()
            instrumentation.waitForIdleSync()
            SystemClock.sleep(1_000)
        } catch (t: Throwable) {
            result.putString(Instrumentation.REPORT_KEY_STREAMRESULT, "VIORA_POSTER_SCROLL $label failed: ${t.javaClass.simpleName}: ${t.message}\n")
            result.putBoolean("ok", false)
        }
        return result
    }
}
