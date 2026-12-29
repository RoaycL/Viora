package com.viora.nativeplayer.tv

import android.annotation.SuppressLint
import android.content.Context
import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.LinearGradient
import android.graphics.Paint
import android.graphics.Rect
import android.graphics.RectF
import android.graphics.Shader
import android.graphics.drawable.Drawable
import android.os.Handler
import android.os.Looper
import android.text.SpannableStringBuilder
import android.text.Spanned
import android.text.style.ForegroundColorSpan
import android.view.Gravity
import android.view.View
import android.view.ViewGroup
import android.widget.FrameLayout
import android.widget.LinearLayout
import android.widget.TextView
import androidx.core.view.OneShotPreDrawListener
import androidx.recyclerview.widget.DiffUtil
import androidx.recyclerview.widget.GridLayoutManager
import androidx.recyclerview.widget.LinearLayoutManager
import androidx.recyclerview.widget.LinearSmoothScroller
import androidx.recyclerview.widget.ListAdapter
import androidx.recyclerview.widget.RecyclerView
import kotlinx.coroutines.Job
import uniffi.viora_engine.PlaybackRequest

/** Which picture: [identity] names it (never its address, so no token gets into a file name), [source] says where it is. */
internal class Pic(val identity: String, val source: suspend () -> PlaybackRequest?)

/** The stable cards' shapes and sizes (lib/ui/rows/cards.dart). */
internal enum class Shape(val w: Int, val h: Int, val labels: Int, val radius: Float, val gap: Int = 24) {
    POSTER(220, 330, 76, 16f),
    // Four posters fill the column beside the search keyboard.
    SEARCH_POSTER(260, 390, 90, 18f),
    LANDSCAPE(400, 225, 76, 16f),
    PERSON(160, 160, 68, 80f, 40),
    BRAND(300, 170, 0, 16f),
    /** A media library: only its cover, with the name on it when it has none. */
    LIBRARY(400, 225, 0, 16f),
    ;

    /** People have a little more room for their names. */
    val cell get() = if (this == PERSON) w + 20 else w
    val high get() = h + labels
}

/** What a card shows. Two with the same [key] are the same card, wherever it moves. */
internal class Card(
    val key: String,
    val title: String,
    val subtitle: String? = null,
    val pic: Pic? = null,
    /** Grey, after the title. */
    val suffix: String? = null,
    /** On the picture: at the top left with [tagIcon], and above the progress line. */
    val tag: String? = null,
    val tagIcon: Icon? = null,
    val caption: String? = null,
    val progress: Float? = null,
    /** 「3 个资源」 or 「无资源」 on a poster; null shows nothing. */
    val resources: Int? = null,
    /** A tick: finished. */
    val watched: Boolean = false,
    /** The one that is picked among its row (选集). */
    val chosen: Boolean = false,
    val onMenu: (() -> Unit)? = null,
    val onPlay: (() -> Unit)? = null,
    val onFocus: (() -> Unit)? = null,
    val onOpen: () -> Unit,
) {
    fun looksLike(o: Card) = title == o.title && subtitle == o.subtitle && pic?.identity == o.pic?.identity && suffix == o.suffix && tag == o.tag &&
        caption == o.caption && progress == o.progress && resources == o.resources && watched == o.watched && chosen == o.chosen
}

/** The picture of a card with everything drawn on it in one view, so a wall of cards stays cheap. */
private class CardPicture(context: Context, private val shape: Shape) : View(context) {
    // Artwork never changes a card's dimensions. Update just this display list on arrival.
    private var bitmap: Bitmap? = null
    private var placeholder: Drawable? = null
    val hasPicture get() = bitmap != null

    fun show(image: Bitmap?, fallback: String? = null) {
        bitmap = image
        placeholder = if (fallback != null && shape != Shape.BRAND) Tv.placeholder(fallback) else null
        invalidate()
    }

    var progress: Float? = null
    private val shade = shape == Shape.LANDSCAPE || shape == Shape.LIBRARY
    private val imagePaint = Paint(Paint.FILTER_BITMAP_FLAG)
    var chosen = false
        set(value) { if (field != value) { field = value; invalidate() } }
    var dim = false
        set(value) { if (field != value) { field = value; invalidate() } }
    private val bar = Paint(Paint.ANTI_ALIAS_FLAG)
    private val rect = RectF()
    private val shadePaint = Paint().apply {
        shader = LinearGradient(0f, shape.h / 2f, 0f, shape.h.toFloat(), 0, 0x99000000.toInt(), Shader.TileMode.CLAMP)
    }

    override fun onDraw(canvas: Canvas) {
        super.onDraw(canvas)
        val w = width.toFloat()
        val h = height.toFloat()
        val image = bitmap
        if (shape == Shape.BRAND) canvas.drawColor(0xFFF2F2F5.toInt())
        if (image == null) {
            placeholder?.let {
                it.setBounds(0, 0, width, height)
                it.draw(canvas)
            }
        } else {
            // Brand logos fit inside the original insets. Other artwork fills the rounded parent.
            val scale = if (shape == Shape.BRAND) minOf((w - 112) / image.width, (h - 96) / image.height)
                else maxOf(w / image.width, h / image.height)
            val left = (w - image.width * scale) / 2
            val top = (h - image.height * scale) / 2
            rect.set(left, top, w - left, h - top)
            canvas.drawBitmap(image, null, rect, imagePaint)
        }
        if (shade) canvas.drawRect(0f, h / 2, w, h, shadePaint)
        if (dim) canvas.drawColor(0x8007080B.toInt())
        if (chosen) {
            bar.color = 0xB3FFFFFF.toInt()
            bar.style = Paint.Style.STROKE
            bar.strokeWidth = 4f
            rect.set(2f, 2f, w - 2, h - 2)
            canvas.drawRoundRect(rect, shape.radius, shape.radius, bar)
            bar.style = Paint.Style.FILL
        }
        val value = progress ?: return
        rect.set(16f, h - 16, w - 16, h - 12)
        bar.color = 0x40FFFFFF
        canvas.drawRoundRect(rect, 2f, 2f, bar)
        rect.right = rect.left + rect.width() * value.coerceIn(0f, 1f)
        bar.color = Tv.WHITE
        canvas.drawRoundRect(rect, 2f, 2f, bar)
    }
}

@SuppressLint("ViewConstructor")
internal class CardView(context: Context, private val shape: Shape, private val images: PosterLoader) : LinearLayout(context) {
    val box = FocusBox(context, shape.radius)
    private val picture = CardPicture(context, shape)
    val hasPicture get() = picture.hasPicture
    private val name = context.text(if (shape == Shape.LIBRARY) 28 else 24, face = Tv.BLACK, lines = 2)
    private val tag = context.text(16, 0xE6FFFFFF.toInt())
    private val caption = context.text(18, 0xE0FFFFFF.toInt())
    private val badge = context.text(14, face = Tv.MEDIUM)
    private val tick = context.icon(Icon.CHECK, 18)
    private val title: TextView
    private val subtitle: TextView
    private var card: Card? = null
    private var job: Job? = null

    init {
        orientation = VERTICAL
        clipChildren = false
        clipToPadding = false
        val person = shape == Shape.PERSON
        gravity = if (person) Gravity.CENTER_HORIZONTAL else Gravity.START
        val clip = FrameLayout(context).apply { clipRound(shape.radius) }
        clip.addView(picture, FILL, FILL)
        name.setTextColor(if (shape == Shape.BRAND) Tv.INK else Tv.WHITE)
        name.setShadowLayer(12f, 0f, 0f, 0x99000000.toInt())
        clip.addView(name, if (shape == Shape.BRAND) frame(gravity = Gravity.CENTER, left = 20, right = 20) else frame(FILL, WRAP, Gravity.BOTTOM, 14, 0, 14, 14))
        tag.setPadding(10, 4, 10, 4)
        tag.background = Tv.round(0x99000000.toInt(), 6f)
        tag.compoundDrawablePadding = 6
        tag.maxWidth = 300
        clip.addView(tag, frame(left = 16, top = 14))
        clip.addView(caption, frame(gravity = Gravity.BOTTOM or Gravity.START, left = 16, bottom = 24))
        badge.setPadding(10, 3, 10, 3)
        clip.addView(badge, frame(left = 12, top = 12))
        tick.setPadding(6, 6, 6, 6)
        tick.background = Tv.round(0xA6000000.toInt(), 15f)
        clip.addView(tick, frame(30, 30, Gravity.TOP or Gravity.END, right = 12, top = 12))
        box.addView(clip, FILL, FILL)
        addView(box, linear(shape.w, shape.h))
        title = context.text(if (person) 20 else 22, if (person) Tv.WHITE else 0xE0FFFFFF.toInt())
        subtitle = context.text(if (person) 16 else 18, Tv.TEXT3)
        for (t in listOf(title, subtitle)) if (person) t.gravity = Gravity.CENTER_HORIZONTAL
        addView(title, linear(shape.cell, top = 12))
        addView(subtitle, linear(shape.cell, top = 4))
        box.onOpen = { card?.onOpen?.invoke() }
        box.onFocus = { focused ->
            if (focused) card?.onFocus?.invoke()
            picture.dim = !focused && card?.resources == 0
        }
    }

    fun bind(c: Card) {
        card = c
        box.contentDescription = listOfNotNull(c.title, c.suffix, c.subtitle, c.tag, c.caption).joinToString("，")
        box.onMenu = c.onMenu
        box.onPlay = c.onPlay
        title.show(c.title.takeIf { shape.labels > 0 })
        if (c.suffix != null) title.text = SpannableStringBuilder("${c.title}  ${c.suffix}").apply {
            setSpan(ForegroundColorSpan(Tv.TEXT3), c.title.length, length, Spanned.SPAN_EXCLUSIVE_EXCLUSIVE)
        }
        subtitle.show(c.subtitle.takeIf { shape.labels > 0 })
        tag.show(c.tag)
        if (c.tag != null) tag.setCompoundDrawablesRelativeWithIntrinsicBounds(c.tagIcon?.let { IconDrawable(it, 0xE6FFFFFF.toInt(), 16) }, null, null, null)
        caption.show(c.caption)
        badge.show(c.resources?.let { if (it == 0) "无资源" else "$it 个资源" })
        c.resources?.let { n ->
            badge.background = if (n > 0) Tv.round(0xCC0E3A22.toInt(), 6f, 1, 0x665BE38A) else Tv.round(0xA6000000.toInt(), 6f)
            badge.setTextColor(if (n > 0) 0xFFB4F7CB.toInt() else 0xBFFFFFFF.toInt())
        }
        tick.visibility = if (c.watched) View.VISIBLE else View.GONE
        picture.progress = c.progress
        picture.chosen = c.chosen
        picture.dim = c.resources == 0 && !box.isFocused
        job?.cancel()
        val pic = c.pic
        job = pic?.let {
            images.load(it.identity, shape.w, shape.h, it.source) { bitmap ->
                if (card === c && bitmap != null) picture(bitmap)
            }
        }
        if (pic != null && job == null) return // already painted from memory
        picture.show(null, c.key)
        if (shape != Shape.PERSON) name.text = c.title
        name.visibility = if (shape == Shape.PERSON) View.GONE else View.VISIBLE
    }

    private fun picture(bitmap: Bitmap) {
        picture.show(bitmap)
        if (shape != Shape.PERSON) name.visibility = View.INVISIBLE
    }

    fun recycle() {
        job?.cancel()
        job = null
        card = null
        box.onMenu = null
        box.onPlay = null
        picture.show(null)
    }

    private fun TextView.show(value: String?) {
        if (value.isNullOrEmpty()) {
            visibility = View.GONE
        } else {
            text = value
            visibility = View.VISIBLE
        }
    }
}

internal class CardHolder(val card: CardView) : RecyclerView.ViewHolder(card)

internal class Cards(private val shape: Shape, private val images: PosterLoader) : ListAdapter<Card, CardHolder>(Same) {
    private object Same : DiffUtil.ItemCallback<Card>() {
        override fun areItemsTheSame(a: Card, b: Card) = a.key == b.key
        // What a click does belongs to the new list: always bind again, without a new view.
        override fun areContentsTheSame(a: Card, b: Card) = a === b
        override fun getChangePayload(a: Card, b: Card): Any = Unit
    }

    override fun getItemViewType(position: Int) = shape.ordinal
    override fun onCreateViewHolder(parent: ViewGroup, viewType: Int) = CardHolder(CardView(parent.context, shape, images).apply {
        layoutParams = RecyclerView.LayoutParams(shape.cell, shape.high)
    })
    override fun onBindViewHolder(holder: CardHolder, position: Int) = holder.card.bind(getItem(position))
    override fun onViewRecycled(holder: CardHolder) = holder.card.recycle()
}

private const val WALL_HEADER = 100

/** Rows and grids share their cards, and hold image downloads back while they fling. */
internal class CardPool(val images: PosterLoader) {
    val views = RecyclerView.RecycledViewPool().apply {
        for (shape in Shape.entries) setMaxRecycledViews(shape.ordinal, 14)
        // The title, controls and retry action belong to one page, even after scrolling offscreen.
        setMaxRecycledViews(WALL_HEADER, 0)
    }
    private val handler = Handler(Looper.getMainLooper())
    private val resumeImages = Runnable { images.idle.value = true }
    val scrolls = object : RecyclerView.OnScrollListener() {
        override fun onScrollStateChanged(recyclerView: RecyclerView, newState: Int) {
            handler.removeCallbacks(resumeImages)
            images.idle.value = newState != RecyclerView.SCROLL_STATE_SETTLING
        }
    }

    // Without animations scrollBy never enters SETTLING. A burst of key repeats should
    // still only download the cards the viewer stops on, even if this view detaches.
    fun step(view: RecyclerView, dx: Int, dy: Int) {
        view.stopScroll()
        if (dx == 0 && dy == 0) return
        handler.removeCallbacks(resumeImages)
        images.idle.value = false
        handler.postDelayed(resumeImages, 120)
        view.scrollBy(dx, dy)
    }
}

/** Brings the focused card to the row's left edge, as the stable rows do. */
private class RowLayout(context: Context) : LinearLayoutManager(context, HORIZONTAL, false) {
    override fun requestChildRectangleOnScreen(parent: RecyclerView, child: View, rect: Rect, immediate: Boolean, focusedChildVisible: Boolean) = false
    override fun calculateExtraLayoutSpace(state: RecyclerView.State, extra: IntArray) {
        extra[0] = 500
        extra[1] = 800
    }
    override fun onInterceptFocusSearch(focused: View, direction: Int): View? = null
}

/** One row: its title, then its cards. It holds its height from the start and fills when it comes near the screen. */
@SuppressLint("ViewConstructor")
internal class RowView(context: Context, title: String, private val shape: Shape, private val pool: CardPool, private val leading: Int = Tv.SAFE) :
    LinearLayout(context), Line, LazyLine {
    private val heading = context.text(28, 0xEBFFFFFF.toInt(), Tv.BOLD, value = title)
    private val aside = context.text(20, Tv.TEXT3)
    private val body = FrameLayout(context).apply { clipChildren = false }
    private val adapter = Cards(shape, pool.images)
    private var list: RecyclerView? = null
    private var waiting: List<Card> = emptyList()
    private var remembered: String? = null
    private var placeholders: View? = null
    private var start = 0
    val isEmpty get() = waiting.isEmpty()

    init {
        orientation = VERTICAL
        clipChildren = false
        clipToPadding = false
        addView(context.row {
            gravity = Gravity.BOTTOM
            addView(heading)
            addView(aside, linear(start = 16))
        }, linear(start = leading, end = Tv.SAFE))
        addView(body, linear(FILL, shape.high + Tv.BLEED * 2))
        setPadding(0, 0, 0, 24)
    }

    fun title(value: String, note: String = "") {
        heading.text = value
        aside.text = note
    }

    /** Grey cards while the row's own source answers; the first one can hold the focus. */
    fun waiting() {
        if (waiting.isNotEmpty()) return
        aside.text = "加载中…"
        showInstead(context.row {
            gravity = Gravity.TOP
            for (i in 0..Tv.W / (shape.w + shape.gap)) {
                val card = if (i == 0) FocusBox(context, shape.radius).apply { glows = false } else FrameLayout(context)
                card.background = Tv.round(0x14FFFFFF, shape.radius)
                addView(card, linear(shape.w, shape.h, start = if (i == 0) leading else shape.gap))
            }
        })
    }

    /** Says why there is nothing, with a button that helps. */
    fun missing(note: String, action: String, onAction: () -> Unit) {
        aside.text = ""
        waiting = emptyList()
        showInstead(context.column {
            addView(context.text(22, Tv.TEXT2, value = note), linear(start = leading))
            addView(PillButton(context, action, Icon.REFRESH.takeIf { action == "重试" }, onPress = onAction), linear(top = 24, start = leading))
        })
    }

    private fun showInstead(view: View) {
        val old = placeholders
        body.addView(view, frame(FILL, WRAP, top = Tv.BLEED))
        placeholders = view
        if (hasFocus()) firstFocusable(view)?.requestFocus()
        old?.let(body::removeView)
        list?.visibility = View.GONE
    }

    /** [from] is the card to start at (the episode to go on with). */
    fun cards(cards: List<Card>, from: Int = 0) {
        val focused = placeholders?.takeIf { it.hasFocus() && cards.isNotEmpty() }
        waiting = cards
        aside.text = ""
        start = from.coerceIn(0, (cards.size - 1).coerceAtLeast(0))
        if (remembered == null) remembered = cards.getOrNull(start)?.key
        if (focused == null) {
            placeholders?.let(body::removeView)
            placeholders = null
            if (list == null) return requestLayout()
        }
        near()
        list?.visibility = View.VISIBLE
        adapter.submitList(cards) {
            // Removing a focused placeholder before the first card is laid out
            // lets Android focus Home and navigate away from the server page.
            if (focused != null) OneShotPreDrawListener.add(this) {
                if (placeholders !== focused || waiting !== cards) return@add
                placeholders = null
                if (focused.hasFocus()) focusTarget()?.requestFocus()
                body.removeView(focused)
            }
        }
    }

    override fun near() {
        if (list != null || waiting.isEmpty()) return
        val view = RecyclerView(context).apply {
            layoutManager = RowLayout(context)
            setRecycledViewPool(pool.views)
            itemAnimator = null
            setHasFixedSize(true)
            clipToPadding = false
            clipChildren = false
            setPadding(leading, Tv.BLEED, Tv.SAFE, Tv.BLEED)
            descendantFocusability = ViewGroup.FOCUS_AFTER_DESCENDANTS
            addItemDecoration(object : RecyclerView.ItemDecoration() {
                override fun getItemOffsets(outRect: Rect, view: View, parent: RecyclerView, state: RecyclerView.State) { outRect.right = shape.gap - (shape.cell - shape.w) }
            })
            addOnScrollListener(pool.scrolls)
            adapter = this@RowView.adapter
            overScrollMode = OVER_SCROLL_NEVER
        }
        list = view
        // Cards that scrolled past do not show at the screen's edge.
        body.clipChildren = false
        body.addView(view, FILL, FILL)
        adapter.submitList(waiting) { if (start > 0) (view.layoutManager as LinearLayoutManager).scrollToPositionWithOffset(start, 0) }
    }

    private fun toEdge(at: Int) {
        val view = list ?: return
        val child = view.layoutManager?.findViewByPosition(at)
        if (child != null) {
            val dx = child.left - leading
            if (!FocusBox.animations && !view.isComputingLayout) return pool.step(view, dx, 0)
            view.smoothScrollBy(dx, 0, Tv.EASE, if (FocusBox.animations) Tv.SCROLL_MS.toInt() else 1)
        } else view.layoutManager?.startSmoothScroll(object : LinearSmoothScroller(context) {
            override fun getHorizontalSnapPreference() = SNAP_TO_START
        }.apply { targetPosition = at })
    }

    override fun requestChildFocus(child: View, focused: View) {
        super.requestChildFocus(child, focused)
        val view = list ?: return
        val item = view.findContainingItemView(focused) ?: return
        val at = view.getChildAdapterPosition(item)
        val card = waiting.getOrNull(at) ?: return
        remembered = card.key
        toEdge(at)
    }

    override fun focusTarget(): View? {
        placeholders?.let { return firstFocusable(it) }
        near()
        val view = list ?: return null
        val at = waiting.indexOfFirst { it.key == remembered }.coerceAtLeast(0)
        val holder = view.findViewHolderForAdapterPosition(at) as? CardHolder
        if (holder != null) return holder.card.box
        if (waiting.isEmpty()) return null
        view.scrollToPosition(at)
        // Not laid out yet: the first card there is, else the row's card once it is.
        return (view.getChildAt(0) as? CardView)?.box ?: null.also {
            view.post { (view.findViewHolderForAdapterPosition(at) as? CardHolder)?.card?.box?.let { if (rootView.findFocus() == null) it.requestFocus() } }
        }
    }

    /** Clips the cards that left the row at its start, but not the focus glow around them. */
    override fun drawChild(canvas: Canvas, child: View, drawingTime: Long): Boolean {
        if (child !== body) return super.drawChild(canvas, child, drawingTime)
        canvas.save()
        canvas.clipRect(leading - Tv.BLEED, body.top - 40, width, body.bottom + 40)
        return super.drawChild(canvas, child, drawingTime).also { canvas.restore() }
    }
}

/**
 * A wall of cards that scrolls inside itself, with the page's heading (any view, may hold lines) on
 * top of it. Only the rows on screen exist, however long the library is.
 */
@SuppressLint("ViewConstructor")
internal class WallView(context: Context, private val shape: Shape, private val pool: CardPool, private val header: View, canvasWidth: Int = Tv.W) :
    RecyclerView(context) {
    private val columns = (canvasWidth - Tv.SAFE * 2 + shape.gap) / (shape.w + shape.gap)
    private val cards = Cards(shape, pool.images)
    /** The focus wants to go above the page. */
    var above: (() -> View?)? = null
    var aside: (() -> View?)? = null
    var onScroll: ((Int) -> Unit)? = null
    private var offset = 0
    private var scrollTarget = 0
    val contentOffset get() = offset

    private inner class Head : Adapter<ViewHolder>() {
        override fun getItemCount() = 1
        override fun getItemViewType(position: Int) = WALL_HEADER
        override fun onCreateViewHolder(parent: ViewGroup, viewType: Int): ViewHolder = object : ViewHolder(header) {}
        override fun onBindViewHolder(holder: ViewHolder, position: Int) = Unit
    }

    init {
        header.layoutParams = LayoutParams(FILL, WRAP)
        layoutManager = object : GridLayoutManager(context, columns) {
            override fun requestChildRectangleOnScreen(parent: RecyclerView, child: View, rect: Rect, immediate: Boolean, focusedChildVisible: Boolean) = false
            override fun calculateExtraLayoutSpace(state: State, extra: IntArray) { extra[0] = 420; extra[1] = 840 }
        }.apply {
            spanSizeLookup = object : GridLayoutManager.SpanSizeLookup() {
                // One full-width header, then uniform cells. Never scan preceding rows for a deep anchor.
                override fun getSpanSize(position: Int) = if (position == 0) columns else 1
                override fun getSpanIndex(position: Int, spanCount: Int) = if (position == 0) 0 else (position - 1) % spanCount
                override fun getSpanGroupIndex(position: Int, spanCount: Int) = if (position == 0) 0 else 1 + (position - 1) / spanCount
            }
        }
        setRecycledViewPool(pool.views)
        adapter = androidx.recyclerview.widget.ConcatAdapter(
            androidx.recyclerview.widget.ConcatAdapter.Config.Builder().setIsolateViewTypes(false).build(), Head(), cards)
        itemAnimator = null
        clipToPadding = false
        clipChildren = false
        overScrollMode = OVER_SCROLL_NEVER
        // The cells are a card and a gap wide.
        setPadding(Tv.SAFE, 0, canvasWidth - Tv.SAFE - columns * (shape.w + shape.gap), 96)
        descendantFocusability = FOCUS_AFTER_DESCENDANTS
        addItemDecoration(object : ItemDecoration() {
            override fun getItemOffsets(outRect: Rect, view: View, parent: RecyclerView, state: State) { if (view !== header) outRect.bottom = 24 }
        })
        addOnScrollListener(pool.scrolls)
        addOnScrollListener(object : OnScrollListener() {
            override fun onScrolled(recyclerView: RecyclerView, dx: Int, dy: Int) {
                offset += dy
                onScroll?.invoke(offset)
            }
        })
    }

    val count get() = cards.itemCount

    fun cards(list: List<Card>, then: (() -> Unit)? = null) = cards.submitList(list, then)

    fun focusFirst(): Boolean = (firstFocusable(header) ?: (findViewHolderForAdapterPosition(1) as? CardHolder)?.card?.box)?.requestFocus() == true

    fun focusCard(at: Int = 0) = (findViewHolderForAdapterPosition(at + 1) as? CardHolder)?.card?.box?.requestFocus() == true

    /** Returning from the search keyboard after a partial result may have reordered the grid. */
    fun cardTarget(key: String?): View? {
        val at = cards.currentList.indexOfFirst { it.key == key }
        if (at >= 0) (findViewHolderForAdapterPosition(at + 1) as? CardHolder)?.let { return it.card.box }
        val first = (layoutManager as GridLayoutManager).findFirstCompletelyVisibleItemPosition().coerceAtLeast(1)
        return (findViewHolderForAdapterPosition(first) as? CardHolder)?.card?.box
    }

    override fun focusSearch(focused: View, direction: Int): View? {
        val item = findContainingItemView(focused)
        val position = item?.let(::getChildAdapterPosition)
        if (position == NO_POSITION) return focused // removed by a pending list diff
        if (direction == FOCUS_LEFT || direction == FOCUS_RIGHT) {
            if (item === header) return android.view.FocusFinder.getInstance().findNextFocus(header as ViewGroup, focused, direction)
                ?: (if (direction == FOCUS_LEFT) aside?.invoke() else null) ?: focused
            val at = position ?: return focused
            val next = at + if (direction == FOCUS_RIGHT) 1 else -1
            val column = (at - 1) % columns
            if (direction == FOCUS_LEFT && column == 0) return aside?.invoke() ?: focused
            if (direction == FOCUS_RIGHT && column == columns - 1) return focused
            return (findViewHolderForAdapterPosition(next) as? CardHolder)?.card?.box ?: focused
        }
        if (item != null && item !== header && position != null && (direction == FOCUS_DOWN || direction == FOCUS_UP)) {
            val at = position - 1
            val next = if (direction == FOCUS_DOWN) (at + columns).let { if (it >= count && at / columns < (count - 1) / columns) count - 1 else it } else at - columns
            if (next >= count) return focused
            if (next >= 0) {
                fun target() = (findViewHolderForAdapterPosition(next + 1) as? CardHolder)?.card?.box
                target()?.let { return it }
                // A held key can outrun the laid-out rows, especially on reversal. Finish the
                // pending move to the current row so this same key can reach the adjacent one.
                if (!isComputingLayout && !hasPendingAdapterUpdates()) {
                    // Keep SETTLING through the handoff so the image queue stays paused.
                    scrollBy(0, item.top - focusLine())
                    target()?.let { return it }
                }
                return focused
            }
            firstFocusable(header)?.let { return it }
            smoothScrollBy(0, -offset)
            return above?.invoke() ?: focused
        }
        val found = android.view.FocusFinder.getInstance().findNextFocus(header as ViewGroup, focused, direction)
        if (found != null) return found
        if (direction == FOCUS_DOWN) return (findViewHolderForAdapterPosition(1) as? CardHolder)?.card?.box ?: focused
        smoothScrollBy(0, -offset)
        return above?.invoke() ?: focused
    }

    private fun focusLine() = ((height - shape.high) * 0.32f).toInt()

    override fun requestChildFocus(child: View, focused: View) {
        super.requestChildFocus(child, focused)
        val item = findContainingItemView(focused) ?: return
        // Diffs may re-anchor the focused card without reporting scroll pixels. Move relative
        // to its actual bounds, using the accumulated offset only to recognise the same row.
        val dy = if (item === header) -offset else item.top - focusLine()
        val target = offset + dy
        val moving = scrollState == SCROLL_STATE_SETTLING
        if (moving && target == scrollTarget) return // left/right within a row
        scrollTarget = target
        if (dy == 0 || dy < 0 && !canScrollVertically(-1)) return stopScroll()
        if (!FocusBox.animations) {
            if (!isComputingLayout) pool.step(this, 0, dy) else smoothScrollBy(0, dy, Tv.EASE, 1)
            return
        }
        // Preserve the single-step transition. On repeat, catch up before focus leaves the viewport.
        val duration = if (moving && kotlin.math.abs(dy) > shape.high) Tv.FOCUS_MS else Tv.SCROLL_MS
        smoothScrollBy(0, dy, Tv.EASE, duration.toInt())
    }
}
