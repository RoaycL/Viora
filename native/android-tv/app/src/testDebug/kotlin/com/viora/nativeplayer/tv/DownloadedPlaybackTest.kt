package com.viora.nativeplayer.tv

import java.io.File
import java.nio.file.Files
import kotlinx.coroutines.runBlocking
import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Assume.assumeTrue
import org.junit.Test
import uniffi.viora_engine.ReportKind
import uniffi.viora_engine.ServerItem

/** A cold player with only the downloaded files and the saved account identity. */
class DownloadedPlaybackTest {
    @Test
    fun localEpisodesShareMarksAndQueueStopsWithoutLogin() = runBlocking {
        assumeTrue(System.getProperty("viora.engine.host") != null)
        val dir = Files.createTempDirectory("viora-downloaded").toFile()
        try {
            EngineBrowser(File(dir, "db").path, "1", "TV").use { browser ->
                val store = browser.store
                val config = """{"servers":[{"id":"s","username":"alice","userId":"u","type":"emby"}]}"""
                store.importFlutterPrefs(JSONObject().put("flutter.viora.config.v1", config).toString(), emptyMap())
                val scope = browser.scopeOf("s")
                val files = File(dir, "downloads").apply { mkdir() }
                val index = File(dir, "downloads.json")
                index.writeText((1..2).joinToString(",", "[", "]") { n ->
                    val path = File(files, "Show [e$n].mkv").apply { writeText("data") }
                    """{"account":"$scope","server":"s","state":"done","received":4,"total":4,"pos":12000,
                    "played":false,"added":$n,"path":${JSONObject.quote(path.path)},
                    "item":{"s":"s","id":"e$n","k":3,"n":"Episode $n","si":"show","sn":"Show","sx":1,"ex":$n},
                    "source":{"server":"s","item":"e$n","id":"hd","container":"mkv","duration":85000,"streams":[]}}"""
                })
                store.importLegacyMedia(File(dir, "prefs").path, index.path, listOf(files.path))
                val first = browser.localCopy("s", "e1", scope, "hd")!!
                assertNull(browser.localCopy("s", "e1", scope, "sd"))
                assertNull(browser.localCopy("s", "e1", "other"))
                val all = store.downloadedEpisodes("s", scope, "show")
                val next = PlayerRules.neighbour(all, "e1", 1)!!
                assertEquals("e2", next.id)
                val chosen = browser.downloadedSource(first)
                val local = browser.playback(chosen)
                assertTrue(local.url.startsWith("file:"))
                assertEquals(12_000L, local.startMs)
                assertEquals(0L, browser.playback(chosen, 0, downloadId = first.id).startMs)
                browser.openPlayback(local).use { run ->
                    run.record(ReportKind.STOPPED, 25_000, false, false)
                }
                assertEquals(25_000L, store.pendingReports().single().positionMs)
                assertEquals(25_000L, browser.playback(chosen).startMs)
                browser.saveMark(ServerItem("s", first.item), ManualMark(null, 9000, null))
                assertEquals(9000L, browser.mark(ServerItem("s", next)).introEndMs)
                assertNull(browser.mark(ServerItem("s", next.copy(seriesId = "different"))).introEndMs)
                assertNull(browser.mark(ServerItem("other", next)).introEndMs)
                assertEquals(1, browser.markCount)
                browser.clearMarks()
                assertEquals(0, browser.markCount)
                store.saveServer(store.server("s")!!.copy(username = "bob"))
                assertTrue(runCatching { browser.openPlayback(local) }.exceptionOrNull() is FormException)
            }
        } finally {
            dir.deleteRecursively()
        }
    }
}
