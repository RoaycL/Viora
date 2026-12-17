package com.viora.nativeplayer.tv

import android.content.pm.ApplicationInfo
import android.graphics.Color
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.view.SurfaceHolder
import android.view.SurfaceView
import android.view.View
import android.widget.FrameLayout
import android.widget.TextView
import androidx.activity.ComponentActivity
import androidx.activity.addCallback
import androidx.media3.common.C
import androidx.media3.common.PlaybackException
import androidx.media3.common.Player
import androidx.media3.common.Timeline
import androidx.media3.common.util.UnstableApi
import androidx.media3.exoplayer.DefaultLoadControl
import androidx.media3.exoplayer.ExoPlaybackException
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
    private enum class State { ARMING, SEEKING, PRIMING, STARTED, BLOCKED, CLOSED }

    private var state = State.ARMING
    private var request: FixtureResumeLaunch.Pending? = null
    private var transport: FixtureMediaSource? = null
    private var player: ExoPlayer? = null
    private lateinit var video: PlayerView
    private lateinit var error: TextView
    private lateinit var shutter: View
    private val main = Handler(Looper.getMainLooper())
    private val window = Timeline.Window()
    private var target = -1L
    private var rendered = false
    private var surfaceCreateCount = 0
    private var surfaceDestroyCount = 0
    private var failureEvidence: String? = null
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
            if (epoch == seekOpen.get() && first >= 650_000L && seekBytes.compareAndSet(-1L, first)) {
                // Receipt and cursor locks are held in this loader callback.
                // Recheck the current receipt later, on the player thread.
                main.post { advance() }
            }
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
    val frameExposed: Boolean get() = state == State.STARTED && shutter.visibility == View.GONE
    fun smokeFailure(): String = failureEvidence ?: "$failureLabel (${smokeState()})"

    /** Bounded fixture-only facts for a failed smoke; no URLs, IDs, or exception text. */
    fun smokeState(): String {
        val exo = player
        val surface = video.videoSurfaceView as? SurfaceView
        return "phase=$state player=${exo?.playbackState} loading=${exo?.isLoading} " +
            "timeline=${exo?.currentTimeline?.windowCount} duration=${exo?.duration} " +
            "seekable=${exo?.isCurrentMediaItemSeekable} position=${exo?.currentPosition} " +
            "buffered=${exo?.bufferedPosition} paused=${exo?.playWhenReady == false} " +
            "calls=$seekCalls landed=$landedMs started=$startedFromMs high=$seekRangeOffset " +
            "surface=${surface?.holder?.surface?.isValid} created=$surfaceCreateCount " +
            "destroyed=$surfaceDestroyCount rendered=$rendered frameUs=$frameUs"
    }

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
        // PlayerView's default SurfaceView sits below the window. Keep its
        // real surface valid during decode, but cover it until allowed output.
        shutter = View(this).apply {
            setBackgroundColor(Color.BLACK)
            importantForAccessibility = View.IMPORTANT_FOR_ACCESSIBILITY_NO
        }
        (video.parent as FrameLayout).addView(shutter, FrameLayout.LayoutParams(
            FrameLayout.LayoutParams.MATCH_PARENT, FrameLayout.LayoutParams.MATCH_PARENT,
        ))
        onBackPressedDispatcher.addCallback(this) { leaveScope() }
        try {
            val media = FixtureMediaSource(picked.provider, picked.receipt, trace).also { transport = it }
            val load = DefaultLoadControl.Builder().setBufferDurationsMs(250, 750, 100, 100)
                .setTargetBufferBytes(128 * 1024).setPrioritizeTimeOverSizeThresholds(false)
                .setBackBuffer(0, false).build()
            val exo = ExoPlayer.Builder(this).setLoadControl(load).build().also { player = it }
            exo.playWhenReady = false
            exo.setSeekParameters(SeekParameters.EXACT)
            if (picked.start == FixtureResumeStart.Head) firstAllowedFrameUs = 0L
            exo.addListener(object : Player.Listener {
                override fun onTimelineChanged(timeline: Timeline, reason: Int) = advance()
                override fun onPlaybackStateChanged(playbackState: Int) = advance()
                override fun onRenderedFirstFrame() {
                    if (firstEligibleFrame.get() >= 0L) {
                        rendered = true
                        advance()
                    }
                }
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
                override fun onPlayerError(failure: PlaybackException) {
                    val kind = (failure as? ExoPlaybackException)?.let {
                        "type=${it.type} renderer=${it.rendererIndex}"
                    }.orEmpty()
                    // Record before refuse() changes phase and detaches the surface.
                    refuse("player-error-" + failure.errorCodeName, failure, kind)
                }
            })
            exo.setVideoFrameMetadataListener { pts, _, _, _ ->
                if (pts >= firstAllowedFrameUs && firstEligibleFrame.compareAndSet(-1L, pts)) {
                    main.post { advance() }
                }
            }
            // Keep one real output Surface through prepare and seek. A late
            // surface swap can leave Media3 buffering with no paused frame.
            // The opaque shutter stays in front, and the clock remains paused.
            val holder = (video.videoSurfaceView as SurfaceView).holder
            video.visibility = View.VISIBLE
            video.player = exo
            var prepared = false
            fun prepare() {
                if (prepared || isFinishing || isDestroyed || state != State.ARMING) return
                prepared = true
                try {
                    if (!picked.provider.withFixtureReceipt(picked.receipt) {
                        exo.setMediaSource(media.mediaSource())
                        exo.prepare()
                    }) refuse("revoked")
                } catch (failure: RuntimeException) {
                    refuse("setup-rejected", failure)
                }
            }
            holder.addCallback(object : SurfaceHolder.Callback {
                override fun surfaceCreated(surface: SurfaceHolder) {
                    ++surfaceCreateCount
                    prepare()
                }
                override fun surfaceChanged(surface: SurfaceHolder, format: Int, width: Int, height: Int) = Unit
                override fun surfaceDestroyed(surface: SurfaceHolder) { ++surfaceDestroyCount }
            })
            if (holder.surface.isValid && surfaceCreateCount == 0) {
                ++surfaceCreateCount
                prepare()
            }
        } catch (failure: RuntimeException) {
            refuse("setup-rejected", failure)
        }
    }

    private fun advance() {
        if (isFinishing || isDestroyed) return
        val picked = request ?: return
        val exo = player ?: return
        if (state != State.ARMING && state != State.SEEKING && state != State.PRIMING) return
        if (!picked.provider.withFixtureReceipt(picked.receipt) {
            when (state) {
                State.ARMING -> {
                    // STATE_READY can depend on a configured video renderer,
                    // differing by codec and image. The real MP4 timeline,
                    // not renderer readiness at the head, authorizes a seek.
                    val timeline = exo.currentTimeline
                    if (!timeline.isEmpty && exo.duration != C.TIME_UNSET &&
                        !timeline.getWindow(exo.currentMediaItemIndex, window).isPlaceholder) {
                        when (val start = picked.start) {
                            FixtureResumeStart.Head -> prime(exo, 0L)
                            is FixtureResumeStart.Continue -> {
                                val allowed = RustCore.providerResumeMs(start.ticks, exo.duration, exo.isCurrentMediaItemSeekable)
                                if (allowed <= 0L || allowed > Long.MAX_VALUE / 1_000) {
                                    refuse("out-of-bounds")
                                } else {
                                    target = allowed
                                    firstAllowedFrameUs = (allowed - 100L).coerceAtLeast(0L) * 1_000L
                                    state = State.SEEKING
                                    ++seekCalls
                                    seekArmed = true
                                    exo.seekTo(allowed)
                                }
                            }
                        }
                    }
                }
                State.SEEKING -> {
                    // A seek callback alone does not authorize starting the clock.
                    if (landedMs >= 0L && seekBytes.get() >= 650_000L) prime(exo, target)
                    Unit
                }
                State.PRIMING -> {
                    if (rendered && firstEligibleFrame.get() >= 0L && exo.currentPosition >= target - 50L) {
                        state = State.STARTED
                        shutter.visibility = View.GONE
                        video.requestFocus()
                    }
                }
                else -> Unit
            }
        }) refuse("revoked")
    }

    private fun positionMatches(actual: Long, expected: Long): Boolean =
        if (expected == 0L) actual == 0L else actual in (expected - 50L)..(expected + 50L)

    private fun prime(exo: ExoPlayer, at: Long) {
        if (exo.playWhenReady || exo.isPlaying || !positionMatches(exo.currentPosition, at)) {
            refuse("wrong-position")
            return
        }
        target = at
        startedFromMs = exo.currentPosition
        state = State.PRIMING
        // Media3 can require playWhenReady to drain a buffered renderer.
        // Never start at the head for Continue; do not reveal the Surface
        // until it has actually rendered qualifying output.
        exo.play()
        advance()
    }

    private fun refuse(reason: String, failure: Throwable? = null, kind: String = "") {
        if (state == State.BLOCKED || state == State.CLOSED) return
        failureEvidence = "$reason $kind (${smokeState()})" +
            (failure?.let { " cause=${fixtureResumeErrorTrace(it)}" } ?: "")
        state = State.BLOCKED
        failureLabel = reason
        firstAllowedFrameUs = Long.MAX_VALUE
        player?.pause()
        video.player = null
        video.visibility = View.INVISIBLE
        shutter.visibility = View.GONE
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
