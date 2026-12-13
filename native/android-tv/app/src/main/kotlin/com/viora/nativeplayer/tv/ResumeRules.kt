package com.viora.nativeplayer.tv

import java.security.MessageDigest

/** Store only an opaque key, never a file name, document ID or URL. */
internal fun resumeKey(source: String, size: Long?, modifiedMs: Long?): String {
    val identity = "viora-local-v1\u0000$source\u0000$size\u0000$modifiedMs"
    return MessageDigest.getInstance("SHA-256")
        .digest(identity.toByteArray(Charsets.UTF_8))
        .joinToString("") { (it.toInt() and 0xff).toString(16).padStart(2, '0') }
}

internal fun resumePosition(storedMs: Long, durationMs: Long, seekable: Boolean): Long =
    if (seekable && storedMs > 0 && (durationMs < 0 || storedMs < durationMs)) storedMs else 0L

/** One instance per open, called only on the player's application thread. */
internal class ResumeSession(initialMs: Long, private val save: (Long) -> Unit) {
    var positionMs = initialMs.coerceAtLeast(0)
        private set
    private var started = false
    private var resetOnPlay = false
    private var completed = false
    private var closed = false

    // A provider may temporarily expose a stream without range support. Falling
    // back to zero in this case is not a user request to discard a good bookmark.
    fun forPlayback(seekable: Boolean): ResumeSession =
        if (seekable) this else ResumeSession(0L) {}

    fun playing() {
        if (closed || completed) return
        started = true
        if (resetOnPlay) {
            resetOnPlay = false
            record(0L)
        }
    }

    fun sample(positionMs: Long) {
        // A player may transiently report zero during buffering or release.
        if (started && !closed && !completed && positionMs > 0) record(positionMs)
    }

    fun seek(positionMs: Long) {
        if (closed || positionMs < 0) return
        if (completed) {
            completed = false // replay after a real seek, never just a late sample
            started = false
        }
        if (started) record(positionMs) else resetOnPlay = positionMs == 0L
    }

    fun ended() {
        if (closed || completed || !started) return
        completed = true
        record(0L)
    }

    fun stop(positionMs: Long) {
        if (closed) return
        sample(positionMs)
        closed = true
    }

    private fun record(value: Long) {
        if (positionMs == value) return
        positionMs = value
        save(value)
    }
}
