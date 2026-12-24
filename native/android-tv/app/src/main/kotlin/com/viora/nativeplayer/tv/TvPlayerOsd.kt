package com.viora.nativeplayer.tv

import android.app.AlertDialog
import android.content.Context
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Paint
import android.graphics.RectF
import android.graphics.Typeface
import android.graphics.drawable.GradientDrawable
import android.text.TextUtils
import android.util.TypedValue
import android.view.Gravity
import android.view.KeyEvent
import android.view.View
import android.view.ViewGroup
import android.widget.FrameLayout
import android.widget.LinearLayout
import android.widget.TextView
import androidx.media3.common.C
import androidx.media3.common.Player
import androidx.media3.common.TrackSelectionOverride
import androidx.media3.exoplayer.ExoPlayer
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale
import uniffi.viora_engine.SkipSegment

/**
 * The stable app's player controls on TV (lib/features/player/player_osd.dart): top row
 * = close, title, clock, 弹幕 / 音轨 / 字幕; bottom = progress bar with the skip
 * segments marked, times, play / pause and 倍速. Hidden while watching; OK pauses,
 * ← → jump 10 s, ↑ ↓ bring the controls up. Laid out on the 1920×1080 canvas and scaled.
 */
internal class TvPlayerOsd(
    context: Context,
    private val onClose: () -> Unit,
    private val onOnlineSubtitles: () -> Unit,
    private val onDanmaku: (Boolean) -> Unit,
) : FrameLayout(context) {
    private val canvas = FrameLayout(context)
    private val title = text(36, bold = true)
    private val clock = text(24, TEXT2)
    private val position = text(24, TEXT2)
    private val duration = text(24, TEXT2)
    private val seek = SeekBar(context)
    private val playPause = circle("❚❚") { toggle() }
    private val speedButton = word("倍速 1.0×") { cycleSpeed() }
    private val danmakuButton = circle("弹") { danmakuOn = !danmakuOn; paintDanmaku(); onDanmaku(danmakuOn) }
    private var player: ExoPlayer? = null
    private var segments: () -> List<SkipSegment> = { emptyList() }
    private var danmakuOn = true
    private var speed = 1f
    private val listener = object : Player.Listener {
        override fun onIsPlayingChanged(isPlaying: Boolean) {
            playPause.text = if (isPlaying) "❚❚" else "▶"
            if (!isPlaying) show(focus = false) else armHide()
        }
    }
    private val tick = object : Runnable {
        override fun run() {
            refresh()
            postDelayed(this, 500)
        }
    }
    private val hide = Runnable { if (player?.isPlaying == true) visibility = GONE }

    init {
        visibility = GONE
        clipChildren = false
        addView(canvas, LayoutParams(W, H))
        addOnLayoutChangeListener { v, _, _, _, _, _, _, _, _ ->
            val k = v.width / W.toFloat()
            canvas.pivotX = 0f
            canvas.pivotY = 0f
            canvas.scaleX = k
            canvas.scaleY = k
        }
        canvas.addView(View(context).apply {
            background = GradientDrawable(GradientDrawable.Orientation.TOP_BOTTOM, intArrayOf(0xB3000000.toInt(), 0))
        }, LayoutParams(W, 240))
        canvas.addView(View(context).apply {
            background = GradientDrawable(GradientDrawable.Orientation.BOTTOM_TOP, intArrayOf(0xCC000000.toInt(), 0))
        }, LayoutParams(W, 360, Gravity.BOTTOM))

        val close = circle("✕") { onClose() }
        val top = LinearLayout(context).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
            addView(close, LinearLayout.LayoutParams(64, 64))
            addView(title, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f).apply { marginStart = 24 })
            addView(clock, LinearLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT).apply { marginEnd = 24 })
            addView(danmakuButton, LinearLayout.LayoutParams(64, 64))
            addView(word("音轨") { chooseAudio() }, LinearLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, 64).apply { marginStart = 16 })
            addView(word("字幕") { chooseSubtitles() }, LinearLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, 64).apply { marginStart = 16 })
        }
        canvas.addView(top, LayoutParams(W - SAFE_H * 2, 64).apply { leftMargin = SAFE_H; topMargin = 54 })

        val bar = LinearLayout(context).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
            addView(position, LinearLayout.LayoutParams(150, ViewGroup.LayoutParams.WRAP_CONTENT))
            addView(seek, LinearLayout.LayoutParams(0, 48, 1f))
            addView(duration, LinearLayout.LayoutParams(150, ViewGroup.LayoutParams.WRAP_CONTENT))
        }
        duration.gravity = Gravity.END
        val buttons = LinearLayout(context).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
            addView(playPause, LinearLayout.LayoutParams(72, 72))
            addView(View(context), LinearLayout.LayoutParams(0, 1, 1f))
            addView(speedButton, LinearLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, 64))
        }
        canvas.addView(bar, LayoutParams(W - SAFE_H * 2, 48, Gravity.BOTTOM).apply { leftMargin = SAFE_H; bottomMargin = 150 })
        canvas.addView(buttons, LayoutParams(W - SAFE_H * 2, 72, Gravity.BOTTOM).apply { leftMargin = SAFE_H; bottomMargin = 54 })
        seek.onSeek = { by -> jump(by) }
        paintDanmaku()
    }

    fun attach(next: ExoPlayer, name: String, skipSegments: () -> List<SkipSegment>) {
        player?.removeListener(listener)
        player = next
        segments = skipSegments
        title.text = name
        speed = 1f
        speedButton.text = "倍速 1.0×"
        next.addListener(listener)
        removeCallbacks(tick)
        post(tick)
        show(focus = false)
    }

    fun detach() {
        player?.removeListener(listener)
        player = null
        removeCallbacks(tick)
        removeCallbacks(hide)
        visibility = GONE
    }

    /** Back: hides the controls first; true when it did. */
    fun hideIfShown(): Boolean {
        if (visibility != VISIBLE) return false
        visibility = GONE
        return true
    }

    /** The remote while a title plays; true when the key was used here. */
    fun handleKey(event: KeyEvent): Boolean {
        if (player == null || event.action != KeyEvent.ACTION_DOWN) return false
        val shown = visibility == VISIBLE
        armHide()
        when (event.keyCode) {
            KeyEvent.KEYCODE_MEDIA_PLAY_PAUSE, KeyEvent.KEYCODE_MEDIA_PLAY, KeyEvent.KEYCODE_MEDIA_PAUSE -> {
                toggle()
                return true
            }
            KeyEvent.KEYCODE_MEDIA_FAST_FORWARD -> { jump(30_000); return true }
            KeyEvent.KEYCODE_MEDIA_REWIND -> { jump(-30_000); return true }
            KeyEvent.KEYCODE_MENU, KeyEvent.KEYCODE_CAPTIONS -> { chooseSubtitles(); return true }
        }
        if (shown) return false // the controls take the keys: focus moves, OK presses
        when (event.keyCode) {
            KeyEvent.KEYCODE_DPAD_CENTER, KeyEvent.KEYCODE_ENTER -> {
                toggle()
                show(focus = true)
            }
            KeyEvent.KEYCODE_DPAD_LEFT -> { jump(if (event.repeatCount > 10) -30_000 else -10_000); show(focus = false) }
            KeyEvent.KEYCODE_DPAD_RIGHT -> { jump(if (event.repeatCount > 10) 30_000 else 10_000); show(focus = false) }
            KeyEvent.KEYCODE_DPAD_UP -> { show(focus = false); danmakuButton.requestFocus() }
            KeyEvent.KEYCODE_DPAD_DOWN -> show(focus = true)
            else -> return false
        }
        return true
    }

    private fun show(focus: Boolean) {
        visibility = VISIBLE
        refresh()
        if (focus) playPause.requestFocus()
        armHide()
    }

    private fun armHide() {
        removeCallbacks(hide)
        postDelayed(hide, 5_000)
    }

    private fun toggle() {
        val p = player ?: return
        if (p.isPlaying) p.pause() else p.play()
    }

    private fun jump(by: Long) {
        val p = player ?: return
        val end = p.duration.takeIf { it > 0 } ?: Long.MAX_VALUE
        p.seekTo((p.currentPosition + by).coerceIn(0, end))
        refresh()
    }

    private fun cycleSpeed() {
        val p = player ?: return
        speed = SPEEDS[(SPEEDS.indexOf(speed) + 1) % SPEEDS.size]
        p.setPlaybackSpeed(speed)
        speedButton.text = "倍速 $speed×"
    }

    private fun paintDanmaku() {
        danmakuButton.alpha = if (danmakuOn) 1f else 0.5f
        danmakuButton.paintFlags = if (danmakuOn) danmakuButton.paintFlags and Paint.STRIKE_THRU_TEXT_FLAG.inv()
        else danmakuButton.paintFlags or Paint.STRIKE_THRU_TEXT_FLAG
    }

    private fun refresh() {
        val p = player ?: return
        clock.text = SimpleDateFormat("HH:mm", Locale.getDefault()).format(Date())
        val total = p.duration.takeIf { it > 0 && it != C.TIME_UNSET } ?: 0L
        position.text = time(p.currentPosition)
        duration.text = if (total > 0) time(total) else "--:--"
        seek.update(p.currentPosition, p.bufferedPosition, total, segments())
        playPause.text = if (p.isPlaying) "❚❚" else "▶"
    }

    private fun chooseAudio() = chooseTrack(C.TRACK_TYPE_AUDIO, "音轨", null)

    private fun chooseSubtitles() = chooseTrack(C.TRACK_TYPE_TEXT, "字幕", "在线搜索字幕…")

    /** Lists one kind of track; 字幕 adds 关闭 and the online search. */
    private fun chooseTrack(type: Int, heading: String, extra: String?) {
        val p = player ?: return
        val groups = p.currentTracks.groups.filter { it.type == type }
        val labels = mutableListOf<String>()
        val picks = mutableListOf<() -> Unit>()
        for (group in groups) for (i in 0 until group.length) {
            if (!group.isTrackSupported(i)) continue
            val format = group.getTrackFormat(i)
            val name = format.label ?: format.language?.let { Locale.forLanguageTag(it).getDisplayLanguage(Locale.CHINA).ifEmpty { it } } ?: "轨道 ${labels.size + 1}"
            labels += name + if (group.isTrackSelected(i)) "　✓" else ""
            picks += {
                p.trackSelectionParameters = p.trackSelectionParameters.buildUpon()
                    .setTrackTypeDisabled(type, false)
                    .setOverrideForType(TrackSelectionOverride(group.mediaTrackGroup, i))
                    .build()
            }
        }
        if (type == C.TRACK_TYPE_TEXT) {
            labels += "关闭字幕"
            picks += { p.trackSelectionParameters = p.trackSelectionParameters.buildUpon().setTrackTypeDisabled(C.TRACK_TYPE_TEXT, true).build() }
        }
        if (extra != null) {
            labels += extra
            picks += onOnlineSubtitles
        }
        if (labels.isEmpty()) labels += "没有可选的$heading"
        AlertDialog.Builder(context)
            .setTitle(heading)
            .setItems(labels.toTypedArray()) { _, which -> picks.getOrNull(which)?.invoke() }
            .show()
    }

    private fun text(size: Int, color: Int = Color.WHITE, bold: Boolean = false) = TextView(context).apply {
        setTextSize(TypedValue.COMPLEX_UNIT_PX, size.toFloat())
        setTextColor(color)
        if (bold) typeface = Typeface.DEFAULT_BOLD
        maxLines = 1
        ellipsize = TextUtils.TruncateAt.END
        includeFontPadding = false
        fontFeatureSettings = "tnum"
    }

    /** Round icon button: clear, white when focused (OsdIconButton). */
    private fun circle(glyph: String, onClick: () -> Unit) = text(28, bold = true).apply {
        text = glyph
        gravity = Gravity.CENTER
        isFocusable = true
        isClickable = true
        setOnFocusChangeListener { v, focused ->
            v.background = if (focused) round(Color.WHITE, 36f) else null
            (v as TextView).setTextColor(if (focused) Color.BLACK else Color.WHITE)
            armHide()
        }
        setOnClickListener { onClick() }
    }

    /** Text button (倍速 / 字幕 / 音轨): glass pill, white when focused (OsdTextButton). */
    private fun word(caption: String, onClick: () -> Unit) = text(24, bold = true).apply {
        text = caption
        gravity = Gravity.CENTER
        setPadding(28, 0, 28, 0)
        isFocusable = true
        isClickable = true
        background = round(0x26FFFFFF, 32f)
        setOnFocusChangeListener { v, focused ->
            v.background = round(if (focused) Color.WHITE else 0x26FFFFFF, 32f)
            (v as TextView).setTextColor(if (focused) Color.BLACK else Color.WHITE)
            armHide()
        }
        setOnClickListener { onClick() }
    }

    private fun round(color: Int, radius: Float) = GradientDrawable().apply {
        setColor(color)
        cornerRadius = radius
    }

    /** Played, buffered and the skip segments (accent); ← → on it jump 10 s. */
    private class SeekBar(context: Context) : View(context) {
        var onSeek: (Long) -> Unit = {}
        private var at = 0L
        private var buffered = 0L
        private var total = 0L
        private var marks: List<SkipSegment> = emptyList()
        private val paint = Paint(Paint.ANTI_ALIAS_FLAG)

        init {
            isFocusable = true
            setOnFocusChangeListener { _, _ -> invalidate() }
        }

        fun update(position: Long, buffer: Long, length: Long, segments: List<SkipSegment>) {
            at = position
            buffered = buffer
            total = length
            marks = segments
            invalidate()
        }

        override fun onKeyDown(keyCode: Int, event: KeyEvent): Boolean = when (keyCode) {
            KeyEvent.KEYCODE_DPAD_LEFT -> { onSeek(if (event.repeatCount > 10) -30_000 else -10_000); true }
            KeyEvent.KEYCODE_DPAD_RIGHT -> { onSeek(if (event.repeatCount > 10) 30_000 else 10_000); true }
            else -> super.onKeyDown(keyCode, event)
        }

        override fun onDraw(canvas: Canvas) {
            val h = if (isFocused) 10f else 6f
            val y = height / 2f
            val left = 16f
            val right = width - 16f
            fun x(ms: Long) = if (total <= 0) left else left + (right - left) * (ms.coerceIn(0, total).toFloat() / total)
            paint.color = 0x40FFFFFF
            canvas.drawRoundRect(RectF(left, y - h / 2, right, y + h / 2), h / 2, h / 2, paint)
            paint.color = 0x66FFFFFF
            canvas.drawRoundRect(RectF(left, y - h / 2, x(buffered), y + h / 2), h / 2, h / 2, paint)
            paint.color = ACCENT
            for (m in marks) canvas.drawRect(RectF(x(m.startMs), y - h / 2, x(m.endMs), y + h / 2), paint)
            paint.color = Color.WHITE
            canvas.drawRoundRect(RectF(left, y - h / 2, x(at), y + h / 2), h / 2, h / 2, paint)
            if (isFocused) canvas.drawCircle(x(at), y, 14f, paint)
        }
    }

    companion object {
        private const val W = 1920
        private const val H = 1080
        private const val SAFE_H = 96
        private const val TEXT2 = 0xC7FFFFFF.toInt()
        private const val ACCENT = 0xFFA9B6FF.toInt()
        private val SPEEDS = listOf(1f, 1.25f, 1.5f, 2f, 0.5f, 0.75f)

        fun time(ms: Long): String {
            val s = (ms.coerceAtLeast(0)) / 1000
            return if (s >= 3600) "%d:%02d:%02d".format(s / 3600, s / 60 % 60, s % 60) else "%02d:%02d".format(s / 60, s % 60)
        }
    }
}
