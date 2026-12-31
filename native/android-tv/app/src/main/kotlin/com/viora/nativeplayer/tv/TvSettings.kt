package com.viora.nativeplayer.tv

import android.graphics.Bitmap
import android.text.Editable
import android.text.TextWatcher
import android.view.Gravity
import android.view.View
import android.view.ViewGroup
import android.widget.FrameLayout
import android.widget.ImageView
import android.widget.LinearLayout
import java.io.File
import java.net.URI
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import uniffi.viora_engine.DanmakuColorMode
import uniffi.viora_engine.DanmakuConvert
import uniffi.viora_engine.LanReceiver
import uniffi.viora_engine.SyncMode
import uniffi.viora_engine.UpdateInfo
import uniffi.viora_engine.WebDavConfig
import uniffi.viora_engine.danmakuBuiltinAvailable
import uniffi.viora_engine.danmakuTest
import uniffi.viora_engine.isLanHost
import uniffi.viora_engine.qrMatrix
import uniffi.viora_engine.ratingNormalizeKey
import uniffi.viora_engine.tmdbBuiltinAvailable

/**
 * 设置 (lib/features/settings/settings_page.dart): the categories at the left, what the chosen one
 * holds in a glass panel at the right. Word for word the stable app's, where the choice exists here.
 */
internal class SettingsPage(app: EngineTvActivity) : TvPage(app) {
    enum class Section(val label: String, val icon: Icon) {
        PLAYBACK("播放", Icon.PLAY_CIRCLE_OUTLINE), SKIPPING("片头片尾", Icon.FAST_FORWARD_OUTLINED), DANMAKU("弹幕", Icon.CHAT_OUTLINED),
        SERVERS("媒体服务器", Icon.DNS_OUTLINED), NETWORK("接口与网络", Icon.HUB_OUTLINED), SYNC("同步与备份", Icon.QR_CODE2),
        DISPLAY("界面与窗口", Icon.TUNE), PARENTAL("家长控制", Icon.SHIELD_OUTLINED), ABOUT("关于与更新", Icon.INFO_OUTLINED),
    }

    private val options get() = browser.options
    private val saved get() = browser.settings
    private var section = Section.PLAYBACK
    private var redrawing = false
    private val items = LinkedHashMap<Section, FocusBox>()
    private val list = app.column()
    private val panel = LinesView(app, 44, 44, 44, 44)

    override val view = object : FrameLayout(app) {
        override fun focusSearch(focused: View, direction: Int): View? {
            val at = items.values.indexOf(focused)
            if (at < 0) return super.focusSearch(focused, direction)
            return when (direction) {
                View.FOCUS_UP -> items.values.elementAtOrNull(at - 1) ?: app.barTarget(this@SettingsPage)
                View.FOCUS_DOWN -> items.values.elementAtOrNull(at + 1)
                View.FOCUS_RIGHT -> stops(panel.column).firstOrNull()
                else -> null
            } ?: focused
        }
    }

    init {
        view.clipChildren = false
        list.addView(app.text(48, face = Tv.BLACK, value = "设置").apply { letterSpacing = 2f / 48 }, linear(bottom = 40))
        for (s in Section.entries) list.addView(item(s).also { items[s] = it }, linear(FILL, 68, bottom = 10))
        view.addView(list, frame(340, left = Tv.SAFE, top = Tv.PAGE_TOP))
        panel.above = { app.barTarget(this) }
        panel.aside = { items[section] }
        view.addView(FrameLayout(app).apply {
            background = Tv.round(Tv.GLASS, 24f, 1, Tv.LINE)
            clipRound(24f)
            addView(panel, FILL, FILL)
        }, frame(FILL, FILL, left = Tv.SAFE + 340 + 48, top = Tv.PAGE_TOP, right = Tv.SAFE, bottom = 54))
    }

    private fun item(s: Section) = FocusBox(app, 10f, zoom = 1.03f, ring = false, fromLeft = true).apply {
        glows = false
        contentDescription = s.label
        val glyph = app.icon(s.icon, 28)
        val words = app.text(22, value = s.label)
        addView(app.row {
            setPadding(22, 0, 22, 0)
            addView(glyph, linear(28, 28, end = 16))
            addView(words)
        }, frame(FILL, 68))
        paint = { focused ->
            val chosen = s == section
            background = Tv.round(if (focused) Tv.WHITE else if (chosen) 0x29FFFFFF else 0, 10f)
            val ink = if (focused) Tv.INK else if (chosen) Tv.WHITE else Tv.TEXT2
            glyph.tint(ink)
            words.setTextColor(ink)
            words.typeface = if (chosen) Tv.BOLD else Tv.REGULAR
        }
        onFocus = { if (it && !redrawing) show(s) }
        onOpen = {
            show(s)
            stops(panel.column).firstOrNull()?.requestFocus()
        }
    }

    private val followsSync: () -> Unit = {
        app.runOnUiThread { if (section == Section.SYNC && app.top === this && !stage.covered) draw() }
    }

    override fun start() {
        browser.webDavSync.listeners += followsSync
        draw()
    }

    override fun returned() = draw()

    override fun focusFirst(): Boolean = items.getValue(section).requestFocus()

    override fun back(): Boolean = panel.hasFocus() && items.getValue(section).requestFocus()

    override fun close() {
        flush()
        browser.webDavSync.listeners -= followsSync
        super.close()
    }

    fun open(next: Section) {
        show(next)
        if (app.top === this && !stage.covered) focusFirst()
    }

    private fun show(next: Section) {
        if (next == section && panel.column.childCount > 0) return
        flush()
        section = next
        items.values.forEach { it.paint = it.paint }
        panel.column.removeAllViews()
        panel.scrollTo(0, 0)
        draw()
    }

    // ---- the lines of a category ----

    private fun stops(view: View): List<View> = when {
        view.visibility != View.VISIBLE -> emptyList()
        view.isFocusable && view !is LinesView -> listOf(view)
        view is ViewGroup -> (0 until view.childCount).flatMap { stops(view.getChildAt(it)) }
        else -> emptyList()
    }

    /** Builds the category anew; the focus stays on the same line and button. */
    internal fun draw() {
        val focused = panel.findFocus()
        var line: View? = focused
        while (line != null && line.parent !== panel.column) line = line.parent as? View
        val key = line?.tag
        val at = line?.let { stops(it).indexOf(focused) } ?: -1
        val nth = line?.let { stops(panel.column).indexOf(focused) } ?: -1
        redrawing = true
        panel.still = true
        panel.column.removeAllViews()
        text(section.label, size = 28, face = Tv.BOLD, color = Tv.WHITE)
        when (section) {
            Section.PLAYBACK -> playback()
            Section.SKIPPING -> skipping()
            Section.DANMAKU -> danmaku()
            Section.SERVERS -> servers()
            Section.NETWORK -> network()
            Section.SYNC -> sync()
            Section.DISPLAY -> display()
            Section.PARENTAL -> parental()
            Section.ABOUT -> about()
        }
        if (focused != null) {
            val same = (0 until panel.column.childCount).map(panel.column::getChildAt).firstOrNull { key != null && it.tag == key }?.let(::stops)
            val all = stops(panel.column)
            (same?.getOrNull(at.coerceIn(0, (same.size - 1).coerceAtLeast(0))) ?: all.getOrNull(nth.coerceIn(0, (all.size - 1).coerceAtLeast(0))) ?: items[section])?.requestFocus()
        }
        panel.still = false
        redrawing = false
    }

    private fun text(value: String, top: Int = 0, size: Int = 20, color: Int = Tv.TEXT2, face: android.graphics.Typeface = Tv.REGULAR) =
        panel.add(app.text(size, color, face, lines = 0, value = value, height = if (size <= 20) 1.6f else 0f), top = top)

    private fun small(value: String, top: Int) = text(value, top, 18, Tv.TEXT3)
    private fun heading(value: String) = text(value, 36, 26, Tv.WHITE, Tv.BOLD)

    private fun put(key: String, top: Int, view: View, fill: Boolean = true) =
        panel.add(LineBox(app) { addView(view, linear(if (fill) FILL else WRAP)); tag = key }, top = top)

    // Inline switches and arrows don't go through the asynchronous form handler.
    private fun editSetting(change: () -> Unit) {
        try {
            change()
        } catch (failure: FormException) {
            stage.toast(failure.message.orEmpty())
            draw()
        }
    }

    private fun toggle(title: String, on: Boolean, note: String? = null, top: Int = 20, key: String = title, redraw: Boolean = false, set: (Boolean) -> Unit) =
        put(key, top, SwitchLine(app, title, on, note) { value ->
            editSetting {
                set(value)
                if (redraw) draw()
            }
        })

    private fun <T> pick(label: String, choices: List<Pair<T, String>>, now: T, top: Int = 20, redraw: Boolean = false, set: (T) -> Unit) =
        panel.add(ChoiceRow(app, label, choices, now) {
            set(it)
            if (redraw) draw()
        }.apply { tag = label }, top = top)

    private fun pill(key: String, top: Int, button: PillButton, beside: View? = null) = panel.add(LineBox(app) {
        gravity = Gravity.CENTER_VERTICAL
        tag = key
        addView(button)
        beside?.let { addView(it, linear(0, WRAP, start = 24, weight = 1f)) }
    }, top = top)

    /** 设置项一行: title and note, a state, small buttons and at the end the one that opens it. */
    private fun entry(title: String, note: String?, status: String? = null, top: Int = 12, key: String = title, action: String = "设置", icon: Icon = Icon.TUNE,
        more: List<View> = emptyList(), open: () -> Unit) = panel.add(LineBox(app) {
        tag = key
        gravity = Gravity.CENTER_VERTICAL
        setPadding(24, 14, 14, 14)
        background = Tv.round(0x0DFFFFFF, 14f)
        addView(app.column {
            addView(app.text(22, lines = 2, value = title))
            if (!note.isNullOrEmpty()) addView(app.text(18, Tv.TEXT3, lines = 3, value = note), linear(FILL, top = 4))
        }, linear(0, WRAP, weight = 1f, end = 16))
        if (status != null) addView(app.text(18, Tv.TEXT2, value = status), linear(end = 16))
        for (view in more) addView(view, linear(end = 12))
        addView(SmallIcon(app, icon, action + title, label = action, run = open))
    }, top = top)

    private fun arrow(up: Boolean, name: String, on: Boolean, run: () -> Unit) =
        SmallIcon(app, if (up) Icon.ARROW_UPWARD else Icon.ARROW_DOWNWARD, if (up) "上移 $name" else "下移 $name") { if (on) editSetting(run) }.apply { alpha = if (on) 1f else 0.55f }

    private fun <T> List<T>.moved(at: Int, by: Int) = toMutableList().apply { add(at + by, removeAt(at)) }

    // ---- boxes that save by themselves ----

    private class Typing(val job: Job, val save: () -> Unit)
    private val typing = HashMap<String, Typing>()

    private fun typed(key: String, label: String, value: String, hint: String, helper: String? = null, save: (String) -> Unit): Field {
        val field = Field(app, label, value, hint, plain = true, helper = helper)
        var last = value
        fun store() {
            typing.remove(key)?.job?.cancel()
            val now = field.value.trim()
            if (now == last) return
            last = now
            try {
                save(now)
            } catch (wrong: FormException) {
                stage.toast(wrong.message.orEmpty())
            }
        }
        field.box.addTextChangedListener(object : TextWatcher {
            override fun beforeTextChanged(s: CharSequence?, start: Int, count: Int, after: Int) = Unit
            override fun onTextChanged(s: CharSequence?, start: Int, before: Int, count: Int) = Unit
            override fun afterTextChanged(s: Editable?) {
                typing.remove(key)?.job?.cancel()
                typing[key] = Typing(scope.launch { delay(800); store() }, ::store)
            }
        })
        return field
    }

    /** What was typed last is kept, also when the page goes away. */
    private fun flush() { for (one in typing.values.toList()) one.save() }

    // ---- dialogs with boxes ----

    private fun pair(left: View, right: View) = app.row {
        gravity = Gravity.TOP
        addView(left, linear(0, WRAP, weight = 1f, end = 20))
        addView(right, linear(0, WRAP, weight = 1f))
    }

    /** [onSave] says whether the dialog may close. */
    private fun form(title: String, about: String, label: String, vararg fields: View, onSave: suspend () -> Boolean) = stage.dialog(title, about) { close ->
        fields.forEachIndexed { i, field -> addView(field, linear(FILL, top = if (i == 0) 28 else 20)) }
        var saving = false
        lateinit var save: PillButton
        save = PillButton(context, label, Icon.CHECK) {
            if (saving) return@PillButton
            saving = true
            save.label = "保存中…"
            scope.launch {
                try {
                    if (onSave()) {
                        close()
                        draw()
                    }
                } catch (cancelled: CancellationException) {
                    throw cancelled
                } catch (failure: Exception) {
                    stage.toast(EngineBrowser.describe(failure))
                } finally {
                    saving = false
                    save.label = label
                }
            }
        }
        addView(stage.run { buttons(PillButton(context, "取消", onPress = close), save) })
        stops(fields[0]).firstOrNull()
    }

    private fun describe(failure: Throwable) = EngineBrowser.describe(failure).lineSequence().first()

    /** Runs the test after saving: what was typed is kept whatever the answer. */
    private suspend fun tested(failed: String, test: suspend () -> String) = stage.toast(try {
        test()
    } catch (cancelled: CancellationException) {
        throw cancelled
    } catch (failure: Exception) {
        failed + describe(failure)
    })

    // ---- 播放 ----

    private fun mb(size: Int) = if (size >= 1024) "${size / 1024} GB" else "$size MB"

    private fun playback() {
        val o = options
        toggle("播放预加载", o.preload, "在详情页停留时提前准备播放信息并预热视频；剧集看到 85% 时预加载下一集。会多用少量流量", top = 20, redraw = true) { o.preload = it }
        if (o.preload) pick("起播预热量（按下播放前提前读取的数据：片头、续播位置、片尾索引）", PlaybackOptions.WARMS.map { it to "$it MB" }, o.warmMb) { o.warmMb = it }
        pick("播放缓冲上限（边播边预读的最大数据量；电视内存有限，实际最多使用应用可用内存的 25%、预读 10 分钟）",
            PlaybackOptions.BUFFERS.map { it to mb(it) }, o.bufferMb) { o.bufferMb = it }
        pick("资源排序（一部片有多个版本时默认选哪个；播放失败自动换源也按这个顺序。这部剧上次用的服务器始终排最前）",
            SourceOrder.entries.map { it to it.label }, o.order, redraw = true) { o.order = it }
        if (o.order == SourceOrder.SERVER) {
            val servers = browser.visibleServers()
            pill("pinned", 12, PillButton(app, "优先的服务器：${servers.firstOrNull { it.id == o.pinnedServer }?.let(::nameOf) ?: "未选择"}", Icon.DNS_OUTLINED) {
                if (servers.isEmpty()) stage.toast("还没有添加服务器")
                else stage.choose("优先使用哪台服务器", servers.map { it.id to nameOf(it) }, o.pinnedServer) { o.pinnedServer = it; draw() }
            })
        }
        pick("默认字幕（片子里有这种语言时起播自动选上，内封字幕优先；没有就沿用片源默认的字幕）", SubtitleDefault.entries.map { it to it.label }, o.subtitle) { o.subtitle = it }
        toggle("连续自动播放 3 集后询问「还在观看吗？」", o.askStillWatching, "中间没有任何按键 / 点击时暂停并询问，避免睡着了一直播下去") { o.askStillWatching = it }
        pick("快进 / 快退步长（播放时按左右键跳过的秒数）", PlaybackOptions.SEEKS.map { it to "$it 秒" }, o.seekSeconds) { o.seekSeconds = it }
        toggle("自动帧率切换", o.autoFrameRate, "按片源帧率切换电视刷新率（如 23.976 / 24 / 25Hz），避免画面卡顿") { o.autoFrameRate = it }
        toggle("隧道播放", o.tunneling, "部分电视盒子音画同步更好；出现黑屏或卡顿时请关闭") { o.tunneling = it }
        toggle("关闭播放器后清除播放缓存", o.clearCacheOnExit, "退出播放时删除磁盘缓存文件和预加载的数据（连播下一集时保留）") { o.clearCacheOnExit = it }
        val size = PlayCache.size(app)
        entry("立即清除播放缓存", if (size > 0) "当前占用 ${PlayerRules.size(size)}" else "删除磁盘缓存文件和预加载的数据", action = "清除", icon = Icon.CLEANING_SERVICES_OUTLINED) {
            PlayCache.clear(app)
            stage.toast("播放缓存已清除")
            draw()
        }
    }

    // ---- 片头片尾 ----

    private fun skipping() {
        val skips = options.skips
        val sources = saved.segments()
        text("播放时出现「跳过片头」「下一集」按钮，按确定键即可跳过。数据按下面的优先级取第一个有效的来源。", 20)
        val modes = SkipMode.entries.map { it to it.label }
        pick("片头", modes, skips.intro, 24) { options.skips = options.skips.copy(intro = it) }
        pick("前情提要", modes, skips.recap) { options.skips = options.skips.copy(recap = it) }
        pick("片尾（有下一集且片尾直到结尾时播放下一集，否则跳到片尾结束处）",
            listOf(SkipMode.AUTO to "自动下一集", SkipMode.BUTTON to "显示按钮", SkipMode.OFF to "关闭"), skips.credits) { options.skips = options.skips.copy(credits = it) }
        toggle("每部剧第一集不自动跳过片头", skips.firstEpisodeException, "第 1 季第 1 集只显示按钮，第一次看可以完整欣赏片头") { options.skips = options.skips.copy(firstEpisodeException = it) }

        heading("数据来源（从上到下优先）")
        val marks = browser.markCount
        entry("⓪ 手动标记（最优先）", if (marks == 0) "播放时在菜单 →「片头片尾标记」里以当前位置标记片头 / 片尾，剧集同一季各集通用"
            else "已标记 $marks 部剧 / 电影。播放时在菜单 →「片头片尾标记」里修改或清除", top = 14, key = "marks",
            action = if (marks == 0) "说明" else "全部清除", icon = if (marks == 0) Icon.INFO_OUTLINED else Icon.DELETE_OUTLINE) {
            if (marks == 0) stage.toast("在播放时打开菜单 →「片头片尾标记」，以当前播放位置标记")
            else stage.confirm("清除所有手动标记？", "已标记的 $marks 部剧 / 电影要重新标记。", "全部清除", Icon.DELETE_OUTLINE, danger = true) {
                browser.clearMarks()
                stage.toast("已清除所有手动标记")
                draw()
            }
        }
        toggle("① 媒体服务器标记", sources.serverMarkers, "Emby 4.8+ 的章节标记、Jellyfin 10.10+ 的媒体片段（含 Intro Skipper 插件）。最准确，始终最优先") { saved.saveSegments(saved.segments().copy(serverMarkers = it)) }
        val on = sources.sources.filter { it.enabled }.mapNotNull { DATABASES[it.id]?.name }
        text("② 第三方数据库：${if (on.isEmpty()) "未启用" else on.joinToString(" → ")}（在「设置 → 接口与网络」里填写 Key、调整顺序）", 20)
        toggle("③ 章节名识别（兜底）", sources.chapterNames, "以上都没有数据时，把名为 OP / Opening / 片头、ED / Ending / 片尾 的章节当作片头片尾") { saved.saveSegments(saved.segments().copy(chapterNames = it)) }
    }

    // ---- 弹幕 ----

    private fun danmaku() {
        val now = saved.danmaku
        val o = options
        text("播放时按「剧名 + 季 + 集」自动匹配。手动匹配后，同一季后面的集会记住。", 20)
        toggle("播放时显示弹幕", now.enabled, "关闭后仍可在播放菜单里临时打开") { on -> browser.editDanmaku { copy(enabled = on) } }
        danmakuServers(now)
        heading("显示与过滤")
        pick("每集弹幕数量上限（超出时按全片等比例随机剔除）", PlaybackOptions.COUNTS.map { it to if (it == 0) "不限" else "$it" }, o.danmakuCount) { o.danmakuCount = it }
        pick("字号", PlaybackOptions.DANMAKU_FONTS, o.danmakuFont) { o.danmakuFont = it }
        pick("不透明度", PlaybackOptions.DANMAKU_OPACITIES, o.danmakuOpacity) { o.danmakuOpacity = it }
        pick("显示区域（滚动弹幕占屏幕的比例）", PlaybackOptions.DANMAKU_AREAS, o.danmakuArea) { o.danmakuArea = it }
        pick("滚动速度", PlaybackOptions.DANMAKU_SPEEDS, o.danmakuSpeed) { o.danmakuSpeed = it }
        toggle("显示顶部 / 底部弹幕", o.danmakuFixed) { o.danmakuFixed = it }
        pick("繁简转换", listOf(DanmakuConvert.NONE to "保持原样", DanmakuConvert.T2S to "转简体", DanmakuConvert.S2T to "转繁体"), o.convert) { o.convert = it }
        pick("弹幕颜色", listOf(DanmakuColorMode.NONE to "保持原样", DanmakuColorMode.WHITE to "全部纯白", DanmakuColorMode.PARTIAL to "部分彩色", DanmakuColorMode.ALL to "全部彩色"), o.colors) { o.colors = it }
        entry("屏蔽词", "弹幕内容屏蔽词、搜索结果屏蔽词", if (o.blockedCount == 0) "未设置" else "${o.blockedCount} 个", top = 20) {
            val words = Field(app, "弹幕内容屏蔽词（包含这些词的弹幕不显示）", o.blockWords, "剧透,前方高能")
            val search = Field(app, "搜索结果屏蔽词（不想匹配到的版本）", o.searchBlockWords, "解说,手语,字幕助听")
            form("屏蔽词", "多个关键词用逗号分隔", "保存", words, search) {
                o.saveBlockWords(words.value, search.value)
                stage.toast("屏蔽词已保存")
                true
            }
        }
    }

    private fun danmakuServers(now: EngineSettings.Danmaku) {
        heading("弹幕源")
        val builtin = danmakuBuiltinAvailable()
        if (builtin) toggle("内置弹幕源（弹弹play）", now.useBuiltin, "启用自定义源后优先使用，匹配不到时再用内置源", top = 14, redraw = true) { on ->
            browser.editDanmaku { copy(useBuiltin = on) }
        } else small("此版本未内置弹弹play，可添加自定义弹幕源。", 12)
        if (now.activeServers.isEmpty() && !(builtin && now.useBuiltin))
            text("当前没有启用的弹幕源。", 12, color = Tv.WARN)
        fun edit(i: Int) {
            val address = now.servers.getOrNull(i)
            val field = Field(app, "服务器地址", address.orEmpty(), "https://example.com/token", secret = true)
            val title = if (address == null) "添加弹幕源" else "编辑弹幕源 ${i + 1}"
            val test = i !in now.disabledServers
            form(title, "填写自部署的 danmu_api 地址，例如 https://域名/token。" +
                if (address != null) "清空地址并保存即可删除。" else "", if (test) "保存并测试" else "保存", field) {
                val raw = field.value.trim()
                if (test && raw.isNotEmpty()) {
                    val url = now.replace(i, raw).servers[i]
                    try {
                        danmakuTest(url)
                    } catch (failure: uniffi.viora_engine.EngineException) {
                        stage.toast("连接失败：" + describe(failure))
                        return@form false
                    }
                    if (!field.isAttachedToWindow) return@form false
                    if (field.value.trim() != raw) throw FormException("地址已变更，请重新测试")
                }
                browser.editDanmaku(now.servers) { replace(i, raw) }
                stage.toast(if (raw.isEmpty()) "已删除弹幕源" else "已保存弹幕源")
                true
            }
        }
        now.servers.forEachIndexed { i, address ->
            val label = "自定义弹幕源 ${i + 1}"
            val toggle = SmallSwitch(app, label, i !in now.disabledServers) { on ->
                editSetting {
                    browser.editDanmaku(now.servers) { switch(i, on) }
                    draw()
                }
            }
            entry(label, EngineSettings.Danmaku.host(address), key = "danmaku:$i", action = "编辑", icon = Icon.EDIT, more = listOf(toggle)) { edit(i) }
        }
        if (now.servers.size < EngineSettings.Danmaku.LIMIT)
            entry("添加弹幕源", "最多 ${EngineSettings.Danmaku.LIMIT} 个自定义源", key = "danmaku:add", action = "添加", icon = Icon.ADD) { edit(now.servers.size) }
        else small("自定义弹幕源已达上限（${EngineSettings.Danmaku.LIMIT} 个）。", 12)
    }

    // ---- 媒体服务器 ----

    private val syncing = HashSet<String>()

    private fun servers() {
        val o = options
        fun renamed(save: () -> Unit) { save(); browser.reconnect() }
        put("ua", 20, typed("ua", "播放 UA（自定义后以此 UA 播放；服务器里单独设置的优先）", saved.userAgent, browser.identity.userAgent) { renamed { saved.userAgent = it } })
        put("names", 20, pair(
            typed("client", "客户端名称（上报给 Emby / Jellyfin）", o.clientName, browser.identity.clientName) { renamed { o.clientName = it } },
            typed("device", "设备名称", o.deviceName, browser.deviceName) { renamed { o.deviceName = it } },
        ))
        toggle("API 与图片请求也使用播放 UA", o.uaForApi, "默认只有视频流使用播放 UA") { renamed { o.uaForApi = it } }

        val servers = browser.visibleServers()
        fun none() = text("还没有添加服务器", 20, 22, Tv.MUTED)
        heading("参与全局搜索")
        small("关闭后，该服务器的本地索引和在线结果都不出现在全局搜索里。", 14)
        if (servers.isEmpty()) none()
        servers.forEachIndexed { i, s ->
            val key = "search_excluded.${s.id}"
            toggle(nameOf(s), !browser.local(key), kindName(s.kind), if (i == 0) 20 else 10, "search:${s.id}") {
                browser.setLocal(key, !it)
            }
        }
        heading("参与同片查找")
        small("详情页和播放器会在勾选的服务器上查找同一部作品的版本和分集。关闭后仍可直接浏览该服务器。", 14)
        if (servers.isEmpty()) none()
        servers.forEachIndexed { i, s ->
            val note = listOfNotNull(kindName(s.kind), s.lines.firstOrNull()?.url).joinToString(" · ")
            toggle(nameOf(s), s.aggregate, note, if (i == 0) 20 else 10, "aggregate:${s.id}") { browser.setAggregate(s.id, it) }
        }
        heading("本地索引")
        small("在本机保存一份片库目录，用于首字母搜索、单字搜索和跨服务器查找同一部片。启动后只同步新增内容，每 30 天完整同步一次。偶尔用、片库特别大或同步总出错的服务器可以关掉：关掉后删除它的本地索引，仍可参与在线搜索和同片查找。", 14)
        if (servers.isEmpty()) none()
        servers.forEachIndexed { i, s ->
            toggle(nameOf(s), s.indexEnabled, if (s.id in syncing) "正在同步…" else if (s.indexEnabled) "已开启" else "已关闭", if (i == 0) 20 else 10, "index:${s.id}") { on ->
                if (!syncing.add(s.id)) return@toggle draw()
                run {
                    try {
                        val job = launch { browser.setIndexed(s.id, on) }
                        delay(50)
                        if (job.isActive) draw()
                        job.join()
                    } finally {
                        syncing -= s.id
                        if (section == Section.SERVERS) draw()
                    }
                }
            }
        }
    }

    // ---- 接口与网络 ----

    private class Database(val name: String, val about: String, val address: String)

    private fun network() {
        small("在这里管理元数据、字幕等服务的 API Key 和地址。哪些服务走反向代理，统一在下面的「反向代理」里设置。", 20)
        proxy()
        tmdb()
        ratings()
        subtitles()
        databases()
        heading("应用更新")
        put("manifest", 14, typed("manifest", "自定义更新地址（latest.json）", browser.updateManifest, "https://example.com/viora/latest.json", browser.updateManifestHint) { browser.updateManifest = it })
    }

    private fun proxy() {
        heading("反向代理")
        put("proxy", 14, typed("proxy", "完整地址（emby-reverse-proxy-go，留空关闭）", saved.proxyBase, "https://embyproxy.example.com/proxy/",
            "下面勾选的服务和服务器线路经过这个代理。示例：https://emby.a.com → …/proxy/https/emby.a.com/443") {
            saved.proxyBase = proxyAddress(it)
            browser.reconnect()
            app.renew()
        })

        // A switch needs the address first; services that carry keys need it to be https.
        fun through(id: String, label: String, note: String, on: Boolean, https: Boolean = false, top: Int = 10, set: (Boolean) -> Unit) =
            toggle(label, on && saved.proxyBase.isNotEmpty(), note, top, "through:$id", redraw = true) {
                flush()
                if (it && saved.proxyBase.isEmpty()) stage.toast("请先填写上面的反向代理地址")
                else if (it && https && !saved.proxyBase.startsWith("https://", true)) stage.toast("这项需要 HTTPS 的反向代理地址")
                else set(it)
            }

        text("经过反向代理的服务", 24, color = Tv.TEXT3)
        small(if (saved.proxyBase.isNotEmpty()) "打开的服务经上面的地址访问；国内直连不稳定的服务打开即可。内网地址始终直连。" else "先填写上面的地址，才能打开下面的开关。", 8)
        through("tmdb", "TMDB", "元数据、推荐和图片（image.tmdb.org）", saved.tmdb.useProxy, top = 14) { saved.tmdb = saved.tmdb.copy(useProxy = it) }
        through("ratings", "外部评分", "OMDb、Trakt、MDBList（IMDb / 烂番茄 / Metacritic）", saved.ratingsProxied, https = true) { saved.ratingsProxied = it }
        through("segments", "片头片尾数据库", "TheIntroDB 等第三方片头片尾数据", saved.segments().useProxy) { saved.saveSegments(saved.segments().copy(useProxy = it)) }
        through("update", "应用更新", "检查和下载更新", browser.local(UPDATE_PROXY)) { browser.setLocal(UPDATE_PROXY, it) }
        for (server in browser.visibleServers()) for (line in server.lines) {
            val lan = hostOf(line.url)?.let(::isLanHost) == true
            through("${server.id}/${line.id}", "${nameOf(server)} · ${line.name}", if (lan) "局域网地址始终直连" else line.url, line.proxied && !lan) {
                if (lan) stage.toast("局域网地址始终直连") else browser.setLineProxied(server.id, line.id, it)
            }
        }
    }

    private fun tmdb() {
        val builtin = tmdbBuiltinAvailable()
        val now = saved.tmdb
        heading("TMDB（元数据、推荐、中文标题）")
        text(if (builtin) "已内置 TMDB 读取令牌，可直接使用；填写自己的令牌后优先使用你的。" else "首页推荐、详情页演职员 / 相似推荐，以及媒体库不是中文时的标题简介补全，都来自 TMDB。", 14)
        entry("TMDB API", now.baseUrl.ifEmpty { "api.themoviedb.org" }, if (now.apiKey.isNotEmpty()) "使用自己的令牌" else if (builtin) "使用内置令牌" else "未配置", 20) {
            val key = Field(app, "API Key 或读取令牌", now.apiKey, secret = true)
            val address = Field(app, "自定义 API 地址（可留空，也可以填自建的 TMDB 反代）", now.baseUrl, "https://api.themoviedb.org/3", plain = true)
            form("TMDB API", if (builtin) "已内置读取令牌，可留空直接使用；填写自己的令牌后优先使用你的。" else "填写 TMDB 的 API Key 或读取令牌（themoviedb.org → 设置 → API）。", "保存并测试", key, address) {
                saved.tmdb = saved.tmdb.copy(apiKey = key.value, baseUrl = address.value)
                app.renew()
                if (key.value.isBlank() && !builtin) stage.toast("已清除 TMDB 设置")
                else tested("已保存，但 TMDB 连接失败：") { browser.testTmdb(); "TMDB 连接成功" }
                true
            }
        }
    }

    private fun ratings() {
        heading("评分（OMDb / Trakt / MDBList）")
        text("进入详情页时按作品 ID 查询。几个服务都给出同一种评分（如 IMDb）时，只显示排在前面的服务的，可以用箭头调整顺序。年龄分级是参考信息，不是详细家长指南。", 14)
        val all = saved.ratings()
        all.forEachIndexed { i, p ->
            val (name, title, address) = when (p.id) {
                "omdb" -> Triple("OMDb", "OMDb · IMDb / 烂番茄 / Metacritic", "https://www.omdbapi.com/")
                "trakt" -> Triple("Trakt", "Trakt 社区评分", "https://api.trakt.tv")
                else -> Triple("MDBList", "MDBList · 电影和剧集的 IMDb / 烂番茄 / Metacritic / Trakt", "https://api.mdblist.com")
            }
            fun move(by: Int) { saved.saveRatings(saved.ratings().moved(i, by)); draw() }
            entry(title, p.baseUrl.ifEmpty { address }, if (p.configured) "已配置" else "未配置", if (i == 0) 20 else 12, "rating:${p.id}", more = listOf(
                arrow(true, name, i > 0) { move(-1) }, arrow(false, name, i < all.lastIndex) { move(1) },
                SmallSwitch(app, "$name 评分", p.enabled && p.configured) { on ->
                    editSetting {
                        if (on && !p.configured) stage.toast("请先填写凭据") else saved.saveRatings(all.map { if (it.id == p.id) it.copy(enabled = on) else it })
                        draw()
                    }
                },
            )) { editRating(p, name, address) }
        }
        toggle("同步评分凭据", saved.ratingsSyncKeys(), "将自行填写的 Key 和 Client ID 加入配置同步；默认只同步开关与地址") { saved.setRatingsSyncKeys(it) }
    }

    private fun editRating(p: EngineSettings.RatingService, name: String, address: String) {
        val key = Field(app, if (p.id == "trakt") "Trakt Client ID" else "$name API Key", p.apiKey, secret = true, helper = if (p.builtIn) "留空使用构建时配置的凭据" else "留空清除凭据")
        val url = Field(app, "API 地址（可填写 HTTPS 反代，留空恢复默认）", p.baseUrl, address, plain = true)
        form("$name 评分", when (p.id) {
            "omdb" -> "填写 OMDb Key，也可以粘贴申请邮件里的示例链接。用于 IMDb、烂番茄和 Metacritic 评分。"
            "trakt" -> "填写 Trakt 应用的 Client ID，公开评分无需登录，也无需 Client Secret。"
            else -> "在 mdblist.com 登录后，到 Preferences 页面的 API Access 生成 Key（免费，每天约 1000 次）。电影和剧集都有 IMDb、烂番茄、Metacritic、Trakt 评分。和 OMDb 同时开启时，同一来源只显示排在前面的那个。"
        }, "保存并测试", key, url) {
            if (!httpsAddress(url.value)) return@form false
            val typed = key.value.trim()
            val normal = if (typed.isEmpty()) "" else runCatching { ratingNormalizeKey(p.provider, typed) }.getOrNull()
            if (normal == null) {
                stage.toast("请检查 Key")
                return@form false
            }
            val next = p.copy(apiKey = normal, baseUrl = url.value.trim(), enabled = normal.isNotEmpty() || p.builtIn)
            saved.saveRatings(saved.ratings().map { if (it.id == p.id) next else it })
            if (!next.configured) stage.toast("$name 凭据已清除")
            else tested("配置已保存；连接测试暂不可用：") { browser.testRating(p.provider)?.let { "配置已保存；$it" } ?: "$name 连接成功" }
            true
        }
    }

    /** An address that will carry a key: https, without an account or a query. Empty is the usual one. */
    private fun httpsAddress(typed: String): Boolean {
        val text = typed.trim()
        val url = runCatching { URI(text) }.getOrNull()
        if (text.isEmpty() || url != null && url.scheme.equals("https", true) && !url.host.isNullOrEmpty() && url.userInfo == null && url.query == null && url.fragment == null) return true
        stage.toast("API 地址需要是 https:// 开头、不带账号密码和参数的地址")
        return false
    }

    private fun subtitles() {
        heading("在线字幕")
        text("播放时「字幕 → 在线搜索字幕」会查下面的来源，下载后直接在本机加载，不写入服务器。", 14)
        val now = saved.subtitles
        entry("射手网（伪）", "中文字幕最全；需要自己的 token（assrt.net 注册后在用户中心领取）", if (now.assrtToken.isNotEmpty()) "已填写 token" else "未填写", 20) {
            val token = Field(app, "API token", now.assrtToken, secret = true)
            form("射手网（伪）", "在 assrt.net 注册登录后，到用户中心复制 32 位的 API token。留空保存即停用。", "保存并测试", token) {
                saved.subtitles = saved.subtitles.copy(assrtToken = token.value)
                if (token.value.isBlank()) stage.toast("已停用射手网（伪）")
                else tested("已保存，但连接失败：") { browser.testAssrt()?.let { "射手网（伪）连接成功：每分钟可请求 $it 次" } ?: "射手网（伪）连接成功" }
                true
            }
        }
        entry("OpenSubtitles", "英文等外语字幕最全；不登录每天约 5 次下载，登录自己的账号后更多",
            if (now.osUsername.isNotEmpty() && now.osPassword.isNotEmpty()) "已登录 ${now.osUsername}" else "匿名使用") {
            val user = Field(app, "用户名（不是邮箱）", now.osUsername, plain = true)
            val password = Field(app, "密码", now.osPassword, secret = true)
            form("OpenSubtitles 账号（可选）", "不登录也能用，但每天只能下载约 5 次。在 opensubtitles.com 免费注册后填在这里，下载次数更多。用户名和密码都留空即退出登录。", "保存并测试", user, password) {
                saved.subtitles = saved.subtitles.copy(osUsername = user.value, osPassword = password.value)
                if (user.value.isBlank() || password.value.isEmpty()) stage.toast("OpenSubtitles 将匿名使用")
                else tested("已保存，但登录失败：") { browser.testOpenSubtitles(); "OpenSubtitles 登录成功" }
                true
            }
        }
    }

    private fun databases() {
        heading("片头片尾数据库")
        text("媒体服务器没有片头片尾标记时，按下面的顺序查询（取第一个有数据的）。", 14)
        val now = saved.segments()
        now.sources.forEachIndexed { i, p ->
            val base = DATABASES[p.id] ?: return@forEachIndexed
            val must = p.id == "publicmetadb"
            fun replace(next: EngineSettings.SegmentSource) = saved.segments().let { s -> saved.saveSegments(s.copy(sources = s.sources.map { if (it.id == p.id) next else it })) }
            fun move(by: Int) { saved.segments().let { s -> saved.saveSegments(s.copy(sources = s.sources.moved(i, by))) }; draw() }
            entry("${"①②③④⑤⑥"[i]} ${base.name}", base.about, if (p.apiKey.isNotEmpty()) "已填写 Key" else if (must) "未填写 Key" else null, if (i == 0) 20 else 12, "database:${p.id}", more = listOf(
                arrow(true, base.name, i > 0) { move(-1) }, arrow(false, base.name, i < now.sources.lastIndex) { move(1) },
                SmallSwitch(app, base.name, p.enabled) { on ->
                    editSetting {
                        if (on && must && p.apiKey.isEmpty()) stage.toast("PublicMetaDB 需要先点「设置」填写 API Key") else replace(p.copy(enabled = on))
                        draw()
                    }
                },
            )) {
                val key = Field(app, if (must) "API Key（必填）" else "API Key（可选）", p.apiKey, secret = true)
                val url = Field(app, "API 地址（可改为自建反代，留空恢复默认）", p.baseUrl, base.address, plain = true)
                form(base.name, if (must) "必须填写 API Key：在 PublicMetaDB 网站的「设置 → API」里生成。" else "公开读取不需要 Key；有 Key 时可获得更高的请求额度。", "保存", key, url) {
                    if (!httpsAddress(url.value)) return@form false
                    val typed = key.value.trim()
                    // It is of no use without a key, and wanted once one is typed.
                    replace(p.copy(apiKey = typed, baseUrl = url.value.trim(), enabled = if (must) typed.isNotEmpty() && (p.enabled || p.apiKey.isEmpty()) else p.enabled))
                    stage.toast("${base.name} 已保存")
                    true
                }
            }
        }
        small("API Key 加密保存在这台设备上，不写入普通配置文件。", 12)
    }

    // ---- 同步与备份 ----

    private fun sync() {
        text("在电视上输入服务器地址、密码、Key 很麻烦：打开「接收配置」，用手机扫码填写，或在 Windows 版 Viora 里「发送到电视」，一次把所有配置推过来。", 20)
        entry("接收配置", "显示二维码：手机扫码填写，或 Windows 发送过来", top = 24, open = ::receive)
        val runner = browser.webDavSync
        val c = browser.webDav()
        val now = runner.state
        val set = c.url.isNotEmpty()
        val on = runner.enabled
        val host = hostOf(c.url) ?: c.url
        val note = if (!set) "把全部配置存到 WebDAV（坚果云、群晖、Alist 等），多台设备自动保持一致"
            else if (!on) "已关闭，不再同步（$host，设置保留，打开开关即可继续）"
            else listOfNotNull(host, if (runner.auto) "自动同步" else "手动同步", "已加密".takeIf { c.passphrase.isNotEmpty() },
                now.message?.let { (if (now.atMs > 0) PlayerRules.ago(now.atMs) + "：" else "") + it }).joinToString(" · ")
        fun run(mode: SyncMode) = run {
            stage.toast(try {
                runner.sync(mode).also { app.renew() }
            } catch (failure: uniffi.viora_engine.EngineException) {
                EngineBrowser.lanMessage(failure)
            })
        }
        val more = ArrayList<View>()
        if (set && on) {
            more += SmallIcon(app, Icon.SYNC, "立即同步", label = "立即同步") { if (!runner.state.running) run(SyncMode.AUTO) }
            more += SmallIcon(app, Icon.MORE_HORIZ, "WebDAV 同步选项") {
                stage.menu("WebDAV 同步", listOf(
                    MenuItem("用本机配置覆盖云端", Icon.CLOUD_UPLOAD_OUTLINED) { run(SyncMode.UPLOAD) },
                    MenuItem("用云端配置覆盖本机", Icon.CLOUD_DOWNLOAD_OUTLINED) { run(SyncMode.DOWNLOAD) },
                ))
            }
        }
        if (set) more += SmallSwitch(app, "WebDAV 同步", on) {
            runner.enabled = it
            stage.toast(if (it) "已打开 WebDAV 同步" else "已关闭 WebDAV 同步，不再同步")
            draw()
        }
        entry("WebDAV 同步", note, if (now.running) "同步中…" else null, more = more) { editWebDav(::run) }
        small("「发送 / 接收」只在局域网内直接传输，不经过任何外部服务器；接收页面关闭或 5 分钟没有操作后自动停止，需要输入电视上的 4 位配对码。传输没有加密，请不要在公共 Wi-Fi 下使用。", 20)
    }

    private fun editWebDav(run: (SyncMode) -> Unit) {
        val runner = browser.webDavSync
        val c = browser.webDav()
        val url = Field(app, "WebDAV 地址", c.url, "https://dav.jianguoyun.com/dav/", plain = true)
        val user = Field(app, "用户名", c.username, plain = true)
        val password = Field(app, "密码（坚果云填应用密码）", c.password, secret = true)
        val path = Field(app, "文件路径", c.path, "Viora/viora-config.json", plain = true)
        val phrase = Field(app, "加密口令（可选，所有设备一致）", c.passphrase, secret = true)
        val auto = SwitchLine(app, "自动同步", runner.auto, "启动时同步一次，修改配置后自动上传") {}
        form("WebDAV 同步", "服务器、反向代理、播放 UA、TMDB、弹幕、片头片尾设置会存成 WebDAV 上的一个文件，每台设备填同样的地址即可保持一致。缓冲等跟设备有关的设置不同步。文件里有服务器密码，建议设置加密口令（所有设备填同一个）。",
            "保存并同步", url, pair(user, password), pair(path, phrase), auto) {
            try {
                runner.save(WebDavConfig(url.value, path.value, user.value, password.value, phrase.value), auto.on)
            } catch (failure: uniffi.viora_engine.EngineException) {
                stage.toast(EngineBrowser.lanMessage(failure))
                return@form false
            }
            if (url.value.isBlank()) stage.toast("已关闭 WebDAV 同步")
            else if (!runner.enabled) stage.toast("已保存（WebDAV 同步当前是关闭的）")
            else run(SyncMode.AUTO)
            true
        }
    }

    private fun qr(url: String) = ImageView(app).apply {
        val matrix = qrMatrix(url)
        val n = matrix.size
        val dots = IntArray(n * n) { if (matrix.dark[it]) 0xFF000000.toInt() else Tv.WHITE }
        // Whole pixels for each square, so it scans at any screen size.
        val k = (720 / n).coerceAtLeast(1)
        setImageBitmap(Bitmap.createScaledBitmap(Bitmap.createBitmap(dots, n, n, Bitmap.Config.ARGB_8888), n * k, n * k, false))
        contentDescription = "二维码"
    }

    /** A white square with the code, or with [instead] while there is none. */
    private fun FrameLayout.code(url: String?, instead: String) {
        removeAllViews()
        if (url != null) addView(qr(url), FILL, FILL)
        else addView(app.text(20, Tv.INK, lines = 6, value = instead).apply { gravity = Gravity.CENTER }, frame(FILL, FILL))
    }

    private fun receive() {
        var receiver: LanReceiver? = null
        var trouble: String? = null
        var closed = false
        val log = ArrayDeque<String>()
        val square = FrameLayout(app).apply { background = Tv.round(Tv.WHITE, 14f); setPadding(20, 20, 20, 20) }
        val state = app.column()
        val lines = app.column()
        lateinit var paint: () -> Unit
        val opening: () -> Unit = {
            scope.launch {
                receiver?.let { it.stop(); it.close() }
                receiver = null
                trouble = null
                paint()
                try {
                    // The receiver calls from its own thread.
                    val next = browser.lanReceive({ app.runOnUiThread { if (!closed) paint() } }) { text ->
                        app.runOnUiThread {
                            app.renew()
                            if (closed) return@runOnUiThread
                            log.addFirst(text)
                            if (log.size > 6) log.removeLast()
                            stage.toast(text)
                            paint()
                        }
                    }
                    if (closed) { next.stop(); next.close(); return@launch }
                    receiver = next
                    if (next.addresses().isEmpty()) trouble = "没有找到局域网地址：请确认已连接 Wi-Fi 或网线"
                } catch (cancelled: CancellationException) {
                    throw cancelled
                } catch (failure: Exception) {
                    trouble = "无法开启接收：" + EngineBrowser.lanMessage(failure)
                }
                if (!closed) paint()
            }
        }
        val again = PillButton(app, "重新开始接收", Icon.REFRESH, onPress = opening)
        val done = PillButton(app, "完成", Icon.CHECK) { stage.back() }
        paint = {
            val live = receiver?.takeIf { it.isRunning() }
            val url = live?.url()
            square.code(url, trouble ?: if (receiver == null) "正在开启…" else "已停止")
            state.removeAllViews()
            if (live != null && url != null) {
                val all = live.addresses()
                state.addView(app.text(20, Tv.TEXT3, value = "配对码"))
                state.addView(app.text(72, face = Tv.BLACK, value = live.code()).apply { letterSpacing = 0.25f })
                state.addView(app.text(22, Tv.TEXT2, lines = 2, value = "地址：${all[0]}:${live.port()}" + if (all.size > 1) "（其他：${all.drop(1).take(2).joinToString("、")}）" else ""), linear(top = 8))
            } else if (receiver?.closedByTimeout() == true) state.addView(app.text(22, Tv.TEXT2, lines = 2, value = "5 分钟没有操作，已自动停止接收"))
            lines.removeAllViews()
            for (line in log) lines.addView(app.text(18, Tv.TEXT2, lines = 2, value = "· $line"), linear(top = 6))
            again.visibility = if (live == null && (receiver != null || trouble != null)) View.VISIBLE else View.GONE
        }
        fun step(number: String, value: String, top: Int) = app.row {
            gravity = Gravity.TOP
            layoutParams = linear(FILL, top = top)
            addView(app.text(18, face = Tv.BOLD, value = number).apply { gravity = Gravity.CENTER; background = Tv.round(0x29FFFFFF, 16f) }, linear(32, 32, end = 14))
            addView(app.text(22, lines = 3, value = value), linear(0, WRAP, weight = 1f))
        }
        val sheet = app.row {
            gravity = Gravity.TOP
            setPadding(48, 48, 48, 48)
            background = Tv.round(0xF7171920.toInt(), 24f, 1, 0x14FFFFFF)
            addView(square, linear(400, 400, end = 48))
            addView(app.column {
                addView(app.text(36, face = Tv.BOLD, value = "接收配置"))
                addView(step("1", "手机和电视连同一个 Wi-Fi，用手机相机扫左边的二维码", 20))
                addView(step("2", "在打开的网页里填写服务器、代理、Key，点「发送到电视」", 12))
                addView(step("3", "或者在 Windows 版 Viora 里：设置 → 同步与备份 → 发送到电视", 12))
                addView(state, linear(FILL, top = 24))
                addView(lines, linear(FILL, top = 20))
                addView(app.row { addView(done); addView(again, linear(start = 16)) }, linear(top = 24))
            }, linear(0, WRAP, weight = 1f))
        }
        paint()
        stage.open(sheet, frame(1240, gravity = Gravity.CENTER), 0xB307080B.toInt(), onClosed = {
            closed = true
            receiver?.let { it.stop(); it.close() }
            draw()
        }) { done }
        opening()
    }

    // ---- 界面与窗口 ----

    private fun display() {
        val detected = if (app.usesTouchInterface("auto")) "手机 / 平板" else "电视"
        val modes = listOf("auto" to "自动", "tv" to "电视", "phone" to "手机 / 平板")
        pick("界面模式（自动识别为「$detected」；改了之后重新打开 Viora 生效）", modes, app.savedUiMode()) {
            app.saveUiMode(it)
            stage.toast("重新打开 Viora 后生效")
        }
        val lite = browser.local(LITE, true)
        toggle("流畅优先", lite, if (lite) "已开启：关掉背景淡入淡出，弹幕每秒 30 帧，2GB 内存的电视盒子也流畅"
            else "已关闭：显示完整的动画效果（适合性能好的电视盒子）。卡顿时请重新打开", top = 24, redraw = true) {
            browser.setLocal(LITE, it)
            Backdrop.fades = !it
        }
    }

    // ---- 家长控制 ----

    private fun parental() {
        text("儿童模式下：隐藏标记了「R18」的服务器；按年龄分级过滤影片（服务器按分级过滤，Viora 再检查一遍）；首页推荐换成适合儿童的动画和家庭影片。关闭儿童模式需要家长 PIN。", 20)
        val kids = saved.parental()
        if (kids.enabled) {
            panel.add(app.row {
                addView(app.icon(Icon.CHILD_CARE, 32, 0xFF7BE07B.toInt()), linear(32, 32, end = 12))
                addView(app.text(22, face = Tv.MEDIUM, value = "儿童模式已开启 · ${AGES.label(kids.maxAge)}"))
            }, top = 24)
            pill("leave", 20, PillButton(app, "关闭儿童模式", Icon.LOCK_OPEN, onPress = ::leaveKids))
        } else {
            pick("年龄分级", AGES, kids.maxAge, 24) { saved.saveParentalChoices(it, saved.parental().blockUnrated) }
            toggle("隐藏没有分级的内容", kids.blockUnrated, "国内资源很多没有分级信息，打开后可能隐藏大量内容", 16) { saved.saveParentalChoices(saved.parental().maxAge, it) }
            pill("enter", 24, PillButton(app, "开启儿童模式", Icon.CHILD_CARE, onPress = ::enterKids))
        }
        val hidden = browser.store.servers().count { it.adult }
        small(if (hidden == 0) "提示：在「资源库 → 编辑服务器」里勾选 R18 的服务器，儿童模式下会整个隐藏。" else "已标记 R18 的服务器 $hidden 台，儿童模式下整个隐藏。", 20)
    }

    private fun enterKids() {
        val pin = Field(app, "PIN（4 位数字）", secret = true, number = true)
        val again = Field(app, "再输入一次", secret = true, number = true)
        form("设置家长 PIN", "关闭儿童模式时需要输入这 4 位数字。请记住它：忘记后只能清除应用数据重新设置。", "开启儿童模式", pin, again) {
            val typed = pin.value.trim()
            if (typed.length != 4 || typed.any { it !in '0'..'9' }) { stage.toast("PIN 需要是 4 位数字"); return@form false }
            if (typed != again.value.trim()) { stage.toast("两次输入的 PIN 不一样"); return@form false }
            saved.parental().let { saved.enableParental(it.maxAge, typed, it.blockUnrated) }
            changedKids("儿童模式已开启")
            true
        }
    }

    private fun changedKids(message: String) {
        browser.reconnect()
        app.renew()
        stage.toast(message)
    }

    private var failures = 0

    private fun leaveKids() {
        val pin = Field(app, "PIN", secret = true, number = true)
        form("关闭儿童模式", "输入家长 PIN", "关闭", pin) {
            if (saved.disableParental(pin.value.trim())) {
                failures = 0
                changedKids("儿童模式已关闭")
                return@form true
            }
            failures++
            pin.value = ""
            stage.toast(if (failures >= 3) "PIN 不对（已输错 $failures 次）" else "PIN 不对")
            // Trying them all takes a while.
            if (failures >= 3) delay(failures * 2_000L)
            false
        }
    }

    // ---- 关于与更新 ----

    private var says: String? = null
    private var sayFailed = false
    private var checking = false

    private fun fact(label: String, value: String, top: Int = 12) = panel.add(app.row {
        addView(app.text(22, Tv.TEXT3, value = label), linear(160))
        addView(app.text(22, lines = 2, value = value), linear(0, WRAP, weight = 1f))
    }, top = top)

    private fun about() {
        fact("当前版本", browser.identity.appVersion, 20)
        fact("音频解码", "FFmpeg 6.0（LGPL 2.1+，ffmpeg.org）")
        fact("更新来源", browser.updateSourceLabel)
        pill("check", 20, PillButton(app, if (checking) "检查中…" else "检查更新", Icon.REFRESH) { if (!checking) check() },
            app.text(20, if (sayFailed) Tv.BAD else Tv.TEXT2, lines = 2, value = says ?: if (!browser.hasUpdateSource) "有自己的 latest.json 时，填在「接口与网络 → 应用更新」里就能检查" else ""))
        toggle("启动时自动检查更新", browser.local(AUTO_UPDATE, true)) { browser.setLocal(AUTO_UPDATE, it) }
        toggle("检查测试版", browser.updateBeta, "打开：测试版和正式版都检查，有更新的就提示；关闭：只检查正式版（测试版可能不稳定）") { browser.updateBeta = it }
        entry("导出日志", "出问题时导出最近的运行日志：手机扫码查看 / 保存", top = 24, action = "导出", icon = Icon.SAVE_ALT, open = ::shareLog)
        panel.add(app.row {
            setPadding(24, 24, 24, 24)
            background = Tv.round(0x0AFFFFFF, 14f)
            addView(ImageView(app).apply { setImageResource(R.drawable.tmdb_logo); adjustViewBounds = true }, linear(WRAP, 28, end = 28))
            addView(app.column {
                addView(app.text(20, value = "影视元数据、图片与推荐来自 TMDB（themoviedb.org）"))
                addView(app.text(18, Tv.TEXT3, lines = 2, value = "This product uses the TMDB API but is not endorsed or certified by TMDB."), linear(top = 6))
                addView(app.text(18, Tv.TEXT3, lines = 3, value = "Emby、Jellyfin、Plex、飞牛影视的图标与名称归各自所有者，仅用于标识服务器类型；Jellyfin 图标按 CC BY-SA 4.0 使用。"), linear(top = 6))
            }, linear(0, WRAP, weight = 1f))
        }, top = 40)
    }

    private fun check() = scope.launch {
        fun say(text: String, failed: Boolean = false) {
            if (text == says) return
            says = text
            sayFailed = failed
            if (section == Section.ABOUT && !stage.covered) draw()
        }
        checking = true
        say("正在检查…")
        try {
            val info = browser.checkUpdate(android.os.Build.SUPPORTED_ABIS.firstOrNull())
            checking = false
            say(if (info == null) "已是最新版本" else "发现新版本 ${info.label}")
            info?.let { app.offer(it) { text, failed -> say(text, failed) } }
        } catch (cancelled: CancellationException) {
            throw cancelled
        } catch (failure: Exception) {
            checking = false
            say(if (failure is IllegalArgumentException) "还没有填更新地址，没有检查" else describe(failure), true)
        } finally {
            checking = false
        }
    }

    private fun shareLog() {
        val text = AppLog.text("Viora ${browser.identity.appVersion}（原生版） · Android ${android.os.Build.VERSION.RELEASE} · ${android.os.Build.MODEL} · 服务器 ${browser.store.servers().size} 台")
        val share = runCatching { LogShare(text) }.getOrNull()
        val square = FrameLayout(app).apply { background = Tv.round(Tv.WHITE, 14f); setPadding(16, 16, 16, 16) }
        square.code(share?.url, "没有找到局域网地址：请确认已连接 Wi-Fi 或网线")
        val done = PillButton(app, "完成") { stage.back() }
        stage.open(app.row {
            setPadding(44, 44, 44, 44)
            background = Tv.round(0xF7171920.toInt(), 24f, 1, 0x14FFFFFF)
            addView(square, linear(320, 320, end = 40))
            addView(app.column {
                addView(app.text(32, face = Tv.BOLD, value = "导出日志"))
                addView(app.text(22, Tv.TEXT2, lines = 0, value = "手机连同一个 Wi-Fi 扫码，会在浏览器里打开日志，可以保存或复制后发给开发者。5 分钟后自动关闭。", height = 1.5f), linear(FILL, top = 16))
                share?.url?.let { addView(app.text(18, Tv.TEXT3, lines = 2, value = it), linear(FILL, top = 16)) }
                addView(done, linear(top = 28))
            }, linear(0, WRAP, weight = 1f))
        }, frame(1000, gravity = Gravity.CENTER), 0xB307080B.toInt(), onClosed = { share?.close() }) { done }
    }

    companion object {
        const val UPDATE_PROXY = "update_proxy"
        const val AUTO_UPDATE = "auto_update"
        /** 流畅优先: on unless switched off, only on this TV. */
        const val LITE = "lite"
        private val AGES = listOf(7 to "7 岁以下", 12 to "12 岁以下", 16 to "16 岁以下")
        private val DATABASES = mapOf(
            "theintrodb" to Database("TheIntroDB", "按 TMDB ID（没有时用 IMDb ID）查询；片头、前情提要、片尾、预告。公开读取，Key 可选", "https://api.theintrodb.org/v4"),
            "introdb" to Database("IntroDB", "按 IMDb ID 查询；片头、前情提要、片尾，会避开片尾彩蛋。公开读取，Key 可选", "https://api.introdb.app"),
            "publicmetadb" to Database("PublicMetaDB", "按 TMDB ID 查询；片头、片尾。必须填写 API Key（PublicMetaDB 设置 → API）", "https://publicmetadb.com"),
        )
    }
}

/** The switch of a settings line that has other buttons too. */
internal class SmallSwitch(context: android.content.Context, label: String, on: Boolean, changed: (Boolean) -> Unit) : FocusBox(context, 18f, zoom = 1.04f, ring = false) {
    init {
        contentDescription = "$label，${if (on) "开" else "关"}"
        onOpen = { changed(!on) }
        layoutParams = linear(64, 36)
        addView(View(context).apply { background = Tv.round(Tv.WHITE, 12f) }, frame(24, 24, Gravity.CENTER_VERTICAL or if (on) Gravity.END else Gravity.START, 6, 0, 6))
        minimumWidth = 64
        minimumHeight = 36
        paint = { focused -> background = Tv.round(if (on) 0xFF5B8CFF.toInt() else 0x33FFFFFF, 18f, 2, if (focused) Tv.WHITE else 0) }
    }
}

// ---- 应用更新 ----

/** Shows what is new and, when wanted, downloads it and hands it to the system's installer. */
internal fun EngineTvActivity.offer(info: UpdateInfo, say: (String, Boolean) -> Unit) =
    stage.confirm("发现新版本 ${info.label}", info.notes.ifBlank { "（没有更新说明）" }.take(600), "下载并安装", Icon.DOWNLOAD) {
        scope.launch {
            try {
                val file = browser.downloadUpdate(info, File(cacheDir, UpdateFileProvider.DIR)) { received, total ->
                    val text = if (total != null && total > 0) "正在下载 ${info.label}… ${received * 100 / total}%" else "正在下载 ${info.label}… ${received / 1_048_576} MB"
                    runOnUiThread { say(text, false) }
                }
                if (android.os.Build.VERSION.SDK_INT >= 26 && !packageManager.canRequestPackageInstalls()) {
                    say("先在系统设置里允许 Viora 安装应用，再点一次检查更新", false)
                    startActivity(android.content.Intent(android.provider.Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES, android.net.Uri.parse("package:$packageName")))
                    return@launch
                }
                say("下载完成，校验通过", false)
                startActivity(android.content.Intent(android.content.Intent.ACTION_VIEW)
                    .setDataAndType(UpdateFileProvider.uri(this@offer, file.name), UpdateFileProvider.APK_TYPE)
                    .addFlags(android.content.Intent.FLAG_GRANT_READ_URI_PERMISSION or android.content.Intent.FLAG_ACTIVITY_NEW_TASK))
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                say("更新失败：" + EngineBrowser.describe(failure).lineSequence().first(), true)
            }
        }
    }
