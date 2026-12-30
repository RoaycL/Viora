package com.viora.nativeplayer.tv

/** Owned by one playback page. Only a minute deadline follows an episode switch. */
internal class SleepTimer(private val now: () -> Long) {
    companion object { val PRESETS = listOf(15, 30, 45, 60, 90, 120) }

    private var deadline: Long? = null
    var afterItem = false
        private set
    var stopped = false
        private set
    val active get() = timed || afterItem
    val timed get() = deadline != null
    val label get() = if (afterItem) "本集播完" else deadline?.let { "剩 ${((it - now()).coerceAtLeast(0) + 59_999) / 60_000} 分钟" } ?: "关"

    fun clear() { deadline = null; afterItem = false; stopped = false }
    fun after(minutes: Int) { clear(); deadline = now() + minutes * 60_000L }
    fun afterThis() { clear(); afterItem = true }
    fun handoff() { afterItem = false }

    /** Return true exactly once when a plan fires. Manual play does not re-enable autoplay. */
    fun expire(ended: Boolean = false): Boolean {
        if (!(ended && afterItem) && deadline?.let { now() >= it } != true) return false
        clear()
        stopped = true
        return true
    }
}
