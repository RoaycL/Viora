package com.viora.nativeplayer.tv

import com.sun.net.httpserver.HttpServer
import kotlinx.coroutines.runBlocking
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
import uniffi.viora_engine.SyncAction
import uniffi.viora_engine.segmentConfigDefaults
import uniffi.viora_engine.WebDavConfig
import uniffi.viora_engine.ServerKind
import java.io.File
import java.net.InetSocketAddress
import java.nio.file.Files
import java.util.Collections

/**
 * Runs the TV trial page's logic over the real engine (host build) and a synthetic
 * Jellyfin server on 127.0.0.1. No real server or account.
 */
class EngineBrowserTest {
    private val seen: MutableList<String> = Collections.synchronizedList(mutableListOf())
    private lateinit var server: HttpServer
    private lateinit var dir: File
    @Volatile private var cloud: String? = null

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
                path == "/dav/Viora/" && exchange.requestMethod == "MKCOL" -> 201 to ""
                path == "/dav/Viora/config.json" && exchange.requestMethod == "PUT" -> {
                    cloud = body
                    201 to ""
                }
                path == "/dav/Viora/config.json" && exchange.requestMethod == "GET" ->
                    cloud?.let { 200 to it } ?: (404 to "")
                path == "/dtok/api/v2/match" ->
                    200 to """{"isMatched":true,"matches":[{"episodeId":77,"animeId":7,"animeTitle":"流浪地球","episodeTitle":"电影"}]}"""
                path == "/dtok/api/v2/comment/77" -> 200 to """{"comments":[{"p":"1.5,1,16777215","m":"开场"}]}"""
                path.startsWith("/Videos/m1/stream") -> 200 to "VIDEO-BYTES-0123456789"
                path == "/Users/u1/FavoriteItems/m1" || path == "/Users/u1/PlayedItems/m1" -> 200 to "{}"
                path == "/System/Info/Public" -> 200 to """{"ServerName":"loopback","Version":"10.9.0","Id":"srv"}"""
                !auth.contains("tok-123") -> 401 to "{}"
                path == "/Users/u1/Views" ->
                    200 to """{"Items":[{"Id":"lib1","Name":"电影","CollectionType":"movies"}],"TotalRecordCount":1}"""
                path == "/Users/u1/Items" && exchange.requestURI.query.orEmpty().contains("ParentId=lib1") ->
                    200 to """{"Items":[
                        {"Id":"m1","Name":"流浪地球","Type":"Movie","ProductionYear":2019,
                         "UserData":{"PlaybackPositionTicks":600000000,"Played":false}},
                        {"Id":"s1","Name":"三体","Type":"Series","ProductionYear":2023}
                    ],"TotalRecordCount":2}"""
                path == "/Users/u1/Items/Latest" ->
                    200 to """[{"Id":"s1","Name":"三体","Type":"Series"}]"""
                path == "/Users/u1/Items/Resume" ->
                    200 to """{"Items":[{"Id":"m1","Name":"流浪地球","Type":"Movie",
                        "UserData":{"PlaybackPositionTicks":600000000,"Played":false}}],"TotalRecordCount":1}"""
                path == "/Users/u1/Items" && exchange.requestURI.query.orEmpty().contains("Filters=IsPlayed") ->
                    200 to """{"Items":[{"Id":"m1","Name":"流浪地球","Type":"Movie"},
                        {"Id":"m2","Name":"满江红","Type":"Movie","UserData":{"Played":true}}],"TotalRecordCount":2}"""
                path == "/Users/u1/Items" && exchange.requestURI.query.orEmpty().contains("Filters=IsFavorite") ->
                    200 to """{"Items":[{"Id":"s1","Name":"三体","Type":"Series"}],"TotalRecordCount":1}"""
                path == "/Items/m1/PlaybackInfo" ->
                    200 to """{"MediaSources":[
                        {"Id":"src1","Container":"mp4","Protocol":"File","SupportsDirectPlay":true,"Size":4200000000,
                         "MediaStreams":[{"Type":"Video","Index":0,"Codec":"h264","Height":1080},
                                         {"Type":"Subtitle","Index":2,"Codec":"srt","Language":"chi","DisplayTitle":"中文","IsExternal":true,"IsDefault":true},
                                         {"Type":"Subtitle","Index":3,"Codec":"PGSSUB","Language":"eng","IsExternal":false}]},
                        {"Id":"src2","Container":"mkv","Protocol":"File","SupportsDirectPlay":true,
                         "MediaStreams":[{"Type":"Video","Index":0,"Codec":"hevc","Height":2160}]}
                    ],"PlaySessionId":"ps1"}"""
                path.startsWith("/Sessions/Playing") -> 204 to ""
                path == "/MediaSegments/m1" ->
                    200 to """{"Items":[{"Type":"Intro","StartTicks":0,"EndTicks":900000000},{"Type":"Outro","StartTicks":64000000000,"EndTicks":72000000000}]}"""
                path == "/Users/u1/Items/m1" -> 200 to """{"Id":"m1","Chapters":[]}"""
                else -> 404 to "{}"
            }
            val bytes = reply.toByteArray()
            exchange.responseHeaders.add("Content-Type", "application/json")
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
        EngineBrowser(File(dir, "$name.sqlite").absolutePath, "0.2.0", "JVM test", vault)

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
            assertEquals(listOf("lib1"), browser.resume()!!.map { it.id })
            assertTrue(browser.serverId != null)
        }
        assertEquals(listOf("GET /Users/u1/Views"), seen.toList())
        // The token expired on the server: fall back to the saved password once.
        vault.put("session.$id", """{"userId":"u1","token":"expired"}""")
        seen.clear()
        browser(vault = vault).use { assertEquals(1, it.resume()!!.size) }
        assertEquals("POST /Users/AuthenticateByName", seen.first { it.startsWith("POST") })
        assertTrue(vault.get("session.$id")!!.contains("tok-123"))
        // Forgetting leaves nothing to resume with.
        browser(vault = vault).use { browser ->
            browser.forgetCurrent()
            assertEquals(null, browser.resume())
            assertEquals(null, vault.get("pw.$id"))
        }
    }

    @Test
    fun danmakuForThePlayingMovieFromTheUsersServer() = runBlocking {
        browser().use { browser ->
            browser.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw")
            browser.saveDanmakuSettings(EngineBrowser.DanmakuSettings(true, listOf("$address/dtok/"), false))
            assertEquals(listOf("$address/dtok"), browser.danmakuSettings().servers)
            val movie = browser.items("lib1").first { it.id == "m1" }
            val info = browser.versions(movie)
            val (track, shift) = browser.danmaku(browser.playback(movie, info, info.sources[0]))!!
            assertEquals(listOf(1_500L to "开场"), track.comments.map { it.timeMs to it.text })
            assertEquals(0L, shift)
            browser.saveDanmakuSettings(EngineBrowser.DanmakuSettings(false, listOf("$address/dtok"), false))
            assertEquals(null, browser.danmaku(browser.playback(movie, info, info.sources[0])))
        }
    }

    @Test
    fun webDavCarriesTheServerListToAnotherDevice() = runBlocking {
        val dav = WebDavConfig("$address/dav", "Viora/config.json", "", "", "口令")
        browser("tv").use { tv ->
            tv.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw")
            assertEquals(SyncAction.CREATED, tv.sync(dav).action)
        }
        val sealed = cloud!!
        assertTrue(sealed.contains("AES-256-GCM"))
        assertFalse("password is encrypted", sealed.contains("secret-pw") || sealed.contains("alice"))
        browser("phone").use { phone ->
            val outcome = phone.sync(dav)
            // A device that never synced merges (nothing is lost), like the stable app.
            assertEquals(SyncAction.MERGED, outcome.action)
            assertEquals("已合并云端（Android TV · JVM test）的配置并上传：新增服务器 1 台", EngineBrowser.describe(outcome))
            assertEquals(listOf(EngineBrowser.Saved(ServerKind.JELLYFIN, address, "alice") to "secret-pw"), phone.savedServers())
            assertEquals(SyncAction.UNCHANGED, phone.sync(dav).action)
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
                    val refused = runCatching { tv.lanSend(where, wrong) }.exceptionOrNull()!!
                    assertEquals("配对码不对，请看电视屏幕上的 4 位数字", EngineBrowser.lanMessage(refused))
                    assertEquals("新增服务器 1 台、WebDAV 同步", tv.lanSend(where, receiver.code()))
                    assertEquals(listOf("来自Android TV · JVM test：新增服务器 1 台、WebDAV 同步"), imported.toList())
                    assertEquals(listOf(EngineBrowser.Saved(ServerKind.JELLYFIN, address, "alice") to "secret-pw"), box.savedServers())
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
            settings.saveRatings(mapOf("omdb" to "https://www.omdbapi.com/?i=tt1&apikey=abcd1234"), syncKeys = false)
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
            try {
                settings.enableParental(12, "1234", blockUnrated = true)
                assertEquals(emptyList<String>(), browser.items("lib1").map { it.id }) // neither title is rated
                assertFalse(settings.disableParental("0000"))
                assertTrue(settings.disableParental("1234"))
                assertEquals(listOf("m1", "s1"), browser.items("lib1").map { it.id })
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
    fun downloadFinishesAndPlaysOfflineWithoutReports() = runBlocking {
        browser().use { browser ->
            browser.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw")
            val movie = browser.items("lib1").first { it.id == "m1" }
            val info = browser.versions(movie)
            val target = File(dir, "downloads")
            browser.download(movie, info, info.sources[0], target)
            var entry = browser.downloads(target).entries().single()
            val deadline = System.currentTimeMillis() + 10_000
            while (entry.state != uniffi.viora_engine.DownloadState.DONE && System.currentTimeMillis() < deadline) {
                kotlinx.coroutines.delay(50)
                entry = browser.downloads(target).entries().single()
            }
            assertEquals(entry.error, uniffi.viora_engine.DownloadState.DONE, entry.state)
            assertEquals("VIDEO-BYTES-0123456789", File(entry.path).readText())
            assertTrue(browser.downloadCaption(entry).endsWith("已下载"))
            val offline = browser.offline(entry)
            assertTrue(offline.url.startsWith("file:"))
            seen.clear()
            browser.report(ReportKind.START, offline, 0L, false)
            assertTrue("offline playback reports nothing", seen.none { it.contains("Sessions") })
            browser.downloads(target).remove(entry.id)
            assertFalse(File(entry.path).exists())
        }
    }

    @Test
    fun linesAreMeasuredAndAPickIsUsedNextTime() = runBlocking {
        browser().use { browser ->
            browser.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw")
            val (record, lines) = browser.probeServerLines()!!
            assertEquals(1, lines.size)
            assertTrue("loopback line is reachable", lines[0].latencyMs != null)
            browser.chooseLine(lines[0].id)
            assertEquals(lines[0].id, browser.probeServerLines()!!.first.activeLineId)
            assertEquals(address, browser.lastServer()!!.address)
            browser.chooseLine(null)
            assertEquals(record.id, browser.serverId)
        }
    }

    /** A second Jellyfin with one title the first server doesn't have. */
    private fun secondServer(): HttpServer = HttpServer.create(InetSocketAddress("127.0.0.1", 0), 0).apply {
        createContext("/") { exchange ->
            val path = exchange.requestURI.path
            val auth = exchange.requestHeaders.getFirst("Authorization").orEmpty()
            val body = exchange.requestBody.readBytes().toString(Charsets.UTF_8)
            val (status, reply) = when {
                path == "/Users/AuthenticateByName" && body.contains("\"Pw\":\"other-pw\"") ->
                    200 to """{"AccessToken":"tok-b","User":{"Id":"u2"}}"""
                path == "/Users/AuthenticateByName" -> 401 to "{}"
                !auth.contains("tok-b") -> 401 to "{}"
                path == "/Users/u2/Views" ->
                    200 to """{"Items":[{"Id":"libB","Name":"纪录片","CollectionType":"movies"}],"TotalRecordCount":1}"""
                // The library read and the incremental index read get the same two titles.
                path == "/Users/u2/Items" ->
                    200 to """{"Items":[{"Id":"b1","Name":"地球脉动","Type":"Movie","ProductionYear":2006,"ImageTags":{"Primary":"tb"}},
                        {"Id":"b2","Name":"流浪地球","Type":"Movie","ProductionYear":2019}],"TotalRecordCount":2}"""
                else -> 404 to "{}"
            }
            val bytes = reply.toByteArray()
            exchange.responseHeaders.add("Content-Type", "application/json")
            exchange.sendResponseHeaders(status, if (bytes.isEmpty()) -1 else bytes.size.toLong())
            exchange.responseBody.use { it.write(bytes) }
        }
        start()
    }

    @Test
    fun searchCoversEverySavedServerAndOpensACopyOnAnother() = runBlocking {
        val other = secondServer()
        try {
            val otherAddress = "http://127.0.0.1:${other.address.port}"
            browser().use { browser ->
                browser.signIn(ServerKind.JELLYFIN, otherAddress, "bob", "other-pw")
                val second = checkNotNull(browser.serverId)
                browser.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw")
                val first = checkNotNull(browser.serverId)
                // Found only on the other server: shown with its name, its poster from that server.
                val found = browser.search("dqmd")
                assertEquals(listOf("b1"), found.map { it.id })
                assertEquals(second, browser.serverOf(found.single()))
                assertTrue(browser.captionOf(found.single()).contains("在「"))
                assertTrue(browser.posterRequest(found.single(), 300)!!.url.startsWith(otherAddress))
                // On both: the current server's copy wins, no hop needed.
                val both = browser.search("流浪地球")
                assertEquals(listOf("m1"), both.map { it.id })
                assertNull(browser.serverOf(both.single()))
                assertTrue(browser.searchMissed.isEmpty())
                // Opening the other server's title makes it current; the first server's index stays.
                browser.search("dqmd")
                assertEquals(listOf("纪录片"), browser.switchTo(second).map { it.name })
                assertEquals(second, browser.serverId)
                assertNull(browser.serverOf(found.single()))
                assertEquals(listOf("b2"), browser.search("lldq").map { it.id })
                assertEquals(first, browser.serverOf(browser.search("三体").single()))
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
        val prefs = File(dir, "FlutterSharedPreferences.xml").apply {
            writeText("<?xml version='1.0' encoding='utf-8' standalone='yes' ?>\n<map>\n    <string name=\"flutter.viora.config.v1\">$escaped</string>\n</map>\n")
        }
        val vault = MemoryVault()
        browser(vault = vault).use { browser ->
            val text = browser.importStableOnce(prefs)!!
            assertTrue(text, text.contains("服务器 1 台"))
            // The stable app kept this server's password encrypted: the sign-in form asks for it.
            assertTrue(text, text.contains("登录时再输一次"))
            assertEquals("https://media.example", browser.lastServer()?.address)
            assertEquals("dav-pw", vault.get("webdav.password"))
            assertNull("only once", browser.importStableOnce(prefs))
        }
        browser(name = "fresh").use { assertNull("no file, nothing to do", it.importStableOnce(File(dir, "missing.xml"))) }
    }

    @Test
    fun historyFavoritesAndSearchForTheShellTabs() = runBlocking {
        browser().use { browser ->
            browser.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw")
            // 继续观看 first, then recently played without repeating it.
            assertEquals(listOf("m1", "m2"), browser.history().map { it.id })
            assertEquals(listOf("s1"), browser.favorites().map { it.id })
            val movie = browser.history().first()
            // Without keys the detail is the server's own facts; with the built-in TMDB key nothing fails either.
            assertEquals(EngineBrowser.caption(movie), browser.detail(movie).title)
            seen.clear()
            browser.setFavorite(movie, true)
            browser.setPlayed(movie, true)
            browser.setFavorite(movie, false)
            assertEquals(
                listOf("POST /Users/u1/FavoriteItems/m1", "POST /Users/u1/PlayedItems/m1", "DELETE /Users/u1/FavoriteItems/m1"),
                seen.filter { "Items/m1" in it },
            )
            // The local index: pinyin initials and Chinese both find titles.
            assertEquals(listOf("m1"), browser.search("lldq").map { it.id })
            assertEquals(listOf("s1"), browser.search("三体").map { it.id })
            // Home: 继续观看 and 最新入库. CI builds carry the built-in TMDB key, whose rows join
            // from the network; only the server's own rows are checked here.
            var section = ""
            assertEquals(
                listOf("继续观看", "m1", "最新入库", "s1"),
                browser.home().mapNotNull {
                    if (it is EngineBrowser.HomeEntry.Header) section = it.text
                    if (section !in setOf("继续观看", "最新入库")) return@mapNotNull null
                    when (it) {
                        is EngineBrowser.HomeEntry.Header -> it.text
                        is EngineBrowser.HomeEntry.Item -> it.item.id
                        is EngineBrowser.HomeEntry.Card -> it.card.title
                    }
                },
            )
        }
    }

    @Test
    fun signInListsLibrariesThenTitlesAndRemembersOnlyTheForm() = runBlocking {
        browser().use { browser ->
            val libraries = browser.signIn(ServerKind.JELLYFIN, " $address/ ", " alice ", "secret-pw")
            assertEquals(listOf("lib1" to "电影"), libraries.map { it.id to it.name })
            val items = browser.items("lib1")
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
    fun movieOpensAtSavedPositionAndReportsToTheServer() = runBlocking {
        browser().use { browser ->
            browser.signIn(ServerKind.JELLYFIN, address, "alice", "secret-pw")
            val movie = browser.items("lib1").first { it.id == "m1" }
            val info = browser.versions(movie)
            assertEquals(listOf("1080p · H264 · 4.2 GB", "4K · HEVC"), info.sources.map(EngineBrowser::versionCaption))
            val playback = browser.playback(movie, info, info.sources[0])
            // Only the external text subtitle is side-loaded; the embedded one stays in the stream.
            assertEquals(listOf("中文" to "application/x-subrip"), playback.subtitles.map { it.label to it.mimeType })
            assertTrue(playback.subtitles[0].url, playback.subtitles[0].url.startsWith("$address/Videos/m1/src1/Subtitles/2/"))
            assertTrue(playback.subtitles[0].isDefault)
            assertTrue(playback.url, playback.url.startsWith("$address/Videos/m1/stream.mp4?"))
            assertTrue(playback.url, playback.url.contains("MediaSourceId=src1") && playback.url.contains("PlaySessionId=ps1"))
            assertEquals(60_000L, playback.startMs)
            val transcoded = browser.transcoded(playback, 30_000L)
            assertTrue(transcoded.url, transcoded.url.startsWith("$address/Videos/m1/master.m3u8?") && transcoded.url.contains("VideoCodec=h264"))
            assertEquals(30_000L to true, transcoded.startMs to transcoded.transcoded)
            assertEquals(playback.subtitles, transcoded.subtitles)
            browser.report(ReportKind.START, playback, playback.startMs, false)
            browser.report(ReportKind.STOPPED, playback, 75_000L, false)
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
                browser.items("lib1")
                fail("no account after a refused sign-in")
            } catch (_: IllegalStateException) {
            }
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

    private fun ByteArray.containsSlice(needle: ByteArray): Boolean =
        (0..size - needle.size).any { start -> needle.indices.all { this[start + it] == needle[it] } }
}
