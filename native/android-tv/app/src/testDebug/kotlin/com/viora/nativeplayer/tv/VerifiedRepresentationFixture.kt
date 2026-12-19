package com.viora.nativeplayer.tv

import java.io.IOException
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

/**
 * JVM driver for the synthetic range contract. This is not a Media3 source or
 * an app route. Its endpoint, trust anchor and synthetic identity can only
 * address the one TLS loopback test fixture.
 */
internal class VerifiedRepresentationFixture(port: Int, anchor: X509Certificate) : AutoCloseable {
    class Key(val length: Long)
    class Denied(val status: Int) : IOException("Synthetic representation rejected ($status)")

    private class Capture(val key: Key, val media: FixtureVerifiedMediaRange.Representation)
    private class Operation(val prior: Capture?) { var call: Call? = null }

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
                Key(probe.media.length).also { state = Capture(it, probe.media) }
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

    private fun exchange(op: Operation, first: Long, last: Long): FixtureVerifiedMediaRange.Accepted {
        val request = Request.Builder().url(endpoint)
            .tag(AtomicBoolean::class.java, AtomicBoolean())
            .header("Accept", "video/mp4").header("Accept-Encoding", "identity")
            .header("Connection", "close").header("X-Emby-Token", FIXTURE_TOKEN)
            .header("Range", "bytes=$first-$last").apply {
                op.prior?.let { header("If-Range", it.media.tag) }
            }.build()
        val call = synchronized(gate) {
            if (state !== op) throw Denied(-9)
            client.newCall(request).also { op.call = it }
        }
        return call.execute().use { response ->
            try {
                FixtureVerifiedMediaRange.read(response, op.prior?.media, first, last)
            } catch (failure: FixtureVerifiedMediaRange.Denied) {
                throw Denied(failure.status)
            }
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
