package com.viora.nativeplayer.tv

import android.graphics.drawable.GradientDrawable
import android.text.TextUtils
import android.view.Gravity
import android.view.View
import android.view.ViewGroup
import android.widget.FrameLayout
import android.widget.ImageView
import android.widget.LinearLayout
import androidx.recyclerview.widget.LinearLayoutManager
import androidx.recyclerview.widget.PagerSnapHelper
import androidx.recyclerview.widget.RecyclerView
import kotlinx.coroutines.Job
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import uniffi.viora_engine.ItemKind
import uniffi.viora_engine.PlaybackRequest
import uniffi.viora_engine.ServerItem
import uniffi.viora_engine.TmdbCard
import uniffi.viora_engine.TmdbRow
import uniffi.viora_engine.tmdbNetworks

internal fun MobileActivity.home(body: LinearLayout) {
    val servers = browser.visibleServers()
    val trends = browser.tmdbOn
    // Reserve the header inset even if the feed is empty or the request fails.
    val banner = column { setPadding(0, dp(56), 0, 0) }
    body.addView(banner, linear(FILL))
    fun fillBanner(): Unit = load(banner, "今日趋势") { slot ->
        val trending = if (!trends) emptyList() else browser.tmdb { it.row(TmdbRow.TRENDING_DAY) }
            .filter { !it.backdropPath.isNullOrEmpty() }.take(8).map(::feature)
        // No TMDB, or nothing with a picture today: what came in last, as the stable app did.
        val features = trending.ifEmpty {
            if (servers.isEmpty()) emptyList() else browser.recentlyAdded {}
                .filter { !it.item.backdropImageTag.isNullOrEmpty() }.take(8).map(::feature)
        }
        if (features.isNotEmpty()) {
            slot.addView(featured(features), linear(FILL, start = -dp(16), end = -dp(16)))
            banner.setPadding(0, 0, 0, 0)
        } else if (!trends) {
            slot.addView(tmdbGuide(), linear(FILL, top = dp(8)))
        } else {
            slot.addView(row("暂无今日推荐 · 点按重试", "TMDB 今天没有返回可展示的作品", Icon.REFRESH) {
                banner.removeAllViews()
                fillBanner()
            }.apply { background = surface() }, linear(FILL, top = dp(8)))
        }
    }
    fillBanner()
    fun addServer() {
        if (!browser.settings.parental().enabled) {
            body.addView(row("添加服务器", "连接 Emby、Jellyfin、Plex 或飞牛影视", Icon.ADD) {
                editServer()
            }.apply { background = surface() }, linear(FILL, top = dp(12)))
        } else if (!trends) {
            body.addView(emptyState(Icon.LOCK_OPEN, "儿童模式下没有可用的媒体库"), linear(FILL))
        }
    }
    if (servers.isNotEmpty()) {
        if (!trends) body.addView(row("浏览资源库", servers.joinToString("、") { nameOf(it) },
            Icon.VIDEO_LIBRARY_OUTLINED, action = ::selectLibrary).apply { background = surface() }, linear(FILL, top = dp(8)))
        homeShelf(body, "继续观看", browser::continueWatching) { watchedCard(it, continueWatching = true) }
        homeShelf(body, "最近入库", browser::recentlyAdded)
    }
    if (!trends) {
        if (servers.isEmpty()) addServer()
        return
    }
    for ((row, title) in listOf(TmdbRow.NOW_PLAYING to "正在热映", TmdbRow.ON_THE_AIR to "正在播出",
        TmdbRow.TRENDING_WEEK to "本周热门", TmdbRow.ANIME_TODAY to "今日动画", TmdbRow.TOP_RATED_TV to "高分剧集")) {
        recommended(body, title) { browser.tmdb { it.row(row) }.map(::card) }
        if (servers.isEmpty() && row == TmdbRow.NOW_PLAYING) addServer()
    }
    recommended(body, "热门人物") { browser.tmdb { it.popularPeople() }.map(::card) }
    shelf(body, "播出平台", tmdbNetworks().map { network ->
        MobileCard(network.name, "", Pic("tmdb|${network.logoPath}|w300") {
            PlaybackRequest(browser.tmdbImage(network.logoPath, "w300"), emptyList())
        }, Shape.BRAND) {
            page(network.name) { grid ->
                load(grid, "作品") { showGrid(grid, browser.tmdb { it.network(network.id) }.map(::card)) }
            }
        }
    })
}

/** A TMDB row that answered with nothing says so and can ask again, instead of vanishing. */
private fun MobileActivity.recommended(body: LinearLayout, title: String, fetch: suspend () -> List<MobileCard>) {
    val holder = column()
    body.addView(holder, linear(FILL))
    fun fill() {
        holder.removeAllViews()
        load(holder, title) { slot ->
            val cards = fetch()
            if (cards.isNotEmpty()) shelf(slot, title, cards)
            else slot.addView(row("$title · 暂无推荐内容", "点按重试", Icon.REFRESH, Tv.TEXT3) { fill() }
                .apply { background = surface() }, linear(FILL, top = dp(8)))
        }
    }
    fill()
}

/** What the stable app showed without TMDB: why the rows are missing, and where to fix it. */
private fun MobileActivity.tmdbGuide(): View = column {
    background = surface()
    setPadding(dp(18), dp(18), dp(18), dp(18))
    addView(row {
        addView(icon(Icon.MOVIE_FILTER_OUTLINED, dp(20), Tv.ACCENT))
        addView(label("设置 TMDB 获取推荐", 17, bold = true), linear(0, start = dp(8), weight = 1f))
    })
    addView(label("配置 TMDB 后会显示今日趋势、正在热映等推荐，并标注你的媒体库里有没有资源。", 14, Tv.TEXT2)
        .apply { setLineSpacing(dp(3).toFloat(), 1f) }, linear(FILL, top = dp(10)))
    if (!browser.settings.parental().enabled) addView(primary("设置 TMDB") { openTmdbSettings() }, linear(FILL, top = dp(14)))
}

private fun MobileActivity.homeShelf(
    body: LinearLayout, title: String,
    fetch: suspend ((List<String>) -> Unit, suspend (List<ServerItem>) -> Unit) -> List<ServerItem>,
    toCard: MobileActivity.(ServerItem) -> MobileCard = { card(it) },
) = load(body, title) { slot ->
    var shown = emptyList<ServerItem>()
    var complete = false
    var missed = emptyList<String>()
    val update by lazy {
        slot.removeAllViews() // Replace the loading label once, on the first non-empty reply.
        updatingShelf(slot, title) { grid ->
            if (complete && missed.isEmpty()) {
                showGrid(grid, shown.map { toCard(it) })
            } else {
                // Leaving Home cancels its requests. A partial shelf must never become a final grid.
                load(grid, title) { status ->
                    val all = fetch({ unavailable(status, it) }) { partial ->
                        showGrid(grid, partial.map { toCard(it) }, incremental = true, complete = false)
                    }
                    showGrid(grid, all.map { toCard(it) }, incremental = true)
                }
            }
        }
    }
    suspend fun draw(entries: List<ServerItem>) {
        currentCoroutineContext().ensureActive()
        if (entries == shown) return
        shown = entries
        update(entries.map { toCard(it) })
    }
    draw(fetch({ missed = it }, ::draw))
    complete = true
    unavailable(slot, missed)
}

/** One page of the top banner: a TMDB trend, or, without one, a title that came in last. */
private class HeroPage(
    val key: String, val title: String, val original: String, val overview: String, val score: String,
    val facts: String, val badge: String, val backdrop: suspend () -> PlaybackRequest?, val open: () -> Unit,
)

private fun MobileActivity.feature(item: TmdbCard) = HeroPage(
    "tmdb-${item.isTv}-${item.id}", item.title,
    item.originalTitle?.takeUnless { it.equals(item.title, ignoreCase = true) }.orEmpty(), item.overview.trim(),
    PlayerRules.score(item.rating)?.plus("    ").orEmpty(),
    listOfNotNull(item.year?.toString(), if (item.isTv) "剧集" else "电影", *item.genres.take(2).toTypedArray()).joinToString("  ·  "),
    "今日趋势", { PlaybackRequest(browser.tmdbImage(item.backdropPath.orEmpty(), "w1280"), emptyList()) },
) { detail(item) }

private fun MobileActivity.feature(o: ServerItem) = HeroPage(
    "${o.serverId}/${o.item.id}", PlayerRules.title(o.item), "", o.item.overview.orEmpty().trim(),
    PlayerRules.score(o.item.communityRating)?.plus("    ").orEmpty(),
    listOfNotNull(o.item.year?.toString(), if (o.item.kind == ItemKind.MOVIE) "电影" else "剧集", browser.serverName(o.serverId))
        .joinToString("  ·  "),
    "最近入库", { browser.picture(o, 1280, backdrop = true) },
) { detail(o) }

/** A single screen-width page that turns by itself. A resize keeps the same title selected. */
private fun MobileActivity.featured(cards: List<HeroPage>): View {
    val layout = LinearLayoutManager(this, LinearLayoutManager.HORIZONTAL, false)
    val snap = PagerSnapHelper()
    val list = object : RecyclerView(this) {
        override fun onMeasure(widthMeasureSpec: Int, heightMeasureSpec: Int) {
            val width = MeasureSpec.getSize(widthMeasureSpec)
            val portrait = width < dp(520) && viewportHeight > width
            val height = if (portrait) width * 112 / 100 else width * 46 / 100
            val reserve = if (portrait) posterWidth() * 3 / 2 + dp(116) else dp(10)
            val minHeight = dp(124) + (dp(96) * resources.configuration.fontScale).toInt()
            // Enlarged text must not push the action below the navigation bar in landscape.
            val h = maxOf(minHeight, minOf(height, viewportHeight - reserve, dp(if (portrait) 492 else 424)))
                .coerceAtMost(maxOf(dp(176), viewportHeight - dp(8)))
            super.onMeasure(widthMeasureSpec, MeasureSpec.makeMeasureSpec(h, MeasureSpec.EXACTLY))
        }
        override fun onSizeChanged(w: Int, h: Int, oldw: Int, oldh: Int) {
            super.onSizeChanged(w, h, oldw, oldh)
            if (oldw > 0 && oldw != w) snap.findSnapView(layout)?.let {
                layout.scrollToPositionWithOffset(layout.getPosition(it), 0)
            }
        }
    }
    list.layoutManager = layout
    list.overScrollMode = View.OVER_SCROLL_NEVER
    snap.attachToRecyclerView(list)
    class Feature(val box: FrameLayout) : RecyclerView.ViewHolder(box) {
        val photo = ImageView(this@featured).apply { scaleType = ImageView.ScaleType.CENTER_CROP }
        val name = label("", 29, bold = true).apply {
            maxLines = 2
            ellipsize = TextUtils.TruncateAt.END
            setShadowLayer(dp(6).toFloat(), 0f, 1f, 0x99000000.toInt())
        }
        val score = label("", 13, Tv.RATING, true)
        val original = label("", 14, Tv.TEXT2).apply {
            maxLines = 1
            ellipsize = TextUtils.TruncateAt.END
        }
        val overview = label("", 14, 0xFFE0E1E5.toInt()).apply {
            maxLines = 2
            ellipsize = TextUtils.TruncateAt.END
        }
        val facts = label("", 13, 0xFFE0E5F5.toInt()).apply {
            maxLines = 1
            ellipsize = TextUtils.TruncateAt.END
        }
        val dots = row { gravity = Gravity.END or Gravity.CENTER_VERTICAL }
        val trend = label("", 12, Tv.WHITE, true)
        var loading: Job? = null
        init {
            box.layoutParams = RecyclerView.LayoutParams(FILL, FILL)
            box.addView(photo, frame(FILL, FILL))
            box.addView(View(this@featured).apply {
                background = GradientDrawable(GradientDrawable.Orientation.TOP_BOTTOM, intArrayOf(
                    0xCA080B13.toInt(), 0x38080B13, 0x14080B13, 0x58080B13, 0xD5080B13.toInt(), MOBILE_BG))
            }, frame(FILL, FILL))
            val badge = row {
                addView(icon(Icon.AUTO_AWESOME, dp(15), Tv.ACCENT))
                addView(trend, linear(start = dp(5)))
            }
            val metadata = row {
                addView(score)
                addView(facts, linear(0, weight = 1f))
            }
            box.addView(object : LinearLayout(this@featured) {
                override fun onMeasure(widthMeasureSpec: Int, heightMeasureSpec: Int) {
                    // Keep the title and action. Budget secondary rows with the actual
                    // font metrics, since Android scales large and small text differently.
                    val room = MeasureSpec.getSize(heightMeasureSpec) - dp(4 + 14 + 39 + 6)
                    val withFacts = name.lineHeight + dp(6) + maxOf(score.lineHeight, facts.lineHeight)
                    val withBadge = withFacts + maxOf(dp(15), trend.lineHeight)
                    metadata.visibility = if (room >= withFacts) View.VISIBLE else View.GONE
                    badge.visibility = if (room >= withBadge) View.VISIBLE else View.GONE
                    val lines = if (room >= withBadge + name.lineHeight) 2 else 1
                    if (name.maxLines != lines) name.maxLines = lines
                    // Only spend the space left over after a two-line title and the action.
                    val extra = room - withBadge - name.lineHeight - dp(12)
                    val showOriginal = original.text.isNotBlank() && extra >= original.lineHeight + dp(4)
                    original.visibility = if (showOriginal) View.VISIBLE else View.GONE
                    val remaining = extra - if (showOriginal) original.lineHeight + dp(4) else 0
                    overview.visibility = if (overview.text.isNotBlank() && remaining >= overview.lineHeight * 2 + dp(8))
                        View.VISIBLE else View.GONE
                    super.onMeasure(widthMeasureSpec, heightMeasureSpec)
                }
            }.apply {
                orientation = LinearLayout.VERTICAL
                setPadding(dp(18), 0, dp(18), dp(6))
                addView(badge)
                addView(name, linear(FILL, top = dp(4)))
                addView(original, linear(FILL, top = dp(4)))
                addView(metadata, linear(FILL, top = dp(6)))
                addView(overview, linear(FILL, top = dp(8)))
                addView(row {
                    addView(row {
                        setPadding(dp(16), 0, dp(12), 0)
                        background = Tv.round(Tv.ACCENT, dp(20).toFloat())
                        addView(label("查看详情", 14, Tv.INK, true))
                        addView(icon(Icon.CHEVRON_RIGHT, dp(18), Tv.INK), linear(dp(18), dp(18), start = dp(3)))
                    }, linear(h = dp(39)))
                    addView(dots, linear(0, weight = 1f))
                }, linear(FILL, top = dp(14)))
            }, frame(FILL, WRAP, Gravity.BOTTOM, top = dp(56)))
        }
    }
    list.adapter = object : RecyclerView.Adapter<Feature>() {
        override fun getItemCount() = cards.size
        override fun onCreateViewHolder(parent: ViewGroup, type: Int) = Feature(FrameLayout(this@featured))
        override fun onBindViewHolder(holder: Feature, position: Int) = with(holder) {
            val item = cards[position]
            name.text = item.title
            trend.text = item.badge
            original.text = item.original
            overview.text = item.overview
            score.text = item.score
            facts.text = item.facts
            dots.removeAllViews()
            if (cards.size > 1) for (i in cards.indices) {
                val active = i == position
                // A dot is a small mark in a 24dp target, so a finger can pick a title directly.
                dots.addView(FrameLayout(this@featured).apply {
                    contentDescription = "第 ${i + 1} 部，共 ${cards.size} 部"
                    addView(View(this@featured).apply {
                        background = Tv.round(if (active) Tv.ACCENT else 0x61FFFFFF, dp(3).toFloat())
                    }, frame(dp(if (active) 17 else 5), dp(5), Gravity.CENTER))
                    setOnClickListener { if (!active) list.smoothScrollToPosition(i) }
                }, linear(dp(if (active) 23 else 11), dp(24)))
            }
            box.background = Tv.placeholder(item.title)
            box.touch {
                selectedFeature = item.key
                item.open()
            }
            loading?.cancel()
            loading = artwork(photo, item.backdrop)
        }
        override fun onViewRecycled(holder: Feature) {
            holder.loading?.cancel()
            holder.photo.setImageDrawable(null)
        }
    }
    val start = cards.indexOfFirst { it.key == selectedFeature }
    if (start > 0) layout.scrollToPositionWithOffset(start, 0)
    // Turn every few seconds while on screen and not being touched, as the stable banner did.
    if (cards.size > 1) {
        val turn = object : Runnable {
            override fun run() {
                list.removeCallbacks(this)
                if (!list.isAttachedToWindow) return
                if (list.scrollState == RecyclerView.SCROLL_STATE_IDLE && list.isShown) {
                    val at = snap.findSnapView(layout)?.let(layout::getPosition) ?: 0
                    list.smoothScrollToPosition((at + 1) % cards.size)
                }
                list.postDelayed(this, FEATURE_TURN_MS)
            }
        }
        list.addOnAttachStateChangeListener(object : View.OnAttachStateChangeListener {
            override fun onViewAttachedToWindow(v: View) { list.postDelayed(turn, FEATURE_TURN_MS) }
            override fun onViewDetachedFromWindow(v: View) { list.removeCallbacks(turn) }
        })
        list.addOnScrollListener(object : RecyclerView.OnScrollListener() {
            override fun onScrollStateChanged(view: RecyclerView, state: Int) {
                // A swipe by hand starts the wait again.
                if (state == RecyclerView.SCROLL_STATE_DRAGGING) {
                    list.removeCallbacks(turn)
                    list.postDelayed(turn, FEATURE_TURN_MS)
                }
            }
        })
    }
    return list
}

private const val FEATURE_TURN_MS = 7_000L
