package com.viora.nativeplayer.tv

import android.app.Activity
import android.app.Instrumentation
import android.content.Intent
import android.os.Bundle
import android.os.SystemClock
import android.view.KeyEvent

/**
 * Holds DPAD keys over the poster wall (like a remote's key repeat, 20 presses a
 * second: down through the list, then right and back up) and reports frame times.
 * Report only: an emulator's numbers are a relative check, not a real TV box's.
 */
class PosterScrollProbe : Instrumentation() {
    override fun onCreate(arguments: Bundle?) {
        super.onCreate(arguments)
        start()
    }

    override fun onStart() {
        super.onStart()
        val result = Bundle()
        try {
            val intent = Intent(Intent.ACTION_MAIN).setClassName(targetContext, PosterProbeActivity::class.java.name)
                .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
            val activity = startActivitySync(intent) as PosterProbeActivity
            waitForIdleSync()
            SystemClock.sleep(2_000) // first screen of posters decoded
            activity.recording = true
            fun press(code: Int, times: Int) = repeat(times) {
                sendKeyDownUpSync(code)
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
            val line = "VIORA_POSTER_SCROLL frames=${ms.size} slow(>16.7ms)=$slow (${if (ms.isEmpty()) 0 else slow * 100 / ms.size}%) " +
                "frozen(>100ms)=$frozen p50=%.1fms p90=%.1fms p99=%.1fms".format(pct(0.5), pct(0.9), pct(0.99))
            result.putString(REPORT_KEY_STREAMRESULT, line + "\n")
            activity.finish()
            finish(if (ms.isNotEmpty()) Activity.RESULT_OK else Activity.RESULT_CANCELED, result)
        } catch (t: Throwable) {
            result.putString(REPORT_KEY_STREAMRESULT, "VIORA_POSTER_SCROLL failed: ${t.javaClass.simpleName}: ${t.message}\n")
            finish(Activity.RESULT_CANCELED, result)
        }
    }
}
