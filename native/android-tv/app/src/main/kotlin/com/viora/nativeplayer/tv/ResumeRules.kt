package com.viora.nativeplayer.tv

import java.security.MessageDigest

/** Store only an opaque key, never a file name, document ID or URL. */
internal fun resumeKey(source: String, size: Long?, modifiedMs: Long?): String {
    val identity = "viora-local-v1\u0000$source\u0000$size\u0000$modifiedMs"
    return MessageDigest.getInstance("SHA-256")
        .digest(identity.toByteArray(Charsets.UTF_8))
        .joinToString("") { (it.toInt() and 0xff).toString(16).padStart(2, '0') }
}

/** One instance per open, called only on the player's application thread. */
internal class ResumeSession(initialMs: Long, private val save: (Long) -> Unit) {
    var positionMs = initialMs.coerceAtLeast(0)
        private set
    private var phase = 0

    // A provider may temporarily expose a stream without range support. Falling
    // back to zero in this case is not a user request to discard a good bookmark.
    fun forPlayback(seekable: Boolean): ResumeSession =
        if (seekable) this else ResumeSession(0L) {}

    fun playing() = step(0)
    fun sample(positionMs: Long) = step(1, positionMs)
    fun seek(positionMs: Long) = step(2, positionMs)
    fun ended() = step(3)
    fun stop(positionMs: Long) = step(4, positionMs)

    private fun step(event: Int, ms: Long = 0L) {
        val next = RustCore.bookmarkStep(phase, event, ms)
        check(next >= 0) { "Invalid bookmark transition phase=$phase event=$event" }
        // viora_bookmark_step_v1 packs the next phase and at most one write action.
        phase = next and 7
        val value = when {
            next and 16 != 0 -> 0L
            next and 8 != 0 -> ms
            else -> return
        }
        if (positionMs == value) return
        positionMs = value
        save(value)
    }
}
