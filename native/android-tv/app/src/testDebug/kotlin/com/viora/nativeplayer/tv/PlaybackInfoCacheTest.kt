package com.viora.nativeplayer.tv

import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.async
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.supervisorScope
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertSame
import org.junit.Assert.assertTrue
import org.junit.Test

class PlaybackInfoCacheTest {
    private var now = 0L
    private val account = Any()
    private fun CoroutineScope.cache() = PlaybackInfoCache<String>(this, { now }) { it.isNotEmpty() }

    @Test
    fun lifetimeStartsWhenAskedAndReadsDoNotExtendIt() = runBlocking {
        val cache = cache()
        cache.sources("s", "a", "1", account) { now = 5_000; "first" }
        now = 179_999
        assertEquals("first", cache.sources("s", "a", "1", account) { error("still fresh") })
        now = 180_000
        assertNull(cache.take("s", "a", "1", account))
        assertEquals("new", cache.sources("s", "a", "1", account) { "new" })
    }

    @Test
    fun concurrentLookupsAndOnePlayShareTheRequestEvenIfFirstWaiterLeaves() = runBlocking {
        val cache = cache()
        val answer = CompletableDeferred<String>()
        val first = async(start = CoroutineStart.UNDISPATCHED) {
            cache.sources("s", "a", "1", account) { answer.await() }
        }
        val second = async(start = CoroutineStart.UNDISPATCHED) {
            cache.sources("s", "a", "1", account) { error("duplicate lookup") }
        }
        first.cancel()
        val play = checkNotNull(cache.take("s", "a", "1", account))
        assertNull(cache.take("s", "a", "1", account))
        answer.complete("session")
        assertEquals("session", second.await())
        assertEquals("session", play.await())
        assertNull(cache.take("s", "a", "1", account))
    }

    @Test
    fun failedAndEmptyAnswersAreDiscarded() = runBlocking {
        supervisorScope {
            val cache = cache()
            // await() may hand back a copy of the exception (coroutine stack-trace recovery), so check its type.
            val thrown = runCatching { cache.sources("s", "a", "1", account) { throw IllegalStateException("down") } }.exceptionOrNull()
            assertTrue(thrown is IllegalStateException)
            assertNull(cache.take("s", "a", "1", account))
            assertEquals("", cache.sources("s", "a", "1", account) { "" })
            assertNull(cache.take("s", "a", "1", account))
            assertEquals("ok", cache.sources("s", "a", "1", account) { "ok" })
        }
    }

    @Test
    fun onlySameServerScopeItemAndAccountInstanceMayClaimAnAnswer() = runBlocking {
        data class Account(val name: String)
        val owner = Account("same")
        val cache = cache()
        cache.sources("s", "a", "1", owner) { "first" }
        assertNull(cache.take("other", "a", "1", owner))
        assertNull(cache.take("s", "other", "1", owner))
        assertNull(cache.take("s", "a", "2", owner))
        assertEquals("first", cache.take("s", "a", "1", owner)?.await())
        assertNull(cache.take("s", "a", "1", owner))
        cache.sources("s", "a", "1", owner) { "second" }
        assertNull(cache.take("s", "a", "1", owner.copy()))
    }

    @Test
    fun lateEmptyAnswerCannotRemoveANewerRequest() = runBlocking {
        val cache = cache()
        val answer = CompletableDeferred<String>()
        val old = async(start = CoroutineStart.UNDISPATCHED) {
            cache.sources("s", "a", "1", account) { answer.await() }
        }
        cache.clear("s")
        cache.sources("s", "a", "1", account) { "new" }
        answer.complete("")
        old.await()
        assertEquals("new", cache.take("s", "a", "1", account)?.await())
    }

    @Test
    fun evictsOldestAndClearsOneServerOrAll() = runBlocking {
        val cache = cache()
        repeat(65) { cache.sources("s", "a", "$it", account) { "ok" } }
        assertNull(cache.take("s", "a", "0", account))
        assertEquals("ok", cache.take("s", "a", "1", account)?.await())
        cache.sources("other", "a", "1", account) { "other" }
        cache.clear("s")
        assertNull(cache.take("s", "a", "64", account))
        assertEquals("other", cache.sources("other", "a", "1", account) { error("unaffected server") })
        cache.clear()
        assertNull(cache.take("other", "a", "1", account))
    }
}
