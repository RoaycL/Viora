package com.viora.nativeplayer.tv

import android.os.SystemClock
import android.util.Log
import android.view.KeyEvent

/** Consume down, repeat and up together so a held Back cannot pop two screens. */
internal fun TvBack.dispatch(event: KeyEvent, onBack: () -> Unit): Boolean {
    when (event.keyCode) {
        KeyEvent.KEYCODE_BACK, KeyEvent.KEYCODE_ESCAPE, KeyEvent.KEYCODE_BUTTON_B -> Unit
        else -> return false
    }
    traceTvBack { "key=${event.keyCode} action=${event.action} device=${event.deviceId} down=${event.downTime} repeat=${event.repeatCount} cancelled=${event.isCanceled}" }
    val now = SystemClock.uptimeMillis()
    when (event.action) {
        KeyEvent.ACTION_DOWN -> press(now, event.keyCode, event.deviceId, event.downTime, event.repeatCount == 0)
        KeyEvent.ACTION_UP -> if (release(now, event.keyCode, event.deviceId, event.downTime, event.isCanceled)) {
            // Do not finish on DOWN: it can leave the paired UP in the previous window.
            traceTvBack { "paired release accepted" }
            onBack()
        }
    }
    return true
}

internal inline fun traceTvBack(message: () -> String) {
    if (Log.isLoggable("VioraBack", Log.DEBUG)) Log.d("VioraBack", message())
}
