package com.viora.nativeplayer.tv

import android.content.Intent
import android.content.res.Configuration
import android.graphics.drawable.GradientDrawable
import android.graphics.drawable.RippleDrawable
import android.graphics.drawable.StateListDrawable
import android.content.res.ColorStateList
import android.os.Bundle
import android.os.SystemClock
import android.util.Log
import android.view.Gravity
import android.view.View
import android.view.inputmethod.InputMethodManager
import android.widget.EditText
import android.widget.FrameLayout
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.TextView
import androidx.activity.ComponentActivity
import androidx.activity.addCallback
import androidx.activity.result.contract.ActivityResultContracts
import androidx.core.view.ViewCompat
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.recyclerview.widget.RecyclerView
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlin.math.roundToInt

/** Handheld shell. Only the visible page owns work. The player shares the TV engine and store. */
internal class MobileActivity : ComponentActivity() {
    private enum class Tab(val title: String, val icon: Icon) {
        HOME("首页", Icon.HOME), LIBRARY("资源库", Icon.VIDEO_LIBRARY_OUTLINED),
        HISTORY("观看记录", Icon.HISTORY), SETTINGS("设置", Icon.TUNE)
    }

    private class Page(val title: String, val draw: (LinearLayout) -> Unit) {
        var offset = 0
        var anchor: PosterAnchor? = null
    }
    private val stack = ArrayList<Page>()
    private val settingsPane by lazy { MobileSettingsPane(this) }
    private var tab = Tab.HOME
    private val splitRoot get() = tab == Tab.SETTINGS && stack.size == 2 && settingsPane.wide
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate)
    private var pageJob = SupervisorJob()
    private lateinit var header: LinearLayout
    private lateinit var nav: LinearLayout
    private lateinit var scroll: ScrollView
    private lateinit var content: FrameLayout
    var viewportHeight = 0
        private set
    private var keyboardVisible = false
    var settingsQuery = ""
    var selectedFeature: String? = null
    private var grid: RecyclerView? = null
    lateinit var browser: EngineBrowser
        private set
    val downloadDir get() = TvEngine.downloadDir(this)
    val images by lazy { PosterLoader(this, scope) }

    private val synced: () -> Unit = {
        val state = browser.webDavSync.state
        if (state.applied) runOnUiThread {
            // A changed server list invalidates old account-bound details.
            if (!isDestroyed && !isFinishing && tab != Tab.SETTINGS) select(tab)
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        browser = TvEngine.of(this)
        browser.probeAllAtStart()
        val imported = TvEngine.importStable(this)
        WindowCompat.setDecorFitsSystemWindows(window, false)
        val root = column()
        root.setBackgroundColor(MOBILE_BG)
        ViewCompat.setOnApplyWindowInsetsListener(root) { v, insets ->
            val bars = insets.getInsets(WindowInsetsCompat.Type.systemBars() or WindowInsetsCompat.Type.displayCutout() or WindowInsetsCompat.Type.ime())
            v.setPadding(bars.left, bars.top, bars.right, bars.bottom)
            keyboardVisible = insets.isVisible(WindowInsetsCompat.Type.ime())
            updateNavVisibility()
            insets
        }
        header = row { setPadding(dp(6), 0, dp(6), 0) }
        // The activity survives rotation and split-screen resizing. Use the space
        // left after cutouts and system bars, without rebuilding a form underneath.
        header.addOnLayoutChangeListener { _, left, _, right, _, oldLeft, _, oldRight, _ ->
            // Never replace navigation children while the root is laying them out.
            if (right - left != oldRight - oldLeft) header.post {
                if (!header.isAttachedToWindow) return@post
                if (tab == Tab.LIBRARY && stack.size == 1) drawHeader()
                drawNav()
            }
        }
        nav = row {
            background = Tv.round(0xF20C0E13.toInt(), 0f, 1, Tv.GLASS)
        }
        content = FrameLayout(this)
        root.addView(FrameLayout(this).apply {
            addView(content, frame(FILL, FILL))
            addView(header, frame(FILL, dp(56)))
        }, linear(FILL, 0, weight = 1f))
        root.addView(nav, linear(FILL))
        setContentView(root)
        onBackPressedDispatcher.addCallback(this) { back() }
        select(Tab.entries.find { it.name == savedInstanceState?.getString("tab") } ?: Tab.HOME)
        imported?.let(::toast)
        browser.webDavSync.listeners.add(synced)
        if (browser.hasUpdateSource && browser.local(SettingsPage.AUTO_UPDATE, true)) {
            scope.launch {
                delay(5_000)
                if (hasWindowFocus()) checkMobileUpdate(automatic = true)
            }
        }
    }

    override fun onSaveInstanceState(outState: Bundle) {
        outState.putString("tab", tab.name)
        super.onSaveInstanceState(outState)
    }

    override fun onConfigurationChanged(newConfig: Configuration) {
        super.onConfigurationChanged(newConfig)
        // Keep the user's current form, scroll position and requests during rotation or resizing.
        if (tab == Tab.SETTINGS) {
            if (stack.size == 1 && settingsPane.wide) render()
            else if (stack.size == 2) drawHeader()
        }
        drawNav()
        ViewCompat.requestApplyInsets(content.rootView)
    }

    // Returning from a browser or a keyboard must not discard a half-written login form.
    private val player = registerForActivityResult(ActivityResultContracts.StartActivityForResult()) { refresh() }
    fun play(intent: Intent) = player.launch(intent)

    private val speak: (String) -> Unit = { toast(it) }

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

    override fun onDestroy() {
        if (::browser.isInitialized) browser.webDavSync.listeners.remove(synced)
        pageJob.cancel()
        scope.cancel()
        super.onDestroy()
    }

    /** How the next page comes in: 1 from the right (opened), -1 from the left (back), 0 fading (another tab), null not at all. */
    private var arriving: Int? = null

    private fun select(next: Tab) {
        tab = next
        settingsQuery = ""
        selectedFeature = null
        stack.clear()
        page(next.title) { body ->
            when (next) {
                Tab.HOME -> home(body)
                Tab.LIBRARY -> library(body)
                Tab.HISTORY -> history(body)
                Tab.SETTINGS -> settingsPage(body)
            }
        }
    }

    fun selectHistory() = select(Tab.HISTORY)
    fun selectLibrary() = select(Tab.LIBRARY)

    fun selectSettingsCategory(title: String, draw: (LinearLayout) -> Unit) {
        stack.subList(1, stack.size).clear()
        stack.add(Page(title, draw))
        render()
    }

    fun page(title: String, build: (LinearLayout) -> Unit) {
        stack.lastOrNull()?.let {
            it.offset = scroll.scrollY
            it.anchor = grid?.posterAnchor()
        }
        stack.add(Page(title, build))
        if (arriving == null) arriving = if (stack.size == 1) 0 else 1
        render()
    }

    fun refresh() {
        stack.last().offset = scroll.scrollY
        stack.last().anchor = null
        render()
    }

    fun back() {
        when {
            splitRoot -> select(Tab.HOME)
            stack.size > 1 -> { stack.removeAt(stack.lastIndex); arriving = -1; render() }
            tab != Tab.HOME -> select(Tab.HOME)
            SystemClock.uptimeMillis() - exitArmedAt < EXIT_CONFIRM_MS -> finish()
            else -> {
                exitArmedAt = SystemClock.uptimeMillis()
                toast("再返回一次退出 Viora")
            }
        }
    }

    /** Home's first Back only warns; a second one within two seconds leaves, as the stable phone app did. */
    private var exitArmedAt = Long.MIN_VALUE / 2

    private fun drawHeader() {
        val home = stack.size == 1 && tab == Tab.HOME
        val child = stack.size > 1 && !splitRoot
        val title = when {
            home -> if (browser.tmdbOn) "" else "Viora"
            child -> stack.last().title
            else -> tab.title
        }
        header.removeAllViews()
        if (child) header.addView(tool(Icon.ARROW_BACK, "返回", ::back))
        if (home) header.addView(tool(Icon.PERSON, "我的", ::mine))
        header.addView(label(title, if (child) 20 else 23, bold = true).apply {
            maxLines = 1
            ellipsize = android.text.TextUtils.TruncateAt.END
            if (home) {
                typeface = Tv.BLACK
                letterSpacing = -0.025f
            }
            setPadding(dp(if (child) 2 else if (home) 7 else 12), 0, 0, 0)
        }, linear(0, weight = 1f))
        if (stack.size == 1 && tab != Tab.SETTINGS) header.addView(tool(Icon.REFRESH, "刷新", ::refresh))
        if (home || stack.size == 1 && tab == Tab.LIBRARY) header.addView(tool(Icon.SEARCH, "搜索", ::search))
        if (stack.size == 1 && tab == Tab.LIBRARY && !browser.settings.parental().enabled) {
            val config = resources.configuration
            if (header.width < dp(365) * config.fontScale) {
                header.addView(tool(Icon.ADD, "添加服务器") { editServer() })
            } else {
                header.addView(leadingIcon(button("添加服务器") { editServer() }, Icon.ADD, 17),
                    linear(start = dp(4), end = dp(8)))
            }
        }
    }

    private fun render() {
        pageJob.cancel()
        pageJob = SupervisorJob(scope.coroutineContext[Job])
        currentFocus?.let { getSystemService(InputMethodManager::class.java).hideSoftInputFromWindow(it.windowToken, 0) }
        if (tab == Tab.SETTINGS && stack.size == 1 && settingsPane.wide) {
            stack.add(Page("播放", ::playbackSettings))
        }
        val top = stack.last()
        val home = stack.size == 1 && tab == Tab.HOME
        val immersive = home && browser.tmdbOn
        val backdrop = header.parent as FrameLayout
        backdrop.background = if (tab == Tab.LIBRARY && stack.size == 1)
            GradientDrawable(GradientDrawable.Orientation.TR_BL, intArrayOf(0xFF2A3153.toInt(), MOBILE_BG, MOBILE_BG, 0xFF261926.toInt()))
        else null
        content.setPadding(0, if (immersive) 0 else dp(56), 0, 0)
        header.background = null
        drawHeader()
        drawNav()
        content.removeAllViews()
        grid = null
        scroll = object : ScrollView(this) {
            override fun onMeasure(widthMeasureSpec: Int, heightMeasureSpec: Int) {
                // The surrounding layout has already taken out system bars, header and navigation.
                viewportHeight = MeasureSpec.getSize(heightMeasureSpec)
                super.onMeasure(widthMeasureSpec, heightMeasureSpec)
            }
        }.apply {
            // Filling a short page remeasures the artwork with the entire viewport as its
            // available height. The remaining rows (including Play) then get zero height.
            isVerticalScrollBarEnabled = false
            if (immersive) {
                val shade = Tv.round(MOBILE_BG, 0f).apply { alpha = 0 }
                header.background = shade
                setOnScrollChangeListener { _, _, y, _, _ -> shade.alpha = (y * 250 / dp(90)).coerceIn(0, 250) }
            }
        }
        val pageView = if (tab == Tab.SETTINGS) settingsPane.wrap(scroll, stack.getOrNull(1)?.title, stack.size) else scroll
        content.addView(pageView, FILL, FILL)
        when (val way = arriving) {
            null -> Unit
            0 -> Motion.fadeIn(pageView)
            else -> Motion.pageIn(pageView, dp(if (way > 0) 32 else -24).toFloat())
        }
        arriving = null
        val body = column {
            setPadding(dp(16), if (home) 0 else dp(6), dp(16), dp(24))
        }
        scroll.addView(body, FILL, WRAP)
        top.draw(body)
        if (top.offset > 0) {
            val parent = scroll
            body.addOnLayoutChangeListener { v, _, _, _, _, _, _, _, _ ->
                if (top.offset > 0 && v.height >= parent.height + top.offset) {
                    parent.scrollTo(0, top.offset)
                    top.offset = 0
                }
            }
        }
    }

    fun clearLibraryGrid() {
        stack.last().anchor = null
        grid?.submitPosters(emptyList())
    }

    /** A large library needs one bounded, recycling viewport rather than a grid in a ScrollView. */
    fun showGrid(body: LinearLayout, cards: List<MobileCard>, incremental: Boolean = false, complete: Boolean = true, more: (() -> Unit)? = null) {
        val page = stack.last()
        fun restore(list: RecyclerView) {
            if (grid !== list) return
            if (more != null && !complete && (page.anchor?.index ?: -1) >= cards.size) {
                // Back from a detail beyond page one. Keep the anchor until
                // enough rows arrive, unless the user starts scrolling.
                list.post { if (grid === list && page.anchor != null) more() }
            } else if (complete || more != null) restoreGrid(page, list)
        }
        val parent = if (body.parent === scroll) {
            scroll.removeView(body)
            content.removeAllViews()
            column {
                // TV shelves allow overscan. A phone grid must stay below the search and sort controls.
                clipChildren = true
                body.setPadding(dp(16), 0, dp(16), dp(4))
                addView(body, linear(FILL))
                content.addView(this, FILL, FILL)
            }
        } else {
            val panel = body.parent as? LinearLayout ?: return
            if (panel.parent !== content) return
            val current = panel.getChildAt(1)
            if (incremental && current is RecyclerView && cards.isNotEmpty()) {
                current.submitPosters(cards) { restore(current) }
                return
            }
            panel.removeViewAt(1)
            if (!incremental) page.anchor = null
            panel
        }
        grid = null
        if (cards.isEmpty()) {
            parent.addView(emptyState(if (tab == Tab.HISTORY) Icon.HISTORY else Icon.VIDEO_LIBRARY_OUTLINED,
                if (tab == Tab.HISTORY) "还没有观看记录" else "暂无内容"), linear(FILL, 0, weight = 1f))
        } else {
            val list = posters(cards, horizontal = false)
            grid = list
            if (more != null) list.onLibraryEnd { if (grid === list) more() }
            parent.addView(list, linear(FILL, 0, weight = 1f))
            restore(list)
            if (!complete && page.anchor != null) list.addOnScrollListener(object : RecyclerView.OnScrollListener() {
                override fun onScrollStateChanged(recyclerView: RecyclerView, newState: Int) {
                    if (newState == RecyclerView.SCROLL_STATE_DRAGGING) page.anchor = null
                }
            })
        }
    }

    private fun restoreGrid(page: Page, list: RecyclerView) {
        page.anchor?.let { list.restorePosters(it) }
        page.anchor = null
    }

    private fun updateNavVisibility() {
        val compactPage = stack.size > 1 && !splitRoot && resources.configuration.screenHeightDp < 480
        nav.visibility = if (keyboardVisible || compactPage) View.GONE else View.VISIBLE
    }

    private fun drawNav() {
        updateNavVisibility()
        nav.removeAllViews()
        val slot = header.width / Tab.entries.size
        val labels = Tab.entries.map {
            label(it.title, 14, if (it == tab) Tv.WHITE else 0x9EFFFFFF.toInt(), it == tab)
        }
        // Landscape can still be narrow in split screen or at large text sizes.
        val wide = resources.configuration.run { screenWidthDp > screenHeightDp } &&
            labels[Tab.LIBRARY.ordinal].paint.measureText(Tab.LIBRARY.title) <= slot - dp(49)
        val labelWidth = slot - if (wide) dp(49) else 0
        for (item in Tab.entries) {
            val active = item == tab
            val caption = labels[item.ordinal]
            nav.addView(LinearLayout(this).apply {
                orientation = if (wide) LinearLayout.HORIZONTAL else LinearLayout.VERTICAL
                gravity = Gravity.CENTER
                isSelected = active
                addView(icon(item.icon, dp(21), caption.currentTextColor).apply {
                    scaleType = ImageView.ScaleType.CENTER
                    if (active) background = Tv.round(0x29A9B6FF, dp(13).toFloat())
                }, linear(dp(44), dp(26)))
                addView(caption.apply {
                    if (!wide) textSize = 13f
                    if (item == Tab.HISTORY && paint.measureText(item.title) > labelWidth) {
                        text = "历史"
                        contentDescription = item.title
                    }
                    maxLines = 1
                    ellipsize = android.text.TextUtils.TruncateAt.END
                }, linear(top = if (wide) 0 else dp(3), start = if (wide) dp(5) else 0))
                touch { if (item != tab || !splitRoot) select(item) }
                minimumHeight = dp(48)
                setPadding(0, dp(7), 0, dp(7))
            }, linear(0, weight = 1f))
        }
    }

    fun work(block: suspend () -> Unit): Job = scope.launch(pageJob) {
        try {
            block()
        } catch (cancelled: CancellationException) {
            throw cancelled
        } catch (failure: Exception) {
            Log.w("VioraEngine", "operation=mobile page=$tab outcome=failed errorCode=${failure.javaClass.simpleName}")
            toast(EngineBrowser.describe(failure))
        }
    }

    /** Work that outlives the page that started it, such as 测速全部; it stops only with the activity. */
    fun detached(block: suspend CoroutineScope.() -> Unit): Job = scope.launch(block = block)

    /** 资源库 itself is on screen, not a page opened from it. */
    val onLibraryRoot get() = tab == Tab.LIBRARY && stack.size == 1

    /** The app's own 提示 above the navigation bar, the same pill as on TV. */
    private val note by lazy {
        ToastView(this, dp(15), dp(320), pad = dp(14)).also {
            findViewById<FrameLayout>(android.R.id.content).addView(it,
                FrameLayout.LayoutParams(WRAP, WRAP, Gravity.BOTTOM or Gravity.CENTER_HORIZONTAL).apply { bottomMargin = dp(104) })
        }
    }

    fun toast(message: String) = note.show(message)
    fun dp(value: Int) = (value * resources.displayMetrics.density).roundToInt()

    fun label(value: String, size: Int = 15, color: Int = Tv.WHITE, bold: Boolean = false) = TextView(this).apply {
        text = value
        textSize = size.toFloat()
        includeFontPadding = false
        setTextColor(color)
        typeface = if (bold) Tv.BOLD else Tv.REGULAR
    }

    fun View.touch(action: () -> Unit) {
        isFocusable = true
        foreground = RippleDrawable(ColorStateList.valueOf(Tv.GLASS_STRONG), null, Tv.round(Tv.WHITE, dp(12).toFloat()))
        Motion.pressable(this)
        setOnClickListener { action() }
    }

    fun tool(symbol: Icon, title: String, action: () -> Unit) = FrameLayout(this).apply {
        contentDescription = title
        layoutParams = linear(dp(48), dp(48))
        val profile = symbol == Icon.PERSON
        addView(icon(symbol, dp(21), if (profile) 0xFFC3C6CE.toInt() else Tv.WHITE).apply {
            scaleType = ImageView.ScaleType.CENTER
            background = Tv.round(if (profile) 0xFF2A2D38.toInt() else 0x650C0E13, dp(18).toFloat(), 1, Tv.GLASS)
        }, frame(dp(35), dp(35), Gravity.CENTER))
        touch(action)
    }

    fun surface(radius: Int = 14) = Tv.round(0xFF1B1C21.toInt(), dp(radius).toFloat(), 1, Tv.GLASS)

    fun styleInput(input: EditText) = with(input) {
        minHeight = dp(48)
        textSize = 15f
        setPadding(dp(12), dp(10), dp(12), dp(10))
        setHintTextColor(0xFFA1A9BF.toInt())
        setTextColor(Tv.WHITE)
        backgroundTintList = null
        background = StateListDrawable().apply {
            addState(intArrayOf(android.R.attr.state_focused), Tv.round(0x1FFFFFFF, dp(9).toFloat(), dp(1), Tv.ACCENT))
            addState(intArrayOf(), Tv.round(Tv.GLASS, dp(9).toFloat(), 1, Tv.LINE))
        }
    }

    fun primary(title: String, action: () -> Unit) = button(title, action).apply {
        setTextColor(Tv.INK)
        background = Tv.round(Tv.ACCENT, dp(14).toFloat())
    }

    fun button(title: String, action: () -> Unit) = label(title, 14, Tv.ACCENT, true).apply {
        gravity = Gravity.CENTER
        minHeight = dp(48)
        setPadding(dp(14), dp(8), dp(14), dp(8))
        background = Tv.round(0x1AA9B6FF, dp(14).toFloat(), 1, 0x29A9B6FF)
        touch(action)
    }

    fun emptyState(symbol: Icon, message: String) = column {
        gravity = Gravity.CENTER
        setPadding(dp(20), dp(24), dp(20), dp(24))
        addView(icon(symbol, dp(32), Tv.ACCENT).apply {
            background = Tv.round(0x18A9B6FF, dp(32).toFloat())
            scaleType = ImageView.ScaleType.CENTER
        }, linear(dp(64), dp(64)))
        addView(label(message, 14, Tv.TEXT2).apply {
            gravity = Gravity.CENTER
            setLineSpacing(dp(4).toFloat(), 1f)
        }, linear(top = dp(14)))
    }

    fun row(title: String, subtitle: String = "", action: () -> Unit) = row(title, subtitle, null, action = action)

    fun row(title: String, subtitle: String, symbol: Icon?, tone: Int = Tv.ACCENT, action: () -> Unit): View =
        rowWithStatus(title, subtitle, symbol, tone, null, action)

    fun rowWithStatus(title: String, subtitle: String, symbol: Icon?, tone: Int, status: TextView?, action: () -> Unit): View = row {
        val compact = subtitle.isBlank()
        val side = dp(if (compact) 28 else 34)
        minimumHeight = dp(if (compact) 54 else 64)
        setPadding(dp(14), dp(10), dp(14), dp(10))
        if (symbol != null) addView(icon(symbol, dp(if (compact) 18 else 20), if (compact) Tv.WHITE else tone).apply {
            scaleType = ImageView.ScaleType.CENTER
            background = if (compact) Tv.round(tone, dp(7).toFloat())
                else Tv.round((tone and 0xFFFFFF) or 0x22_000000, dp(11).toFloat())
        }, linear(side, side, end = dp(12)))
        addView(column {
            addView(label(title, 15, bold = !compact))
            if (subtitle.isNotBlank()) addView(status ?: label(subtitle, 13, 0xFFACB5CB.toInt()), linear(FILL, top = dp(4)))
        }, linear(0, weight = 1f))
        addView(icon(Icon.CHEVRON_RIGHT, dp(18), Tv.TEXT3))
        touch(action)
    }
}

internal const val MOBILE_BG = Tv.BG
private const val EXIT_CONFIRM_MS = 2_000L
