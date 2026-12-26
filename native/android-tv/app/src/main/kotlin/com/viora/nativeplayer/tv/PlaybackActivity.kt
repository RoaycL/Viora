package com.viora.nativeplayer.tv

import android.app.ActivityManager
import android.app.AlertDialog
import android.content.Intent
import android.content.pm.PackageManager
import android.graphics.drawable.GradientDrawable
import android.net.Uri
import android.os.Bundle
import android.os.CancellationSignal
import android.os.SystemClock
import android.text.format.DateUtils
import android.util.Log
import android.util.TypedValue
import android.view.KeyEvent
import android.view.View
import android.view.ViewGroup
import android.widget.TextView
import android.widget.Toast
import androidx.activity.ComponentActivity
import androidx.activity.addCallback
import androidx.media3.common.AudioAttributes
import androidx.media3.common.C
import androidx.media3.common.MediaItem
import androidx.media3.common.PlaybackException
import androidx.media3.common.Player
import androidx.media3.common.Tracks
import androidx.media3.common.util.UnstableApi
import androidx.media3.exoplayer.DefaultLoadControl
import androidx.media3.exoplayer.ExoPlayer
import androidx.media3.ui.DefaultTrackNameProvider
import androidx.media3.ui.PlayerView
import kotlin.math.roundToInt

private const val CHECKPOINT_MS = 2_000L

@androidx.annotation.OptIn(UnstableApi::class)
class PlaybackActivity : ComponentActivity() {
    private lateinit var video: PlayerView
    private lateinit var error: TextView
    private var active: ExoPlayer? = null
    private var offline: OfflinePlayback? = null
    private var scopedMedia = false
    private var resume: ResumeSession? = null
    private var canReportPreviewStop = false
    private var lookup: CancellationSignal? = null
    private var prompt: AlertDialog? = null
    private var currentKey: String? = null
    private var positionMs = 0L
    private var autoPlay = true
    private var playbackGeneration = 0L
    private val back = TvBack()
    private lateinit var seekPreview: TvSeekPreview
    private lateinit var preview: TextView

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.playback)
        offline = OfflineDownloads.take(intent.action)
        scopedMedia = offline?.scoped == true
        video = findViewById(R.id.video)
        error = findViewById(R.id.error)
        preview = findViewById(R.id.seek_preview)
        video.addOnLayoutChangeListener { _, l, _, r, _, oldL, _, oldR, _ ->
            if (r - l != oldR - oldL && r > l) sizePreview((r - l) / 1920f)
        }
        currentKey = savedInstanceState?.getString("resumeKey")
        positionMs = savedInstanceState?.getLong("positionMs") ?: 0L
        autoPlay = savedInstanceState?.getBoolean("autoPlay", true) ?: true
        onBackPressedDispatcher.addCallback(this) {
            val accepted = back.system(SystemClock.uptimeMillis(), KeyEvent.KEYCODE_BACK)
            traceTvBack { "player system callback accepted=$accepted" }
            if (accepted) handleBack()
        }
    }

    override fun onStart() {
        super.onStart()
        val source = offline?.uri?.toString() ?: intent.getStringExtra(VIDEO_URI)
        if (source.isNullOrBlank()) {
            fail(getString(R.string.invalid_file))
            return
        }
        try {
            RustCore.checkAbi()
        } catch (failure: LinkageError) {
            Log.e("VioraTV", "operation=playback stage=initialize_core outcome=failed code=${failure.javaClass.simpleName}")
            fail(getString(R.string.core_unavailable))
            return
        }
        val generation = ++playbackGeneration
        fun start(choices: Map<PlaybackSetting, PlaybackSetting.Choice>) {
            runOnUiThread {
                if (generation != playbackGeneration || isFinishing || isDestroyed) return@runOnUiThread
                try {
                    startPlayback(source, choices)
                } catch (failure: RuntimeException) {
                    // Builder and prepare can fail before the listener is registered.
                    Log.e("VioraTV", "operation=playback stage=initialize outcome=failed code=${failure.javaClass.simpleName}")
                    fail(getString(R.string.initialization_error))
                }
            }
        }
        if (offline != null) {
            start(PlaybackSetting.entries.associateWith { PlaybackSetting.Choice(it.default, true) })
        } else {
            PlaybackSetting.load(filesDir, ::start)
        }
    }

    private fun startPlayback(source: String, choices: Map<PlaybackSetting, PlaybackSetting.Choice>) {
        val started = SystemClock.elapsedRealtime()
        error.visibility = View.GONE
        video.visibility = View.VISIBLE
        if (choices.values.any { !it.readable }) {
            Toast.makeText(this, R.string.playback_setting_read_failed, Toast.LENGTH_LONG).show()
        }
        val step = RustCore.preferredSeekMs(choices.getValue(PlaybackSetting.SEEK_SECONDS).value)
        val requested = choices.getValue(PlaybackSetting.BUFFER_MIB).value
        val manager = getSystemService(ActivityManager::class.java)
        val memory = ActivityManager.MemoryInfo().also { manager?.getMemoryInfo(it) }
        val tv = packageManager.hasSystemFeature(PackageManager.FEATURE_LEANBACK)
        val target = RustCore.playbackBufferBytes(
            requested, Runtime.getRuntime().maxMemory(), memory.totalMem, manager?.isLowRamDevice == true, tv,
        )
        // Media3 treats -1 as automatic sizing. A rejected Rust policy must not silently opt out.
        if (step <= 0 || target <= 0) {
            Log.e("VioraTV", "operation=playback stage=buffer_policy outcome=rejected")
            fail(getString(R.string.initialization_error))
            return
        }
        // Stable ExoController: a time ceiling plus the heap-aware byte target, not a preallocation.
        val loadControl = DefaultLoadControl.Builder()
            .setBufferDurationsMs(15_000, (if (tv) 10 else 60) * 60_000, 1_000, 2_500)
            .setTargetBufferBytes(target)
            .setPrioritizeTimeOverSizeThresholds(false)
            .build()
        seekPreview = TvSeekPreview(step, RustCore::seekMs)
        val player = ExoPlayer.Builder(this)
            .setLoadControl(loadControl)
            .setAudioAttributes(AudioAttributes.DEFAULT, true)
            .setHandleAudioBecomingNoisy(true)
            .setSeekBackIncrementMs(step)
            .setSeekForwardIncrementMs(step)
            .build()
        active = player
        video.useController = false
        video.player = player
        video.requestFocus()
        // Only the non-exported player, launched by the in-process debug catalog,
        // accepts synthetic progress. It never writes a file or account bookmark.
        val previewTicks = if (offline == null && (applicationInfo.flags and
            android.content.pm.ApplicationInfo.FLAG_DEBUGGABLE) != 0 && intent.hasExtra(PREVIEW_RESUME_TICKS)
        ) intent.getLongExtra(PREVIEW_RESUME_TICKS, -1L) else null
        val subtitles = SubtitlePreference(choices.getValue(PlaybackSetting.SUBTITLE).value)
        video.setShowSubtitleButton(false)
        player.addListener(object : Player.Listener {
            private var previewStarted = false
            private var firstFrame = true
            private var warnedAudio = false

            override fun onRenderedFirstFrame() {
                if (active !== player || !firstFrame) return
                firstFrame = false
                Log.i("VioraTV", "first_frame elapsedMs=${SystemClock.elapsedRealtime() - started}")
            }

            override fun onPlaybackStateChanged(playbackState: Int) {
                if (active !== player) return
                when (playbackState) {
                    Player.STATE_READY -> if (offline != null) {
                        if (!previewStarted) {
                            previewStarted = true
                            // The synthetic copy has no Flutter, local or provider bookmark.
                            resume = ResumeSession(0L) {}
                            video.useController = true
                            video.requestFocus()
                            player.playWhenReady = true
                            showOnPicture()
                        }
                    } else if (previewTicks != null) {
                        if (!previewStarted) {
                            previewStarted = true // Seek can trigger another READY callback.
                            val fromMs = RustCore.providerResumeMs(previewTicks, player.duration, player.isCurrentMediaItemSeekable)
                            // Unknown progress and a genuine zero both play from the start.
                            // Only a classified bookmark may authorize replacing server progress.
                            canReportPreviewStop = fromMs >= 0L
                            if (!canReportPreviewStop) Log.w("VioraTV", "preview_bookmark_unusable playback_only")
                            resume = ResumeSession(fromMs) {}
                            if (fromMs > 0L) player.seekTo(fromMs)
                            video.useController = true
                            video.requestFocus()
                            player.playWhenReady = true
                            showOnPicture()
                        }
                    } else if (lookup == null) {
                        lookup = LocalResume.load(applicationContext, Uri.parse(source)) { key, session ->
                            if (active === player && !isFinishing) chooseStart(player, key, session)
                        }
                    }
                    Player.STATE_ENDED -> resume?.ended()
                }
            }

            override fun onIsPlayingChanged(isPlaying: Boolean) {
                if (active !== player) return
                video.keepScreenOn = isPlaying
                video.removeCallbacks(checkpoint)
                if (isPlaying) {
                    resume?.playing()
                    video.postDelayed(checkpoint, CHECKPOINT_MS)
                } else if (player.playbackState != Player.STATE_ENDED) {
                    resume?.sample(player.currentPosition)
                }
            }

            override fun onPositionDiscontinuity(
                oldPosition: Player.PositionInfo,
                newPosition: Player.PositionInfo,
                reason: Int,
            ) {
                if (active === player && reason == Player.DISCONTINUITY_REASON_SEEK) {
                    // An explicit controller seek must supersede a pending remote preview.
                    cancelPreview()
                    resume?.seek(newPosition.positionMs)
                }
            }

            override fun onPlayerError(failure: PlaybackException) {
                if (active !== player) return
                Log.e("VioraTV", "playback_failed code=${failure.errorCodeName}")
                fail(getString(R.string.playback_error, failure.errorCodeName))
            }

            override fun onTracksChanged(tracks: Tracks) {
                if (active !== player || tracks.isEmpty) return
                if (!tracks.isTypeSupported(C.TRACK_TYPE_VIDEO)) {
                    Log.w("VioraTV", "no_supported_video_track")
                    fail(getString(R.string.unsupported_video))
                    return
                }
                video.setShowSubtitleButton(tracks.isTypeSupported(C.TRACK_TYPE_TEXT))
                if (!subtitles.applyOnce(player, tracks)) {
                    Log.w("VioraTV", "operation=playback stage=subtitle_preference outcome=rejected")
                    Toast.makeText(this@PlaybackActivity, R.string.subtitle_unavailable, Toast.LENGTH_LONG).show()
                }
                if (!warnedAudio && tracks.containsType(C.TRACK_TYPE_AUDIO) &&
                    !tracks.isTypeSupported(C.TRACK_TYPE_AUDIO)) {
                    warnedAudio = true
                    Toast.makeText(this@PlaybackActivity, R.string.unsupported_audio, Toast.LENGTH_LONG).show()
                }
            }
        })
        // Resolve the real duration and seekability before offering a saved position.
        val sourceSnapshot = offline
        if (sourceSnapshot != null) player.setMediaSource(sourceSnapshot.source)
        else player.setMediaItem(MediaItem.fromUri(Uri.parse(source)))
        player.prepare()
    }

    private val checkpoint = object : Runnable {
        override fun run() {
            val player = active ?: return
            if (!player.isPlaying) return
            resume?.sample(player.currentPosition)
            video.postDelayed(this, CHECKPOINT_MS)
        }
    }

    private fun chooseStart(player: ExoPlayer, key: String?, session: ResumeSession) {
        val returning = key != null && key == currentKey
        val saved = if (returning) positionMs else session.positionMs
        val seekable = player.isCurrentMediaItemSeekable
        val start = RustCore.localResumeMs(saved, player.duration, seekable)
        fun begin(fromMs: Long, restart: Boolean = false) {
            if (active !== player || isFinishing) return
            currentKey = key
            resume = session.forPlayback(seekable)
            positionMs = fromMs
            if (restart) session.seek(0L)
            if (fromMs > 0L) player.seekTo(fromMs)
            video.useController = true
            video.requestFocus()
            player.playWhenReady = !returning || autoPlay
            showOnPicture()
        }

        if (key == null) {
            Toast.makeText(this, R.string.resume_unavailable, Toast.LENGTH_LONG).show()
        } else if (!seekable && saved > 0L) {
            Toast.makeText(this, R.string.resume_not_seekable, Toast.LENGTH_LONG).show()
        }
        if (start == 0L || returning) {
            begin(start)
            return
        }
        prompt = AlertDialog.Builder(this)
            .setTitle(R.string.resume_title)
            .setMessage(getString(R.string.resume_message, DateUtils.formatElapsedTime(start / 1_000)))
            .setPositiveButton(R.string.resume_continue) { _, _ -> begin(start) }
            .setNegativeButton(R.string.resume_restart) { _, _ -> begin(0L, restart = true) }
            .setNeutralButton(android.R.string.cancel) { _, _ -> if (active === player) finish() }
            .setOnCancelListener { if (active === player) finish() }
            .show().also { it.getButton(AlertDialog.BUTTON_POSITIVE).requestFocus() }
    }

    private fun fail(message: String) {
        closeScopedPlayback()
        releasePlayer()
        video.visibility = View.GONE
        error.text = message
        error.visibility = View.VISIBLE
    }

    override fun onSaveInstanceState(outState: Bundle) {
        super.onSaveInstanceState(outState)
        if (scopedMedia) return
        checkpointNow()
        outState.putString("resumeKey", currentKey)
        outState.putLong("positionMs", positionMs)
        outState.putBoolean("autoPlay", autoPlay)
    }

    private fun checkpointNow() {
        val player = active ?: return
        val session = resume ?: return
        if (player.playbackState == Player.STATE_ENDED) session.ended()
        else session.sample(player.currentPosition)
        positionMs = session.positionMs
        autoPlay = player.playWhenReady
    }

    override fun onStop() {
        ++playbackGeneration
        closeScopedPlayback()
        releasePlayer()
        super.onStop()
    }

    private fun closeScopedPlayback() {
        val playable = offline?.takeIf { it.scoped } ?: return
        offline = null
        playable.closeScoped()
    }

    private fun releasePlayer() {
        val player = active
        checkpointNow()
        active = null
        canReportPreviewStop = false
        lookup?.cancel()
        lookup = null
        prompt?.dismiss()
        prompt = null
        video.removeCallbacks(checkpoint)
        cancelPreview()
        back.reset()
        video.keepScreenOn = false
        if (player != null) {
            resume?.stop(positionMs)
            resume = null
            video.player = null
            player.release()
        }
    }

    private fun handleBack() {
        if (error.visibility != View.VISIBLE &&
            (video.isControllerFullyVisible || video.focusedChild != null || preview.isShown)) {
            preview.visibility = View.GONE
            video.hideController()
            video.requestFocus()
        } else {
            finishPlayback()
        }
    }

    private fun finishPlayback() {
        if (isFinishing) return
        if (scopedMedia) {
            closeScopedPlayback()
            releasePlayer()
            finish()
            return
        }
        cancelPreview()
        val player = active
        if (player != null && canReportPreviewStop && error.visibility != View.VISIBLE) {
            val position = player.currentPosition
            if (position > 0L && position <= player.duration) {
                setResult(RESULT_OK, Intent().putExtra(PREVIEW_STOP_POSITION_MS, position))
            } else {
                Log.w("VioraTV", "preview_stop_skipped positionMs=$position durationMs=${player.duration}")
            }
        }
        finish()
    }

    // Flutter's TV canvas is 1920 wide. Use its low-power panel without sampling video.
    private fun sizePreview(scale: Float) {
        fun px(value: Int) = (value * scale).roundToInt()
        preview.setTextSize(TypedValue.COMPLEX_UNIT_PX, 44 * scale)
        preview.background = GradientDrawable().apply {
            cornerRadius = 24 * scale
            setColor(0xDC292B32.toInt())
            setStroke(px(1).coerceAtLeast(1), 0x17FFFFFF)
        }
        preview.setPadding(px(37), px(21), px(37), px(21))
    }

    private fun showOnPicture() {
        // An OSD can be visible without moving focus into its buttons.
        if (video.controllerShowTimeoutMs != 5_000) video.controllerShowTimeoutMs = 5_000
        video.showController()
        // Media3 focuses Play/Pause on show and normally prefers children on requestFocus.
        // Reclaim just this request for the picture; leave control navigation unchanged.
        val previous = video.descendantFocusability
        try {
            video.descendantFocusability = ViewGroup.FOCUS_BEFORE_DESCENDANTS
            video.requestFocus()
        } finally {
            video.descendantFocusability = previous
        }
    }

    private fun showPreview(ms: Long) {
        showOnPicture()
        preview.text = previewClock(ms)
        preview.visibility = View.VISIBLE
        video.removeCallbacks(commitSeek)
        video.postDelayed(commitSeek, TvSeekPreview.DEBOUNCE_MS)
    }

    private val commitSeek = Runnable {
        val target = seekPreview.take() ?: return@Runnable
        preview.visibility = View.GONE
        val player = active ?: return@Runnable
        if (isFinishing || resume == null) return@Runnable
        if (player.isCurrentMediaItemSeekable) player.seekTo(target)
        else Toast.makeText(this, R.string.cannot_seek, Toast.LENGTH_SHORT).show()
    }

    private fun cancelPreview() {
        video.removeCallbacks(commitSeek)
        if (::seekPreview.isInitialized) seekPreview.take()
        preview.visibility = View.GONE
    }

    override fun dispatchKeyEvent(event: KeyEvent): Boolean {
        if (back.dispatch(event, ::handleBack)) return true
        val player = active
        if (player == null || resume == null) return super.dispatchKeyEvent(event)
        val key = event.keyCode
        val firstDown = event.action == KeyEvent.ACTION_DOWN && event.repeatCount == 0
        val sign = when (key) {
            KeyEvent.KEYCODE_DPAD_LEFT, KeyEvent.KEYCODE_MEDIA_REWIND, KeyEvent.KEYCODE_J -> -1
            KeyEvent.KEYCODE_DPAD_RIGHT, KeyEvent.KEYCODE_MEDIA_FAST_FORWARD, KeyEvent.KEYCODE_L -> 1
            else -> 0
        }
        if (sign != 0 && event.action == KeyEvent.ACTION_UP) seekPreview.release(sign)
        // Focused Media3 buttons own their arrows and OK. Do not seek while navigating.
        if (video.focusedChild != null) return routeKey(event)
        if (video.isFocused && hasWindowFocus() && !isFinishing && !isDestroyed) {
            if (isAudioTrackShortcut(event)) {
                cycleAudioTrack(player)
                return true
            }
            if (isSubtitleTrackShortcut(event)) {
                cycleSubtitleTrack(player)
                return true
            }
        }
        // Match PlayerPage._digitOf: TV accepts 1–9 on either row, never 0.
        val digit = when (key) {
            in KeyEvent.KEYCODE_1..KeyEvent.KEYCODE_9 -> key - KeyEvent.KEYCODE_0
            in KeyEvent.KEYCODE_NUMPAD_1..KeyEvent.KEYCODE_NUMPAD_9 -> key - KeyEvent.KEYCODE_NUMPAD_0
            else -> 0
        }
        if (sign != 0 || digit != 0) {
            if (event.action != KeyEvent.ACTION_DOWN) return true
            if (!player.isCurrentMediaItemSeekable) {
                if (firstDown) Toast.makeText(this, R.string.cannot_seek, Toast.LENGTH_SHORT).show()
            } else if (sign != 0) {
                seekPreview.step(player.currentPosition, player.duration, sign, !firstDown, event.eventTime)
                    ?.let(::showPreview)
            } else if (firstDown) {
                seekPreview.tenth(digit, player.duration)?.let(::showPreview)
                    ?: Toast.makeText(this, R.string.duration_unknown, Toast.LENGTH_SHORT).show()
            }
            return true
        }
        when (key) {
            KeyEvent.KEYCODE_DPAD_CENTER, KeyEvent.KEYCODE_ENTER, KeyEvent.KEYCODE_NUMPAD_ENTER,
            KeyEvent.KEYCODE_BUTTON_A, KeyEvent.KEYCODE_SPACE, KeyEvent.KEYCODE_K,
            KeyEvent.KEYCODE_MEDIA_PLAY_PAUSE -> if (firstDown) {
                if (player.playbackState == Player.STATE_ENDED) {
                    player.seekTo(0L)
                    player.play()
                } else if (player.playWhenReady) player.pause() else player.play()
                showOnPicture()
            }
            // Like Flutter mediaStop, exit on the first press even if a seek preview is visible.
            KeyEvent.KEYCODE_MEDIA_STOP -> if (firstDown) finishPlayback()
            KeyEvent.KEYCODE_DPAD_DOWN, KeyEvent.KEYCODE_DPAD_UP -> if (firstDown) {
                video.controllerShowTimeoutMs = 0
                video.showController()
                video.findViewById<View>(androidx.media3.ui.R.id.exo_play_pause)?.requestFocus()
            }
            else -> return routeKey(event)
        }
        return true
    }

    private fun cycleAudioTrack(player: ExoPlayer) {
        if (!player.isCommandAvailable(Player.COMMAND_GET_TRACKS) ||
            !player.isCommandAvailable(Player.COMMAND_SET_TRACK_SELECTION_PARAMETERS)) return
        val parameters = player.trackSelectionParameters
        val override = nextAudioTrackOverride(player.currentTracks, player.audioFormat, parameters) ?: return
        player.trackSelectionParameters = parameters.buildUpon()
            .setOverrideForType(override).setTrackTypeDisabled(C.TRACK_TYPE_AUDIO, false).build()
        val format = override.mediaTrackGroup.getFormat(override.trackIndices.single())
        val label = DefaultTrackNameProvider(resources).getTrackName(format)
        Toast.makeText(this, getString(R.string.audio_shortcut_track, label), Toast.LENGTH_SHORT).show()
    }

    private fun cycleSubtitleTrack(player: ExoPlayer) {
        if (!player.isCommandAvailable(Player.COMMAND_GET_TRACKS) ||
            !player.isCommandAvailable(Player.COMMAND_SET_TRACK_SELECTION_PARAMETERS)) return
        val next = nextSubtitleTrackShortcut(player.currentTracks, player.trackSelectionParameters) ?: return
        player.trackSelectionParameters = next.parameters
        val label = next.format?.let { DefaultTrackNameProvider(resources).getTrackName(it) }
            ?: getString(R.string.subtitle_shortcut_off)
        Toast.makeText(this, getString(R.string.subtitle_shortcut_track, label), Toast.LENGTH_SHORT).show()
    }

    // Deliver only once. Unrelated keys belong to ComponentActivity.
    private fun routeKey(event: KeyEvent): Boolean = when (event.keyCode) {
        KeyEvent.KEYCODE_DPAD_UP, KeyEvent.KEYCODE_DPAD_DOWN, KeyEvent.KEYCODE_DPAD_LEFT,
        KeyEvent.KEYCODE_DPAD_RIGHT, KeyEvent.KEYCODE_DPAD_CENTER, KeyEvent.KEYCODE_ENTER,
        KeyEvent.KEYCODE_MEDIA_PLAY, KeyEvent.KEYCODE_MEDIA_PAUSE, KeyEvent.KEYCODE_MEDIA_PLAY_PAUSE,
        KeyEvent.KEYCODE_MEDIA_FAST_FORWARD, KeyEvent.KEYCODE_MEDIA_REWIND -> video.dispatchKeyEvent(event)
        else -> super.dispatchKeyEvent(event)
    }
}
