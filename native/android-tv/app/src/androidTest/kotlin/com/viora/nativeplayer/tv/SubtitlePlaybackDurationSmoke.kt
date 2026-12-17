package com.viora.nativeplayer.tv

import android.app.Instrumentation
import android.content.Intent
import android.net.Uri
import android.os.SystemClock
import android.view.InputDevice
import android.view.KeyCharacterMap
import android.view.KeyEvent
import androidx.media3.common.C
import androidx.media3.common.Format
import androidx.media3.common.MediaItem
import androidx.media3.common.MimeTypes
import androidx.media3.common.Player
import androidx.media3.common.TrackSelectionOverride
import androidx.media3.common.util.UnstableApi
import androidx.media3.datasource.FileDataSource
import androidx.media3.exoplayer.ExoPlayer
import androidx.media3.exoplayer.source.MediaSource
import androidx.media3.exoplayer.source.MergingMediaSource
import androidx.media3.exoplayer.source.ProgressiveMediaSource
import androidx.media3.extractor.ExtractorsFactory
import androidx.media3.extractor.ExtractorOutput
import androidx.media3.extractor.ForwardingExtractor
import androidx.media3.extractor.ForwardingExtractorOutput
import androidx.media3.extractor.IndexSeekMap
import androidx.media3.extractor.SeekMap
import androidx.media3.extractor.SeekPoint
import androidx.media3.extractor.text.SubtitleExtractor
import androidx.media3.extractor.text.webvtt.WebvttParser
import androidx.media3.ui.PlayerView
import java.nio.file.Files
import java.nio.file.StandardOpenOption
import java.util.concurrent.Callable
import java.util.concurrent.FutureTask
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicReference
import kotlin.math.abs

/** Reduced real-key comparator; both arms are eager, unlike the stock sidecar path. */
@androidx.annotation.OptIn(UnstableApi::class)
internal object SubtitlePlaybackDurationSmoke {
    private const val CUE_END_MS = 9_000L
    private const val CLIP_DURATION_MS = 10_000L
    private const val INFERRED_MS = 10L
    private const val WINDOW_MS = 5_000L

    @JvmStatic fun run(ins: Instrumentation, clip: ByteArray): Observation {
        val app = ins.targetContext
        val dir = Files.createTempDirectory(app.filesDir.toPath(), "viora-subtitle-duration-")
        val setting = app.filesDir.toPath().resolve("native_subtitle_v1")
        var seeded = false
        try {
            val off = byteArrayOf(52, 10)
            // Disposable profile only; never overwrite an existing preference.
            Files.write(setting, off, StandardOpenOption.CREATE_NEW)
            seeded = true
            val uri = Uri.fromFile(Files.write(dir.resolve("clip.mp4"), clip).toFile())
            val captions = SubtitleSmoke.writeCaptions(dir, "00:00:09.000")
            val negative = try {
                Scenario(ins).run(uri, captions, publishDuration = false)
            } catch (missed: Precondition) {
                Result(false, "inconclusive", emptyList(), null, null, 0, 0, missed.stage)
            }
            val positive = Scenario(ins).run(uri, captions, publishDuration = true)
            check(Files.readAllBytes(setting).contentEquals(off)) { "duration comparison edited the preset" }
            check(positive.complete && positive.outcome == "cue") {
                "eager duration refresh did not deliver the exact live cue: $positive; frozen arm: $negative"
            }
            return Observation(negative.outcome, negative.toString(), positive.toString())
        } finally {
            if (seeded) Files.deleteIfExists(setting)
            dir.toFile().deleteRecursively()
        }
    }

    internal data class Observation(val frozen: String, val frozenDetail: String, val forwardedDetail: String)
    private class Precondition(val stage: String) : IllegalStateException(stage)
    private fun requireStage(reached: Boolean, stage: String) {
        if (!reached) throw Precondition(stage)
    }

    private data class Result(
        val complete: Boolean, val outcome: String, val maps: List<Int>,
        val firstEligibleMs: Long?, val lastEligibleMs: Long?, val eligibleSpanMs: Long, val errorCode: Int,
        val stage: String = "observe",
    )

    /** Same parser, raw format, samples and eager source in both arms. */
    internal class DurationMapControl(raw: Format, private val publishDuration: Boolean) :
        ForwardingExtractor(SubtitleExtractor(WebvttParser(), raw)) {
        private val callbacks = AtomicInteger()
        val count: Int get() = callbacks.get()

        override fun init(output: ExtractorOutput) = super.init(object : ForwardingExtractorOutput(output) {
            override fun seekMap(map: SeekMap) {
                // Pinned WebVTT fixture extractor exposes a single index point at 0/0.
                val atStart = map.getSeekPoints(0)
                check(map.isSeekable && !map.isEstimated &&
                    atStart.first == SeekPoint.START && atStart.second == SeekPoint.START) {
                    "unexpected synthetic subtitle seek map"
                }
                when (callbacks.get()) {
                    0 -> {
                        check(map.durationUs == C.TIME_UNSET) { "expected initial unknown subtitle duration" }
                        // The emitted IndexSeekMap is mutated later. Do not leak that
                        // same object into the frozen control or the arms are identical.
                        super.seekMap(if (publishDuration) map else
                            IndexSeekMap(longArrayOf(0), longArrayOf(0), C.TIME_UNSET))
                    }
                    1 -> {
                        check(map.durationUs == CUE_END_MS * 1_000) { "unexpected synthetic duration refresh" }
                        if (publishDuration) super.seekMap(map)
                    }
                    else -> error("duplicate synthetic duration refresh")
                }
                callbacks.incrementAndGet()
            }
        })
    }

    private class Sidecar(raw: Format, publishDuration: Boolean) {
        private val latest = AtomicReference<DurationMapControl?>()
        val current: DurationMapControl? get() = latest.get()
        val factory = ExtractorsFactory {
            val extractor = DurationMapControl(raw, publishDuration)
            latest.set(extractor)
            arrayOf(extractor)
        }
    }

    private class Scenario(private val ins: Instrumentation) {
        fun run(uri: Uri, captions: List<MediaItem.SubtitleConfiguration>, publishDuration: Boolean): Result {
            val app = ins.targetContext
            val activity = ins.startActivitySync(Intent(app, PlaybackActivity::class.java)
                .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
                .putExtra(VIDEO_URI, uri.toString())
                .putExtra(PREVIEW_RESUME_TICKS, 0L))
            var player: ExoPlayer? = null
            val trace = Trace()
            val arm = if (publishDuration) "forwarded" else "frozen"
            try {
                val view = activity.findViewById<PlayerView>(R.id.video)
                requireStage(await {
                    view.useController && view.player?.isPlaying == true && view.isFocused && activity.hasWindowFocus()
                }, "$arm ordinary player entry")
                val exact = ui { checkNotNull(view.player as? ExoPlayer) }
                player = exact
                val item = MediaItem.Builder().setUri(uri).setSubtitleConfigurations(captions).build()
                val controls = captions.map { config ->
                    val raw = Format.Builder().setSampleMimeType(MimeTypes.TEXT_VTT).setId(config.id)
                        .setLanguage(config.language).setLabel(config.label)
                        .setSelectionFlags(config.selectionFlags).setRoleFlags(config.roleFlags).build()
                    Sidecar(raw, publishDuration)
                }
                val primary = ProgressiveMediaSource.Factory(FileDataSource.Factory())
                    .setLoadOnlySelectedTracks(false).createMediaSource(item)
                val children = ArrayList<MediaSource>(4).apply { add(primary) }
                for ((slot, config) in captions.withIndex()) {
                    children.add(ProgressiveMediaSource.Factory(FileDataSource.Factory(), controls[slot].factory)
                        .setLoadOnlySelectedTracks(false).createMediaSource(MediaItem.fromUri(config.uri)))
                }
                ui {
                    exact.addListener(trace)
                    exact.setMediaSource(MergingMediaSource(*children.toTypedArray()))
                    exact.prepare()
                    exact.play()
                }
                fun belongs() = !activity.isFinishing && !activity.isDestroyed && activity.hasWindowFocus() &&
                    view.hasWindowFocus() && view.player === exact && exact.currentMediaItem == item &&
                    exact.duration == CLIP_DURATION_MS && exact.playerError == null && !trace.explicitSeek
                val readyEnd = SystemClock.uptimeMillis() + WINDOW_MS
                var backSent = false
                var pictureReady = false
                do {
                    val state = ui {
                        val ready = belongs() && exact.isPlaying && exact.currentPosition in 300L..3_000L &&
                            supportedText(exact).size == 3 &&
                            C.TRACK_TYPE_TEXT in exact.trackSelectionParameters.disabledTrackTypes &&
                            !exact.currentTracks.isTypeSelected(C.TRACK_TYPE_TEXT) && exact.currentCues.cues.isEmpty()
                        when {
                            !ready -> Focus.WAIT
                            view.isFocused -> Focus.PICTURE
                            view.focusedChild?.let { it.isShown && it.hasFocus() } == true -> Focus.CONTROLS
                            else -> Focus.WAIT
                        }
                    }
                    if (state == Focus.PICTURE) {
                        pictureReady = true
                        break
                    }
                    // One ordinary Back only when the visible controller owns the picture window.
                    if (!backSent && state == Focus.CONTROLS && SystemClock.uptimeMillis() < readyEnd) {
                        backSent = true
                        key(KeyEvent.KEYCODE_BACK)
                    }
                    SystemClock.sleep(25)
                } while (SystemClock.uptimeMillis() < readyEnd)
                requireStage(pictureReady && ui { belongs() && view.isFocused && exact.isPlaying },
                    "$arm eager graph, native Off and focused picture")
                key(KeyEvent.KEYCODE_K)
                val paused = ui {
                    val pos = exact.currentPosition
                    if (!belongs() || !view.isFocused || exact.playWhenReady || exact.isPlaying ||
                        pos !in (INFERRED_MS + 1) until CUE_END_MS) null
                    else supportedText(exact).firstOrNull()?.takeIf {
                        it.mediaTrackGroup.getFormat(it.trackIndices.single()).id == "1:fixture-en"
                    }?.let { it to pos }
                }
                requireStage(paused != null, "$arm K did not pause with exact first track inside the cue")
                val (expected, pausedAt) = checkNotNull(paused)
                // "1:fixture-en" was validated above; child 0 is the video.
                // Eager metadata can still leave disabled, unselected children at one callback.
                val chosen = controls.first()
                key(KeyEvent.KEYCODE_C)
                requireStage(ui {
                    belongs() && view.isFocused && !exact.playWhenReady && !exact.isPlaying &&
                        exact.currentPosition in (INFERRED_MS + 1) until CUE_END_MS &&
                        abs(exact.currentPosition - pausedAt) <= 50 && requested(exact, expected)
                }, "$arm real C did not request exact English while paused")
                key(KeyEvent.KEYCODE_K)
                val deadline = SystemClock.uptimeMillis() + WINDOW_MS
                var firstEligible: Long? = null
                var lastEligible: Long? = null
                var spanStart: Long? = null
                var eligibleSpan = 0L
                var measured: DurationMapControl? = null
                var matched = false
                do {
                    ui {
                        val current = chosen.current
                        if (current !== measured) {
                            measured = current
                            matched = false
                            firstEligible = null
                            lastEligible = null
                            spanStart = null
                            eligibleSpan = 0
                        }
                        val pos = exact.currentPosition
                        val selected = exact.currentTracks.groups.any { group ->
                            group.mediaTrackGroup == expected.mediaTrackGroup && group.isTrackSelected(expected.trackIndices.single())
                        }
                        if (current?.count == 2 && belongs() && view.isFocused && exact.playWhenReady && exact.isPlaying &&
                            requested(exact, expected) && selected && pos in (INFERRED_MS + 1) until CUE_END_MS) {
                            if (firstEligible == null) firstEligible = pos
                            if (spanStart == null || pos < (lastEligible ?: pos)) spanStart = pos
                            eligibleSpan = maxOf(eligibleSpan, pos - checkNotNull(spanStart))
                            lastEligible = pos
                            matched = matched || exact.currentCues.cues.any { it.text?.toString() == "TV-en" }
                        } else spanStart = null
                    }
                    if (matched) break
                    SystemClock.sleep(25)
                } while (SystemClock.uptimeMillis() < deadline)
                return ui {
                    val maps = controls.map { it.current?.count ?: 0 }
                    val error = exact.playerError?.errorCode ?: 0
                    val complete = !trace.explicitSeek && error == 0 &&
                        chosen.current === measured && measured?.count == 2
                    val outcome = when {
                        !complete -> "inconclusive"
                        matched -> "cue"
                        eligibleSpan >= 1_000 -> "no_cue"
                        else -> "inconclusive"
                    }
                    Result(complete, outcome, maps, firstEligible, lastEligible, eligibleSpan, error)
                }
            } finally {
                ui {
                    player?.removeListener(trace)
                    activity.finish()
                }
                ins.waitForIdleSync()
            }
        }

        private fun requested(player: Player, expected: TrackSelectionOverride): Boolean =
            C.TRACK_TYPE_TEXT !in player.trackSelectionParameters.disabledTrackTypes &&
                player.trackSelectionParameters.overrides.values.filter { it.type == C.TRACK_TYPE_TEXT } == listOf(expected)

        private fun supportedText(player: Player): List<TrackSelectionOverride> = buildList {
            for (group in player.currentTracks.groups) if (group.type == C.TRACK_TYPE_TEXT) {
                for (index in 0 until group.length) if (group.isTrackSupported(index)) {
                    add(TrackSelectionOverride(group.mediaTrackGroup, index))
                }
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

        private enum class Focus { WAIT, PICTURE, CONTROLS }

        private fun await(checkState: () -> Boolean): Boolean {
            val deadline = SystemClock.uptimeMillis() + WINDOW_MS
            do {
                if (ui(checkState)) return true
                SystemClock.sleep(25)
            } while (SystemClock.uptimeMillis() < deadline)
            return false
        }

        private fun <T> ui(block: () -> T): T =
            FutureTask(Callable { block() }).also(ins::runOnMainSync).get()
    }

    private class Trace : Player.Listener {
        var explicitSeek = false
        override fun onPositionDiscontinuity(a: Player.PositionInfo, b: Player.PositionInfo, reason: Int) {
            if (reason == Player.DISCONTINUITY_REASON_SEEK) explicitSeek = true
        }
    }
}
