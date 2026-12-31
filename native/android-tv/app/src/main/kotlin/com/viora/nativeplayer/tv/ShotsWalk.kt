package com.viora.nativeplayer.tv

import android.app.Activity
import android.graphics.Bitmap
import android.graphics.Canvas
import android.net.Uri
import android.util.Log
import android.view.KeyEvent
import android.view.View
import androidx.media3.common.MimeTypes
import java.io.File
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.delay
import uniffi.viora_engine.ItemKind
import uniffi.viora_engine.ServerItem
import uniffi.viora_engine.StreamKind

/** Debug builds only, for CI: walks the pages against the public Jellyfin demo and saves a PNG of each under files/shots. */
internal class ShotsWalk(private val app: EngineTvActivity, private val dir: File) {
    private suspend fun shot(name: String, wait: Long) {
        delay(wait)
        save(app, dir, name)
    }

    suspend fun run() {
        val browser = app.browser
        try {
            shot("1-home", 12_000)
            press(app, KeyEvent.KEYCODE_DPAD_DOWN)
            shot("1b-home-row", 3_000)
            app.select(EngineTvActivity.Tab.LIBRARY); app.focusContent()
            shot("2-library", 4_000)
            val server = browser.visibleServers().firstOrNull()
            if (server != null) {
                app.push(ServerPage(app, server.id))
                shot("3-server", 10_000)
                val movies = quietly { browser.librariesOf(server.id) }?.let { all -> all.firstOrNull { it.collectionType == "movies" } ?: all.firstOrNull() }
                if (movies != null) {
                    app.push(WallPage(app, server.id, movies))
                    shot("4-library-grid", 10_000)
                    quietly { browser.itemsOf(server.id, movies.id) }?.firstOrNull { !it.backdropImageTag.isNullOrEmpty() }?.let {
                        app.cards.open(ServerItem(server.id, it))
                        shot("5-detail", 10_000)
                        quietly { browser.sourcesOf(server.id, it) }?.firstOrNull()?.let { version ->
                            // The demo has no subtitle files, so two made-up ones; nothing is downloaded.
                            version.source.streams.firstOrNull()?.let { one ->
                                val file = one.copy(kind = StreamKind.SUBTITLE, codec = "srt", title = "简体中文", isExternal = true)
                                val choices = DownloadChoices(version.source.copy(streams = listOf(file, file.copy(title = "English"))), comments = true)
                                choices.chooseMain(0u)
                                app.stage.chooseDownload(choices) {}
                                shot("5c-download-choices", 1_200)
                                app.stage.closeAll()
                            }
                        }
                        repeat(3) { press(app, KeyEvent.KEYCODE_DPAD_DOWN); delay(400) }
                        shot("5a-detail-below", 1_500)
                    }
                }
                quietly { browser.search("pioneer") }?.first?.firstNotNullOfOrNull { t -> t.copies.firstOrNull()?.takeIf { it.item.kind == ItemKind.SERIES } }?.let {
                    app.cards.open(it)
                    shot("5b-series", 12_000)
                }
            }
            app.select(EngineTvActivity.Tab.FAVORITES); app.focusContent()
            shot("6-favorites", 6_000)
            app.select(EngineTvActivity.Tab.HISTORY); app.focusContent()
            shot("7-history", 6_000)
            app.select(EngineTvActivity.Tab.SEARCH); app.focusContent()
            (app.top as? SearchPage)?.search("the")
            shot("8-search", 8_000)
            app.select(EngineTvActivity.Tab.DOWNLOADS); app.focusContent()
            shot("9-downloads", 3_000)
            app.select(EngineTvActivity.Tab.SETTINGS); app.focusContent()
            shot("10-settings", 2_000)
            for (section in SettingsPage.Section.entries.drop(1)) {
                (app.top as? SettingsPage)?.open(section)
                shot("11-settings-${section.name.lowercase()}", 1_200)
            }
        } catch (cancelled: CancellationException) {
            throw cancelled
        } catch (failure: Exception) {
            note(dir, "failed: ${failure.javaClass.simpleName} ${EngineBrowser.describe(failure)}")
        }
        val movie = quietly { browser.history() }?.let { it.resume + it.played }?.firstOrNull { it.item.kind == ItemKind.MOVIE }
        val version = movie?.let { quietly { browser.sourcesOf(it.serverId, it.item) } }?.firstOrNull()
        // CI waits for this line and then fetches the player's picture.
        note(dir, "done")
        version?.let { app.startActivity(EnginePlayerActivity.intent(app, it, 60_000).putExtra(EnginePlayerActivity.SHOT, "13-player")) }
    }

    companion object {
        private fun note(dir: File, line: String) {
            Log.i("VioraShots", line)
            File(dir, "shots.log").appendText(SimpleDateFormat("HH:mm:ss", Locale.ROOT).format(Date()) + " " + line + "\n")
        }

        private fun press(app: Activity, code: Int) {
            val used = app.dispatchKeyEvent(KeyEvent(KeyEvent.ACTION_DOWN, code))
            app.dispatchKeyEvent(KeyEvent(KeyEvent.ACTION_UP, code))
            // The window moves the focus for real keys only.
            val way = if (code == KeyEvent.KEYCODE_DPAD_DOWN) View.FOCUS_DOWN else return
            if (!used) app.currentFocus?.focusSearch(way)?.requestFocus()
        }

        private fun save(app: Activity, dir: File, name: String) {
            val root = app.window.decorView
            val bitmap = Bitmap.createBitmap(root.width, root.height, Bitmap.Config.ARGB_8888)
            root.draw(Canvas(bitmap))
            File(dir, "$name.png").outputStream().use { bitmap.compress(Bitmap.CompressFormat.PNG, 100, it) }
            note(dir, "$name: ${bitmap.width}x${bitmap.height} focus=${app.currentFocus?.contentDescription ?: app.currentFocus?.javaClass?.simpleName}")
        }

        /** The controls, a menu and both panels over the playing film (which itself is not in a drawn picture). */
        suspend fun player(app: EnginePlayerActivity, dir: File, name: String) {
            delay(12_000)
            press(app, KeyEvent.KEYCODE_DPAD_DOWN)
            delay(1_500)
            save(app, dir, name)
            note(dir, "player state: at=${app.positionMs} of=${app.durationMs} paused=${app.player?.paused} buffering=${app.player?.buffering} decoder=${app.player?.decoder}")
            app.osd.subtitle.requestFocus()
            app.subtitleMenu(app.osd.subtitle)
            delay(1_200)
            save(app, dir, "$name-menu")
            app.stage.closeAll()
            app.sources()
            delay(4_000)
            save(app, dir, "$name-sources")
            app.toggleInfo()
            delay(1_500)
            save(app, dir, "$name-info")
            app.toggleInfo()
            app.closePanel()
            // The first jump fetches the sheet of frames, the second shows one before the player follows.
            press(app, KeyEvent.KEYCODE_5)
            delay(5_000)
            press(app, KeyEvent.KEYCODE_4)
            delay(600)
            save(app, dir, "$name-seek")
            delay(3_000)
            subtitles(app, dir, name)
            note(dir, "player done")
        }

        /** The demo has no subtitles, so two of ours: both at once, then the same after the change to software decoding. */
        private suspend fun subtitles(app: EnginePlayerActivity, dir: File, name: String) {
            for ((tag, words) in listOf("en" to "The second subtitle, in a smaller size", "zh" to "第一字幕，在第二字幕的上方")) {
                val file = File(app.cacheDir, "shot-$tag.srt")
                // Line after line like a real file: Media3 takes the start of the last line for the end of the file,
                // so with one line for the whole film nothing is read again once the track was turned off.
                fun at(s: Int) = "%02d:%02d:%02d,000".format(Locale.ROOT, s / 3600, s / 60 % 60, s % 60)
                file.writeText((0 until 2_700).joinToString("\n") { i -> "${i + 1}\n${at(i * 4)} --> ${at(i * 4 + 4)}\n$words\n" })
                app.player?.add(EngineBrowser.Subtitle(Uri.fromFile(file).toString(), MimeTypes.APPLICATION_SUBRIP, tag, tag, false))
                delay(5_000)
            }
            fun state() = "subtitles=${app.player?.subtitles?.map { "${it.label} ${it.selected}" }} second=${app.player?.second?.label} decoder=${app.player?.decoder}"
            app.player?.let { one -> one.second = one.subtitles.firstOrNull { !it.selected } }
            delay(4_000)
            save(app, dir, "$name-two-subtitles")
            note(dir, state())
            app.decodeInHardware(false)
            delay(12_000)
            save(app, dir, "$name-software")
            note(dir, state())
        }
    }
}
