package com.viora.nativeplayer.tv

import android.app.Instrumentation
import android.content.Intent
import android.net.Uri
import android.os.SystemClock
import android.view.InputDevice
import android.view.KeyCharacterMap
import android.view.KeyEvent
import androidx.media3.common.C
import androidx.media3.common.MediaItem
import androidx.media3.common.MimeTypes
import androidx.media3.common.Player
import androidx.media3.common.TrackSelectionOverride
import androidx.media3.common.util.UnstableApi
import androidx.media3.exoplayer.ExoPlayer
import androidx.media3.ui.PlayerView
import java.nio.file.Files
import java.nio.file.StandardOpenOption
import java.util.concurrent.Callable
import java.util.concurrent.Executors
import java.util.concurrent.FutureTask
import java.util.concurrent.TimeUnit
import kotlin.math.abs

/** Independent validated-producer probe. The stock raw C smoke stays separate. */
@androidx.annotation.OptIn(UnstableApi::class)
internal object ValidatedWebVttSmoke {
    @JvmStatic fun run(ins: Instrumentation, clip: ByteArray) = Case(ins).run(clip)

    private class Case(private val ins: Instrumentation) {
        fun run(clip: ByteArray) {
            val app = ins.targetContext
            val dir = Files.createTempDirectory(app.filesDir.toPath(), "viora-vtt-receipt-")
            val setting = app.filesDir.toPath().resolve("native_subtitle_v1")
            val workers = Executors.newSingleThreadExecutor()
            var seeded = false
            try {
                val expectedOff = byteArrayOf(52, 10)
                // Existing preference may not be overwritten.
                Files.write(setting, expectedOff, StandardOpenOption.CREATE_NEW)
                seeded = true
                val movie = Uri.fromFile(Files.write(dir.resolve("clip.mp4"), clip).toFile())
                val captions = SubtitleSmoke.writeCaptions(dir, "00:00:09.000")
                val item = MediaItem.Builder().setUri(movie).setSubtitleConfigurations(captions).build()
                fun issue(candidate: MediaItem): ValidatedWebVttFixture? =
                    workers.submit(Callable { ValidatedWebVttFixture.issue(dir.toFile(), candidate) }).get(5, TimeUnit.SECONDS)
                check(ui {
                    runCatching { ValidatedWebVttFixture.issue(dir.toFile(), item) }.exceptionOrNull() is IllegalStateException
                }) { "receipt accepted parser work on the app UI thread" }
                val first = checkNotNull(issue(item)) { "owned original fixture was not validated" }
                val invalid = dir.resolve("invalid.vtt")
                val invalidConfig = MediaItem.SubtitleConfiguration.Builder(Uri.fromFile(invalid.toFile()))
                    .setMimeType(MimeTypes.TEXT_VTT).setId("invalid").build()
                val brokenItem = item.buildUpon().setSubtitleConfigurations(listOf(captions.first(), invalidConfig)).build()
                val good = "WEBVTT\n\n00:00:00.000 --> 00:00:09.000\nTV-en\n\n"
                for (bad in listOf(
                    good.replaceFirst("WEBVTT", "BAD").encodeToByteArray(),
                    (good + "STYLE\n::cue { color: red; }\n\n").encodeToByteArray(),
                    (good + "00:00:09.000 -> 00:00:09.500\nnot a cue\n").encodeToByteArray(),
                    good.encodeToByteArray() + byteArrayOf(0xc0.toByte(), 0x80.toByte()),
                    ByteArray(65_537),
                )) {
                    Files.write(invalid, bad)
                    check(issue(brokenItem) == null) { "an invalid sidecar admitted a partial or malformed receipt" }
                }
                check(issue(item.buildUpon().setSubtitleConfigurations(List(5) { captions.first() }).build()) == null &&
                    issue(item.buildUpon().setSubtitleConfigurations(List(2) { captions.first() }).build()) == null &&
                    issue(item.buildUpon().setUri("content://com.example.invalid/clip.mp4").build()) == null &&
                    issue(item.buildUpon().setClippingConfiguration(
                        MediaItem.ClippingConfiguration.Builder().setStartPositionMs(100).build()).build()) == null) {
                    "receipt ignored count, duplicate, or media ownership policy"
                }
                check(first.take(item.buildUpon().build()) == null) { "a clone reused the exact item receipt" }
                // Prove playback is from the already validated byte snapshot, not a reopened file.
                for (caption in captions) Files.delete(java.io.File(checkNotNull(caption.uri.path)).toPath())
                play(movie, item, first)
                check(Files.readAllBytes(setting).contentEquals(expectedOff)) { "validated probe changed the preset" }
            } finally {
                workers.shutdownNow()
                if (seeded) Files.deleteIfExists(setting)
                dir.toFile().deleteRecursively()
            }
        }

        private fun play(movie: Uri, item: MediaItem, receipt: ValidatedWebVttFixture) {
            val app = ins.targetContext
            val activity = ins.startActivitySync(Intent(app, PlaybackActivity::class.java)
                .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK).putExtra(VIDEO_URI, movie.toString())
                .putExtra(PREVIEW_RESUME_TICKS, 0L))
            var explicitSeek = false
            val listener = object : Player.Listener {
                override fun onPositionDiscontinuity(a: Player.PositionInfo, b: Player.PositionInfo, reason: Int) {
                    if (reason == Player.DISCONTINUITY_REASON_SEEK) explicitSeek = true
                }
            }
            var owned: ExoPlayer? = null
            try {
                val view = activity.findViewById<PlayerView>(R.id.video)
                await("ordinary playback entry") { view.useController && view.isFocused && activity.hasWindowFocus() &&
                    view.player?.isPlaying == true }
                val player = ui { checkNotNull(view.player as? ExoPlayer) }
                owned = player
                ui {
                    val source = checkNotNull(receipt.take(item))
                    check(source.mediaItem === item && receipt.take(item) == null) { "receipt lost ability/identity bounds" }
                    player.addListener(listener)
                    player.setMediaSource(source)
                    player.prepare()
                    player.play()
                }
                fun inWindow() = view.player === player && activity.hasWindowFocus() && view.hasWindowFocus() &&
                    !activity.isFinishing && player.playerError == null && player.currentMediaItem == item &&
                    player.duration == 10_000L && !explicitSeek
                val readyEnd = SystemClock.uptimeMillis() + 5_000
                var back = false
                var picture = false
                do {
                    val state = ui {
                        val ready = inWindow() && player.isPlaying && player.currentPosition in 300L..3_000L &&
                            player.currentTracks.groups.count { it.type == C.TRACK_TYPE_TEXT && it.isSupported } == 3 &&
                            C.TRACK_TYPE_TEXT in player.trackSelectionParameters.disabledTrackTypes &&
                            !player.currentTracks.isTypeSelected(C.TRACK_TYPE_TEXT) && player.currentCues.cues.isEmpty()
                        when {
                            !ready -> 0
                            view.isFocused -> 1
                            view.focusedChild?.let { it.isShown && it.hasFocus() } == true -> 2
                            else -> 0
                        }
                    }
                    if (state == 1) {
                        picture = true
                        break
                    }
                    if (!back && state == 2 && SystemClock.uptimeMillis() < readyEnd) {
                        back = true
                        key(KeyEvent.KEYCODE_BACK)
                    }
                    SystemClock.sleep(30)
                } while (SystemClock.uptimeMillis() < readyEnd)
                check(picture && ui { inWindow() && view.isFocused && player.isPlaying }) {
                    "validated snapshot did not enter the playing Off picture"
                }
                key(KeyEvent.KEYCODE_K)
                val (override, at) = ui {
                    check(inWindow() && view.isFocused && !player.playWhenReady && !player.isPlaying)
                    val candidate = player.currentTracks.groups.single { group ->
                        group.type == C.TRACK_TYPE_TEXT && group.isTrackSupported(0) &&
                            group.getTrackFormat(0).id == "1:fixture-en"
                    }
                    TrackSelectionOverride(candidate.mediaTrackGroup, 0) to player.currentPosition
                }
                key(KeyEvent.KEYCODE_C)
                fun exactRequested() = C.TRACK_TYPE_TEXT !in player.trackSelectionParameters.disabledTrackTypes &&
                    player.trackSelectionParameters.overrides.values.filter { it.type == C.TRACK_TYPE_TEXT } == listOf(override)
                check(ui { inWindow() && view.isFocused && !player.playWhenReady && !player.isPlaying &&
                    abs(player.currentPosition - at) <= 50 && exactRequested() }) { "real C did not select exact English while paused" }
                key(KeyEvent.KEYCODE_K)
                await("focused live cue from the deleted sidecar's validated snapshot") {
                    inWindow() && view.isFocused && player.playWhenReady && player.isPlaying && exactRequested() &&
                        player.currentPosition in 11L..8_999L && player.currentTracks.groups.any {
                            it.mediaTrackGroup == override.mediaTrackGroup && it.isTrackSelected(0)
                        } && player.currentCues.cues.any { it.text?.toString() == "TV-en" }
                }
            } finally {
                ui {
                    owned?.removeListener(listener)
                    activity.finish()
                }
                ins.waitForIdleSync()
            }
        }

        private fun key(code: Int) {
            val down = SystemClock.uptimeMillis()
            for (action in listOf(KeyEvent.ACTION_DOWN, KeyEvent.ACTION_UP)) {
                ins.sendKeySync(KeyEvent(down, SystemClock.uptimeMillis(), action, code, 0, 0,
                    KeyCharacterMap.VIRTUAL_KEYBOARD, 0, 0, InputDevice.SOURCE_KEYBOARD))
            }
            ins.waitForIdleSync()
        }

        private fun await(what: String, condition: () -> Boolean) {
            val end = SystemClock.uptimeMillis() + 5_000
            do {
                if (ui(condition)) return
                SystemClock.sleep(30)
            } while (SystemClock.uptimeMillis() < end)
            error(what)
        }

        private fun <T> ui(block: () -> T): T =
            FutureTask(Callable { block() }).also(ins::runOnMainSync).get()
    }
}
