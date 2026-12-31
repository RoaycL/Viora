package com.viora.nativeplayer.tv

import android.content.Context
import android.graphics.Canvas
import android.graphics.ColorFilter
import android.graphics.Paint
import android.graphics.Path
import android.graphics.PixelFormat
import android.graphics.RadialGradient
import android.graphics.Shader
import android.graphics.drawable.Drawable
import android.graphics.drawable.GradientDrawable
import android.graphics.drawable.LayerDrawable
import android.view.Gravity
import android.view.View
import android.widget.FrameLayout
import android.widget.ImageView
import androidx.recyclerview.widget.GridLayoutManager
import androidx.recyclerview.widget.RecyclerView
import java.text.Collator
import java.util.Locale
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.delay
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.joinAll
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import uniffi.viora_engine.ItemKind
import uniffi.viora_engine.LibraryPage as LibraryBatch
import uniffi.viora_engine.LibrarySort
import uniffi.viora_engine.MediaItem
import uniffi.viora_engine.MediaLibrary
import uniffi.viora_engine.ServerItem
import uniffi.viora_engine.ServerKind
import uniffi.viora_engine.ServerRecord

/** The server type's own mark; Plex's is drawn (an amber chevron). */
internal fun kindLogo(context: Context, kind: ServerKind, size: Int) = ImageView(context).apply {
    scaleType = ImageView.ScaleType.FIT_CENTER
    when (kind) {
        ServerKind.EMBY -> setImageResource(R.drawable.logo_emby)
        ServerKind.JELLYFIN -> setImageResource(R.drawable.logo_jellyfin)
        ServerKind.FNOS -> { setImageResource(R.drawable.logo_fnos); clipRound(size * 0.22f) }
        ServerKind.PLEX -> setImageDrawable(PlexMark(size))
    }
}

private class PlexMark(private val size: Int) : Drawable() {
    private val paint = Paint(Paint.ANTI_ALIAS_FLAG).apply { color = 0xFFE5A00D.toInt() }
    private val path = Path().apply {
        listOf(.22f to .1f, .5f to .1f, .82f to .5f, .5f to .9f, .22f to .9f, .54f to .5f).forEachIndexed { i, (x, y) -> if (i == 0) moveTo(x * size, y * size) else lineTo(x * size, y * size) }
        close()
    }
    override fun getIntrinsicWidth() = size
    override fun getIntrinsicHeight() = size
    override fun draw(canvas: Canvas) = canvas.drawPath(path, paint)
    override fun setAlpha(alpha: Int) { paint.alpha = alpha }
    override fun setColorFilter(filter: ColorFilter?) { paint.colorFilter = filter }
    @Deprecated("Deprecated in Java") override fun getOpacity() = PixelFormat.TRANSLUCENT
}

/** A soft light of the server type's colour at a card's upper right. */
private class CornerGlow(from: Int, to: Int) : Drawable() {
    private val shade = Paint(Paint.ANTI_ALIAS_FLAG)
    private val colors = intArrayOf(from or 0x50000000, to or 0x2C000000, to and 0xFFFFFF)
    override fun onBoundsChange(b: android.graphics.Rect) {
        shade.shader = RadialGradient(b.right.toFloat() - 50, b.top + 50f, 200f, colors, floatArrayOf(0f, .45f, 1f), Shader.TileMode.CLAMP)
    }
    override fun draw(canvas: Canvas) = canvas.drawRect(bounds, shade)
    override fun setAlpha(alpha: Int) = Unit
    override fun setColorFilter(filter: ColorFilter?) = Unit
    @Deprecated("Deprecated in Java") override fun getOpacity() = PixelFormat.TRANSLUCENT
}

/** 资源库 (lib/features/library/library_page.dart): the servers as cards, four a row. */
internal class LibraryPage(app: EngineTvActivity) : TvPage(app) {
    override val view = lines(bottom = 160).apply {
        fun light(x: Float, y: Float, radius: Float, color: Int) = GradientDrawable().apply {
            gradientType = GradientDrawable.RADIAL_GRADIENT
            setGradientCenter(x, y)
            gradientRadius = Tv.H * radius
            colors = intArrayOf(color, color and 0xFFFFFF)
        }
        background = LayerDrawable(arrayOf(light(.85f, 0f, .9f, 0x59788CFF), light(.2f, 1f, .8f, 0x2EFF8CBE)))
    }
    private val head = LineBox(app)
    private val heading = app.pageTitle("资源库", "")
    private val add = PillButton(app, "添加服务器", Icon.ADD) { app.push(ServerFormPage(app, null)) }
    private val probeAll = PillButton(app, "测速全部", Icon.SPEED) { probe(quiet = false) }
    private val grid = LineBox(app, block = true)
    private var probing: Job? = null
    private var probed = false
    /** Servers whose account has no picture (or that didn't answer): not asked again while this page lives. */
    private val faceless = HashSet<String>()

    override fun start() {
        head.gravity = Gravity.CENTER_VERTICAL
        head.addView(heading, linear(0, WRAP, weight = 1f))
        head.addView(add)
        head.addView(probeAll, linear(start = 20))
        view.add(head)
        view.add(grid, top = 40)
        draw()
        if (!probed) {
            probed = true
            probe(quiet = true)
        }
    }

    override fun returned() = draw()

    /** The first card, not the button above it. */
    override fun focusFirst(): Boolean = (if (head.hasFocus()) null else grid.focusTarget())?.requestFocus() ?: view.focusFirst()

    internal fun draw() {
        val servers = browser.visibleServers()
        heading.noteText(if (servers.isEmpty()) "" else String.format(Locale.ROOT, "%d 台服务器 · 电影 %,d · 剧集 %,d", servers.size, servers.sumOf { it.movieCount ?: 0 }, servers.sumOf { it.seriesCount ?: 0 }))
        probeAll.visibility = if (servers.isEmpty()) View.GONE else View.VISIBLE
        val focused = grid.findFocus()?.tag
        val had = grid.hasFocus()
        grid.removeAllViews()
        grid.forget()
        if (servers.isEmpty()) {
            grid.addView(app.column {
                setPadding(44, 44, 44, 44)
                background = Tv.round(Tv.PANEL, 24f, 1, Tv.LINE)
                addView(app.text(32, face = Tv.BOLD, value = "还没有媒体服务器"))
                addView(app.text(24, Tv.TEXT2, lines = 4, height = 1.6f, value = "添加 Emby、Jellyfin、Plex 或飞牛影视服务器后，就能在这里浏览媒体库并播放。一台服务器可以填写多条线路，Viora 会自动测速选择最快的一条。"), linear(top = 16))
            }, linear(1000))
            if (had) add.requestFocus()
            return
        }
        for (line in servers.chunked(4)) grid.addView(app.row { for (s in line) addView(card(s), linear(CARD, 236, end = 28)) }, linear(bottom = 28))
        grid.addView(app.text(18, Tv.MUTED, value = "按确认键进入 · 长按确认键或菜单键：测速、切换线路、编辑、排序、删除"))
        if (had) (focused?.let { grid.findViewWithTag<View>(it) } ?: grid.focusTarget())?.requestFocus()
    }

    private fun card(s: ServerRecord) = FocusBox(app, 24f, zoom = 1.04f).apply {
        tag = s.id
        val reachable = s.lines.filter { it.latencyMs != null }.sortedBy { it.latencyMs }
        val active = s.lines.firstOrNull { it.id == s.activeLineId }
        val line = active ?: reachable.firstOrNull()
        val note = if (line == null) (if (s.lines.size > 1) "${s.lines.size} 条线路 · 未连通" else "未连通")
            else listOfNotNull(line.name, if (line.proxied) "代理" else "直连", line.latencyMs?.let { "${it}ms" }, "自动".takeIf { active == null && s.lines.size > 1 }).joinToString(" · ")
        val dot = if (s.id in browser.offline || browser.unreachable(s.id) || s.lines.isEmpty()) Tv.BAD else if (reachable.isEmpty()) Tv.MUTED else if (active != null && active.latencyMs == null) Tv.WARN else Tv.OK
        contentDescription = "${nameOf(s)}，${kindName(s.kind)}，$note"
        val (from, to) = tint(s.kind)
        addView(FrameLayout(app).apply {
            clipRound(24f)
            background = CornerGlow(from, to)
        }, FILL, FILL)
        addView(app.column {
            setPadding(25, 23, 25, 23)
            addView(app.row {
                addView(FrameLayout(app).apply {
                    background = Tv.round(0xFF1C1F27.toInt(), 14f)
                    addView(kindLogo(app, s.kind, 34), frame(34, 34, Gravity.CENTER))
                    portrait(s, this)
                }, linear(52, 52))
                addView(app.tag(kindName(s.kind).uppercase(), 0xB3FFFFFF.toInt(), 0x1AFFFFFF, padH = 8), linear(start = 12))
                addView(View(app), linear(0, 1, weight = 1f))
                addView(app.text(16, Tv.TEXT3, value = PlayerRules.ago(s.lastAccessMs)))
                addView(View(app).apply { background = Tv.round(dot, 5f) }, linear(10, 10, start = 10))
            }, linear(FILL, 52))
            addView(app.row {
                addView(app.text(26, face = Tv.BOLD, value = nameOf(s)).apply { maxWidth = if (s.adult) 290 else 350 })
                if (s.adult) addView(app.text(14, Tv.ADULT, value = "R18").apply { setPadding(8, 2, 8, 2); background = Tv.round(0, 6f, 1, 0x99FF788C.toInt()) }, linear(start = 10))
            }, linear(top = 16))
            addView(app.text(18, Tv.TEXT3, value = note), linear(top = 8))
            addView(View(app), linear(1, 0, weight = 1f))
            if (s.id in app.indexing) addView(app.text(16, Tv.ACCENT, value = "正在同步索引…"), linear(bottom = 4))
            fun count(n: Int?) = n?.let { String.format(Locale.ROOT, "%,d", it) } ?: "—"
            addView(app.text(18, 0xD9FFFFFF.toInt(), value = "电影 ${count(s.movieCount)}    剧集 ${count(s.seriesCount)}"))
        }, FILL, FILL)
        paint = { focused -> background = Tv.round(if (focused) 0xFF2B2D35.toInt() else 0xFF14161C.toInt(), 24f, 1, 0x1AFFFFFF) }
        onOpen = {
            browser.touchServer(s.id)
            app.push(ServerPage(app, s.id))
        }
        onMenu = { menu(s.id) }
    }

    /** The account's own picture over the server's logo, when it has one. */
    private fun portrait(s: ServerRecord, over: FrameLayout) {
        if ((s.kind != ServerKind.EMBY && s.kind != ServerKind.JELLYFIN) || s.id in faceless) return
        // Its address doesn't change with the picture, so it is fetched anew every week.
        val week = System.currentTimeMillis() / 604_800_000
        app.images.load("${s.id}|${s.username}|avatar|$week", 104, 104, { browser.avatar(s.id, 160) }) { picture ->
            if (picture == null) { faceless += s.id; return@load }
            over.removeAllViews()
            over.addView(ImageView(app).apply {
                scaleType = ImageView.ScaleType.CENTER_CROP
                setImageBitmap(picture)
                clipRound(14f)
            }, FILL, FILL)
        }
    }

    private fun menu(id: String) {
        val s = browser.record(id) ?: return
        val name = nameOf(s)
        val ids = browser.visibleServers().map { it.id }
        val at = ids.indexOf(id)
        stage.menu(name, listOfNotNull(
            MenuItem("测速", Icon.SPEED) { probeOne(id) },
            if (s.lines.size < 2) null else MenuItem("切换线路", Icon.ALT_ROUTE, submenu = {
                listOf(MenuItem("自动（测速最快）", Icon.AUTO_AWESOME, checked = s.activeLineId == null) { work { browser.useLine(id, null) } }) + s.lines.map { l ->
                    MenuItem(l.name, Icon.ROUTE, value = l.latencyMs?.let { "${it}ms" } ?: "不可用", checked = s.activeLineId == l.id) { work { browser.useLine(id, l.id) } }
                }
            }),
            MenuItem("编辑", Icon.EDIT) { app.push(ServerFormPage(app, id)) },
            MenuItem("重新同步索引", Icon.SYNC) { stage.toast("正在重建「$name」的索引…"); app.reindex(id) },
            MenuItem("重新登录", Icon.LOGIN) { work { browser.signInAgain(id); stage.toast("登录成功") } },
            if (at > 0) MenuItem("向前移动", Icon.ARROW_BACK) { browser.move(id, -1); draw() } else null,
            if (at in 0 until ids.lastIndex) MenuItem("向后移动", Icon.ARROW_FORWARD) { browser.move(id, 1); draw() } else null,
            MenuItem("删除", Icon.DELETE_OUTLINE, danger = true) {
                stage.confirm("删除「$name」？", "会删除这台服务器的登录信息和聚合索引，服务器上的内容和观看记录不受影响。", "删除", Icon.DELETE_FOREVER, danger = true) {
                    work("删除失败：") {
                        browser.removeServer(id)
                        stage.toast("已删除「$name」")
                    }
                }
            },
        ))
    }

    private fun work(failed: String = "", block: suspend () -> Unit) = scope.launch {
        run(failed) { block() }.join()
        draw()
    }

    private fun probeOne(id: String) {
        stage.toast("正在测速…")
        work("测速失败：") { browser.probe(id)?.let { r -> stage.toast("测速完成：${r.lines.count { it.latencyMs != null }} / ${r.lines.size} 条线路可用") } }
    }

    private fun probe(quiet: Boolean) {
        val servers = browser.visibleServers()
        if (probing?.isActive == true || servers.isEmpty()) return
        probeAll.label = "测速中…"
        if (!quiet) stage.toast("正在测速 ${servers.size} 台服务器…")
        probing = scope.launch {
            servers.map { launch { quietly { browser.probe(it.id) } } }.joinAll()
            probeAll.label = "测速全部"
            draw()
            if (!quiet) stage.toast("测速完成")
        }
    }

    private companion object {
        const val CARD = 411
        fun tint(kind: ServerKind) = when (kind) {
            ServerKind.EMBY -> 0x7EE07A to 0x2E8B2A
            ServerKind.JELLYFIN -> 0xAA5CC3 to 0x00A4DC
            ServerKind.PLEX -> 0xF5C04A to 0xCC7B19
            ServerKind.FNOS -> 0x5B8CFF to 0x1F4FD8
        }
    }
}

/** 一台服务器 (lib/features/browse/server_page.dart): 继续观看, its libraries, and what came in last in each. */
internal class ServerPage(app: EngineTvActivity, private val id: String) : TvPage(app) {
    override val view = lines(bottom = 200)
    private val resume = RowView(app, "继续观看", Shape.LANDSCAPE, app.pool)
    private val libraries = RowView(app, "媒体库", Shape.LIBRARY, app.pool)
    private val latest = ArrayList<RowView>()

    override fun start() {
        val s = browser.record(id) ?: return
        view.add(app.pageTitle(nameOf(s), kindName(s.kind)).apply { setPadding(0, 0, 0, 24) })
        view.add(resume, inset = false)
        resume.visibility = View.GONE
        view.add(libraries, inset = false)
        load()
    }

    /** The libraries, whatever came in above them meanwhile. */
    override fun focusFirst(): Boolean = libraries.focusTarget()?.requestFocus() == true

    override fun returned() { scope.launch { delay(1_000); fillResume() } }

    private fun load() {
        libraries.waiting()
        scope.launch {
            val found = try {
                browser.librariesOf(id)
            } catch (cancelled: kotlinx.coroutines.CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                libraries.missing(EngineBrowser.describe(failure), "重试", ::load)
                return@launch
            }
            if (found.isEmpty()) {
                libraries.missing("这个账号在服务器上看不到任何媒体库", "重试", ::load)
                return@launch
            }
            libraries.cards(found.map { l ->
                Card(l.id, l.name, pic = l.primaryImageTag?.ifEmpty { null }?.let { tag -> Pic("$id|${l.id}|library|$tag") { browser.libraryPicture(id, l, 400) } }) { app.push(WallPage(app, id, l)) }
            })
            launch { fillResume() }
            for (l in found.take(24)) {
                val row = RowView(app, "最新 · ${l.name}", Shape.POSTER, app.pool).also { it.visibility = View.GONE; latest += it; view.add(it, inset = false) }
                launch {
                    val items = quietly { browser.latestOf(id, l.id, 16) }.orEmpty()
                    if (items.isEmpty()) return@launch
                    row.visibility = View.VISIBLE
                    row.cards(items.map { app.cards.poster(ServerItem(id, it)) })
                }
            }
        }
    }

    private suspend fun fillResume() {
        val items = quietly { browser.resumeOf(id, 16) } ?: return
        resume.visibility = if (items.isEmpty()) View.GONE else View.VISIBLE
        resume.cards(items.map { i ->
            val o = ServerItem(id, i)
            val at = i.userData?.positionMs ?: 0L
            val length = i.runtimeMs ?: 0L
            val left = if (length > 0 && at > 0) length - at else 0L
            Card(app.cards.key(o), if (i.kind == ItemKind.EPISODE) i.seriesName ?: i.name else i.name, if (i.kind == ItemKind.EPISODE) i.name else PlayerRules.posterLine(i), app.cards.wide(o),
                caption = listOfNotNull(PlayerRules.episodeCode(i), if (left > 0) "剩 " + PlayerRules.duration(left) else null).joinToString(" · ").ifEmpty { null },
                progress = if (length > 0 && at > 0) at.toFloat() / length else null,
                onMenu = { app.cards.menu(o) { scope.launch { fillResume() } } }, onPlay = { app.cards.play(o) }) { app.cards.play(o) }
        })
    }
}

internal suspend fun sortLibrary(items: List<MediaItem>, sort: Int): List<MediaItem> {
    val byName = Collator.getInstance(Locale.CHINA)
    val name = Comparator<MediaItem> { a, b -> byName.compare(a.name, b.name) }
    val order = when (sort) {
        1 -> name
        2 -> compareByDescending<MediaItem>(PlayerRules::released).then(name)
        3 -> compareByDescending<MediaItem> { it.communityRating ?: 0.0 }.then(name)
        else -> compareByDescending<MediaItem> { it.addedMs ?: 0L }.then(name)
    }
    // Stop expensive collation promptly when a different sort is selected.
    val context = currentCoroutineContext()
    var comparisons = 0
    return items.sortedWith { a, b ->
        if (++comparisons % 256 == 0) context.ensureActive()
        order.compare(a, b)
    }
}

/** Keep a small library for local reordering. A large one only retains the cards already shown. */
internal class LibraryWallData<T>(
    private val browser: EngineBrowser, private val server: String, private val library: MediaLibrary,
    private val card: (ServerItem) -> T,
) {
    private var local: LibraryBatch? = null
    private val ids = HashSet<String>()
    private var owner: String? = null
    var cards = emptyList<T>()
        private set
    var next: Int? = 0
        private set
    var total = 0
        private set

    val paged get() = local == null

    fun reset() {
        cards = emptyList()
        ids.clear()
        next = 0
    }

    suspend fun load(sort: Int) {
        val start = next ?: return
        val account = browser.on(server)
        val scope = browser.scopeOf(server)
        if (owner != null && owner != scope) throw FormException("服务器账号已切换，请重新打开媒体库")
        val batch = local ?: account.libraryPage(library, LibrarySort.entries[sort], start, 100)
        val fresh = batch.items.filterNot { it.id in ids }
        val added = withContext(Dispatchers.Default) {
            val rows = if (batch.paged) fresh else sortLibrary(fresh, sort)
            rows.map {
                ensureActive()
                card(ServerItem(server, it))
            }
        }
        currentCoroutineContext().ensureActive()
        browser.requireOwner(server, scope, account)
        owner = scope
        if (!batch.paged) local = batch
        batch.items.mapTo(ids) { it.id }
        cards = if (start == 0) added else cards + added
        total = if (batch.paged) batch.total else cards.size
        next = batch.nextStart
    }
}

internal fun RecyclerView.onLibraryEnd(more: () -> Unit) {
    val layout = layoutManager as GridLayoutManager
    addOnScrollListener(object : RecyclerView.OnScrollListener() {
        override fun onScrolled(recyclerView: RecyclerView, dx: Int, dy: Int) {
            val last = layout.findLastVisibleItemPosition()
            if (last >= 0 && last >= layout.itemCount - 2 * layout.spanCount) more()
        }
    })
}

/** 一个媒体库 */
internal class WallPage(app: EngineTvActivity, private val server: String, private val library: MediaLibrary) : TvPage(app) {
    private val head = LineBox(app, block = true)
    private val heading = app.pageTitle(library.name, "加载中…")
    private val chips = LineBox(app)
    private var hint: View? = null
    private val data = LibraryWallData(browser, server, library) { app.cards.poster(it) }
    private var sort = 0
    private var sorting: Job? = null
    private var failed = false
    override val view = wall(Shape.POSTER, head)

    override fun start() {
        head.setPadding(0, Tv.PAGE_TOP, 0, 24)
        head.addView(app.row {
            addView(heading, linear(0, WRAP, weight = 1f))
            addView(chips, linear(end = 24))
        }, linear(FILL))
        SORTS.forEachIndexed { i, label ->
            chips.addView(Chip(app, label, i == sort, high = 52, size = 20) {
                if (sort != i) {
                    sort = i
                    for (n in SORTS.indices) (chips.getChildAt(n) as Chip).chosen = n == i
                    sorting?.cancel()
                    data.reset()
                    if (data.paged) view.cards(emptyList())
                    load()
                }
            }, linear(start = 12))
        }
        view.onLibraryEnd {
            if (data.next != null && data.next != 0 && !failed && hint == null && sorting?.isActive != true) load()
        }
        load()
    }

    /** The wall first; the sorting is one step up. */
    override fun focusFirst() = view.focusCard() || view.focusFirst()

    private fun load() {
        hint?.let(head::removeView)
        hint = null
        val first = data.next == 0
        failed = false
        sorting = scope.launch {
            try {
                data.load(sort)
            } catch (cancelled: kotlinx.coroutines.CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                failed = true
                if (!first) {
                    view.cards(data.cards + Card("retry", "加载失败 · 重试", EngineBrowser.describe(failure)) {
                        if (failed) load()
                    })
                    return@launch
                }
                heading.noteText("")
                hint = app.hint(Icon.CLOUD_OFF, "加载失败", EngineBrowser.describe(failure), PillButton(app, "重试", Icon.REFRESH, onPress = ::load)).also { head.addView(it, linear(FILL, top = 80)) }
                app.ready(this@WallPage)
                return@launch
            }
            heading.noteText("${data.total} 部")
            if (data.cards.isEmpty()) hint = app.hint(Icon.VIDEO_LIBRARY_OUTLINED, "这个媒体库是空的", "服务器扫描到影片以后会显示在这里").also { head.addView(it, linear(FILL, top = 80)) }
            view.cards(data.cards) {
                if (first) view.post {
                    if (app.top === this@WallPage && !stage.covered && (chips.hasFocus() || app.currentFocus == null))
                        view.focusCard()
                }
            }
        }
    }

    private companion object { val SORTS = listOf("最近添加", "名称", "上映时间", "评分") }
}

/** 添加 / 编辑服务器 (lib/features/library/server_edit_page.dart). */
internal class ServerFormPage(app: EngineTvActivity, private val id: String?) : TvPage(app) {
    private class LineBoxes(val row: LineBox, val name: Field, val url: Field)

    override val view = lines(bottom = 200)
    private val draft = browser.draft(id)
    private var kind = draft.kind
    private var https = draft.https
    private var proxied = draft.proxied
    private var adult = draft.adult
    private val rows = ArrayList<LineBoxes>()
    private val lineList = LineBox(app, block = true)
    private lateinit var user: Field
    private lateinit var password: Field
    private lateinit var name: Field
    private lateinit var agent: Field
    private lateinit var httpsLine: SwitchLine
    private val ports = app.text(18, Tv.MUTED, lines = 2)
    private val plex = LineBox(app)
    private val error = app.text(22, Tv.BAD, lines = 4)
    private val save = PillButton(app, if (id == null) "连接并登录" else "保存并重新连接", Icon.LOGIN, large = true) { save() }
    private var saving = false
    private var pin: Job? = null
    private val kinds = LineBox(app)

    override fun start() {
        // Paint behind the rows so each remains a direct child for LinesView's D-pad navigation.
        val titleHeight = 69
        val inset = 45 // 44 padding and a 1 px border
        val bottom = view.column.paddingBottom
        view.column.background = android.graphics.drawable.InsetDrawable(
            Tv.round(0xFF25262D.toInt(), 24f, 1, Tv.LINE), Tv.SAFE, Tv.PAGE_TOP + titleHeight + 32, Tv.SAFE, bottom,
        )
        view.column.setPadding(inset, Tv.PAGE_TOP, inset, bottom + inset)
        view.column.addView(app.pageTitle(if (id == null) "添加服务器" else "编辑服务器"),
            linear(FILL, titleHeight, start = Tv.SAFE - inset, end = Tv.SAFE - inset))
        view.add(app.text(20, Tv.TEXT3, value = "服务器类型"), top = 32 + inset)
        for (k in listOf(ServerKind.EMBY, ServerKind.JELLYFIN, ServerKind.PLEX, ServerKind.FNOS)) kinds.addView(kindBox(k), linear(end = 14))
        view.add(kinds, w = WRAP, top = 10)
        view.add(lineList, top = 28)
        for ((n, url) in draft.lines.ifEmpty { listOf("" to "") }) addLine(n, url)
        view.add(LineBox(app).apply {
            gravity = Gravity.CENTER_VERTICAL
            addView(PillButton(app, "添加备用线路", Icon.ADD) { addLine("", "").name.box.requestFocus() })
            addView(ports, linear(0, WRAP, weight = 1f, start = 20))
        }, top = 12)
        httpsLine = SwitchLine(app, "使用 HTTPS", https) { https = it; explain() }
        view.add(single(httpsLine), top = 16)
        user = Field(app, "用户名", draft.username, plain = true)
        password = Field(app, "密码", draft.password, secret = true,
            helper = if (id != null && !browser.hasPassword(id)) "这台服务器没有保存的密码；有密码的话填上再保存" else null)
        view.add(pair(user, password), top = 24)
        view.add(plex, w = WRAP, top = 20)
        name = Field(app, "显示名称（可留空，自动读取服务器名）", draft.name)
        agent = Field(app, "UA（留空使用全局设置；填了登录、浏览、播放都用它）", draft.userAgent, plain = true)
        view.add(pair(name, agent), top = 24)
        view.add(single(SwitchLine(app, "线路走反向代理", proxied, "内网地址（如 192.168.x.x）会自动直连；需要先在「设置 → 接口与网络」填写反向代理地址") { proxied = it }), top = 28)
        view.add(single(SwitchLine(app, "成人内容（R18）", adult, "儿童模式开启时不显示这台服务器") { adult = it }), top = 12)
        error.visibility = View.GONE
        view.add(error, top = 24)
        view.add(LineBox(app).apply {
            gravity = Gravity.CENTER_VERTICAL
            addView(save, linear(end = 32))
            addView(PillButton(app, "取消") { app.pop() })
        }, w = WRAP, top = 32)
        drawPlex(null)
        explain()
    }

    override fun focusFirst(): Boolean = (if (id == null) rows.first().url.box else user.box).requestFocus()

    private fun single(v: View) = LineBox(app).apply { addView(v, linear(0, WRAP, weight = 1f)) }

    private fun pair(a: Field, b: Field) = LineBox(app).apply {
        gravity = Gravity.TOP
        addView(a, linear(0, WRAP, weight = 1f, end = 24))
        addView(b, linear(0, WRAP, weight = 1f))
    }

    private fun kindBox(k: ServerKind) = FocusBox(app, 30f, zoom = 1.05f, ring = false).apply {
        contentDescription = kindName(k)
        val words = app.text(22, value = kindName(k))
        addView(app.row {
            setPadding(32, 0, 32, 0)
            addView(kindLogo(app, k, 30), linear(30, 30, end = 12))
            addView(words)
        }, frame(h = 60))
        val usable = this@ServerFormPage.id == null || k == kind
        alpha = if (usable) 1f else 0.4f
        isFocusable = usable
        isEnabled = usable
        glows = false
        paint = { focused ->
            isSelected = k == kind
            background = when {
                focused -> Tv.round(Tv.WHITE, radius)
                isSelected -> Tv.round(0x33FFFFFF, radius, 2, Tv.WHITE)
                else -> Tv.round(0x0DFFFFFF, radius)
            }
            words.setTextColor(if (focused) Tv.INK else Tv.WHITE)
            words.typeface = if (isSelected) Tv.BOLD else Tv.REGULAR
        }
        onOpen = {
            if (kind != k) {
                kind = k
                pin?.cancel()
                for (i in 0 until kinds.childCount) (kinds.getChildAt(i) as FocusBox).let { it.paint = it.paint }
                drawPlex(null)
                explain()
            }
        }
    }

    private fun addLine(n: String, url: String): LineBoxes {
        val i = rows.size
        val row = LineBox(app).apply { gravity = Gravity.BOTTOM }
        val nameBox = Field(app, if (i == 0) "主线路名称" else "备用线路名称", n, if (i == 0) "主线路" else "线路 ${i + 1}")
        val urlBox = Field(app, if (i == 0) "服务器地址" else "备用线路地址", url, plain = true)
        urlBox.box.addTextChangedListener(object : android.text.TextWatcher {
            override fun beforeTextChanged(s: CharSequence?, a: Int, b: Int, c: Int) = Unit
            override fun onTextChanged(s: CharSequence?, a: Int, b: Int, c: Int) = Unit
            // An address typed with its protocol sets the switch.
            override fun afterTextChanged(s: android.text.Editable?) {
                ServerDraft.schemeIn(s.toString())?.takeIf { it != https }?.let { https = it; httpsLine.on = it; explain() }
            }
        })
        val boxes = LineBoxes(row, nameBox, urlBox)
        row.addView(nameBox, linear(300, end = 20))
        row.addView(urlBox, linear(0, WRAP, weight = 1f))
        if (i > 0) row.addView(CircleButton(app, Icon.CLOSE, "删除这条线路") {
            rows -= boxes
            rows.last().url.box.requestFocus()
            lineList.removeView(row)
        }, linear(68, 68, start = 20))
        rows += boxes
        lineList.addView(row, linear(FILL, top = if (i == 0) 0 else 16))
        explain()
        return boxes
    }

    /** The words that follow what is chosen. */
    private fun explain() {
        if (!::httpsLine.isInitialized) return
        for (r in rows) r.url.box.hint = when (kind) {
            ServerKind.PLEX -> if (https) "plex.example.com:443" else "192.168.1.10:32400"
            ServerKind.FNOS -> if (https) "nas.example.com:5667" else "192.168.1.10:5666"
            else -> if (https) "emby.example.com:8920" else "192.168.1.10:8096"
        }
        ports.text = when (kind) {
            ServerKind.PLEX -> "填 Plex 服务器自己的地址（默认端口 32400）。开了两步验证：密码后面直接接上 6 位验证码；账号留空时密码填 X-Plex-Token"
            ServerKind.FNOS -> "填飞牛 NAS 的地址（默认 HTTP 5666 / HTTPS 5667），和网页端打开飞牛影视的地址一样，不用加 /v"
            else -> "Emby 会自动补 /emby 路径；端口按地址里写的（Emby 默认 HTTP 8096 / HTTPS 8920）"
        }
        httpsLine.note(if (https) "所有线路使用 https://（外网域名、反代通常用这个）" else "所有线路使用 http://（内网地址通常用这个）")
    }

    private fun drawPlex(code: String?) {
        val had = plex.hasFocus()
        plex.removeAllViews()
        plex.forget()
        plex.visibility = if (kind == ServerKind.PLEX) View.VISIBLE else View.GONE
        if (kind != ServerKind.PLEX) return
        plex.gravity = Gravity.CENTER_VERTICAL
        val link = PillButton(app, if (code == null) "用 plex.tv/link 授权登录" else "重新获取授权码", Icon.LINK, onPress = ::authorize)
        plex.addView(link)
        if (code != null) {
            plex.addView(app.text(22, value = "在手机或电脑上打开 plex.tv/link，输入"), linear(start = 28))
            plex.addView(app.text(48, 0xFFE5A00D.toInt(), Tv.BLACK, value = code).apply { letterSpacing = 0.12f }, linear(start = 12))
        }
        if (had) link.requestFocus()
    }

    private fun authorize() {
        pin?.cancel()
        fail(null)
        pin = scope.launch {
            try {
                val now = browser.plexPin()
                drawPlex(now.code)
                repeat(300) {
                    delay(2_000)
                    val token = quietly { browser.plexToken(now) }?.ifEmpty { null } ?: return@repeat
                    drawPlex(null)
                    user.value = ""
                    password.value = token
                    stage.toast("plex.tv 授权成功")
                    if (rows.any { it.url.value.isNotBlank() }) save()
                    return@launch
                }
                drawPlex(null)
            } catch (cancelled: kotlinx.coroutines.CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                drawPlex(null)
                fail(EngineBrowser.describe(failure))
            }
        }
    }

    private fun fail(text: String?) {
        error.text = text.orEmpty()
        error.visibility = if (text == null) View.GONE else View.VISIBLE
    }

    private fun save() {
        if (saving) return
        saving = true
        fail(null)
        save.busy = true
        save.label = "正在连接…"
        scope.launch {
            try {
                if (id != null && browser.draft(id) != draft) throw FormException("服务器配置已变更，请返回后重新编辑")
                val saved = browser.saveServer(ServerDraft(id, kind, name.value, rows.map { it.name.value to it.url.value }, https, user.value, password.value, agent.value, proxied, adult))
                stage.toast("已保存「${nameOf(saved)}」")
                app.reindex(saved.id)
                app.pop()
            } catch (cancelled: kotlinx.coroutines.CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                fail(EngineBrowser.describe(failure))
            }
            saving = false
            save.busy = false
            save.label = if (id == null) "连接并登录" else "保存并重新连接"
        }
    }
}

/** Reads a server into the index in the background; its card says so meanwhile. */
internal fun EngineTvActivity.reindex(id: String) {
    if (!indexing.add(id)) return
    val page = { (root(EngineTvActivity.Tab.LIBRARY) as? LibraryPage)?.draw() }
    page()
    scope.launch {
        try {
            browser.syncAgain(id)
            browser.count(id)
        } catch (cancelled: kotlinx.coroutines.CancellationException) {
            throw cancelled
        } catch (failure: Exception) {
            stage.toast("「${browser.serverName(id)}」的索引没有同步完：${EngineBrowser.describe(failure)}")
        }
        indexing -= id
        page()
    }
}
