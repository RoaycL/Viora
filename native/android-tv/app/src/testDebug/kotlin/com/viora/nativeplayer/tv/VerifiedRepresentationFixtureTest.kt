package com.viora.nativeplayer.tv

import com.sun.net.httpserver.HttpExchange
import com.sun.net.httpserver.HttpsConfigurator
import com.sun.net.httpserver.HttpsServer
import java.io.IOException
import java.net.InetSocketAddress
import java.security.cert.X509Certificate
import java.util.concurrent.CompletableFuture
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit.SECONDS
import javax.net.ssl.KeyManagerFactory
import javax.net.ssl.SSLContext
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.BeforeClass
import org.junit.Test

class VerifiedRepresentationFixtureTest {
    companion object {
        @BeforeClass @JvmStatic fun loadHostPaths() = HttpsProviderTest.loadHostPaths()
        private const val LENGTH = 3_500_000_011L
        private const val SAME_SECOND = "Tue, 01 Dec 2026 03:04:05 GMT"
        private const val FIRST_TAG = "\"r1,Opaque\""

        private fun bytes(first: Long, count: Int, seed: Int): ByteArray = ByteArray(count) { index ->
            val position = first + index
            (position xor (position ushr 23) xor seed.toLong()).toByte()
        }
    }

    private data class ResponsePlan(
        val first: Long, val last: Long, val total: Long, val tag: String?, val seed: Int,
        val code: Int = 206, val dualTag: Boolean = false, val dualRange: Boolean = false,
        val chunked: Boolean = false, val gzip: Boolean = false, val short: Boolean = false,
    )

    private data class RequestLine(val range: String?, val ifRange: String?, val authenticated: Boolean)

    private class SparseHost : AutoCloseable {
        private val keys = HttpsProviderTest.loopbackTlsFixtureKeys()
        private val ca = keys.getCertificate("host") as X509Certificate
        private val host = HttpsServer.create(InetSocketAddress("127.0.0.1", 0), 0)
        val seen = CopyOnWriteArrayList<RequestLine>()
        val returned = CopyOnWriteArrayList<ResponsePlan>()
        val redirects = CopyOnWriteArrayList<String>()
        @Volatile var response: (Long, Long) -> ResponsePlan = { first, last ->
            ResponsePlan(first, last, LENGTH, FIRST_TAG, seed = 5)
        }

        init {
            val factory = KeyManagerFactory.getInstance(KeyManagerFactory.getDefaultAlgorithm())
            factory.init(keys, "scratch".toCharArray())
            val tls = SSLContext.getInstance("TLS")
            tls.init(factory.keyManagers, null, null)
            host.httpsConfigurator = HttpsConfigurator(tls)
            host.createContext("/") { request ->
                request.use { handle(it) }
            }
            host.start()
        }

        private fun handle(request: HttpExchange) {
            val inputs = request.requestHeaders
            if (request.requestURI.rawPath != VerifiedRepresentationFixture.PATH) {
                redirects.add(request.requestURI.rawPath)
                request.sendResponseHeaders(404, -1)
                return
            }
            val authenticated = inputs["X-Emby-Token"]?.singleOrNull() == VerifiedRepresentationFixture.FIXTURE_TOKEN
            val span = inputs["Range"]?.singleOrNull()
            seen.add(RequestLine(span, inputs["If-Range"]?.singleOrNull(), authenticated))
            if (!authenticated || request.requestMethod != "GET" || request.requestURI.rawQuery != null ||
                inputs["Accept-Encoding"]?.singleOrNull() != "identity" ||
                inputs["Connection"]?.singleOrNull()?.equals("close", true) != true ||
                request.requestBody.read() != -1 || span == null) {
                request.sendResponseHeaders(401, -1)
                return
            }
            val (first, last) = span.removePrefix("bytes=").split("-", limit = 2).map(String::toLong)
            val plan = response(first, last)
            val count = (last - first + 1).toInt()
            check(count in 1..65_536)
            returned.add(plan)
            val headers = request.responseHeaders
            headers.set("Connection", "close")
            headers.set("Content-Type", "video/mp4")
            headers.set("Last-Modified", SAME_SECOND)
            val contentRange = "bytes ${plan.first}-${plan.last}/${plan.total}"
            headers.set("Content-Range", contentRange)
            if (plan.dualRange) headers.add("Content-Range", contentRange)
            plan.tag?.let { headers.set("ETag", it) }
            if (plan.dualTag && plan.tag != null) headers.add("ETag", plan.tag)
            if (plan.gzip) headers.set("Content-Encoding", "gzip")
            if (plan.code == 307) headers.set("Location", "/trap")
            if (plan.code == 503) headers.set("Retry-After", "0")
            try {
                request.sendResponseHeaders(plan.code, if (plan.chunked) 0L else count.toLong())
                request.responseBody.write(bytes(first, if (plan.short) count - 1 else count, plan.seed))
            } catch (_: IOException) {
                // The synthetic reader may already have rejected and closed.
            }
        }

        fun reader() = VerifiedRepresentationFixture(host.address.port, ca)
        override fun close() = host.stop(0)
    }

    private fun rejects(status: Int, operation: () -> Unit) {
        val failure = assertThrows(VerifiedRepresentationFixture.Denied::class.java) { operation() }
        assertEquals(status, failure.status)
        assertNull(failure.cause)
    }

    @Test fun realTlsCapturesOpaqueStrongTagAndReadsSparseBytesPastTwoGiBAndAtTail() = SparseHost().use { host ->
        host.reader().use { reader ->
            val key = reader.capture()
            assertEquals(LENGTH, key.length)
            val received = ArrayList<ByteArray>()
            val distant = 2_147_483_650L
            val tail = key.length - 1
            reader.read(key, distant, distant + 65_535) { received.add(it.copyOf()) }
            reader.read(key, tail, tail) { received.add(it.copyOf()) }
            assertEquals(2, received.size)
            assertArrayEquals(bytes(distant, 65_536, 5), received[0])
            assertArrayEquals(bytes(tail, 1, 5), received[1])
            assertEquals(listOf(
                RequestLine("bytes=0-0", null, true),
                RequestLine("bytes=$distant-${distant + 65_535}", FIRST_TAG, true),
                RequestLine("bytes=$tail-$tail", FIRST_TAG, true),
            ), host.seen)
            rejects(-9) { reader.capture() }
            rejects(-9) { reader.read(key, distant, distant + 65_536) { error("overlong delivery") } }
            rejects(-9) { reader.read(key, key.length, key.length) { error("past-EOF delivery") } }
            assertEquals(3, host.seen.size)
        }
    }

    @Test fun bootstrapRejectsWeakAbsentAmbiguousMalformedAndWrongFramingBeforeCapture() = SparseHost().use { host ->
        // The absent probe validator is not interchangeable with a Java
        // caller accidentally supplying an explicitly empty byte array.
        assertEquals(-12, VerifiedRepresentationNative.classify(
            206, 0, 0, 0, 0, 0, LENGTH, 1, byteArrayOf(), FIRST_TAG.toByteArray(), -1, 0,
        ))
        for ((status, change) in listOf<Pair<Int, (ResponsePlan) -> ResponsePlan>>(
            -12 to { it.copy(tag = "W/" + FIRST_TAG) },
            -12 to { it.copy(tag = null) },
            -12 to { it.copy(dualTag = true) },
            -12 to { it.copy(tag = "\"first\",\"second\"") },
            -12 to { it.copy(tag = "\"sp ace\"") },
            -12 to { it.copy(tag = "\"${"x".repeat(255)}\"") },
            -9 to { it.copy(last = 1) },
            -9 to { it.copy(dualRange = true) },
            -9 to { it.copy(total = 0) },
            -9 to { it.copy(gzip = true) },
            -9 to { it.copy(chunked = true) },
            -13 to { it.copy(short = true) },
        )) {
            val before = host.seen.size
            host.response = { _, _ -> change(ResponsePlan(0, 0, LENGTH, FIRST_TAG, 5)) }
            host.reader().use { reader ->
                rejects(status) { reader.capture() }
                rejects(-9) { reader.capture() }
            }
            assertEquals(before + 1, host.seen.size)
            assertEquals(RequestLine("bytes=0-0", null, true), host.seen.last())
        }
    }

    @Test fun reportsNoBytesForSameSecondSameLengthReplacementOrUnstableEnd() = SparseHost().use { host ->
        host.reader().use { reader ->
            val key = reader.capture()
            val piece = ArrayList<ByteArray>()
            reader.read(key, 2_147_500_000L, 2_147_500_007L) { piece.add(it.copyOf()) }
            host.response = { first, last -> ResponsePlan(first, last, LENGTH, "\"r2,Opaque\"", seed = 66) }
            // Same synthetic Last-Modified second and total; only bytes and the
            // strong opaque validator changed. Even a 206 cannot stitch.
            rejects(-12) { reader.read(key, 2_147_500_008L, 2_147_500_015L) { piece.add(it.copyOf()) } }
            assertEquals(1, piece.size)
            assertArrayEquals(bytes(2_147_500_000L, 8, 5), piece.single())
            assertEquals(FIRST_TAG, host.seen.last().ifRange)
            assertEquals(LENGTH, host.returned.last().total)
            rejects(-9) { reader.read(key, 0, 0) { error("retired representation was usable") } }
            assertEquals(3, host.seen.size)
        }
        for (change in listOf<(ResponsePlan) -> ResponsePlan>({ it.copy(total = LENGTH + 1) }, { it.copy(last = it.last + 1) })) {
            host.response = { first, last -> ResponsePlan(first, last, LENGTH, FIRST_TAG, 5) }
            host.reader().use { reader ->
                val key = reader.capture()
                host.response = { first, last -> change(ResponsePlan(first, last, LENGTH, FIRST_TAG, 5)) }
                rejects(-9) { reader.read(key, 2_147_500_008L, 2_147_500_015L) { error("drifting interval was delivered") } }
            }
        }
    }

    @Test fun noWholeBodyRedirectOrRetryFallbackAndNoForeignCapture() = SparseHost().use { host ->
        for ((http, verdict) in listOf(200 to -9, 307 to -9, 416 to -14, 401 to -5)) {
            host.response = { first, last -> ResponsePlan(first, last, LENGTH, FIRST_TAG, 5) }
            host.reader().use { reader ->
                val key = reader.capture()
                val before = host.seen.size
                rejects(-9) {
                    reader.read(VerifiedRepresentationFixture.Key(key.length), 1, 2) { error("foreign key delivered") }
                }
                assertEquals(before, host.seen.size)
                host.response = { first, last -> ResponsePlan(first, last, LENGTH, FIRST_TAG, 5, code = http) }
                rejects(verdict) { reader.read(key, 5, 9) { error("fallback delivered a body") } }
                assertEquals(before + 1, host.seen.size)
                assertTrue(host.redirects.isEmpty())
            }
        }
        // The Rust HTTP classifier retains the normal error category; the
        // client must still suppress Retry-After:0 on 503.
        host.response = { first, last -> ResponsePlan(first, last, LENGTH, FIRST_TAG, 5, code = 503) }
        val before = host.seen.size
        host.reader().use { reader ->
            assertThrows(VerifiedRepresentationFixture.Denied::class.java) { reader.capture() }
        }
        assertEquals(before + 1, host.seen.size)
    }

    @Test fun closeRetiresInFlightGenerationBeforeAnyLateDecoderDelivery() = SparseHost().use { host ->
        val reader = host.reader()
        val key = reader.capture()
        val entered = CountDownLatch(1)
        val release = CountDownLatch(1)
        host.response = { first, last ->
            entered.countDown()
            release.await(4, SECONDS)
            ResponsePlan(first, last, LENGTH, FIRST_TAG, 5)
        }
        val result = CompletableFuture.runAsync {
            assertThrows(IOException::class.java) { reader.read(key, 11, 12) { error("late bytes were delivered") } }
        }
        try {
            assertTrue(entered.await(4, SECONDS))
            reader.close()
        } finally {
            release.countDown()
        }
        result.get(5, SECONDS)
        rejects(-9) { reader.read(key, 11, 12) { error("retired key delivered") } }
        assertEquals(2, host.seen.size)
    }
}
