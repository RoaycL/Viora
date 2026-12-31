package com.viora.nativeplayer.tv

import android.content.Context
import android.content.Intent
import android.graphics.drawable.GradientDrawable
import android.os.Bundle
import android.os.SystemClock
import android.speech.RecognizerIntent
import android.util.Log
import android.view.Gravity
import android.view.KeyEvent
import android.view.View
import android.widget.FrameLayout
import android.widget.ImageView
import androidx.activity.ComponentActivity
import androidx.activity.addCallback
import androidx.activity.result.contract.ActivityResultContracts
import java.io.File
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import uniffi.viora_engine.ServerKind

/** The one engine of the app: the pages and the player share its sign-ins, indexes and downloads. */
internal object TvEngine {
    private var browser: EngineBrowser? = null

    @Synchronized fun of(context: Context): EngineBrowser = browser ?: context.applicationContext.let { app ->
        EngineBrowser(File(app.filesDir, "engine.sqlite").absolutePath, app.packageManager.getPackageInfo(app.packageName, 0).versionName ?: "0",
            android.os.Build.MODEL ?: "Android", KeystoreVault(app), handheld = app.isTouchDevice(),
            stablePrefs = if (app.packageName == STABLE_PACKAGE) File(app.dataDir, "shared_prefs/FlutterSharedPreferences.xml") else null,
            stableVault = { StableVault.read(app) }) { message ->
            android.os.Handler(android.os.Looper.getMainLooper()).post { say(app, message) }
        }.also {
            browser = it
            AppLog.listen(app.filesDir)
            it.webDavSync.start()
        }
    }

    /** The screen in front, which shows the engine's notices in its own 提示 pill; null between screens. */
    @Volatile var speaker: ((String) -> Unit)? = null

    /** On the main thread: in the app's own pill when one of its screens is in front, else a system toast. */
    fun say(context: Context, message: String) {
        speaker?.invoke(message) ?: android.widget.Toast.makeText(context.applicationContext, message, android.widget.Toast.LENGTH_LONG).show()
    }

    fun downloadDir(context: Context) = File(context.getExternalFilesDir(android.os.Environment.DIRECTORY_MOVIES) ?: context.filesDir, "Viora")

    fun importStable(context: Context): String? = try {
        val app = context.applicationContext
        val engine = of(app)
        val result = engine.takeMigrationNotice()
        if (engine.stableMediaPending()) engine.work.launch {
            try {
                val roots = listOfNotNull(app.getExternalFilesDir(null), app.filesDir)
                    .map { File(it, "downloads").absolutePath }
                engine.importStableMediaOnce(File(app.filesDir, "downloads.json"), roots)
                    ?.let(engine.playbackWarning)
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                Log.w("VioraEngine", "operation=stable_media_import outcome=failed errorCode=${failure.javaClass.simpleName}")
                engine.playbackWarning("旧版标记和离线下载导入失败，原文件保留，下次启动重试")
            }
        }
        result
    } catch (failure: Exception) {
        Log.w("VioraEngine", "operation=stable_import outcome=failed errorCode=${failure.javaClass.simpleName}")
        "旧版配置未完整导入，请重启重试。若登录信息缺失，请重新登录"
    }
}

/** One page. It keeps its view, its data and its focus while another page lies over it. */
internal abstract class TvPage(val app: EngineTvActivity) {
    val browser get() = app.browser
    val stage get() = app.stage
    val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate)
    abstract val view: View
    /** Once, when the page is first shown. */
    open fun start() = Unit
    /** Shown again: back from the player or from a page over it. */
    open fun returned() = Unit
    open fun focusFirst(): Boolean = (view as? LinesView)?.focusFirst() ?: (view as? WallView)?.focusFirst() ?: (firstFocusable(view)?.requestFocus() == true)
    /** Back was pressed; true when the page used it. */
    open fun back(): Boolean = false
    open fun close() = scope.cancel()

    fun run(failed: String = "", block: suspend CoroutineScope.() -> Unit): Job = scope.launch {
        try {
            block()
        } catch (cancelled: CancellationException) {
            throw cancelled
        } catch (failure: Exception) {
            Log.i("VioraEngine", "page: ${failure.javaClass.simpleName}")
            if (failure !is FormException) AppLog.write("page ${this@TvPage.javaClass.simpleName}: ${failure.message}")
            stage.toast(failed + EngineBrowser.describe(failure))
        }
    }

    /** A page of lines whose first line gives the focus to the tab bar on ↑. */
    protected fun lines(top: Int = Tv.PAGE_TOP, bottom: Int = 96) = LinesView(app, top, bottom).also { v ->
        v.above = { app.barTarget(this) }
        v.onScroll = { app.scrolled(this, it) }
    }

    protected fun wall(shape: Shape, header: View) = WallView(app, shape, app.pool, header).also { v ->
        v.above = { app.barTarget(this) }
        v.onScroll = { app.scrolled(this, it) }
    }
}

/**
 * Viora on a TV over the engine, page by page like the stable app (lib/app/shell.dart): the tab
 * bar on top, a page for each tab that stays alive, and titles, servers and lists that open over them.
 */
class EngineTvActivity : ComponentActivity() {
    internal enum class Tab(val label: String) { HOME("首页"), LIBRARY("资源库"), FAVORITES("收藏"), HISTORY("观看记录"), DOWNLOADS("下载"), SETTINGS("设置"), SEARCH("搜索") }

    private class Opened(val page: TvPage, val back: View?)

    internal lateinit var browser: EngineBrowser
    internal lateinit var stage: Stage
    internal lateinit var images: PosterLoader
    internal lateinit var pool: CardPool
    internal lateinit var cards: CardMaker
    internal val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate)
    internal var tab = Tab.HOME
        private set
    private val roots = HashMap<Tab, TvPage>()
    private val stack = ArrayList<Opened>()
    private lateinit var bar: TabBar
    private var beforeTabs: View? = null
    private var switching: Job? = null
    private val remoteBack = TvBack()
    internal val indexing = HashSet<String>()
    internal val downloadDir get() = TvEngine.downloadDir(this)
    internal val top: TvPage? get() = stack.lastOrNull()?.page ?: roots[tab]
    // Library routes live under the tabs even when opened by the welcome screen.
    // Keep the actual root tab intact for Back.
    internal val visibleTab: Tab? get() = when (stack.lastOrNull()?.page) {
        null -> tab
        is ServerPage, is ServerFormPage, is WallPage -> Tab.LIBRARY
        else -> null
    }
    internal val debuggable get() = applicationInfo.flags and android.content.pm.ApplicationInfo.FLAG_DEBUGGABLE != 0

    private val speech = registerForActivityResult(ActivityResultContracts.StartActivityForResult()) { result ->
        if (result.resultCode == RESULT_OK && !stage.covered) {
            val title = result.data?.getStringArrayListExtra(RecognizerIntent.EXTRA_RESULTS)?.firstOrNull()
            if (title != null) (top as? SearchPage)?.heard(title)
        }
    }

    internal fun listenForTitle(intent: Intent) {
        try {
            speech.launch(intent)
        } catch (_: android.content.ActivityNotFoundException) {
            stage.toast("无法启动语音识别，请使用屏幕键盘")
        } catch (_: SecurityException) {
            stage.toast("系统不允许使用语音识别，请使用屏幕键盘")
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        FocusBox.animations = android.provider.Settings.Global.getFloat(contentResolver, android.provider.Settings.Global.ANIMATOR_DURATION_SCALE, 1f) > 0f
        browser = TvEngine.of(this)
        browser.probeAllAtStart()
        Backdrop.fades = !browser.local(SettingsPage.LITE, true)
        // Installed over the stable app (same package): its settings file is in our data folder.
        val imported = TvEngine.importStable(this)
        images = PosterLoader(this, scope)
        pool = CardPool(images)
        cards = CardMaker(this)
        stage = Stage(this)
        // Do not let Android select Home while the initial page is still being created.
        bar = TabBar(this).apply { closed(true) }
        stage.canvas.addView(bar, 1, frame(Tv.W, Tv.TOP_BAR))
        stage.onFocusLost = { focusContent() }
        setContentView(stage.root)
        onBackPressedDispatcher.addCallback(this) {
            if (remoteBack.system(SystemClock.uptimeMillis(), KeyEvent.KEYCODE_BACK)) goBack()
        }
        val demo = intent.getStringExtra(DEMO)?.takeIf { debuggable }
        val shots = intent.getStringExtra(SHOTS)?.takeIf { debuggable }?.let { File(filesDir, "shots").apply { mkdirs() } }
        val first = Tab.entries.firstOrNull { it.name == intent.getStringExtra(PAGE) } ?: Tab.HOME
        scope.launch {
            if (demo != null && browser.visibleServers().isEmpty()) try {
                browser.signIn(ServerKind.JELLYFIN, demo, "demo", "")
            } catch (failure: Exception) {
                Log.i("VioraShots", "demo sign-in: ${failure.javaClass.simpleName}")
            }
            select(first)
            focusContent()
            imported?.let(stage::toast)
            if (shots == null) autoUpdate()
            shots?.let { ShotsWalk(this@EngineTvActivity, it).run() }
        }
        scope.launch { while (true) { bar.refresh(); delay(15_000) } }
    }

    /** 启动时自动检查更新: only says something when there is a newer one. */
    private suspend fun autoUpdate() {
        if (!browser.hasUpdateSource || !browser.local(SettingsPage.AUTO_UPDATE, true) || browser.settings.parental().enabled) return
        delay(5_000)
        quietly { browser.checkUpdate(android.os.Build.SUPPORTED_ABIS.firstOrNull()) }?.let { info ->
            if (!stage.covered) offer(info) { text, _ -> stage.toast(text) }
        }
    }

    private var away = false

    private val speak: (String) -> Unit = { stage.toast(it) }

    override fun onResume() {
        super.onResume()
        TvEngine.speaker = speak
        // Back from the lock screen or another app: servers left out as unreachable may be back.
        if (::browser.isInitialized) browser.recheckOffline()
    }

    override fun onPause() {
        if (TvEngine.speaker === speak) TvEngine.speaker = null
        super.onPause()
    }

    override fun onStop() {
        away = true
        remoteBack.reset()
        super.onStop()
    }

    override fun onStart() {
        super.onStart()
        if (!away) return
        away = false
        // Back from the player: what was watched, and where it stopped, is new.
        roots.values.forEach { it.returned() }
        stack.forEach { it.page.returned() }
    }

    override fun onDestroy() {
        roots.values.forEach { it.close() }
        stack.forEach { it.page.close() }
        scope.cancel()
        super.onDestroy()
    }

    // ---- pages ----

    private fun make(tab: Tab): TvPage = when (tab) {
        Tab.HOME -> HomePage(this)
        Tab.LIBRARY -> LibraryPage(this)
        Tab.FAVORITES -> FavoritesPage(this)
        Tab.HISTORY -> HistoryPage(this)
        Tab.DOWNLOADS -> DownloadsPage(this)
        Tab.SETTINGS -> SettingsPage(this)
        Tab.SEARCH -> SearchPage(this)
    }

    internal fun root(tab: Tab): TvPage? = roots[tab]

    /** Shows a tab's page; it keeps what it had. */
    internal fun select(next: Tab) {
        switching?.cancel()
        remoteBack.disarmExit()
        while (stack.isNotEmpty()) drop(restore = false)
        // What had the focus is about to hide: the system must not hand it to the first tab.
        bar.closed(!bar.hasFocus())
        roots[tab]?.view?.visibility = View.GONE
        tab = next
        val page = roots[next]
        if (page != null) {
            page.view.visibility = View.VISIBLE
            Motion.fadeIn(page.view)
            page.returned()
        } else make(next).also { roots[next] = it; show(it); Motion.fadeIn(it.view) }
        restoreBar()
    }

    /** Another key, another server or kids mode: the other tabs read everything anew when they are next shown. */
    internal fun renew() {
        for (old in Tab.entries) if (old != tab) roots.remove(old)?.let {
            it.close()
            stage.pages.removeView(it.view)
        }
    }

    /** The focus rests on a tab for a moment: its page shows below. */
    internal fun browse(next: Tab) {
        switching?.cancel()
        // Search owns an editor. Passing over its icon must not open it or the system IME.
        if (next == visibleTab || next == Tab.SEARCH) return
        switching = scope.launch {
            delay(TvShellLayout.focusDelayMs)
            if (bar.hasFocus()) select(next)
        }
    }

    private fun show(page: TvPage) {
        stage.pages.addView(page.view, frame(Tv.W, Tv.H))
        page.start()
    }

    /** Opens a page over the present one. */
    internal fun push(page: TvPage) {
        switching?.cancel()
        remoteBack.disarmExit()
        val under = top
        stack += Opened(page, currentFocus)
        bar.closed(true)
        show(page)
        // In from the right: the page lies over the one it was opened from.
        Motion.pageIn(page.view, 56f)
        under?.view?.visibility = View.GONE
        if (!page.focusFirst()) page.view.post { if (top === page && !stage.covered && currentFocus == null) page.focusFirst() }
        restoreBar()
    }

    private fun drop(restore: Boolean = true) {
        val gone = stack.removeAt(stack.lastIndex)
        gone.page.close()
        if (!restore) {
            stage.pages.removeView(gone.page.view)
            return
        }
        top?.view?.let { under ->
            under.visibility = View.VISIBLE
            Motion.pageIn(under, -40f)
        }
        val back = gone.back
        // Transfer focus before detaching the detail. Otherwise Android briefly focuses the
        // first filter on the wall and starts a scroll to the top behind the restored card.
        val restored = back != null && back.isShown && back.isAttachedToWindow && back.requestFocus()
        // It slides back out to the right while the page under it is already usable.
        val leaving = gone.page.view
        (leaving as? android.view.ViewGroup)?.descendantFocusability = android.view.ViewGroup.FOCUS_BLOCK_DESCENDANTS
        Motion.pageOut(leaving, 56f) { stage.pages.removeView(leaving) }
        restoreBar()
        if (!restored) focusContent()
    }

    private fun restoreBar() {
        beforeTabs = null
        val active = visibleTab
        bar.closed(active == null)
        if (active == null) return bar.visible(false)
        bar.show(active)
        val view = top?.view
        val offset = (view as? WallView)?.contentOffset ?: view?.scrollY ?: 0
        bar.visible(offset <= 40 || bar.hasFocus())
    }

    internal fun pop() {
        if (stack.isEmpty()) return
        drop()
        top?.returned()
    }

    private fun goBack() {
        if (stage.back()) return
        if (top?.back() == true) return
        if (stack.isNotEmpty()) return pop()
        if (tab != Tab.HOME && !bar.hasFocus()) {
            beforeTabs = currentFocus
            bar.visible(true)
            bar.target().requestFocus()
            return
        }
        if (tab != Tab.HOME) {
            select(Tab.HOME)
            focusContent()
            return
        }
        if (remoteBack.confirmExit(SystemClock.uptimeMillis())) finish()
        else stage.toast("再按一次返回键退出 Viora")
    }

    /** Into the page: where the focus was, else its first item. False while the page has nothing to focus. */
    internal fun focusContent(): Boolean {
        val previous = beforeTabs
        beforeTabs = null
        if (previous != null && previous.isAttachedToWindow && previous.isShown && previous.requestFocus()) return true
        if (top?.focusFirst() == true) return true
        if (stack.isEmpty()) bar.target().requestFocus()
        return false
    }

    /** ↑ on a page's first line. */
    internal fun barTarget(page: TvPage): View? {
        if (visibleTab == null || page !== top) return null
        beforeTabs = currentFocus
        bar.visible(true)
        return bar.target()
    }

    internal fun scrolled(page: TvPage, y: Int) {
        if (visibleTab != null && page === top) bar.visible(y <= 40 || bar.hasFocus())
    }

    /** A page got its content while the focus still waited on the tab: only when the page was chosen, not passed by. */
    internal fun ready(page: TvPage) {
        if (page === top && !stage.covered && (currentFocus == null || !bar.hasFocus() && !page.view.hasFocus())) page.focusFirst()
    }

    internal fun play(o: PlayerSource, startMs: Long? = null, manual: Boolean = false) {
        startActivity(EnginePlayerActivity.intent(this, o, startMs, manual))
    }

    override fun dispatchKeyEvent(event: KeyEvent): Boolean {
        // Activity receives unconsumed keys after the IME. A held Back/Esc must pop only one layer.
        if (remoteBack.dispatch(event, ::goBack)) return true
        // Nothing has the focus (a page still loading): any arrow finds something.
        if (event.action == KeyEvent.ACTION_DOWN && currentFocus == null && event.keyCode in KeyEvent.KEYCODE_DPAD_UP..KeyEvent.KEYCODE_DPAD_CENTER) {
            if (focusContent() || bar.hasFocus()) return true
        }
        if (event.action == KeyEvent.ACTION_UP && event.keyCode == KeyEvent.KEYCODE_SEARCH && !stage.covered) {
            select(Tab.SEARCH)
            focusContent()
            return true
        }
        return super.dispatchKeyEvent(event)
    }

    companion object {
        const val PAGE = "page"
        /** Debug only: walk the pages and save a PNG of each under files/shots. */
        const val SHOTS = "shots"
        /** Debug only: sign in to this public Jellyfin demo (user demo, no password) when nothing is saved. */
        const val DEMO = "demo"

        fun intent(context: Context) = Intent(context, EngineTvActivity::class.java)
    }
}

/** 顶部标签栏 (lib/ui/nav/top_tab_bar.dart): ← → walk it, the page changes with it, ↓ goes back into the page. */
private class TabBar(private val app: EngineTvActivity) : FrameLayout(app) {
    private val tabs = LinkedHashMap<EngineTvActivity.Tab, FocusBox>()
    private val clock = app.text(22, 0xEBFFFFFF.toInt(), Tv.MEDIUM)
    private val dot = View(app)
    private var active = EngineTvActivity.Tab.HOME
    private var shown = true

    init {
        clipChildren = false
        clipToPadding = false
        background = GradientDrawable(GradientDrawable.Orientation.TOP_BOTTOM, intArrayOf(0xCC07080B.toInt(), 0x0007080B))
        setPadding(Tv.SAFE, 36, Tv.SAFE, 0)
        addView(ImageView(app).apply { setImageResource(R.mipmap.ic_launcher); clipRound(10f) }, frame(44, 44, top = 4))
        addView(app.row {
            for (t in EngineTvActivity.Tab.entries) if (t != EngineTvActivity.Tab.SEARCH) addView(tab(t), linear(start = if (t.ordinal == 0) 0 else 8))
        }, frame(gravity = Gravity.TOP or Gravity.CENTER_HORIZONTAL))
        addView(app.row {
            addView(app.row {
                background = Tv.round(Tv.PANEL, 26f, 1, Tv.LINE)
                setPadding(18, 0, 18, 0)
                addView(dot, linear(10, 10, end = 12))
                addView(clock)
            }, linear(h = 44))
            addView(search(), linear(52, 52, start = 16))
        }, frame(h = 52, gravity = Gravity.TOP or Gravity.END))
    }

    private fun tab(t: EngineTvActivity.Tab) = FocusBox(app, 26f, zoom = 1.06f, ring = false).apply {
        val words = app.text(24, value = t.label)
        val line = View(app).apply { background = Tv.round(Tv.WHITE, 2f) }
        contentDescription = t.label
        addView(app.column {
            gravity = Gravity.CENTER
            setPadding(26, 0, 26, 0)
            addView(words, linear())
            addView(line, linear(22, 3, top = 4))
        }, frame(h = 52))
        glows = false
        fill = Tv.WHITE
        paint = { focused -> words.typeface = if (focused || t == active) Tv.BOLD else Tv.REGULAR }
        shade = { k ->
            words.setTextColor(Motion.mix(if (t == active) Tv.WHITE else 0x9EFFFFFF.toInt(), Tv.BG, k))
            line.alpha = if (t == active) 1f - k else 0f
        }
        listen(this, t)
    }

    private fun search() = FocusBox(app, 26f, ring = false).apply {
        val glyph = app.icon(Icon.SEARCH, 30)
        val t = EngineTvActivity.Tab.SEARCH
        contentDescription = t.label
        addView(glyph, frame(30, 30, Gravity.CENTER))
        glows = false
        fill = Tv.WHITE
        paint = { background = Tv.round(if (t == active) 0x33FFFFFF else 0x1AFFFFFF, 26f) }
        shade = { k -> glyph.tint(Motion.mix(if (t == active) Tv.WHITE else Tv.TEXT2, Tv.BG, k)) }
        listen(this, t)
    }

    private fun listen(box: FocusBox, t: EngineTvActivity.Tab) {
        tabs[t] = box
        box.onFocus = { if (it) app.browse(t) }
        box.onOpen = {
            if (t != app.visibleTab) app.select(t)
            app.focusContent()
        }
    }

    fun show(t: EngineTvActivity.Tab) {
        active = t
        tabs.values.forEach { it.paint = it.paint; it.shade = it.shade }
    }

    fun target(): View = tabs.getValue(active)

    /** Out of the way of the focus: under an opened page, or while one page takes another's place. */
    fun closed(on: Boolean) { descendantFocusability = if (on) FOCUS_BLOCK_DESCENDANTS else FOCUS_AFTER_DESCENDANTS }

    fun visible(on: Boolean) {
        if (on == shown) return
        shown = on
        animate().translationY(if (on) 0f else -Tv.TOP_BAR.toFloat()).alpha(if (on) 1f else 0f).setDuration(if (FocusBox.animations) Tv.FOCUS_MS else 0).start()
    }

    override fun focusSearch(focused: View, direction: Int): View? {
        val all = tabs.values.toList()
        val at = all.indexOf(focused)
        return when (direction) {
            View.FOCUS_LEFT -> all.getOrNull(at - 1) ?: focused
            View.FOCUS_RIGHT -> all.getOrNull(at + 1) ?: focused
            // The page takes the focus itself: it knows where it was.
            View.FOCUS_DOWN -> { app.focusContent(); app.currentFocus ?: focused }
            else -> focused
        }
    }

    /** 时间 and whether the servers answered when last measured. */
    fun refresh() {
        clock.text = SimpleDateFormat("HH:mm", Locale.ROOT).format(Date())
        val servers = app.browser.visibleServers()
        val online = servers.count { s -> s.lines.any { it.latencyMs != null } }
        dot.visibility = if (servers.isEmpty()) View.GONE else View.VISIBLE
        dot.background = Tv.round(if (online == servers.size) Tv.OK else if (online == 0) Tv.BAD else Tv.WARN, 5f)
    }
}
