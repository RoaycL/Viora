package com.viora.nativeplayer.tv

import android.graphics.Bitmap
import android.view.Gravity
import android.view.View
import android.widget.FrameLayout
import android.widget.ImageView
import android.widget.LinearLayout
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.Job
import kotlinx.coroutines.async
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.withTimeoutOrNull
import uniffi.viora_engine.ItemKind
import uniffi.viora_engine.ServerItem
import uniffi.viora_engine.TmdbCard
import uniffi.viora_engine.TmdbPerson
import uniffi.viora_engine.TmdbRow
import uniffi.viora_engine.tmdbNetworks

/** A picture outside of a card, or null when there is none or it fails. */
internal suspend fun PosterLoader.get(pic: Pic?, width: Int, height: Int, full: Boolean = false): Bitmap? {
    if (pic == null) return null
    val done = CompletableDeferred<Bitmap?>()
    val job = load(pic.identity, width, height, full, pic.source) { done.complete(it) }
    try {
        return done.await()
    } finally {
        if (!done.isCompleted) job?.cancel()
    }
}

/** What the top of the page says about one title. */
internal class Feature(
    val key: String, val title: String, val badge: String, val kind: String, val latin: String?, val facts: String, val rating: Double?, val overview: String,
    val backdrop: Pic?, val logo: (suspend () -> Pic?)?, val play: (() -> Unit)?, val open: () -> Unit,
)

/** The top of 首页 (lib/features/home/home_hero.dart): the title's words, 播放 and 详情, and the pager. */
private class HeroView(private val app: EngineTvActivity, private val turned: () -> Unit, private val step: (Int) -> Unit, private val hold: () -> Unit) : FrameLayout(app), Line {
    private val info = app.column()
    private val wait = app.column()
    private val buttons = LineBox(app)
    private val pager = LineBox(app)
    private val count = app.text(20, Tv.TEXT2).apply { gravity = Gravity.CENTER }
    private val pause = CircleButton(app, Icon.PAUSE, "暂停轮播") { hold() }
    private var last: View? = null
    var feature: Feature? = null
        private set
    var compact = false

    init {
        clipChildren = false
        addView(info, frame(900, WRAP, Gravity.BOTTOM or Gravity.START, left = Tv.SAFE, bottom = BUTTONS + 100))
        addView(buttons, frame(gravity = Gravity.BOTTOM or Gravity.START, left = Tv.SAFE, bottom = BUTTONS))
        pager.gravity = Gravity.CENTER_VERTICAL
        pager.addView(CircleButton(app, Icon.CHEVRON_RIGHT, "上一个") { step(-1) }.apply { mirror() })
        pager.addView(count, linear(184, start = 16, end = 16))
        pager.addView(pause)
        pager.addView(CircleButton(app, Icon.CHEVRON_RIGHT, "下一个") { step(1) }, linear(68, 68, start = 16))
        pager.visibility = View.GONE
        addView(pager, frame(gravity = Gravity.BOTTOM or Gravity.END, right = Tv.SAFE, bottom = BUTTONS + 4))
        addView(wait, frame(FILL, FILL))
    }

    private fun CircleButton.mirror() { getChildAt(0).scaleX = -1f }

    override fun requestChildFocus(child: View, focused: View) {
        super.requestChildFocus(child, focused)
        last = focused
        turned()
    }

    override fun focusTarget(): View? {
        last?.takeIf { it.isShown && it.isAttachedToWindow }?.let { return it }
        if (wait.visibility == View.VISIBLE) firstFocusable(wait)?.let { return it }
        return buttons.focusTarget()
    }

    /** The places of the words while the titles are on their way. */
    fun waiting() = instead {
        fun block(w: Int, h: Int, below: Int, radius: Float = 10f) = addView(View(context).apply { background = Tv.round(0x1FFFFFFF, radius) }, linear(w, h, bottom = below))
        block(160, 32, 24); block(560, 84, 24); block(360, 26, 20); block(780, 24, 14); block(620, 24, 32)
        addView(PillButton(context, "正在加载推荐").apply { isEnabled = false })
    }

    fun note(title: String, words: String, action: String, run: () -> Unit) = instead {
        addView(context.text(72, face = Tv.BLACK, value = title))
        addView(context.text(24, Tv.TEXT2, value = words), linear(top = 20, bottom = 36))
        addView(PillButton(context, action, Icon.REFRESH, onPress = run))
    }

    fun welcome(addServer: (() -> Unit)?, setTmdb: (() -> Unit)?) = instead {
        addView(context.tag("开始使用", size = 20, padH = 12, padV = 4))
        addView(context.text(112, face = Tv.BLACK, value = "欢迎使用 Viora").apply { letterSpacing = 6f / 112 }, linear(top = 22, bottom = 22))
        addView(context.text(24, Tv.TEXT2, lines = 3, height = 1.7f, value = listOfNotNull(
            "添加 Emby、Jellyfin、Plex 或飞牛影视服务器后，这里会显示继续观看和最近入库。".takeIf { addServer != null },
            "配置 TMDB 后会显示今日趋势、正在热映等推荐，并标注你的媒体库里有没有资源。".takeIf { setTmdb != null },
        ).joinToString("\n")), linear(980))
        addView(LineBox(context).apply {
            addServer?.let { addView(PillButton(context, "添加服务器", Icon.ADD, large = true, onPress = it), linear(end = 32)) }
            setTmdb?.let { addView(PillButton(context, "设置 TMDB", Icon.MOVIE_FILTER_OUTLINED, large = addServer == null, onPress = it)) }
        }, linear(top = 40))
    }

    private fun instead(build: LinearLayout.() -> Unit) {
        if (feature != null) return
        val had = wait.hasFocus()
        wait.removeAllViews()
        wait.gravity = Gravity.BOTTOM
        wait.setPadding(Tv.SAFE, 0, 0, BUTTONS)
        wait.build()
        wait.visibility = View.VISIBLE
        if (had) firstFocusable(wait)?.requestFocus()
    }

    fun say(f: Feature, logo: Bitmap?) {
        val changed = feature?.key != f.key || (feature?.play == null) != (f.play == null)
        val had = wait.hasFocus()
        feature = f
        wait.visibility = View.GONE
        wait.removeAllViews()
        val gap = if (compact) 16 else 22
        info.removeAllViews()
        info.addView(context.row {
            addView(context.tag(f.badge, size = 20, padH = 12, padV = 4))
            addView(context.text(20, 0xB8FFFFFF.toInt(), value = f.kind).apply { letterSpacing = 0.1f }, linear(start = 12))
        })
        if (logo != null) {
            val high = if (compact) 112 else 150
            val k = minOf(620f / logo.width, high / logo.height.toFloat())
            info.addView(ImageView(context).apply { setImageBitmap(logo); scaleType = ImageView.ScaleType.FIT_XY; contentDescription = f.title },
                linear((logo.width * k).toInt(), (logo.height * k).toInt(), top = gap))
        } else {
            val size = if (compact) (if (f.title.length > 8) 56 else 76) else if (f.title.length > 8) 72 else 100
            info.addView(context.text(size, face = Tv.BLACK, lines = 2, value = f.title, height = 1.1f).apply { letterSpacing = 2f / size }, linear(760, top = gap))
        }
        if (!f.latin.isNullOrEmpty() && f.latin != f.title) info.addView(context.text(22, 0xB8FFFFFF.toInt(), value = f.latin).apply { letterSpacing = 4f / 22 }, linear(top = gap - 6))
        info.addView(context.row {
            if (f.facts.isNotEmpty()) addView(context.text(22, 0xD1FFFFFF.toInt(), value = f.facts))
            f.rating?.takeIf { it > 0 }?.let {
                if (f.facts.isNotEmpty()) addView(context.text(22, Tv.TEXT3, value = "  •  "))
                addView(context.icon(Icon.STAR, 24, Tv.RATING))
                addView(context.text(22, Tv.RATING, Tv.MEDIUM, value = String.format(java.util.Locale.ROOT, "%.1f", it)), linear(start = 6))
            }
        }, linear(top = gap))
        if (f.overview.isNotBlank()) info.addView(context.text(if (compact) 22 else 24, Tv.TEXT2, lines = 2, value = f.overview.trim(), height = 1.6f), linear(780, top = gap - 4))
        if (changed || buttons.childCount == 0) {
            val focused = buttons.hasFocus() || had
            buttons.removeAllViews()
            buttons.forget()
            f.play?.let { buttons.addView(PillButton(context, "播放", Icon.PLAY_ARROW, large = true, onPress = it), linear(end = 32)) }
            buttons.addView(PillButton(context, if (f.play == null) "查看详情" else "详情", Icon.INFO_OUTLINED, large = f.play == null, onPress = f.open))
            buttons.gravity = Gravity.CENTER_VERTICAL
            if (focused) buttons.focusTarget()?.requestFocus()
        }
    }

    fun pager(at: Int, size: Int, held: Boolean) {
        pager.visibility = if (size > 1) View.VISIBLE else View.GONE
        count.text = "${at + 1} / $size${if (held) " · 手动" else ""}"
        pause.set(if (held) Icon.PLAY_ARROW else Icon.PAUSE)
        pause.contentDescription = if (held) "继续轮播" else "暂停轮播"
    }

    companion object { const val BUTTONS = 56 }
}

/** 首页: every row has its place at once and fills when its own source answers (lib/features/home/home_page.dart). */
internal class HomePage(app: EngineTvActivity) : TvPage(app) {
    override val view = FrameLayout(app)
    private val backdrop = Backdrop(app)
    private val lines = lines(top = 0)
    private val hero = HeroView(app, ::heroFocused, { turn(it, byHand = true) }) { held = !held; pager(); arm() }
    private val rows = LinkedHashMap<String, RowView>()
    private var features: List<Feature> = emptyList()
    private var at = 0
    private var held = false
    /** The words above are a focused card's. */
    private var previewing = false
    private var wanted: Feature? = null
    private var settling: Job? = null
    private var turning: Job? = null
    private var resume: List<ServerItem> = emptyList()
    private var recent: List<ServerItem> = emptyList()
    private val titles = HashMap<TmdbRow, List<TmdbCard>>()
    private var people: List<TmdbPerson> = emptyList()
    private var trendingFailed = false
    private var trendingAsked = false
    private var asked: Pair<List<String>, Any>? = null
    val describe get() = "${features.size} features at $at, rows ${rows.filterValues { it.visibility == View.VISIBLE }.map { "${it.key}${if (it.value.isEmpty) "(none)" else ""}" }}"

    override fun start() {
        view.addView(backdrop, FILL, FILL)
        view.addView(lines, FILL, FILL)
        lines.add(hero, h = TALL, inset = false)
        for ((id, title, shape) in ORDER) {
            val row = RowView(app, title, shape, app.pool)
            row.visibility = View.GONE
            rows[id] = row
            lines.add(row, inset = false)
        }
        lines.onScroll = {
            app.scrolled(this, it)
            // The picture belongs to the top; further down it only dims.
            backdrop.alpha = (1f - it / 1600f).coerceIn(0.35f, 1f)
        }
        load()
    }

    /** What the rows depend on: other servers or another TMDB key ask again. */
    private fun scopeNow() = browser.visibleServers().map { it.id } to browser.tmdbConfig()

    override fun returned() {
        if (asked != scopeNow()) return load()
        if (browser.visibleServers().isNotEmpty()) scope.launch {
            // The server has heard where the player stopped by then.
            delay(1_500)
            fillResume()
        }
        arm()
    }

    override fun focusFirst() = lines.focusFirst()

    override fun back(): Boolean {
        if (hero.hasFocus() || !lines.hasFocus()) return false
        lines.scrollToY(0)
        return hero.focusTarget()?.requestFocus() == true
    }

    private fun load() {
        asked = scopeNow()
        val servers = browser.visibleServers().isNotEmpty()
        val tmdb = browser.tmdbOn
        if (!servers) {
            resume = emptyList()
            recent = emptyList()
            rows.getValue(RESUME).visibility = View.GONE
            rows.getValue(RECENT).visibility = View.GONE
        } else {
            scope.launch { fillResume() }
            scope.launch { fillRecent() }
        }
        if (tmdb) {
            scope.launch { fillTrending() }
            for ((row, id) in TITLES) scope.launch { fillTitles(row, id) }
            scope.launch { fillPeople() }
            row(NETWORKS).cards(tmdbNetworks().map { n ->
                Card("network-${n.id}", n.name, pic = app.cards.tmdbPic(n.logoPath, "w300")) { app.push(TitlesPage(app, n.name, "正在播出的剧") { browser.tmdb { t -> t.network(n.id) } }) }
            })
        } else {
            for ((_, id) in TITLES) row(id).missing(NO_TMDB, "设置 TMDB") { toTmdb() }
            row(PEOPLE).missing(NO_TMDB, "设置 TMDB") { toTmdb() }
            rows.getValue(NETWORKS).visibility = View.GONE
        }
        top()
        fit()
    }

    private fun toTmdb() {
        app.select(EngineTvActivity.Tab.SETTINGS)
        (app.root(EngineTvActivity.Tab.SETTINGS) as? SettingsPage)?.open(SettingsPage.Section.NETWORK)
    }

    private fun row(id: String): RowView = rows.getValue(id).apply { visibility = View.VISIBLE }

    /** 继续观看 shows whole under the first screen when it is there. */
    private fun fit() {
        val high = if (rows.getValue(RESUME).visibility == View.VISIBLE) SHORT else TALL
        if (hero.layoutParams.height == high) return
        hero.layoutParams = hero.layoutParams.apply { height = high }
        hero.compact = high < 740
        hero.feature?.let { hero.say(it, null); present(it) }
    }

    // ---- the top: 今日趋势, else what came in last, else why there is nothing ----

    private fun top() {
        val trending = titles[TmdbRow.TRENDING_DAY].orEmpty().filter { !it.backdropPath.isNullOrEmpty() }.take(8).map { feature(it, "今日趋势") }
        val next = trending.ifEmpty { recent.filter { !it.item.backdropImageTag.isNullOrEmpty() }.take(8).map { feature(it, "最近入库", named = false) } }
        val servers = browser.visibleServers().isNotEmpty()
        when {
            next.isNotEmpty() -> show(next)
            !browser.tmdbOn -> hero.welcome(if (servers) null else ({ app.push(ServerFormPage(app, null)) }), ::toTmdb)
            trendingFailed -> hero.note("今日推荐", "推荐加载失败", "重试") { scope.launch { fillTrending() } }
            trendingAsked -> hero.note("今日推荐", "暂无今日推荐", "重试") { scope.launch { fillTrending() } }
            else -> hero.waiting()
        }
        app.ready(this)
    }

    private fun show(next: List<Feature>) {
        val now = features.getOrNull(at)?.key
        features = next
        at = next.indexOfFirst { it.key == now }.coerceAtLeast(0)
        pager()
        if (previewing) return
        val f = next[at]
        if (hero.feature == null) hero.say(f, null)
        if (now != f.key) present(f)
        arm()
    }

    private fun pager() { hero.pager(at, features.size, held) }

    private fun heroFocused() {
        if (previewing) {
            previewing = false
            features.getOrNull(at)?.let(::want)
        }
        arm()
    }

    private fun turn(by: Int, byHand: Boolean = false) {
        if (features.size < 2) return
        at = Math.floorMod(at + by, features.size)
        previewing = false
        pager()
        if (byHand) present(features[at]) else want(features[at])
    }

    /** Every 8 s, while nobody is choosing. */
    private fun arm() {
        turning?.cancel()
        turning = scope.launch {
            while (true) {
                delay(8_000)
                if (held || previewing || hero.hasFocus() || lines.scrollY > 200 || !view.isShown || !FocusBox.animations || features.size < 2) continue
                turn(1)
            }
        }
    }

    /** Words and picture follow the focus once it rests. */
    private fun want(f: Feature) {
        if (wanted?.key == f.key) return
        wanted = f
        settling?.cancel()
        settling = scope.launch {
            delay(350)
            present(f)
        }
    }

    private var presenting: Job? = null

    private fun present(f: Feature) {
        wanted = f
        presenting?.cancel()
        presenting = scope.launch {
            val art = async { app.images.get(f.backdrop, 1280, 720, full = true) }
            val logo = async { quietly { app.images.get(f.logo?.invoke(), 620, 150, full = true) } }
            // A slow picture does not hold the words back for long.
            val picture = withTimeoutOrNull(2_500) { art.await() }
            val title = withTimeoutOrNull(1_000) { logo.await() }
            hero.say(f, title)
            backdrop.show(picture, f.key)
            if (picture == null) art.await()?.let { backdrop.show(it, f.key) }
            if (title == null) logo.await()?.let { hero.say(f, it) }
        }
    }

    private var warming: Job? = null

    /** 播放预加载: a title somebody stays on for a moment is likely the next one to play. */
    private fun warm(o: ServerItem) {
        warming?.cancel()
        if (o.item.userData?.played == true) return // opens its series
        warming = scope.launch {
            delay(800)
            if (!browser.options.preload) return@launch
            quietly {
                val best = browser.ranked(browser.sourcesOf(o.serverId, o.item), o.serverId).firstOrNull() ?: return@quietly
                browser.preload(app.applicationContext, best, o.item.userData?.positionMs ?: 0L)
            }
        }
    }

    private fun preview(f: Feature) = {
        previewing = true
        want(f)
    }

    private fun feature(c: TmdbCard, badge: String) = Feature("tmdb-${c.isTv}-${c.id}", c.title, badge, if (c.isTv) "剧集" else "电影", c.originalTitle,
        listOfNotNull(c.year?.toString(), c.genres.take(3).joinToString(" / ").ifEmpty { null }).joinToString("  •  "), c.rating, c.overview,
        app.cards.tmdbPic(c.backdropPath, "w1280"), { logo(c.isTv, c.id) }, null) { app.cards.open(c) }

    private fun feature(o: ServerItem, badge: String, named: Boolean = true): Feature {
        val item = o.item
        val episode = item.kind == ItemKind.EPISODE
        val kind = when (item.kind) { ItemKind.SERIES -> "剧集"; ItemKind.EPISODE -> "单集"; else -> "电影" }
        val tmdb = item.tmdbId?.toLongOrNull()?.takeIf { !episode && browser.tmdbOn }
        return Feature(app.cards.key(o), if (episode) item.seriesName ?: item.name else item.name, badge,
            listOfNotNull(kind, browser.serverName(o.serverId).takeIf { named && it.isNotEmpty() }).joinToString(" · "),
            if (episode) listOfNotNull(PlayerRules.episodeCode(item), item.name).joinToString("  ") else item.originalTitle,
            listOfNotNull(item.year?.toString(), item.genres.take(3).joinToString(" / ").ifEmpty { null }).joinToString("  •  "), item.communityRating, item.overview.orEmpty(),
            app.cards.wide(o, 1280), app.cards.logoPic(o)?.let { own -> { own } } ?: tmdb?.let { id -> { logo(item.kind == ItemKind.SERIES, id) } },
            if (item.kind == ItemKind.SERIES) null else ({ app.cards.play(o) })) { app.cards.open(o) }
    }

    private suspend fun logo(tv: Boolean, id: Long): Pic? = app.cards.tmdbPic(browser.tmdbTitle(tv, id)?.logoPath, "w500")

    // ---- the rows ----

    private suspend fun fillResume() {
        fun show(items: List<ServerItem>, syncing: Boolean) {
            resume = items
            val r = rows.getValue(RESUME)
            r.visibility = if (items.isEmpty()) View.GONE else View.VISIBLE
            r.cards(items.map { o -> 
                val show = preview(feature(o, "继续观看"))
                app.cards.watched(o, { scope.launch { fillResume() } }, onFocus = { show(); warm(o) })
            })
            r.title("继续观看", if (syncing) "同步中" else "")
            fit()
        }
        if (resume.isNotEmpty()) show(resume, true) else row(RESUME).also { it.waiting(); fit() }
        try {
            show(browser.continueWatching { if (resume.isEmpty() && it.isNotEmpty()) show(it, true) }, false)
        } catch (cancelled: kotlinx.coroutines.CancellationException) {
            throw cancelled
        } catch (failure: Exception) {
            show(resume, false)
            app.stage.toast("服务器暂时连不上：" + EngineBrowser.describe(failure))
        }
    }

    private suspend fun fillRecent() {
        fun show(items: List<ServerItem>) {
            recent = items
            rows.getValue(RECENT).visibility = if (items.isEmpty()) View.GONE else View.VISIBLE
            rows.getValue(RECENT).cards(items.map { app.cards.poster(it, null, preview(feature(it, "最近入库"))) })
            top()
        }
        // The row keeps what it had; 继续观看 says when no server answers.
        quietly { show(browser.recentlyAdded { if (it.isNotEmpty()) show(it) }) }
    }

    private suspend fun fillTrending() {
        trendingFailed = false
        trendingAsked = false
        if (titles[TmdbRow.TRENDING_DAY].isNullOrEmpty()) top()
        val found = quietly { browser.tmdb { it.row(TmdbRow.TRENDING_DAY) } }
        if (found == null) trendingFailed = true else titles[TmdbRow.TRENDING_DAY] = found
        trendingAsked = true
        top()
    }

    private suspend fun fillTitles(what: TmdbRow, id: String) {
        val name = ORDER.first { it.first == id }.second
        val row = row(id)
        fun show(cards: List<TmdbCard>) = row.cards(cards.map { c ->
            // 「N 个资源」: what the indexes know without asking any server.
            app.cards.title(c, preview(feature(c, name)))
        })
        val before = titles[what].orEmpty()
        if (before.isNotEmpty()) show(before) else row.waiting()
        val found = quietly { browser.tmdb { it.row(what) } }
        if (found != null) titles[what] = found
        when {
            !found.isNullOrEmpty() -> show(found).also { row.title(name) }
            before.isNotEmpty() -> row.title(name, "暂未刷新")
            else -> row.missing(if (found == null) "推荐加载失败" else "暂无推荐内容", "重试") { scope.launch { fillTitles(what, id) } }
        }
    }

    private suspend fun fillPeople() {
        val row = row(PEOPLE)
        if (people.isEmpty()) row.waiting()
        val found = quietly { browser.tmdb { it.popularPeople() } }
        if (!found.isNullOrEmpty()) people = found
        if (people.isNotEmpty()) row.cards(people.map(app.cards::person))
        else row.missing(if (found == null) "人物加载失败" else "暂无人物推荐", "重试") { scope.launch { fillPeople() } }
    }

    private companion object {
        const val RESUME = "resume"
        const val RECENT = "recent"
        const val PEOPLE = "people"
        const val NETWORKS = "networks"
        const val TALL = 734
        const val SHORT = 651
        const val NO_TMDB = "配置 TMDB 后显示（设置 → 接口与网络）"
        val TITLES = listOf(TmdbRow.NOW_PLAYING to "now", TmdbRow.ON_THE_AIR to "air", TmdbRow.TRENDING_WEEK to "week", TmdbRow.ANIME_TODAY to "anime", TmdbRow.TOP_RATED_TV to "top")
        val ORDER = listOf(
            Triple(RESUME, "继续观看", Shape.LANDSCAPE), Triple(RECENT, "最近入库", Shape.POSTER), Triple("now", "正在热映", Shape.POSTER),
            Triple("air", "正在播出", Shape.POSTER), Triple("week", "本周趋势", Shape.POSTER), Triple("anime", "今日动漫", Shape.POSTER),
            Triple(PEOPLE, "热门人物", Shape.PERSON), Triple(NETWORKS, "播出平台", Shape.BRAND), Triple("top", "高分剧集", Shape.POSTER),
        )
    }
}

/** A person's work or a network's shows, as a wall (lib/features/tmdb/tmdb_grid_page.dart). */
internal class TitlesPage(app: EngineTvActivity, title: String, private val subtitle: String, private val read: suspend () -> List<TmdbCard>) : TvPage(app) {
    private val head = LineBox(app, block = true)
    private val heading = app.pageTitle(title, subtitle)
    private var hint: View? = null
    override val view = wall(Shape.POSTER, head)

    override fun start() {
        head.setPadding(0, 72, 0, 24)
        head.addView(heading)
        load()
    }

    private fun load() {
        hint?.let(head::removeView)
        heading.noteText("$subtitle · 加载中…")
        scope.launch {
            val found = quietly { read() }
            heading.noteText(if (found == null) subtitle else "$subtitle · ${found.size} 部")
            if (found.isNullOrEmpty()) {
                val again = PillButton(app, "重试", Icon.REFRESH, onPress = ::load)
                hint = (if (found == null) app.hint(Icon.CLOUD_OFF, "加载失败", "TMDB 暂时连不上，请检查网络或代理设置", again) else app.hint(Icon.SEARCH_OFF, "没有找到", "TMDB 上没有相关的作品"))
                    .also { head.addView(it, linear(FILL, top = 80)) }
                app.ready(this@TitlesPage)
            } else view.cards(found.map { app.cards.title(it) }) { view.post { app.ready(this@TitlesPage) } }
        }
    }
}
