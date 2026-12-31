package com.viora.nativeplayer.tv

import com.sun.net.httpserver.HttpServer
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.Job
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitCancellation
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeout
import org.json.JSONObject
import org.junit.After
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Assert.fail
import org.junit.Assume.assumeTrue
import org.junit.Before
import org.junit.Test
import uniffi.viora_engine.EngineException
import uniffi.viora_engine.ReportKind
import uniffi.viora_engine.SegmentType
import uniffi.viora_engine.AggregatedTitle
import uniffi.viora_engine.ServerItem
import uniffi.viora_engine.DanmakuAnime
import uniffi.viora_engine.DanmakuEpisode
import uniffi.viora_engine.danmakuTarget
import uniffi.viora_engine.SubtitleLanguage
import uniffi.viora_engine.SyncSection
import uniffi.viora_engine.segmentConfigDefaults
import uniffi.viora_engine.WebDavConfig
import uniffi.viora_engine.ServerAccount
import uniffi.viora_engine.ServerKind
import uniffi.viora_engine.TmdbCard
import java.io.File
import java.net.InetSocketAddress
import java.nio.file.Files
import java.util.Collections
import java.util.concurrent.CountDownLatch
import java.util.concurrent.Semaphore
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger

/**
 * Runs the TV pages' logic over the real engine (host build) and a synthetic
 * Jellyfin server on 127.0.0.1. No real server or account.
 */
class EngineBrowserTest {
    private val seen: MutableList<String> = Collections.synchronizedList(mutableListOf())
    private lateinit var server: HttpServer
    private lateinit var dir: File
    @Volatile private var cloud: String? = null
    private val video = "VIDEO-BYTES-0123456789"
    @Volatile private var videoSize = 4_200_000_000L
    @Volatile private var refuseStop = false
    private val wallQueries = Collections.synchronizedList(mutableListOf<String>())
    @Volatile private var refusePage = false
    private val playbackRequests = AtomicInteger()
    @Volatile private var stoppedSession: String? = null
    private val stoppedTicks = Collections.synchronizedList(mutableListOf<Long>())

    @Before
    fun start() {
        // Gradle sets this on Linux, where CI runs; there the library must exist.
        val host = System.getProperty("viora.engine.host")
        assumeTrue("engine host library is only wired on Linux", host != null)
        check(File(host!!).isFile) { "Missing $host. Run scripts/native/build-tv-engine.sh first." }
        dir = Files.createTempDirectory("engine-trial").toFile()
        server = HttpServer.create(InetSocketAddress("127.0.0.1", 0), 0)
        server.createContext("/") { exchange ->
            val path = exchange.requestURI.path
            val auth = exchange.requestHeaders.getFirst("Authorization").orEmpty()
            val body = exchange.requestBody.readBytes().toString(Charsets.UTF_8)
            seen += "${exchange.requestMethod} $path"
            val (status, reply) = when {
                path == "/Users/AuthenticateByName" && body.contains("\"Pw\":\"secret-pw\"") ->
                    200 to """{"AccessToken":"tok-123","User":{"Id":"u1"}}"""
                path == "/Users/AuthenticateByName" -> 401 to "{}"
                path == "/latest.json" -> 200 to """{"version":"0.18.0-beta1","prerelease":true,
                    "assets":{"android":{"url":"universal.apk"},"android-arm64-v8a":{"url":"arm64.apk"}}}"""
                path == "/dav/Viora/" && exchange.requestMethod == "MKCOL" -> 201 to ""
                path == "/dav/Viora/config.json" && exchange.requestMethod == "PUT" -> {
                    cloud = body
                    201 to ""
                }
                path.startsWith("/dav") && exchange.requestMethod == "PROPFIND" -> 207 to ""
                path == "/dav/Viora/config.json" && exchange.requestMethod == "GET" ->
                    cloud?.let { 200 to it } ?: (404 to "")
                path == "/dtok/api/v2/match" ->
                    200 to """{"isMatched":true,"matches":[{"episodeId":77,"animeId":7,"animeTitle":"流浪地球","episodeTitle":"电影"}]}"""
                path == "/dtok/api/v2/comment/77" -> 200 to """{"comments":[{"p":"1.5,1,16777215","m":"开场"}]}"""
                path == "/dtok/api/v2/bangumi/8" -> 200 to """{"bangumi":{"episodes":[{"episodeId":78,"episodeTitle":"手选"}]}}"""
                path == "/dtok/api/v2/comment/78" -> 200 to """{"comments":[{"p":"1.5,1,16777215","m":"手选"}]}"""
                path == "/dtok/api/v2/comment/79" -> 503 to "{}"
                path.startsWith("/Videos/m1/stream") -> 200 to video
                path == "/Users/u1/FavoriteItems/m1" || path == "/Users/u1/PlayedItems/m1" -> 200 to "{}"
                path == "/System/Info/Public" -> 200 to """{"ServerName":"loopback","Version":"10.9.0","Id":"srv"}"""
                path == "/search/multi" -> 200 to """{"results":[]}"""
                path.startsWith("/Videos/m1/src1/Subtitles/2/") && exchange.requestURI.query.orEmpty().contains("api_key=tok-123") ->
                    200 to "1\n00:00:00,000 --> 00:00:02,000\n中文"
                !auth.contains("tok-123") -> 401 to "{}"
                path == "/Users/u1/Views" ->
                    200 to """{"Items":[{"Id":"lib1","Name":"电影","CollectionType":"movies"}],"TotalRecordCount":1}"""
                path == "/Users/u1/Items" && exchange.requestURI.query.orEmpty().contains("ParentId=large") -> {
                    val query = exchange.requestURI.query
                    wallQueries += query
                    val start = query.substringAfter("StartIndex=").substringBefore('&').toInt()
                    val rows = (start until start + 100).joinToString(",") { """{"Id":"m$it","Name":"Movie $it","Type":"Movie"}""" }
                    if (refusePage) 503 to "{}"
                    else 200 to """{"Items":[$rows],"TotalRecordCount":1001,"StartIndex":$start}"""
                }
                path == "/Users/u1/Items" && exchange.requestURI.query.orEmpty().contains("ParentId=lib1") ->
                    200 to """{"Items":[
                        {"Id":"m1","Name":"流浪地球","Type":"Movie","ProductionYear":2019,"ProviderIds":{"Tmdb":"900001"},
                         "UserData":{"PlaybackPositionTicks":600000000,"Played":false}},
                        {"Id":"s1","Name":"三体","Type":"Series","ProductionYear":2023}
                    ],"TotalRecordCount":2}"""
                path == "/Users/u1/Items/Latest" ->
                    200 to """[{"Id":"s1","Name":"三体","Type":"Series"}]"""
                path == "/Users/u1/Items/Resume" ->
                    200 to """{"Items":[{"Id":"m1","Name":"流浪地球","Type":"Movie",
                        "UserData":{"PlaybackPositionTicks":600000000,"Played":false}}],"TotalRecordCount":1}"""
                path == "/Users/u1/Items" && exchange.requestURI.query.orEmpty().contains("SearchTerm=地球") ->
                    200 to """{"Items":[{"Id":"m1","Name":"流浪地球","Type":"Movie","ProductionYear":2019}],"TotalRecordCount":1}"""
                path == "/Users/u1/Items" && exchange.requestURI.query.orEmpty().contains("SearchTerm=") ->
                    200 to """{"Items":[],"TotalRecordCount":0}"""
                path == "/Users/u1/Items" && exchange.requestURI.query.orEmpty().contains("Filters=IsPlayed") ->
                    200 to """{"Items":[{"Id":"m1","Name":"流浪地球","Type":"Movie"},
                        {"Id":"m2","Name":"满江红","Type":"Movie","UserData":{"Played":true}}],"TotalRecordCount":2}"""
                path == "/Users/u1/Items" && exchange.requestURI.query.orEmpty().contains("Filters=IsFavorite") ->
                    200 to """{"Items":[{"Id":"s1","Name":"三体","Type":"Series"}],"TotalRecordCount":1}"""
                path == "/Items/m1/PlaybackInfo" ->
                    200 to """{"MediaSources":[
                        {"Id":"src1","Container":"mp4","Protocol":"File","SupportsDirectPlay":true,"Size":$videoSize,
                         "MediaStreams":[{"Type":"Video","Index":0,"Codec":"h264","Width":1920,"Height":1080},
                                         {"Type":"Subtitle","Index":2,"Codec":"srt","Language":"chi","DisplayTitle":"中文","IsExternal":true,"IsDefault":true},
                                         {"Type":"Subtitle","Index":3,"Codec":"PGSSUB","Language":"eng","IsExternal":false}]},
                        {"Id":"src2","Container":"mkv","Protocol":"File","SupportsDirectPlay":true,
                         "MediaStreams":[{"Type":"Video","Index":0,"Codec":"hevc","Width":3840,"Height":2160}]}
                    ],"PlaySessionId":"ps${playbackRequests.incrementAndGet()}"}"""
                path == "/Sessions/Playing/Stopped" -> {
                    val report = JSONObject(body)
                    stoppedSession = report.optString("PlaySessionId")
                    stoppedTicks += report.getLong("PositionTicks")
                    (if (refuseStop) 503 else 204) to ""
                }
                path.startsWith("/Sessions/Playing") -> 204 to ""
                path == "/MediaSegments/m1" ->
                    200 to """{"Items":[{"Type":"Intro","StartTicks":0,"EndTicks":900000000},{"Type":"Outro","StartTicks":64000000000,"EndTicks":72000000000}]}"""
                path == "/Users/u1/Items/m1" && exchange.requestURI.query.orEmpty().contains("Trickplay") ->
                    200 to """{"Id":"m1","Trickplay":{"src1":{"320":{"Width":320,"Height":180,"TileWidth":10,"TileHeight":10,"ThumbnailCount":720,"Interval":10000}}}}"""
                path == "/Videos/m1/Trickplay/320/1.jpg" -> 200 to "SHEET"
                path == "/Items/m1/RemoteSearch/Subtitles/chi" ->
                    200 to """[{"Id":"srt/7","Name":"流浪地球.zh","ProviderName":"Open Subtitles","Format":"srt","DownloadCount":12}]"""
                path == "/Items/m1/RemoteSearch/Subtitles/eng" -> 403 to ""
                path == "/Users/u1/Items/m1" -> 200 to """{"Id":"m1","Name":"流浪地球","Type":"Movie","Chapters":[]}"""
                else -> 404 to "{}"
            }
            val bytes = reply.toByteArray()
            exchange.responseHeaders.add("Content-Type", if (path.startsWith("/Videos/m1/stream")) "video/mp4" else "application/json")
            exchange.sendResponseHeaders(status, if (bytes.isEmpty()) -1 else bytes.size.toLong())
            exchange.responseBody.use { it.write(bytes) }
        }
        server.start()
    }

    @After
    fun stop() {
        if (::server.isInitialized) server.stop(0)
        if (::dir.isInitialized) dir.deleteRecursively()
    }

    private val address get() = "http://127.0.0.1:${server.address.port}"
    private fun browser(name: String = "engine", vault: SecretVault = MemoryVault()) =
        EngineBrowser(File(dir, "$name.sqlite").absolutePath, "0.2.0", "JVM test", vault,
            stablePrefs = File(dir, "FlutterSharedPreferences.xml"))

    private suspend fun EngineBrowser.items() = itemsOf(serverId!!, "lib1")
    private suspend fun EngineBrowser.movie() = sourcesOf(serverId!!, items().first { it.id == "m1" })
    private suspend fun EngineBrowser.awaitReplay() = withTimeout(5_000) {
        work.coroutineContext[Job]!!.children.toList().forEach { it.join() }
    }
    private fun EngineBrowser.saved() = visibleServers().map { saved(it) to passwordOf(it.id) }

    @Test
    fun previewCannotFollowProductionAndCustomUpdatesRespectChannelAndAbi() = runBlocking {
        browser().use { app ->
            assertFalse(app.hasUpdateSource)
            assertTrue(runCatching { app.checkUpdate("arm64-v8a") }.exceptionOrNull() is IllegalArgumentException)
            app.updateManifest = "$address/latest.json"
            assertTrue(app.hasUpdateSource)
            assertNull(app.checkUpdate("arm64-v8a"))
            app.updateBeta = true
            assertEquals("$address/arm64.apk", app.checkUpdate("arm64-v8a")?.downloadUrl)
            assertEquals("$address/universal.apk", app.checkUpdate("armeabi-v7a")?.downloadUrl)
            app.updateManifest = ""
            assertFalse(app.hasUpdateSource)
        }
    }

    @Test
    fun droppingAccountKeepsAnInFlightArgumentAliveButRejectsNewCalls() = runBlocking {
        browser().use { browser ->
            browser.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw")
            val id = browser.serverId!!
            val account = browser.on(id)
            val scope = browser.scopeOf(id)
            account.retainForCall().use { held ->
                // Force logout at the exact boundary between acquiring the account and
                // UniFFI lowering it into a separate native call.
                browser.drop(id)
                assertNull(browser.accountOf(id))
                assertEquals(0, browser.store.replayPlayback(id, scope, held))
                assertEquals(listOf("lib1"), held.libraries().map { it.id })
            }
            assertTrue(runCatching { account.retainForCall().close() }.exceptionOrNull() is IllegalStateException)
        }
    }

    @Test
    fun closeLetsCancelledWorkersFinishUsingStoreBeforeRelease() = runBlocking {
        val browser = browser()
        val expected = browser.store.deviceId()
        val release = CompletableDeferred<Unit>()
        val read = CompletableDeferred<Result<String>>()
        val worker = browser.work.launch(start = CoroutineStart.UNDISPATCHED) {
            try {
                awaitCancellation()
            } finally {
                withContext(NonCancellable) {
                    release.await()
                    read.complete(runCatching { browser.store.deviceId() })
                }
            }
        }
        browser.close()
        release.complete(Unit)
        withTimeout(5_000) {
            assertEquals(expected, read.await().getOrThrow())
            worker.join()
            browser.work.coroutineContext[Job]!!.join()
        }
        assertTrue(browser.store.uniffiIsDestroyed)
    }

    @Test
    fun restartSignsInWithTheSavedSessionThenThePassword() = runBlocking {
        val vault = MemoryVault()
        val id = browser(vault = vault).use {
            it.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw")
            it.serverId!!
        }
        assertEquals("secret-pw", vault.get("pw.$id"))
        seen.clear()
        // Restart: the saved session is restored, no password is sent.
        browser(vault = vault).use { browser ->
            assertTrue(browser.ready())
            assertEquals(listOf("lib1"), browser.librariesOf(id).map { it.id })
        }
        assertEquals(setOf("GET /Users/u1/Views"), seen.toSet())
        // The token expired on the server: fall back to the saved password once.
        vault.put("session.$id", """{"userId":"u1","token":"expired"}""")
        seen.clear()
        browser(vault = vault).use { assertTrue(it.ready()) }
        assertEquals("POST /Users/AuthenticateByName", seen.first { it.startsWith("POST") })
        assertTrue(vault.get("session.$id")!!.contains("tok-123"))
        // Forgetting leaves nothing to resume with.
        browser(vault = vault).use { browser ->
            browser.removeServer(id)
            assertFalse(browser.ready())
            assertEquals(null, vault.get("pw.$id"))
        }
    }

    @Test
    fun danmakuSwitchesSurviveRestartAndDoNotMoveToAnotherSource() {
        val vault = MemoryVault()
        browser(vault = vault).use { app ->
            assertTrue(app.settings.danmaku.useBuiltin)
            assertTrue(app.settings.danmaku.servers.isEmpty())
            assertEquals("127.0.0.1:${server.address.port}", EngineSettings.Danmaku.host("$address/token/path?code=1"))
            for (raw in listOf("", "  ", "///", "ftp://bad", "https://bad host/path"))
                assertTrue(runCatching { app.editDanmaku { replace(0, raw) } }.exceptionOrNull() is FormException)
            assertNull(vault.get("danmaku.servers"))
            vault.put("danmaku.servers", "$address/first\n$address/second")
            assertEquals(listOf("$address/first", "$address/second"), app.settings.danmaku.activeServers)
            app.editDanmaku { copy(useBuiltin = false).switch(1, false) }
            val original = app.settings.danmaku.servers
            app.editDanmaku(original) { replace(0, "") }
            assertNull(app.danmakuConfig())
            assertTrue(runCatching { app.editDanmaku(original) { replace(0, "$address/late") } }.exceptionOrNull() is FormException)
            app.editDanmaku { replace(0, "$address/edited") }
            app.editDanmaku { replace(1, "$address/new") }
        }
        browser(vault = vault).use { app ->
            assertEquals(listOf("$address/edited", "$address/new"), app.settings.danmaku.servers)
            assertEquals(setOf(0), app.settings.danmaku.disabledServers)
            assertEquals(listOf("$address/new"), app.danmakuConfig()!!.servers)
            app.editDanmaku { switch(0, true).replace(2, "$address/third") }
            assertTrue(runCatching { app.editDanmaku { replace(2, "$address/new/") } }.exceptionOrNull() is FormException)
            assertTrue(runCatching { app.editDanmaku { replace(3, "$address/fourth") } }.exceptionOrNull() is FormException)
            assertEquals(listOf("$address/edited", "$address/new", "$address/third"), app.danmakuConfig()!!.servers)
        }
    }

    @Test
    fun danmakuForThePlayingMovieFromTheUsersServer() = runBlocking {
        browser().use { browser ->
            browser.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw")
            browser.settings.danmaku = EngineSettings.Danmaku(true, listOf("$address/dtok/"), false)
            assertEquals(listOf("$address/dtok"), browser.settings.danmaku.servers)
            val version = browser.movie()[0]
            val (report, shift) = browser.danmaku(browser.playback(version))!!
            val track = report.track!!
            assertEquals(uniffi.viora_engine.DanmakuOutcome.READY, report.sources.single().outcome)
            assertEquals(1, report.sources.single().rawCount)
            assertEquals(0, report.sources.single().filteredCount)
            assertEquals(listOf(1_500L to "开场"), track.comments.map { it.timeMs to it.text })
            assertEquals(0L, shift)
            // 时间偏移 is remembered for the title.
            browser.setDanmakuShift(danmakuTarget(version.serverId, version.item), 1_500)
            assertEquals(1_500L, browser.danmaku(browser.playback(version))!!.second)
            val playback = browser.playback(version)
            browser.editDanmaku { switch(0, false) }
            seen.clear()
            assertNull(browser.danmaku(playback))
            assertTrue(browser.danmakuFind(danmakuTarget(version.serverId, version.item), "movie").isEmpty())
            assertTrue(seen.isEmpty())
            browser.editDanmaku { switch(0, true) }
            assertEquals(1_500L, browser.danmaku(playback)!!.second)
            browser.settings.danmaku = EngineSettings.Danmaku(false, listOf("$address/dtok"), false)
            assertEquals(null, browser.danmaku(browser.playback(version)))
        }
    }

    @Test
    fun danmakuRematchAndFailedDownloadsLeaveTheChosenSourceAndShiftAlone() = runBlocking {
        browser().use { app ->
            app.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw")
            val url = "$address/dtok"
            app.settings.danmaku = EngineSettings.Danmaku(true, listOf(url), false)
            val version = app.movie()[0]
            val playback = app.playback(version)
            val target = danmakuTarget(version.serverId, version.item)
            val anime = DanmakuAnime(url, 8, "流浪地球", "电影", 1)
            val episode = DanmakuEpisode(url, 78, "手选", 1)
            assertEquals(78L, app.danmakuPick(anime, episode).episodeId)
            assertEquals(77L, app.danmaku(playback)!!.first.track!!.episodeId)
            app.rememberDanmakuPick(target, anime, episode, 0, 1_500L)
            assertEquals(78L, app.danmaku(playback)!!.first.track!!.episodeId)
            val (fresh, shift) = app.danmaku(playback, rematch = true)!!
            assertEquals(77L, fresh.track!!.episodeId)
            assertEquals(1_500L, shift)
            assertTrue(runCatching { app.danmakuPick(anime, episode.copy(episodeId = 79)) }.exceptionOrNull() is EngineException)
            assertEquals(78L, app.danmaku(playback)!!.first.track!!.episodeId)
        }
    }

    @Test
    fun webDavCarriesTheServerListToAnotherDevice() = runBlocking {
        val dav = WebDavConfig("$address/dav", "Viora/config.json", "", "", "口令")
        browser("tv").use { tv ->
            tv.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw")
            tv.webDavSync.save(dav, auto = false)
            tv.webDavSync.sync()
        }
        val sealed = cloud!!
        assertTrue(sealed.contains("AES-256-GCM"))
        assertFalse("password is encrypted", sealed.contains("secret-pw") || sealed.contains("alice"))
        browser("phone").use { phone ->
            phone.webDavSync.save(dav, auto = false)
            // A device that never synced merges (nothing is lost), like the stable app.
            assertEquals("已合并云端（Android TV · JVM test）的配置并上传：新增服务器 1 台", phone.webDavSync.sync())
            assertTrue(phone.webDavSync.state.applied)
            assertEquals(listOf(EngineBrowser.Saved(ServerKind.JELLYFIN, address, "alice") to "secret-pw"), phone.saved())
            val merged = cloud
            phone.webDavSync.sync()
            assertFalse("unchanged sync must not reset an open form", phone.webDavSync.state.applied)
            assertEquals("nothing new, nothing sent", merged, cloud)
        }
        // 局域网: the TV sends to a third device that has 接收配置 open, with its code.
        browser("tv").use { tv ->
            browser("box").use { box ->
                tv.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw") // each test vault starts empty
                val imported = Collections.synchronizedList(mutableListOf<String>())
                val receiver = box.lanReceive(changed = {}, imported = { imported += it })
                try {
                    val where = "127.0.0.1:${receiver.port()}"
                    val wrong = if (receiver.code() == "1111") "2222" else "1111"
                    val refused = runCatching { tv.lanSend(where, wrong, SyncSection.entries) }.exceptionOrNull()!!
                    assertEquals("配对码不对，请看电视屏幕上的 4 位数字", EngineBrowser.lanMessage(refused))
                    assertEquals("新增服务器 1 台、WebDAV 同步", tv.lanSend(where, receiver.code(), SyncSection.entries))
                    assertEquals(listOf("来自Android TV · JVM test：新增服务器 1 台、WebDAV 同步"), imported.toList())
                    assertEquals(listOf(EngineBrowser.Saved(ServerKind.JELLYFIN, address, "alice") to "secret-pw"), box.saved())
                } finally {
                    receiver.stop()
                }
            }
        }
    }

    @Test
    fun settingsKeepSecretsInTheVaultAndKidsModeFiltersLists() = runBlocking {
        val vault = MemoryVault()
        browser(vault = vault).use { browser ->
            val settings = browser.settings
            settings.tmdb = EngineSettings.Tmdb(" tmdb-key ", true)
            settings.proxyBase = "https://proxy.example/p/"
            settings.saveRatings(settings.ratings().map { if (it.id == "omdb") it.copy(apiKey = "abcd1234") else it })
            assertEquals("tmdb-key", vault.get("tmdb.apiKey"))
            assertEquals("abcd1234", vault.get("ratings.omdb"))
            assertEquals(EngineSettings.Tmdb("tmdb-key", true), settings.tmdb)
            assertEquals("https://proxy.example/p/", settings.proxyBase)
            // 片头片尾: PublicMetaDB first with a key, IntroDB off, through the proxy.
            val segments = settings.segments()
            assertEquals(listOf("theintrodb", "introdb", "publicmetadb"), segments.sources.map { it.id })
            settings.saveSegments(segments.copy(
                sources = listOf(
                    segments.sources[2].copy(enabled = true, apiKey = " pmdb-key "),
                    segments.sources[0],
                    segments.sources[1].copy(enabled = false),
                ),
                chapterNames = false, useProxy = true,
            ))
            assertEquals("pmdb-key", vault.get("segments.publicmetadb"))
            val lookup = settings.segmentConfig()
            assertEquals(listOf("publicmetadb", "theintrodb", "introdb"), lookup.providers.map { it.id })
            assertEquals(listOf(true, true, false), lookup.providers.map { it.enabled })
            assertEquals("pmdb-key", lookup.providers[0].apiKey)
            assertTrue(lookup.providers[0].baseUrl.startsWith("https://proxy.example/p/https/publicmetadb.com"))
            assertFalse(lookup.chapterNames)
            assertTrue(settings.segments().useProxy)

            browser.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw")
            val networkOnly = browser.payload(listOf(SyncSection.NETWORK))
            assertTrue(networkOnly.contains("proxy.example"))
            for (secret in listOf("secret-pw", "alice", "tmdb-key", "pmdb-key", "abcd1234")) {
                assertFalse("unselected section was sent", networkOnly.contains(secret))
            }
            try {
                settings.enableParental(12, "1234", blockUnrated = true)
                assertEquals(emptyList<String>(), browser.items().map { it.id }) // neither title is rated
                assertFalse(settings.disableParental("0000"))
                assertTrue(settings.disableParental("1234"))
                assertEquals(listOf("m1", "s1"), browser.items().map { it.id })
            } finally {
                settings.disableParental("1234")
            }
        }
        for (file in dir.listFiles().orEmpty()) {
            for (secret in listOf("tmdb-key", "abcd1234", "pmdb-key")) {
                assertFalse("$secret in ${file.name}", file.readBytes().containsSlice(secret.toByteArray()))
            }
        }
    }

    @Test
    fun downloadFinishesAndPlaysLocallyWithReports() = runBlocking {
        // The stream is a small real payload; only the caption test uses the synthetic 4.2 GB size.
        videoSize = video.toByteArray().size.toLong()
        browser().use { browser ->
            browser.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw")
            val version = browser.movie()[0]
            val target = File(dir, "downloads")
            val old = Any()
            val next = Any()
            browser.setDownloadPlayer(old, true) { target }
            browser.awaitReplay()
            val missing = version.source.streams.single { it.index == 2 }.copy(index = 99)
            val reordered = version.copy(source = version.source.copy(streams = version.source.streams.reversed() + missing))
            val savedIndex = reordered.source.streams.indexOfFirst { it.index == 2 }.toUInt()
            browser.settings.danmaku = EngineSettings.Danmaku(false, emptyList(), false)
            browser.toggleDownload(reordered, target, uniffi.viora_engine.DownloadSelection(reordered.source.streams.lastIndex.toUInt(), savedIndex, true))
            assertTrue(browser.downloads(target).waitingForPlayback())
            browser.setDownloadPlayer(next, true) { target }
            browser.setDownloadPlayer(old, false) { target }
            browser.awaitReplay()
            assertTrue(browser.downloads(target).waitingForPlayback())
            browser.setDownloadPlayer(next, false) { target }
            browser.awaitReplay()
            assertFalse(browser.downloads(target).waitingForPlayback())
            var entry = browser.downloads(target).entries().single()
            val deadline = System.currentTimeMillis() + 10_000
            while ((entry.state != uniffi.viora_engine.DownloadState.DONE ||
                    entry.attachments.any { it.state == uniffi.viora_engine.AttachmentState.PENDING }) &&
                System.currentTimeMillis() < deadline) {
                kotlinx.coroutines.delay(50)
                entry = browser.downloads(target).entries().single()
            }
            assertEquals(entry.error, uniffi.viora_engine.DownloadState.DONE, entry.state)
            val stale = entry.copy(state = uniffi.viora_engine.DownloadState.DOWNLOADING, progressSeq = 7uL, received = 15)
            val restarted = stale.withProgress(entry.id, entry.addedMs, 9uL, 4, 22)!!
            assertEquals(4L, restarted.received)
            assertNull(restarted.withProgress(entry.id, entry.addedMs, 8uL, 20, 22))
            assertNull(entry.withProgress(entry.id, entry.addedMs, 9uL, 4, 22))
            assertNull(stale.withProgress(entry.id, entry.addedMs - 1, 10uL, 16, 22))
            assertTrue(runCatching { browser.removeDownload(stale, target) }.exceptionOrNull() is FormException)
            assertTrue(runCatching { browser.removeDownload(entry.copy(addedMs = entry.addedMs - 1), target) }.exceptionOrNull() is FormException)
            assertEquals("VIDEO-BYTES-0123456789", File(entry.path).readText())
            assertEquals(entry.id, browser.downloadOf(version, target)?.id)
            val failed = entry.attachments.single { it.role == uniffi.viora_engine.AttachmentRole.PRIMARY }
            assertTrue(entry.canRetryAttachments)
            browser.settings.danmaku = EngineSettings.Danmaku(false, listOf("$address/dtok/"), false)
            val unavailable = server.createContext("/Items/m1/PlaybackInfo") { exchange ->
                exchange.sendResponseHeaders(400, -1)
                exchange.close()
            }
            try { browser.saveAttachments(entry, target, null) } finally { server.removeContext(unavailable) }
            entry = kotlinx.coroutines.withTimeout(10_000) {
                var updated = browser.downloads(target).entries().single()
                while (updated.attachments.any { it.state == uniffi.viora_engine.AttachmentState.PENDING }) {
                    kotlinx.coroutines.delay(50)
                    updated = browser.downloads(target).entries().single()
                }
                updated
            }
            assertTrue(entry.attachments.contains(failed))
            browser.settings.danmaku = EngineSettings.Danmaku(false, emptyList(), false)
            seen.clear()
            val offline = browser.playback(version)
            assertEquals(entry.id, offline.downloadId)
            assertNull(browser.danmaku(offline))
            assertEquals("开场", browser.danmaku(offline, manual = true)!!.first.track!!.comments.single().text)
            assertTrue(seen.none { it.contains("/dtok/") })
            val second = offline.subtitles.single()
            assertFalse(second.isDefault)
            val sidecar = File(java.net.URI(second.url))
            assertTrue(sidecar.readText().contains("中文"))
            assertTrue(seen.none { it.contains("PlaybackInfo") })
            assertEquals(0L, browser.playback(version, 0).startMs)
            browser.settings.enableParental(12, "1234", blockUnrated = true)
            try {
                assertTrue(browser.downloadsShown(target).isEmpty())
                assertTrue(runCatching { browser.openPlayback(offline) }.exceptionOrNull() is FormException)
            } finally {
                browser.settings.disableParental("1234")
            }
            assertTrue(offline.url.startsWith("file:"))
            assertTrue(runCatching { browser.resumeDownload(entry.copy(account = "different"), target) }.exceptionOrNull() is FormException)
            seen.clear()
            browser.openPlayback(offline).use { run ->
                assertTrue(run.record(ReportKind.START, 0, false, false))
                assertTrue(run.record(ReportKind.PROGRESS, 12_345, true, false))
                assertEquals(12_345L, browser.downloads(target).entries().single().positionMs)
                assertTrue(run.record(ReportKind.STOPPED, 15_000, false, true))
                run.flush()
                val finished = browser.downloads(target).entries().single()
                assertTrue(finished.played)
                assertEquals(0L, finished.positionMs)
            }
            assertTrue(seen.any { it.contains("Sessions/Playing/Stopped") })
            assertEquals(entry.id, browser.playableDownload(entry.id, target).id)
            try {
                browser.settings.enableParental(12, "1234", blockUnrated = true)
                assertTrue(browser.downloadsShown(target).isEmpty())
                assertTrue(runCatching { browser.playableDownload(entry.id, target) }.exceptionOrNull() is FormException)
                assertTrue(runCatching { browser.openPlayback(offline).close() }.exceptionOrNull() is FormException)
            } finally {
                browser.settings.disableParental("1234")
            }
            File(entry.path).writeText("truncated")
            val truncated = runCatching { browser.playableDownload(entry.id, target) }.exceptionOrNull()
            assertTrue(truncated is FormException && truncated.message!!.contains("不完整"))
            browser.drop(entry.serverId)
            val record = browser.record(entry.serverId)!!
            browser.store.saveServer(record.copy(username = "new-user"))
            assertTrue(browser.downloadsShown(target).isEmpty())
            assertTrue(runCatching { browser.openPlayback(offline) }.exceptionOrNull() is FormException)
            assertTrue(runCatching { browser.currentDownload(entry.id, target) }.exceptionOrNull() is FormException)
            browser.store.saveServer(record)
            assertEquals(entry.id, browser.currentDownload(entry.id, target).id)
            browser.removeDownload(entry, target)
            assertFalse(File(entry.path).exists())
            assertFalse(sidecar.exists())
        }
    }

    @Test
    fun linesAreMeasuredAndAPickIsUsedNextTime() = runBlocking {
        browser().use { browser ->
            browser.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw")
            val id = browser.serverId!!
            val line = browser.probe(id)!!.lines.single()
            assertTrue("loopback line is reachable", line.latencyMs != null)
            browser.useLine(id, line.id)
            assertEquals(line.id, browser.record(id)!!.activeLineId)
            assertEquals(address, browser.lastServer()!!.address)
            browser.useLine(id, null)
            assertEquals(listOf("lib1"), browser.librariesOf(id).map { it.id })
        }
    }

    /** A second Jellyfin with one title the first server doesn't have. */
    private fun secondServer(beforeItems: () -> Unit = {}): HttpServer = HttpServer.create(InetSocketAddress("127.0.0.1", 0), 0).apply {
        createContext("/") { exchange ->
            val path = exchange.requestURI.path
            val auth = exchange.requestHeaders.getFirst("Authorization").orEmpty()
            val body = exchange.requestBody.readBytes().toString(Charsets.UTF_8)
            val query = exchange.requestURI.query.orEmpty()
            if (path.startsWith("/Users/u2/Items")) beforeItems()
            val (status, reply) = when {
                path == "/Users/AuthenticateByName" && body.contains("\"Pw\":\"other-pw\"") ->
                    200 to """{"AccessToken":"tok-b","User":{"Id":"u2"}}"""
                path == "/Users/AuthenticateByName" -> 401 to "{}"
                !auth.contains("tok-b") -> 401 to "{}"
                path == "/Users/u2/Views" ->
                    200 to """{"Items":[{"Id":"libB","Name":"纪录片","CollectionType":"movies"}],"TotalRecordCount":1}"""
                path == "/Users/u2/Items/Resume" ->
                    200 to """{"Items":[{"Id":"b1","Name":"地球脉动","Type":"Movie","UserData":{"PlaybackPositionTicks":300000000}}],"TotalRecordCount":1}"""
                path == "/Users/u2/Items" && query.contains("Filters=IsPlayed") ->
                    200 to """{"Items":[],"TotalRecordCount":0}"""
                path == "/Users/u2/Items" && query.contains("SearchTerm=offline") -> 503 to "{}"
                path == "/Users/u2/Items" && query.contains("SearchTerm=") ->
                    if (query.contains("SearchTerm=脉动") || query.contains("SearchTerm=地球")) 200 to """{"Items":[{"Id":"b1","Name":"地球脉动","Type":"Movie","ProductionYear":2006}],"TotalRecordCount":1}"""
                    else 200 to """{"Items":[],"TotalRecordCount":0}"""
                // The library read and the incremental index read get the same two titles.
                path == "/Users/u2/Items" ->
                    200 to """{"Items":[{"Id":"b1","Name":"地球脉动","Type":"Movie","ProductionYear":2006,"ImageTags":{"Primary":"tb"}},
                        {"Id":"b2","Name":"流浪地球","Type":"Movie","ProductionYear":2019,"ProviderIds":{"Tmdb":"900001"}}],"TotalRecordCount":2}"""
                path == "/Items/b2/PlaybackInfo" ->
                    200 to """{"MediaSources":[{"Id":"other","Container":"mkv","Protocol":"File","SupportsDirectPlay":true,
                        "MediaStreams":[{"Type":"Video","Index":0,"Codec":"h264","Width":1280,"Height":720}]}],"PlaySessionId":"ps2"}"""
                else -> 404 to "{}"
            }
            val bytes = reply.toByteArray()
            exchange.responseHeaders.add("Content-Type", "application/json")
            exchange.sendResponseHeaders(status, if (bytes.isEmpty()) -1 else bytes.size.toLong())
            exchange.responseBody.use { it.write(bytes) }
        }
        start()
    }

    /** Put the blocked server first regardless of which one was last opened. */
    private suspend fun slowFirst(check: suspend CoroutineScope.(EngineBrowser, CountDownLatch) -> Unit) {
        val gate = CountDownLatch(1)
        val other = secondServer { gate.await(10, TimeUnit.SECONDS) }
        try {
            browser().use { browser ->
                browser.settings.tmdb = EngineSettings.Tmdb("local", false, address)
                browser.signIn(ServerKind.JELLYFIN, "http://127.0.0.1:${other.address.port}", "bob", "other-pw")
                val slow = browser.serverId!!
                browser.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw")
                browser.move(slow, -1)
                assertEquals(slow, browser.visibleServers().first().id)
                coroutineScope { check(browser, gate) }
            }
        } finally {
            gate.countDown()
            other.stop(0)
        }
    }

    @Test
    fun automaticIndexSyncIsSharedOnlyWhileTheSameAccountIsActive() = runBlocking {
        val requests = Channel<Unit>(Channel.UNLIMITED)
        val replies = Semaphore(0)
        val slow = secondServer {
            requests.trySend(Unit)
            replies.tryAcquire(10, TimeUnit.SECONDS)
        }
        val freshReads = AtomicInteger()
        val fresh = secondServer { freshReads.incrementAndGet() }
        try {
            browser().use { browser ->
                browser.signIn(ServerKind.JELLYFIN, "http://127.0.0.1:${slow.address.port}", "bob", "other-pw")
                val id = browser.serverId!!
                val home = launch { browser.ensureIndex(id) }
                withTimeout(3_000) { requests.receive() }
                val search = async(start = CoroutineStart.UNDISPATCHED) { browser.ensureIndex(id) }
                home.cancel()
                replies.release()
                withTimeout(3_000) { search.await() }
                assertTrue(home.isCancelled)
                assertTrue("a duplicate sync reached the server", requests.tryReceive().isFailure)
                assertEquals(2u, browser.store.indexCount(id))

                // A completed job must not mask an invalidated index. Reconnecting the
                // same user on a new line must not wait for the old line's response.
                browser.store.bindIndexAccounts(emptyMap())
                val stale = async { runCatching { browser.ensureIndex(id) }.exceptionOrNull() }
                withTimeout(3_000) { requests.receive() }
                val next = ServerAccount(ServerKind.JELLYFIN, "http://127.0.0.1:${fresh.address.port}", "bob", browser.identity)
                next.restore("u2", "tok-b")
                browser.take(id, next, "u2")
                withTimeout(3_000) { browser.ensureIndex(id) }
                assertEquals(1, freshReads.get())
                replies.release()
                assertTrue(stale.await() is FormException)
                browser.syncAgain(id)
                assertEquals(2, freshReads.get())
            }
        } finally {
            replies.release(2)
            slow.stop(0)
            fresh.stop(0)
        }
    }

    @Test
    fun historyPublishesFastServerBeforeBlockedFirstServer() = runBlocking {
        slowFirst { browser, gate ->
            val early = CompletableDeferred<List<String>>()
            val result = async { browser.continueWatching { rows -> early.complete(rows.map { it.item.id }) } }
            val partial = CompletableDeferred<Unit>()
            val cancelled = launch {
                browser.history { partial.complete(Unit) }
                fail("a cancelled page consumed the final feed")
            }
            try {
                assertEquals(listOf("m1", "m2"), withTimeout(3_000) { early.await() })
                withTimeout(3_000) { partial.await() }
                assertFalse(result.isCompleted)
            } finally {
                cancelled.cancel()
                gate.countDown()
            }
            // Equal timestamps still use configured order, not completion order.
            assertEquals(listOf("b1", "m1", "m2"), result.await().map { it.item.id })
            cancelled.join()
            assertTrue(cancelled.isCancelled)
        }
    }

    @Test
    fun recentlyAddedShowsNewIndexWhileAnotherServerIsBlocked() = runBlocking {
        slowFirst { browser, gate ->
            val early = CompletableDeferred<Set<String>>()
            val result = async { browser.recentlyAdded { rows -> early.complete(rows.map { it.serverId }.toSet()) } }
            try {
                assertEquals(setOf(browser.serverId!!), withTimeout(3_000) { early.await() })
                assertFalse(result.isCompleted)
            } finally {
                gate.countDown()
            }
            assertEquals(browser.visibleServers().map { it.id }.toSet(), result.await().map { it.serverId }.toSet())
        }
    }

    @Test
    fun aSyncFinishingDuringFirstPaintIsNotLost() = runBlocking {
        val other = secondServer()
        try {
            for (search in listOf(false, true)) browser("overlap-$search").use { browser ->
                browser.settings.tmdb = EngineSettings.Tmdb("local", false, address)
                browser.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw")
                val first = browser.serverId!!
                browser.syncAgain(first)
                browser.signIn(ServerKind.JELLYFIN, "http://127.0.0.1:${other.address.port}", "bob", "other-pw")
                val second = browser.serverId!!
                var synced = false
                suspend fun finishOtherPage(ids: Set<String>) {
                    if (synced) return
                    assertEquals(setOf(first), ids)
                    browser.ensureIndex(second)
                    synced = true
                }
                val final = if (search) {
                    // Neither live server matches this prefix. Only the new index can add a copy.
                    browser.search("流浪") { rows -> finishOtherPage(rows.single().copies.map { it.serverId }.toSet()) }
                        .first.single().copies
                } else {
                    browser.recentlyAdded { rows -> finishOtherPage(rows.map { it.serverId }.toSet()) }
                }
                assertTrue(synced)
                assertEquals(setOf(first, second), final.map { it.serverId }.toSet())
            }
        } finally {
            other.stop(0)
        }
    }

    @Test
    fun detailSearchesByOriginalTitleWithoutAnIndexAndHonorsAggregation() = runBlocking {
        browser().use { browser ->
            browser.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw")
            val server = browser.serverId!!
            val card = TmdbCard(900001L, false, "流浪地球", "地球", "", null, 2020, null, null, null, emptyList(), emptyList())
            browser.setIndexed(server, false)
            val live = browser.copiesOf(null, false, "900001", null, card)
            assertEquals(listOf("m1"), live.map { it.item.id })
            browser.setAggregate(server, false)
            seen.clear()
            assertTrue(browser.copiesOf(null, false, "900001", null, card).isEmpty())
            assertTrue(seen.isEmpty())
            browser.setAggregate(server, true)
            browser.setIndexed(server, true)
            var early = false
            val merged = browser.copiesOf(null, false, "900001", null, card) { early = it.single().item.id == "m1" }
            assertTrue(early)
            assertEquals(listOf("m1"), merged.map { it.item.id })
        }
    }

    @Test
    fun wallRetriesTheSameOffsetAndOnlyRequeriesLargeLibrariesOnSort() = runBlocking {
        browser().use { browser ->
            val library = browser.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw").single()
            val small = LibraryWallData(browser, browser.serverId!!, library) { it.item.id }
            small.load(0)
            val requests = seen.size
            small.reset()
            small.load(1)
            assertEquals(requests, seen.size)
            assertNull(small.next)
            val wall = LibraryWallData(browser, browser.serverId!!, library.copy(id = "large")) { it.item.id }
            wall.load(0)
            assertEquals(100, wall.cards.size)
            assertEquals(1001, wall.total)
            assertTrue(wallQueries.single().contains("Limit=100"))
            refusePage = true
            assertTrue(runCatching { wall.load(0) }.isFailure)
            assertEquals(100, wall.next)
            refusePage = false
            wall.load(0)
            assertEquals(200, wall.cards.size)
            assertTrue(wallQueries.last().contains("StartIndex=100"))
            wall.reset()
            wall.load(3)
            assertEquals(100, wall.cards.size)
            assertTrue(wallQueries.last().contains("StartIndex=0"))
            assertTrue(wallQueries.last().contains("SortBy=CommunityRating,SortName"))
        }
    }

    @Test
    fun searchPublishesFastMatchesWithoutDuplicateOrStaleReplies() = runBlocking {
        slowFirst { browser, gate ->
            // No index hits, so the only early result must be the faster live search.
            browser.visibleServers().forEach { browser.setIndexed(it.id, false) }
            val early = CompletableDeferred<Unit>()
            val updates = mutableListOf<List<String>>()
            val result = async {
                browser.search("地球") { titles ->
                    updates += titles.map { it.copies.first().item.id }
                    early.complete(Unit)
                }
            }
            try {
                withTimeout(3_000) { early.await() }
                assertFalse(result.isCompleted)
                // The second search has the same title from the index. Removing the
                // account while both wait must invalidate both kinds of early answers.
                val fast = browser.serverId!!
                browser.setIndexed(fast, true)
                val local = CompletableDeferred<Unit>()
                val indexed = async { browser.search("流浪") { local.complete(Unit) } }
                withTimeout(3_000) { local.await() }
                browser.removeServer(fast)
                gate.countDown()
                assertTrue(indexed.await().first.isEmpty())
            } finally {
                gate.countDown()
            }
            assertEquals(listOf("b1"), result.await().first.map { it.copies.first().item.id })
            assertEquals(listOf(listOf("m1")), updates)
        }
    }

    @Test
    fun recentSearchesStayWithTheirAccountsAndProfile() = runBlocking {
        browser().use { browser ->
            browser.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw")
            val id = browser.serverId!!
            browser.store.setSetting("search.recent", """["legacy"]""")
            assertTrue(browser.recentSearches().isEmpty())
            browser.rememberSearch("Film")
            browser.rememberSearch("series")
            browser.rememberSearch("film")
            browser.forgetSearches("series")
            assertEquals(listOf("film"), browser.recentSearches())
            browser.settings.enableParental(12, "1234", false)
            try {
                assertTrue(browser.recentSearches().isEmpty())
                browser.rememberSearch("kids")
                browser.forgetSearches()
            } finally { browser.settings.disableParental("1234") }
            assertEquals(listOf("film"), browser.recentSearches())
            browser.drop(id)
            browser.store.saveServer(browser.record(id)!!.copy(username = "another"))
            assertTrue(browser.recentSearches().isEmpty())
            assertEquals("""["legacy"]""", browser.store.setting("search.recent"))
        }
    }

    @Test
    fun oneLetterSearchStaysLocalAndRejectsChangedAccounts() = runBlocking {
        browser().use { browser ->
            browser.settings.tmdb = EngineSettings.Tmdb("local", false, address)
            browser.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw")
            val id = browser.serverId!!
            browser.syncAgain(id)
            browser.drop(id)
            seen.clear()
            assertEquals("m1", browser.search(" 流 ") { fail("single character returned twice") }.first.single().copies.single().item.id)
            assertTrue(browser.search("🍿").first.isEmpty())
            val record = browser.record(id)!!
            browser.store.saveServer(record.copy(username = "new-user"))
            assertTrue(browser.search("流").first.isEmpty())
            assertNull(browser.accountOf(id))
            assertTrue("unexpected network calls: $seen", seen.isEmpty())
        }
    }

    @Test
    fun syncedUserAloneCannotShowTitlesOrReviveARemovedLogin() = runBlocking {
        browser().use { browser ->
            browser.settings.tmdb = EngineSettings.Tmdb("local", false, address)
            browser.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw")
            val id = browser.serverId!!
            browser.syncAgain(id)
            browser.store.saveServer(browser.record(id)!!.copy(userId = "u1"))
            browser.drop(id)
            browser.forgetSession(id)
            browser.keepPassword(id, null)
            seen.clear()
            assertTrue(browser.search("流").first.isEmpty())
            assertTrue(browser.search("流浪") { fail("signed-out search leaked a local hit") }.first.isEmpty())
            assertTrue(browser.recentlyAdded { fail("signed-out home leaked a local hit") }.isEmpty())
            assertEquals(2u, browser.store.indexCount(id))
            assertTrue("Requests for signed-out users: $seen", seen.isEmpty())

            val started = CompletableDeferred<Unit>()
            val release = CountDownLatch(1)
            server.createContext("/Users/AuthenticateByName") { exchange ->
                exchange.requestBody.readBytes()
                started.complete(Unit)
                release.await(5, TimeUnit.SECONDS)
                val bytes = """{"AccessToken":"late","User":{"Id":"u1"}}""".toByteArray()
                exchange.sendResponseHeaders(200, bytes.size.toLong())
                exchange.responseBody.use { it.write(bytes) }
            }
            browser.keepPassword(id, "secret-pw")
            val login = async { browser.open(id) }
            try {
                withTimeout(3_000) { started.await() }
                browser.removeServer(id)
            } finally {
                release.countDown()
            }
            assertNull(login.await())
            assertNull(browser.savedSession(id))
        }
    }

    @Test
    fun aFailedSessionReadDoesNotPoisonAllFutureOpens() = runBlocking {
        var reject = false
        val memory = MemoryVault()
        val vault = object : SecretVault by memory {
            override fun read(key: String): String? {
                if (reject && key.startsWith(EngineBrowser.SESSION)) throw IllegalStateException("vault unavailable")
                return memory.get(key)
            }
        }
        browser(vault = vault).use { browser ->
            browser.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw")
            val id = browser.serverId!!
            browser.drop(id)
            reject = true
            assertTrue(runCatching { browser.open(id) }.exceptionOrNull() is IllegalStateException)
            reject = false
            assertEquals(listOf("lib1"), browser.librariesOf(id).map { it.id })
        }
    }

    @Test
    fun reconnectInvalidatesInFlightLoginsEvenWhenNoServerHasOpenedYet() = runBlocking {
        browser().use { browser ->
            browser.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw")
            val id = browser.serverId!!
            browser.drop(id)
            val started = CompletableDeferred<Unit>()
            val release = CountDownLatch(1)
            val blocked = server.createContext("/Users/u1/Views") { exchange ->
                started.complete(Unit)
                release.await(5, TimeUnit.SECONDS)
                val bytes = """{"Items":[],"TotalRecordCount":0}""".toByteArray()
                exchange.sendResponseHeaders(200, bytes.size.toLong())
                exchange.responseBody.use { it.write(bytes) }
            }
            val waits = List(8) { async(start = CoroutineStart.UNDISPATCHED) { browser.open(id) } }
            try {
                withTimeout(3_000) { started.await() }
                browser.reconnect()
            } finally {
                release.countDown()
            }
            waits.forEach { assertNull(it.await()) }
            assertNull(browser.accountOf(id))
            server.removeContext(blocked)
            assertEquals(listOf("lib1"), browser.librariesOf(id).map { it.id })
        }
    }

    @Test
    fun delayedEditCannotResurrectARemovedServerOrOverwriteANewerConfiguration() = runBlocking {
        for (delete in listOf(true, false)) {
            val vault = MemoryVault()
            browser("edit-$delete", vault).use { browser ->
                browser.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw")
                val id = browser.serverId!!
                val original = browser.savedSession(id)
                val draft = browser.draft(id).copy(username = "replacement", password = "changed", name = "edited")
                val login = CompletableDeferred<Unit>()
                val release = CountDownLatch(1)
                val delayed = server.createContext("/Users/AuthenticateByName") { exchange ->
                    login.complete(Unit)
                    release.await(5, TimeUnit.SECONDS)
                    val bytes = """{"AccessToken":"new-session","User":{"Id":"replacement"}}""".toByteArray()
                    exchange.sendResponseHeaders(200, bytes.size.toLong())
                    exchange.responseBody.use { it.write(bytes) }
                }
                val pending = async { runCatching { browser.saveServer(draft) }.exceptionOrNull() }
                try {
                    withTimeout(3_000) { login.await() }
                    if (delete) browser.removeServer(id) else browser.setAggregate(id, false)
                } finally {
                    release.countDown()
                }
                val error = pending.await()
                server.removeContext(delayed)
                assertTrue("Late save must be rejected, got $error", error is FormException)
                if (delete) {
                    assertNull(browser.record(id))
                    assertNull(browser.accountOf(id))
                    assertTrue(vault.keys().none { it.endsWith(id) })
                    assertTrue(runCatching { browser.saveServer(draft) }.exceptionOrNull() is FormException)
                    assertTrue(browser.visibleServers().isEmpty())
                } else {
                    assertFalse(browser.record(id)!!.aggregate)
                    assertEquals("alice", browser.record(id)!!.username)
                    assertEquals(original, browser.savedSession(id))
                    assertEquals("secret-pw", browser.passwordOf(id))
                }
            }
        }
    }

    @Test
    fun failedServerCredentialWriteLeavesRecordAndConnectionUntouched() = runBlocking {
        val memory = MemoryVault()
        var locked = false
        val vault = object : SecretVault by memory {
            override fun putAll(values: Map<String, String?>) {
                if (locked) throw FormException("locked")
                memory.putAll(values)
            }
            override fun put(key: String, value: String?) = putAll(mapOf(key to value))
        }
        browser(vault = vault).use { browser ->
            browser.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw")
            val id = browser.serverId!!
            val before = browser.record(id)
            val account = browser.accountOf(id)
            val credentials = memory.keys().associateWith(memory::read)
            val draft = browser.draft(id).copy(name = "just edited")
            locked = true
            assertTrue(runCatching { browser.saveServer(draft) }.exceptionOrNull() is FormException)
            assertEquals(before, browser.record(id))
            assertTrue(browser.accountOf(id) === account)
            assertTrue(runCatching { browser.removeServer(id) }.exceptionOrNull() is FormException)
            assertEquals(before, browser.record(id))
            assertTrue(browser.accountOf(id) === account)
            assertEquals(credentials, memory.keys().associateWith(memory::read))
            locked = false
            assertEquals(draft.name, browser.saveServer(draft).name)
        }
    }

    @Test
    fun cancellingServerNameLookupAfterLoginKeepsTheOldSession() = runBlocking {
        browser().use { browser ->
            browser.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw")
            val id = browser.serverId!!
            val original = browser.savedSession(id)
            val draft = browser.draft(id).copy(username = "replacement", password = "changed", name = "")
            val lookup = CompletableDeferred<Unit>()
            val release = CountDownLatch(1)
            val loggedIn = CountDownLatch(1)
            server.createContext("/Users/AuthenticateByName") { exchange ->
                loggedIn.countDown()
                val bytes = """{"AccessToken":"new-session","User":{"Id":"replacement"}}""".toByteArray()
                exchange.sendResponseHeaders(200, bytes.size.toLong())
                exchange.responseBody.use { it.write(bytes) }
            }
            server.createContext("/System/Info/Public") { exchange ->
                if (loggedIn.count == 0L) {
                    lookup.complete(Unit)
                    release.await(5, TimeUnit.SECONDS)
                }
                val bytes = """{"ServerName":"loopback","Version":"10.9.0","Id":"srv"}""".toByteArray()
                exchange.sendResponseHeaders(200, bytes.size.toLong())
                exchange.responseBody.use { it.write(bytes) }
            }
            val saving = launch { browser.saveServer(draft) }
            try {
                withTimeout(3_000) { lookup.await() }
                saving.cancel()
            } finally { release.countDown() }
            saving.join()
            assertEquals(original, browser.savedSession(id))
            assertEquals("alice", browser.record(id)!!.username)
        }
    }

    @Test
    fun failoverKeepsAColdPeersReplyWhileTheMainServersIndexAndPlaybackAreBlocked() = runBlocking {
        val other = secondServer()
        val release = CountDownLatch(1)
        val blocked = CountDownLatch(1)
        try {
            browser().use { browser ->
                browser.signIn(ServerKind.JELLYFIN, "http://127.0.0.1:${other.address.port}", "bob", "other-pw")
                val second = browser.serverId!!
                browser.drop(second)
                browser.forgetSession(second) // No local owner or index until a password login succeeds.
                browser.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw")
                val home = ServerItem(browser.serverId!!, browser.items().first { it.id == "m1" })
                for (path in listOf("/Users/u1/Items", "/Items/m1/PlaybackInfo")) server.createContext(path) { exchange ->
                    blocked.countDown()
                    release.await(8, TimeUnit.SECONDS)
                    exchange.close()
                }
                val choices = withTimeout(4_000) { browser.sourcesEverywhere(home, budgetMs = 1_000) }
                assertEquals(0L, blocked.count)
                assertEquals(listOf(second to "other"), choices.map { it.serverId to it.source.id })
            }
        } finally {
            release.countDown()
            other.stop(0)
        }
    }

    @Test
    fun queueFillsTheMissingEpisodeUsingTheOtherSeriesAndOwner() = runBlocking {
        val other = secondServer()
        fun HttpServer.reply(path: String, body: String) {
            createContext(path) { exchange ->
                val bytes = body.toByteArray()
                exchange.sendResponseHeaders(200, bytes.size.toLong())
                exchange.responseBody.use { it.write(bytes) }
            }
        }
        fun series(id: String) = """{"Id":"$id","Type":"Series","Name":"三体","ProviderIds":{"Tmdb":"12345"}}"""
        fun episode(id: String, parent: String, n: Int, season: Int = 1) = """{"Id":"$id","Type":"Episode","Name":"第${n}集","SeriesId":"$parent","ParentIndexNumber":$season,"IndexNumber":$n}"""
        try {
            server.reply("/Users/u1/Items/s1", series("s1"))
            server.reply("/Shows/s1/Episodes", """{"Items":[${episode("e1", "s1", 1)},${episode("e3", "s1", 3)}],"TotalRecordCount":2}""")
            other.reply("/Users/u2/Items", """{"Items":[${series("peer")}],"TotalRecordCount":1}""")
            // The colliding item ID must resolve to the second account and its series.
            other.reply("/Shows/peer/Episodes", """{"Items":[${episode("e1", "peer", 2)}],"TotalRecordCount":1}""")
            browser().use { browser ->
                browser.signIn(ServerKind.JELLYFIN, "http://127.0.0.1:${other.address.port}", "bob", "other-pw")
                val second = browser.serverId!!
                browser.setIndexed(second, false)
                browser.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw")
                val first = browser.serverId!!
                val base = browser.sourcesOf(first, browser.items().first { it.id == "m1" }).first()
                val now = base.copy(item = browser.on(first).episodes("s1", null).first())
                val slots = browser.episodeQueue(now)
                assertEquals(listOf(1, 2, 3), slots.map { it.item.episodeNumber })
                val peer = slots.neighbour(now, 1)!!.primary
                assertEquals(second, peer.server)
                assertEquals(browser.scopeOf(second), peer.scope)
                assertEquals("peer", peer.item.seriesId)
                val saved = peer.item.copy(tmdbId = "123")
                assertFalse(saved.matchesEpisodeCopy(saved.copy(episodeNumber = 8)))
                assertFalse(saved.matchesEpisodeCopy(saved.copy(seriesId = "different")))
                assertFalse(saved.matchesEpisodeCopy(saved.copy(tmdbId = "456")))
                assertTrue(saved.matchesEpisodeCopy(saved.copy(seasonNumber = null, tmdbId = null)))
                other.removeContext("/Shows/peer/Episodes")
                other.createContext("/Shows/peer/Episodes") { it.sendResponseHeaders(503, -1); it.close() }
                val partial = browser.episodeQueue(now)
                assertEquals(setOf(second), partial.failures.keys)
                assertFalse(partial.neighbour(now, 1)!!.follows(now.item))
                other.removeContext("/Shows/peer/Episodes")
                val gate = java.util.concurrent.CountDownLatch(1)
                other.createContext("/Shows/peer/Episodes") {
                    gate.await(5, java.util.concurrent.TimeUnit.SECONDS)
                    it.close()
                }
                val timed = try { browser.episodeQueue(now, partial, budgetMs = 400) } finally { gate.countDown() }
                assertEquals("超时", timed.failures[second])
                assertEquals(listOf(1, 3), timed.map { it.item.episodeNumber })
                other.removeContext("/Shows/peer/Episodes")
                other.reply("/Shows/peer/Episodes", """{"Items":[${episode("e1", "peer", 2)}],"TotalRecordCount":1}""")
                server.removeContext("/Shows/s1/Episodes")
                val repeated = java.util.concurrent.atomic.AtomicInteger()
                server.createContext("/Shows/s1/Episodes") { repeated.incrementAndGet(); it.sendResponseHeaders(503, -1); it.close() }
                browser.reach.reportFailure(second, browser.reachTarget(browser.record(second)!!))
                assertTrue(browser.unreachable(second))
                val automatic = browser.episodeQueue(now, timed)
                assertEquals("离线", automatic.failures[second])
                assertFalse(automatic.neighbour(now, 1)!!.follows(now.item))
                browser.drop(second)
                val recovered = browser.episodeQueue(now, automatic, manualRetry = true)
                assertFalse(browser.unreachable(second))
                assertEquals(0, repeated.get())
                assertEquals(listOf(1, 2, 3), recovered.map { it.item.episodeNumber })
                assertTrue(recovered.failures.isEmpty())
                assertTrue(recovered.neighbour(now, 1)!!.follows(now.item))
                other.removeContext("/Shows/peer/Episodes")
                val nextSeason = episode("next-season", "peer", 1, season = 2)
                other.reply("/Shows/peer/Episodes", """{"Items":[$nextSeason],"TotalRecordCount":1}""")
                val unverified = browser.episodeQueue(now).neighbour(now, 1)!!
                assertEquals(2, unverified.item.seasonNumber)
                assertFalse(unverified.follows(now.item))
                server.removeContext("/Shows/s1/Episodes")
                server.reply("/Shows/s1/Episodes", """{"Items":[${episode("e1", "s1", 1)},${episode("e3", "s1", 3)}],"TotalRecordCount":2}""")
                browser.setAggregate(second, false)
                val gap = browser.episodeQueue(now).neighbour(now, 1)!!
                assertEquals(3, gap.item.episodeNumber)
                assertFalse(gap.follows(now.item))
            }
        } finally {
            other.stop(0)
        }
    }

    @Test
    fun failoverDoesNotWaitForAnUnresponsivePeerWhenALocalVersionCanPlay() = runBlocking {
        val release = CountDownLatch(1)
        val other = secondServer { release.await(7, TimeUnit.SECONDS) }
        try {
            browser().use { browser ->
                browser.signIn(ServerKind.JELLYFIN, "http://127.0.0.1:${other.address.port}", "bob", "other-pw")
                browser.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw")
                val id = browser.serverId!!
                val first = browser.sourcesOf(id, browser.items().first { it.id == "m1" }).first()
                val alternate = withTimeout(3_000) { browser.fallbackSource(first, setOf(first.version), 0, 10_000) }
                assertEquals("src2", alternate?.source?.id)
            }
        } finally {
            release.countDown()
            other.stop(0)
        }
    }

    @Test
    fun switchingTransportDoesNotReplaceTheLoginOrTheSavedRoute() = runBlocking {
        browser().use { browser ->
            browser.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw")
            val id = browser.serverId!!
            val record = browser.record(id)!!
            val active = browser.on(id)
            val home = browser.sourcesOf(id, browser.items().first { it.id == "m1" }).first()
            val secondary = record.lines.first().copy(id = "temporary", name = "备用")
            browser.store.saveServer(record.copy(lines = record.lines + secondary))
            val stale = runCatching {
                browser.sourcesEverywhere(ServerItem(id, home.item), expectedOwner = "replaced-account")
            }
            assertTrue(stale.exceptionOrNull() is FormException)
            val switched = browser.playbackOnLine(home, secondary.id, 13_000)
            assertEquals(home.source.id, switched.source.id)
            assertEquals(13_000L, switched.startMs)
            assertTrue(runCatching { browser.playbackOnLine(home, "deleted", 0) }.exceptionOrNull() is FormException)
            assertTrue(browser.on(id) === active)
            assertEquals(record.activeLineId, browser.record(id)!!.activeLineId)
        }
    }

    @Test
    fun unindexedTranslatedSourceSurvivesSearchExclusionAndFailureIsReportedSeparately() = runBlocking {
        val other = secondServer()
        try {
            browser().use { browser ->
                browser.signIn(ServerKind.JELLYFIN, "http://127.0.0.1:${other.address.port}", "bob", "other-pw")
                val second = browser.serverId!!
                browser.setIndexed(second, false)
                browser.setLocal("search_excluded.$second", true)
                browser.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw")
                val first = browser.serverId!!
                val home = ServerItem(first, browser.items().first { it.id == "m1" })
                assertTrue(browser.search("脉动").first.none { title -> title.copies.any { it.serverId == second } })
                val response = """{"Items":[{"Id":"b2","Name":"The Wandering Earth","Type":"Movie","ProductionYear":2019,"ProviderIds":{"Tmdb":"900001"}}],"TotalRecordCount":1}"""
                other.createContext("/Users/u2/Items") { exchange ->
                    val bytes = response.toByteArray()
                    exchange.sendResponseHeaders(200, bytes.size.toLong())
                    exchange.responseBody.use { it.write(bytes) }
                }
                val all = browser.sourcesEverywhere(home)
                assertEquals(setOf("other", "src1", "src2"), all.map { it.source.id }.toSet())
                browser.rememberServer(home.item.copy(tmdbId = "remake", year = 1940), second)
                assertEquals(first, browser.ranked(all, first).first().serverId)
                browser.rememberServer(home.item, second)
                assertEquals(second, browser.ranked(all, first).first().serverId)
                val record = browser.record(first)!!
                val fixed = record.lines.first().copy(latencyMs = null)
                val alternate = fixed.copy(id = "other-line", latencyMs = 9)
                browser.store.saveServer(record.copy(lines = listOf(fixed, alternate), activeLineId = fixed.id))
                assertNull(browser.latencyOf(first))
                other.removeContext("/Users/u2/Items")
                other.createContext("/Users/u2/Items") { it.sendResponseHeaders(503, -1); it.close() }
                var missed = emptySet<String>()
                assertEquals(setOf(first), browser.sourcesEverywhere(home, missed = { missed = it }).map { it.serverId }.toSet())
                assertEquals(setOf(second), missed)
            }
        } finally {
            other.stop(0)
        }
    }

    @Test
    fun aFailedLocalPlaybackInfoCannotSuppressHealthyAlternatives() = runBlocking {
        val other = secondServer()
        try {
            browser().use { browser ->
                browser.signIn(ServerKind.JELLYFIN, "http://127.0.0.1:${other.address.port}", "bob", "other-pw")
                val second = browser.serverId!!
                browser.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw")
                val first = browser.serverId!!
                val home = ServerItem(first, browser.items().first { it.id == "m1" })
                val playing = browser.sourcesOf(first, home.item).first()
                val noIds = home.copy(item = home.item.copy(tmdbId = " ", imdbId = ""))
                assertEquals(listOf("src1", "src2"), browser.sourcesEverywhere(noIds).map { it.source.id })
                browser.playback(playing) // Consume the local session before simulating an outage.
                server.createContext("/Items/m1/PlaybackInfo") { exchange ->
                    exchange.requestBody.readBytes()
                    exchange.sendResponseHeaders(503, -1)
                    exchange.close()
                }
                val available = browser.sourcesEverywhere(home)
                assertEquals("other", available.single().source.id)
                val shown = playing.panelOptions(available + playing.copy(serverName = "refreshed"))
                assertEquals(listOf(playing, available.single()), shown)
                assertEquals(listOf(playing, available.single()), playing.panelOptions(available))
                browser.removeServer(second)
                val failure = runCatching { browser.sourcesEverywhere(home) }.exceptionOrNull()
                assertTrue("A complete outage must remain distinguishable from no sources", failure is EngineException)
            }
        } finally {
            other.stop(0)
        }
    }

    @Test
    fun searchCoversEverySavedServerAndOpensACopyOnAnother() = runBlocking {
        val other = secondServer()
        try {
            val otherAddress = "http://127.0.0.1:${other.address.port}"
            browser().use { browser ->
                browser.settings.tmdb = EngineSettings.Tmdb("local", false, address)
                browser.signIn(ServerKind.JELLYFIN, otherAddress, "bob", "other-pw")
                val second = checkNotNull(browser.serverId)
                browser.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw")
                val first = checkNotNull(browser.serverId)
                fun ids(found: Pair<List<AggregatedTitle>, List<String>>) = found.first.map { t -> t.copies.map { it.serverId to it.item.id }.toSet() }
                // Found only on the other server: its poster comes from there.
                val found = browser.search("dqmd")
                assertTrue("a signed-in search still checks aliases", "GET /search/multi" in seen)
                assertEquals(listOf(setOf(second to "b1")), ids(found))
                assertTrue(found.second.isEmpty())
                assertTrue(browser.picture(found.first.single().copies.single(), 300)!!.url.startsWith(otherAddress))
                // On both: one title with two copies.
                assertEquals(listOf(setOf(first to "m1", second to "b2")), ids(browser.search("流浪地球")))
                // A signed-in server hidden by kids mode keeps its index, but cannot
                // supply search hits, versions, or history, or receive any more requests.
                val hidden = ServerItem(first, browser.items().first { it.id == "m1" })
                browser.store.saveServer(browser.record(first)!!.copy(adult = true))
                browser.settings.tmdb = EngineSettings.Tmdb("local", false, otherAddress)
                browser.settings.enableParental(12, "1234", false)
                try {
                    seen.clear()
                    assertEquals(listOf(setOf(second to "b2")), ids(browser.search("流浪地球")))
                    assertEquals(listOf(second), browser.copiesOf(null, false, "900001", null).map { it.serverId })
                    assertTrue(browser.sourcesEverywhere(hidden).isEmpty())
                    assertEquals(listOf(second), browser.continueWatching().map { it.serverId })
                    assertTrue("hidden server received requests: $seen", seen.isEmpty())
                } finally {
                    browser.settings.disableParental("1234")
                }
                assertEquals(setOf(first, second), browser.search("流").first.single().copies.map { it.serverId }.toSet())
                // Without its index a server is still asked itself.
                browser.setIndexed(second, false)
                assertTrue(browser.search("dqmd").first.isEmpty())
                assertEquals(listOf(setOf(second to "b1")), ids(browser.search("脉动")))
                assertTrue(browser.search("none").second.isEmpty())
                assertEquals(listOf(nameOf(browser.record(second)!!)), browser.search("offline").second)
                browser.setIndexed(second, true)
                // Every version on every server; the one watched last comes first.
                val movie = browser.items().first { it.id == "m1" }
                val everywhere = browser.sourcesEverywhere(ServerItem(first, movie))
                assertEquals(setOf("src1", "src2", "other"), everywhere.map { it.source.id }.toSet())
                assertEquals("src2", browser.ranked(everywhere, first).first().source.id)
                browser.rememberServer(movie, second)
                assertEquals("other", browser.ranked(everywhere, first).first().source.id)
                val translated = everywhere.map {
                    if (it.serverId == first) it.copy(item = movie.copy(name = "Translated title")) else it.copy(item = movie)
                }
                assertEquals("other", browser.ranked(translated, first).first().source.id)
                assertEquals("other", browser.ranked(translated.reversed(), first).first().source.id)
                // A server that is gone is named, the others still show.
                other.stop(0)
                browser.drop(second)
                val history = browser.history()
                assertEquals(listOf("m1"), history.resume.map { it.item.id })
                assertEquals(1, history.missed.size)
            }
        } finally {
            other.stop(0)
        }
    }

    @Test
    fun installedOverTheStableAppImportsItsSettingsOnce() {
        // The stable app's Android shared_preferences file, as the takeover package inherits it.
        val config = org.json.JSONObject()
            .put("version", 1)
            .put("servers", org.json.JSONArray().put(org.json.JSONObject()
                .put("id", "s1").put("type", "jellyfin").put("username", "me").put("password", "")
                .put("lines", org.json.JSONArray().put(org.json.JSONObject().put("id", "l").put("url", "https://media.example")))))
            .put("webdav", org.json.JSONObject().put("url", "https://dav.example").put("password", "dav-pw"))
            .toString()
        val escaped = config.replace("&", "&amp;").replace("\"", "&quot;").replace("<", "&lt;")
        File(dir, "FlutterSharedPreferences.xml").apply {
            writeText("<?xml version='1.0' encoding='utf-8' standalone='yes' ?>\n<map>\n    <string name=\"flutter.viora.config.v1\">$escaped</string>\n</map>\n")
        }
        val vault = MemoryVault()
        browser(vault = vault).use { browser ->
            val text = browser.importStableOnce()!!
            assertTrue(text, text.contains("服务器 1 台"))
            // The stable app kept this server's password encrypted: the sign-in form asks for it.
            assertTrue(text, text.contains("登录时再输一次"))
            assertEquals("https://media.example", browser.lastServer()?.address)
            assertEquals("dav-pw", vault.get("webdav.password"))
            assertNull("only once", browser.importStableOnce())
        }
    }

    @Test
    fun existingNativeDatabaseNeverImportsLeftoverFlutterFiles() {
        val prefs = File(dir, "FlutterSharedPreferences.xml")
        browser().use { app ->
            prefs.writeText("<map/>")
            assertNull("the file must exist before the first DB open", app.importStableOnce { error("read vault") })
        }
        browser().use { app ->
            assertNull(app.importStableOnce { error("read vault") })
            assertNull(app.store.setting("tv.stable_imported"))
            app.store.setSetting("tv.stable_imported", "1")
        }
        browser().use { app ->
            assertNull(app.importStableOnce { error("read vault") })
            assertTrue(!app.stableMediaPending())
            assertNull(app.importStableMediaOnce(File(dir, "downloads.json"), emptyList()))
            assertNull(app.store.setting("stable.localMedia.v1"))
        }
    }

    @Test
    fun vaultDroppingWritesDoesNotMarkImportComplete() {
        File(dir, "FlutterSharedPreferences.xml").apply {
            writeText(org.json.JSONObject().put("flutter.viora.config.v1", """{"webdav":{"password":"example"}}""").toString())
        }
        val dropping = object : SecretVault by MemoryVault() {
            override fun put(key: String, value: String?) = Unit
        }
        browser(vault = dropping).use {
            val error = runCatching { it.importStableOnce() }.exceptionOrNull()
            assertTrue(error is IllegalStateException && error.message.orEmpty().contains("凭据"))
            assertTrue(!it.stableMediaPending())
        }
        val restored = MemoryVault()
        browser(vault = restored).use {
            assertTrue(it.importStableOnce().orEmpty().contains("1 个密码"))
            assertEquals("example", restored.get("webdav.password"))
            assertNull(it.importStableOnce())
            assertTrue(it.stableMediaPending())
        }
    }

    @Test
    fun historyFavoritesAndSearchForTheShellTabs() = runBlocking {
        browser().use { browser ->
            browser.settings.tmdb = EngineSettings.Tmdb("local", false, address)
            browser.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw")
            browser.setAggregate(browser.serverId!!, false)
            // What is still being watched, then what was finished.
            val history = browser.history()
            assertEquals(listOf("m1") to listOf("m2"), history.resume.map { it.item.id } to history.played.map { it.item.id })
            assertEquals(listOf("s1"), browser.favorites().first.map { it.copies.single().item.id })
            val movie = history.resume.single()
            seen.clear()
            browser.setFavorite(movie, true)
            browser.setPlayed(movie, true)
            browser.setFavorite(movie, false)
            assertEquals(
                listOf("POST /Users/u1/FavoriteItems/m1", "POST /Users/u1/PlayedItems/m1", "DELETE /Users/u1/FavoriteItems/m1"),
                seen.filter { "Items/m1" in it },
            )
            // The local index: pinyin initials and Chinese both find titles.
            assertEquals(listOf("m1"), browser.search("lldq").first.map { it.copies.single().item.id })
            assertEquals(listOf("s1"), browser.search("三体").first.map { it.copies.single().item.id })
            // Home: 继续观看 has both, 最近入库 comes from the index.
            assertEquals(setOf("m1", "m2"), browser.continueWatching().map { it.item.id }.toSet())
            assertEquals(setOf("m1", "s1"), browser.recentlyAdded {}.map { it.item.id }.toSet())
        }
    }

    @Test
    fun signInListsLibrariesThenTitlesAndRemembersOnlyTheForm() = runBlocking {
        browser().use { browser ->
            val libraries = browser.signIn(ServerKind.JELLYFIN, " $address/ ", " alice ", "secret-pw")
            assertEquals(listOf("lib1" to "电影"), libraries.map { it.id to it.name })
            val items = browser.items()
            assertEquals(listOf("流浪地球 · 2019 · 电影", "三体 · 2023 · 剧集"), items.map(EngineBrowser::caption))
        }
        assertEquals(listOf("POST /Users/AuthenticateByName", "GET /Users/u1/Views", "GET /Users/u1/Items"), seen.toList())
        browser().use { reopened ->
            assertEquals(EngineBrowser.Saved(ServerKind.JELLYFIN, address, "alice"), reopened.lastServer())
        }
        // Neither the password nor the token reaches the database file.
        for (file in dir.listFiles().orEmpty()) {
            val bytes = file.readBytes()
            for (secret in listOf("secret-pw", "tok-123")) {
                assertFalse("$secret in ${file.name}", bytes.containsSlice(secret.toByteArray()))
            }
        }
    }

    @Test
    fun badPositionsAndChangedAccountsNeverWriteAResumePoint() = runBlocking {
        browser().use { browser ->
            browser.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw")
            val choice = browser.movie().first()
            val playback = browser.playback(choice)
            seen.clear()
            assertTrue(runCatching { browser.playback(choice, -1) }.exceptionOrNull() is IllegalArgumentException)
            browser.openPlayback(playback).use { run ->
                val error = runCatching { run.record(ReportKind.STOPPED, -1, false, false) }.exceptionOrNull()
                assertTrue(error is EngineException.InvalidArgument)
            }
            val server = browser.store.server(choice.serverId)!!
            browser.store.saveServer(server.copy(username = "another"))
            val late = runCatching { browser.openPlayback(playback) }
            assertTrue(late.exceptionOrNull() is FormException)
            assertTrue(runCatching { browser.transcoded(playback, 42_000) }.exceptionOrNull() is FormException)
            assertTrue(runCatching { browser.toggleDownload(choice, File(dir, "downloads")) }.exceptionOrNull() is FormException)
            assertTrue("Rejected locally before a new playback or a report", seen.isEmpty())
        }
    }

    @Test
    fun removedVersionNeverOpensOrDownloadsAnotherFile() = runBlocking {
        browser().use { browser ->
            browser.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw")
            val choice = browser.movie().first()
            val gone = choice.copy(source = choice.source.copy(id = "removed"))
            val target = File(dir, "downloads")
            val play = runCatching { browser.playback(gone) }.exceptionOrNull()
            val download = runCatching { browser.toggleDownload(gone, target) }.exceptionOrNull()
            assertEquals("所选版本已不可用，请重新选择版本", play?.message)
            assertEquals(play?.message, download?.message)
            assertTrue(browser.downloads(target).entries().isEmpty())
        }
    }

    @Test
    fun stopAtNinetyPercentOverridesStaleResumeAndReportsFullLength() = runBlocking {
        browser().use { browser ->
            browser.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw")
            browser.openPlayback(browser.playback(browser.movie().first())).use { run ->
                assertTrue(run.recordStop(90_000L, false, 100_000L))
                run.flush()
            }
            assertEquals(listOf(1_000_000_000L), stoppedTicks.toList())
            val data = browser.continueWatching().single { it.item.id == "m1" }.item.userData!!
            assertTrue(data.played)
            assertEquals(0L, data.positionMs)
        }
    }

    @Test
    fun failedStopResumesLocallyAndReplaysOnSessionRestore() = runBlocking {
        val vault = MemoryVault()
        browser(vault = vault).use { browser ->
            browser.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw")
            browser.awaitReplay()
            val choices = browser.movie()
            refuseStop = true
            browser.openPlayback(browser.playback(choices.first())).use { run ->
                assertTrue(run.record(ReportKind.STOPPED, 12_345, false, false))
                assertTrue(runCatching { run.flush() }.exceptionOrNull() is EngineException)
            }
            assertEquals(12_345L, browser.resumeAcross(choices, choices.last()))
            val short = choices.last().let { it.copy(source = it.source.copy(id = "trailer", runtimeMs = 10_000L)) }
            assertEquals(0L, browser.resumeAcross(choices + short, short))
            assertEquals(0L, browser.resumePosition(short))
            // The provider still advertises 60s. A backwards seek must not be lost on the card.
            assertEquals(12_345L, browser.continueWatching().single { it.item.id == "m1" }.item.userData?.positionMs)
            assertEquals(0L, browser.playback(choices.first(), 0).startMs)
            assertEquals(12_345L, browser.store.pendingReports().single().positionMs)
        }
        refuseStop = false
        stoppedTicks.clear()
        browser(vault = vault).use { restored ->
            assertTrue(restored.ready())
            restored.awaitReplay()
            assertEquals(listOf(123_450_000L), stoppedTicks.toList())
            assertTrue(restored.store.pendingReports().isEmpty())
            assertEquals(12_345L, restored.playback(restored.movie().first()).startMs)
        }
    }

    @Test
    fun interruptedPlaybackRecoversTheLastThrottledSampleEvenIfReplayFails() = runBlocking {
        val vault = MemoryVault()
        browser(vault = vault).use { browser ->
            browser.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw")
            browser.awaitReplay()
            browser.openPlayback(browser.playback(browser.movie().first())).use { run ->
                assertTrue(run.record(ReportKind.START, 60_000, false, false))
                run.flush()
                assertFalse(run.record(ReportKind.PROGRESS, 62_500, false, false))
                // The process disappears here, with neither a network update nor a STOPPED callback.
            }
        }
        assertTrue(stoppedTicks.isEmpty())
        refuseStop = true
        val warnings = mutableListOf<String>()
        EngineBrowser(File(dir, "engine.sqlite").absolutePath, "0.2.0", "JVM test", vault) { warnings += it }.use { restored ->
            assertTrue(restored.ready())
            restored.awaitReplay()
            assertTrue(warnings.single().contains("重试"))
            assertEquals(62_500L, restored.playback(restored.movie().first()).startMs)
            assertEquals(62_500L, restored.history().resume.single().item.userData?.positionMs)
            assertEquals(62_500L, restored.continueWatching().single { it.item.id == "m1" }.item.userData?.positionMs)
            assertEquals(62_500L, restored.store.pendingReports().single().positionMs)
        }
    }

    @Test
    fun preloadNeverStealsProgressAndLateCallbacksCannotUndoCompletion() = runBlocking {
        browser().use { browser ->
            browser.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw")
            browser.awaitReplay()
            val choices = browser.movie()
            browser.openPlayback(browser.playback(choices.first())).use { old ->
                assertTrue(old.record(ReportKind.START, 60_000, false, false))
                old.flush()
                val prepared = browser.playback(choices.last(), 0)
                assertFalse(old.record(ReportKind.PROGRESS, 62_500, false, false))
                assertEquals(62_500L, browser.resumePosition(choices.last()))
                browser.openPlayback(prepared).use { next ->
                    assertTrue(next.record(ReportKind.START, 0, false, false))
                    next.flush()
                    assertTrue(next.record(ReportKind.STOPPED, 65_000, false, true))
                    next.flush()
                    val stale = runCatching { old.record(ReportKind.STOPPED, 63_000, false, false) }
                    assertTrue(stale.exceptionOrNull() is EngineException.Cancelled)
                    assertEquals(0L, browser.resumeAcross(choices, choices.first()))
                }
            }
        }
    }

    @Test
    fun sourceLookupsShareOneSessionButAnotherPlayAsksAgain() = runBlocking {
        browser().use { browser ->
            browser.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw")
            val versions = browser.movie()
            browser.sourcesOf(browser.serverId!!, versions.first().item)
            assertEquals("ps1", browser.playback(versions.first()).playSessionId)
            assertEquals("ps2", browser.playback(versions.last()).playSessionId)
            assertEquals("ps3", browser.playback(versions.first()).playSessionId)
        }
    }

    @Test
    fun disablingPreloadBypassesAndDropsEarlierAnswers() = runBlocking {
        browser().use { browser ->
            browser.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw")
            val version = browser.movie().first()
            browser.options.preload = false
            browser.sourcesOf(version.serverId, version.item)
            browser.sourcesOf(version.serverId, version.item)
            assertEquals("ps4", browser.playback(version).playSessionId)
            browser.options.preload = true
            assertEquals("ps5", browser.playback(version).playSessionId)
        }
    }

    @Test
    fun movieOpensAtSavedPositionAndReportsToTheServer() = runBlocking {
        browser().use { browser ->
            browser.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw")
            val versions = browser.movie()
            assertEquals(listOf("1080p · H264 · 4.2 GB", "4K · HEVC"), versions.map { EngineBrowser.versionCaption(it.source) })
            val playback = browser.playback(versions[0])
            // Only the external text subtitle is side-loaded; the embedded one stays in the stream.
            assertEquals(listOf("中文" to "application/x-subrip"), playback.subtitles.map { it.label to it.mimeType })
            assertTrue(playback.subtitles[0].url, playback.subtitles[0].url.startsWith("$address/Videos/m1/src1/Subtitles/2/"))
            assertTrue(playback.subtitles[0].isDefault)
            assertTrue(playback.url, playback.url.startsWith("$address/Videos/m1/stream.mp4?"))
            assertTrue(playback.url, playback.url.contains("MediaSourceId=src1") && playback.url.contains("PlaySessionId=ps1"))
            assertEquals(60_000L, playback.startMs)
            browser.previews(playback)!!.use { pictures ->
                val cell = pictures.cell(1_130_000L)
                assertEquals(listOf(1u, 960u, 180u, 320u), listOf(cell.sheet, cell.x, cell.y, cell.width))
                assertEquals("SHEET", String(pictures.sheet(cell.sheet)))
            }
            assertTrue(browser.chapters(playback).isEmpty())
            val mine = browser.findSubtitles(playback, SubtitleLanguage.CHINESE).found.first()
            assertEquals("流浪地球.zh" to "服务器 · Open Subtitles · SRT · 12 次下载", mine.name to mine.detail)
            assertTrue(browser.findSubtitles(playback, SubtitleLanguage.ENGLISH).denied)
            val transcoded = browser.transcoded(playback, 30_000L)
            assertTrue(transcoded.url, transcoded.url.startsWith("$address/Videos/m1/master.m3u8?") && transcoded.url.contains("VideoCodec=h264"))
            assertEquals(30_000L to true, transcoded.startMs to transcoded.transcoded)
            assertEquals(playback.subtitles, transcoded.subtitles)
            browser.openPlayback(playback).use { run ->
                assertTrue(run.record(ReportKind.START, playback.startMs, false, false))
                run.flush()
                assertTrue(run.record(ReportKind.STOPPED, 75_000L, false, false))
                run.flush()
            }
            // Server markers only (the online databases stay off in a test).
            val offline = segmentConfigDefaults().copy(providers = emptyList())
            val segments = browser.segments(playback, 7_200_000L, offline)
            assertEquals(
                listOf(Triple(SegmentType.INTRO, 0L, 90_000L), Triple(SegmentType.CREDITS, 6_400_000L, 7_200_000L)),
                segments.map { Triple(it.kind, it.startMs, it.endMs) },
            )
            assertEquals("跳过片尾", EngineBrowser.skipLabel(segments[1].kind))
            assertTrue("second lookup is cached", browser.segments(playback, 7_200_000L, offline).isNotEmpty())
        }
        assertEquals(
            listOf("POST /Items/m1/PlaybackInfo", "POST /Sessions/Playing", "POST /Sessions/Playing/Stopped"),
            seen.drop(3).filter { it.startsWith("POST") },
        )
        assertEquals("ps1", stoppedSession)
        assertEquals("one lookup reaches the server", 1, seen.count { it == "GET /MediaSegments/m1" })
    }

    @Test
    fun wrongPasswordSaysSoAndKeepsNoAccount() = runBlocking {
        browser().use { browser ->
            try {
                browser.signIn(ServerKind.JELLYFIN, address, "alice", "nope")
                fail("sign-in should be refused")
            } catch (refused: EngineException.AuthRejected) {
                assertTrue(EngineBrowser.describe(refused).startsWith("用户名或密码错误\n"))
            }
            try {
                browser.on("none")
                fail("no account after a refused sign-in")
            } catch (_: FormException) {
            }
            assertFalse(browser.ready())
            assertNull(browser.lastServer())
        }
    }

    @Test
    fun badAddressIsNamedBeforeAnyRequest() = runBlocking {
        browser().use { browser ->
            try {
                browser.signIn(ServerKind.EMBY, "192.168.1.10:8096", "alice", "pw")
                fail("an address without http:// should be refused")
            } catch (refused: EngineException.InvalidAddress) {
                assertTrue(EngineBrowser.describe(refused).startsWith("地址不对"))
            }
        }
        assertArrayEquals(emptyArray<String>(), seen.toTypedArray())
    }

    @Test
    fun enablingPauseDuringAnExistingPlayerStopsTheActiveTransfer() = runBlocking {
        // Hold headers so the file cannot finish between the setting changes.
        val started = CountDownLatch(1)
        val release = CountDownLatch(1)
        server.createContext("/Videos/m1/stream") { exchange ->
            started.countDown()
            release.await(10, TimeUnit.SECONDS)
            exchange.close()
        }
        browser().use { app ->
            app.store.setSetting("downloads.pause_while_playing", "0")
            app.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw")
            val target = File(dir, "downloads")
            val owner = Any()
            app.setDownloadPlayer(owner, true) { target }
            app.awaitReplay()
            val queue = app.downloads(target)
            try {
                app.toggleDownload(app.movie().first(), target)
                assertTrue("saved disabled policy must allow the first transfer", started.await(5, TimeUnit.SECONDS))
                assertFalse(queue.waitingForPlayback())
                app.setPauseWhilePlaying(true, target)
                assertTrue(queue.waitingForPlayback())
                app.setPauseWhilePlaying(false, target)
                assertFalse(queue.waitingForPlayback())
                app.setPauseWhilePlaying(true, target)
                assertTrue(queue.waitingForPlayback())
            } finally {
                release.countDown()
                queue.entries().forEach { queue.remove(it.id) }
                app.setDownloadPlayer(owner, false) { target }
                app.awaitReplay()
            }
        }
    }

    private fun ByteArray.containsSlice(needle: ByteArray): Boolean =
        (0..size - needle.size).any { start -> needle.indices.all { this[start + it] == needle[it] } }
}
