package com.viora.nativeplayer.tv

import android.animation.ValueAnimator
import android.annotation.SuppressLint
import android.content.Context
import android.graphics.Rect
import android.view.FocusFinder
import android.view.View
import android.view.ViewGroup
import android.widget.LinearLayout
import android.widget.ScrollView

/**
 * A page made of lines (a hero, rows of cards, buttons, settings). Up and down go from line to
 * line, and each line gives the focus back to the item it had; left and right stay inside a line,
 * as the stable app's row focus does (lib/ui/focus/row_focus.dart).
 */
internal interface Line {
    /** What takes the focus when it comes from another line; null passes on to the next one. */
    fun focusTarget(): View?
    /** The page scrolls to the focused item, not to the whole line. */
    val tall: Boolean get() = false
}

internal fun firstFocusable(view: View): View? {
    if (view.visibility != View.VISIBLE) return null
    if (view is Line) return view.focusTarget()
    if (view.isFocusable && view.isEnabledForFocus()) return view
    if (view is ViewGroup) for (i in 0 until view.childCount) firstFocusable(view.getChildAt(i))?.let { return it }
    return null
}

private fun View.isEnabledForFocus() = isEnabled || this is PillButton

/** A line of ordinary views side by side (or a block of them): it remembers which one had the focus. */
@SuppressLint("ViewConstructor")
internal open class LineBox(context: Context, private val block: Boolean = false, build: LineBox.() -> Unit = {}) : LinearLayout(context), Line {
    private var last: View? = null
    override val tall get() = block

    init {
        orientation = if (block) VERTICAL else HORIZONTAL
        clipChildren = false
        clipToPadding = false
        build()
    }

    override fun requestChildFocus(child: View, focused: View) {
        super.requestChildFocus(child, focused)
        last = focused
    }

    override fun focusTarget(): View? {
        last?.takeIf { it.isShown && it.isAttachedToWindow && it.isFocusable && inside(it) }?.let { return it }
        for (i in 0 until childCount) firstFocusable(getChildAt(i))?.let { return it }
        return null
    }

    private fun inside(view: View): Boolean {
        var v = view.parent
        while (v != null) { if (v === this) return true; v = v.parent }
        return false
    }

    fun forget() { last = null }
}

/** The scrolling column of lines. */
@SuppressLint("ViewConstructor")
internal class LinesView(context: Context, top: Int = Tv.PAGE_TOP, bottom: Int = 96, private val leading: Int = Tv.SAFE, private val trailing: Int = Tv.SAFE) : ScrollView(context) {
    val column = context.column()
    /** Called with the scroll offset, e.g. to slide the tab bar away. */
    var onScroll: ((Int) -> Unit)? = null
    /** The focus wants to go above the first line. */
    var above: (() -> View?)? = null
    /** The focus wants to leave at the left. */
    var aside: (() -> View?)? = null
    /** The lines are being replaced: the page stays where it is. */
    var still = false
    private var runner: ValueAnimator? = null

    init {
        isVerticalScrollBarEnabled = false
        isFocusable = false
        clipChildren = false
        clipToPadding = false
        overScrollMode = OVER_SCROLL_NEVER
        descendantFocusability = FOCUS_AFTER_DESCENDANTS
        column.setPadding(0, top, 0, bottom)
        addView(column, LayoutParams(FILL, WRAP))
    }

    fun add(view: View, w: Int = FILL, h: Int = WRAP, top: Int = 0, inset: Boolean = true) {
        column.addView(view, linear(w, h, top = top, start = if (inset) leading else 0, end = if (inset && w == FILL) trailing else 0))
    }

    private fun lines(): List<View> = (0 until column.childCount).map(column::getChildAt).filter { it is Line && it.visibility == View.VISIBLE }

    private fun lineOf(view: View): View? {
        var v: View = view
        while (v.parent !== column) v = v.parent as? View ?: return null
        return v
    }

    fun focusFirst(): Boolean = lines().firstNotNullOfOrNull { (it as Line).focusTarget() }?.requestFocus() == true

    fun atTop() = lines().firstOrNull()?.hasFocus() != false

    override fun focusSearch(focused: View, direction: Int): View? {
        val line = lineOf(focused) ?: return super.focusSearch(focused, direction)
        val within = (line as? ViewGroup)?.let { FocusFinder.getInstance().findNextFocus(it, focused, direction) }
        if (direction == FOCUS_LEFT || direction == FOCUS_RIGHT) return within ?: (if (direction == FOCUS_LEFT) aside?.invoke() else null) ?: focused
        if (direction != FOCUS_UP && direction != FOCUS_DOWN) return super.focusSearch(focused, direction)
        if (within != null && (line as? Line)?.tall == true) return within
        val all = lines()
        var at = all.indexOf(line) + if (direction == FOCUS_DOWN) 1 else -1
        while (at in all.indices) {
            (all[at] as Line).focusTarget()?.let { return it }
            at += if (direction == FOCUS_DOWN) 1 else -1
        }
        if (direction == FOCUS_UP) {
            scrollToY(0)
            return above?.invoke() ?: focused
        }
        return focused
    }

    // The page follows the focused line itself.
    override fun computeScrollDeltaToGetChildRectOnScreen(rect: Rect?) = 0

    override fun requestChildFocus(child: View?, focused: View?) {
        super.requestChildFocus(child, focused)
        if (!still) focused?.let(::reveal)
    }

    private fun reveal(focused: View) {
        val line = lineOf(focused) ?: return
        if (line === lines().firstOrNull() && (line as Line).tall.not()) return scrollToY(0)
        val rect = Rect(0, 0, line.width, line.height)
        if ((line as? Line)?.tall == true) focused.getDrawingRect(rect).also { offsetDescendantRectToMyCoords(focused, rect) }
        else offsetDescendantRectToMyCoords(line, rect)
        // Coordinates are of the content: already independent of the scroll position.
        val target = if ((line as? Line)?.tall == true) {
            val room = 220
            if (rect.top - room < scrollY) rect.top - room else if (rect.bottom + room > scrollY + height) rect.bottom + room - height else scrollY
        } else rect.top - ((height - rect.height()) * 0.32f).toInt()
        scrollToY(target)
    }

    fun scrollToY(wanted: Int) {
        val target = wanted.coerceIn(0, (column.height - height).coerceAtLeast(0))
        runner?.cancel()
        if (target == scrollY) return
        if (!FocusBox.animations) return scrollTo(0, target)
        runner = ValueAnimator.ofInt(scrollY, target).apply {
            duration = Tv.SCROLL_MS
            interpolator = Tv.EASE
            addUpdateListener { scrollTo(0, it.animatedValue as Int) }
            start()
        }
    }

    override fun onScrollChanged(l: Int, t: Int, oldl: Int, oldt: Int) {
        super.onScrollChanged(l, t, oldl, oldt)
        onScroll?.invoke(t)
        mount()
    }

    override fun onLayout(changed: Boolean, l: Int, t: Int, r: Int, b: Int) {
        super.onLayout(changed, l, t, r, b)
        mount()
    }

    /** Rows fill themselves with cards when they come near the screen. */
    private fun mount() {
        for (i in 0 until column.childCount) (column.getChildAt(i) as? LazyLine)?.let { line ->
            val view = line as View
            if (view.top < scrollY + height + MOUNT && view.bottom > scrollY - MOUNT) line.near()
        }
    }

    private companion object { const val MOUNT = 900 }
}

/** A line that waits with its content until the page scrolls near it. */
internal interface LazyLine { fun near() }

/** A line that is wider than the screen: it slides so that the focused one is at the left edge. */
@SuppressLint("ViewConstructor")
internal class StripView(context: Context, val leading: Int = Tv.SAFE) : android.widget.HorizontalScrollView(context), Line {
    val line = LineBox(context)
    private var runner: ValueAnimator? = null

    init {
        isHorizontalScrollBarEnabled = false
        isFocusable = false
        overScrollMode = OVER_SCROLL_NEVER
        clipChildren = false
        clipToPadding = false
        setPadding(leading, Tv.BLEED, Tv.SAFE, Tv.BLEED)
        addView(line)
    }

    override fun focusTarget() = line.focusTarget()
    override fun computeScrollDeltaToGetChildRectOnScreen(rect: Rect?) = 0

    override fun requestChildFocus(child: View?, focused: View?) {
        super.requestChildFocus(child, focused)
        var item = focused ?: return
        while (item.parent !== line) item = item.parent as? View ?: return
        val target = item.left.coerceIn(0, (line.width + leading + Tv.SAFE - width).coerceAtLeast(0))
        runner?.cancel()
        if (!FocusBox.animations) return scrollTo(target, 0)
        runner = ValueAnimator.ofInt(scrollX, target).apply {
            duration = Tv.SCROLL_MS
            interpolator = Tv.EASE
            addUpdateListener { scrollTo(it.animatedValue as Int, 0) }
            start()
        }
    }
}
