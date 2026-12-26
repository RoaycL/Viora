package com.viora.nativeplayer.tv

import android.content.Intent
import android.content.res.Configuration
import android.graphics.drawable.RippleDrawable
import android.content.res.ColorStateList
import android.os.Bundle
import android.util.Log
import android.view.Gravity
import android.view.View
import android.view.inputmethod.InputMethodManager
import android.widget.FrameLayout
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.TextView
import android.widget.Toast
import androidx.activity.ComponentActivity
import androidx.activity.addCallback
import androidx.activity.result.contract.ActivityResultContracts
import androidx.core.view.ViewCompat
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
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
        HOME("首页", Icon.MOVIE_FILTER_OUTLINED), LIBRARY("资源库", Icon.VIDEO_LIBRARY_OUTLINED),
        HISTORY("观看记录", Icon.HISTORY), SETTINGS("设置", Icon.TUNE)
    }

    private class Page(val title: String, val draw: (LinearLayout) -> Unit, var offset: Int = 0, var first: Int = 0)
    private val stack = ArrayList<Page>()
    private var tab = Tab.HOME
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate)
    private var pageJob = SupervisorJob()
    private lateinit var header: LinearLayout
    private lateinit var nav: LinearLayout
    private lateinit var scroll: ScrollView
    private lateinit var content: FrameLayout
    private var grid: androidx.recyclerview.widget.GridLayoutManager? = null
    lateinit var browser: EngineBrowser
        private set
    val downloadDir get() = TvEngine.downloadDir(this)
    val images by lazy { PosterLoader(this, scope, { _, _ -> null }) }

    private val synced: () -> Unit = {
        val state = browser.webDavSync.state
        if (!state.running && !state.failed) runOnUiThread {
            // A changed server list invalidates old account-bound details.
            if (!isDestroyed && !isFinishing && tab != Tab.SETTINGS) select(tab)
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        browser = TvEngine.of(this)
        val imported = TvEngine.importStable(this)
        WindowCompat.setDecorFitsSystemWindows(window, false)
        val root = column()
        root.setBackgroundColor(Tv.BG)
        ViewCompat.setOnApplyWindowInsetsListener(root) { v, insets ->
            val bars = insets.getInsets(WindowInsetsCompat.Type.systemBars() or WindowInsetsCompat.Type.displayCutout() or WindowInsetsCompat.Type.ime())
            v.setPadding(bars.left, bars.top, bars.right, bars.bottom)
            insets
        }
        header = row { setPadding(dp(4), 0, dp(4), 0) }
        nav = row { setBackgroundColor(Tv.INK) }
        content = FrameLayout(this)
        root.addView(header, linear(FILL, dp(54)))
        root.addView(content, linear(FILL, 0, weight = 1f))
        root.addView(nav, linear(FILL))
        setContentView(root)
        onBackPressedDispatcher.addCallback(this) { back() }
        select(Tab.entries.find { it.name == savedInstanceState?.getString("tab") } ?: Tab.HOME)
        imported?.let(::toast)
        browser.webDavSync.listeners.add(synced)
        if (browser.updateManifest.isNotEmpty() && browser.local(SettingsPage.AUTO_UPDATE, true)) {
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
        drawNav()
        ViewCompat.requestApplyInsets(content.rootView)
    }

    // Returning from a browser or a keyboard must not discard a half-written login form.
    private val player = registerForActivityResult(ActivityResultContracts.StartActivityForResult()) { refresh() }
    fun play(intent: Intent) = player.launch(intent)

    override fun onDestroy() {
        if (::browser.isInitialized) browser.webDavSync.listeners.remove(synced)
        pageJob.cancel()
        scope.cancel()
        super.onDestroy()
    }

    private fun select(next: Tab) {
        tab = next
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

    fun page(title: String, build: (LinearLayout) -> Unit) {
        stack.lastOrNull()?.let {
            it.offset = scroll.scrollY
            it.first = grid?.findFirstVisibleItemPosition()?.coerceAtLeast(0) ?: 0
        }
        stack.add(Page(title, build))
        render()
    }

    fun refresh() {
        stack.last().offset = scroll.scrollY
        render()
    }

    fun back() {
        when {
            stack.size > 1 -> { stack.removeAt(stack.lastIndex); render() }
            tab != Tab.HOME -> select(Tab.HOME)
            else -> finish()
        }
    }

    private fun render() {
        pageJob.cancel()
        pageJob = SupervisorJob(scope.coroutineContext[Job])
        currentFocus?.let { getSystemService(InputMethodManager::class.java).hideSoftInputFromWindow(it.windowToken, 0) }
        val top = stack.last()
        header.removeAllViews()
        if (stack.size > 1) header.addView(tool(Icon.ARROW_BACK, "返回", ::back))
        else if (tab == Tab.HOME) header.addView(tool(Icon.PERSON, "我的", ::mine))
        header.addView(label(if (stack.size == 1 && tab == Tab.HOME) "Viora" else top.title, 22, bold = true).apply {
            maxLines = 1
            ellipsize = android.text.TextUtils.TruncateAt.END
            setPadding(dp(10), 0, 0, 0)
        }, linear(0, weight = 1f))
        if (stack.size == 1 && (tab == Tab.HOME || tab == Tab.LIBRARY)) header.addView(tool(Icon.SEARCH, "搜索", ::search))
        if (tab != Tab.SETTINGS && stack.size == 1) header.addView(tool(Icon.REFRESH, "刷新", ::refresh))
        drawNav()
        content.removeAllViews()
        grid = null
        scroll = ScrollView(this).apply { isFillViewport = true }
        content.addView(scroll, FILL, FILL)
        val body = column { setPadding(dp(16), dp(8), dp(16), dp(28)) }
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

    /** A large library needs one bounded, recycling viewport rather than a grid in a ScrollView. */
    fun showGrid(body: LinearLayout, cards: List<MobileCard>) {
        val parent = if (body.parent === scroll) {
            scroll.removeView(body)
            content.removeAllViews()
            column {
                body.setPadding(dp(16), 0, dp(16), dp(4))
                addView(body, linear(FILL))
                content.addView(this, FILL, FILL)
            }
        } else {
            val panel = body.parent as? LinearLayout ?: return
            if (panel.parent !== content) return
            panel.removeViewAt(1)
            stack.last().first = 0
            panel
        }
        grid = null
        if (cards.isEmpty()) {
            parent.addView(label("暂无内容", 16, Tv.TEXT2).apply { gravity = Gravity.CENTER }, linear(FILL, 0, weight = 1f))
        } else {
            val list = posters(cards, horizontal = false)
            grid = list.layoutManager as androidx.recyclerview.widget.GridLayoutManager
            parent.addView(list, linear(FILL, 0, weight = 1f))
            list.scrollToPosition(stack.last().first.coerceAtMost(cards.lastIndex))
        }
    }

    private fun drawNav() {
        nav.removeAllViews()
        val wide = resources.configuration.orientation == Configuration.ORIENTATION_LANDSCAPE
        for (item in Tab.entries) {
            val active = item == tab
            val tone = if (active) Tv.ACCENT else Tv.TEXT2
            nav.addView(label(item.title, if (wide) 14 else 12, tone, active).apply {
                gravity = Gravity.CENTER
                isSelected = active
                val icon = IconDrawable(item.icon, tone, dp(22))
                setCompoundDrawablesWithIntrinsicBounds(if (wide) icon else null, if (wide) null else icon, null, null)
                compoundDrawablePadding = dp(if (wide) 6 else 3)
                touch { select(item) }
            }, linear(0, dp(if (wide) 48 else 64), weight = 1f))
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

    fun toast(message: String) = Toast.makeText(this, message, Toast.LENGTH_LONG).show()
    fun dp(value: Int) = (value * resources.displayMetrics.density).roundToInt()

    fun label(value: String, size: Int = 15, color: Int = Tv.WHITE, bold: Boolean = false) = TextView(this).apply {
        text = value
        textSize = size.toFloat()
        setTextColor(color)
        typeface = if (bold) Tv.BOLD else Tv.REGULAR
    }

    fun View.touch(action: () -> Unit) {
        isFocusable = true
        foreground = RippleDrawable(ColorStateList.valueOf(Tv.GLASS_STRONG), null, Tv.round(Tv.WHITE, dp(12).toFloat()))
        setOnClickListener { action() }
    }

    fun tool(symbol: Icon, title: String, action: () -> Unit) = icon(symbol, dp(24)).apply {
        contentDescription = title
        setPadding(dp(12), dp(12), dp(12), dp(12))
        layoutParams = linear(dp(48), dp(48))
        touch(action)
    }

    fun button(title: String, action: () -> Unit) = label(title, 15, Tv.ACCENT, true).apply {
        gravity = Gravity.CENTER
        minHeight = dp(48)
        setPadding(dp(16), dp(8), dp(16), dp(8))
        background = Tv.round(Tv.GLASS_STRONG, dp(14).toFloat())
        touch(action)
    }

    fun row(title: String, subtitle: String = "", action: () -> Unit): View = row {
        minimumHeight = dp(58)
        setPadding(dp(12), dp(12), dp(12), dp(12))
        addView(column {
            addView(label(title, 16, bold = true))
            if (subtitle.isNotBlank()) addView(label(subtitle, 13, Tv.TEXT2), linear(FILL, top = dp(4)))
        }, linear(0, weight = 1f))
        addView(icon(Icon.CHEVRON_RIGHT, dp(22), Tv.TEXT3))
        touch(action)
    }
}
