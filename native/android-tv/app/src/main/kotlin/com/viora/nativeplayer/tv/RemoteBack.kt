package com.viora.nativeplayer.tv

import android.os.SystemClock
import android.view.KeyEvent

/** Consume down, repeat and up together so a held Back cannot pop two screens. */
internal fun TvBack.dispatch(event: KeyEvent, onBack: () -> Unit): Boolean {
    when (event.keyCode) {
        KeyEvent.KEYCODE_BACK, KeyEvent.KEYCODE_ESCAPE, KeyEvent.KEYCODE_BUTTON_B -> Unit
        else -> return false
    }
    if (key(SystemClock.uptimeMillis(), event.action == KeyEvent.ACTION_DOWN && event.repeatCount == 0)) {
        onBack()
    }
    return true
}
