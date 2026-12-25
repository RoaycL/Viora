package com.viora.nativeplayer.tv

import android.content.Context
import android.graphics.Bitmap
import android.graphics.BlurMaskFilter
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.LinearGradient
import android.graphics.Paint
import android.graphics.Rect
import android.graphics.RectF
import android.graphics.Shader
import android.graphics.Typeface
import android.graphics.drawable.Drawable
import android.graphics.drawable.GradientDrawable
import android.text.TextUtils
import android.util.TypedValue
import android.view.Gravity
import android.view.KeyEvent
import android.view.View
import android.view.ViewGroup
import android.view.ViewOutlineProvider
import android.view.animation.DecelerateInterpolator
import android.widget.FrameLayout
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.ProgressBar
import android.widget.TextView

/** The stable app's design tokens (lib/app/theme.dart). Everything is drawn on a 1920 × 1080 canvas that is scaled to the screen. */
internal object Tv {
    const val W = 1920
    const val H = 1080
    const val SAFE = 96
    const val TOP_BAR = 108
    const val PAGE_TOP = TOP_BAR + 36
    const val ROW_GAP = 24
    /** Room around a row or grid for the focused card's growth and glow. */
    const val BLEED = 28

    const val BG = 0xFF07080B.toInt()
    const val INK = 0xFF0B0C10.toInt()
    const val WHITE = Color.WHITE
    const val TEXT2 = 0xC7FFFFFF.toInt()
    const val TEXT3 = 0x8CFFFFFF.toInt()
    const val MUTED = 0x66FFFFFF
    const val RATING = 0xFFFFD27A.toInt()
    const val OK = 0xFF5BE38A.toInt()
    const val WARN = 0xFFFFC56B.toInt()
    const val BAD = 0xFFFF6B6B.toInt()
    const val ADULT = 0xFFFF8FA3.toInt()
    const val ACCENT = 0xFFA9B6FF.toInt()
    /** Glass without blur: what the stable app draws on a TV (低配模式). */
    const val PANEL = 0xDE24262D.toInt()
    const val PANEL_DARK = 0xF012141C.toInt()
    const val GLASS = 0x14FFFFFF
    const val GLASS_STRONG = 0x26FFFFFF
    const val LINE = 0x17FFFFFF

    const val FOCUS_MS = 150L
    const val SCROLL_MS = 250L
    val EASE: android.view.animation.Interpolator = DecelerateInterpolator(1.5f)

    val REGULAR: Typeface = Typeface.DEFAULT
    val MEDIUM: Typeface = Typeface.create("sans-serif-medium", Typeface.NORMAL)
    val BOLD: Typeface = Typeface.DEFAULT_BOLD
    val LIGHT: Typeface = Typeface.create("sans-serif-light", Typeface.NORMAL)
    val BLACK: Typeface = Typeface.create("sans-serif-black", Typeface.NORMAL)

    private val PLACEHOLDERS = listOf(
        0xFF2E5C8A to 0xFF0C1626, 0xFF7A4A2E to 0xFF1E120A, 0xFF5A3C8A to 0xFF120C22,
        0xFF2E6A5C to 0xFF0A1A16, 0xFF6A2E4A to 0xFF1A0A12, 0xFF3A4A4A to 0xFF0E1414,
    )

    /** What stands where a picture is missing: the same colours for the same title. */
    fun placeholder(seed: String, radius: Float = 0f): Drawable = PLACEHOLDERS[seed.sumOf { it.code } % PLACEHOLDERS.size].let { (base, deep) ->
        GradientDrawable(GradientDrawable.Orientation.TL_BR, intArrayOf(base.toInt(), deep.toInt())).apply { cornerRadius = radius }
    }

    fun round(color: Int, radius: Float, stroke: Int = 0, strokeColor: Int = 0, dashed: Boolean = false) = GradientDrawable().apply {
        setColor(color)
        cornerRadius = radius
        if (stroke > 0) if (dashed) setStroke(stroke, strokeColor, 12f, 8f) else setStroke(stroke, strokeColor)
    }
}

internal const val WRAP = ViewGroup.LayoutParams.WRAP_CONTENT
internal const val FILL = ViewGroup.LayoutParams.MATCH_PARENT

internal fun linear(w: Int = WRAP, h: Int = WRAP, top: Int = 0, start: Int = 0, end: Int = 0, bottom: Int = 0, weight: Float = 0f) =
    LinearLayout.LayoutParams(w, h, weight).apply { setMargins(start, top, end, bottom) }

internal fun frame(w: Int = WRAP, h: Int = WRAP, gravity: Int = Gravity.TOP or Gravity.START, left: Int = 0, top: Int = 0, right: Int = 0, bottom: Int = 0) =
    FrameLayout.LayoutParams(w, h, gravity).apply { setMargins(left, top, right, bottom) }

internal fun Context.text(
    size: Int, color: Int = Tv.WHITE, face: Typeface = Tv.REGULAR, lines: Int = 1, value: CharSequence = "", height: Float = 0f,
) = TextView(this).apply {
    setTextSize(TypedValue.COMPLEX_UNIT_PX, size.toFloat())
    setTextColor(color)
    typeface = face
    if (lines > 0) maxLines = lines
    if (lines == 1) isSingleLine = true
    ellipsize = TextUtils.TruncateAt.END
    includeFontPadding = false
    if (height > 0) setLineSpacing((size * height - paint.getFontMetricsInt(null)).coerceAtLeast(0f), 1f)
    text = value
}

internal fun Context.column(build: LinearLayout.() -> Unit = {}) = LinearLayout(this).apply {
    orientation = LinearLayout.VERTICAL
    clipChildren = false
    clipToPadding = false
    build()
}

internal fun Context.row(build: LinearLayout.() -> Unit = {}) = LinearLayout(this).apply {
    orientation = LinearLayout.HORIZONTAL
    gravity = Gravity.CENTER_VERTICAL
    clipChildren = false
    clipToPadding = false
    build()
}

internal fun Context.icon(icon: Icon, size: Int, color: Int = Tv.WHITE) = ImageView(this).apply {
    setImageDrawable(IconDrawable(icon, color, size))
    layoutParams = linear(size, size)
}

internal fun ImageView.tint(color: Int) { (drawable as? IconDrawable)?.tint(color) }

internal fun Context.spinner(size: Int, color: Int = Tv.WHITE) = ProgressBar(this).apply {
    isIndeterminate = true
    indeterminateTintList = android.content.res.ColorStateList.valueOf(color)
    layoutParams = linear(size, size)
}

internal fun View.clipRound(radius: Float) {
    outlineProvider = object : ViewOutlineProvider() {
        override fun getOutline(view: View, outline: android.graphics.Outline) = outline.setRoundRect(0, 0, view.width, view.height, radius)
    }
    clipToOutline = true
}

/** A small label on dark glass or a colour. */
internal fun Context.tag(value: String, color: Int = Tv.WHITE, fill: Int = 0x24FFFFFF, size: Int = 14, padH: Int = 10, padV: Int = 3) =
    text(size, color, Tv.MEDIUM, value = value).apply {
        setPadding(padH, padV, padH, padV)
        background = Tv.round(fill, 6f)
    }

/**
 * The stable app's focusable (lib/ui/focus/focusable.dart) as it looks on a TV: focus grows it,
 * draws a white ring with a faint halo and a blue glow under it. OK opens on release, a long
 * press (or the menu key) opens the menu.
 */
internal open class FocusBox(
    context: Context, val radius: Float, private val zoom: Float = 1.08f, private val ring: Boolean = true, private val fromLeft: Boolean = false,
) : FrameLayout(context) {
    var onOpen: (() -> Unit)? = null
    var onMenu: (() -> Unit)? = null
    /** 播放键 on the remote. */
    var onPlay: (() -> Unit)? = null
    var onFocus: ((Boolean) -> Unit)? = null
    /** Repaints what is inside: called at once and whenever the focus comes or goes. */
    var paint: ((Boolean) -> Unit)? = null
        set(value) {
            field = value
            value?.invoke(isFocused)
        }
    /** The glow under it; off for see-through boxes, where it would shine through. */
    var glows = true

    init {
        isFocusable = true
        isClickable = true
        clipChildren = false
        clipToPadding = false
        // Without a background a group skips draw(), and with it the ring.
        setWillNotDraw(false)
        defaultFocusHighlightEnabled(false)
        setOnClickListener { if (isEnabled) onOpen?.invoke() }
        setOnLongClickListener { onMenu?.invoke(); onMenu != null }
    }

    private fun defaultFocusHighlightEnabled(on: Boolean) {
        if (android.os.Build.VERSION.SDK_INT >= 26) defaultFocusHighlightEnabled = on
    }

    override fun onKeyDown(keyCode: Int, event: KeyEvent): Boolean {
        if (event.repeatCount == 0) when (keyCode) {
            KeyEvent.KEYCODE_MENU -> onMenu?.let { it(); return true }
            KeyEvent.KEYCODE_MEDIA_PLAY, KeyEvent.KEYCODE_MEDIA_PLAY_PAUSE -> onPlay?.let { it(); return true }
        }
        return super.onKeyDown(keyCode, event)
    }

    override fun onFocusChanged(gainFocus: Boolean, direction: Int, previouslyFocusedRect: Rect?) {
        super.onFocusChanged(gainFocus, direction, previouslyFocusedRect)
        pivotX = if (fromLeft) 0f else width / 2f
        pivotY = height / 2f
        val to = if (gainFocus) zoom else 1f
        // In front of its neighbours without a shadow of its own.
        translationZ = if (gainFocus) 1f else 0f
        if (animations) animate().scaleX(to).scaleY(to).setDuration(Tv.FOCUS_MS).setInterpolator(Tv.EASE).start() else {
            scaleX = to
            scaleY = to
        }
        paint?.invoke(gainFocus)
        onFocus?.invoke(gainFocus)
        invalidate()
    }

    override fun draw(canvas: Canvas) {
        if (isFocused && glows && isEnabled) Glow.draw(canvas, width, height, radius, if (ring) 6f else 4f, if (ring) 0x1FFFFFFF else 0x47FFFFFF)
        super.draw(canvas)
        if (isFocused && ring) Glow.ring(canvas, width, height, radius)
    }

    companion object {
        /** Off when the system asks for less motion. */
        var animations = true
    }
}

/** The focus glow: blurred once a size, small, then only stretched. */
private object Glow {
    private const val SMALL = 8
    private const val SPREAD = 64
    private val cache = object : android.util.LruCache<Long, Bitmap>(24) {}
    private val image = Paint(Paint.FILTER_BITMAP_FLAG).apply { color = 0x738CA0FF }
    private val halo = Paint(Paint.ANTI_ALIAS_FLAG).apply { style = Paint.Style.STROKE }
    private val line = Paint(Paint.ANTI_ALIAS_FLAG).apply { style = Paint.Style.STROKE; strokeWidth = 3f; color = Color.WHITE }
    private val rect = RectF()

    fun draw(canvas: Canvas, w: Int, h: Int, radius: Float, spread: Float, haloColor: Int) {
        if (w <= 0 || h <= 0) return
        val key = w.toLong() shl 32 or (h.toLong() shl 12) or radius.toLong()
        val bitmap = cache.get(key) ?: blurred(w, h, radius).also { cache.put(key, it) }
        rect.set(-SPREAD.toFloat(), -SPREAD + 18f, w + SPREAD.toFloat(), h + SPREAD + 18f)
        canvas.drawBitmap(bitmap, null, rect, image)
        halo.strokeWidth = spread
        halo.color = haloColor
        rect.set(-spread / 2, -spread / 2, w + spread / 2, h + spread / 2)
        val r = minOf(radius, minOf(w, h) / 2f) + spread / 2
        canvas.drawRoundRect(rect, r, r, halo)
    }

    private fun blurred(w: Int, h: Int, radius: Float): Bitmap {
        val bitmap = Bitmap.createBitmap((w + SPREAD * 2) / SMALL + 1, (h + SPREAD * 2) / SMALL + 1, Bitmap.Config.ALPHA_8)
        val paint = Paint(Paint.ANTI_ALIAS_FLAG).apply { maskFilter = BlurMaskFilter(50f / SMALL, BlurMaskFilter.Blur.NORMAL) }
        val m = SPREAD / SMALL.toFloat()
        val r = minOf(radius, minOf(w, h) / 2f) / SMALL
        Canvas(bitmap).drawRoundRect(RectF(m, m, m + w / SMALL.toFloat(), m + h / SMALL.toFloat()), r, r, paint)
        return bitmap
    }

    fun ring(canvas: Canvas, w: Int, h: Int, radius: Float) {
        rect.set(1.5f, 1.5f, w - 1.5f, h - 1.5f)
        val r = minOf(radius, minOf(w, h) / 2f) - 1.5f
        canvas.drawRoundRect(rect, r, r, line)
    }
}

/** 胶囊按钮 (lib/ui/widgets/buttons.dart): glass, white with a glow while focused; [large] for the main action. */
internal class PillButton(context: Context, label: String, icon: Icon? = null, large: Boolean = false, onPress: (() -> Unit)? = null) :
    FocusBox(context, (if (large) 76 else 68) / 2f, zoom = 1.04f, ring = false, fromLeft = true) {
    private val high = if (large) 76 else 68
    private val words = context.text(if (large) 26 else 24, face = if (large) Tv.BOLD else Tv.MEDIUM, value = label)
    private val glyph = ImageView(context)
    private val wait = context.spinner(if (large) 26 else 22)
    private val line = context.row()
    private var shown: Icon? = null
    private var able = true

    var label: String
        get() = words.text.toString()
        set(value) { words.text = value }
    var busy = false
        set(value) {
            field = value
            wait.visibility = if (value) View.VISIBLE else View.GONE
            glyph.visibility = if (value || shown == null) View.GONE else View.VISIBLE
        }

    init {
        val size = if (large) 32 else 28
        line.setPadding(if (icon == null) 32 else 28, 0, if (large) 40 else 32, 0)
        line.addView(wait, linear(if (large) 26 else 22, if (large) 26 else 22, end = 16))
        line.addView(glyph, linear(size, size, end = 12))
        line.addView(words)
        addView(line, frame(h = high))
        icon(icon)
        busy = false
        onOpen = onPress
        isEnabled = onPress != null
        contentDescription = label
        paint = ::repaint
    }

    fun icon(next: Icon?) {
        shown = next
        if (next != null) glyph.setImageDrawable(IconDrawable(next, ink(isFocused)))
        busy = busy
    }

    /** A waiting button keeps its place in the row: it can be focused, it only does nothing. The system never focuses a disabled view, so it isn't told. */
    override fun isEnabled() = able

    override fun setEnabled(enabled: Boolean) {
        able = enabled
        repaint(isFocused)
    }

    private fun ink(focused: Boolean) = if (!isEnabled) Tv.TEXT3 else if (focused) Tv.INK else Tv.WHITE

    private fun repaint(focused: Boolean) {
        val white = focused && isEnabled
        background = if (white) Tv.round(Tv.WHITE, high / 2f) else Tv.round(0xDE2F3138.toInt(), high / 2f, 1, 0x2EFFFFFF)
        words.setTextColor(ink(focused))
        glyph.tint(ink(focused))
        wait.indeterminateTintList = android.content.res.ColorStateList.valueOf(ink(focused))
    }
}

/** 圆形图标按钮 (收藏、已看、更多). */
internal class CircleButton(context: Context, icon: Icon, name: String, onPress: () -> Unit) : FocusBox(context, 34f, ring = false) {
    private val glyph = ImageView(context)
    private var tone = Tv.WHITE

    init {
        contentDescription = name
        addView(glyph, frame(28, 28, Gravity.CENTER))
        minimumWidth = 68
        minimumHeight = 68
        layoutParams = linear(68, 68)
        onOpen = onPress
        set(icon)
        paint = { focused ->
            background = if (focused) Tv.round(Tv.WHITE, 34f) else Tv.round(0xDE2F3138.toInt(), 34f, 1, 0x2EFFFFFF)
            glyph.tint(if (focused) Tv.INK else tone)
        }
    }

    fun set(icon: Icon, tone: Int = Tv.WHITE) {
        this.tone = tone
        glyph.setImageDrawable(IconDrawable(icon, if (isFocused) Tv.INK else tone))
    }
}

/** A choice among a few (排序, 季, 筛选): white while focused, stronger glass while chosen. */
internal class Chip(context: Context, label: String, chosen: Boolean = false, icon: Icon? = null, high: Int = 56, size: Int = 22, onPress: () -> Unit) :
    FocusBox(context, high / 2f, zoom = 1.06f, ring = false) {
    private val words = context.text(size, value = label)
    private val glyph = icon?.let { context.icon(it, 24) }

    init {
        addView(context.row {
            setPadding(26, 0, 26, 0)
            glyph?.let { addView(it, linear(24, 24, end = 10)) }
            addView(words)
        }, frame(h = high))
        contentDescription = label
        onOpen = onPress
        isSelected = chosen
        paint = { repaint() }
    }

    var chosen: Boolean
        get() = isSelected
        set(value) {
            isSelected = value
            repaint()
        }

    fun label(value: String) { words.text = value }

    private fun repaint() {
        background = if (isFocused) Tv.round(Tv.WHITE, 40f) else if (isSelected) Tv.round(0x33FFFFFF, 40f, 1, 0x33FFFFFF) else Tv.round(Tv.GLASS, 40f, 1, Tv.LINE)
        val ink = if (isFocused) Tv.INK else if (isSelected) Tv.WHITE else Tv.TEXT2
        words.setTextColor(ink)
        words.typeface = if (isFocused || isSelected) Tv.MEDIUM else Tv.REGULAR
        glyph?.tint(ink)
    }
}

/** The page's backdrop: the title's picture, darker at the left and gone at the bottom (lib/ui/widgets/backdrop.dart). */
internal class Backdrop(context: Context, private val fadeFrom: Float = 0.4f, private val dimLeft: Boolean = true) : FrameLayout(context) {
    private var front = ImageView(context)
    private var behind = ImageView(context)
    private val left = Paint()
    private val bottom = Paint()

    init {
        for (view in listOf(behind, front)) {
            view.scaleType = ImageView.ScaleType.CENTER_CROP
            view.alpha = 0f
            addView(view, FILL, FILL)
        }
    }

    override fun onSizeChanged(w: Int, h: Int, oldw: Int, oldh: Int) {
        left.shader = LinearGradient(0f, 0f, w.toFloat(), 0f, intArrayOf(0x9907080B.toInt(), 0x8007080B.toInt(), 0x1F07080B, 0x0007080B),
            floatArrayOf(0f, 0.32f, 0.65f, 1f), Shader.TileMode.CLAMP)
        bottom.shader = LinearGradient(0f, 0f, 0f, h.toFloat(), intArrayOf(0x0007080B, 0xD907080B.toInt(), Tv.BG),
            floatArrayOf(fadeFrom, fadeFrom + 0.26f, (fadeFrom + 0.42f).coerceAtMost(1f)), Shader.TileMode.CLAMP)
    }

    override fun dispatchDraw(canvas: Canvas) {
        super.dispatchDraw(canvas)
        if (dimLeft) canvas.drawRect(0f, 0f, width.toFloat(), height.toFloat(), left)
        canvas.drawRect(0f, 0f, width.toFloat(), height.toFloat(), bottom)
    }

    /** Fades over to [bitmap], or to [seed]'s colours when there is no picture. */
    fun show(bitmap: Bitmap?, seed: String) {
        val next = behind
        behind = front
        front = next
        if (bitmap != null) next.setImageBitmap(bitmap) else next.setImageDrawable(Tv.placeholder(seed))
        next.animate().cancel()
        behind.animate().cancel()
        next.bringToFront()
        if (!FocusBox.animations || !fades) {
            next.alpha = 1f
            behind.alpha = 0f
            return
        }
        next.alpha = 0f
        val old = behind
        // The old one goes once it is covered, so a full screen is not drawn twice all the time.
        next.animate().alpha(1f).setDuration(400).withEndAction { if (old === behind) { old.alpha = 0f; old.setImageDrawable(null) } }.start()
    }

    companion object {
        /** Off with 流畅优先: a change of picture is not drawn twice for 400 ms. */
        var fades = false
    }
}
