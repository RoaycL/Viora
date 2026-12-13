package com.viora.nativeplayer.tv

import android.app.AlertDialog
import android.net.Uri
import android.os.Bundle
import android.os.CancellationSignal
import android.os.SystemClock
import android.text.format.DateUtils
import android.util.Log
import android.view.KeyEvent
import android.view.View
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
import androidx.media3.exoplayer.ExoPlayer
import androidx.media3.ui.PlayerView

@androidx.annotation.OptIn(UnstableApi::class)
class PlaybackActivity : ComponentActivity() {
    private lateinit var video: PlayerView
    private lateinit var error: TextView
    private var active: ExoPlayer? = null
    private var resume: ResumeSession? = null
    private var lookup: CancellationSignal? = null
    private var prompt: AlertDialog? = null
    private var currentKey: String? = null
    private var positionMs = 0L
    private var autoPlay = true
    private var handledKey = KeyEvent.KEYCODE_UNKNOWN

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.playback)
        video = findViewById(R.id.video)
        error = findViewById(R.id.error)
        currentKey = savedInstanceState?.getString("resumeKey")
        positionMs = savedInstanceState?.getLong("positionMs") ?: 0L
        autoPlay = savedInstanceState?.getBoolean("autoPlay", true) ?: true
        onBackPressedDispatcher.addCallback(this) {
            if (video.isControllerFullyVisible && error.visibility != View.VISIBLE) video.hideController()
            else finish()
        }
    }

    override fun onStart() {
        super.onStart()
        val source = intent.getStringExtra(VIDEO_URI)
        if (source.isNullOrBlank()) {
            fail(getString(R.string.invalid_file))
            return
        }
        try {
            startPlayback(source)
        } catch (failure: RuntimeException) {
            // Builder and prepare can fail synchronously, before onPlayerError is registered.
            Log.e("VioraTV", "initialization_failed code=${failure.javaClass.simpleName}")
            fail(getString(R.string.initialization_error))
        }
    }

    private fun startPlayback(source: String) {
        val started = SystemClock.elapsedRealtime()
        error.visibility = View.GONE
        video.visibility = View.VISIBLE
        val player = ExoPlayer.Builder(this)
            .setAudioAttributes(AudioAttributes.DEFAULT, true)
            .setHandleAudioBecomingNoisy(true)
            .setSeekBackIncrementMs(10_000)
            .setSeekForwardIncrementMs(10_000)
            .build()
        active = player
        video.useController = false
        video.player = player
        video.requestFocus()
        player.addListener(object : Player.Listener {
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
                    Player.STATE_READY -> if (lookup == null) {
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
                    video.postDelayed(checkpoint, 15_000L)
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
                } else if (!warnedAudio && tracks.containsType(C.TRACK_TYPE_AUDIO) &&
                    !tracks.isTypeSupported(C.TRACK_TYPE_AUDIO)) {
                    warnedAudio = true
                    Toast.makeText(this@PlaybackActivity, R.string.unsupported_audio, Toast.LENGTH_LONG).show()
                }
            }
        })
        // Resolve the real duration and seekability before offering a saved position.
        player.setMediaItem(MediaItem.fromUri(Uri.parse(source)))
        player.prepare()
    }

    private val checkpoint = object : Runnable {
        override fun run() {
            val player = active ?: return
            if (!player.isPlaying) return
            resume?.sample(player.currentPosition)
            video.postDelayed(this, 15_000L)
        }
    }

    private fun chooseStart(player: ExoPlayer, key: String?, session: ResumeSession) {
        val returning = key != null && key == currentKey
        val saved = if (returning) positionMs else session.positionMs
        val seekable = player.isCurrentMediaItemSeekable
        val start = resumePosition(saved, player.duration, seekable)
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
            if (!player.playWhenReady) video.showController()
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
        releasePlayer()
        video.visibility = View.GONE
        error.text = message
        error.visibility = View.VISIBLE
    }

    override fun onSaveInstanceState(outState: Bundle) {
        super.onSaveInstanceState(outState)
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
        releasePlayer()
        super.onStop()
    }

    private fun releasePlayer() {
        val player = active
        checkpointNow()
        active = null
        lookup?.cancel()
        lookup = null
        prompt?.dismiss()
        prompt = null
        video.removeCallbacks(checkpoint)
        handledKey = KeyEvent.KEYCODE_UNKNOWN
        video.keepScreenOn = false
        if (player != null) {
            resume?.stop(positionMs)
            resume = null
            video.player = null
            player.release()
        }
    }

    override fun dispatchKeyEvent(event: KeyEvent): Boolean {
        val player = active
        if (player == null || resume == null) return super.dispatchKeyEvent(event)
        if (event.action == KeyEvent.ACTION_DOWN && event.repeatCount == 0) {
            handledKey = KeyEvent.KEYCODE_UNKNOWN
        }
        if (handledKey != KeyEvent.KEYCODE_UNKNOWN && event.keyCode == handledKey) {
            if (event.action == KeyEvent.ACTION_UP) handledKey = KeyEvent.KEYCODE_UNKNOWN
            return true
        }
        if (event.action == KeyEvent.ACTION_DOWN && !video.isControllerFullyVisible) {
            when (event.keyCode) {
                KeyEvent.KEYCODE_DPAD_CENTER, KeyEvent.KEYCODE_ENTER -> {
                    if (player.playbackState == Player.STATE_ENDED) {
                        player.seekTo(0L)
                        player.play()
                    } else if (player.playWhenReady) player.pause() else player.play()
                    video.showController()
                }
                KeyEvent.KEYCODE_DPAD_LEFT, KeyEvent.KEYCODE_DPAD_RIGHT -> {
                    val delta = if (event.keyCode == KeyEvent.KEYCODE_DPAD_LEFT) -10_000L else 10_000L
                    if (player.isCurrentMediaItemSeekable) {
                        player.seekTo(seekTarget(player.currentPosition, delta, player.duration))
                    } else {
                        Toast.makeText(this, R.string.cannot_seek, Toast.LENGTH_SHORT).show()
                    }
                }
                else -> return routeKey(event)
            }
            handledKey = event.keyCode
            return true
        }
        return routeKey(event)
    }

    // Deliver only once. Back and unrelated keys belong to ComponentActivity.
    private fun routeKey(event: KeyEvent): Boolean = when (event.keyCode) {
        KeyEvent.KEYCODE_DPAD_UP, KeyEvent.KEYCODE_DPAD_DOWN, KeyEvent.KEYCODE_DPAD_LEFT,
        KeyEvent.KEYCODE_DPAD_RIGHT, KeyEvent.KEYCODE_DPAD_CENTER, KeyEvent.KEYCODE_ENTER,
        KeyEvent.KEYCODE_MEDIA_PLAY, KeyEvent.KEYCODE_MEDIA_PAUSE, KeyEvent.KEYCODE_MEDIA_PLAY_PAUSE,
        KeyEvent.KEYCODE_MEDIA_FAST_FORWARD, KeyEvent.KEYCODE_MEDIA_REWIND -> video.dispatchKeyEvent(event)
        else -> super.dispatchKeyEvent(event)
    }
}
