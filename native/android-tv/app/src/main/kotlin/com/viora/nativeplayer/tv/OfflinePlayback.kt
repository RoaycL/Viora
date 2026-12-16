package com.viora.nativeplayer.tv

import android.net.Uri
import androidx.media3.exoplayer.source.MediaSource

/** A private in-process source; the URI identifies the item but is not a transport. */
internal class OfflinePlayback(val uri: Uri, val source: MediaSource)
