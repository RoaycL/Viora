package com.viora.nativeplayer.tv

import java.io.EOFException
import java.io.IOException
import java.net.ProtocolException
import java.net.Proxy
import java.security.KeyStore
import java.security.cert.X509Certificate
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import javax.net.ssl.SSLContext
import javax.net.ssl.TrustManagerFactory
import javax.net.ssl.X509TrustManager
import okhttp3.Authenticator
import okhttp3.Call
import okhttp3.ConnectionPool
import okhttp3.CookieJar
import okhttp3.HttpUrl
import okhttp3.OkHttpClient
import okhttp3.Protocol
import okhttp3.Request
import okhttp3.Response

internal object VerifiedRepresentationNative {
    external fun classify(
        status: Int, wantFirst: Long, wantLast: Long, expectedTotal: Long,
        gotFirst: Long, gotLast: Long, gotTotal: Long, contentLength: Long,
        expectedTag: ByteArray?, gotTag: ByteArray?, received: Long, cleanEof: Int,
    ): Int
}

/**
 * JVM driver for the synthetic range contract. This is not a Media3 source or
 * an app route. Its endpoint, trust anchor and synthetic identity can only
 * address the one TLS loopback test fixture.
 */
internal class VerifiedRepresentationFixture(port: Int, anchor: X509Certificate) : AutoCloseable {
    class Key(val length: Long)
    class Denied(val status: Int) : IOException("Synthetic representation rejected ($status)")

    private class Capture(val key: Key, val tag: String)
    private class Operation(val prior: Capture?) { var call: Call? = null }
    private class Accepted(val first: Long, val last: Long, val total: Long, val tag: String, val bytes: ByteArray)

    private val gate = Any()
    private var state: Any = Fresh
    private val client: OkHttpClient
    private val endpoint = HttpUrl.Builder().scheme("https").host("127.0.0.1").port(port)
        .addPathSegments("fixture/sparse/clip").build()

    private object Fresh
    private object Retired

    companion object {
        // Stand-in bearer identity, never supplied by the caller or reproduced
        // in the URI/receipt/logs. The TLS host requires it on every response.
        const val FIXTURE_TOKEN = "sparse-synthetic-ticket"
        const val PATH = "/fixture/sparse/clip"
        private val range = Regex("bytes (0|[1-9][0-9]{0,18})-(0|[1-9][0-9]{0,18})/([1-9][0-9]{0,18})")
        private val length = Regex("[1-9][0-9]{0,4}")
    }

    init {
        val anchors = KeyStore.getInstance(KeyStore.getDefaultType()).apply {
            load(null, null)
            setCertificateEntry("loopback", anchor)
        }
        val trust = TrustManagerFactory.getInstance(TrustManagerFactory.getDefaultAlgorithm()).apply { init(anchors) }
        val manager = trust.trustManagers.single() as X509TrustManager
        val tls = SSLContext.getInstance("TLS").apply { init(null, arrayOf(manager), null) }
        client = OkHttpClient.Builder().sslSocketFactory(tls.socketFactory, manager)
            .cookieJar(CookieJar.NO_COOKIES).authenticator(Authenticator.NONE).proxyAuthenticator(Authenticator.NONE)
            .proxy(Proxy.NO_PROXY).followRedirects(false).followSslRedirects(false).retryOnConnectionFailure(false)
            .protocols(listOf(Protocol.HTTP_1_1)).connectionPool(ConnectionPool(0, 1, TimeUnit.SECONDS))
            .callTimeout(5, TimeUnit.SECONDS)
            .addNetworkInterceptor { chain ->
                val request = chain.request()
                if (request.tag(AtomicBoolean::class.java)?.compareAndSet(false, true) != true) throw Denied(-9)
                val reply = chain.proceed(request)
                if (reply.code == 503) reply.newBuilder().removeHeader("Retry-After").build() else reply
            }.build()
    }

    fun capture(): Key {
        val op = synchronized(gate) {
            if (state !== Fresh) throw Denied(-9)
            Operation(null).also { state = it }
        }
        try {
            val probe = exchange(op, 0, 0)
            // The bootstrap byte grants no decoder output.
            probe.bytes.fill(0)
            return synchronized(gate) {
                if (state !== op) throw Denied(-9)
                Key(probe.total).also { state = Capture(it, probe.tag) }
            }
        } finally {
            retireIncomplete(op)
        }
    }

    fun read(key: Key, first: Long, last: Long, deliver: (ByteArray) -> Unit) {
        val op = synchronized(gate) {
            val captured = state as? Capture ?: throw Denied(-9)
            if (captured.key !== key || first !in 0 until key.length ||
                last !in first until key.length || last - first >= 65_536L) throw Denied(-9)
            Operation(captured).also { state = it }
        }
        try {
            val reply = exchange(op, first, last)
            try {
                synchronized(gate) {
                    if (state !== op) throw Denied(-9)
                    check(reply.first == first && reply.last == last)
                    deliver(reply.bytes)
                    if (state === op) state = checkNotNull(op.prior)
                }
            } finally {
                reply.bytes.fill(0)
            }
        } finally {
            retireIncomplete(op)
        }
    }

    private fun exchange(op: Operation, first: Long, last: Long): Accepted {
        val request = Request.Builder().url(endpoint)
            .tag(AtomicBoolean::class.java, AtomicBoolean())
            .header("Accept", "video/mp4").header("Accept-Encoding", "identity")
            .header("Connection", "close").header("X-Emby-Token", FIXTURE_TOKEN)
            .header("Range", "bytes=$first-$last").apply {
                op.prior?.let { header("If-Range", it.tag) }
            }.build()
        val call = synchronized(gate) {
            if (state !== op) throw Denied(-9)
            client.newCall(request).also { op.call = it }
        }
        return call.execute().use { response -> checked(response, op.prior, first, last) }
    }

    private fun checked(reply: Response, prior: Capture?, first: Long, last: Long): Accepted {
        val wantTag = prior?.tag?.toByteArray()
        val total = prior?.key?.length ?: 0L
        if (reply.code != 206) {
            throw Denied(VerifiedRepresentationNative.classify(
                reply.code, first, last, total, 0, 0, 0, 0, wantTag, null, -1, 0,
            ))
        }
        val enc = reply.headers("Content-Encoding")
        if (reply.protocol != Protocol.HTTP_1_1 || reply.headers("Transfer-Encoding").isNotEmpty() ||
            reply.headers("Content-Type").singleOrNull() != "video/mp4" ||
            (enc.isNotEmpty() && enc.singleOrNull() != "identity")) throw Denied(-9)

        val span = reply.headers("Content-Range").singleOrNull()?.let(range::matchEntire) ?: throw Denied(-9)
        val start = span.groupValues[1].toLongOrNull() ?: throw Denied(-9)
        val end = span.groupValues[2].toLongOrNull() ?: throw Denied(-9)
        val observed = span.groupValues[3].toLongOrNull() ?: throw Denied(-9)
        val declared = reply.headers("Content-Length").singleOrNull()?.takeIf(length::matches)?.toLong()
            ?: throw Denied(-9)
        val body = reply.body ?: throw Denied(-9)
        if (body.contentLength() != declared) throw Denied(-9)

        // Pass field-content as exposed by the HTTP parser, with no
        // normalization, parsing into dates, or removal of quotes.
        val tag = reply.headers("ETag").singleOrNull() ?: throw Denied(-12)
        if (tag.length !in 2..256) throw Denied(-12)
        val seenTag = tag.toByteArray()
        fun outcome(received: Long, eof: Int) = VerifiedRepresentationNative.classify(
            reply.code, first, last, total, start, end, observed, declared, wantTag, seenTag, received, eof,
        )

        val preflight = outcome(-1, 0)
        if (preflight != 1) throw Denied(preflight)
        val bytes = try {
            body.source().readByteArray(declared)
        } catch (_: EOFException) {
            throw Denied(-13)
        } catch (_: ProtocolException) {
            throw Denied(-13)
        }
        try {
            val committed = outcome(bytes.size.toLong(), if (body.source().exhausted()) 1 else 0)
            if (committed != 2) throw Denied(committed)
            return Accepted(start, end, observed, tag, bytes)
        } catch (failure: Exception) {
            bytes.fill(0)
            throw failure
        }
    }

    private fun retireIncomplete(op: Operation) {
        val cancel = synchronized(gate) {
            if (state !== op) null else {
                state = Retired
                op.call
            }
        }
        cancel?.cancel()
    }

    override fun close() {
        val cancel = synchronized(gate) {
            (state as? Operation)?.call.also { state = Retired }
        }
        cancel?.cancel()
        client.connectionPool.evictAll()
        client.dispatcher.executorService.shutdown()
    }
}
