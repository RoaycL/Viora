package com.viora.nativeplayer.tv

import android.app.AlertDialog
import android.content.Intent
import android.content.pm.ApplicationInfo
import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Rect
import android.graphics.Typeface
import android.graphics.drawable.GradientDrawable
import android.os.Bundle
import android.text.Editable
import android.text.TextUtils
import android.text.TextWatcher
import android.util.Log
import android.util.TypedValue
import android.view.Gravity
import android.view.KeyEvent
import android.view.View
import android.view.ViewGroup
import android.view.ViewOutlineProvider
import android.view.inputmethod.EditorInfo
import android.widget.EditText
import android.widget.FrameLayout
import android.widget.HorizontalScrollView
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.TextView
import android.widget.Toast
import androidx.activity.ComponentActivity
import androidx.activity.addCallback
import androidx.recyclerview.widget.GridLayoutManager
import androidx.recyclerview.widget.LinearLayoutManager
import androidx.recyclerview.widget.RecyclerView
import java.io.File
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.Job
import kotlinx.coroutines.MainScope
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import uniffi.viora_engine.DownloadEntry
import uniffi.viora_engine.DownloadState
import uniffi.viora_engine.ItemKind
import uniffi.viora_engine.MediaItem
import uniffi.viora_engine.MediaLibrary
import uniffi.viora_engine.MediaSource
import uniffi.viora_engine.PlaybackRequest
import uniffi.viora_engine.ServerKind
import uniffi.viora_engine.ServerRecord
import uniffi.viora_engine.TmdbCard
import uniffi.viora_engine.UserData

/**
 * The media-server side of the TV app in the stable app's look: the top tab bar
 * (lib/ui/nav/top_tab_bar.dart), the home hero and rows (home_hero.dart, rows/cards.dart),
 * the detail page, 资源库, 收藏, 观看记录, 下载, 设置 and 搜索. Everything is laid out on
 * the stable 1920×1080 design canvas and scaled to the screen. The engine does the
 * network and data; playback, sign-in and the settings forms stay in [EngineBrowseActivity].
 */
class EngineTvActivity : ComponentActivity() {
    enum class Page { HOME, LIBRARY, FAVORITES, HISTORY, DOWNLOADS, SETTINGS, SEARCH }

    private val scope = MainScope()
    private lateinit var browser: EngineBrowser
    private lateinit var images: PosterLoader
    private lateinit var canvas: FrameLayout
    private lateinit var pageHost: FrameLayout
    private lateinit var topBar: FrameLayout
    private lateinit var clock: TextView
    private lateinit var searchButton: View
    /** Holds focus while a page is rebuilt, so it never lands on a tab (which would switch pages). */
    private lateinit var sink: View
    private val tabs = LinkedHashMap<Page, TextView>()
    private var page = Page.HOME
    private var pageJob: Job? = null
    private var ready: CompletableDeferred<Boolean> = CompletableDeferred()
    /** Deeper views of the current page (a server, a library); Back rebuilds the one before. */
    private val back = ArrayDeque<() -> Unit>()
    private var detail: View? = null
    private var detailFocus: View? = null
    /** Details opened from a detail (an episode of a series): Back returns to each in turn. */
    private val detailStack = ArrayDeque<Pair<View, View?>>()
    private var heroTimer: Job? = null
    private var pendingTab: Runnable? = null
    private var shotsDir: File? = null

    private val downloadDir: File
        get() = File(getExternalFilesDir(android.os.Environment.DIRECTORY_MOVIES) ?: filesDir, "Viora")

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        browser = EngineBrowser(
            File(filesDir, "engine.sqlite").absolutePath,
            packageManager.getPackageInfo(packageName, 0).versionName ?: "0",
            android.os.Build.MODEL ?: "Android TV",
            KeystoreVault(this),
        )
        // Installed over the stable app (same package): its settings file is in our data folder.
        val imported = runCatching {
            browser.importStableOnce(File(dataDir, "shared_prefs/FlutterSharedPreferences.xml"))
        }.onFailure { Log.w("VioraEngine", "stable import: ${it.javaClass.simpleName}") }.getOrNull()
        Log.i("VioraEngine", "stable import: ${if (imported != null) "done" else "nothing to do"}")
        images = PosterLoader(this, scope, { item, width -> browser.posterRequest(item, width) })
        setContentView(layout())
        imported?.let(::toast)
        page = Page.entries.firstOrNull { it.name == intent.getStringExtra(PAGE) } ?: Page.HOME
        val debuggable = applicationInfo.flags and ApplicationInfo.FLAG_DEBUGGABLE != 0
        shotsDir = intent.getStringExtra(SHOTS)?.takeIf { debuggable }?.let { File(filesDir, "shots").apply { mkdirs() } }
        signIn(intent.getStringExtra(DEMO)?.takeIf { debuggable })
        show(page)
        tabs.getValue(page).post { focusContent() }
        onBackPressedDispatcher.addCallback(this) { goBack() }
        scope.launch {
            while (true) {
                clock.text = SimpleDateFormat("HH:mm", Locale.getDefault()).format(Date())
                delay(30_000)
            }
        }
        shotsDir?.let { scope.launch { walkForShots(it) } }
    }

    override fun onRestart() {
        super.onRestart()
        // Back from sign-in, a settings form or the player: the store may have a new server.
        if (browser.serverId == null) {
            signIn(null)
            if (detail == null) show(page)
        } else if (page == Page.DOWNLOADS || page == Page.HISTORY) {
            show(page)
        }
    }

    override fun onDestroy() {
        scope.cancel()
        browser.close()
        super.onDestroy()
    }

    private fun signIn(demo: String?) {
        ready = CompletableDeferred()
        val done = ready
        scope.launch {
            val ok = try {
                if (demo != null && browser.lastServer() == null) {
                    browser.signIn(ServerKind.JELLYFIN, demo, "demo", "")
                    true
                } else {
                    browser.resume() != null
                }
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                toast(EngineBrowser.describe(failure))
                false
            }
            done.complete(ok)
        }
    }

    // ---- 画布与顶部标签栏 ----

    private fun layout(): View {
        val root = FrameLayout(this).apply { setBackgroundColor(BG) }
        canvas = FrameLayout(this).apply { clipChildren = false }
        root.addView(canvas, FrameLayout.LayoutParams(W, H))
        root.addOnLayoutChangeListener { v, _, _, _, _, _, _, _, _ ->
            val k = v.width / W.toFloat()
            canvas.pivotX = 0f
            canvas.pivotY = 0f
            canvas.scaleX = k
            canvas.scaleY = k
        }
        pageHost = FrameLayout(this).apply { clipChildren = false }
        canvas.addView(pageHost, FrameLayout.LayoutParams(W, H))
        sink = View(this).apply { isFocusable = true }
        canvas.addView(sink, FrameLayout.LayoutParams(1, 1).apply { leftMargin = SAFE_H; topMargin = PAGE_TOP })
        topBar = FrameLayout(this).apply {
            background = GradientDrawable(GradientDrawable.Orientation.TOP_BOTTOM, intArrayOf(0xCC07080B.toInt(), 0x0007080B))
            setPadding(SAFE_H, 36, SAFE_H, 0)
        }
        val logo = ImageView(this).apply {
            setImageResource(R.mipmap.ic_launcher)
            clipToOutline = true
            background = round(0, 10f)
            outlineProvider = ViewOutlineProvider.BACKGROUND
        }
        topBar.addView(logo, FrameLayout.LayoutParams(44, 44, Gravity.START or Gravity.TOP).apply { topMargin = 4 })
        val row = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL }
        for ((i, p) in TABS.withIndex()) {
            val tab = text(30).apply {
                text = label(p)
                gravity = Gravity.CENTER
                setPadding(18, 0, 18, 0)
                isFocusable = true
                isClickable = true
                id = View.generateViewId()
                setOnClickListener { show(p); focusContent() }
                setOnFocusChangeListener { v, focused ->
                    paintTab(p)
                    v.animate().scaleX(if (focused) 1.06f else 1f).scaleY(if (focused) 1.06f else 1f).setDuration(150).start()
                    if (focused) previewTab(p)
                }
            }
            tabs[p] = tab
            row.addView(tab, LinearLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, 56).apply { if (i > 0) marginStart = 8 })
        }
        topBar.addView(row, FrameLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT, Gravity.CENTER_HORIZONTAL or Gravity.TOP))
        clock = text(22, TEXT2).apply {
            gravity = Gravity.CENTER
            setPadding(18, 0, 18, 0)
            background = round(GLASS, 26f)
        }
        val search = ImageView(this).apply {
            setImageResource(android.R.drawable.ic_menu_search)
            setColorFilter(Color.WHITE)
            setPadding(10, 10, 10, 10)
            isFocusable = true
            isClickable = true
            background = round(GLASS, 26f)
            setOnClickListener { show(Page.SEARCH); focusContent() }
            setOnFocusChangeListener { v, focused ->
                v.background = round(if (focused) Color.WHITE else GLASS, 26f)
                (v as ImageView).setColorFilter(if (focused) BG else Color.WHITE)
                if (focused) previewTab(Page.SEARCH)
            }
        }
        searchButton = search
        tabs[Page.SETTINGS]?.nextFocusRightId = View.generateViewId().also { search.id = it }
        val right = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
            addView(clock, LinearLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, 52))
            addView(search, LinearLayout.LayoutParams(52, 52).apply { marginStart = 16 })
        }
        topBar.addView(right, FrameLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, 52, Gravity.END or Gravity.TOP))
        canvas.addView(topBar, FrameLayout.LayoutParams(W, TOP_BAR))
        return root
    }

    private fun label(p: Page) = when (p) {
        Page.HOME -> "首页"
        Page.LIBRARY -> "资源库"
        Page.FAVORITES -> "收藏"
        Page.HISTORY -> "观看记录"
        Page.DOWNLOADS -> "下载"
        Page.SETTINGS -> "设置"
        Page.SEARCH -> "搜索"
    }

    private fun paintTab(p: Page) {
        val tab = tabs[p] ?: return
        val focused = tab.isFocused
        val active = p == page
        tab.background = when {
            focused -> round(Color.WHITE, 28f)
            active -> round(GLASS_STRONG, 28f)
            else -> null
        }
        tab.setTextColor(if (focused) BG else if (active) Color.WHITE else TEXT2)
        tab.typeface = if (active || focused) Typeface.DEFAULT_BOLD else Typeface.DEFAULT
    }

    /** The stable tabs follow focus: resting on a tab shows its page. */
    private fun previewTab(p: Page) {
        pendingTab?.let(topBar::removeCallbacks)
        if (p == page && detail == null) return
        pendingTab = Runnable { if (p != page || detail != null) show(p) }.also { topBar.postDelayed(it, 280) }
    }

    private fun showTopBar(visible: Boolean) {
        topBar.animate().translationY(if (visible) 0f else -TOP_BAR.toFloat()).alpha(if (visible) 1f else 0f).setDuration(150).start()
    }

    // ---- 页面切换与返回 ----

    private fun show(p: Page) {
        closeDetail(restoreFocus = false)
        pageJob?.cancel()
        heroTimer?.cancel()
        back.clear()
        page = p
        TABS.forEach(::paintTab)
        showTopBar(true)
        when (p) {
            Page.HOME -> showHome()
            Page.LIBRARY -> showLibrary()
            Page.FAVORITES -> showItems("收藏", "在详情页按「收藏」，片子会出现在这里。") { browser.favorites() }
            Page.HISTORY -> showItems("观看记录", "看过的片子会出现在这里。", wide = true) { browser.history() }
            Page.DOWNLOADS -> showDownloads()
            Page.SETTINGS -> showSettings()
            Page.SEARCH -> showSearch()
        }
    }

    private fun mount(content: View) {
        val inPage = pageHost.hasFocus() || sink.isFocused
        if (pageHost.hasFocus()) sink.requestFocus()
        pageHost.removeAllViews()
        pageHost.addView(content, FrameLayout.LayoutParams(W, H))
        if (inPage && detail == null) focusContent()
    }

    private fun goDeeper(rebuild: () -> Unit, next: () -> Unit) {
        back.addLast(rebuild)
        next()
    }

    private fun goBack() {
        when {
            detail != null -> closeDetail(restoreFocus = true)
            back.isNotEmpty() -> {
                pageJob?.cancel()
                back.removeLast().invoke()
            }
            !topBar.hasFocus() -> {
                showTopBar(true)
                (tabs[page] ?: searchButton).requestFocus()
            }
            page != Page.HOME -> {
                show(Page.HOME)
                tabs.getValue(Page.HOME).requestFocus()
            }
            else -> finish()
        }
    }

    /** Puts focus on the page's first focusable view once it is laid out. */
    private fun focusContent() {
        pageHost.post {
            val first = firstFocusable(pageHost)
            when {
                first != null -> first.requestFocus()
                // Still loading: stay out of the tab bar until the page has something to focus.
                sink.isFocused -> Unit
                else -> (tabs[page] ?: searchButton).requestFocus()
            }
        }
    }

    private fun firstFocusable(view: View): View? {
        if (view.visibility != View.VISIBLE) return null
        if (view.isFocusable && view !is ViewGroup) return view
        if (view is RecyclerView) return view.getChildAt(0)
        if (view.isFocusable) return view
        if (view is ViewGroup) for (i in 0 until view.childCount) firstFocusable(view.getChildAt(i))?.let { return it }
        return null
    }

    /** A page that waits for the sign-in, then reads; a failure or an empty server says so in the page. */
    private fun load(title: String?, block: suspend () -> Unit) {
        pageJob?.cancel()
        pageJob = scope.launch {
            try {
                if (!ready.await()) {
                    mount(emptyPage(title, "还没有登录媒体服务器", "添加一个 Emby、Jellyfin、Plex 或飞牛影视服务器后，这里会显示它的内容。", "添加服务器") {
                        openBrowse(EngineBrowseActivity.Mode.LIBRARY)
                    })
                    return@launch
                }
                block()
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                mount(emptyPage(title, "读取失败", EngineBrowser.describe(failure), "重试") { show(page); focusContent() })
            }
        }
    }

    // ---- 首页：大图轮播 + 海报行 ----

    private fun showHome() {
        mount(loadingPage(null))
        load(null) {
            val home = browser.homePage()
            val column = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL; clipChildren = false }
            if (home.hero.isNotEmpty()) column.addView(hero(home.hero, home.heroBadge))
            else column.addView(View(this), LinearLayout.LayoutParams(W, PAGE_TOP))
            for ((title, entries) in home.shelves) {
                val wide = title == "继续观看"
                column.addView(row(title, entries.map { tileOf(it, wide) }))
            }
            if (home.people.isNotEmpty()) column.addView(row("热门人物", home.people.map { person ->
                Tile(person.name, person.role, false, person.profilePath?.let { "tmdb|$it|w185" },
                    person.profilePath?.let { p -> { PlaybackRequest(browser.tmdbImage(p, "w185"), emptyList()) } }, shape = PERSON) {
                    goDeeper({ show(Page.HOME) }) { showCards(person.name, "参与的作品") { browser.personCredits(person.id) } }
                }
            }))
            if (home.networks.isNotEmpty()) column.addView(row("播出平台", home.networks.map { network ->
                Tile(network.name, null, false, "tmdb|${network.logoPath}|w300",
                    { PlaybackRequest(browser.tmdbImage(network.logoPath, "w300"), emptyList()) }, shape = BRAND) {
                    goDeeper({ show(Page.HOME) }) { showCards(network.name, "正在播出的剧") { browser.networkTitles(network.id) } }
                }
            }))
            if (home.shelves.isEmpty()) column.addView(text(24, TEXT3).apply {
                text = "这个服务器还没有内容"
                setPadding(SAFE_H, 24, SAFE_H, 0)
            })
            for (note in home.notes) column.addView(text(20, TEXT3).apply {
                text = note
                setPadding(SAFE_H, 12, SAFE_H, 0)
            })
            column.addView(View(this), LinearLayout.LayoutParams(W, 96))
            mount(scrolling(column))
        }
    }

    /** The stable hero: backdrop, badge, title, facts, overview, 播放 / 详情, and the carousel controls. */
    private fun hero(entries: List<EngineBrowser.HomeEntry>, badge: String): View {
        val frame = FrameLayout(this)
        val art = ImageView(this).apply { scaleType = ImageView.ScaleType.CENTER_CROP }
        frame.addView(art, FrameLayout.LayoutParams(W, HERO_H))
        frame.addView(View(this).apply {
            background = GradientDrawable(GradientDrawable.Orientation.LEFT_RIGHT, intArrayOf(0xF207080B.toInt(), 0x9907080B.toInt(), 0x0007080B))
        }, FrameLayout.LayoutParams(1300, HERO_H))
        frame.addView(View(this).apply {
            background = GradientDrawable(GradientDrawable.Orientation.TOP_BOTTOM, intArrayOf(0x0007080B, BG))
        }, FrameLayout.LayoutParams(W, 360, Gravity.BOTTOM))
        val info = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL; clipChildren = false }
        frame.addView(info, FrameLayout.LayoutParams(1100, ViewGroup.LayoutParams.WRAP_CONTENT, Gravity.BOTTOM or Gravity.START).apply {
            leftMargin = SAFE_H
            bottomMargin = 56
        })
        val counter = text(20, TEXT2).apply { gravity = Gravity.CENTER }
        var index = 0
        lateinit var render: () -> Unit
        val controls = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
            if (entries.size > 1) {
                addView(circle("‹") { index = (index + entries.size - 1) % entries.size; render() }, LinearLayout.LayoutParams(64, 64))
                addView(counter, LinearLayout.LayoutParams(184, ViewGroup.LayoutParams.WRAP_CONTENT).apply { marginStart = 16; marginEnd = 16 })
                addView(circle("›") { index = (index + 1) % entries.size; render() }, LinearLayout.LayoutParams(64, 64))
            }
        }
        frame.addView(controls, FrameLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT, Gravity.BOTTOM or Gravity.END).apply {
            rightMargin = SAFE_H
            bottomMargin = 60
        })
        render = {
            val entry = entries[index]
            val oldButtons = info.getChildAt(info.childCount - 1) as? ViewGroup
            val focusedSlot = oldButtons?.let { b -> (0 until b.childCount).indexOfFirst { b.getChildAt(it).isFocused } } ?: -1
            info.removeAllViews()
            counter.text = "${index + 1} / ${entries.size}"
            val (title, facts, overview, kind, onServer) = heroFacts(entry)
            info.addView(LinearLayout(this).apply {
                orientation = LinearLayout.HORIZONTAL
                gravity = Gravity.CENTER_VERTICAL
                addView(text(20).apply {
                    text = badge
                    letterSpacing = 0.05f
                    setPadding(12, 4, 12, 4)
                    background = round(0x24FFFFFF, 6f)
                })
                addView(text(20, 0xB8FFFFFF.toInt()).apply {
                    text = listOfNotNull(kind, onServer).joinToString(" · ")
                    letterSpacing = 0.1f
                }, LinearLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT).apply { marginStart = 12 })
            })
            info.addView(text(if (title.length > 8) 72 else 100, bold = true, lines = 2).apply {
                text = title
                setShadowLayer(40f, 0f, 6f, 0x73000000)
            }, LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT).apply { topMargin = 18 })
            if (facts.isNotEmpty()) info.addView(text(24, TEXT2).apply { text = facts }, margins(top = 18))
            if (overview.isNotEmpty()) info.addView(text(24, TEXT2, lines = 3).apply {
                text = overview
                setLineSpacing(0f, 1.4f)
            }, LinearLayout.LayoutParams(960, ViewGroup.LayoutParams.WRAP_CONTENT).apply { topMargin = 18 })
            val buttons = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL; clipChildren = false }
            val playable = heroPlayable(entry)
            if (playable != null) buttons.addView(pill(resumeLabel(playable), primary = true) { play(playable) })
            buttons.addView(pill("详情") { openEntry(entry) }, margins(start = if (playable != null) 20 else 0))
            info.addView(buttons, margins(top = 32))
            if (focusedSlot >= 0) buttons.getChildAt(focusedSlot.coerceAtMost(buttons.childCount - 1)).requestFocus()
            val artId = artIdentity(entry)
            art.setImageBitmap(artId?.let { images.cached(it, W) })
            if (art.drawable == null && artId != null) images.load(artId, W, HERO_H, artSource(entry, W)) { bitmap ->
                if (entries[index] === entry) art.setImageBitmap(bitmap)
            }
            // Load the next backdrop now, so the carousel never shows an empty frame.
            val next = entries[(index + 1) % entries.size]
            artIdentity(next)?.let { id -> if (images.cached(id, W) == null) images.load(id, W, HERO_H, artSource(next, W)) { } }
        }
        render()
        if (entries.size > 1) heroTimer = scope.launch {
            while (true) {
                delay(8_000)
                // The stable hero holds still while its buttons have focus.
                if (!frame.hasFocus() && detail == null) {
                    index = (index + 1) % entries.size
                    render()
                }
            }
        }
        return frame
    }

    private data class HeroFacts(val title: String, val facts: String, val overview: String, val kind: String, val onServer: String?)

    private fun heroFacts(entry: EngineBrowser.HomeEntry): HeroFacts = when (entry) {
        is EngineBrowser.HomeEntry.Card -> {
            val c = entry.card
            HeroFacts(
                c.title,
                listOfNotNull(c.year?.toString(), c.genres.take(3).joinToString(" / ").ifEmpty { null }, c.rating?.takeIf { it > 0 }?.let { "★ %.1f".format(it) })
                    .joinToString("  •  "),
                c.overview,
                if (c.isTv) "剧集" else "电影",
                if (entry.onServer != null) "媒体库已有" else "媒体库暂无",
            )
        }
        is EngineBrowser.HomeEntry.Item -> {
            val i = entry.item
            HeroFacts(
                i.seriesName ?: i.name,
                listOfNotNull(i.year?.toString(), i.genres.take(3).joinToString(" / ").ifEmpty { null }, i.communityRating?.takeIf { it > 0 }?.let { "★ %.1f".format(it) })
                    .joinToString("  •  "),
                i.overview.orEmpty(),
                kindLabel(i.kind),
                null,
            )
        }
        is EngineBrowser.HomeEntry.Header -> HeroFacts(entry.text, "", "", "", null)
    }

    private fun heroPlayable(entry: EngineBrowser.HomeEntry): MediaItem? {
        val item = when (entry) {
            is EngineBrowser.HomeEntry.Item -> entry.item
            is EngineBrowser.HomeEntry.Card -> entry.onServer
            else -> null
        } ?: return null
        return item.takeIf { it.kind == ItemKind.MOVIE || it.kind == ItemKind.EPISODE }
    }

    private fun artIdentity(entry: EngineBrowser.HomeEntry): String? = when (entry) {
        is EngineBrowser.HomeEntry.Card -> entry.card.backdropPath?.let { "tmdb|$it" }
        is EngineBrowser.HomeEntry.Item -> entry.item.backdropImageTag?.let { "${entry.item.id}|backdrop|$it" }
        else -> null
    }

    private fun artSource(entry: EngineBrowser.HomeEntry, width: Int): suspend () -> PlaybackRequest? = {
        when (entry) {
            is EngineBrowser.HomeEntry.Card -> entry.card.backdropPath?.let { PlaybackRequest(browser.tmdbImage(it, "w1280"), emptyList()) }
            is EngineBrowser.HomeEntry.Item -> browser.backdropRequest(entry.item, width)
            else -> null
        }
    }

    private fun openEntry(entry: EngineBrowser.HomeEntry) {
        when (entry) {
            is EngineBrowser.HomeEntry.Item -> openDetail(entry.item)
            is EngineBrowser.HomeEntry.Card -> entry.onServer?.let(::openDetail) ?: openCardDetail(entry.card)
            else -> Unit
        }
    }

    // ---- 卡片与行（rows/cards.dart：海报 220×330，横卡 400×225，间距 24）----

    private class Tile(
        val title: String,
        val subtitle: String?,
        val wide: Boolean,
        val identity: String?,
        val source: (suspend () -> PlaybackRequest?)?,
        val progress: Float? = null,
        /** False where the picture already names it (a library's own image). */
        val label: Boolean = true,
        /** [POSTER], [WIDE], [PERSON] (round 160) or [BRAND] (300×170 logo on light grey). */
        val shape: Int = if (wide) WIDE else POSTER,
        val onLongClick: (() -> Unit)? = null,
        val onClick: () -> Unit,
    )

    private fun tileOf(entry: EngineBrowser.HomeEntry, wide: Boolean): Tile = when (entry) {
        is EngineBrowser.HomeEntry.Item -> itemTile(entry.item, wide)
        is EngineBrowser.HomeEntry.Card -> {
            val c = entry.card
            val path = if (wide) c.backdropPath else c.posterPath
            Tile(
                c.title,
                listOfNotNull(c.year?.toString(), if (entry.onServer != null) "媒体库已有" else null).joinToString(" · "),
                wide,
                path?.let { "tmdb|$it|${if (wide) "w780" else "w342"}" },
                path?.let { p -> { PlaybackRequest(browser.tmdbImage(p, if (wide) "w780" else "w342"), emptyList()) } },
            ) { openEntry(entry) }
        }
        is EngineBrowser.HomeEntry.Header -> Tile(entry.text, null, wide, null, null) { }
    }

    private fun itemTile(item: MediaItem, wide: Boolean): Tile {
        val runtime = item.runtimeMs ?: 0L
        val position = item.userData?.positionMs ?: 0L
        val progress = if (runtime > 0 && position > 0) (position.toFloat() / runtime).coerceIn(0f, 1f) else null
        val title = if (item.kind == ItemKind.EPISODE && item.seriesName != null) item.seriesName!! else item.name
        val subtitle = when {
            item.kind == ItemKind.EPISODE -> listOfNotNull(
                if (item.seasonNumber != null && item.episodeNumber != null) "S${item.seasonNumber}E${item.episodeNumber}" else null,
                item.name.takeIf { item.seriesName != null },
            ).joinToString(" · ")
            else -> listOfNotNull(item.year?.toString(), browser.serverOf(item)?.let { "在「${browser.serverName(it)}」" }).joinToString(" · ")
        }
        val useBackdrop = wide && !item.backdropImageTag.isNullOrEmpty()
        val identity = when {
            useBackdrop -> "${item.id}|backdrop|${item.backdropImageTag}"
            !item.primaryImageTag.isNullOrEmpty() -> "${item.id}|${item.primaryImageTag}"
            else -> null
        }
        val width = if (wide) 400 else 220
        return Tile(
            title, subtitle.ifEmpty { null }, wide, identity,
            if (useBackdrop) ({ browser.backdropRequest(item, width) }) else ({ browser.posterRequest(item, width) }),
            progress,
        ) { openDetail(item) }
    }

    private inner class TileHolder(
        val root: LinearLayout,
        val frame: FrameLayout,
        val image: ImageView,
        val placeholder: TextView,
        val title: TextView,
        val subtitle: TextView,
        val fill: View,
        val track: View,
        val shape: Int,
    ) : RecyclerView.ViewHolder(root) {
        var job: Job? = null
        var tile: Tile? = null

        fun bind(t: Tile) {
            tile = t
            title.text = t.title
            title.visibility = if (shape == BRAND) View.GONE else if (t.label) View.VISIBLE else View.INVISIBLE
            subtitle.text = t.subtitle.orEmpty()
            subtitle.visibility = if (t.subtitle.isNullOrEmpty() || shape == BRAND) View.GONE else View.VISIBLE
            placeholder.text = t.title
            val (w, h) = size(shape)
            track.visibility = if (t.progress != null) View.VISIBLE else View.GONE
            fill.visibility = track.visibility
            fill.layoutParams = (fill.layoutParams as FrameLayout.LayoutParams).apply { width = ((w - 24) * (t.progress ?: 0f)).toInt() }
            job?.cancel()
            val cached = t.identity?.let { images.cached(it, w) }
            image.setImageBitmap(cached)
            placeholder.visibility = if (cached == null) View.VISIBLE else View.GONE
            if (cached == null && t.identity != null && t.source != null) {
                job = images.load(t.identity, w, h, t.source) { bitmap ->
                    if (tile === t && bitmap != null) {
                        image.setImageBitmap(bitmap)
                        placeholder.visibility = View.GONE
                    }
                }
            }
        }
    }

    private fun size(shape: Int) = when (shape) {
        WIDE -> 400 to 225
        PERSON -> 160 to 160
        BRAND -> 300 to 170
        else -> 220 to 330
    }

    private fun cardView(shape: Int): TileHolder {
        val (w, h) = size(shape)
        val radius = if (shape == PERSON) 80f else 16f
        val image = ImageView(this).apply {
            scaleType = if (shape == BRAND) ImageView.ScaleType.FIT_CENTER else ImageView.ScaleType.CENTER_CROP
            if (shape == BRAND) setPadding(40, 30, 40, 30)
        }
        val placeholder = text(24, TEXT3, lines = 3).apply {
            gravity = Gravity.CENTER
            setPadding(16, 16, 16, 16)
        }
        val track = View(this).apply { background = round(0x33FFFFFF, 2f) }
        val fill = View(this).apply { background = round(Color.WHITE, 2f) }
        val frame = FrameLayout(this).apply {
            background = round(if (shape == BRAND) 0xFFF2F2F5.toInt() else 0xFF1F2433.toInt(), radius)
            clipToOutline = true
            outlineProvider = ViewOutlineProvider.BACKGROUND
            addView(placeholder, FrameLayout.LayoutParams(w, h))
            addView(image, FrameLayout.LayoutParams(w, h))
            addView(track, FrameLayout.LayoutParams(w - 24, 4, Gravity.BOTTOM or Gravity.START).apply { leftMargin = 12; bottomMargin = 12 })
            addView(fill, FrameLayout.LayoutParams(0, 4, Gravity.BOTTOM or Gravity.START).apply { leftMargin = 12; bottomMargin = 12 })
        }
        val title = text(if (shape == PERSON) 20 else 22, 0xE0FFFFFF.toInt()).apply { if (shape == PERSON) gravity = Gravity.CENTER_HORIZONTAL }
        val subtitle = text(if (shape == PERSON) 16 else 18, TEXT3).apply { if (shape == PERSON) gravity = Gravity.CENTER_HORIZONTAL }
        val root = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            isFocusable = true
            isClickable = true
            clipChildren = false
            addView(frame, LinearLayout.LayoutParams(w, h))
            addView(title, LinearLayout.LayoutParams(w, ViewGroup.LayoutParams.WRAP_CONTENT).apply { topMargin = 12 })
            addView(subtitle, LinearLayout.LayoutParams(w, ViewGroup.LayoutParams.WRAP_CONTENT).apply { topMargin = 4 })
        }
        root.layoutParams = RecyclerView.LayoutParams(w, h + if (shape == BRAND) 0 else 12 + 64)
        val holder = TileHolder(root, frame, image, placeholder, title, subtitle, fill, track, shape)
        root.setOnFocusChangeListener { _, focused ->
            frame.pivotX = w / 2f
            frame.pivotY = h / 2f
            frame.animate().scaleX(if (focused) 1.08f else 1f).scaleY(if (focused) 1.08f else 1f).setDuration(150).withLayer().start()
            frame.foreground = if (focused) round(0, radius, stroke = 4, strokeColor = Color.WHITE) else null
            frame.elevation = if (focused) 12f else 0f
            title.setTextColor(if (focused) Color.WHITE else 0xE0FFFFFF.toInt())
            title.typeface = if (focused) Typeface.DEFAULT_BOLD else Typeface.DEFAULT
        }
        root.setOnClickListener { holder.tile?.onClick?.invoke() }
        root.setOnLongClickListener { holder.tile?.onLongClick?.invoke(); holder.tile?.onLongClick != null }
        return holder
    }

    private inner class Tiles(var list: List<Tile>) : RecyclerView.Adapter<TileHolder>() {
        override fun getItemCount() = list.size
        override fun getItemViewType(position: Int) = list[position].shape
        override fun onCreateViewHolder(parent: ViewGroup, viewType: Int) = cardView(viewType)
        override fun onBindViewHolder(holder: TileHolder, position: Int) = holder.bind(list[position])
        override fun onViewRecycled(holder: TileHolder) {
            holder.job?.cancel()
            holder.job = null
            holder.tile = null
            holder.image.setImageDrawable(null)
        }
    }

    private fun gaps(horizontal: Int, vertical: Int) = object : RecyclerView.ItemDecoration() {
        override fun getItemOffsets(outRect: Rect, view: View, parent: RecyclerView, state: RecyclerView.State) {
            outRect.set(0, 0, horizontal, vertical)
        }
    }

    /** One stable row: its title, then a horizontal list with room for the focus scale. */
    private fun row(title: String, tiles: List<Tile>): View {
        val shape = tiles.firstOrNull()?.shape ?: POSTER
        val h = size(shape).second + if (shape == BRAND) 0 else 12 + 64
        val list = RecyclerView(this).apply {
            layoutManager = LinearLayoutManager(this@EngineTvActivity, RecyclerView.HORIZONTAL, false)
            adapter = Tiles(tiles)
            itemAnimator = null
            clipToPadding = false
            clipChildren = false
            setPadding(SAFE_H, BLEED, SAFE_H, BLEED)
            addItemDecoration(gaps(24, 0))
            descendantFocusability = ViewGroup.FOCUS_AFTER_DESCENDANTS
            addOnScrollListener(object : RecyclerView.OnScrollListener() {
                override fun onScrollStateChanged(recyclerView: RecyclerView, newState: Int) {
                    images.idle.value = newState != RecyclerView.SCROLL_STATE_SETTLING
                }
            })
        }
        return LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            clipChildren = false
            addView(text(28, 0xEBFFFFFF.toInt(), bold = true).apply {
                text = title
                setPadding(SAFE_H, 0, SAFE_H, 0)
            })
            addView(list, LinearLayout.LayoutParams(W, h + BLEED * 2).apply { topMargin = 4 })
            setPadding(0, 24, 0, 0)
        }
    }

    /** A titled page of cards that scrolls inside itself (library, 收藏, 观看记录, 搜索 results). */
    private fun grid(tiles: List<Tile>, wide: Boolean): RecyclerView {
        val columns = if (wide) 4 else 7
        return RecyclerView(this).apply {
            layoutManager = GridLayoutManager(this@EngineTvActivity, columns)
            adapter = Tiles(tiles)
            itemAnimator = null
            clipToPadding = false
            clipChildren = false
            setPadding(SAFE_H, BLEED, 0, 96)
            addItemDecoration(gaps(if (wide) 24 else 24, 24))
            descendantFocusability = ViewGroup.FOCUS_AFTER_DESCENDANTS
            setItemViewCacheSize(columns * 3)
            addOnScrollListener(object : RecyclerView.OnScrollListener() {
                override fun onScrollStateChanged(recyclerView: RecyclerView, newState: Int) {
                    images.idle.value = newState != RecyclerView.SCROLL_STATE_SETTLING
                }
                override fun onScrolled(recyclerView: RecyclerView, dx: Int, dy: Int) {
                    showTopBar(!recyclerView.canScrollVertically(-1))
                }
            })
        }
    }

    private fun scrolling(content: View): ScrollView = ScrollView(this).apply {
        isVerticalScrollBarEnabled = false
        isSmoothScrollingEnabled = true
        clipChildren = false
        addView(content)
        setOnScrollChangeListener { _, _, y, _, _ -> showTopBar(y < 40) }
    }

    private fun heading(title: String, subtitle: String? = null): LinearLayout = LinearLayout(this).apply {
        orientation = LinearLayout.VERTICAL
        clipChildren = false
        clipToPadding = false
        setPadding(SAFE_H, PAGE_TOP, 0, 0)
        addView(text(48, bold = true).apply { text = title; letterSpacing = 0.04f })
        if (!subtitle.isNullOrEmpty()) addView(text(22, TEXT3).apply { text = subtitle }, margins(top = 10))
    }

    private fun gridPage(title: String, subtitle: String?, tiles: List<Tile>, wide: Boolean, extra: View? = null, empty: String? = null): View {
        val column = heading(title, subtitle)
        if (extra != null) column.addView(extra, margins(top = 24))
        val body = if (tiles.isEmpty()) text(24, TEXT3, lines = 3).apply {
            text = empty ?: "这里还没有内容"
            setPadding(0, 48, 0, 0)
        } else grid(tiles, wide).also { it.setPadding(0, BLEED, 0, 96) }
        column.addView(body, LinearLayout.LayoutParams(gridWidth(wide), 0, 1f).apply { topMargin = 12 })
        return column
    }

    /** Columns × (card + gap): 7 posters or 4 wide cards across the 1728 between the safe edges. */
    private fun gridWidth(wide: Boolean) = if (wide) 4 * (400 + 24) else 7 * (220 + 24)

    private fun loadingPage(title: String?): View = (if (title != null) heading(title) else LinearLayout(this).apply {
        orientation = LinearLayout.VERTICAL
        setPadding(SAFE_H, PAGE_TOP, SAFE_H, 0)
    }).apply {
        addView(text(24, TEXT3).apply { text = "正在读取…" }, margins(top = 32))
    }

    private fun emptyPage(title: String?, headline: String, detail: String, action: String?, onAction: () -> Unit): View =
        (if (title != null) heading(title) else LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(SAFE_H, PAGE_TOP, SAFE_H, 0)
        }).apply {
            addView(text(36, bold = true).apply { text = headline }, margins(top = 48))
            if (title == null) setPadding(SAFE_H, PAGE_TOP, SAFE_H, 0)
            addView(text(24, TEXT3, lines = 4).apply { text = detail }, LinearLayout.LayoutParams(1100, ViewGroup.LayoutParams.WRAP_CONTENT).apply { topMargin = 16 })
            if (action != null) addView(pill(action, primary = true, onClick = onAction), margins(top = 36))
        }

    /** TMDB titles (a person's work, a network's shows); the ones on this server open their detail. */
    private fun showCards(title: String, subtitle: String, read: suspend () -> List<EngineBrowser.HomeEntry>) {
        showTopBar(true)
        mount(loadingPage(title))
        load(title) {
            val entries = read()
            mount(gridPage(title, subtitle, entries.map { tileOf(it, false) }, false, empty = "TMDB 上没有找到"))
        }
    }

    // ---- 收藏、观看记录 ----

    private fun showItems(title: String, empty: String, wide: Boolean = false, read: suspend () -> List<MediaItem>) {
        mount(loadingPage(title))
        load(title) {
            val items = read()
            val subtitle = if (page == Page.HISTORY) {
                val resuming = items.count { (it.userData?.positionMs ?: 0L) > 0 }
                "继续观看 $resuming · 最近看过 ${items.size - resuming}"
            } else if (items.isEmpty()) null else "${items.size} 部"
            mount(gridPage(title, subtitle, items.map { itemTile(it, wide) }, wide, empty = empty))
        }
    }

    // ---- 资源库：服务器 → 媒体库 → 海报墙 ----

    private fun showLibrary() {
        val servers = browser.servers()
        val column = heading("资源库", if (servers.isEmpty()) null else "${servers.size} 台服务器")
        val cards = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            clipChildren = false
            setPadding(BLEED, BLEED, SAFE_H, BLEED)
        }
        for (record in servers) cards.addView(serverCard(record), LinearLayout.LayoutParams(384, 220).apply { marginEnd = 24 })
        cards.addView(addCard(), LinearLayout.LayoutParams(384, 220))
        column.addView(HorizontalScrollView(this).apply {
            isHorizontalScrollBarEnabled = false
            clipChildren = false
            clipToPadding = false
            addView(cards)
        }, margins(top = 24).apply { marginStart = -BLEED })
        column.addView(text(20, TEXT3).apply { text = "确定：打开服务器　·　长按：线路、编辑、删除" }, margins(top = 24))
        mount(column)
    }

    private fun serverCard(record: ServerRecord): View {
        val current = record.id == browser.serverId
        val card = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(28, 24, 28, 24)
            isFocusable = true
            isClickable = true
        }
        card.addView(LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
            addView(text(16, TEXT2).apply {
                text = kindName(record.kind)
                setPadding(10, 2, 10, 2)
                background = round(GLASS_STRONG, 6f)
            })
            record.lastAccessMs?.let { at ->
                addView(text(16, TEXT3).apply { text = "上次 " + SimpleDateFormat("M月d日", Locale.CHINA).format(Date(at)) }, margins(start = 12))
            }
            addView(View(this@EngineTvActivity), LinearLayout.LayoutParams(0, 1, 1f))
            if (current) addView(View(this@EngineTvActivity).apply { background = round(OK, 6f) }, LinearLayout.LayoutParams(12, 12))
        })
        card.addView(text(30, bold = true).apply { text = record.name.ifEmpty { record.username } }, margins(top = 18))
        card.addView(text(18, TEXT3).apply { text = record.note?.takeIf { it.isNotBlank() } ?: record.username }, margins(top = 6))
        card.addView(View(this), LinearLayout.LayoutParams(1, 0, 1f))
        val counts = listOfNotNull(record.movieCount?.takeIf { it > 0 }?.let { "电影 $it" }, record.seriesCount?.takeIf { it > 0 }?.let { "剧集 $it" })
        card.addView(text(18, TEXT2).apply { text = counts.joinToString(" · ").ifEmpty { if (current) "当前服务器" else "" } })
        glassFocus(card, 16f)
        card.setOnClickListener { goDeeper({ showLibrary(); focusContent() }) { openServer(record) } }
        card.setOnLongClickListener { openBrowse(EngineBrowseActivity.Mode.LIBRARY); true }
        return card
    }

    private fun addCard(): View = text(28, TEXT2).apply {
        text = "＋ 添加服务器"
        gravity = Gravity.CENTER
        isFocusable = true
        isClickable = true
        glassFocus(this, 16f, dashed = true)
        setOnClickListener { openBrowse(EngineBrowseActivity.Mode.LIBRARY) }
    }

    private fun openServer(record: ServerRecord) {
        val name = record.name.ifEmpty { record.username }
        mount(loadingPage(name))
        load(name) {
            val libraries = browser.openServer(record.id) ?: run {
                mount(emptyPage(name, "需要重新登录", "这个服务器没有保存的登录信息。", "去登录") { openBrowse(EngineBrowseActivity.Mode.LIBRARY) })
                return@load
            }
            val column = heading(name, "${libraries.size} 个媒体库")
            column.setPadding(0, PAGE_TOP, 0, 0)
            (column.getChildAt(0) as TextView).setPadding(SAFE_H, 0, 0, 0)
            (column.getChildAt(1) as? TextView)?.setPadding(SAFE_H, 0, 0, 0)
            val resume = runCatching { browser.latestResume() }.getOrDefault(emptyList())
            if (resume.isNotEmpty()) column.addView(row("继续观看", resume.map { itemTile(it, true) }))
            if (libraries.isNotEmpty()) column.addView(row("媒体库", libraries.map { libraryTile(it, record) }))
            mount(scrolling(column))
            focusContent()
            for (library in libraries.take(8)) {
                val latest = runCatching { browser.latest(library.id, 20) }.getOrDefault(emptyList())
                if (latest.isNotEmpty()) column.addView(row("最新 · ${library.name}", latest.map { itemTile(it, false) }))
            }
            column.addView(View(this), LinearLayout.LayoutParams(W, 96))
        }
    }

    private fun libraryTile(library: MediaLibrary, record: ServerRecord): Tile = Tile(
        library.name, null, true,
        library.primaryImageTag?.let { "library|${library.id}|$it" },
        { browser.libraryImageRequest(library, 400) },
        label = library.primaryImageTag.isNullOrEmpty(),
    ) { goDeeper({ openServer(record) }) { openLibrary(library) } }

    private fun openLibrary(library: MediaLibrary, sort: Int = 0) {
        mount(loadingPage(library.name))
        load(library.name) {
            val items = browser.items(library.id)
            showLibraryGrid(library, items, sort)
            focusContent()
        }
    }

    private fun showLibraryGrid(library: MediaLibrary, items: List<MediaItem>, sort: Int) {
        val sorted = when (sort) {
            1 -> items.sortedBy { it.name.lowercase(Locale.ROOT) }
            2 -> items.sortedByDescending { it.year ?: 0 }
            3 -> items.sortedByDescending { it.communityRating ?: 0.0 }
            else -> items.sortedByDescending { it.addedMs ?: 0L }
        }
        val chips = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL; clipChildren = false }
        for ((i, name) in listOf("最近添加", "名称", "年份", "评分").withIndex()) {
            chips.addView(pill(name, primary = i == sort, height = 56, size = 22) {
                showLibraryGrid(library, items, i)
                focusContent()
            }, margins(start = if (i > 0) 16 else 0))
        }
        mount(gridPage(library.name, "${items.size} 部", sorted.map { itemTile(it, false) }, false, chips))
    }

    // ---- 搜索 ----

    private fun showSearch() {
        val column = heading("搜索")
        val box = EditText(this).apply {
            hint = "片名、拼音或首字母"
            setTextSize(TypedValue.COMPLEX_UNIT_PX, 28f)
            setTextColor(Color.WHITE)
            setHintTextColor(TEXT3)
            isSingleLine = true
            imeOptions = EditorInfo.IME_ACTION_SEARCH or EditorInfo.IME_FLAG_NO_EXTRACT_UI
            setPadding(32, 0, 32, 0)
            background = round(GLASS, 32f)
            setOnFocusChangeListener { v, focused -> v.background = round(GLASS, 32f, stroke = if (focused) 3 else 0, strokeColor = Color.WHITE) }
        }
        val results = FrameLayout(this)
        column.addView(box, LinearLayout.LayoutParams(960, 64).apply { topMargin = 28 })
        column.addView(results, LinearLayout.LayoutParams(gridWidth(false), 0, 1f).apply { topMargin = 12 })
        var pending: Job? = null
        fun run(query: String) {
            pending?.cancel()
            if (query.isBlank()) {
                results.removeAllViews()
                return
            }
            pending = scope.launch {
                delay(400)
                if (!ready.await()) return@launch
                results.removeAllViews()
                results.addView(text(22, TEXT3).apply { text = "正在搜索…"; setPadding(0, 24, 0, 0) })
                val found = try { browser.search(query.trim()) } catch (cancelled: CancellationException) { throw cancelled } catch (failure: Exception) {
                    results.removeAllViews()
                    results.addView(text(22, TEXT3).apply { text = EngineBrowser.describe(failure); setPadding(0, 24, 0, 0) })
                    return@launch
                }
                results.removeAllViews()
                val missed = browser.searchMissed.takeIf { it.isNotEmpty() }?.let { "　·　没连上：${it.joinToString("、")}" }.orEmpty()
                val inner = LinearLayout(this@EngineTvActivity).apply { orientation = LinearLayout.VERTICAL }
                inner.addView(text(22, TEXT3).apply { text = if (found.isEmpty()) "没有找到「$query」$missed" else "${found.size} 个结果$missed"; setPadding(0, 12, 0, 0) })
                if (found.isNotEmpty()) inner.addView(grid(found.map { itemTile(it, false) }, false).also { it.setPadding(0, BLEED, 0, 96) },
                    LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, 0, 1f))
                results.addView(inner, FrameLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT))
            }
        }
        box.addTextChangedListener(object : TextWatcher {
            override fun beforeTextChanged(s: CharSequence?, start: Int, count: Int, after: Int) = Unit
            override fun onTextChanged(s: CharSequence?, start: Int, before: Int, count: Int) = Unit
            override fun afterTextChanged(s: Editable?) = run(s?.toString().orEmpty())
        })
        box.setOnEditorActionListener { _, _, _ -> run(box.text.toString()); true }
        searchBox = box
        mount(column)
    }

    private var searchBox: EditText? = null

    // ---- 下载 ----

    private var downloadsListening = false

    private fun showDownloads() {
        val column = heading("下载")
        val entries = try {
            val downloads = browser.downloads(downloadDir)
            if (!downloadsListening) {
                downloadsListening = true
                downloads.setListener(object : uniffi.viora_engine.DownloadListener {
                    override fun changed() {
                        runOnUiThread { if (page == Page.DOWNLOADS && detail == null && !isDestroyed) refreshDownloads() }
                    }
                })
            }
            downloads.entries()
        } catch (failure: Exception) {
            column.addView(text(24, TEXT3).apply { text = EngineBrowser.describe(failure) }, margins(top = 32))
            mount(column)
            return
        }
        if (entries.isEmpty()) {
            column.addView(text(36, bold = true).apply { text = "还没有下载" }, margins(top = 48))
            column.addView(text(24, TEXT3).apply { text = "下载好的电影和剧集会列在这里，播放不走网络。在详情页点「下载」。" }, margins(top = 16))
            mount(column)
            return
        }
        column.addView(text(22, TEXT3).apply { text = "确定：播放下载好的，或暂停 / 继续　·　长按：删除" }, margins(top = 10))
        val list = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL; setPadding(0, BLEED, 0, 96) }
        for (entry in entries) list.addView(downloadRow(entry), LinearLayout.LayoutParams(W - SAFE_H * 2, 168).apply { bottomMargin = 16 })
        column.addView(ScrollView(this).apply { isVerticalScrollBarEnabled = false; clipChildren = false; addView(list) },
            LinearLayout.LayoutParams(W - SAFE_H * 2, 0, 1f).apply { topMargin = 12 })
        mount(column)
    }

    private fun refreshDownloads() {
        val focused = (pageHost.findFocus()?.tag as? String)
        showDownloads()
        val target = focused?.let { id -> pageHost.findViewWithTag<View>(id) }
        (target ?: if (focused != null) firstFocusable(pageHost) else null)?.requestFocus()
    }

    private fun downloadRow(entry: DownloadEntry): View {
        val row = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
            setPadding(24, 24, 24, 24)
            isFocusable = true
            isClickable = true
            tag = entry.id
        }
        val poster = ImageView(this).apply {
            scaleType = ImageView.ScaleType.CENTER_CROP
            background = round(0xFF1F2433.toInt(), 10f)
            clipToOutline = true
            outlineProvider = ViewOutlineProvider.BACKGROUND
        }
        row.addView(poster, LinearLayout.LayoutParams(80, 120))
        val item = entry.item
        val id = "${item.id}|${item.primaryImageTag}"
        val cached = images.cached(id, 80)
        if (cached != null) poster.setImageBitmap(cached) else images.load(item, 80, 120) { bitmap -> poster.setImageBitmap(bitmap) }
        val texts = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL }
        texts.addView(text(26, bold = true).apply { text = EngineBrowser.caption(item) })
        texts.addView(text(20, TEXT3).apply { text = browser.downloadCaption(entry) }, margins(top = 8))
        row.addView(texts, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f).apply { marginStart = 24 })
        glassFocus(row, 16f)
        row.setOnClickListener {
            val downloads = browser.downloads(downloadDir)
            when (entry.state) {
                DownloadState.DONE -> startActivity(browseIntent(EngineBrowseActivity.Mode.PLAY).putExtra(EngineBrowseActivity.DOWNLOAD_ID, entry.id))
                DownloadState.QUEUED, DownloadState.DOWNLOADING -> downloads.pause(entry.id)
                else -> scope.launch {
                    try { browser.resumeDownload(entry, downloadDir) } catch (cancelled: CancellationException) { throw cancelled } catch (failure: Exception) {
                        toast(EngineBrowser.describe(failure))
                    }
                }
            }
        }
        row.setOnLongClickListener {
            AlertDialog.Builder(this)
                .setTitle("删除下载？")
                .setMessage(browser.downloadCaption(entry))
                .setPositiveButton("删除") { _, _ ->
                    try { browser.downloads(downloadDir).remove(entry.id) } catch (_: Exception) { }
                    refreshDownloads()
                }
                .setNegativeButton("取消", null)
                .show()
            true
        }
        return row
    }

    // ---- 设置：左边分类，右边条目（设置表单在 EngineBrowseActivity 里打开）----

    private class SettingRow(val title: String, val value: String, val open: () -> Unit)

    private fun settingRows(category: Int): List<SettingRow> {
        val s = browser.settings
        fun form(index: Int) = { startActivity(browseIntent(EngineBrowseActivity.Mode.SETTINGS).putExtra(EngineBrowseActivity.SETTING, index)) }
        val kids = s.parental()
        return when (category) {
            0 -> listOf(
                SettingRow("播放 User-Agent", s.userAgent.ifEmpty { "Viora 默认" }, form(1)),
                SettingRow("在线字幕（OpenSubtitles / 射手网）", "播放时按菜单键搜字幕", form(3)),
            )
            1 -> listOf(SettingRow("片头片尾数据源", "跳过片头、片尾、回顾", form(7)))
            2 -> listOf(SettingRow("弹幕", "弹弹play 和自建弹幕服务器", form(6)))
            3 -> listOf(
                SettingRow("服务器", "${browser.servers().size} 台：添加、登录、换线路", { openBrowse(EngineBrowseActivity.Mode.LIBRARY) }),
            )
            4 -> listOf(
                SettingRow("反向代理", s.proxyBase.ifEmpty { "不用" }, form(0)),
                SettingRow("TMDB", if (s.tmdb.apiKey.isEmpty()) "内置 Key" else "自己的 Key", form(2)),
                SettingRow("外部评分（OMDb / Trakt / MDBList）", "IMDb、烂番茄、Metacritic、Trakt", form(4)),
            )
            5 -> listOf(
                SettingRow("WebDAV 同步", "和稳定版同一份同步文件", form(8)),
                SettingRow("局域网接收配置", "手机扫码或别的设备发来", form(9)),
                SettingRow("发送配置到局域网里的设备", "", form(10)),
            )
            6 -> listOf(SettingRow("儿童模式", if (kids.enabled) "已开启，${kids.maxAge} 岁以下" else "关闭", form(5)))
            else -> listOf(
                SettingRow("检查更新", "当前版本 " + (packageManager.getPackageInfo(packageName, 0).versionName ?: "?"), form(11)),
            )
        }
    }

    private fun showSettings(category: Int = 0) {
        val column = heading("设置")
        val body = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL; clipChildren = false }
        val left = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL; clipChildren = false }
        val panel = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(40, 32, 40, 32)
            background = round(0x0FFFFFFF, 24f, stroke = 1, strokeColor = 0x17FFFFFF)
        }
        var shown = -1
        fun render(c: Int) {
            if (c == shown) return
            shown = c
            panel.removeAllViews()
            panel.addView(text(28, bold = true).apply { text = CATEGORIES[c] })
            for (row in settingRows(c)) panel.addView(settingRow(row), LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, 96).apply { topMargin = 16 })
            panel.addView(text(18, TEXT3, lines = 2).apply {
                text = "密码和 Key 存在电视的 Keystore 里，不进数据库；WebDAV 同步会带上这些设置。"
            }, margins(top = 28))
        }
        for ((i, name) in CATEGORIES.withIndex()) {
            val item = text(24, TEXT2).apply {
                text = name
                gravity = Gravity.CENTER_VERTICAL
                setPadding(24, 0, 24, 0)
                isFocusable = true
                isClickable = true
                setOnFocusChangeListener { v, focused ->
                    if (focused) render(i)
                    v.background = if (focused) round(Color.WHITE, 14f) else if (i == shown) round(GLASS, 14f) else null
                    (v as TextView).setTextColor(if (focused) BG else if (i == shown) Color.WHITE else TEXT2)
                    for (j in 0 until left.childCount) if (left.getChildAt(j) !== v && !left.getChildAt(j).isFocused) {
                        val other = left.getChildAt(j) as TextView
                        other.background = if (j == shown) round(GLASS, 14f) else null
                        other.setTextColor(if (j == shown) Color.WHITE else TEXT2)
                    }
                }
                setOnClickListener { firstFocusable(panel)?.requestFocus() }
            }
            left.addView(item, LinearLayout.LayoutParams(320, 64).apply { if (i > 0) topMargin = 8 })
        }
        render(category)
        (left.getChildAt(category) as TextView).apply { background = round(GLASS, 14f); setTextColor(Color.WHITE) }
        body.addView(left, LinearLayout.LayoutParams(320, ViewGroup.LayoutParams.WRAP_CONTENT))
        body.addView(panel, LinearLayout.LayoutParams(W - SAFE_H * 2 - 320 - 48, ViewGroup.LayoutParams.WRAP_CONTENT).apply { marginStart = 48 })
        column.addView(body, margins(top = 32))
        mount(column)
    }

    private fun settingRow(row: SettingRow): View = LinearLayout(this).apply {
        orientation = LinearLayout.HORIZONTAL
        gravity = Gravity.CENTER_VERTICAL
        setPadding(28, 0, 28, 0)
        isFocusable = true
        isClickable = true
        val texts = LinearLayout(this@EngineTvActivity).apply { orientation = LinearLayout.VERTICAL }
        texts.addView(text(24).apply { text = row.title })
        if (row.value.isNotEmpty()) texts.addView(text(18, TEXT3).apply { text = row.value }, margins(top = 4))
        addView(texts, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
        addView(text(32, TEXT3).apply { text = "›" })
        glassFocus(this, 14f)
        setOnClickListener { row.open() }
    }

    // ---- 详情 ----

    private fun openDetail(item: MediaItem) {
        val elsewhere = browser.serverOf(item)
        if (elsewhere != null) {
            scope.launch {
                try {
                    browser.switchTo(elsewhere)
                    openDetail(item)
                } catch (cancelled: CancellationException) {
                    throw cancelled
                } catch (failure: Exception) {
                    toast(EngineBrowser.describe(failure))
                }
            }
            return
        }
        val view = FrameLayout(this).apply { setBackgroundColor(BG); isClickable = true }
        val art = ImageView(this).apply { scaleType = ImageView.ScaleType.CENTER_CROP }
        view.addView(art, FrameLayout.LayoutParams(W, H))
        view.addView(View(this).apply {
            background = GradientDrawable(GradientDrawable.Orientation.LEFT_RIGHT, intArrayOf(0xF207080B.toInt(), 0x8807080B.toInt(), 0x0007080B))
        }, FrameLayout.LayoutParams(1400, H))
        view.addView(View(this).apply {
            background = GradientDrawable(GradientDrawable.Orientation.TOP_BOTTOM, intArrayOf(0x0007080B, 0xCC07080B.toInt(), BG))
        }, FrameLayout.LayoutParams(W, 640, Gravity.BOTTOM))
        val column = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL; clipChildren = false; setPadding(0, 380, 0, 96) }
        view.addView(scrolling(column).apply { setOnScrollChangeListener(null) }, FrameLayout.LayoutParams(W, H))
        val identity = item.backdropImageTag?.let { "${item.id}|backdrop|$it" }
        if (identity != null) {
            images.cached(identity, W)?.let(art::setImageBitmap) ?: images.load(identity, W, H, { browser.backdropRequest(item, W) }) { art.setImageBitmap(it) }
        }
        val title = if (item.kind == ItemKind.EPISODE) item.seriesName ?: item.name else item.name
        val titleText = text(if (title.length > 8) 72 else 96, bold = true, lines = 2).apply {
            text = title
            setShadowLayer(40f, 0f, 6f, 0x73000000)
            setPadding(SAFE_H, 0, SAFE_H, 0)
        }
        column.addView(titleText)
        // TMDB's logo art replaces the title text once it arrives (stable detail page).
        val logoView = ImageView(this).apply {
            scaleType = ImageView.ScaleType.FIT_START
            adjustViewBounds = true
            visibility = View.GONE
        }
        column.addView(logoView, LinearLayout.LayoutParams(SAFE_H + 640, 220).apply { leftMargin = SAFE_H })
        if (item.kind == ItemKind.EPISODE) column.addView(text(28, TEXT2).apply {
            text = listOfNotNull(
                if (item.seasonNumber != null && item.episodeNumber != null) "第 ${item.seasonNumber} 季 第 ${item.episodeNumber} 集" else null,
                item.name,
            ).joinToString(" · ")
            setPadding(SAFE_H, 8, SAFE_H, 0)
        })
        val buttons = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL; clipChildren = false; setPadding(SAFE_H, 0, SAFE_H, 0) }
        column.addView(buttons, margins(top = 32))
        val facts = text(24, TEXT2).apply { setPadding(SAFE_H, 0, SAFE_H, 0) }
        column.addView(facts, margins(top = 28))
        val overview = text(24, TEXT2, lines = 4).apply { setLineSpacing(0f, 1.4f); setPadding(SAFE_H, 0, 0, 0) }
        column.addView(overview, LinearLayout.LayoutParams(SAFE_H + 1100, ViewGroup.LayoutParams.WRAP_CONTENT).apply { topMargin = 16 })
        val extra = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL; setPadding(SAFE_H, 0, 0, 0) }
        column.addView(extra, LinearLayout.LayoutParams(SAFE_H + 1300, ViewGroup.LayoutParams.WRAP_CONTENT).apply { topMargin = 12 })
        facts.text = listOfNotNull(
            item.year?.toString(),
            item.runtimeMs?.takeIf { it > 0 }?.let { "${it / 60_000} 分钟" },
            item.officialRating,
            item.communityRating?.takeIf { it > 0 }?.let { "服务器评分 %.1f".format(it) },
            item.genres.takeIf { it.isNotEmpty() }?.take(3)?.joinToString(" / "),
        ).joinToString(" · ")
        overview.text = item.overview.orEmpty()

        var current = item
        fun fillButtons() {
            val focusedAt = (0 until buttons.childCount).indexOfFirst { buttons.getChildAt(it).isFocused }
            buttons.removeAllViews()
            val playable = current.kind == ItemKind.MOVIE || current.kind == ItemKind.EPISODE
            if (playable) buttons.addView(pill(resumeLabel(current), primary = true) { play(current) })
            if (current.kind == ItemKind.SERIES) buttons.addView(pill("选集", primary = true) {
                column.findViewWithTag<View>(EPISODES)?.let { firstFocusable(it)?.requestFocus() } ?: toast("正在读取分集…")
            })
            val data = current.userData ?: UserData(0L, false, false)
            buttons.addView(pill(if (data.favorite) "已收藏" else "收藏") {
                val next = !data.favorite
                change(current, current.copy(userData = data.copy(favorite = next)), if (next) "已加入收藏" else "已取消收藏", { browser.setFavorite(current, next) }) {
                    current = it
                    fillButtons()
                }
            }, margins(start = 20))
            buttons.addView(pill(if (data.played) "标为未看" else "标为已看") {
                val next = !data.played
                change(current, current.copy(userData = data.copy(played = next, positionMs = 0L)), if (next) "已标为已看" else "已标为未看", { browser.setPlayed(current, next) }) {
                    current = it
                    fillButtons()
                }
            }, margins(start = 20))
            if (playable) buttons.addView(pill("下载") { download(current) }, margins(start = 20))
            if (focusedAt >= 0) buttons.getChildAt(focusedAt.coerceAtMost(buttons.childCount - 1))?.requestFocus()
        }
        fillButtons()
        showDetailView(view, buttons.getChildAt(0))
        scope.launch {
            val detail = runCatching { browser.detail(item) }.getOrNull()
            detail?.logoPath?.let { logo ->
                val identity = "tmdb|$logo|w500"
                val show = { bitmap: android.graphics.Bitmap ->
                    logoView.setImageBitmap(bitmap)
                    logoView.visibility = View.VISIBLE
                    titleText.visibility = View.GONE
                }
                images.cached(identity, 500)?.let(show)
                    ?: images.load(identity, 500, 220, { PlaybackRequest(browser.tmdbImage(logo, "w500"), emptyList()) }) { it?.let(show) }
            }
            if (detail != null) {
                // The engine's lines: facts, tagline, cast, ratings, then the overview.
                val lines = detail.lines.toMutableList()
                lines.removeFirstOrNull()?.let { if (it != facts.text) lines.add(0, it) }
                val story = lines.lastOrNull()?.takeIf { it.length > 40 && !it.startsWith("演员") && !it.startsWith("评分") }
                if (story != null) {
                    overview.text = story
                    lines.removeAt(lines.size - 1)
                }
                for (line in lines) extra.addView(text(20, TEXT3, lines = 2).apply { text = line }, margins(top = 8))
            }
            if (item.kind == ItemKind.SERIES) {
                val episodes = runCatching { browser.episodes(item) }.getOrDefault(emptyList())
                if (episodes.isNotEmpty()) column.addView(row("选集 · ${episodes.size} 集", episodes.map { itemTile(it, true) })
                    .apply { tag = EPISODES }, margins(top = 40))
            }
            if (detail != null) addTmdbRows(column, detail) { closeDetail(restoreFocus = false); show(page); openDetail(item) }
        }
    }

    /** 演职员 (round photos; a person opens their work) and 相似推荐, as on the stable detail page. */
    private fun addTmdbRows(column: LinearLayout, detail: EngineBrowser.Detail, reopen: () -> Unit) {
        if (detail.cast.isNotEmpty()) column.addView(row("演职员", detail.cast.map { person ->
            Tile(person.name, person.role, false, person.profilePath?.let { "tmdb|$it|w185" },
                person.profilePath?.let { p -> { PlaybackRequest(browser.tmdbImage(p, "w185"), emptyList()) } }, shape = PERSON) {
                closeDetail(restoreFocus = false)
                goDeeper(reopen) { showCards(person.name, "参与的作品") { browser.personCredits(person.id) } }
            }
        }), margins(top = 40))
        if (detail.similar.isNotEmpty()) column.addView(row("相似推荐", detail.similar.map { tileOf(it, false) }), margins(top = 40))
    }

    /** A TMDB title that this server doesn't have: its facts, no server actions. */
    private fun openCardDetail(card: TmdbCard) {
        val view = FrameLayout(this).apply { setBackgroundColor(BG); isClickable = true }
        val art = ImageView(this).apply { scaleType = ImageView.ScaleType.CENTER_CROP }
        view.addView(art, FrameLayout.LayoutParams(W, H))
        view.addView(View(this).apply {
            background = GradientDrawable(GradientDrawable.Orientation.LEFT_RIGHT, intArrayOf(0xF207080B.toInt(), 0x8807080B.toInt(), 0x0007080B))
        }, FrameLayout.LayoutParams(1400, H))
        view.addView(View(this).apply {
            background = GradientDrawable(GradientDrawable.Orientation.TOP_BOTTOM, intArrayOf(0x0007080B, BG))
        }, FrameLayout.LayoutParams(W, 520, Gravity.BOTTOM))
        card.backdropPath?.let { path ->
            val id = "tmdb|$path"
            images.cached(id, W)?.let(art::setImageBitmap)
                ?: images.load(id, W, H, { PlaybackRequest(browser.tmdbImage(path, "w1280"), emptyList()) }) { art.setImageBitmap(it) }
        }
        val column = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL; setPadding(SAFE_H, 420, SAFE_H, 0) }
        view.addView(column, FrameLayout.LayoutParams(W, H))
        column.addView(text(if (card.title.length > 8) 72 else 96, bold = true, lines = 2).apply { text = card.title })
        val back = pill("返回") { closeDetail(restoreFocus = true) }
        column.addView(LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
            addView(back)
            addView(text(22, TEXT3).apply { text = "媒体库暂无这部" + if (card.isTv) "剧" else "电影" }, margins(start = 24))
        }, margins(top = 32))
        column.addView(text(24, TEXT2).apply {
            text = listOfNotNull(card.year?.toString(), if (card.isTv) "剧集" else "电影", card.genres.take(3).joinToString(" / ").ifEmpty { null },
                card.rating?.takeIf { it > 0 }?.let { "TMDB %.1f".format(it) }).joinToString(" · ")
        }, margins(top = 28))
        column.addView(text(24, TEXT2, lines = 5).apply { text = card.overview; setLineSpacing(0f, 1.4f) },
            LinearLayout.LayoutParams(1100, ViewGroup.LayoutParams.WRAP_CONTENT).apply { topMargin = 16 })
        showDetailView(view, back)
    }

    private fun showDetailView(view: View, focus: View?) {
        val previous = detail
        if (previous == null) detailFocus = canvas.findFocus() else {
            detailStack.addLast(previous to previous.findFocus())
            canvas.removeView(previous)
        }
        detail = view
        canvas.addView(view, FrameLayout.LayoutParams(W, H))
        topBar.visibility = View.INVISIBLE
        pageHost.visibility = View.INVISIBLE
        (focus ?: firstFocusable(view))?.let { target -> view.post { target.requestFocus() } }
    }

    private fun closeDetail(restoreFocus: Boolean) {
        val view = detail ?: return
        canvas.removeView(view)
        detail = null
        if (restoreFocus && detailStack.isNotEmpty()) {
            val (previous, focus) = detailStack.removeLast()
            detail = previous
            canvas.addView(previous, FrameLayout.LayoutParams(W, H))
            (focus ?: firstFocusable(previous))?.let { target -> previous.post { target.requestFocus() } }
            return
        }
        detailStack.clear()
        topBar.visibility = View.VISIBLE
        pageHost.visibility = View.VISIBLE
        if (restoreFocus) {
            val target = detailFocus?.takeIf { it.isAttachedToWindow && it.isShown }
            if (target != null) target.requestFocus() else focusContent()
        }
        detailFocus = null
    }

    private fun change(item: MediaItem, updated: MediaItem, done: String, call: suspend () -> Unit, after: (MediaItem) -> Unit) {
        scope.launch {
            try {
                call()
                toast("${EngineBrowser.caption(item)}：$done")
                after(updated)
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                toast(EngineBrowser.describe(failure))
            }
        }
    }

    private fun resumeLabel(item: MediaItem): String {
        val at = item.userData?.positionMs ?: 0L
        if (at <= 0) return "播放"
        val s = at / 1000
        return if (s >= 3600) "继续播放 %d:%02d:%02d".format(s / 3600, s / 60 % 60, s % 60) else "继续播放 %d:%02d".format(s / 60, s % 60)
    }

    // ---- 交给 EngineBrowseActivity：播放、下载、登录、设置表单 ----

    private fun browseIntent(mode: EngineBrowseActivity.Mode) =
        Intent(this, EngineBrowseActivity::class.java).putExtra(EngineBrowseActivity.MODE, mode.name)

    private fun openBrowse(mode: EngineBrowseActivity.Mode) {
        try {
            startActivity(browseIntent(mode))
        } catch (_: RuntimeException) {
            toast("打不开这一页")
        }
    }

    private fun play(item: MediaItem) {
        val server = browser.serverOf(item) ?: browser.serverId ?: return toast("先登录服务器")
        startActivity(browseIntent(EngineBrowseActivity.Mode.PLAY)
            .putExtra(EngineBrowseActivity.ITEM_ID, item.id)
            .putExtra(EngineBrowseActivity.SERVER_ID, server)
            .putExtra(EngineBrowseActivity.SHOTS, shotsDir != null))
    }

    private fun download(item: MediaItem) {
        scope.launch {
            try {
                val info = browser.versions(item)
                val source: MediaSource = if (info.sources.size == 1) info.sources[0] else {
                    val choice = CompletableDeferred<MediaSource?>()
                    AlertDialog.Builder(this@EngineTvActivity)
                        .setTitle("下载哪个版本")
                        .setItems(info.sources.map(EngineBrowser::versionCaption).toTypedArray()) { _, which -> choice.complete(info.sources[which]) }
                        .setOnCancelListener { choice.complete(null) }
                        .show()
                    choice.await() ?: return@launch
                }
                browser.download(item, info, source, downloadDir)
                toast("已加入下载，在「下载」里看进度")
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                toast(EngineBrowser.describe(failure))
            }
        }
    }

    // ---- 小部件 ----

    private fun text(size: Int, color: Int = Color.WHITE, bold: Boolean = false, lines: Int = 1) = TextView(this).apply {
        setTextSize(TypedValue.COMPLEX_UNIT_PX, size.toFloat())
        setTextColor(color)
        if (bold) typeface = Typeface.DEFAULT_BOLD
        maxLines = lines
        ellipsize = TextUtils.TruncateAt.END
        includeFontPadding = false
    }

    private fun round(color: Int, radius: Float, stroke: Int = 0, strokeColor: Int = 0, dashed: Boolean = false) = GradientDrawable().apply {
        setColor(color)
        cornerRadius = radius
        if (stroke > 0) {
            if (dashed) setStroke(stroke, strokeColor, 12f, 8f) else setStroke(stroke, strokeColor)
        }
    }

    private fun margins(top: Int = 0, start: Int = 0) = LinearLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT).apply {
        topMargin = top
        marginStart = start
    }

    /** The stable button: white when it is the main action or focused, glass otherwise; focus grows it. */
    private fun pill(caption: String, primary: Boolean = false, height: Int = 72, size: Int = 26, onClick: () -> Unit) = text(size, bold = true).apply {
        text = caption
        gravity = Gravity.CENTER
        minHeight = height
        setPadding(height * 5 / 9, 0, height * 5 / 9, 0)
        isFocusable = true
        isClickable = true
        fun paint(focused: Boolean) {
            background = when {
                focused -> round(Color.WHITE, height / 2f, stroke = 4, strokeColor = FOCUS_GLOW)
                primary -> round(Color.WHITE, height / 2f)
                else -> round(GLASS_STRONG, height / 2f)
            }
            setTextColor(if (focused || primary) BG else Color.WHITE)
        }
        paint(false)
        setOnFocusChangeListener { v, focused ->
            paint(focused)
            v.animate().scaleX(if (focused) 1.06f else 1f).scaleY(if (focused) 1.06f else 1f).setDuration(150).start()
        }
        setOnClickListener { onClick() }
        layoutParams = LinearLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, height)
    }

    private fun circle(glyph: String, onClick: () -> Unit) = text(36, bold = true).apply {
        text = glyph
        gravity = Gravity.CENTER
        isFocusable = true
        isClickable = true
        background = round(GLASS_STRONG, 32f)
        setOnFocusChangeListener { v, focused ->
            v.background = round(if (focused) Color.WHITE else GLASS_STRONG, 32f)
            (v as TextView).setTextColor(if (focused) BG else Color.WHITE)
            v.animate().scaleX(if (focused) 1.1f else 1f).scaleY(if (focused) 1.1f else 1f).setDuration(150).start()
        }
        setOnClickListener { onClick() }
    }

    /** Glass card that turns into a white ring and grows when focused. */
    private fun glassFocus(view: View, radius: Float, dashed: Boolean = false) {
        fun paint(focused: Boolean) {
            view.background = if (focused) round(GLASS_STRONG, radius, stroke = 4, strokeColor = Color.WHITE)
            else round(GLASS, radius, stroke = 2, strokeColor = if (dashed) 0x40FFFFFF else 0x17FFFFFF, dashed = dashed)
        }
        paint(false)
        view.setOnFocusChangeListener { v, focused ->
            paint(focused)
            v.animate().scaleX(if (focused) 1.04f else 1f).scaleY(if (focused) 1.04f else 1f).setDuration(150).start()
        }
    }

    private fun kindName(kind: ServerKind) = when (kind) {
        ServerKind.EMBY -> "Emby"
        ServerKind.JELLYFIN -> "Jellyfin"
        ServerKind.PLEX -> "Plex"
        ServerKind.FNOS -> "飞牛影视"
    }

    private fun kindLabel(kind: ItemKind) = when (kind) {
        ItemKind.MOVIE -> "电影"
        ItemKind.SERIES, ItemKind.SEASON, ItemKind.EPISODE -> "剧集"
        ItemKind.OTHER -> "视频"
    }

    private fun toast(message: String) = Toast.makeText(this, message, Toast.LENGTH_LONG).show()

    override fun dispatchKeyEvent(event: KeyEvent): Boolean {
        // Up from the page's first line brings the tab bar back (it slides away while scrolling).
        if (event.action == KeyEvent.ACTION_DOWN && event.keyCode == KeyEvent.KEYCODE_DPAD_UP && detail == null) {
            val focused = currentFocus
            if (focused != null && !topBar.hasFocus()) {
                val next = focused.focusSearch(View.FOCUS_UP)
                if (next == null || next === focused || topBar.isAncestorOf(next)) {
                    (pageHost.getChildAt(0) as? ScrollView)?.smoothScrollTo(0, 0)
                    showTopBar(true)
                }
            }
        }
        return super.dispatchKeyEvent(event)
    }

    private fun ViewGroup.isAncestorOf(view: View): Boolean {
        var parent = view.parent
        while (parent != null) {
            if (parent === this) return true
            parent = parent.parent
        }
        return false
    }

    // ---- CI 截图（只在可调试的包里）----

    private suspend fun walkForShots(dir: File) {
        val log = File(dir, "shots.log")
        fun note(line: String) {
            Log.i("VioraShots", line)
            log.appendText(SimpleDateFormat("HH:mm:ss", Locale.ROOT).format(Date()) + " " + line + "\n")
        }
        suspend fun shot(name: String, wait: Long) {
            delay(wait)
            val root = window.decorView
            val bitmap = Bitmap.createBitmap(root.width, root.height, Bitmap.Config.ARGB_8888)
            root.draw(Canvas(bitmap))
            File(dir, "$name.png").outputStream().use { bitmap.compress(Bitmap.CompressFormat.PNG, 100, it) }
            note("$name: ${bitmap.width}x${bitmap.height} focus=${currentFocus?.javaClass?.simpleName}")
        }
        try {
            note("signed in: ${ready.await()}")
            show(Page.HOME); focusContent()
            shot("1-home", 12_000)
            firstCard(pageHost)?.requestFocus()
            shot("1b-home-row", 3_000)
            show(Page.LIBRARY); focusContent()
            shot("2-library", 3_000)
            browser.servers().firstOrNull()?.let { record ->
                goDeeper({ showLibrary() }) { openServer(record) }
                shot("3-server", 10_000)
                val first = runCatching { browser.openServer(record.id) }.getOrNull()?.firstOrNull { it.collectionType == "movies" }
                    ?: runCatching { browser.openServer(record.id) }.getOrNull()?.firstOrNull()
                if (first != null) {
                    goDeeper({ openServer(record) }) { openLibrary(first) }
                    shot("4-library-grid", 12_000)
                    val item = runCatching { browser.items(first.id) }.getOrNull()?.firstOrNull { !it.backdropImageTag.isNullOrEmpty() }
                    if (item != null) {
                        openDetail(item)
                        shot("5-detail", 8_000)
                        closeDetail(restoreFocus = false)
                    }
                }
            }
            val series = runCatching { browser.search("pioneer") }.getOrDefault(emptyList()).firstOrNull { it.kind == ItemKind.SERIES }
            if (series != null) {
                openDetail(series)
                shot("5b-series", 10_000)
                closeDetail(restoreFocus = false)
            }
            show(Page.FAVORITES); focusContent()
            shot("6-favorites", 6_000)
            show(Page.HISTORY); focusContent()
            shot("7-history", 6_000)
            show(Page.SEARCH)
            searchBox?.setText("the")
            shot("8-search", 10_000)
            show(Page.DOWNLOADS); focusContent()
            shot("9-downloads", 3_000)
            show(Page.SETTINGS); focusContent()
            shot("10-settings", 3_000)
            settingsCategory(4)?.requestFocus()
            shot("11-settings-network", 2_000)
            tabs.getValue(Page.HOME).requestFocus()
            shot("12-tabs", 2_000)
        } catch (cancelled: CancellationException) {
            throw cancelled
        } catch (failure: Exception) {
            note("failed: ${failure.javaClass.simpleName} ${EngineBrowser.describe(failure)}")
        }
        // CI takes the player's picture itself (adb screencap) once this says done.
        val movie = runCatching { browser.history() }.getOrDefault(emptyList()).firstOrNull { it.kind == ItemKind.MOVIE }
        note("done")
        movie?.let(::play)
    }

    private fun firstCard(view: View): View? {
        if (view is RecyclerView) return view.getChildAt(0)
        if (view is ViewGroup) for (i in 0 until view.childCount) firstCard(view.getChildAt(i))?.let { return it }
        return null
    }

    private fun settingsCategory(index: Int): View? {
        fun find(view: View): LinearLayout? {
            if (view is LinearLayout && view.childCount == CATEGORIES.size && (view.getChildAt(0) as? TextView)?.text == CATEGORIES[0]) return view
            if (view is ViewGroup) for (i in 0 until view.childCount) find(view.getChildAt(i))?.let { return it }
            return null
        }
        return find(pageHost)?.getChildAt(index)
    }

    /** History of 继续观看 on the current server, for its page. */
    private suspend fun EngineBrowser.latestResume(): List<MediaItem> = history().filter { (it.userData?.positionMs ?: 0L) > 0 }.take(20)

    companion object {
        const val PAGE = "page"
        /** Debug only: walk the pages and save a PNG of each under files/shots. */
        const val SHOTS = "shots"
        /** Debug only: sign in to this public Jellyfin demo (user demo, no password) when nothing is saved. */
        const val DEMO = "demo"
        private const val EPISODES = "episodes"
        private const val POSTER = 0
        private const val WIDE = 1
        private const val PERSON = 2
        private const val BRAND = 3
        private const val W = 1920
        private const val H = 1080
        private const val SAFE_H = 96
        private const val TOP_BAR = 108
        private const val PAGE_TOP = TOP_BAR + 36
        private const val HERO_H = 734
        private const val BLEED = 24
        private val TABS = listOf(Page.HOME, Page.LIBRARY, Page.FAVORITES, Page.HISTORY, Page.DOWNLOADS, Page.SETTINGS)
        private val CATEGORIES = listOf("播放", "片头片尾", "弹幕", "媒体服务器", "接口与网络", "同步与备份", "家长控制", "关于与更新")
        private const val BG = 0xFF07080B.toInt()
        private const val TEXT2 = 0xC7FFFFFF.toInt()
        private const val TEXT3 = 0x8CFFFFFF.toInt()
        private const val GLASS = 0x14FFFFFF
        private const val GLASS_STRONG = 0x26FFFFFF
        private const val FOCUS_GLOW = 0x738CA0FF
        private const val OK = 0xFF5BE38A.toInt()
    }
}
