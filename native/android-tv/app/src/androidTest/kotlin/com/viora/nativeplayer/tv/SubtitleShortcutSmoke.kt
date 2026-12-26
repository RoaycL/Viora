package com.viora.nativeplayer.tv

import android.app.Instrumentation
import android.content.Intent
import android.net.Uri
import android.os.SystemClock
import android.view.InputDevice
import android.view.KeyCharacterMap
import android.view.KeyEvent
import android.view.View
import android.view.inspector.WindowInspector
import androidx.media3.common.C
import androidx.media3.common.Format
import androidx.media3.common.MediaItem
import androidx.media3.common.MimeTypes
import androidx.media3.common.Player
import androidx.media3.common.TrackGroup
import androidx.media3.common.TrackSelectionOverride
import androidx.media3.common.TrackSelectionParameters
import androidx.media3.common.Tracks
import androidx.media3.common.util.UnstableApi
import androidx.media3.exoplayer.ExoPlayer
import androidx.media3.ui.PlayerView
import java.io.File
import java.nio.file.Files
import java.nio.file.Path
import java.nio.file.StandardOpenOption
import java.util.concurrent.Callable
import java.util.concurrent.FutureTask

/** Actual Android keyboard dispatch and local WebVTT/Media3 cues, never audible or pixel evidence. */
@androidx.annotation.OptIn(UnstableApi::class)
internal object SubtitleShortcutSmoke {
    @JvmStatic fun run(ins: Instrumentation, clip: ByteArray) {
        verifyAdapter()
        Scenario(ins, validated = false).run(clip)
    }

    @JvmStatic fun runValidated(ins: Instrumentation, clip: ByteArray) {
        verifyAdapter()
        Scenario(ins, validated = true).run(clip)
    }

    private fun verifyAdapter() {
        val fmt = Format.Builder().setLabel("Same label").setSampleMimeType(MimeTypes.TEXT_VTT).build()
        val first = fmt.buildUpon().setId("one").build()
        val last = fmt.buildUpon().setId("two").build()
        val media = TrackGroup("allowed", first, fmt, last)
        val group = Tracks.Group(media, false,
            intArrayOf(C.FORMAT_HANDLED, C.FORMAT_UNSUPPORTED_SUBTYPE, C.FORMAT_HANDLED),
            booleanArrayOf(true, false, false))
        val audio = TrackGroup("audio", Format.Builder().setSampleMimeType(MimeTypes.AUDIO_AAC).build())
        val audioOverride = TrackSelectionOverride(audio, 0)
        val params = TrackSelectionParameters.DEFAULT.buildUpon().setOverrideForType(audioOverride)
            .setPreferredTextLanguage("zh-Hant").build()
        val tracks = Tracks(listOf(group))
        val next = checkNotNull(nextSubtitleTrackShortcut(tracks, params))
        check(next.format === last && next.parameters.overrides[media] == TrackSelectionOverride(media, 2)) {
            "C did not skip the unsupported same-name track"
        }
        val off = checkNotNull(nextSubtitleTrackShortcut(tracks, next.parameters))
        check(off.format == null && C.TRACK_TYPE_TEXT in off.parameters.disabledTrackTypes &&
            off.parameters.overrides[media] == next.parameters.overrides[media]) { "C Off lost the existing text override" }
        val cycle = checkNotNull(nextSubtitleTrackShortcut(tracks, off.parameters))
        check(cycle.format === first && C.TRACK_TYPE_TEXT !in cycle.parameters.disabledTrackTypes &&
            cycle.parameters.overrides[audio] == audioOverride &&
            cycle.parameters.preferredTextLanguages == params.preferredTextLanguages) { "C Off did not re-enable the first text track only" }
        val empty = params.buildUpon().setOverrideForType(TrackSelectionOverride(media, emptyList())).build()
        check(nextSubtitleTrackShortcut(tracks, empty)?.format === first) { "C ignored an explicit empty text selection" }
        val stale = TrackGroup("old-item", first, fmt, last)
        val outdated = params.buildUpon().setOverrideForType(TrackSelectionOverride(stale, 2)).build()
        check(nextSubtitleTrackShortcut(tracks, outdated)?.format === last) { "C advanced from a stale source override" }
        check(nextSubtitleTrackShortcut(Tracks.EMPTY, params) == null) { "C changed an item without tracks" }
    }

    private class Scenario(private val ins: Instrumentation, private val validated: Boolean) {
        private data class Attachment(
            val primary: MediaItem, val item: MediaItem, val receipt: ValidatedWebVttFixture,
        )

        private data class Text(val group: TrackGroup, val index: Int, val language: String?) {
            val override get() = TrackSelectionOverride(group, index)
        }

        fun run(clip: ByteArray) {
            val app = ins.targetContext
            val dir = Files.createTempDirectory(app.filesDir.toPath(), "viora-subtitle-c-")
            val setting = app.filesDir.toPath().resolve("native_subtitle_v1")
            var seeded = false
            try {
                // This runner requires a disposable synthetic profile. Never overwrite a saved preference.
                val saved = byteArrayOf(52, 10)
                Files.write(setting, saved, StandardOpenOption.CREATE_NEW)
                seeded = true
                val media = Files.write(dir.resolve("clip.mp4"), clip)
                val captions = SubtitleSmoke.writeCaptions(dir, "00:00:09.000")
                if (!validated) {
                    // Stock sidecars may not replay an already-started cue when a
                    // renderer is re-enabled after Off. Give the stock lane future
                    // cue boundaries to verify actual scheduled rendering as the
                    // timeline advances; the validated lane retains its one continuous
                    // 0–9 s cue and independently checks active-cue restoration.
                    for (caption in captions) {
                        val language = checkNotNull(caption.language)
                        check(language in setOf("en", "zh-Hans", "zh-Hant"))
                        val path = dir.resolve("$language.vtt")
                        check(caption.uri == Uri.fromFile(path.toFile()))
                        val schedule = buildString {
                            append("WEBVTT\n\n")
                            for (second in 0..8) {
                                append("00:00:0").append(second).append(".000 --> 00:00:0")
                                    .append(second).append(".900\nTV-").append(language).append("\n\n")
                            }
                        }
                        Files.write(path, schedule.encodeToByteArray(), StandardOpenOption.WRITE,
                            StandardOpenOption.TRUNCATE_EXISTING)
                    }
                }
                for (first in listOf(true, false)) {
                    if (validated && !first) {
                        check(SubtitleSmoke.writeCaptions(dir, "00:00:09.000") == captions) {
                            "reopened fixture changed the three caption identities"
                        }
                    }
                    val activity = ins.startActivitySync(Intent(app, PlaybackActivity::class.java)
                        .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
                        .putExtra(VIDEO_URI, Uri.fromFile(media.toFile()).toString())
                        .putExtra(PREVIEW_RESUME_TICKS, 0L))
                    var sidecars: SubtitleCueEventProbe? = null
                    try {
                        val video = activity.findViewById<PlayerView>(R.id.video)
                        await("focused synthetic picture") {
                            video.player?.playbackState == Player.STATE_READY && video.useController &&
                                video.isFocused && activity.hasWindowFocus()
                        }
                        val player = checkNotNull(ui { video.player })
                        if (first) {
                            val before = ui { player.trackSelectionParameters }
                            pressC()
                            check(ui { before == player.trackSelectionParameters }) { "C changed a video without text" }
                        }
                        val attachment = if (validated) validateSidecars(dir, player, captions, first) else null
                        ui {
                            if (first) sidecars = runCatching { SubtitleCueEventProbe.attach(player, captions) }.getOrNull()
                            if (attachment == null) {
                                player.setMediaItem(checkNotNull(player.currentMediaItem)
                                    .buildUpon().setSubtitleConfigurations(captions).build())
                            } else {
                                check(player.currentMediaItem === attachment.primary)
                                val source = checkNotNull(attachment.receipt.take(attachment.item))
                                check(source.mediaItem === attachment.item && attachment.receipt.take(attachment.item) == null) {
                                    "validated subtitle source lost exact one-shot item identity"
                                }
                                (player as ExoPlayer).setMediaSource(source)
                            }
                            player.prepare()
                            player.play()
                        }
                        val stage = if (first) "initial" else "reopened"
                        awaitOffOnPicture(stage, activity, video, player)
                        if (validated) check(ui {
                            // Media3 prefixes Format.id, but lowercases only its language tag.
                            val expected = setOf("1:fixture-en" to "en", "2:fixture-zh-Hans" to "zh-hans",
                                "3:fixture-zh-Hant" to "zh-hant")
                            val actual = text(player).map { it.group.getFormat(it.index).id to it.language }
                            actual.size == expected.size && actual.toSet() == expected
                        }) { "validated fixture lost one of its three exact renderer identities" }
                        if (first) verifyC(activity, video, player, sidecars)
                        check(Files.readAllBytes(setting).contentEquals(saved)) { "C changed the persisted preset" }
                    } finally {
                        ui {
                            runCatching { sidecars?.detach() }
                            activity.finish()
                        }
                        ins.waitForIdleSync()
                    }
                }
            } finally {
                if (seeded) Files.deleteIfExists(setting)
                dir.toFile().deleteRecursively()
            }
        }

        private fun validateSidecars(
            dir: Path, player: Player, captions: List<MediaItem.SubtitleConfiguration>, first: Boolean,
        ): Attachment {
            val primary = ui { checkNotNull(player.currentMediaItem) }
            val item = primary.buildUpon().setSubtitleConfigurations(captions).build()
            // The Instrumentation runner is already a worker, and issue() refuses main-thread reads.
            if (first) verifyReceiptRejections(dir, item, captions)
            val receipt = checkNotNull(ValidatedWebVttFixture.issue(dir.toFile(), item)) {
                "could not validate the three owned caption snapshots"
            }
            val equalCopy = item.buildUpon().build()
            check(equalCopy == item && equalCopy !== item && receipt.take(equalCopy) == null) {
                "an equal MediaItem reused the original subtitle receipt"
            }
            // The original file URIs now identify analytics only; Media3 must read owned bytes.
            for (caption in captions) Files.delete(File(checkNotNull(caption.uri.path)).toPath())
            return Attachment(primary, item, receipt)
        }

        private fun verifyReceiptRejections(
            dir: Path, item: MediaItem, captions: List<MediaItem.SubtitleConfiguration>,
        ) {
            check(ui {
                runCatching { ValidatedWebVttFixture.issue(dir.toFile(), item) }.exceptionOrNull() is IllegalStateException
            }) { "subtitle validation unexpectedly opened on the main thread" }
            val repeated = item.buildUpon().setSubtitleConfigurations(listOf(captions[0], captions[0], captions[2])).build()
            check(ValidatedWebVttFixture.issue(dir.toFile(), repeated) == null) {
                "duplicate caption identity admitted a subtitle receipt"
            }
            val malformed = "WEBVTT\n\n00:00:00.000 --> 00:00:09.000\nValid prefix\n\n" +
                "STYLE\n::cue { color: red; }\n\n"
            val broken = Files.write(dir.resolve("invalid.vtt"), malformed.encodeToByteArray())
            try {
                val invalid = MediaItem.SubtitleConfiguration.Builder(Uri.fromFile(broken.toFile()))
                    .setMimeType(MimeTypes.TEXT_VTT).setId("fixture-malformed").build()
                val mixed = item.buildUpon().setSubtitleConfigurations(captions.take(2) + invalid).build()
                check(ValidatedWebVttFixture.issue(dir.toFile(), mixed) == null) {
                    "malformed caption admitted a partial subtitle receipt"
                }
            } finally {
                Files.delete(broken)
            }
        }

        private fun verifyC(
            activity: android.app.Activity, video: PlayerView, player: Player, sidecars: SubtitleCueEventProbe?,
        ) {
            var seek = false
            val beforePause = ui {
                player.addListener(object : Player.Listener {
                    override fun onPositionDiscontinuity(a: Player.PositionInfo, b: Player.PositionInfo, reason: Int) {
                        if (reason == Player.DISCONTINUITY_REASON_SEEK) seek = true
                    }
                })
                val state = describeC(activity, video, player, seek)
                check(video.player === player && video.isFocused && activity.hasWindowFocus() &&
                    player.playWhenReady && player.playbackState != Player.STATE_ENDED) {
                    "C setup did not have a playing picture before K [$state]"
                }
                state
            }
            // Directly pausing Media3 can focus its auto-shown controls. Use the
            // ordinary native pause shortcut, which returns focus to the picture.
            press(KeyEvent.KEYCODE_K)
            awaitPauseSettled(player)
            val pos = ui {
                check(!seek && video.player === player && video.isFocused && activity.hasWindowFocus() &&
                    !player.playWhenReady && !player.isPlaying) {
                    "Native K did not leave a paused picture; before=$beforePause; after=${describeC(activity, video, player, seek)}"
                }
                player.currentPosition
            }
            val (before, beforeNegative) = ui {
                player.trackSelectionParameters to describeC(activity, video, player, seek)
            }
            ui {
                val down = SystemClock.uptimeMillis()
                for (event in listOf(
                    keyboard(down, KeyEvent.ACTION_UP), keyboard(down, KeyEvent.ACTION_DOWN, repeat = 1),
                    keyboard(down, KeyEvent.ACTION_DOWN, modifiers = KeyEvent.META_CTRL_ON),
                    keyboard(down, KeyEvent.ACTION_DOWN, modifiers = KeyEvent.META_SHIFT_ON),
                    keyboard(down, KeyEvent.ACTION_DOWN, flags = KeyEvent.FLAG_CANCELED),
                    keyboard(down, KeyEvent.ACTION_DOWN, flags = KeyEvent.FLAG_SOFT_KEYBOARD),
                    keyboard(down, KeyEvent.ACTION_DOWN, flags = KeyEvent.FLAG_FALLBACK),
                    keyboard(down, KeyEvent.ACTION_DOWN, source = InputDevice.SOURCE_GAMEPAD),
                )) activity.dispatchKeyEvent(event)
            }
            val afterNegative = ui {
                val state = describeC(activity, video, player, seek)
                check(before == player.trackSelectionParameters) {
                    "C accepted a gated key path; before=$beforeNegative; after=$state"
                }
                state
            }

            val ordered = ui { text(player) }
            for ((step, expected) in (ordered + listOf(null, ordered.first())).withIndex()) {
                val beforeC = ui { describeC(activity, video, player, seek) }
                // Android routes a real synthetic keyboard event to the front window exactly once.
                pressC()
                val failure = ui {
                    val now = player.trackSelectionParameters
                    val requested = now.overrides.values.filter { it.type == C.TRACK_TYPE_TEXT }
                    val off = C.TRACK_TYPE_TEXT in now.disabledTrackTypes
                    val reason = when {
                        seek -> "seek"
                        player.playWhenReady || player.isPlaying -> "pause"
                        kotlin.math.abs(player.currentPosition - pos) > 50 -> "position"
                        !video.isFocused || !activity.hasWindowFocus() -> "picture-focus"
                        expected == null && (!off || requested != listOf(ordered.last().override)) -> "off"
                        expected != null && (off || requested != listOf(expected.override)) -> "selection"
                        else -> null
                    }
                    reason?.let { "$it; beforeC=$beforeC; afterC=${describeC(activity, video, player, seek)}" }
                }
                check(failure == null) {
                    "C cycle step ${step + 1} failed: $failure; beforeNegative=$beforeNegative; afterNegative=$afterNegative"
                }
                if (expected == null) await("C Off retired the renderer and cues") {
                    player.currentTracks.groups.none { it.type == C.TRACK_TYPE_TEXT && it.isSelected } &&
                        player.currentCues.cues.isEmpty() && !player.playWhenReady
                }
            }
            val beforeResume = ui { describeC(activity, video, player, seek).also { player.play() } }
            val resumeCue = CueTrace()
            await("selected caption yielded a real Media3 cue", {
                "; beforeResume=$beforeResume; $resumeCue; ${eventDetail(sidecars, ordered.first())}"
            }) {
                val chosen = ordered.first()
                val cues = player.currentCues.cues
                val match = cues.any { it.text?.toString()?.equals("TV-${chosen.language}", ignoreCase = true) == true }
                val playing = player.isPlaying
                val picture = video.isFocused
                val pass = match && playing && !seek && picture
                resumeCue.record(activity, player, chosen, cues.isNotEmpty(), match, playing, picture, seek, pass)
                pass
            }
            val (playingAt, pressAt) = ui { player.currentPosition to SystemClock.elapsedRealtime() }
            pressC()
            val nextCue = CueTrace()
            await("playing C kept its timeline and produced the next subtitle cue", {
                "; $nextCue; ${eventDetail(sidecars, ordered[1])}"
            }) {
                val chosen = ordered[1]
                val advance = player.currentPosition - playingAt
                val elapsed = SystemClock.elapsedRealtime() - pressAt
                val requested = player.trackSelectionParameters.overrides[chosen.group] == chosen.override
                val cues = player.currentCues.cues
                val match = cues.any { it.text?.toString()?.equals("TV-${chosen.language}", ignoreCase = true) == true }
                val playing = player.isPlaying
                val picture = video.isFocused
                val pass = requested && match && player.playWhenReady && playing &&
                    advance in -50L..(elapsed + 250) && !seek && picture && activity.hasWindowFocus()
                nextCue.record(activity, player, chosen, cues.isNotEmpty(), match, playing, picture, seek, pass)
                pass
            }
            ui { player.pause() }

            // Existing stock Media3 controls and focusable popup own their keys.
            val gear = checkNotNull(video.findViewById<android.view.View>(androidx.media3.ui.R.id.exo_settings))
            val route = ArrayList<String>(4)
            var downs = 0
            var rights = 0
            repeat(4) {
                val routeKey = ui {
                    val key = when {
                        gear.isFocused -> null
                        // Stock reaches CC with three DOWNs on both API36 TV images.
                        // Use only its live RIGHT neighbor instead of another ineffective DOWN.
                        rights == 0 && (validated ||
                            (it == 3 && downs == 3 && gear.isFocusable && gear.isEnabled)) &&
                            video.player === player && hasSettingsRightNeighbor(activity, video, gear) ->
                            KeyEvent.KEYCODE_DPAD_RIGHT
                        else -> KeyEvent.KEYCODE_DPAD_DOWN
                    }
                    val planned = when (key) {
                        null -> "AlreadyFocused"
                        KeyEvent.KEYCODE_DPAD_RIGHT -> "Right"
                        else -> "Down"
                    }
                    route.add("next=$planned " + settingsFocus(activity, video, player, gear))
                    key
                }
                if (routeKey != null) {
                    if (routeKey == KeyEvent.KEYCODE_DPAD_RIGHT) rights++ else downs++
                    press(routeKey)
                }
            }
            var firstWait: String? = null
            var lastWait: String? = null
            await("D-pad reached existing Media3 settings", {
                "; downs=$downs rights=$rights slots=$route firstWait=$firstWait lastWait=$lastWait"
            }) {
                val reached = gear.isFocused && gear.isShown
                if (!reached) {
                    val state = settingsFocus(activity, video, player, gear)
                    if (firstWait == null) firstWait = state
                    lastWait = state
                }
                reached
            }
            val beforeGear = ui { player.trackSelectionParameters }
            pressC()
            check(ui { gear.isFocused && beforeGear == player.trackSelectionParameters }) { "C stole the focused control" }
            press(KeyEvent.KEYCODE_DPAD_CENTER)
            await("D-pad opened existing Media3 popup", ::popup)
            pressC()
            check(ui { popup() && beforeGear == player.trackSelectionParameters }) { "C stole the settings popup" }
            press(KeyEvent.KEYCODE_BACK)
            await("existing Media3 popup closed") { !popup() }
        }

        // DOWN normally enters the controls; move horizontally only across the live CC/settings neighbor.
        private fun hasSettingsRightNeighbor(activity: android.app.Activity, video: PlayerView, gear: View) =
            runCatching {
                if (!activity.hasWindowFocus() || !video.hasWindowFocus() || !gear.isShown || gear.isFocused) {
                    return@runCatching false
                }
                val subtitle = video.findViewById<View>(androidx.media3.ui.R.id.exo_subtitle) ?: return@runCatching false
                subtitle.isShown && subtitle.isFocused && video.findFocus() === subtitle &&
                    subtitle.focusSearch(View.FOCUS_RIGHT) === gear
            }.getOrDefault(false)

        // Read only from the existing gear checks. No view IDs, text, coordinates or actions leave the probe.
        private fun settingsFocus(activity: android.app.Activity, video: PlayerView, player: Player, gear: View) =
            runCatching {
                val window = activity.hasWindowFocus() && video.hasWindowFocus()
                val focused = if (window) video.findFocus() else null
                val controller = video.findViewById<View>(androidx.media3.ui.R.id.exo_controller)
                val focus = when {
                    focused == null -> "NoWindowOrFocus"
                    focused === video -> "Picture"
                    focused === gear && gear.isShown -> "Settings"
                    focused.isShown && focused.id == androidx.media3.ui.R.id.exo_play_pause -> "PlayPause"
                    focused.isShown && focused.id == androidx.media3.ui.R.id.exo_subtitle -> "Subtitle"
                    focused.isShown && controller?.findFocus() === focused -> "OtherVisibleControl"
                    else -> "OtherFocus"
                }
                val playback = when {
                    player.playbackState == Player.STATE_ENDED -> "Ended"
                    player.isPlaying -> "Playing"
                    player.playWhenReady -> "WaitingToPlay"
                    else -> "Paused"
                }
                "focus=$focus window=$window gearShown=${gear.isShown} gearFocused=${gear.isFocused} " +
                    "controllerShown=${controller?.isShown == true} controllerFull=${video.isControllerFullyVisible} " +
                    "samePlayer=${video.player === player} playback=$playback"
            }.getOrDefault("Unavailable")

        private fun eventDetail(sidecars: SubtitleCueEventProbe?, chosen: Text): String =
            runCatching { ui { sidecars?.summary(chosen.group.getFormat(chosen.index).id) } }
                .getOrNull() ?: "sidecarEventsUnavailable"

        // Fixed bounded fields from the owned fixture, never track names or URIs.
        private fun describeC(activity: android.app.Activity, video: PlayerView, player: Player, seek: Boolean) =
            runCatching {
                val groups = player.currentTracks.groups
                val choices = text(player).take(99)
                val parameters = player.trackSelectionParameters
                val selected = choices.indices.filter { i ->
                    val choice = choices[i]
                    groups.any { it.mediaTrackGroup == choice.group && it.isTrackSelected(choice.index) }
                }
                val requested = choices.indices.filter { i ->
                    parameters.overrides[choices[i].group] == choices[i].override
                }
                "samePlayer=${video.player === player} picture=${video.isFocused} " +
                    "controllerChild=${video.focusedChild != null} window=${activity.hasWindowFocus()} " +
                    "pwr=${player.playWhenReady} playing=${player.isPlaying} seek=$seek " +
                    "posMs=${player.currentPosition.coerceIn(-1L, 10_001L)} " +
                    "off=${C.TRACK_TYPE_TEXT in parameters.disabledTrackTypes} " +
                    "selected=${selected.take(6)} requested=${requested.take(6)}"
            }.getOrDefault("snapshotUnavailable")

        // Cumulative diagnostics for the original polling window, not additional gates.
        // Track numbers/flags only: never include cue contents, URLs or external values.
        private class CueTrace {
            private var ever = 0
            private var last = 0
            private var firstMs: Long? = null
            private var lastMs = -1L
            private var maxMs = -1L
            private var durationMs = -1L
            private var state = 0

            fun record(
                activity: android.app.Activity, player: Player, chosen: Text,
                anyCue: Boolean, cue: Boolean, playing: Boolean, picture: Boolean, seek: Boolean, pass: Boolean,
            ) {
                runCatching {
                    lastMs = player.currentPosition.coerceIn(-1L, 10_001L)
                    if (firstMs == null) firstMs = lastMs
                    maxMs = maxOf(maxMs, lastMs)
                    durationMs = player.duration.coerceIn(-1L, 10_001L)
                    state = player.playbackState.coerceIn(0, 4)
                    val selected = player.currentTracks.groups.any {
                        it.mediaTrackGroup == chosen.group && it.isTrackSelected(chosen.index)
                    }
                    val requested = player.trackSelectionParameters.overrides[chosen.group] == chosen.override
                    val flags = listOf(anyCue, cue, selected, requested, player.playWhenReady, playing,
                        picture, activity.hasWindowFocus(), !seek, pass)
                    last = 0
                    for ((i, seen) in flags.withIndex()) if (seen) last = last or (1 shl i)
                    ever = ever or last
                }
            }

            override fun toString(): String {
                val names = listOf("anyCue", "expectedCue", "expectedSelected", "expectedRequested",
                    "pwr", "playing", "picture", "window", "noSeek", "predicateTogether")
                fun decode(mask: Int) = names.filterIndexed { i, _ -> mask and (1 shl i) != 0 }
                return "ever=${decode(ever)} last=${decode(last)} firstMs=$firstMs lastMs=$lastMs " +
                    "maxMs=$maxMs durationMs=$durationMs state=$state"
            }
        }

        private fun text(player: Player): List<Text> = buildList {
            for (group in player.currentTracks.groups) {
                if (group.type != C.TRACK_TYPE_TEXT) continue
                for (i in 0 until group.length) if (group.isTrackSupported(i)) {
                    add(Text(group.mediaTrackGroup, i, group.getTrackFormat(i).language))
                }
            }
        }

        private fun popup(): Boolean = WindowInspector.getGlobalWindowViews().any { root ->
            root.hasWindowFocus() &&
                root.findViewById<android.view.View>(androidx.media3.ui.R.id.exo_settings_listview)?.isShown == true
        }

        private fun press(code: Int) {
            ins.sendKeyDownUpSync(code)
            ins.waitForIdleSync()
        }

        private fun pressC() {
            val down = SystemClock.uptimeMillis()
            ins.sendKeySync(keyboard(down, KeyEvent.ACTION_DOWN))
            ins.sendKeySync(keyboard(down, KeyEvent.ACTION_UP))
            ins.waitForIdleSync()
        }

        private fun keyboard(
            down: Long, action: Int, repeat: Int = 0, modifiers: Int = 0, flags: Int = 0,
            source: Int = InputDevice.SOURCE_KEYBOARD,
        ) = KeyEvent(down, SystemClock.uptimeMillis(), action, KeyEvent.KEYCODE_C, repeat, modifiers,
            KeyCharacterMap.VIRTUAL_KEYBOARD, 0, flags, source)

        private enum class OffFocus { WAIT, PICTURE, CONTROLS }

        private fun awaitOffOnPicture(stage: String, activity: android.app.Activity, video: PlayerView, player: Player) {
            val end = SystemClock.uptimeMillis() + 5_000
            var backSent = false
            do {
                val status = ui {
                    if (activity.isFinishing || activity.isDestroyed || video.player !== player ||
                        !activity.hasWindowFocus() || !video.hasWindowFocus()) return@ui OffFocus.WAIT
                    val ready = text(player).size == 3 &&
                        C.TRACK_TYPE_TEXT in player.trackSelectionParameters.disabledTrackTypes &&
                        player.currentCues.cues.isEmpty() && player.isPlaying && player.currentPosition >= 150
                    when {
                        !ready -> OffFocus.WAIT
                        video.isFocused -> OffFocus.PICTURE
                        video.focusedChild?.let { it.isShown && it.hasFocus() } == true -> OffFocus.CONTROLS
                        else -> OffFocus.WAIT
                    }
                }
                if (status == OffFocus.PICTURE) return
                // The harness adds sidecars by replacing the item. If the actual
                // visible controller keeps focus, use the same Back a viewer uses.
                // Never force focus, retry Back, or reopen/extend the readiness window.
                if (!backSent && status == OffFocus.CONTROLS && SystemClock.uptimeMillis() < end) {
                    backSent = true
                    ins.sendKeyDownUpSync(KeyEvent.KEYCODE_BACK)
                }
                SystemClock.sleep(30)
            } while (SystemClock.uptimeMillis() < end)
            error("$stage persisted Off with all three caption tracks [backSent=$backSent ${offReadiness(activity, video, player)}]")
        }

        // Failure observations only: never change the C predicate or wait.
        private fun offReadiness(activity: android.app.Activity, video: PlayerView, player: Player): String {
            val preset = runCatching {
                val value = PlaybackSetting.SUBTITLE.read(activity.filesDir)
                "presetReadable=${value.readable} presetOff=${value.value == 4}"
            }.getOrDefault("presetUnavailable")
            val playback = runCatching {
                ui {
                    val textGroups = player.currentTracks.groups.filter { it.type == C.TRACK_TYPE_TEXT }
                    val configured = player.currentMediaItem?.localConfiguration?.subtitleConfigurations?.size ?: 0
                    "sidecars=${configured.coerceIn(0, 99)} supportedText=${text(player).size.coerceIn(0, 99)} " +
                        "selectedTextGroups=${textGroups.count { it.isSelected }.coerceIn(0, 99)} " +
                        "disabled=${C.TRACK_TYPE_TEXT in player.trackSelectionParameters.disabledTrackTypes} " +
                        "cues=${player.currentCues.cues.size.coerceIn(0, 99)} " +
                        "state=${player.playbackState.coerceIn(0, 4)} errorCode=${player.playerError?.errorCode ?: 0} " +
                        "playWhenReady=${player.playWhenReady} playing=${player.isPlaying} " +
                        "posMs=${player.currentPosition.coerceIn(-1L, 10_001L)} " +
                        "durationMs=${player.duration.coerceIn(-1L, 10_001L)} " +
                        "samePlayer=${video.player === player} picture=${video.isFocused} " +
                        "controllerChild=${video.focusedChild != null} window=${activity.hasWindowFocus()}"
                }
            }.getOrDefault("playerSnapshotUnavailable")
            return "$preset $playback"
        }

        /**
         * The app thread shows the position from before the pause until the playback thread has answered it, which
         * on a slow emulator is later than the key's idle sync. A player message is delivered after that answer.
         */
        private fun awaitPauseSettled(player: Player) {
            var answered = false
            ui {
                (player as ExoPlayer).createMessage { _, _ -> answered = true }
                    .setLooper(android.os.Looper.getMainLooper()).send()
            }
            await("playback thread answered the pause") { answered }
            var last = -1L
            var steady = 0
            await("paused position came to rest") {
                val now = player.currentPosition
                steady = if (now == last) steady + 1 else 0
                last = now
                steady >= 5
            }
        }

        private fun await(message: String, condition: () -> Boolean) =
            await(message, { "" }, condition)

        private fun await(message: String, detail: () -> String, condition: () -> Boolean) {
            val end = SystemClock.uptimeMillis() + 5_000
            do {
                if (ui(condition)) return
                SystemClock.sleep(30)
            } while (SystemClock.uptimeMillis() < end)
            error(message + detail())
        }

        private fun <T> ui(block: () -> T): T {
            val task = FutureTask(Callable { block() })
            ins.runOnMainSync(task)
            return task.get()
        }
    }
}
