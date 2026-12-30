package com.viora.nativeplayer.tv

import android.annotation.SuppressLint
import android.content.Context
import android.content.res.ColorStateList
import android.graphics.Canvas
import android.graphics.LinearGradient
import android.graphics.Paint
import android.graphics.RectF
import android.graphics.Shader
import android.graphics.drawable.InsetDrawable
import android.graphics.drawable.RippleDrawable
import android.view.Gravity
import android.view.View
import android.view.ViewGroup
import android.widget.FrameLayout
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.TextView
import com.viora.nativeplayer.tv.TouchPlayerLayout.BUTTON
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale

/** White words straight on the picture. */
private fun TextView.onPicture(blur: Float = 10f) = apply { setShadowLayer(blur, 0f, 0f, 0x99000000.toInt()) }
private fun TextView.even() = apply { fontFeatureSettings = "tnum" }

private const val TOUCH_FILL = 0xD41B2333.toInt()

/** Keep the entire 48 dp touch area around the smaller visible capsule. */
private fun touchCapsule(fill: Int, inset: Int = 12, circle: Boolean = false): RippleDrawable {
    val x = if (circle) inset else 0
    val face = Tv.round(fill, 56f, 1, if (fill == TOUCH_FILL) 0x24FFFFFF else 0)
    return RippleDrawable(ColorStateList.valueOf(0x36FFFFFF), InsetDrawable(face, x, inset, x, inset),
        InsetDrawable(Tv.round(Tv.WHITE, 56f), x, inset, x, inset))
}

/** 圆形图标按钮: clear, white while focused. */
internal class OsdIcon(context: Context, icon: Icon?, name: String, size: Int = 64, private val iconSize: Int = 32, onPress: () -> Unit) :
    FocusBox(context, size / 2f, zoom = 1.06f, ring = false) {
    private val glyph = if (icon == null) DanmakuGlyph(context) else ImageView(context).apply { setImageDrawable(IconDrawable(icon, Tv.WHITE)) }
    private var touchFill: Int? = null
    private val ink get() = when {
        touchFill != null -> if (isFocused || touchFill == Tv.ACCENT) Tv.INK else if (isEnabled) Tv.WHITE else Tv.TEXT3
        !isEnabled -> Tv.TEXT3
        // On a TV the white disc fades in under the icon and the icon turns dark with it.
        else -> Motion.mix(Tv.WHITE, Tv.INK, level)
    }

    init {
        glows = false
        contentDescription = name
        layoutParams = linear(size, size, start = 4, end = 4)
        addView(glyph, frame(if (icon == null) 34 else iconSize, if (icon == null) 34 else iconSize, Gravity.CENTER))
        onOpen = onPress
        fill = Tv.WHITE
        paint = { repaint() }
        shade = { tintGlyph() }
    }

    private fun tintGlyph() { if (glyph is DanmakuGlyph) glyph.ink = ink else (glyph as ImageView).tint(ink) }

    private fun repaint() {
        val fill = touchFill
        if (fill != null) {
            background = touchCapsule(if (isFocused) Tv.WHITE else fill, if (fill == Tv.ACCENT) 4 else 10, circle = true)
            setPadding(0, 0, 0, 0)
        } else background = null
        tintGlyph()
    }

    override fun setEnabled(enabled: Boolean) {
        super.setEnabled(enabled)
        repaint()
    }

    fun set(icon: Icon, name: String) {
        contentDescription = name
        (glyph as? ImageView)?.setImageDrawable(IconDrawable(icon, ink))
    }

    fun danmaku(on: Boolean) {
        contentDescription = if (on) "弹幕设置（弹幕：开）" else "弹幕设置（弹幕：关）"
        (glyph as? DanmakuGlyph)?.on = on
    }

    fun forTouch(fill: Int = TOUCH_FILL) = apply {
        touchFill = fill
        this.fill = 0
        layoutParams = linear(BUTTON, BUTTON)
        val scale = when {
            fill == Tv.ACCENT -> 1.1f
            iconSize >= 40 -> 1f
            else -> 1.36f
        }
        glyph.scaleX = scale
        glyph.scaleY = scale
        repaint()
    }
}

/** 「弹」 in a ring, crossed out while there is none. */
private class DanmakuGlyph(context: Context) : View(context) {
    var on = false
        set(value) { field = value; invalidate() }
    var ink = Tv.WHITE
        set(value) { field = value; invalidate() }
    private val line = Paint(Paint.ANTI_ALIAS_FLAG).apply { strokeWidth = 2f; strokeCap = Paint.Cap.ROUND }
    private val word = Paint(Paint.ANTI_ALIAS_FLAG).apply { textSize = 14f; textAlign = Paint.Align.CENTER; typeface = Tv.BOLD }

    override fun onDraw(canvas: Canvas) {
        val x = width / 2f
        val y = height / 2f
        line.color = ink
        line.style = Paint.Style.STROKE
        line.strokeWidth = 2f
        canvas.drawCircle(x, y, 12f, line)
        word.color = ink
        canvas.drawText("弹", x, y - (word.ascent() + word.descent()) / 2, word)
        if (on) return
        line.strokeWidth = 4f
        line.color = if (android.graphics.Color.red(ink) < 128) Tv.WHITE else Tv.INK
        canvas.drawLine(x - 12, y + 12, x + 12, y - 12, line)
        line.strokeWidth = 2.6f
        line.color = ink
        canvas.drawLine(x - 12, y + 12, x + 12, y - 12, line)
    }
}

/** 文字按钮: 4K, 选集, 倍速, and the group tabs of a panel. */
internal class OsdText(context: Context, label: String, private val chosen: Boolean = false, touch: Boolean = false, onPress: () -> Unit) : FocusBox(context, 10f, zoom = 1.04f, ring = false) {
    private val words = context.text(if (touch) 28 else 26, face = Tv.MEDIUM, value = label)

    init {
        glows = false
        contentDescription = label
        layoutParams = linear(start = 8)
        if (touch) words.apply { gravity = Gravity.CENTER; minimumHeight = BUTTON; minimumWidth = BUTTON }
        val padding = if (touch) 20 else 22
        words.setPadding(padding, 12, padding, 12)
        addView(words)
        onOpen = onPress
        paint = { focused ->
            if (touch) {
                background = touchCapsule(if (focused) Tv.WHITE else if (chosen) Tv.ACCENT else TOUCH_FILL)
                setPadding(0, 0, 0, 0)
                words.setTextColor(if (focused || chosen) Tv.INK else Tv.WHITE)
            } else {
                background = if (chosen) Tv.round(0x33FFFFFF, radius) else null
                if (focused) words.setShadowLayer(0f, 0f, 0f, 0) else words.onPicture()
            }
        }
        if (!touch) {
            fill = Tv.WHITE
            shade = { words.setTextColor(Motion.mix(Tv.WHITE, Tv.INK, it)) }
        }
    }

    fun label(value: String) {
        if (words.text.toString() == value) return
        words.text = value
        contentDescription = value
    }

    fun compact(small: Boolean) { words.maxWidth = if (small) 120 else Int.MAX_VALUE }
}

/** ← → go through the buttons in order, however far apart they are, and stop at the ends. */
internal class OsdRow(context: Context) : LinearLayout(context) {
    init {
        gravity = Gravity.CENTER_VERTICAL
        clipChildren = false
        clipToPadding = false
    }

    override fun focusSearch(focused: View, direction: Int): View? {
        if (direction != FOCUS_LEFT && direction != FOCUS_RIGHT) return super.focusSearch(focused, direction)
        val all = (0 until childCount).map(::getChildAt).filter { it.isFocusable && it.visibility == VISIBLE }
        return all.getOrNull(all.indexOf(focused) + if (direction == FOCUS_RIGHT) 1 else -1) ?: focused
    }
}

/** Played, buffered and where 片头 / 片尾 begin and end. Touch devices also allow scrubbing. */
private class SeekLine(context: Context) : View(context) {
    private var at = 0f
    private var ahead = 0f
    private var marks = floatArrayOf()
    private val brush = Paint(Paint.ANTI_ALIAS_FLAG)
    private val rect = RectF()

    fun show(position: Long, duration: Long, buffered: Long) {
        val to = if (duration > 0) (position.toFloat() / duration).coerceIn(0f, 1f) else 0f
        val far = if (duration > 0) (buffered.toFloat() / duration).coerceIn(0f, 1f) else 0f
        // A film moves the line less than a pixel a second: nothing to draw then.
        if (kotlin.math.abs(to - at) * width < 0.5f && kotlin.math.abs(far - ahead) * width < 0.5f) return
        at = to
        ahead = far
        invalidate()
    }

    fun mark(places: FloatArray) {
        marks = places
        invalidate()
    }

    private fun bar(canvas: Canvas, to: Float, color: Int) {
        rect.set(0f, height / 2f - 3, width * to, height / 2f + 3)
        brush.color = color
        canvas.drawRoundRect(rect, 3f, 3f, brush)
    }

    override fun onDraw(canvas: Canvas) {
        bar(canvas, 1f, 0x33FFFFFF)
        bar(canvas, ahead, 0x59FFFFFF)
        bar(canvas, at, if (isClickable) Tv.ACCENT else Tv.WHITE)
        brush.color = Tv.INK
        for (m in marks) canvas.drawRect(width * m - 1.5f, height / 2f - 3, width * m + 1.5f, height / 2f + 3, brush)
        if (isClickable && width >= 32) {
            val x = (width * at).coerceIn(16f, width - 16f)
            brush.color = if (isPressed) 0x66A9B6FF else 0x33A9B6FF
            canvas.drawCircle(x, height / 2f, if (isPressed) 30f else 18f, brush)
            brush.color = Tv.WHITE
            canvas.drawCircle(x, height / 2f, if (isPressed) 16f else 11f, brush)
        }
    }
}

/**
 * The controls over the picture (lib/features/player/player_osd.dart), on the 1920 × 1080 canvas.
 * There is no glass under the bottom ones: the user does not want it, it is in the way of the subtitles.
 */
@SuppressLint("ViewConstructor")
internal class PlayerOsd(context: Context, private val on: Actions, private val touch: Boolean) : FrameLayout(context) {
    interface Actions {
        fun danmakuMenu(from: View)
        fun danmakuToggle()
        fun audioMenu(from: View)
        fun subtitleMenu(from: View)
        fun moreMenu(from: View?)
        fun rateMenu(from: View)
        fun playPause()
        fun next()
        fun sources()
        fun episodes()
        fun backButton()
    }

    private val title = context.text(if (touch) 34 else 32, face = if (touch) Tv.BOLD else Tv.MEDIUM).onPicture(12f)
    private val status = context.text(22, 0xD9FFFFFF.toInt()).onPicture().even()
    private val clock = context.text(22, 0xD9FFFFFF.toInt()).onPicture().even()
    private val position = context.text(if (touch) 26 else 24, face = Tv.MEDIUM, value = "00:00").onPicture().even()
    private val duration = context.text(if (touch) 26 else 24, if (touch) Tv.TEXT2 else Tv.WHITE, Tv.MEDIUM, value = "00:00").onPicture().even().apply { gravity = Gravity.END }
    private val line = SeekLine(context)
    val seekBar: View get() = line
    val danmaku: OsdIcon = OsdIcon(context, null, "弹幕设置") { on.danmakuMenu(danmaku) }.apply { onMenu = { on.danmakuToggle() } }
    private val audio: OsdIcon = OsdIcon(context, Icon.GRAPHIC_EQ, "音轨", iconSize = 32) { on.audioMenu(audio) }
    val subtitle: OsdIcon = OsdIcon(context, Icon.SUBTITLES_OUTLINED, "字幕", iconSize = 30) { on.subtitleMenu(subtitle) }
    private val more: OsdIcon = OsdIcon(context, Icon.MORE_HORIZ, "更多", iconSize = 34) { on.moreMenu(more) }
    val play = OsdIcon(context, Icon.PAUSE, "暂停", 76, 50) { on.playPause() }
    private val next = OsdIcon(context, Icon.SKIP_NEXT, "下一集", iconSize = 40) { on.next() }
    private val quality = OsdText(context, "资源", touch = touch) { on.sources() }
    private val episodes = OsdText(context, "选集", touch = touch) { on.episodes() }
    private val rate: OsdText = OsdText(context, "倍速", touch = touch) { on.rateMenu(rate) }
    private val tools = OsdRow(context)
    private val buttons = OsdRow(context)
    private val below = FrameLayout(context).apply { clipChildren = false; clipToPadding = false }
    private val column = context.column()
    private val timeline = context.row()
    private val shade = Paint()
    private val time = SimpleDateFormat("HH:mm", Locale.ROOT)
    var panel: View? = null
        private set
    var shown = true
        private set

    init {
        setWillNotDraw(false)
        clipChildren = false
        clipToPadding = false
        val edge = if (touch) TouchPlayerLayout.EDGE else Tv.SAFE
        val barHeight = if (touch) BUTTON else 44
        val buttonHeight = if (touch) BUTTON else 76
        if (touch) {
            tools.background = InsetDrawable(Tv.round(TOUCH_FILL, 42f, 1, 0x24FFFFFF), 0, 10, 0, 10)
            tools.setPadding(0, 0, 0, 0)
            for (button in listOf(danmaku, audio, subtitle, more)) button.forTouch(0)
            play.forTouch(Tv.ACCENT)
            next.forTouch()
            line.isClickable = true
            line.contentDescription = "拖动播放进度"
        }
        for (v in listOf(danmaku, audio, subtitle, more)) tools.addView(v)
        addView(context.row {
            if (touch) addView(OsdIcon(context, Icon.ARROW_BACK, "返回", BUTTON, 44) { on.backButton() }.forTouch())
            addView(title, linear(0, WRAP, start = if (touch) 12 else 0, weight = 1f))
            addView(status, linear(start = 24))
            addView(tools, linear(start = 24))
            addView(clock, linear(start = 20))
        }, frame(FILL, WRAP, Gravity.TOP, edge, if (touch) 12 else 54, edge))

        for (v in listOf(play, next)) buttons.addView(v)
        buttons.addView(View(context), linear(0, 1, weight = 1f))
        for (v in listOf(quality, episodes, rate)) buttons.addView(v)
        below.addView(buttons, frame(FILL, buttonHeight))
        val labelWidth = if (touch) 132 else 120
        column.addView(timeline.apply {
            addView(position, linear(labelWidth))
            addView(line, linear(0, barHeight, weight = 1f))
            addView(duration, linear(labelWidth))
        }, linear(FILL, barHeight))
        column.addView(below, linear(FILL, top = if (touch) 0 else 14))
        addView(column, frame(FILL, WRAP, Gravity.BOTTOM, edge, 0, edge, if (touch) TouchPlayerLayout.BOTTOM else 42))
        tick()
    }

    override fun onSizeChanged(w: Int, h: Int, oldw: Int, oldh: Int) {
        if (touch) {
            clock.visibility = if (w >= 1_400) VISIBLE else GONE
            status.visibility = if (w >= 1_200) VISIBLE else GONE
            // Both commands remain available under 更多 in narrower split-screen layouts.
            audio.visibility = if (w >= 900) VISIBLE else GONE
            subtitle.visibility = if (w >= 760) VISIBLE else GONE
            for (button in listOf(quality, episodes, rate)) button.compact(w < 900)
        }
        darken()
    }

    private fun darken() {
        if (height == 0) return
        shade.shader = if (touch) {
            // Keep the fades close to the controls instead of darkening half a tall tablet.
            val h = height.toFloat()
            val start = (1f - (TouchPlayerLayout.captionInset(panel?.layoutParams?.height) + 88f) / h).coerceAtLeast(0.30f)
            LinearGradient(0f, 0f, 0f, h, intArrayOf(0xBA050A14.toInt(), 0x00050A14, 0x00050A14, 0xD9050A14.toInt()),
                floatArrayOf(0f, minOf(176f / h, start), start, 1f), Shader.TileMode.CLAMP)
        } else LinearGradient(0f, 0f, 0f, height.toFloat(), intArrayOf(0xB3000000.toInt(), 0, 0, 0x80000000.toInt()),
            floatArrayOf(0f, 0.2f, if (panel == null) 0.62f else 0.4f, 1f), Shader.TileMode.CLAMP)
        invalidate()
    }

    override fun onDraw(canvas: Canvas) = canvas.drawRect(0f, 0f, width.toFloat(), height.toFloat(), shade)

    /** How much of the height the bottom controls cover, with a little air. */
    val covered: Float
        get() = if (!shown || height == 0) 0f else if (touch) TouchPlayerLayout.captionInset(panel?.layoutParams?.height).toFloat() / height
            else ((if (panel == null) 176f else 100f + (panel?.layoutParams?.height ?: 0)) / Tv.H + 0.015f)

    fun show(on: Boolean) {
        if (shown == on) return
        shown = on
        descendantFocusability = if (on) ViewGroup.FOCUS_AFTER_DESCENDANTS else ViewGroup.FOCUS_BLOCK_DESCENDANTS
        animate().cancel()
        if (on) {
            visibility = VISIBLE
            tick()
        }
        if (!FocusBox.animations) {
            alpha = if (on) 1f else 0f
            if (!on) visibility = INVISIBLE
            return
        }
        // Hidden controls are not drawn at all: over a playing film every frame counts on a weak box.
        animate().alpha(if (on) 1f else 0f).setDuration(Tv.SCROLL_MS).withEndAction { if (!shown) visibility = INVISIBLE }.start()
    }

    fun tick() { clock.text = time.format(Date()) }

    fun title(value: String) { title.text = value }

    fun status(value: String) { if (status.text.toString() != value) status.text = value }

    fun times(at: Long, length: Long, buffered: Long) {
        val now = PlayerRules.clock(at)
        if (position.text.toString() != now) position.text = now
        val whole = PlayerRules.clock(length)
        if (duration.text.toString() != whole) duration.text = whole
        line.show(at, length, buffered)
    }

    fun marks(places: List<Float>) = line.mark(places.toFloatArray())

    fun playing(on: Boolean) = play.set(if (on) Icon.PAUSE else Icon.PLAY_ARROW, if (on) "暂停" else "播放")

    /** What there is to press for this title. */
    fun title(quality: String?, episode: Boolean, hasNext: Boolean) {
        this.quality.visibility = if (quality == null) GONE else VISIBLE
        quality?.let(this.quality::label)
        next.visibility = if (episode) VISIBLE else GONE
        episodes.visibility = if (episode) VISIBLE else GONE
        next.isEnabled = hasNext
    }

    fun rate(value: Float) = rate.label(if (value == 1f) "倍速" else PlayerRules.rate(value) + "x")

    /** 播放资源 or 选集 in the buttons' place; null brings the buttons back. */
    fun panel(view: View?, height: Int = 0) {
        panel?.let(below::removeView)
        panel = view
        buttons.visibility = if (view == null) VISIBLE else GONE
        if (touch) timeline.visibility = if (view == null) VISIBLE else GONE
        if (view != null) below.addView(view, frame(FILL, height))
        darken()
    }
}

// ---- what lies on the picture beside the controls ----

/** 「跳过片头」 / 「下一集」: OK presses it wherever the focus is. */
internal class SkipPill(context: Context, label: String, icon: Icon, private val total: Int = 0) : LinearLayout(context) {
    private val number = context.text(18, Tv.INK, Tv.BOLD)
    /** What the ring shows, in seconds; it runs down smoothly between the whole seconds. */
    private var remain = total.toFloat()
    private var running: android.animation.ValueAnimator? = null

    init {
        val touch = (context as? EnginePlayerActivity)?.stage?.touchPlayer == true
        gravity = Gravity.CENTER_VERTICAL
        if (touch) {
            minimumHeight = BUTTON
            background = touchCapsule(Tv.ACCENT, 10)
        } else {
            background = Tv.round(Tv.WHITE, 40f)
            elevation = 12f
        }
        if (total > 0) {
            setPadding(18, 12, 24, 12)
            addView(object : FrameLayout(context) {
                private val ring = Paint(Paint.ANTI_ALIAS_FLAG).apply { style = Paint.Style.STROKE; strokeWidth = 3f }
                private val rect = RectF(2f, 2f, 38f, 38f)
                init { setWillNotDraw(false); addView(number, frame(gravity = Gravity.CENTER)) }
                override fun onDraw(canvas: Canvas) {
                    ring.color = 0x260B0C10
                    canvas.drawOval(rect, ring)
                    ring.color = Tv.INK
                    canvas.drawArc(rect, -90f, 360f * remain.coerceAtLeast(0f) / total, false, ring)
                }
            }, linear(40, 40, end = 12))
        } else setPadding(30, 16, 22, 16)
        addView(context.text(26, Tv.INK, Tv.BOLD, value = label))
        addView(context.icon(icon, 30, Tv.INK), linear(30, 30, start = 8))
        if (!touch) addView(context.text(16, 0xA60B0C10.toInt(), Tv.BOLD, value = "OK").apply {
            setPadding(10, 2, 10, 2)
            background = Tv.round(0, 6f, 1, 0x590B0C10)
        }, linear(start = 14))
        contentDescription = label
        count(total)
    }

    fun count(seconds: Int) {
        number.text = "$seconds"
        running?.cancel()
        val dial = if (childCount > 0) getChildAt(0) else null
        if (!Motion.on || dial == null) {
            remain = seconds.toFloat()
            dial?.invalidate()
            return
        }
        // From this second to the next one over a second, so the ring drains instead of ticking.
        running = android.animation.ValueAnimator.ofFloat(seconds.toFloat(), seconds - 1f).apply {
            duration = 1_000
            interpolator = android.view.animation.LinearInterpolator()
            addUpdateListener { remain = it.animatedValue as Float; dial?.invalidate() }
            start()
        }
    }

    override fun onDetachedFromWindow() {
        running?.cancel()
        super.onDetachedFromWindow()
    }
}

/** 媒体信息: names at the left, what is so at the right. */
internal class InfoPanel(context: Context) : LinearLayout(context) {
    private val rows = context.column()
    private var drawn = emptyList<Pair<String, String>>()

    init {
        orientation = VERTICAL
        setPadding(28, 28, 28, 28)
        background = Tv.round(0xD914161E.toInt(), 24f, 1, Tv.LINE)
        addView(context.text(28, face = Tv.BOLD, value = "媒体信息"))
        addView(rows, linear(FILL, top = 16))
    }

    fun show(list: List<Pair<String, String>>) {
        if (list.map { it.first } != drawn.map { it.first }) {
            rows.removeAllViews()
            for ((name, _) in list) rows.addView(context.row {
                gravity = Gravity.TOP
                addView(context.text(18, Tv.TEXT3, value = name), linear(130))
                addView(context.text(18, lines = 3), linear(0, WRAP, weight = 1f))
            }, linear(FILL, bottom = 8))
        }
        list.forEachIndexed { i, (_, value) -> ((rows.getChildAt(i) as ViewGroup).getChildAt(1) as TextView).let { if (it.text.toString() != value) it.text = value } }
        drawn = list
    }
}

// ---- menus that open beside their button (lib/ui/panels/context_menu.dart, anchored) ----

/** One line; with [items] it opens another menu beside it, and coming back shows the new values. [stay]: to be pressed again and again. */
internal class PlayItem(
    val label: String, val icon: Icon, val detail: String? = null, val title: String = "", val stay: Boolean = false,
    val items: (() -> List<PlayItem>)? = null, val run: () -> Unit = {},
)

/** Opens menus on [stage]: at the button that was pressed, or from the right edge when the menu key opened it. */
internal class PlayMenus(private val stage: Stage) {
    private val app get() = stage.activity

    fun open(title: String, from: View?, start: Int = 0, items: () -> List<PlayItem>) = show(title, items, from, null, 0, start)

    private fun show(title: String, items: () -> List<PlayItem>, button: View?, line: View?, depth: Int, start: Int,
        refreshParent: (() -> Unit)? = null) {
        val touch = stage.touchPlayer
        val side = touch || button == null && line == null || depth > 0 && line?.tag == SIDE
        val list = app.column()
        val sheet = app.column {
            isClickable = true
            if (side) {
                if (touch) setPadding(20, 14, 20, 20) else setPadding(32, 36, 32, 28)
                // The TV menu has no panel behind it (user 2026-12-30): rows sit on the dimmed picture.
                background = if (touch) Tv.round(0xF9101725.toInt(), 40f, 1, 0x26FFFFFF) else null
                if (touch) addView(app.row {
                    addView(OsdIcon(app, Icon.ARROW_BACK, "返回", BUTTON, 40) { stage.back() }.forTouch())
                    addView(app.text(34, face = Tv.BOLD, value = title), linear(0, start = 12, weight = 1f))
                }, linear(FILL, bottom = 12))
                else addView(app.text(32, face = Tv.BOLD, value = title), linear(FILL, bottom = 12))
            } else {
                setPadding(10, 10, 10, 10)
                background = null
                if (title.isNotEmpty()) addView(app.text(18, Tv.TEXT3, value = title), linear(FILL, start = 12, top = 8, end = 12, bottom = 6))
            }
            addView(LimitedScroll(app, if (side) 880 else 900).apply { if (!side) setPadding(0, 0, 0, 0); addView(list) }, linear(FILL))
        }
        var picked: (() -> Unit)? = null
        fun fill(focus: Int, submenu: String? = null) {
            val entries = items()
            list.removeAllViews()
            entries.forEachIndexed { i, item ->
                val row = Row(app, item, side, touch)
                row.tag = if (side) SIDE else null
                row.onOpen = {
                    if (item.stay) {
                        item.run()
                        fill(i)
                    } else if (item.items == null) {
                        if (refreshParent != null) picked = item.run
                        stage.close(sheet)
                        if (refreshParent == null) item.run()
                    } else {
                        val refresh: (() -> Unit)? = if (touch) null else ({
                            if (row.isFocused && sheet.isAttachedToWindow) fill(i, item.title)
                        })
                        show(item.title.ifEmpty { item.label }, item.items, null, row, depth + 1, 0, refresh)
                    }
                }
                val height = when {
                    touch -> if (item.detail == null) BUTTON else 116
                    side -> if (item.detail == null) 68 else 88
                    else -> if (item.detail == null) 50 else 64
                }
                list.addView(row, linear(FILL, height, top = if (side && i > 0 && !touch) 10 else 0))
            }
            // Saving a mark can insert a "clear" row above the submenu that opened it.
            val index = if (submenu == null) focus else entries.indexOfFirst { it.items != null && it.title == submenu }.takeIf { it >= 0 } ?: focus
            list.getChildAt(index.coerceIn(0, (list.childCount - 1).coerceAtLeast(0)))?.requestFocus()
        }
        fill(0)
        if (touch) stage.onUncovered(sheet) { fill(list.indexOfChild(list.focusedChild).coerceAtLeast(0)) }
        val wide = if (side) 560 else 380
        sheet.measure(View.MeasureSpec.makeMeasureSpec(wide, View.MeasureSpec.EXACTLY), View.MeasureSpec.makeMeasureSpec(Tv.H - 32, View.MeasureSpec.AT_MOST))
        val high = sheet.measuredHeight
        val at = when {
            touch -> frame(720, WRAP, Gravity.END or Gravity.CENTER_VERTICAL, top = 14, right = 20, bottom = 14)
            side -> frame(wide, WRAP, Gravity.END or Gravity.CENTER_VERTICAL, right = 32 + depth * 584)
            line != null -> spot(line).let { r ->
                val left = if (r.right + 6 + wide > Tv.W - 16) r.left - 16 - wide else r.right + 6
                frame(wide, WRAP, left = left.coerceIn(16, Tv.W - wide - 16), top = (r.top - 10).coerceIn(16, (Tv.H - high - 16).coerceAtLeast(16)))
            }
            else -> spot(button!!).let { r ->
                val left = if (r.left + wide > Tv.W - 16) r.right - wide else r.left
                val under = r.bottom + 10
                val top = if (under + high > Tv.H - 16 && r.top - 10 - high >= 16) r.top - 10 - high else under
                frame(wide, WRAP, left = left.coerceIn(16, Tv.W - wide - 16), top = top.coerceIn(16, (Tv.H - high - 16).coerceAtLeast(16)))
            }
        }
        // Stage restores the original row before onClosed. Apply the TV choice, then rebuild
        // its parent synchronously while that row still owns focus. Back has no choice to apply.
        // Without a panel the words need the picture darkened, whichever way the menu opened.
        stage.open(sheet, at, if (depth == 0 && !touch) 0x8C07080B.toInt() else if (side && depth == 0) 0x6607080B else 0, onClosed = {
            picked?.invoke()
            refreshParent?.invoke()
        }) { list.getChildAt(start.coerceIn(0, (list.childCount - 1).coerceAtLeast(0))) }
    }

    /** Where a view is on the canvas, without its growth while focused. */
    private fun spot(view: View): android.graphics.Rect {
        val r = android.graphics.Rect(0, 0, view.width, view.height)
        stage.canvas.offsetDescendantRectToMyCoords(view, r)
        return r
    }

    private class Row(context: Context, item: PlayItem, big: Boolean, touch: Boolean) : FocusBox(context, if (touch) 14f else 0f, zoom = if (big) 1.02f else 1f, ring = false) {
        init {
            glows = false
            contentDescription = listOfNotNull(item.label, item.detail).joinToString("，")
            val glyph = context.icon(item.icon, if (touch) 38 else if (big) 26 else 22, if (big) Tv.WHITE else 0xE6FFFFFF.toInt())
            val name = context.text(if (touch) 28 else if (big) 22 else 20, value = item.label)
            val detail = item.detail?.let { context.text(if (touch) 22 else if (big) 17 else 15, 0x99FFFFFF.toInt(), value = it) }
            val more = if (item.items == null) null else context.icon(Icon.CHEVRON_RIGHT, if (big) 28 else 22, 0x80FFFFFF.toInt())
            addView(context.row {
                setPadding(if (big) 20 else 12, 0, if (big) 20 else 12, 0)
                addView(glyph)
                addView(context.column {
                    addView(name)
                    detail?.let { addView(it, linear(top = 2)) }
                }, linear(0, WRAP, start = if (big) 16 else 12, weight = 1f))
                more?.let { addView(it) }
            }, FILL, FILL)
            paint = { focused ->
                // No panel behind TV menus: a soft shadow keeps the words readable on a bright picture.
                if (!touch) listOfNotNull(name, detail).forEach { it.setShadowLayer(if (focused && big) 0f else 6f, 0f, 1f, 0xCC000000.toInt()) }
                background = if (touch) RippleDrawable(ColorStateList.valueOf(0x339FAEFF),
                    Tv.round(if (focused) Tv.WHITE else 0, 20f), Tv.round(Tv.WHITE, 20f))
                    else Tv.round(if (big) (if (focused) Tv.WHITE else 0) else if (focused) 0x1FFFFFFF else 0, radius)
                if (big) {
                    val ink = if (focused) Tv.INK else Tv.WHITE
                    name.setTextColor(ink)
                    glyph.tint(if (touch && !focused) Tv.ACCENT else ink)
                    more?.tint(if (focused) Tv.INK else 0x99FFFFFF.toInt())
                    detail?.setTextColor(if (focused) 0x990B0C10.toInt() else 0x99FFFFFF.toInt())
                }
            }
        }
    }

    private companion object { const val SIDE = "side" }
}
