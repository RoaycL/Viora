package com.viora.nativeplayer.tv

import android.net.Uri
import androidx.media3.exoplayer.source.MediaSource
import java.util.concurrent.atomic.AtomicBoolean

/** A private in-process source; the URI identifies the item but is not a transport. */
internal class OfflinePlayback(val uri: Uri, val source: MediaSource, private val completion: (() -> Unit)? = null) {
    val scoped: Boolean get() = completion != null
    private val disposed = if (completion == null) null else AtomicBoolean()
    fun closeScoped() {
        if (disposed?.compareAndSet(false, true) == true) completion?.invoke()
    }
}
