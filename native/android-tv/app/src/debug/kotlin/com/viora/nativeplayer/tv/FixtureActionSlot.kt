package com.viora.nativeplayer.tv

import java.util.UUID

/**
 * One pending process-local handoff. Android Intents carry only the random
 * action; bytes, certificate and typed media capability stay in memory.
 */
internal class FixtureActionSlot<T : Any>(
    private val prefix: String,
    private val onDiscard: (T) -> Unit = {},
) {
    private class Entry<T>(val owner: Any, val key: String, val value: T)

    private var pending: Entry<T>? = null

    fun offer(owner: Any, value: T): String {
        val next = Entry(owner, "$prefix${UUID.randomUUID()}", value)
        val old = synchronized(this) {
            pending.also { pending = next }
        }
        old?.value?.let(onDiscard)
        return next.key
    }

    @Synchronized fun take(action: String?): T? {
        val entry = pending?.takeIf { it.key == action } ?: return null
        pending = null
        return entry.value
    }

    fun cancel(owner: Any) {
        val old = synchronized(this) {
            pending?.takeIf { it.owner === owner }?.also { pending = null }
        }
        old?.value?.let(onDiscard)
    }
}

/** Display labels may repeat. Only an exact, still-listed handle restores focus. */
internal fun <T : Any> fixtureFocusIndex(rows: List<T>, anchor: T?): Int =
    rows.indexOfFirst { it === anchor }.takeIf { it >= 0 } ?: if (rows.isEmpty()) -1 else 0
