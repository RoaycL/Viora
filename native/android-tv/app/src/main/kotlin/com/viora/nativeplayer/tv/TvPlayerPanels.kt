package com.viora.nativeplayer.tv

import android.annotation.SuppressLint
import android.content.Context
import android.graphics.Rect
import android.view.Gravity
import android.view.View
import android.view.ViewGroup
import android.widget.FrameLayout
import android.widget.HorizontalScrollView
import android.widget.ImageView
import android.widget.LinearLayout
import androidx.core.view.OneShotPreDrawListener
import androidx.recyclerview.widget.LinearLayoutManager
import androidx.recyclerview.widget.RecyclerView
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Deferred
import kotlinx.coroutines.Job
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import uniffi.viora_engine.ServerItem
import kotlinx.coroutines.launch
import uniffi.viora_engine.MediaItem

/** A row of cards that keeps the focused one in the middle; only the cards near the screen exist. */
@SuppressLint("ViewConstructor")
private class CentredRow(context: Context, private val cell: Int, private val gap: Int, margin: Int) : RecyclerView(context) {
    var activeTab: View? = null
    private val order = object : LinearLayoutManager(context, HORIZONTAL, false) {
        override fun requestChildRectangleOnScreen(parent: RecyclerView, child: View, rect: Rect, immediate: Boolean, focusedChildVisible: Boolean) = false
        // Stay inside the row at both ends.
        override fun onInterceptFocusSearch(focused: View, direction: Int): View? {
            // The fixed heading shifts the centre of the tab strip away from the card centre.
            if (direction == View.FOCUS_UP) return activeTab
            val item = findContainingItemView(focused) ?: return null
            val at = getPosition(item)
            return if (direction == View.FOCUS_LEFT && at == 0 || direction == View.FOCUS_RIGHT && at == itemCount - 1) focused else null
        }
    }

    init {
        layoutManager = order
        itemAnimator = null
        clipChildren = false
        clipToPadding = false
        isFocusable = false
        overScrollMode = OVER_SCROLL_NEVER
        // The cards run on to the edge of the screen.
        setPadding(margin, 12, margin, 0)
        addItemDecoration(object : ItemDecoration() {
            override fun getItemOffsets(outRect: Rect, view: View, parent: RecyclerView, state: State) { outRect.right = gap }
        })
    }

    override fun requestChildFocus(child: View?, focused: View?) {
        super.requestChildFocus(child, focused)
        val item = child ?: return
        val by = item.left + cell / 2 - width / 2
        if (width > 0 && by != 0) if (FocusBox.animations) smoothScrollBy(by, 0, Tv.EASE, Tv.SCROLL_MS.toInt()) else scrollBy(by, 0)
    }

    /** Shows [at] in the middle and gives it the focus once it is there. */
    fun enter(at: Int, focus: Boolean) {
        if (at < 0) return
        order.scrollToPositionWithOffset(at, ((width.takeIf { it > 0 } ?: Tv.W) - cell) / 2 - paddingLeft)
        if (focus) post { findViewHolderForAdapterPosition(at)?.itemView?.let(::firstFocusable)?.requestFocus() }
    }

    fun focusAny(): Boolean = (0 until childCount).firstNotNullOfOrNull { firstFocusable(getChildAt(it)) }?.requestFocus() == true
}

private fun <T> adapter(items: List<T>, make: () -> ViewGroup, bind: (ViewGroup, T) -> Unit) = object : RecyclerView.Adapter<RecyclerView.ViewHolder>() {
    override fun getItemCount() = items.size
    override fun onCreateViewHolder(parent: ViewGroup, viewType: Int) = object : RecyclerView.ViewHolder(make()) {}
    override fun onBindViewHolder(holder: RecyclerView.ViewHolder, position: Int) = bind(holder.itemView as ViewGroup, items[position])
}

/** The bottom panels: a heading with tabs, a row of cards under it. */
internal abstract class PlayPanel(context: Context, private val cell: Int, gap: Int) : LinearLayout(context) {
    protected val tabs = OsdRow(context)
    protected val touch = (context as? EnginePlayerActivity)?.stage?.touchPlayer == true
    protected val heading = context.text(if (touch) 28 else 22, face = Tv.MEDIUM).apply { setShadowLayer(10f, 0f, 0f, 0x99000000.toInt()) }
    private val tabScroll = HorizontalScrollView(context).apply {
        isHorizontalScrollBarEnabled = false
        addView(tabs)
    }
    private val edge = if (touch) TouchPlayerLayout.EDGE else Tv.SAFE
    private val row = CentredRow(context, cell, gap, edge)
    protected var entered = false
    /** The panel is waiting for something to focus; it is the first to get it. */
    var wantsFocus: () -> Boolean = { false }

    init {
        orientation = VERTICAL
        clipChildren = false
        clipToPadding = false
        if (touch) addView(tabScroll, linear(FILL, TouchPlayerLayout.BUTTON))
        else {
            // Only the TV tabs scroll. Keep the heading visible and focus on the buttons.
            tabScroll.isFocusable = false
            tabScroll.overScrollMode = OVER_SCROLL_NEVER
            addView(context.row {
                addView(heading)
                addView(tabScroll, linear(0, FILL, weight = 1f))
            }, linear(FILL, 56))
        }
        addView(row, linear(FILL, WRAP, top = 4, start = -edge, end = -edge))
    }

    /** Into the cards, or to the tabs while there are none. */
    fun focusCards(): Boolean = row.focusAny() || firstFocusable(tabs)?.requestFocus() == true

    protected fun <T> cards(items: List<T>, start: Int, make: () -> ViewGroup, bind: (ViewGroup, T) -> Unit) {
        val had = row.hasFocus()
        val next = adapter(items, make, bind)
        row.adapter = next
        if (items.isEmpty()) return
        val at = start.coerceIn(items.indices)
        if (touch) {
            val focus = had || !entered && wantsFocus()
            if (focus) entered = true
            row.post { row.enter(at, focus) }
            return
        }
        if (start < 0) return // Loading placeholders have no focus target.
        row.enter(at, false)
        // Cached episodes can arrive before the panel is attached and wantsFocus is set.
        // Check ownership after layout so a newer panel, menu or tab keeps its focus.
        if (had || !entered) OneShotPreDrawListener.add(row) {
            if (row.adapter === next && (wantsFocus() || had && isAttachedToWindow && !tabs.hasFocus())) {
                entered = row.findViewHolderForAdapterPosition(at)?.itemView?.let(::firstFocusable)?.requestFocus() == true
            }
        }
    }

    protected fun note(value: String, color: Int = Tv.TEXT3) = context.text(if (touch) 24 else 18, color, value = value).also { tabs.addView(it, linear(start = 20)) }

    /** Tabs drawn anew keep the focus on the chosen one. */
    protected fun tabs(had: Boolean, names: List<String>, chosen: Int, pick: (Int) -> Unit) {
        tabs.removeAllViews()
        if (touch) tabs.addView(heading)
        names.forEachIndexed { i, name -> tabs.addView(OsdText(context, name, i == chosen, touch) { pick(i) }) }
        row.activeTab = null
        if (chosen !in names.indices) return
        val selected = tabs.getChildAt(if (touch) chosen + 1 else chosen)
        if (!touch) row.activeTab = selected
        if (had) selected.requestFocus()
        // The initial focus belongs to the episode card, which does not scroll the season row.
        if (!touch) OneShotPreDrawListener.add(selected) {
            if (selected.parent === tabs && !tabs.hasFocus()) {
                tabScroll.scrollTo(selected.left - (tabScroll.width - selected.width) / 2, 0)
            }
        }
    }
}

/** Display fast replies immediately. Refresh failed servers without replacing successful cards. */
@SuppressLint("ViewConstructor")
internal class SourcesPanel(
    context: Context, private val current: PlayerSource, private val scope: CoroutineScope,
    private val browser: EngineBrowser, private val line: String?, private val switchLine: () -> Unit,
    private val pick: (PlayerSource) -> Unit,
) : PlayPanel(context, 340, 20) {
    private var options = listOf(current)
    private var loading = false
    private var failed = emptySet<String>()
    private var group: String? = null
    private var byServer = false
    private var reason = ""
    private var focused = current.version
    private var waiting: Job? = null

    override fun onAttachedToWindow() {
        super.onAttachedToWindow()
        query(null)
    }

    private fun query(only: Set<String>?) {
        waiting?.cancel()
        loading = true
        failed = emptySet()
        draw()
        waiting = scope.launch {
            val keep = if (only == null) emptyList() else options.filterNot { it.serverId in only }
            val title = ServerItem(current.serverId, current.item)
            var missed = emptySet<String>()
            fun update(found: List<PlayerSource>) {
                options = browser.ranked(current.panelOptions(keep + found), current.serverId) { reason = it }
            }
            try {
                val all = browser.sourcesEverywhere(title, only = only, expectedOwner = current.accountScope, missed = { missed = it }) { batch ->
                    withContext(Dispatchers.Main.immediate) {
                        if (batch.size + keep.size >= options.size) {
                            update(batch)
                            draw()
                        }
                    }
                }
                update(all)
                failed = missed
            } catch (cancelled: kotlinx.coroutines.CancellationException) {
                throw cancelled
            } catch (_: Exception) {
                failed = missed.ifEmpty { only ?: setOf(current.serverId) }
            }
            loading = false
            draw()
        }
    }

    override fun onDetachedFromWindow() {
        waiting?.cancel()
        super.onDetachedFromWindow()
    }

    private fun isCurrent(o: PlayerSource) = o.sameVersion(current)

    private fun draw() {
        heading.text = "播放资源 · ${options.size}"
        val groups = if (byServer) options.distinctBy { it.serverId }.map { it.serverId to it.serverName }
            else listOf("4K", "1080P", "其他").filter { g -> options.any { PlayerRules.resolutionGroup(it.source) == g } }.map { it to it }
        if (groups.none { it.first == group }) group = null
        tabs(tabs.hasFocus(), listOf("全部") + groups.map { it.second }, 1 + groups.indexOfFirst { it.first == group }) {
            group = groups.getOrNull(it - 1)?.first
            draw()
        }
        tabs.addView(OsdText(context, if (byServer) "按清晰度" else "按服务器", false, touch) {
            byServer = !byServer
            group = null
            draw()
        })
        if (line != null) tabs.addView(OsdText(context, "线路 · $line", false, touch, switchLine))
        when {
            loading -> note("正在查找…")
            failed.isNotEmpty() -> tabs.addView(OsdText(context, "重试 ${failed.size} 台失败服务器", false, touch) { query(failed) })
            options.size == 1 -> note("暂无其他版本")
            else -> note("推荐 ${options.first().serverName} · $reason")
        }
        val shown = options.filter { group == null || group == (if (byServer) it.serverId else PlayerRules.resolutionGroup(it.source)) }
        cards(shown, shown.indexOfFirst { it.version == focused }.coerceAtLeast(0), { FrameLayout(context).apply { clipChildren = false; layoutParams = RecyclerView.LayoutParams(340, 180) } }) { holder, o ->
            holder.removeAllViews()
            holder.addView(card(o), frame(340, 160))
        }
    }

    private fun card(o: PlayerSource) = FocusBox(context, 14f, zoom = 1.03f).apply {
        glows = false
        val s = o.source
        val on = isCurrent(o)
        contentDescription = "${PlayerRules.resolution(s)} ${PlayerRules.range(s)} ${o.serverName}${if (on) "，正在播放" else ""}"
        addView(context.column {
            setPadding(24, 20, 20, 18)
            addView(context.row {
                PlayerRules.resolution(s).takeIf { it != "未知" }?.let { addView(formatBadge(context, it, Tv.WHITE), linear(h = 30, end = 10)) }
                addView(rangeBadge(context, PlayerRules.range(s)), linear(h = 30))
                addView(View(context), linear(0, 1, weight = 1f))
                addView(context.icon(if (on) Icon.CHECK_CIRCLE else Icon.RADIO_BUTTON_UNCHECKED, 26,
                    if (!on) 0x66FFFFFF else if (touch) Tv.ACCENT else 0xFF7BE07B.toInt()))
            }, linear(FILL, 30))
            addView(View(context), linear(1, 0, weight = 1f))
            addView(context.row {
                addView(context.icon(Icon.SD_STORAGE_OUTLINED, 20, 0xB3FFFFFF.toInt()))
                addView(context.text(20, 0xB3FFFFFF.toInt(), value = s.size?.let { String.format(java.util.Locale.ROOT, "%.2f GB", it / 1073741824.0) } ?: "—"), linear(start = 6))
                addView(context.icon(Icon.SPEED, 20, 0xB3FFFFFF.toInt()), linear(20, 20, start = 20))
                addView(context.text(20, 0xB3FFFFFF.toInt(), value = s.bitrate?.let { String.format(java.util.Locale.ROOT, "%.2f Mbps", it / 1e6) } ?: "—"), linear(start = 6))
            })
            addView(context.row {
                addView(kindLogo(context, o.kind, 22), linear(22, 22, end = 8))
                val label = if (o == options.first() && options.size > 1) "推荐 · ${o.serverName}" else o.serverName
                addView(context.text(if (touch) 24 else 20, value = label), linear(0, WRAP, weight = 1f))
            }, linear(FILL, top = 10))
        }, FILL, FILL)
        paint = { focused ->
            background = if (touch) Tv.round(if (on || focused) 0xEE293750.toInt() else 0xE7162032.toInt(), 22f, 2, if (on) Tv.ACCENT else 0x24FFFFFF)
                else Tv.round(if (focused) 0x40FFFFFF else 0x26FFFFFF, 14f, 2, if (on) 0x99FFFFFF.toInt() else 0x1AFFFFFF)
        }
        onFocus = { if (it) focused = o.version }
        onOpen = { pick(o) }
    }
}

internal fun formatBadge(context: Context, value: String, color: Int) = context.text(17, color, Tv.BLACK, value = value).apply {
    gravity = Gravity.CENTER
    setPadding(8, 0, 8, 0)
    background = Tv.round(0, 5.4f, 2, color)
}

/** 「杜比视界」 as Dolby writes it, the other kinds in a frame, SDR small and grey. */
internal fun rangeBadge(context: Context, range: String): View = when (range) {
    "SDR" -> context.text(17, 0x99FFFFFF.toInt(), Tv.BOLD, value = range).apply { gravity = Gravity.CENTER }
    "杜比视界" -> context.row {
        contentDescription = range
        addView(context.icon(Icon.DOLBY, 24), linear(24, 24, end = 8))
        addView(context.text(17, face = Tv.BLACK, value = "DOLBY"), linear(end = 6))
        addView(context.text(17, face = Tv.LIGHT, value = "VISION"))
    }
    else -> formatBadge(context, range, Tv.RATING)
}

/** 「选集」: the season that plays, the other ones as tabs. */
@SuppressLint("ViewConstructor")
internal class EpisodesPanel(
    context: Context, private val current: PlayerSource, scope: CoroutineScope, all: Deferred<EpisodeBatch>,
    private val images: PosterLoader, private val picture: (EpisodeRef) -> Pic?, private val retry: (EpisodeBatch?) -> Unit,
    private val pick: (EpisodeSlot) -> Unit,
) : PlayPanel(context, 320, 24) {
    private var season = current.item.seasonNumber ?: 1
    private lateinit var episodes: EpisodeBatch
    private val waiting: Job

    init {
        heading.text = "选集"
        if (touch) tabs.addView(heading)
        // Empty cards hold the place, so nothing jumps when the episodes arrive.
        cards(List(6) { it }, -1, { context.column { layoutParams = RecyclerView.LayoutParams(320, 230) } }) { holder, _ ->
            holder.removeAllViews()
            holder.addView(View(context).apply { background = Tv.round(0x1AFFFFFF, 14f) }, linear(320, 180))
            holder.addView(View(context).apply { background = Tv.round(0x14FFFFFF, 6f) }, linear(150, 18, top = 14))
        }
        entered = false
        waiting = scope.launch {
            try {
                episodes = all.await()
                draw()
            } catch (cancelled: kotlinx.coroutines.CancellationException) {
                throw cancelled
            } catch (_: Exception) {
                heading.text = "获取集列表失败"
                tabs.addView(OsdText(context, "重试", false, touch) { retry(null) })
                cards(emptyList<MediaItem>(), 0, { FrameLayout(context) }) { _, _ -> }
            }
        }
    }

    override fun onDetachedFromWindow() {
        waiting.cancel()
        super.onDetachedFromWindow()
    }

    private fun draw() {
        val seasons = PlayerRules.seasons(episodes.map { it.item })
        val now = season
        val list = episodes.filter { (it.item.seasonNumber ?: 1) == now }
        heading.text = if (seasons.size > 1) "选集 · 共 ${list.size} 集：" else "选集 · ${PlayerRules.seasonLabel(now)} · 共 ${list.size} 集"
        tabs(tabs.hasFocus(), if (seasons.size > 1) seasons.map(PlayerRules::seasonLabel) else emptyList(), seasons.indexOf(now)) { season = seasons[it]; draw() }
        if (episodes.failures.isNotEmpty()) {
            val reason = episodes.failures.values.distinct().singleOrNull() ?: "未完成"
            tabs.addView(OsdText(context, "重试 ${episodes.failures.size} 台$reason", false, touch) { retry(episodes) }, if (touch) 1 else 0)
        }
        cards(list, list.indexOfFirst { it.contains(current) }.coerceAtLeast(0), ::EpisodeCard) { holder, e -> (holder as EpisodeCard).show(e) }
    }

    private inner class EpisodeCard : LinearLayout(context) {
        private val still = ImageView(context).apply { scaleType = ImageView.ScaleType.CENTER_CROP; clipRound(14f) }
        private val done = View(context).apply { setBackgroundColor(if (touch) Tv.ACCENT else Tv.WHITE) }
        private val rest = FrameLayout(context).apply { setBackgroundColor(0x40FFFFFF); addView(done, 0, FILL) }
        private val now = context.tag("正在播放", Tv.INK, Tv.ACCENT, 16)
        private val name = context.text(if (touch) 26 else 22)
        private val box = FocusBox(context, 14f, zoom = 1.04f)
        private var job: Job? = null

        init {
            orientation = VERTICAL
            clipChildren = false
            layoutParams = RecyclerView.LayoutParams(320, 230)
            box.addView(still, FILL, FILL)
            box.addView(rest, frame(FILL, 4, Gravity.BOTTOM, 12, 0, 12, 12))
            box.addView(now, frame(left = 10, top = 10))
            addView(box, linear(320, 180))
            addView(name, linear(FILL, top = 10))
        }

        fun show(slot: EpisodeSlot) {
            val on = slot.contains(current)
            val e = slot.item
            val label = PlayerRules.episodeLabel(e.episodeNumber, e.name)
            name.text = label
            name.setTextColor(if (!on) 0xCCFFFFFF.toInt() else if (touch) Tv.ACCENT else Tv.WHITE)
            now.visibility = if (on) VISIBLE else GONE
            val part = e.userData?.let { d -> if (d.played) 1f else e.runtimeMs?.takeIf { it > 0 && d.positionMs > 0 }?.let { d.positionMs.toFloat() / it } }
            rest.visibility = if (part == null) GONE else VISIBLE
            done.layoutParams = done.layoutParams.apply { width = (296 * (part ?: 0f)).toInt().coerceIn(0, 296) }
            box.contentDescription = label
            box.onOpen = { pick(slot) }
            job?.cancel()
            still.setImageDrawable(Tv.placeholder(e.id))
            job = picture(slot.primary)?.let { pic -> images.load(pic.identity, 320, 180, pic.source) { bitmap -> bitmap?.let(still::setImageBitmap) } }
        }
    }
}
