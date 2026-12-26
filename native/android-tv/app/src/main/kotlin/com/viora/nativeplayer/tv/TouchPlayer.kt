package com.viora.nativeplayer.tv

import android.annotation.SuppressLint
import android.content.Context
import android.content.pm.ActivityInfo
import android.content.pm.PackageManager
import android.content.res.Configuration
import android.media.AudioManager
import android.os.SystemClock
import android.provider.Settings
import android.util.Log
import android.view.GestureDetector
import android.view.Gravity
import android.view.MotionEvent
import android.view.View
import android.widget.FrameLayout
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.WindowInsetsControllerCompat
import kotlin.math.abs
import kotlin.math.roundToInt

/** Touch is installed only on the phone/tablet player. Buttons and menus receive events first. */
@SuppressLint("ClickableViewAccessibility")
internal class TouchPlayer(private val app: EnginePlayerActivity) : GestureDetector.SimpleOnGestureListener() {
    private enum class Drag { SEEK, BRIGHTNESS, VOLUME, SPEED, BAR }

    private val root = app.stage.root
    private val audio = app.getSystemService(Context.AUDIO_SERVICE) as AudioManager
    private val detector = GestureDetector(app, this)
    private val seek = TouchPlayerSeek()
    val previewMs get() = seek.target
    private var drag: Drag? = null
    private var owner: TvPlayer? = null
    private var previousRate = 1f
    private var fromLevel = 0f
    private var lastVolume = -1
    private var maxVolume = 0
    private var tracking = false
    private val label = app.text(30, face = Tv.MEDIUM).apply { fontFeatureSettings = "tnum" }
    private val symbol = app.icon(Icon.SPEED, 40, Tv.ACCENT)
    private val fill = View(app).apply { background = Tv.round(Tv.ACCENT, 4f) }
    private val meter = FrameLayout(app).apply {
        background = Tv.round(0x33FFFFFF, 4f)
        addView(fill, frame(0, 8))
    }
    private val notice = app.row {
        visibility = View.GONE
        setPadding(28, 18, 28, 18)
        background = Tv.round(0xEB101B2D.toInt(), 56f, 1, 0x30FFFFFF)
        addView(symbol, linear(40, 40))
        addView(meter, linear(160, 8, start = 16))
        addView(label, linear(start = 16))
    }
    private val hide = Runnable { notice.visibility = View.GONE }

    init {
        val config = app.resources.configuration
        if (!app.isInMultiWindowMode && config.smallestScreenWidthDp < 600 &&
            config.uiMode and Configuration.UI_MODE_TYPE_MASK != Configuration.UI_MODE_TYPE_TELEVISION &&
            !app.packageManager.hasSystemFeature(PackageManager.FEATURE_LEANBACK)) {
            app.requestedOrientation = ActivityInfo.SCREEN_ORIENTATION_SENSOR_LANDSCAPE
        }
        app.volumeControlStream = AudioManager.STREAM_MUSIC
        WindowCompat.getInsetsController(app.window, root).apply {
            systemBarsBehavior = WindowInsetsControllerCompat.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
            hide(WindowInsetsCompat.Type.systemBars())
        }
        root.setOnApplyWindowInsetsListener { view, insets ->
            if (android.os.Build.VERSION.SDK_INT >= 28) {
                val cutout = insets.displayCutout
                view.setPadding(cutout?.safeInsetLeft ?: 0, cutout?.safeInsetTop ?: 0,
                    cutout?.safeInsetRight ?: 0, cutout?.safeInsetBottom ?: 0)
            }
            insets
        }
        root.requestApplyInsets()
        app.stage.pages.addView(notice, frame(gravity = Gravity.CENTER))
        root.setOnTouchListener { _, event -> handle(event, null) }
        app.osd.seekBar.setOnTouchListener { bar, event -> handle(event, bar) }
        root.setOnClickListener {
            if (!app.stage.covered) app.touchTap()
        }
    }

    private fun handle(event: MotionEvent, bar: View?): Boolean {
        if (event.pointerCount > 1 || event.actionMasked == MotionEvent.ACTION_CANCEL || app.stage.covered) {
            cancel()
            return true
        }
        if (event.actionMasked == MotionEvent.ACTION_DOWN) {
            if (bar != null) cancel() // discard any delayed single tap before an explicit seek
            tracking = true
            owner = app.player
            if (bar != null) {
                drag = Drag.BAR
                beginSeek()
            }
        }
        if (!tracking) return true
        if (owner !== app.player) {
            cancel()
            return true
        }
        if (bar == null) detector.onTouchEvent(event)
        else if (drag == Drag.BAR && bar.width > 0) seek.scrub(event.x / bar.width)?.let(app::drawPreview)
        if (event.actionMasked == MotionEvent.ACTION_UP) {
            tracking = false
            finish(commit = true)
        }
        return true
    }

    override fun onDown(e: MotionEvent) = true

    override fun onSingleTapConfirmed(e: MotionEvent): Boolean {
        if (owner === app.player && drag == null && !app.stage.covered) root.performClick()
        return true
    }

    override fun onDoubleTapEvent(e: MotionEvent): Boolean {
        if (e.actionMasked == MotionEvent.ACTION_UP && root.width > 0) {
            val x = e.x / root.width
            when {
                app.osd.panel != null -> app.closePanel()
                x < 1f / 3 -> app.touchStep(-1)
                x > 2f / 3 -> app.touchStep(1)
                else -> { app.playPause(); app.showOsd() }
            }
        }
        return true
    }

    override fun onLongPress(e: MotionEvent) {
        val player = owner ?: return
        if (!tracking || app.stage.covered || app.osd.panel != null || player !== app.player || !player.exo.isPlaying) return
        drag = Drag.SPEED
        previousRate = player.rate
        player.rate(2f)
        show("2 倍速播放中", Icon.FAST_FORWARD)
    }

    override fun onScroll(e1: MotionEvent?, e2: MotionEvent, distanceX: Float, distanceY: Float): Boolean {
        if (e1 == null || root.width <= 0 || root.height <= 0 || app.osd.panel != null) return true
        val dx = e2.x - e1.x
        val dy = e2.y - e1.y
        val first = drag == null
        if (first) {
            drag = when {
                abs(dx) > abs(dy) -> Drag.SEEK
                e1.x < root.width / 2f -> Drag.BRIGHTNESS
                else -> Drag.VOLUME
            }
            if (drag == Drag.SEEK) beginSeek()
        }
        if (drag == Drag.SEEK) seek.slide(dx / root.width)?.let(app::drawPreview)
        else if (drag == Drag.BRIGHTNESS || drag == Drag.VOLUME) try {
            adjustLevel(dy / root.height, first)
        } catch (failure: RuntimeException) {
            Log.w("VioraEngine", "operation=player_controls stage=$drag outcome=failed errorCode=${failure.javaClass.simpleName}")
            tracking = false
            show(if (drag == Drag.VOLUME) "当前设备无法调节音量" else "当前设备无法调节亮度")
            finish(false)
        }
        return true
    }

    private fun adjustLevel(fraction: Float, first: Boolean) {
        if (first) {
            if (drag == Drag.BRIGHTNESS) {
                fromLevel = app.window.attributes.screenBrightness.takeIf { it >= 0f }
                    ?: (Settings.System.getInt(app.contentResolver, Settings.System.SCREEN_BRIGHTNESS, 128) / 255f)
            } else {
                maxVolume = if (audio.isVolumeFixed) 0 else audio.getStreamMaxVolume(AudioManager.STREAM_MUSIC)
                lastVolume = audio.getStreamVolume(AudioManager.STREAM_MUSIC)
                fromLevel = lastVolume.toFloat() / maxVolume.coerceAtLeast(1)
            }
        }
        val level = (fromLevel - fraction / 0.8f).coerceIn(0f, 1f)
        if (drag == Drag.BRIGHTNESS) {
            val value = level.coerceAtLeast(0.01f)
            app.window.attributes = app.window.attributes.apply { screenBrightness = value }
            show("亮度  ${(value * 100).roundToInt()}%", Icon.BRIGHTNESS6, value)
            return
        }
        if (maxVolume <= 0) return show("当前设备不支持调节音量")
        val volume = (level * maxVolume).roundToInt()
        if (volume != lastVolume) {
            audio.setStreamVolume(AudioManager.STREAM_MUSIC, volume, 0)
            lastVolume = volume
        }
        show("音量  ${(100f * volume / maxVolume).roundToInt()}%",
            if (volume == 0) Icon.VOLUME_OFF else Icon.VOLUME_UP, volume.toFloat() / maxVolume)
    }

    private fun beginSeek() {
        hide.run()
        app.cancelPreview()
        val duration = app.durationMs.takeIf { owner?.exo?.isCurrentMediaItemSeekable == true } ?: 0L
        seek.begin(app.positionMs, duration)
        app.osd.seekBar.isPressed = duration > 0L
        if (duration <= 0L) show("当前片源暂不支持跳转")
    }

    fun jumped(side: Int, seconds: Int) {
        if (side < 0) show("快退 $seconds 秒", Icon.REPLAY) else show("快进 $seconds 秒", Icon.FAST_FORWARD)
    }

    private fun show(message: String, icon: Icon = Icon.INFO_OUTLINED, level: Float? = null) {
        notice.removeCallbacks(hide)
        if (symbol.tag != icon) {
            symbol.tag = icon
            symbol.setImageDrawable(IconDrawable(icon, Tv.ACCENT, 40))
        }
        if (label.text != message) label.text = message
        meter.visibility = if (level == null) View.GONE else View.VISIBLE
        if (level != null) {
            val width = (160 * level).roundToInt()
            if (fill.layoutParams.width != width) fill.layoutParams = fill.layoutParams.apply { this.width = width }
        }
        notice.visibility = View.VISIBLE
    }

    private fun finish(commit: Boolean) {
        val action = drag
        drag = null
        when (action) {
            Drag.SEEK, Drag.BAR -> {
                app.osd.seekBar.isPressed = false
                val to = seek.finish(commit)
                app.cancelPreview()
                if (to != null && owner === app.player && owner?.exo?.isCurrentMediaItemSeekable == true) app.seekTo(to)
            }
            Drag.SPEED -> {
                owner?.takeIf { it === app.player }?.rate(previousRate)
                hide.run()
            }
            else -> Unit
        }
        if (notice.visibility == View.VISIBLE) notice.postDelayed(hide, 700)
    }

    /** A second finger, Home, rotation or a new stream cannot authorize a seek or keep 2× active. */
    fun cancel(): Boolean {
        val active = tracking
        tracking = false
        val now = SystemClock.uptimeMillis()
        val event = MotionEvent.obtain(now, now, MotionEvent.ACTION_CANCEL, 0f, 0f, 0)
        detector.onTouchEvent(event)
        event.recycle()
        finish(commit = false)
        owner = null
        notice.removeCallbacks(hide)
        hide.run()
        return active
    }
}
