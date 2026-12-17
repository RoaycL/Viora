package com.viora.nativeplayer.tv

import android.content.pm.ApplicationInfo
import android.os.Bundle
import android.view.View
import android.widget.TextView
import androidx.activity.ComponentActivity
import androidx.activity.addCallback
import androidx.media3.common.PlaybackException
import androidx.media3.common.Player
import androidx.media3.common.util.UnstableApi
import androidx.media3.exoplayer.DefaultLoadControl
import androidx.media3.exoplayer.ExoPlayer
import androidx.media3.exoplayer.SeekParameters
import androidx.media3.ui.PlayerView
import java.util.concurrent.atomic.AtomicLong

internal sealed interface FixtureResumeStart {
    data object Head : FixtureResumeStart
    data class Continue(val ticks: Long) : FixtureResumeStart
}

internal object FixtureResumeLaunch {
    class Pending(
        val provider: HttpsProvider, val receipt: HttpsProvider.PlaybackReceipt, val start: FixtureResumeStart,
    ) {
        fun finish() = provider.finishCatalogPlayback(receipt)
    }
    private val pending = FixtureActionSlot("com.viora.fixture.resume.", Pending::finish)
    fun offer(owner: Any, provider: HttpsProvider, receipt: HttpsProvider.PlaybackReceipt, start: FixtureResumeStart) =
        pending.offer(owner, Pending(provider, receipt, start))
    fun take(action: String?) = pending.take(action)
    fun cancel(owner: Any) = pending.cancel(owner)
}

/** Non-exported Debug player; no settings, history, Stop or real provider entry. */
@androidx.annotation.OptIn(UnstableApi::class)
class FixtureResumeActivity : ComponentActivity() {
    private enum class State { ARMING, SEEKING, STARTED, BLOCKED, CLOSED }

    private var state = State.ARMING
    private var request: FixtureResumeLaunch.Pending? = null
    private var transport: FixtureMediaSource? = null
    private var player: ExoPlayer? = null
    private lateinit var video: PlayerView
    private lateinit var error: TextView
    private var target = -1L
    @Volatile private var firstAllowedFrameUs = Long.MAX_VALUE
    @Volatile private var seekArmed = false
    private val firstEligibleFrame = AtomicLong(-1L)
    private val seekOpen = AtomicLong(-1L)
    private val seekBytes = AtomicLong(-1L)
    private val trace = object : FixtureMediaSource.Observer {
        override fun opened(epoch: Long, position: Long) {
            if (seekArmed && position >= 650_000L) seekOpen.compareAndSet(-1L, epoch)
        }
        override fun dispatch(epoch: Long, first: Long, last: Long) = Unit
        override fun delivered(epoch: Long, first: Long, last: Long) {
            if (epoch == seekOpen.get() && first >= 650_000L) seekBytes.compareAndSet(-1L, first)
        }
    }

    var seekCalls = 0
        private set
    var landedMs = -1L
        private set
    var startedFromMs = -1L
        private set
    var failureLabel = ""
        private set
    val frameUs: Long get() = firstEligibleFrame.get()
    val seekRangeOffset: Long get() = seekBytes.get()

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        val picked = FixtureResumeLaunch.take(intent.action)
        if (picked == null || (applicationInfo.flags and ApplicationInfo.FLAG_DEBUGGABLE) == 0) {
            picked?.finish()
            finish()
            return
        }
        request = picked
        setContentView(R.layout.playback)
        video = findViewById(R.id.video)
        error = findViewById(R.id.error)
        video.useController = false
        video.visibility = View.INVISIBLE
        onBackPressedDispatcher.addCallback(this) { leaveScope() }
        try {
            val media = FixtureMediaSource(picked.provider, picked.receipt, trace).also { transport = it }
            val load = DefaultLoadControl.Builder().setBufferDurationsMs(250, 750, 100, 100)
                .setTargetBufferBytes(128 * 1024).setPrioritizeTimeOverSizeThresholds(false)
                .setBackBuffer(0, false).build()
            val exo = ExoPlayer.Builder(this).setLoadControl(load).build().also { player = it }
            exo.playWhenReady = false
            exo.setSeekParameters(SeekParameters.EXACT)
            exo.addListener(object : Player.Listener {
                override fun onPlaybackStateChanged(playbackState: Int) = advance()
                override fun onPositionDiscontinuity(old: Player.PositionInfo, now: Player.PositionInfo, reason: Int) {
                    if (state != State.SEEKING || reason != Player.DISCONTINUITY_REASON_SEEK) return
                    if (!positionMatches(now.positionMs, target)) {
                        refuse("wrong-position")
                    } else {
                        landedMs = now.positionMs
                        // Handle listener delivery from inside seekTo as well
                        // as the later playback-state callback.
                        video.post { advance() }
                    }
                }
                override fun onPlayerError(failure: PlaybackException) = refuse("player-error-" + failure.errorCodeName)
            })
            exo.setVideoFrameMetadataListener { pts, _, _, _ ->
                if (pts >= firstAllowedFrameUs) firstEligibleFrame.compareAndSet(-1, pts)
            }
            // No visible Surface or playing clock before a confirmed seek
            // (or the explicitly selected "from start" path).
            exo.setMediaSource(media.mediaSource())
            exo.prepare()
        } catch (_: RuntimeException) {
            refuse("setup-rejected")
        }
    }

    private fun advance() {
        if (isFinishing || isDestroyed) return
        val picked = request ?: return
        val exo = player ?: return
        if ((state != State.ARMING && state != State.SEEKING) || exo.playbackState != Player.STATE_READY) return
        if (!picked.provider.withFixtureReceipt(picked.receipt) {
            when (state) {
                State.ARMING -> when (val start = picked.start) {
                    FixtureResumeStart.Head -> expose(exo, 0L)
                    is FixtureResumeStart.Continue -> {
                        val allowed = RustCore.providerResumeMs(start.ticks, exo.duration, exo.isCurrentMediaItemSeekable)
                        if (allowed <= 0L || allowed > Long.MAX_VALUE / 1_000) {
                            refuse("out-of-bounds")
                        } else {
                            target = allowed
                            state = State.SEEKING
                            ++seekCalls
                            seekArmed = true
                            exo.seekTo(allowed)
                        }
                    }
                }
                State.SEEKING -> {
                    if (landedMs >= 0L) expose(exo, target)
                    Unit
                }
                else -> Unit
            }
        }) refuse("revoked")
    }

    private fun positionMatches(actual: Long, expected: Long): Boolean =
        if (expected == 0L) actual == 0L else actual in (expected - 50L)..(expected + 50L)

    private fun expose(exo: ExoPlayer, at: Long) {
        if (exo.playWhenReady || exo.isPlaying || !positionMatches(exo.currentPosition, at)) {
            refuse("wrong-position")
            return
        }
        startedFromMs = exo.currentPosition
        state = State.STARTED
        firstAllowedFrameUs = (at - 100L).coerceAtLeast(0L) * 1_000L
        video.player = exo
        video.visibility = View.VISIBLE
        video.requestFocus()
        exo.play()
    }

    private fun refuse(reason: String) {
        if (state == State.BLOCKED || state == State.CLOSED) return
        state = State.BLOCKED
        failureLabel = reason
        firstAllowedFrameUs = Long.MAX_VALUE
        player?.pause()
        video.player = null
        video.visibility = View.INVISIBLE
        error.text = "不能从所选位置播放"
        error.visibility = View.VISIBLE
    }

    private fun leaveScope() {
        state = State.CLOSED
        firstAllowedFrameUs = Long.MAX_VALUE
        player?.pause()
        finish()
    }

    override fun onStop() {
        super.onStop()
        if (!isFinishing) leaveScope()
    }

    override fun onDestroy() {
        state = State.CLOSED
        firstAllowedFrameUs = Long.MAX_VALUE
        request?.finish()
        if (::video.isInitialized) video.player = null
        player?.release()
        transport?.close()
        super.onDestroy()
    }
}
