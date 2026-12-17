package com.viora.nativeplayer.tv

import com.sun.net.httpserver.HttpsConfigurator
import com.sun.net.httpserver.HttpsServer
import java.io.IOException
import java.net.InetSocketAddress
import java.nio.file.Files
import java.security.KeyStore
import java.security.cert.X509Certificate
import java.util.concurrent.CompletableFuture
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit.SECONDS
import javax.net.ssl.KeyManagerFactory
import javax.net.ssl.SSLContext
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
        private val mismatch by lazy { certificate("dns:wrong.invalid") }

        @BeforeClass @JvmStatic fun loadHostPaths() {
            org.junit.Assume.assumeTrue("The TV host JNI suite requires Linux",
                System.getProperty("os.name").startsWith("Linux", ignoreCase = true))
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

    private class Reply(val body: String, val code: Int = 200, val chunked: Boolean = false, val slow: Boolean = false)

    private class Server(keys: KeyStore = good) : AutoCloseable {
        val calls = CopyOnWriteArrayList<String>()
        val headers = CopyOnWriteArrayList<Map<String, List<String>>>()
        val bodies = CopyOnWriteArrayList<String>()
        @Volatile var respond: (String) -> Reply = { path ->
            Reply(when {
                path.endsWith("/Public") -> INFO
                path.endsWith("/AuthenticateByName") -> LOGIN
                else -> VIEWS
            })
        }
        private val server = HttpsServer.create(InetSocketAddress("127.0.0.1", 0), 0)
        val base = "https://127.0.0.1:" + server.address.port
        private val local = HttpsProvider.Loopback(server.address.port, keys.getCertificate("host") as X509Certificate)
        fun client(ms: Long = 5_000) = HttpsProvider("synthetic", ms, local)

        init {
            val factory = KeyManagerFactory.getInstance(KeyManagerFactory.getDefaultAlgorithm())
            factory.init(keys, "scratch".toCharArray())
            val ssl = SSLContext.getInstance("TLS")
            ssl.init(factory.keyManagers, null, null)
            server.httpsConfigurator = HttpsConfigurator(ssl)
            server.createContext("/") { exchange ->
                exchange.use {
                    val path = it.requestURI.toASCIIString()
                    calls.add(it.requestMethod + " " + path)
                    headers.add(it.requestHeaders)
                    bodies.add(it.requestBody.bufferedReader().readText())
                    val reply = respond(path)
                    val bytes = reply.body.toByteArray()
                    it.responseHeaders.set("Content-Type", "application/json")
                    it.responseHeaders.set("Set-Cookie", "server_cookie=never_send; Path=/")
                    if (reply.code in 300..399) it.responseHeaders.set("Location", "$base/trap")
                    if (reply.code == 503) it.responseHeaders.set("Retry-After", "0")
                    if (reply.code == 401) it.responseHeaders.set("WWW-Authenticate", "Basic realm=\"test\"")
                    try {
                        it.sendResponseHeaders(reply.code, if (reply.chunked) 0L else bytes.size.toLong())
                        val out = it.responseBody
                        if (!reply.slow) out.write(bytes) else for (byte in bytes) {
                            out.write(byte.toInt())
                            out.flush()
                            Thread.sleep(50)
                        }
                    } catch (_: IOException) {
                        // A deadline, redirect or size rejection may close the socket.
                    }
                }
            }
            server.start()
        }
        override fun close() = server.stop(0)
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
}
