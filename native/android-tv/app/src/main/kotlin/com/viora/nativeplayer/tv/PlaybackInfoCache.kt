package com.viora.nativeplayer.tv

import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.Deferred
import kotlinx.coroutines.async
import kotlinx.coroutines.job

/** Source lookups share a browser-owned request. Only one play may claim its session. */
internal class PlaybackInfoCache<T>(
    private val work: CoroutineScope,
    private val nowMs: () -> Long,
    private val hasSources: (T) -> Boolean,
) {
    private data class Key(val server: String, val scope: String, val item: String)
    private class Entry<T>(val account: Any, val askedAt: Long, val request: Deferred<T>)
    private val entries = LinkedHashMap<Key, Entry<T>>()

    private fun fresh(key: Key, account: Any, now: Long): Deferred<T>? {
        val entry = entries[key] ?: return null
        if (entry.account !== account || now - entry.askedAt >= 180_000L || entry.request.isCancelled) {
            entries.remove(key)
            return null
        }
        return entry.request
    }

    suspend fun sources(server: String, scope: String, item: String, account: Any, load: suspend () -> T): T {
        val key = Key(server, scope, item)
        val request = synchronized(entries) {
            val now = nowMs()
            fresh(key, account, now) ?: work.async(start = CoroutineStart.LAZY) {
                var keep = false
                try {
                    load().also { keep = hasSources(it) }
                } finally {
                    // A play may already have taken this request and a new lookup replaced it.
                    if (!keep) synchronized(entries) {
                        if (entries[key]?.request === coroutineContext.job) entries.remove(key)
                    }
                }
            }.also {
                entries[key] = Entry(account, now, it)
                if (entries.size > 64) entries.remove(entries.keys.first())
            }
        }
        return request.await()
    }

    /** Remove before awaiting so concurrent starts cannot both use the same PlaySessionId. */
    fun take(server: String, scope: String, item: String, account: Any): Deferred<T>? = synchronized(entries) {
        val key = Key(server, scope, item)
        fresh(key, account, nowMs())?.also { entries.remove(key) }
    }

    fun clear(server: String? = null): Unit = synchronized(entries) {
        if (server == null) entries.clear() else entries.keys.removeAll { it.server == server }
    }
}
