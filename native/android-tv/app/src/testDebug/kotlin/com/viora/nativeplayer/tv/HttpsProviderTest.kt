package com.viora.nativeplayer.tv

import com.sun.net.httpserver.HttpExchange
import com.sun.net.httpserver.HttpsConfigurator
import com.sun.net.httpserver.HttpsServer
import java.io.IOException
import java.net.InetSocketAddress
import java.net.URI
import java.nio.file.Files
import java.nio.file.Path
import java.security.KeyStore
import java.security.MessageDigest
import java.util.Base64
import java.security.cert.X509Certificate
import java.util.concurrent.CompletableFuture
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.CountDownLatch
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit.SECONDS
import java.util.zip.GZIPInputStream
import javax.net.ssl.KeyManagerFactory
import javax.net.ssl.SSLContext
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.BeforeClass
import org.junit.Test

/** Real local TLS and host JNI. All identities, keys and endpoints are synthetic. */
class HttpsProviderTest {
    companion object {
        private const val INFO = """{"ProductName":"Emby Server","Id":"s1"}"""
        private const val LOGIN = """{"ServerId":"s1","User":{"Id":"user +猫","Name":"alice"},"AccessToken":"ticket.T1"}"""
        private const val VIEWS = """{"UserId":"user +猫","TotalRecordCount":1,"Items":[{"Id":"movies","ServerId":"s1"}]}"""
        private const val SOURCE = """{"Id":"clip-1","Protocol":"File","Container":"mp4","SupportsDirectPlay":true,"MediaStreams":[{"Type":"Video","Codec":"h264","IsExternal":false},{"Type":"Audio","Codec":"aac","IsExternal":false}]}"""
        private val good by lazy { certificate("ip:127.0.0.1") }
        internal fun loopbackTlsFixtureKeys(): KeyStore = good
        private val mismatch by lazy { certificate("dns:wrong.invalid") }

        private val fixtureMedia by lazy {
            val path = Path.of(checkNotNull(System.getProperty("viora.range.fixture")))
            check(Files.size(path) in 1L..90_000L)
            val bytes = Files.newInputStream(path).use { encoded ->
                GZIPInputStream(Base64.getMimeDecoder().wrap(encoded)).use { it.readNBytes(847_743) }
            }
            check(bytes.size == 847_742)
            val digest = MessageDigest.getInstance("SHA-256").digest(bytes).joinToString("") { "%02x".format(it) }
            check(digest == "89b0337447d4cc322e6bc0debf18370a2856cbaa79fddab2ae4415c8b6dcb005")
            bytes
        }

        @BeforeClass @JvmStatic fun loadHostPaths() {
            org.junit.Assume.assumeTrue("The TV host JNI suite requires Linux",
                System.getProperty("os.name")?.startsWith("Linux", ignoreCase = true) == true)
            System.load(checkNotNull(System.getProperty("viora.paths.bridge")))
        }

        private fun certificate(san: String): KeyStore {
            val temp = Files.createTempDirectory("viora-tls-")
            val path = temp.resolve("host.p12")
            try {
                val process = ProcessBuilder(
                    checkNotNull(System.getProperty("java.home")) + "/bin/keytool", "-genkeypair", "-storetype", "PKCS12",
                    "-keystore", path.toString(), "-alias", "host", "-dname", "CN=fixture",
                    "-storepass", "scratch", "-keyalg", "EC", "-groupname", "secp256r1",
                    "-validity", "1", "-ext", "SAN=$san",
                ).start()
                check(process.waitFor(20, SECONDS) && process.exitValue() == 0)
                return KeyStore.getInstance("PKCS12").apply {
                    Files.newInputStream(path).use { load(it, "scratch".toCharArray()) }
                }
            } finally {
                Files.deleteIfExists(path)
                Files.deleteIfExists(temp)
            }
        }
    }

    private class Reply(
        val body: String, val code: Int = 200, val chunked: Boolean = false, val slow: Boolean = false,
        val finished: CountDownLatch? = null, val contentType: String = "application/json",
    )

    private class Server(keys: KeyStore = good, concurrent: Boolean = false) : AutoCloseable {
        val calls = CopyOnWriteArrayList<String>()
        val headers = CopyOnWriteArrayList<Map<String, List<String>>>()
        val bodies = CopyOnWriteArrayList<String>()
        @Volatile var rangeResponse: ((HttpExchange) -> Unit)? = null
        @Volatile var respond: (String) -> Reply = { path ->
            Reply(when {
                path.endsWith("/Public") -> INFO
                path.endsWith("/AuthenticateByName") -> LOGIN
                else -> VIEWS
            })
        }
        private val server = HttpsServer.create(InetSocketAddress("127.0.0.1", 0), 0)
        private val executor = if (concurrent) Executors.newFixedThreadPool(4) else null
        val base = "https://127.0.0.1:" + server.address.port
        private val local = HttpsProvider.Loopback(server.address.port, keys.getCertificate("host") as X509Certificate)
        fun client(ms: Long = 5_000, verified: Boolean = false, caption: Boolean = false) =
            HttpsProvider("synthetic", ms, HttpsProvider.Loopback(local.port, local.anchor, verified, caption))
        fun hostedCatalog() = HttpsProvider.hostedCatalog(local.port, local.anchor)


        init {
            val factory = KeyManagerFactory.getInstance(KeyManagerFactory.getDefaultAlgorithm())
            factory.init(keys, "scratch".toCharArray())
            val ssl = SSLContext.getInstance("TLS")
            ssl.init(factory.keyManagers, null, null)
            server.httpsConfigurator = HttpsConfigurator(ssl)
            if (executor != null) server.executor = executor
            server.createContext("/") { exchange ->
                exchange.use {
                    val path = it.requestURI.toASCIIString()
                    calls.add(it.requestMethod + " " + path)
                    headers.add(it.requestHeaders)
                    bodies.add(it.requestBody.bufferedReader().readText())
                    val binary = rangeResponse
                    if (binary != null && "/stream.mp4?" in path) {
                        binary(it)
                        return@use
                    }
                    val reply = respond(path)
                    val bytes = reply.body.toByteArray()
                    it.responseHeaders.set("Content-Type", reply.contentType)
                    it.responseHeaders.set("Set-Cookie", "server_cookie=never_send; Path=/")
                    if (reply.code in 300..399) it.responseHeaders.set("Location", "$base/trap")
                    if (reply.code == 503) it.responseHeaders.set("Retry-After", "0")
                    if (reply.code == 401) it.responseHeaders.set("WWW-Authenticate", "Basic realm=\"test\"")
                    try {
                        it.sendResponseHeaders(reply.code, if (reply.code == 204) -1 else if (reply.chunked) 0L else bytes.size.toLong())
                        val out = it.responseBody
                        if (!reply.slow) out.write(bytes) else for (byte in bytes) {
                            out.write(byte.toInt())
                            out.flush()
                            Thread.sleep(50)
                        }
                    } catch (_: IOException) {
                        // A deadline, redirect or size rejection may close the socket.
                    } finally {
                        reply.finished?.countDown()
                    }
                }
            }
            server.start()
        }
        override fun close() {
            server.stop(0)
            executor?.shutdownNow()
        }
    }

    private fun fails(problem: Problem, action: () -> Unit) {
        val failure = assertThrows(ProviderFailure::class.java) { action() }
        assertEquals(problem, failure.problem)
        assertEquals(problem.name, failure.message)
        assertNull(failure.cause)
    }

    @Test fun bothProvidersUseRustPathsAndSendOnlyOneBoundViewsToken() {
        for (provider in 1..2) Server().use { host ->
            val emby = provider == 1
            val prefix = "/tv%20site" + if (emby) "/emby" else ""
            val auth = if (emby) "X-Emby-Authorization" else "Authorization"
            val identity = "MediaBrowser Client=\"Viora\", Device=\"TV\", DeviceId=\"synthetic\", Version=\"1\""
            if (!emby) {
                val standard = host.respond
                host.respond = { if (it.endsWith("/Public")) Reply(INFO.replace("Emby", "Jellyfin")) else standard(it) }
            }
            val api = host.client()
            val discovery = api.discover(host.base + prefix + "/", provider)
            val password = "p\"雪".toCharArray()
            val session = api.login(discovery, "alice", password)
            assertTrue(password.all { it == '\u0000' })
            assertEquals(1, api.viewCount(session))
            fails(Problem.STALE) { api.viewCount(session) }
            assertEquals(listOf(
                "GET $prefix/System/Info/Public", "POST $prefix/Users/AuthenticateByName",
                "GET $prefix/Users/user%20%2B%E7%8C%AB/Views",
            ), host.calls)
            assertTrue(host.bodies == listOf("", """{"Username":"alice","Pw":"p\"雪"}""", ""))
            host.headers.forEachIndexed { index, headers ->
                val signed = index == 2
                assertNull(headers["Cookie"])
                assertNull(headers[if (emby) "Authorization" else "X-Emby-Authorization"])
                assertTrue(headers[auth]?.single() == identity + if (signed) ", Token=\"ticket.T1\"" else "")
                assertTrue(headers["X-Emby-Token"] == if (signed && emby) listOf("ticket.T1") else null)
            }
        }
    }

    @Test fun defaultTrustAndHostnameAndTypedEndpointAllFailClosed() {
        Server().use { host ->
            fails(Problem.TLS) { HttpsProvider("synthetic").discover(host.base, 1) }
            val api = host.client()
            for (base in listOf(
                host.base.replace("https", "http"), host.base.replace("//", "//u:p@"), host.base + "?token=x",
                host.base + "#x", host.base + "/%2fapi", host.base + "/%5Capi", host.base + "/%2e%2e",
                host.base + "/%252f", host.base + "//foo", host.base + "/" + "x".repeat(257),
                host.base.replace("127.0.0.1", "localhost"), "https://127.0.0.1:0",
            )) fails(Problem.ENDPOINT) { api.discover(base, 1) }
            fails(Problem.ENDPOINT) { api.discover(host.base, 3) }
            assertTrue(host.calls.isEmpty())
        }
        Server(mismatch).use { host ->
            fails(Problem.TLS) { host.client().discover(host.base, 1) }
            assertTrue(host.calls.isEmpty())
        }
    }

    @Test fun discoveryRejectsWrongProviderInvalidIdentityAndRedirectBeforeCredentials() = Server().use { host ->
        val api = host.client()
        val prior = api.discover(host.base, 1)
        for ((reply, reason) in listOf(
            Reply(INFO.replace("Emby", "Jellyfin")) to Problem.WRONG_PROVIDER,
            Reply(INFO.replace("s1", " ")) to Problem.MALFORMED,
            Reply(INFO.dropLast(1) + ""","ServerId":"s2"}""") to Problem.WRONG_IDENTITY,
            Reply(INFO.dropLast(1) + ""","Id":"s1"}""") to Problem.MALFORMED,
            Reply(INFO, 307) to Problem.REDIRECT,
            Reply("x".repeat(32_769)) to Problem.TOO_LARGE,
            Reply("x".repeat(32_769), chunked = true) to Problem.TOO_LARGE,
        )) {
            host.respond = { reply }
            fails(reason) { api.discover(host.base, 1) }
            fails(Problem.STALE) { api.login(prior, "alice", "fixture".toCharArray()) }
        }
        assertEquals(8, host.calls.size)
        assertTrue(host.calls.all { it == "GET /emby/System/Info/Public" })
    }

    @Test fun neverReplayPostForChallengeRedirectOrRetryAfterZero() = Server().use { host ->
        val api = host.client()
        for ((code, reason) in listOf(401 to Problem.REJECTED, 403 to Problem.REJECTED,
            307 to Problem.REDIRECT, 308 to Problem.REDIRECT, 503 to Problem.UNAVAILABLE)) {
            host.respond = { if (it.endsWith("/Public")) Reply(INFO) else Reply("ticket.T1", code) }
            val discovery = api.discover(host.base, 1)
            val before = host.calls.size
            fails(reason) { api.login(discovery, "alice", "fixture".toCharArray()) }
            fails(Problem.STALE) { api.login(discovery, "alice", "fixture".toCharArray()) }
            assertEquals(listOf("POST /emby/Users/AuthenticateByName"), host.calls.drop(before))
        }
    }

    @Test fun loginRejectsContradictionsAndInvalidOrDuplicateFieldsWithoutViews() = Server().use { host ->
        val api = host.client()
        for ((body, reason) in listOf(
            LOGIN.replace("s1", "s2") to Problem.WRONG_IDENTITY,
            LOGIN.replace("alice", "other") to Problem.WRONG_IDENTITY,
            LOGIN.dropLast(1) + ""","SessionInfo":{"UserId":"other"}}""" to Problem.WRONG_IDENTITY,
            LOGIN.dropLast(1) + ""","AccessToken":"other"}""" to Problem.MALFORMED,
            LOGIN.replace("user +猫", "") to Problem.MALFORMED,
            LOGIN.replace("user +猫", "../bad") to Problem.MALFORMED,
            LOGIN.replace("user +猫", "a\",\"Id\":\"b") to Problem.MALFORMED,
            LOGIN.replace("ticket.T1", "token\\nX: bad") to Problem.MALFORMED,
            LOGIN.replace("ticket.T1", "x".repeat(2049)) to Problem.MALFORMED,
            LOGIN.dropLast(1) + ""","ErrorCode":"denied"}""" to Problem.MALFORMED,
            LOGIN + "{}" to Problem.MALFORMED,
            "x".repeat(65_537) to Problem.TOO_LARGE,
        )) {
            host.respond = { if (it.endsWith("/Public")) Reply(INFO) else Reply(body) }
            val discovery = api.discover(host.base, 1)
            fails(reason) { api.login(discovery, "alice", "fixture".toCharArray()) }
        }
        assertTrue(host.calls.none { it.endsWith("/Views") })
    }

    @Test fun staleSessionsAndUntrustedViewsCannotChangeTheOriginOrReplayAToken() = Server().use { host ->
        val api = host.client()
        val two = host.client()
        val original = host.respond
        val prior = api.discover(host.base + "/a", 1)
        val next = api.discover(host.base + "/b", 1)
        fails(Problem.STALE) { api.login(prior, "alice", charArrayOf()) }
        fails(Problem.STALE) { two.login(next, "alice", charArrayOf()) }
        val stale = api.login(next, "alice", charArrayOf())
        fails(Problem.STALE) { two.viewCount(stale) }
        for ((reply, reason) in listOf(
            Reply(VIEWS.replace("user +猫", "other")) to Problem.WRONG_IDENTITY,
            Reply(VIEWS.replace("s1", "s2")) to Problem.WRONG_IDENTITY,
            Reply(VIEWS.replace(":1,", ":2,")) to Problem.MALFORMED,
            Reply(VIEWS, 302) to Problem.REDIRECT,
            Reply(VIEWS, 503) to Problem.UNAVAILABLE,
        )) {
            host.respond = { if (it.endsWith("/Views")) reply else original(it) }
            val discovery = api.discover(host.base, 1)
            fails(Problem.STALE) { api.viewCount(stale) }
            val session = api.login(discovery, "alice", charArrayOf())
            val before = host.calls.size
            fails(reason) { api.viewCount(session) }
            fails(Problem.STALE) { api.viewCount(session) }
            assertEquals(before + 1, host.calls.size)
            assertTrue(host.calls.last().endsWith("/Views"))
        }
    }

    @Test fun racesConsumeOnlyOneLoginAndReselectionInvalidatesItsPendingResponse() = Server().use { host ->
        val api = host.client()
        val discovery = api.discover(host.base, 1)
        val entered = CountDownLatch(1)
        val resume = CountDownLatch(1)
        host.respond = {
            entered.countDown()
            resume.await(4, SECONDS)
            Reply(LOGIN)
        }
        val pending = CompletableFuture.runAsync {
            fails(Problem.STALE) { api.login(discovery, "alice", "fixture".toCharArray()) }
        }
        try {
            assertTrue(entered.await(4, SECONDS))
            fails(Problem.STALE) { api.login(discovery, "alice", charArrayOf()) }
            fails(Problem.ENDPOINT) { api.discover("invalid", 1) }
        } finally {
            resume.countDown()
        }
        pending.get(5, SECONDS)
        assertEquals(1, host.calls.count { it.startsWith("POST ") })
    }

    @Test fun trickleDoesNotResetTheTotalDeadline() = Server().use { host ->
        host.respond = { Reply(INFO, slow = true) }
        val api = host.client(500)
        val start = System.nanoTime()
        fails(Problem.TIMED_OUT) { api.discover(host.base, 1) }
        assertTrue(System.nanoTime() - start < SECONDS.toNanos(2))
    }

    private fun playbackServer(host: Server, respondToPlayback: (String) -> Reply) {
        val normal = host.respond
        host.respond = { path -> if ("/PlaybackInfo?" in path) respondToPlayback(path) else normal(path) }
    }

    private fun signIn(host: Server, api: HttpsProvider, provider: Int = 1) =
        api.login(api.discover(host.base + "/site%20tv", provider), "alice", charArrayOf())

    private fun playback(source: String = SOURCE, extra: String = "") =
        """{"ServerId":"s1","UserId":"user +猫","ItemId":"film +猫","PlaySessionId":"session1","MediaSources":[$source]$extra}"""

    @Test fun playbackPostsOnlyMetadataForExactItemAndVersionAndNeverUsesReplyUrls() {
        for (provider in 1..2) Server().use { host ->
            if (provider == 2) {
                val normal = host.respond
                host.respond = { if (it.endsWith("/Public")) Reply(INFO.replace("Emby", "Jellyfin")) else normal(it) }
            }
            playbackServer(host) {
                // The first source is deliberately unsupported. The selected
                // second source's URL and opaque path are untrusted and inert.
                Reply(playback(SOURCE.replace("clip-1", "bad").replace("mp4", "webm") + "," +
                    SOURCE.replace("clip-1", "clip-2").dropLast(1) +
                    ""","Path":"https://outside.invalid/stream?api_key=decoy","DirectStreamUrl":"${host.base}/trap"}"""))
            }
            val api = host.client()
            val key = signIn(host, api, provider)
            val receipt = api.playbackInfo(key, "film +猫", "clip-2")
            assertTrue(api.hasPlaybackReceipt(receipt))
            assertTrue(!api.hasPlaybackReceipt(HttpsProvider.PlaybackReceipt()))
            val prefix = "/site%20tv" + if (provider == 1) "/emby" else ""
            assertEquals(listOf(
                "GET $prefix/System/Info/Public", "POST $prefix/Users/AuthenticateByName",
                "POST $prefix/Items/film%20%2B%E7%8C%AB/PlaybackInfo?UserId=user%20%2B%E7%8C%AB&IsPlayback=false&AutoOpenLiveStream=false",
            ), host.calls)
            assertEquals("""{"UserId":"user +猫"}""", host.bodies.last())
            assertTrue(host.headers.last()[if (provider == 1) "X-Emby-Authorization" else "Authorization"]!!.single()
                .endsWith("""Token="ticket.T1""""))
            assertNull(host.headers.last()["Cookie"])
            fails(Problem.STALE) { api.playbackInfo(key, "film +猫", "clip-2") }
            fails(Problem.STALE) { api.viewCount(key) }
            api.discover(host.base, provider)
            assertTrue(!api.hasPlaybackReceipt(receipt))
            assertEquals(4, host.calls.size)
        }
    }

    @Test fun playbackRejectsWrongScopesDuplicateKeysMissingSessionAndInvalidDepth() = Server().use { host ->
        val api = host.client()
        var reply = playback()
        playbackServer(host) { Reply(reply) }
        val nesting = "[".repeat(32) + "0" + "]".repeat(32)
        for ((bad, expected) in listOf(
            playback().replace("\"s1\"", "\"s2\"") to Problem.WRONG_IDENTITY,
            playback().replace("\"user +猫\"", "\"other\"") to Problem.WRONG_IDENTITY,
            playback().replace("\"film +猫\"", "\"other-film\"") to Problem.WRONG_IDENTITY,
            playback(SOURCE.dropLast(1) + ""","ItemId":"other"}""") to Problem.WRONG_IDENTITY,
            playback(SOURCE.replace(""""IsExternal":false""", """"IsExternal":false,"ServerId":"s2"""")) to Problem.WRONG_IDENTITY,
            playback(extra = ""","Meta":{"ItemId":"other"}""") to Problem.WRONG_IDENTITY,
            playback(extra = ""","userID":"other"""") to Problem.MALFORMED,
            playback(extra = ""","Unknown":{"Path":"a","Path":"b"}""") to Problem.MALFORMED,
            playback(SOURCE + "," + SOURCE) to Problem.MALFORMED,
            playback(extra = ""","ErrorCode":"Denied"""") to Problem.REJECTED,
            playback().replace(""""PlaySessionId":"session1",""", "") to Problem.MALFORMED,
            playback().replace("session1", "猫".repeat(86)) to Problem.MALFORMED,
            playback().replace("session1", "\\ud800") to Problem.MALFORMED,
            playback(extra = ""","Meta":$nesting""") to Problem.MALFORMED,
            playback((1..33).joinToString(",") { SOURCE.replace("clip-1", "clip-$it") }) to Problem.MALFORMED,
            playback().replace(""""MediaStreams":[""", """"MediaStreams":[""" +
                (1..63).joinToString(",") { """{"Type":"Subtitle"}""" } + ",") to Problem.MALFORMED,
            playback() + "{}" to Problem.MALFORMED,
        )) {
            reply = bad
            val key = signIn(host, api)
            fails(expected) { api.playbackInfo(key, "film +猫", "clip-1") }
            fails(Problem.STALE) { api.playbackInfo(key, "film +猫", "clip-1") }
        }
        assertEquals(17, host.calls.count { "PlaybackInfo?" in it })
    }

    @Test fun playbackRejectsMissingChoiceUnsafeDirectProfilesAndNonemptyAuth() = Server().use { host ->
        val api = host.client()
        var reply = playback()
        playbackServer(host) { Reply(reply) }
        for ((bad, expected) in listOf(
            playback("") to Problem.NO_SELECTION,
            playback(SOURCE.replace("clip-1", "clip-other")) to Problem.NO_SELECTION,
            playback(SOURCE.replace("mp4", "mp4,mov") + "," + SOURCE.replace("clip-1", "safe")) to Problem.NOT_DIRECT,
            playback(SOURCE.replace("File", "Http")) to Problem.NOT_DIRECT,
            playback(SOURCE.replace("File", "Fıle")) to Problem.NOT_DIRECT,
            playback(SOURCE.replace("true", "false")) to Problem.NOT_DIRECT,
            playback(SOURCE.replace("false", "true")) to Problem.NOT_DIRECT,
            playback(SOURCE.replace("h264", "hevc")) to Problem.NOT_DIRECT,
            playback(SOURCE.replace("aac", "ac3")) to Problem.NOT_DIRECT,
            playback(SOURCE.dropLast(1) + ""","IsRemote":true}""") to Problem.NOT_DIRECT,
            playback(SOURCE.dropLast(1) + ""","RequiresOpening":true}""") to Problem.NOT_DIRECT,
            playback(SOURCE.dropLast(1) + ""","RequiresClosing":true}""") to Problem.NOT_DIRECT,
            playback(SOURCE.dropLast(1) + ""","RequiresLooping":true}""") to Problem.NOT_DIRECT,
            playback(SOURCE.dropLast(1) + ""","LiveStreamId":"id"}""") to Problem.NOT_DIRECT,
            playback(SOURCE.dropLast(1) + ""","OpenToken":"secret"}""") to Problem.NOT_DIRECT,
            playback(SOURCE.dropLast(1) + ""","RequiredHttpHeaders":{"Cookie":"other"}}""") to Problem.NOT_DIRECT,
            playback(SOURCE.replace("false", "\"false\"")) to Problem.MALFORMED,
        )) {
            reply = bad
            val key = signIn(host, api)
            fails(expected) { api.playbackInfo(key, "film +猫", "clip-1") }
        }
        assertTrue(host.calls.all { it.contains("/Public") || it.contains("/AuthenticateByName") || it.contains("/PlaybackInfo?") })
        reply = playback(SOURCE.replace(""","IsExternal":false""", ""), ""","ErrorCode":null""")
        assertTrue(api.hasPlaybackReceipt(api.playbackInfo(signIn(host, api), "film +猫", "clip-1")))
    }

    @Test fun playbackNeverReplaysOnRedirectOrRetryAndReadsOnlyBoundedBytes() = Server().use { host ->
        val api = host.client()
        var reply = Reply(playback())
        playbackServer(host) { reply }
        for ((next, problem) in listOf(
            Reply(playback(), 307) to Problem.REDIRECT,
            Reply(playback(), 401) to Problem.REJECTED,
            Reply(playback(), 503) to Problem.UNAVAILABLE,
            Reply("x".repeat(262_145)) to Problem.TOO_LARGE,
            Reply("x".repeat(262_145), chunked = true) to Problem.TOO_LARGE,
        )) {
            reply = next
            val key = signIn(host, api)
            val before = host.calls.size
            fails(problem) { api.playbackInfo(key, "film +猫", "clip-1") }
            assertEquals(1, host.calls.size - before)
            assertTrue(host.calls.last().contains("/PlaybackInfo?"))
        }
    }

    @Test fun playbackIsCancelledAndCannotPublishAfterAnotherGeneration() = Server().use { host ->
        val api = host.client()
        val key = signIn(host, api)
        val entered = CountDownLatch(1)
        val resume = CountDownLatch(1)
        playbackServer(host) {
            entered.countDown()
            resume.await(4, SECONDS)
            Reply(playback())
        }
        val pending = CompletableFuture.runAsync {
            fails(Problem.STALE) { api.playbackInfo(key, "film +猫", "clip-1") }
        }
        try {
            assertTrue(entered.await(4, SECONDS))
            fails(Problem.STALE) { api.viewCount(key) }
            api.close()
        } finally {
            resume.countDown()
        }
        pending.get(5, SECONDS)
        fails(Problem.STALE) { api.playbackInfo(key, "film +猫", "clip-1") }
        assertEquals(1, host.calls.count { "PlaybackInfo?" in it })
    }

    private fun rangeScope(host: Server, api: HttpsProvider, provider: Int = 1): HttpsProvider.PlaybackReceipt {
        val normal = host.respond
        host.respond = { path ->
            when {
                provider == 2 && path.endsWith("/Public") -> Reply(INFO.replace("Emby", "Jellyfin"))
                "/PlaybackInfo?" in path -> Reply(playback(SOURCE.replace("clip-1", "cut +猫").dropLast(1) +
                    ""","DirectStreamUrl":"${host.base}/trap?api_key=decoy","Path":"https://outside.invalid/trap"}"""))
                else -> normal(path)
            }
        }
        return api.playbackInfo(signIn(host, api, provider), "film +猫", "cut +猫")
    }

    private fun rangeReply(
        exchange: HttpExchange, first: Int, last: Int, status: Int = 206, mode: String = "",
    ) {
        val headers = exchange.responseHeaders
        headers.set("Connection", "close")
        headers.set("Content-Type", if (mode == "mime") "multipart/byteranges; boundary=x" else "video/mp4")
        if (mode == "gzip") headers.set("Content-Encoding", "gzip")
        if (mode == "duplicate-encoding") {
            headers.add("Content-Encoding", "identity")
            headers.add("Content-Encoding", "identity")
        }
        headers.set("ETag", when (mode) {
            "weak" -> "W/" + FixtureMediaRange.ETAG
            "changed" -> "\"viora-media-v2\""
            else -> FixtureMediaRange.ETAG
        })
        if (mode == "duplicate-etag") headers.add("ETag", FixtureMediaRange.ETAG)
        val range = "bytes ${if (mode == "offset") first + 1 else first}-$last/${if (mode == "total") 847_741 else 847_742}"
        if (mode != "missing-range") headers.set("Content-Range", range)
        if (mode == "duplicate-range") headers.add("Content-Range", range)
        if (status in 300..399) headers.set("Location", "/trap")
        if (status == 503) headers.set("Retry-After", "0")
        val expected = last - first + 1
        val declared = if (mode == "length") expected + 1 else expected
        try {
            exchange.sendResponseHeaders(status, if (mode == "chunked") 0 else declared.toLong())
            if (mode == "short") exchange.responseBody.write(fixtureMedia, first, expected - 1)
            else exchange.responseBody.write(fixtureMedia, first, expected)
        } catch (_: IOException) {
            // Consumer may already have rejected the response framing.
        }
    }

    @Test fun fixtureRangeReturnsExactDisjointAndTailBytesOnlyAfterMetadataForBothProviders() {
        for (provider in 1..2) Server().use { host ->
            val api = host.client()
            host.rangeResponse = { request ->
                val rangeHeader = checkNotNull(request.requestHeaders.getFirst("Range"))
                val interval = rangeHeader.removePrefix("bytes=").split("-").map(String::toInt)
                rangeReply(request, interval[0], interval[1])
            }
            val receipt = rangeScope(host, api, provider)
            val intervals = listOf(300_001 to 365_536, 695_001 to 695_042, 847_635 to 847_741)
            for ((first, last) in intervals) {
                val received = api.readFixtureRange(receipt, first.toLong(), last.toLong())
                assertArrayEquals(fixtureMedia.copyOfRange(first, last + 1), received)
                assertTrue(api.hasPlaybackReceipt(receipt))
            }
            val rangeMethods = host.calls.drop(3)
            val prefix = "/site%20tv" + if (provider == 1) "/emby" else ""
            assertEquals(List(3) {
                "GET $prefix/Videos/film%20%2B%E7%8C%AB/stream.mp4?Static=true&MediaSourceId=cut%20%2B%E7%8C%AB"
            }, rangeMethods)
            val auth = if (provider == 1) "X-Emby-Authorization" else "Authorization"
            host.headers.drop(3).forEachIndexed { i, headers ->
                val (first, last) = intervals[i]
                assertEquals("bytes=$first-$last", headers["Range"]?.single())
                assertEquals(FixtureMediaRange.ETAG, headers["If-Range"]?.single())
                assertEquals("close", headers["Connection"]?.single())
                assertEquals("video/mp4", headers["Accept"]?.single())
                assertEquals("identity", headers["Accept-Encoding"]?.single())
                assertTrue(headers[auth]?.single()?.endsWith("""Token="ticket.T1"""") == true)
                assertNull(headers["Cookie"])
            }
            assertEquals(listOf("", "", ""), host.bodies.drop(3))
        }
    }

    @Test fun fixtureRangeNeverFallsBackOrReplaysOnAmbiguousHeadersAndTransport() = Server().use { host ->
        val api = host.client()
        val first = 300_101
        val last = 300_612
        for ((status, reason) in listOf(
            200 to Problem.MALFORMED, 416 to Problem.MALFORMED, 307 to Problem.REDIRECT,
            401 to Problem.REJECTED, 503 to Problem.UNAVAILABLE,
        )) {
            host.rangeResponse = { rangeReply(it, first, last, status) }
            val receipt = rangeScope(host, api)
            val before = host.calls.size
            fails(reason) { api.readFixtureRange(receipt, first.toLong(), last.toLong()) }
            assertEquals(1, host.calls.size - before)
            fails(Problem.STALE) { api.readFixtureRange(receipt, first.toLong(), last.toLong()) }
        }
        for (mode in listOf("mime", "gzip", "duplicate-encoding", "weak", "changed", "duplicate-etag",
            "offset", "total", "missing-range", "duplicate-range", "length", "chunked", "short")) {
            host.rangeResponse = { rangeReply(it, first, last, mode = mode) }
            val receipt = rangeScope(host, api)
            val before = host.calls.size
            fails(Problem.MALFORMED) { api.readFixtureRange(receipt, first.toLong(), last.toLong()) }
            assertEquals(1, host.calls.size - before)
            assertTrue(!api.hasPlaybackReceipt(receipt))
        }
        assertTrue(host.calls.none { "/trap" in it })
    }

    @Test fun fixtureRangeRejectsInvalidIntervalsWrongOwnerAndRetiredGenerationsWithoutARequest() = Server().use { host ->
        val api = host.client()
        val other = host.client()
        val older = rangeScope(host, api)
        val before = host.calls.size
        for ((first, last) in listOf(-1L to 0L, 200L to 199L, 0L to Long.MAX_VALUE, 0L to 65_536L, 0L to 847_742L)) {
            fails(Problem.INPUT) { api.readFixtureRange(older, first, last) }
        }
        fails(Problem.STALE) { other.readFixtureRange(older, 10, 20) }
        fails(Problem.STALE) { api.readFixtureRange(HttpsProvider.PlaybackReceipt(), 10, 20) }
        assertEquals(before, host.calls.size)
        val newer = rangeScope(host, api)
        assertTrue(api.hasPlaybackReceipt(newer))
        fails(Problem.STALE) { api.readFixtureRange(older, 10, 20) }
        assertEquals(before + 3, host.calls.size)
    }

    @Test fun fixtureRangeClaimIsExclusiveAndClosePreventsLatePublication() = Server().use { host ->
        val api = host.client()
        val receipt = rangeScope(host, api)
        val entered = CountDownLatch(1)
        val resume = CountDownLatch(1)
        host.rangeResponse = {
            entered.countDown()
            resume.await(4, SECONDS)
            rangeReply(it, 300_201, 300_211)
        }
        val pending = CompletableFuture.runAsync {
            fails(Problem.STALE) { api.readFixtureRange(receipt, 300_201, 300_211) }
        }
        try {
            assertTrue(entered.await(4, SECONDS))
            fails(Problem.STALE) { api.readFixtureRange(receipt, 300_601, 300_611) }
            api.close()
        } finally {
            resume.countDown()
        }
        pending.get(5, SECONDS)
        assertTrue(!api.hasPlaybackReceipt(receipt))
        fails(Problem.STALE) { api.readFixtureRange(receipt, 300_201, 300_211) }
        assertEquals(1, host.calls.count { "/stream.mp4?" in it })
    }
    @Test fun cancellingOneFixtureOpenPreservesTheReceiptForASubsequentRead() = Server().use { host ->
        val api = host.client()
        val receipt = rangeScope(host, api)
        val firstOpen = HttpsProvider.FixtureRead()
        val nextOpen = HttpsProvider.FixtureRead()
        val entered = CountDownLatch(1)
        val resume = CountDownLatch(1)
        host.rangeResponse = {
            if (it.requestHeaders.getFirst("Range") == "bytes=300201-300211") {
                entered.countDown()
                resume.await(4, SECONDS)
                rangeReply(it, 300_201, 300_211)
            } else rangeReply(it, 699_201, 699_211)
        }
        val pending = CompletableFuture.runAsync {
            fails(Problem.STALE) { api.readFixtureRange(receipt, 300_201, 300_211, firstOpen) }
        }
        try {
            assertTrue(entered.await(4, SECONDS))
            api.cancelFixtureRead(nextOpen)
            assertTrue(!pending.isDone)
            api.cancelFixtureRead(firstOpen)
            pending.get(5, SECONDS)
            assertTrue(api.hasPlaybackReceipt(receipt))
        } finally {
            resume.countDown()
        }
        val bytes = api.readFixtureRange(receipt, 699_201, 699_211, HttpsProvider.FixtureRead())
        assertArrayEquals(fixtureMedia.copyOfRange(699_201, 699_212), bytes)
        api.revokeFixtureReceipt(receipt)
        fails(Problem.STALE) { api.readFixtureRange(receipt, 699_201, 699_211) }
        assertEquals(2, host.calls.count { "/stream.mp4?" in it })
    }

    @Test fun retiringAnOldFixtureOwnerCannotRevokeTheNewReceipt() = Server().use { host ->
        val api = host.client()
        val old = rangeScope(host, api)
        val latest = rangeScope(host, api)
        api.revokeFixtureReceipt(old)
        assertTrue(api.hasPlaybackReceipt(latest))
        val cancelled = HttpsProvider.FixtureRead()
        api.cancelFixtureRead(cancelled)
        val before = host.calls.size
        fails(Problem.STALE) { api.readFixtureRange(latest, 0, 9, cancelled) }
        assertEquals(before, host.calls.size)
        assertTrue(api.hasPlaybackReceipt(latest))
    }

    @Test fun media3LoaderInterruptBeforeClosingItsRangeDoesNotRevokeTheNegotiatedReceipt() {
        for (revoke in listOf(false, true)) Server(concurrent = true).use { host ->
            host.client(ms = 10_000, verified = true).use { api ->
                val receipt = rangeScope(host, api)
                val media = fixtureMedia + byteArrayOf(101, 102, 103)
                val entered = CountDownLatch(1)
                val release = CountDownLatch(1)
                val seen = CopyOnWriteArrayList<String>()
                host.rangeResponse = { exchange ->
                    val range = exchange.requestHeaders.getFirst("Range")
                    seen.add(range)
                    if (range == "bytes=32768-65535") {
                        entered.countDown()
                        release.await(5, SECONDS)
                    }
                    val (first, last) = range.removePrefix("bytes=").split('-').map(String::toInt)
                    try { negotiatedReply(exchange, first, last, media) } catch (_: IOException) {
                        // The exact cancelled range cannot deliver its eventual reply.
                    }
                }
                api.captureFixtureRepresentation(receipt)
                val old = HttpsProvider.FixtureRead()
                val observed = CompletableFuture<Boolean>()
                val loader = Thread {
                    try {
                        fails(Problem.STALE) { api.readFixtureRange(receipt, 32_768, 65_535, old) }
                        observed.complete(Thread.currentThread().isInterrupted)
                    } catch (failure: Throwable) {
                        observed.completeExceptionally(failure)
                    }
                }
                loader.start()
                try {
                    assertTrue(entered.await(5, SECONDS))
                    assertTrue(!old.cancelled.get()) // DataSource.close has not run.
                    if (revoke) api.revokeFixtureReceipt(receipt)
                    loader.interrupt()
                    val interruptionPreserved = observed.get(5, SECONDS)
                    api.cancelFixtureRead(old) // DataSource.close finally runs.
                    if (revoke) {
                        assertTrue(!api.withFixtureReceipt(receipt) {})
                        fails(Problem.STALE) { api.readFixtureRange(receipt, 689_651, 689_683, HttpsProvider.FixtureRead()) }
                        assertEquals(listOf("bytes=0-0", "bytes=32768-65535"), seen)
                    } else {
                        assertTrue(interruptionPreserved)
                        assertTrue(api.withFixtureReceipt(receipt) {})
                        assertArrayEquals(media.copyOfRange(689_651, 689_684),
                            api.readFixtureRange(receipt, 689_651, 689_683, HttpsProvider.FixtureRead()))
                        assertEquals(listOf("bytes=0-0", "bytes=32768-65535", "bytes=689651-689683"), seen)
                    }
                } finally {
                    release.countDown()
                    loader.interrupt()
                    loader.join(5_000L)
                    assertTrue(!loader.isAlive)
                }
            }
        }
    }


    private fun negotiatedReply(
        exchange: HttpExchange, first: Int, last: Int, bytes: ByteArray,
        tag: String = "\"other,representation!\"", total: Int = bytes.size,
    ) {
        exchange.responseHeaders.set("ETag", tag)
        exchange.responseHeaders.set("Content-Type", "video/mp4")
        exchange.responseHeaders.set("Content-Range", "bytes $first-$last/$total")
        exchange.responseHeaders.set("Connection", "close")
        exchange.sendResponseHeaders(206, (last - first + 1).toLong())
        exchange.responseBody.write(bytes, first, last - first + 1)
    }

    @Test fun verifiedCaptureAndDecoderReadsHaveSeparateWireAuthorityAndUseNegotiatedLength() =
        Server().use { host -> host.client(verified = true).use { api ->
            val receipt = rangeScope(host, api)
            val media = fixtureMedia + byteArrayOf(101, 102, 103)
            val tag = "\"other,representation!\""
            host.rangeResponse = { request ->
                val range = request.requestHeaders.getFirst("Range")
                val (first, last) = range.removePrefix("bytes=").split('-').map(String::toInt)
                negotiatedReply(request, first, last, media, tag)
            }
            val before = host.calls.size
            fails(Problem.STALE) { api.fixtureMediaLength(receipt) }
            fails(Problem.STALE) { api.readFixtureRange(receipt, 0, 31) }
            fails(Problem.STALE) { api.captureFixtureRepresentation(HttpsProvider.PlaybackReceipt()) }
            assertEquals(before, host.calls.size)
            api.captureFixtureRepresentation(receipt)
            assertEquals(media.size.toLong(), api.fixtureMediaLength(receipt))
            assertEquals(before + 1, host.calls.size)
            fails(Problem.STALE) { api.captureFixtureRepresentation(receipt) }
            assertArrayEquals(media.copyOfRange(0, 32), api.readFixtureRange(receipt, 0, 31))
            assertArrayEquals(byteArrayOf(101, 102, 103),
                api.readFixtureRange(receipt, fixtureMedia.size.toLong(), media.lastIndex.toLong()))
            assertEquals(before + 3, host.calls.size)
            val requests = host.headers.drop(before)
            assertEquals(listOf("bytes=0-0", "bytes=0-31", "bytes=${fixtureMedia.size}-${media.lastIndex}"),
                requests.map { it["Range"]!!.single() })
            assertEquals(listOf(null, tag, tag), requests.map { it["If-Range"]?.single() })
            assertTrue(requests.all { it["X-Emby-Token"]!!.single() == "ticket.T1" })
            assertTrue(requests.all { it["Icy-MetaData"] == null && it["Cookie"] == null })
        } }

    @Test fun failedVerifiedCaptureNeverFallsBackOrAllowsAnotherAttemptForThatReceipt() =
        Server().use { host -> host.client(verified = true).use { api ->
            val receipt = rangeScope(host, api)
            host.rangeResponse = { negotiatedReply(it, 0, 0, fixtureMedia, "W/\"not-strong\"") }
            fails(Problem.MALFORMED) { api.captureFixtureRepresentation(receipt) }
            assertTrue(!api.hasPlaybackReceipt(receipt))
            fails(Problem.STALE) { api.captureFixtureRepresentation(receipt) }
            fails(Problem.STALE) { api.readFixtureRange(receipt, 0, 7) }
            assertEquals(1, host.calls.count { "/stream.mp4?" in it })
        } }

    @Test fun verifiedReadRetiresOnSameLengthChangedRepresentationWithoutFallback() =
        Server().use { host -> host.client(verified = true).use { api ->
            val receipt = rangeScope(host, api)
            host.rangeResponse = { request ->
                if (request.requestHeaders.getFirst("If-Range") == null)
                    negotiatedReply(request, 0, 0, fixtureMedia)
                else negotiatedReply(request, 0, 31, fixtureMedia, "\"changed\"")
            }
            api.captureFixtureRepresentation(receipt)
            fails(Problem.MALFORMED) { api.readFixtureRange(receipt, 0, 31) }
            fails(Problem.STALE) { api.fixtureMediaLength(receipt) }
            fails(Problem.STALE) { api.readFixtureRange(receipt, 0, 31) }
            assertEquals(2, host.calls.count { "/stream.mp4?" in it })
        } }

    @Test fun revokedInFlightCaptureMayNotPublishOrRestoreAReplacementOwner() =
        Server().use { host -> host.client(verified = true).use { api ->
            val receipt = rangeScope(host, api)
            val started = CountDownLatch(1)
            val release = CountDownLatch(1)
            host.rangeResponse = {
                started.countDown()
                release.await(4, SECONDS)
                try { negotiatedReply(it, 0, 0, fixtureMedia) } catch (_: IOException) { }
            }
            val pending = CompletableFuture.runAsync {
                fails(Problem.STALE) { api.captureFixtureRepresentation(receipt) }
            }
            try {
                assertTrue(started.await(4, SECONDS))
                fails(Problem.STALE) { api.captureFixtureRepresentation(receipt) }
                api.revokeFixtureReceipt(receipt)
            } finally {
                release.countDown()
            }
            pending.get(5, SECONDS)
            val next = rangeScope(host, api)
            api.revokeFixtureReceipt(receipt)
            assertTrue(api.hasPlaybackReceipt(next))
            fails(Problem.STALE) { api.fixtureMediaLength(receipt) }
            assertEquals(1, host.calls.count { "/stream.mp4?" in it })
        } }

    private fun catalogFixture(host: Server, provider: Int = 1, mount: String = "/fixture"): (String) -> Reply {
        val prefix = mount + if (provider == 1) "/emby" else ""
        val responder: (String) -> Reply = { path ->
            when {
                path == "$prefix/System/Info/Public" -> Reply(INFO.replace("s1", "fixture-server-tv")
                    .replace("Emby", if (provider == 1) "Emby" else "Jellyfin"))
                path == "$prefix/Users/AuthenticateByName" -> Reply(
                    """{"ServerId":"fixture-server-tv","User":{"Id":"fixture-user-tv","Name":"fixture-user-tv"},"AccessToken":"fixture-tv-token"}""")
                path == "$prefix/Users/fixture-user-tv/Views" -> catalogViewsReply()
                path.startsWith("$prefix/Users/fixture-user-tv/Items?") -> {
                    val offset = URI(path).query.split("&").first { it.startsWith("StartIndex=") }.substringAfter("=").toInt()
                    catalogItemReply(offset)
                }
                path.startsWith("$prefix/Items/film-tv/PlaybackInfo?") -> {
                    val alt = SOURCE.replace("clip-1", "clip-other").replaceFirst("{", """{"Name":"备用",""")
                    val main = SOURCE.replace("clip-1", "clip-tv").replaceFirst("{", """{"Name":"标准",""")
                    Reply("""{"ServerId":"fixture-server-tv","UserId":"fixture-user-tv","ItemId":"film-tv","PlaySessionId":"fixture-session-tv","MediaSources":[$alt,$main]}""")
                }
                else -> Reply("unexpected fixture route", 404)
            }
        }
        host.respond = responder
        return responder
    }

    private fun catalogViewsReply(secondary: Boolean = false): Reply {
        val rows = """{"Id":"films","Name":"测试电影"}""" + if (secondary) """,{"Id":"new","Name":"另一个"}""" else ""
        return Reply("""{"Items":[$rows],"ServerId":"fixture-server-tv","UserId":"fixture-user-tv","StartIndex":0,"TotalRecordCount":${if (secondary) 2 else 1}}""")
    }

    private fun catalogItemReply(offset: Int, parent: String = "films", mode: String = ""): Reply {
        val rows = when {
            mode == "empty" -> ""
            mode == "one-per-page" -> """{"Id":"film-$offset","Name":"夜航","Type":"Movie","ParentId":"$parent"}"""
            offset == 0 -> """{"Id":"film-decoy-a","Name":"夜航","Type":"Movie","ParentId":"$parent"},{"Id":"film-decoy-b","Name":"星图","Type":"Movie"}"""
            else -> """{"Id":"${if (mode == "duplicate-id") "film-decoy-a" else "film-tv"}","Name":"夜航","Type":"Movie","ParentId":"${if (mode == "foreign-parent") "outside" else parent}"}"""
        }
        val total = when (mode) {
            "empty" -> 0
            "other-total" -> 4
            "overbound" -> 1_001
            "one-per-page" -> 21
            else -> 3
        }
        val start = if (mode == "repeat-offset") 0 else offset
        val user = if (mode == "wrong-user") "foreign-user" else "fixture-user-tv"
        return Reply("""{"Items":[$rows],"ServerId":"fixture-server-tv","UserId":"$user","StartIndex":$start,"TotalRecordCount":$total}""")
    }

    private fun catalogSession(host: Server, api: HttpsProvider, provider: Int = 1): HttpsProvider.Session =
        api.login(api.discover(host.base + "/fixture", provider), "fixture-user-tv", "fixture-password-tv".toCharArray())

    private fun progressPath(provider: Int, account: String = "fixture-user-tv", mount: String = "/fixture"): String =
        mount + (if (provider == 1) "/emby" else "") + "/Users/$account/Items/film-tv?Fields=" +
            if (provider == 1) "UserData,UserDataPlayCount,UserDataLastPlayedDate" else "UserData"

    private fun catalogProgressReceipt(
        host: Server, api: HttpsProvider, provider: Int = 1, account: String = "fixture-user-tv",
        mount: String = "/fixture", selected: Int = 1,
    ): HttpsProvider.PlaybackReceipt {
        val found = api.discover(host.base + mount, provider)
        val signedIn = api.login(found, account, "fixture-password-tv".toCharArray())
        val rows = api.catalogItems(api.catalogViews(signedIn).single())
        check(rows.first().title == rows.last().title)
        val sources = api.catalogSources(rows.last())
        check(sources.map { it.title } == listOf("备用", "标准"))
        return api.catalogPlayback(sources[selected])
    }

    @Test fun hostedCatalogRetirementBeforeQueuedDiscoverySendsNoRequest() = Server().use { host ->
        host.hostedCatalog().use { api ->
            api.close()
            assertEquals(Problem.STALE, assertThrows(ProviderFailure::class.java) { api.discoverHostedCatalog() }.problem)
            assertTrue(host.calls.isEmpty())
        }
    }

    @Test fun hostedCatalogRetirementRejectsAnAlreadyIssuedDiscoveryAndReturnedProbe() {
        val info = """{"ProductName":"Emby Server","Id":"fixture-server-tv"}"""
        val discoveryRequest = "GET /fixture/emby/System/Info/Public"
        val entered = CountDownLatch(1)
        val release = CountDownLatch(1)
        Server(concurrent = true).use { host ->
            host.respond = {
                entered.countDown()
                check(release.await(5, SECONDS))
                Reply(info)
            }
            host.hostedCatalog().use { api ->
                val late = CompletableFuture.supplyAsync {
                    assertThrows(ProviderFailure::class.java) { api.discoverHostedCatalog() }.problem
                }
                try {
                    assertTrue(entered.await(5, SECONDS))
                    api.close()
                } finally {
                    release.countDown()
                }
                assertEquals(Problem.STALE, late.get(5, SECONDS))
                assertEquals(listOf(discoveryRequest), host.calls.toList())
            }
        }
        Server().use { host ->
            host.respond = { Reply(info) }
            host.hostedCatalog().use { api ->
                val probe = api.discoverHostedCatalog()
                api.close()
                assertEquals(Problem.STALE,
                    assertThrows(ProviderFailure::class.java) { api.confirmHostedCatalog(probe) }.problem)
                assertEquals(listOf(discoveryRequest), host.calls.toList())
            }
        }
    }

    @Test fun optionalCatalogCaptionFailureKeepsItsExactVerifiedMediaReceipt() {
        val cases = listOf(
            Reply("WEBVTT\n\n00:00:00.000 --> 00:00:07.000\nfirst\n\nSTYLE\ninvalid\n\n",
                contentType = "text/vtt; charset=utf-8"),
            Reply("", code = 401, contentType = "text/vtt; charset=utf-8"),
            Reply("", code = 302, contentType = "text/vtt; charset=utf-8"),
            Reply("", code = 503, contentType = "text/vtt; charset=utf-8"),
        )
        for (denied in cases) Server().use { host -> host.client(verified = true, caption = true).use { api ->
            val catalog = catalogFixture(host)
            host.respond = { path -> if (path == FixtureCatalogCaption.PATH) denied else catalog(path) }
            host.rangeResponse = { request ->
                val (first, last) = request.requestHeaders.getFirst("Range").removePrefix("bytes=").split('-').map(String::toInt)
                negotiatedReply(request, first, last, fixtureMedia)
            }
            val key = catalogProgressReceipt(host, api)
            val before = host.calls.size
            assertNull(api.readFixtureCaption(key)) // No probe or authentication exchange for caption yet.
            assertEquals(before, host.calls.size)
            api.captureFixtureRepresentation(key)
            assertTrue(api.hasFixtureCaption(key))
            assertNull(api.readFixtureCaption(key))
            val index = host.calls.indexOf("GET " + FixtureCatalogCaption.PATH)
            assertTrue(index >= 0)
            assertEquals("fixture-tv-token", host.headers[index]["X-Emby-Token"]!!.single())
            assertEquals("text/vtt", host.headers[index]["Accept"]!!.single())
            assertNull(host.headers[index]["Range"])
            assertNull(host.headers[index]["Cookie"])
            assertTrue(!api.hasFixtureCaption(key))
            assertNull(api.readFixtureCaption(key))
            assertTrue(api.hasPlaybackReceipt(key))
            assertArrayEquals(fixtureMedia.copyOfRange(0, 32), api.readFixtureRange(key, 0, 31))
            assertEquals(1, host.calls.count { it == "GET " + FixtureCatalogCaption.PATH })
            assertTrue(host.calls.none { it.endsWith("/trap") })
        } }
    }

    @Test fun optionalCatalogCaptionCannotFollowWrongVersionOrRevokedOwner() =
        Server().use { host -> host.client(verified = true, caption = true).use { api ->
            catalogFixture(host)
            host.rangeResponse = { request ->
                val (first, last) = request.requestHeaders.getFirst("Range").removePrefix("bytes=").split('-').map(String::toInt)
                negotiatedReply(request, first, last, fixtureMedia)
            }
            val wrong = catalogProgressReceipt(host, api, selected = 0)
            api.captureFixtureRepresentation(wrong)
            assertTrue(!api.hasFixtureCaption(wrong))
            assertNull(api.readFixtureCaption(wrong))
            assertArrayEquals(fixtureMedia.copyOfRange(0, 32), api.readFixtureRange(wrong, 0, 31))
            val selected = catalogProgressReceipt(host, api)
            api.captureFixtureRepresentation(selected)
            api.revokeFixtureReceipt(selected)
            assertNull(api.readFixtureCaption(selected))
            assertNull(api.readFixtureCaption(wrong))
            assertTrue(host.calls.none { it.endsWith(FixtureCatalogCaption.PATH) })
        } }

    @Test fun oneProgressGetUsesExactAuthenticatedCatalogReceiptForBothProviders() {
        for (provider in 1..2) Server().use { host -> host.client().use { api ->
            val mount = "/site%20tv"
            val normal = catalogFixture(host, provider, mount)
            val expected = progressPath(provider, mount = mount)
            host.respond = { path ->
                if (path != expected) normal(path)
                else Reply("""{"Id":"film-tv","ItemId":"film-tv","UserId":"fixture-user-tv","ServerId":"fixture-server-tv","MediaSourceId":"clip-tv","UserData":{"Id":"watch-row","PlaybackPositionTicks":2509999,"Played":false},"Path":"/trap"}""")
            }
            val key = catalogProgressReceipt(host, api, provider, mount = mount)
            val before = host.calls.size
            fails(Problem.STALE) { api.observeFixtureProgress(HttpsProvider.PlaybackReceipt()) }
            assertEquals(before, host.calls.size)
            assertEquals(ObservedProgress.PositiveTicks(2_509_999L), api.observeFixtureProgress(key))
            assertEquals("GET $expected", host.calls.last())
            assertEquals("", host.bodies.last())
            val headers = host.headers.last()
            val auth = if (provider == 1) "X-Emby-Authorization" else "Authorization"
            assertTrue(headers[auth]!!.single().endsWith("""Token="fixture-tv-token""""))
            if (provider == 1) assertEquals("fixture-tv-token", headers["X-Emby-Token"]!!.single())
            else assertNull(headers["X-Emby-Token"])
            assertEquals("identity", headers["Accept-Encoding"]!!.single())
            val cache = headers["Cache-Control"]!!.single()
            assertTrue("no-cache" in cache && "no-store" in cache)
            assertNull(headers["Cookie"])
            assertNull(headers["Range"])
            assertNull(headers["If-Range"])
            assertEquals(before + 1, host.calls.size)
            assertTrue(api.hasPlaybackReceipt(key))
            fails(Problem.STALE) { api.observeFixtureProgress(key) }
            assertEquals(before + 1, host.calls.size)
            assertTrue(host.calls.none { "/stream.mp4?" in it || "/Sessions/" in it || "/trap" in it })
        } }
    }

    @Test fun progressTlsDistinguishesUnknownExplicitZeroAndRawPositiveTicks() = Server().use { host ->
        host.client().use { api ->
            val normal = catalogFixture(host)
            var body = ""
            host.respond = { if (it == progressPath(1)) Reply(body) else normal(it) }
            for ((value, observation) in listOf(
                "{}" to ObservedProgress.Unavailable,
                """{"UserData":null}""" to ObservedProgress.Unavailable,
                """{"UserData":{"PlaybackPositionTicks":null}}""" to ObservedProgress.Unavailable,
                """{"UserData":{"PlaybackPositionTicks":0,"Played":true}}""" to ObservedProgress.ExplicitStart,
                """{"UserData":{"PlaybackPositionTicks":9999}}""" to ObservedProgress.PositiveTicks(9_999L),
                """{"UserData":{"PlaybackPositionTicks":9223372036854775807}}""" to ObservedProgress.PositiveTicks(Long.MAX_VALUE),
            )) {
                body = value
                val ready = catalogProgressReceipt(host, api)
                assertEquals(observation, api.observeFixtureProgress(ready))
                assertTrue(api.hasPlaybackReceipt(ready))
            }
            assertEquals(6, host.calls.count { it == "GET " + progressPath(1) })
        }
    }

    @Test fun progressRejectsBadCompletenessAndNeverReplaysOrFollowsAuthFailures() = Server().use { host ->
        host.client().use { api ->
            val normal = catalogFixture(host)
            var injected = Reply("{}")
            host.respond = { if (it == progressPath(1)) injected else normal(it) }
            for ((reply, problem) in listOf(
                Reply("{}", 307) to Problem.REDIRECT,
                Reply("", 204) to Problem.UNAVAILABLE,
                Reply("{}", 401) to Problem.REJECTED,
                Reply("{}", 503) to Problem.UNAVAILABLE,  // includes Retry-After: 0
                Reply("""{"UserData":{"PlaybackPositionTicks":0,"MediaSourceId":"clip-other"}}""") to Problem.WRONG_IDENTITY,
                Reply("""{"UserData":{"PlaybackPositionTicks":0,"playbackpositionticks":1}}""") to Problem.MALFORMED,
                Reply("""{"UserData":{"PlaybackPositionTicks":0,"errorCODE":null}}""") to Problem.MALFORMED,
                Reply("""{"Played":false,"UserData":{"Played":true,"PlaybackPositionTicks":0}}""") to Problem.MALFORMED,
                Reply("x".repeat(65_537), chunked = true) to Problem.TOO_LARGE,
            )) {
                injected = reply
                val ready = catalogProgressReceipt(host, api)
                val before = host.calls.size
                fails(problem) { api.observeFixtureProgress(ready) }
                assertTrue(!api.hasPlaybackReceipt(ready))
                fails(Problem.STALE) { api.observeFixtureProgress(ready) }
                assertEquals(listOf("GET " + progressPath(1)), host.calls.drop(before))
            }
            assertTrue(host.calls.none { "/trap" in it || "/Sessions/" in it || "/stream.mp4?" in it })
        }
    }

    @Test fun progressNeverUsesDirectMetadataOrUnverifiedTlsAsCatalogAuthority() {
        Server().use { host -> host.client().use { api ->
            val direct = rangeScope(host, api)
            val before = host.calls.size
            fails(Problem.STALE) { api.observeFixtureProgress(direct) }
            assertEquals(before, host.calls.size)
            assertTrue(api.hasPlaybackReceipt(direct))
        } }
        Server(mismatch).use { host -> host.client().use { api ->
            fails(Problem.TLS) { catalogProgressReceipt(host, api) }
            assertTrue(host.calls.isEmpty())
        } }
    }

    @Test fun progressLateSuccessAndAuthFailureCannotReachFreshSameAccountAfterAtoBtoA() {
        for (status in listOf(200, 401)) Server(concurrent = true).use { host -> host.client().use { api ->
            val a = "fixture-user-tv"
            val b = "fixture-user-tv-2"
            val original = catalogFixture(host)
            val entered = CountDownLatch(1)
            val release = CountDownLatch(1)
            val oldSettled = CountDownLatch(1)
            val aCount = java.util.concurrent.atomic.AtomicInteger()
            val currentAccount = java.util.concurrent.atomic.AtomicReference(a)
            host.respond = { path ->
                when (path) {
                    progressPath(1, a) -> if (aCount.incrementAndGet() == 1) {
                        entered.countDown()
                        try {
                            check(release.await(12, SECONDS))
                            Reply("""{"Id":"film-tv","UserData":{"PlaybackPositionTicks":0}}""", status)
                        } finally {
                            oldSettled.countDown()
                        }
                    } else Reply("""{"Id":"film-tv","UserId":"fixture-user-tv","UserData":{"PlaybackPositionTicks":70000}}""")
                    progressPath(1, b) -> Reply("""{"Id":"film-tv","UserId":"fixture-user-tv-2","UserData":{"PlaybackPositionTicks":80000}}""")
                    else -> {
                        val plain = original(path.replace("/$b/", "/$a/"))
                        if (currentAccount.get() == a) plain
                        else Reply(plain.body.replace(a, b).replace("fixture-tv-token", "fixture-tv-token-2"), plain.code)
                    }
                }
            }
            val oldA = catalogProgressReceipt(host, api, account = a)
            val pending = CompletableFuture.runAsync {
                fails(Problem.STALE) { api.observeFixtureProgress(oldA) }
            }
            try {
                assertTrue(entered.await(5, SECONDS))
                fails(Problem.STALE) { api.observeFixtureProgress(oldA) }
                currentAccount.set(b)
                val readyB = catalogProgressReceipt(host, api, account = b)
                assertEquals(ObservedProgress.PositiveTicks(80_000L), api.observeFixtureProgress(readyB))
                currentAccount.set(a)
                val freshA = catalogProgressReceipt(host, api, account = a)
                assertTrue(freshA !== oldA)
                release.countDown()
                assertTrue(oldSettled.await(5, SECONDS))
                pending.get(5, SECONDS)
                assertTrue(api.hasPlaybackReceipt(freshA))
                fails(Problem.STALE) { api.observeFixtureProgress(oldA) }
                fails(Problem.STALE) { api.observeFixtureProgress(readyB) }
                assertEquals(ObservedProgress.PositiveTicks(70_000L), api.observeFixtureProgress(freshA))
                assertTrue(api.hasPlaybackReceipt(freshA))
                assertEquals(listOf("GET " + progressPath(1, a), "GET " + progressPath(1, b), "GET " + progressPath(1, a)),
                    host.calls.filter { "/Items/film-tv?Fields=" in it })
            } finally {
                release.countDown()
            }
        } }
    }

    @Test fun progressRetirementReturnsToCatalogButCannotReuseTheOldReceipt() =
        Server(concurrent = true).use { host -> host.client().use { api ->
            val normal = catalogFixture(host)
            val original = api.catalogItems(api.catalogViews(catalogSession(host, api)).single()).last()
            val receipt = api.catalogPlayback(api.catalogSources(original).last())
            val entered = CountDownLatch(1)
            val release = CountDownLatch(1)
            val requests = java.util.concurrent.atomic.AtomicInteger()
            host.respond = { path ->
                if (path != progressPath(1)) normal(path)
                else if (requests.incrementAndGet() == 1) {
                    entered.countDown()
                    check(release.await(8, SECONDS))
                    Reply("""{"UserData":{"PlaybackPositionTicks":0}}""")
                } else Reply("{}")
            }
            val pending = CompletableFuture.runAsync {
                fails(Problem.STALE) { api.observeFixtureProgress(receipt) }
            }
            try {
                assertTrue(entered.await(5, SECONDS))
                api.finishCatalogPlayback(receipt)
                val replacement = api.catalogPlayback(api.catalogSources(original).last())
                release.countDown()
                pending.get(5, SECONDS)
                fails(Problem.STALE) { api.observeFixtureProgress(receipt) }
                assertEquals(ObservedProgress.Unavailable, api.observeFixtureProgress(replacement))
                assertTrue(api.hasPlaybackReceipt(replacement))
                assertEquals(2, requests.get())
            } finally {
                release.countDown()
            }
        } }

    @Test fun delayedProgressBodyTimesOutWithoutAnObservationOrRetry() =
        Server().use { host -> host.client(ms = 1_500).use { api ->
            val normal = catalogFixture(host)
            val receipt = catalogProgressReceipt(host, api)
            host.respond = { if (it != progressPath(1)) normal(it) else
                Reply(" ".repeat(80) + """{"UserData":{"PlaybackPositionTicks":0}}""", slow = true) }
            val before = host.calls.size
            fails(Problem.TIMED_OUT) { api.observeFixtureProgress(receipt) }
            fails(Problem.STALE) { api.observeFixtureProgress(receipt) }
            assertEquals(listOf("GET " + progressPath(1)), host.calls.drop(before))
        } }

    @Test fun catalogPublishesCompletePagesAndOnlyOffersAccountSnapshotOwnedSelections() {
        for (provider in 1..2) Server().use { host ->
            val api = host.client()
            catalogFixture(host, provider)
            val session = catalogSession(host, api, provider)
            val views = api.catalogViews(session)
            assertEquals(listOf("测试电影"), views.map { it.title })
            fails(Problem.STALE) { api.catalogViews(session) }
            fails(Problem.STALE) { api.viewCount(session) }
            fails(Problem.STALE) { api.catalogItems(HttpsProvider.View("测试电影")) }
            val items = api.catalogItems(views.single())
            assertEquals(listOf("夜航", "星图", "夜航"), items.map { it.title })
            assertEquals(listOf("Movie", "Movie", "Movie"), items.map { it.kind })
            val pages = host.calls.filter { "/Items?" in it }
            val prefix = "/fixture" + if (provider == 1) "/emby" else ""
            assertEquals(2, pages.size)
            pages.forEachIndexed { index, call ->
                assertTrue(call.startsWith("GET $prefix/Users/fixture-user-tv/Items?"))
                assertTrue("ParentId=films&Recursive=true&IncludeItemTypes=Movie,Series&StartIndex=${index * 2}&Limit=100&EnableTotalRecordCount=true" in call)
                assertTrue(("UserDataPlayCount" in call) == (provider == 1))
                assertTrue("fixture-tv-token" !in call)
            }
            fails(Problem.STALE) { api.catalogSources(HttpsProvider.Item("夜航", "Movie")) }
            val replaced = api.catalogItems(views.single())
            fails(Problem.STALE) { api.catalogSources(items.last()) }
            val choices = api.catalogSources(replaced.last())
            assertEquals(listOf("备用", "标准"), choices.map { it.title })
            fails(Problem.STALE) { api.catalogPlayback(HttpsProvider.Version("标准")) }
            val using = api.catalogPlayback(choices.last())
            assertTrue(api.hasPlaybackReceipt(using))
            fails(Problem.STALE) { api.catalogPlayback(choices.first()) }
            assertEquals(1, host.calls.count { "/PlaybackInfo?" in it })
            assertTrue(host.calls.single { "/PlaybackInfo?" in it }.startsWith("POST $prefix/Items/film-tv/PlaybackInfo?"))
            assertTrue(host.calls.none { "/stream.mp4?" in it })
        }
    }

    @Test fun catalogFirstPageUsesOneProbeAndOnlyTheExactOwnedViewForBothProviders() {
        for (provider in 1..2) Server().use { host -> host.client().use { api ->
            val emby = provider == 1
            val prefix = "/native%20preview" + if (emby) "/emby" else ""
            val user = "user%20%2B%E7%8C%AB"
            val publicInfo = "$prefix/System/Info/Public"
            val login = "$prefix/Users/AuthenticateByName"
            val views = "$prefix/Users/$user/Views"
            val fields = "UserData" + if (emby) ",UserDataPlayCount,UserDataLastPlayedDate" else ""
            val firstPage = "$prefix/Users/$user/Items?ParentId=clips%20%2B%E7%8C%AB" +
                "&Recursive=true&IncludeItemTypes=Movie,Series&StartIndex=0&Limit=100&EnableTotalRecordCount=true" +
                "&SortBy=DateCreated,SortName&SortOrder=Descending" +
                "&Fields=ProductionYear,PremiereDate,ProviderIds,Overview,Genres,CommunityRating," +
                "OfficialRating,DateCreated,ChildCount,OriginalTitle,CriticRating,$fields" +
                "&EnableImageTypes=Primary,Backdrop,Thumb,Logo&ImageTypeLimit=1"
            host.respond = { path ->
                when (path) {
                    publicInfo -> Reply(if (emby) INFO else INFO.replace("Emby", "Jellyfin"))
                    login -> Reply("""{"User":{"Id":"user +猫","Name":"alice"},"AccessToken":"ticket.T1"}""")
                    // The server need not echo UserId, ServerId or ParentId to identify the authenticated response.
                    views -> Reply("""{"StartIndex":0,"TotalRecordCount":2,"Items":[{"Id":"not-chosen","Name":"同名"},{"Id":"clips +猫","Name":"同名"}]}""")
                    firstPage -> Reply("""{"StartIndex":0,"TotalRecordCount":1,"Items":[{"Id":"selected","Name":"仅选中片库","Type":"Movie"}]}""")
                    else -> Reply("unexpected route", 404)
                }
            }
            val probe = api.discover(host.base + "$prefix/", provider)
            val password = "fixture-secret".toCharArray()
            val account = api.login(probe, "alice", password)
            assertTrue(password.all { it == '\u0000' })
            val sameLabel = api.catalogViews(account)
            assertEquals(listOf("同名", "同名"), sameLabel.map { it.title })
            fails(Problem.STALE) { api.login(probe, "alice", charArrayOf()) }
            fails(Problem.STALE) { api.catalogViews(account) }
            fails(Problem.STALE) { api.catalogItems(HttpsProvider.View("同名")) }
            assertEquals(listOf("仅选中片库"), api.catalogItems(sameLabel.last()).map { it.title })

            assertEquals(listOf("GET $publicInfo", "POST $login", "GET $views", "GET $firstPage"), host.calls)
            assertEquals(listOf("", """{"Username":"alice","Pw":"fixture-secret"}""", "", ""), host.bodies)
            val identity = "MediaBrowser Client=\"Viora\", Device=\"TV\", DeviceId=\"synthetic\", Version=\"1\""
            host.headers.forEachIndexed { index, headers ->
                val signed = index >= 2
                val auth = if (emby) "X-Emby-Authorization" else "Authorization"
                val absent = if (emby) "Authorization" else "X-Emby-Authorization"
                assertEquals(listOf(identity + if (signed) ", Token=\"ticket.T1\"" else ""), headers[auth])
                assertEquals(if (emby && signed) listOf("ticket.T1") else null, headers["X-Emby-Token"])
                assertNull(headers[absent])
                assertNull(headers["Cookie"])
            }
        } }
    }

    @Test fun catalogViewsRejectsMalformedAndForeignRowsWithoutGrantingAnyItemsAccess() =
        Server().use { host -> host.client().use { api ->
            val normal = catalogFixture(host)
            val entry = """{"Id":"films","Name":"同名"}"""
            val valid = """{"StartIndex":0,"TotalRecordCount":2,"Items":[$entry,{"Id":"other","Name":"同名"}]}"""
            for ((body, problem) in listOf(
                valid.replace("\"Id\":\"other\"", "\"Id\":\"other\",\"UserId\":\"foreign\"") to Problem.WRONG_IDENTITY,
                valid.replace("\"Id\":\"other\"", "\"Id\":\"other\",\"ServerId\":\"wrong\"") to Problem.WRONG_IDENTITY,
                valid.replace("\"Id\":\"other\"", "\"Id\":\"other\",\"ItemId\":\"wrong\"") to Problem.WRONG_IDENTITY,
                valid.replace("\"Id\":\"other\"", "\"Id\":\"films\"") to Problem.MALFORMED,
                valid.replace("\"Id\":\"other\"", "\"Id\":\"other\",\"id\":\"other\"") to Problem.MALFORMED,
                valid.replace("\"StartIndex\":0", "\"StartIndex\":1") to Problem.MALFORMED,
                valid.replace("\"TotalRecordCount\":2", "\"TotalRecordCount\":3") to Problem.MALFORMED,
            )) {
                host.respond = { path -> if (path.endsWith("/Views")) Reply(body) else normal(path) }
                val account = catalogSession(host, api)
                val before = host.calls.size
                fails(problem) { api.catalogViews(account) }
                fails(Problem.STALE) { api.catalogViews(account) }
                fails(Problem.STALE) { api.catalogItems(HttpsProvider.View("同名")) }
                assertEquals(listOf("GET /fixture/emby/Users/fixture-user-tv/Views"), host.calls.drop(before))
            }
            assertTrue(host.calls.none { "/Items" in it })
        } }

    @Test fun lateLoginSuccessAnd401CannotChangeAFreshSameAccountAfterEndpointSwitch() {
        verifySupersededCatalog(waitForLogin = true)
    }

    @Test fun lateFirstPageSuccessAnd401CannotChangeAFreshSameAccountAfterEndpointSwitch() {
        verifySupersededCatalog(waitForLogin = false)
    }

    private fun verifySupersededCatalog(waitForLogin: Boolean) {
        for (status in listOf(200, 401)) Server(concurrent = true).use { host -> host.client().use { api ->
            val entered = CountDownLatch(1)
            val release = CountDownLatch(1)
            val oldResponseAttempted = CountDownLatch(1)
            val aLogins = java.util.concurrent.atomic.AtomicInteger()
            val aPages = java.util.concurrent.atomic.AtomicInteger()
            val a = "viewer-a"
            val b = "viewer-b"
            val viewTitle = "同名片库"
            val aItems = "/a/emby/Users/$a/Items?"
            val bItems = "/b/emby/Users/$b/Items?"
            val aLogin = "/a/emby/Users/AuthenticateByName"

            fun login(user: String, ticket: String) =
                """{"User":{"Id":"$user","Name":"$user"},"AccessToken":"$ticket"}"""
            fun page(title: String) =
                """{"StartIndex":0,"TotalRecordCount":1,"Items":[{"Id":"film","Name":"$title","Type":"Movie"}]}"""
            fun hold(body: String): Reply {
                entered.countDown()
                check(release.await(12, SECONDS))
                return Reply(body, status, finished = oldResponseAttempted)
            }
            host.respond = { path ->
                when {
                    path == "/a/emby/System/Info/Public" || path == "/b/emby/System/Info/Public" -> Reply(INFO)
                    path == aLogin -> if (aLogins.incrementAndGet() == 1) {
                        val old = login(a, "lease.a.old")
                        if (waitForLogin) hold(old) else Reply(old)
                    } else Reply(login(a, "lease.a.current"))
                    path == "/b/emby/Users/AuthenticateByName" -> Reply(login(b, "lease.b.current"))
                    path == "/a/emby/Users/$a/Views" || path == "/b/emby/Users/$b/Views" ->
                        Reply("""{"StartIndex":0,"TotalRecordCount":1,"Items":[{"Id":"shared-films","Name":"$viewTitle"}]}""")
                    path.startsWith(aItems) -> if (aPages.incrementAndGet() == 1 && !waitForLogin) {
                        hold(page("旧片库"))
                    } else Reply(page("新片库"))
                    path.startsWith(bItems) -> Reply(page("另一个账号"))
                    else -> Reply("unexpected route", 404)
                }
            }

            val oldProbe = api.discover(host.base + "/a", 1)
            val oldView = if (waitForLogin) null else api.catalogViews(api.login(oldProbe, a, charArrayOf())).single()
            val oldPassword = "fixture".toCharArray()
            val pending = CompletableFuture.runAsync {
                fails(Problem.STALE) {
                    if (waitForLogin) api.login(oldProbe, a, oldPassword)
                    else api.catalogItems(checkNotNull(oldView))
                }
            }
            try {
                assertTrue(entered.await(5, SECONDS))
                fails(Problem.STALE) { api.login(oldProbe, a, charArrayOf()) }
                val viewB = api.catalogViews(api.login(api.discover(host.base + "/b", 1), b, charArrayOf())).single()
                assertEquals(listOf("另一个账号"), api.catalogItems(viewB).map { it.title })
                val viewA = api.catalogViews(api.login(api.discover(host.base + "/a", 1), a, charArrayOf())).single()
                assertEquals(viewTitle, viewA.title)
                assertEquals(viewA.title, viewB.title)
                if (oldView != null) assertEquals(viewA.title, oldView.title)
                val before = host.calls.size
                if (oldView != null) fails(Problem.STALE) { api.catalogItems(oldView) }
                fails(Problem.STALE) { api.catalogItems(viewB) }
                assertEquals(before, host.calls.size)

                release.countDown()
                assertTrue(oldResponseAttempted.await(5, SECONDS))
                pending.get(5, SECONDS)
                if (waitForLogin) assertTrue(oldPassword.all { it == '\u0000' })
                assertEquals(listOf("新片库"), api.catalogItems(viewA).map { it.title })
                api.close()
                fails(Problem.STALE) { api.catalogItems(viewA) }

                val firstPages = host.calls.withIndex().filter { "/Items?" in it.value }
                val expected = (if (waitForLogin) emptyList() else listOf(aItems to "lease.a.old")) +
                    listOf(bItems to "lease.b.current", aItems to "lease.a.current")
                assertEquals(expected.size, firstPages.size)
                firstPages.zip(expected).forEach { (entry, wanted) ->
                    assertTrue(entry.value.startsWith("GET ${wanted.first}ParentId=shared-films"))
                    assertTrue("&StartIndex=0&" in entry.value)
                    assertEquals(listOf(wanted.second), host.headers[entry.index]["X-Emby-Token"])
                }
                assertEquals(3, host.calls.count { it.startsWith("POST ") })
                assertTrue(host.calls.none { "/PlaybackInfo" in it || "/stream.mp4" in it || "/trap" in it })
            } finally {
                release.countDown()
            }
        } }
    }

    @Test fun catalogTreatsExplicitEmptyAsSuccessAndNeverMasksUnfinishedPages() = Server().use { host ->
        val original = catalogFixture(host)
        val api = host.client()
        host.respond = { if ("/Items?" in it) catalogItemReply(0, mode = "empty") else original(it) }
        var view = api.catalogViews(catalogSession(host, api)).single()
        assertEquals(emptyList<HttpsProvider.Item>(), api.catalogItems(view))

        host.respond = { path ->
            when {
                "StartIndex=2" in path -> Reply("not a successful empty page", 503)
                else -> original(path)
            }
        }
        view = api.catalogViews(catalogSession(host, api)).single()
        val before = host.calls.size
        fails(Problem.UNAVAILABLE) { api.catalogItems(view) }
        assertEquals(2, host.calls.size - before)
        fails(Problem.STALE) { api.catalogItems(view) }
        assertEquals(2, host.calls.size - before)
        assertTrue(host.calls.none { "/PlaybackInfo?" in it })
    }

    @Test fun catalogRejectsReplayedAndContradictoryPagesAndCapsRowsAndRounds() = Server().use { host ->
        val original = catalogFixture(host)
        val api = host.client()
        for ((mode, reason) in listOf(
            "duplicate-id" to Problem.MALFORMED, "repeat-offset" to Problem.MALFORMED,
            "other-total" to Problem.MALFORMED, "wrong-user" to Problem.WRONG_IDENTITY,
            "foreign-parent" to Problem.WRONG_IDENTITY,
        )) {
            host.respond = { if ("StartIndex=2" in it) catalogItemReply(2, mode = mode) else original(it) }
            val view = api.catalogViews(catalogSession(host, api)).single()
            val before = host.calls.size
            fails(reason) { api.catalogItems(view) }
            fails(Problem.STALE) { api.catalogItems(view) }
            assertEquals(2, host.calls.size - before)
        }
        for ((mode, limit) in listOf("overbound" to 1, "one-per-page" to 20, "wire-cap" to 9)) {
            host.respond = {
                if ("/Items?" !in it) original(it) else {
                    val offset = it.substringAfter("StartIndex=").substringBefore("&").toInt()
                    if (mode == "wire-cap") {
                        val page = catalogItemReply(offset, mode = "one-per-page")
                        Reply(page.body.dropLast(1) + ""","FixedPadding":"${"a".repeat(246_000)}"}""")
                    } else catalogItemReply(offset, mode = mode)
                }
            }
            val view = api.catalogViews(catalogSession(host, api)).single()
            val before = host.calls.size
            fails(Problem.TOO_LARGE) { api.catalogItems(view) }
            assertEquals(limit, host.calls.size - before)
        }
    }

    @Test fun catalogNewViewerGenerationRevokesPreviousAccountAndSnapshotHandles() = Server().use { host ->
        val original = catalogFixture(host)
        val owner = host.client()
        val other = host.client()
        val view = owner.catalogViews(catalogSession(host, owner)).single()
        val item = owner.catalogItems(view).last()
        val otherView = other.catalogViews(catalogSession(host, other)).single()
        val before = host.calls.size
        fails(Problem.STALE) { other.catalogItems(view) }
        fails(Problem.STALE) { owner.catalogItems(otherView) }
        assertEquals(before, host.calls.size)
        host.respond = { path ->
            val previous = original(path.replace("fixture-user-tv-2", "fixture-user-tv"))
            Reply(previous.body.replace("fixture-user-tv", "fixture-user-tv-2")
                .replace("fixture-tv-token", "fixture-tv-token-2"), previous.code)
        }
        val discovered = owner.discover(host.base + "/fixture", 1)
        val account = owner.login(discovered, "fixture-user-tv-2", "fixture-password-tv".toCharArray())
        val current = owner.catalogViews(account).single()
        val after = host.calls.size
        fails(Problem.STALE) { owner.catalogItems(view) }
        fails(Problem.STALE) { owner.catalogSources(item) }
        assertEquals(after, host.calls.size)
        assertEquals(3, owner.catalogItems(current).size)
        assertTrue(host.calls.last().startsWith("GET /fixture/emby/Users/fixture-user-tv-2/Items?"))
        assertEquals(listOf("fixture-tv-token-2"), host.headers.last()["X-Emby-Token"])
    }

    @Test fun catalogSupersessionCancelsOldPageWithoutPublishingIntoNewView() = Server().use { host ->
        val api = host.client()
        val original = catalogFixture(host)
        val entered = CountDownLatch(1)
        val resume = CountDownLatch(1)
        host.respond = { path ->
            when {
                path.endsWith("/Views") -> catalogViewsReply(secondary = true)
                "ParentId=films" in path && "StartIndex=2" in path -> {
                    entered.countDown()
                    resume.await(4, SECONDS)
                    catalogItemReply(2)
                }
                "ParentId=new" in path -> catalogItemReply(0, parent = "new", mode = "empty")
                else -> original(path)
            }
        }
        val views = api.catalogViews(catalogSession(host, api))
        val old = CompletableFuture.runAsync { fails(Problem.STALE) { api.catalogItems(views.first()) } }
        lateinit var newer: CompletableFuture<List<HttpsProvider.Item>>
        try {
            assertTrue(entered.await(3, SECONDS))
            newer = CompletableFuture.supplyAsync { api.catalogItems(views.last()) }
            old.get(5, SECONDS) // newer valid view must claim state before old response can be published
        } finally {
            resume.countDown()
        }
        assertEquals(emptyList<HttpsProvider.Item>(), newer.get(5, SECONDS))
        assertEquals(3, host.calls.count { "/Items?" in it })
        assertTrue(host.calls.none { "/PlaybackInfo?" in it || "/stream.mp4?" in it })
    }
    @Test fun replacingReceiptWipesAPartiallyConsumedReadWindowBeforePublishingAnotherOwner() = Server().use { host ->
        val api = host.client()
        val retired = rangeScope(host, api)
        val reader = Any()
        assertTrue(retired.lease.begin(reader))
        assertTrue(!retired.lease.begin(Any()))
        val payload = ByteArray(32_768) { 77 }
        val consumed = ByteArray(11)
        retired.lease.use(reader) {
            it.install(payload)
            assertEquals(consumed.size, it.copy(consumed, 0, consumed.size))
        }
        assertTrue(consumed.all { it == 77.toByte() } && payload.any { it != 0.toByte() })
        val current = rangeScope(host, api)
        val untouched = ByteArray(4) { 11 }
        assertNull(retired.lease.use(reader) { it.copy(untouched, 0, untouched.size) })
        assertTrue(payload.all { it == 0.toByte() })
        assertTrue(untouched.all { it == 11.toByte() })
        assertTrue(!retired.lease.begin(Any()))
        api.revokeFixtureReceipt(retired)
        assertTrue(api.hasPlaybackReceipt(current))
    }

    @Test fun catalogBackRetiresBytesAndAllowsOnlyCurrentItemsToBeSelectedAgain() = Server().use { host ->
        catalogFixture(host)
        val api = host.client()
        val items = api.catalogItems(api.catalogViews(catalogSession(host, api)).single())
        val picked = items.last()
        val versions = api.catalogSources(picked)
        val playback = api.catalogPlayback(versions.last())
        val open = Any()
        assertTrue(playback.lease.begin(open))
        val pending = byteArrayOf(1, 2, 3, 4)
        playback.lease.use(open) {
            it.install(pending)
            assertEquals(1, it.copy(ByteArray(1), 0, 1))
        }
        api.finishCatalogPlayback(playback)
        assertTrue(pending.all { it == 0.toByte() })
        assertNull(playback.lease.use(open) { it.hasBytes })
        fails(Problem.STALE) { api.catalogPlayback(versions.last()) }
        assertEquals(listOf("备用", "标准"), api.catalogSources(picked).map { it.title })

        val currentView = api.catalogViews(catalogSession(host, api)).single()
        api.finishCatalogPlayback(playback)
        fails(Problem.STALE) { api.catalogSources(picked) }
        assertEquals(3, api.catalogItems(currentView).size)
        assertTrue(host.calls.none { "/stream.mp4?" in it })
    }

}
