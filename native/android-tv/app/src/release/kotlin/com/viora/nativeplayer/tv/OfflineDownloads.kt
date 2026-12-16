package com.viora.nativeplayer.tv

import android.widget.Button
import android.widget.TextView

/** No fixture binding, file access or playback handoff is compiled into Release. */
@Suppress("UNUSED_PARAMETER")
internal class OfflineDownloads(activity: MainActivity) {
    val available: Boolean get() = false
    fun show(tab: Button, status: TextView): Boolean = false
    fun focus() = Unit
    fun hide() = Unit
    fun pause() = Unit
    fun resume() = Unit
    fun destroy() = Unit

    companion object {
        fun take(action: String?): OfflinePlayback? = null
    }
}
