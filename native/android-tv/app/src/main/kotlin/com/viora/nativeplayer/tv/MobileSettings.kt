package com.viora.nativeplayer.tv

import android.app.AlertDialog
import android.content.Intent
import android.content.res.ColorStateList
import android.net.Uri
import android.os.Build
import android.provider.Settings
import android.text.InputFilter
import android.text.InputType
import android.text.TextUtils
import android.view.Gravity
import android.view.View
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.Switch
import android.widget.TextView
import androidx.core.widget.doAfterTextChanged
import java.io.File
import java.net.URI
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import uniffi.viora_engine.DanmakuColorMode
import uniffi.viora_engine.DanmakuConvert
import uniffi.viora_engine.UpdateInfo
import uniffi.viora_engine.danmakuBuiltinAvailable
import uniffi.viora_engine.downloadSpeedLimits
import uniffi.viora_engine.ratingNormalizeKey
import uniffi.viora_engine.tmdbBuiltinAvailable

internal const val MINT = 0xFF76D9BF.toInt()
internal const val SKY = 0xFF83CBFA.toInt()
private const val LILAC = 0xFFCAA2FC.toInt()
private const val PEACH = 0xFFFFB481.toInt()

internal fun checkedTint(checked: Int, normal: Int) = ColorStateList(
    arrayOf(intArrayOf(android.R.attr.state_checked), intArrayOf()), intArrayOf(checked, normal),
)

/** Ordinary touch controls, using the activity's scrolling page and page-scoped jobs. */
internal class MobileForm(val app: MobileActivity, val body: LinearLayout) {
    val browser get() = app.browser
    val saved get() = browser.settings
    val options get() = browser.options
    private var panel: LinearLayout? = null

    fun section(title: String) {
        panel = null
        body.addView(app.label(title, 14, Tv.ACCENT, true).apply {
            if (Build.VERSION.SDK_INT >= 28) isAccessibilityHeading = true
        }, linear(FILL, start = app.dp(4), top = app.dp(if (body.childCount == 0) 2 else 18)))
    }

    /** A section shares one surface. A new heading or a full-width action ends it. */
    fun group(): LinearLayout = panel ?: app.column {
        background = app.surface()
        clipToOutline = true
        setPadding(0, app.dp(2), 0, app.dp(2))
    }.also {
        panel = it
        body.addView(it, linear(FILL, top = app.dp(if (body.childCount == 0) 0 else 8)))
    }

    fun preference(view: View, inset: Int = 14) {
        val list = group()
        if (list.childCount > 0) {
            list.addView(View(app).apply { setBackgroundColor(0x14FFFFFF) },
                linear(FILL, 1, start = app.dp(inset), end = app.dp(14)))
        }
        list.addView(view, linear(FILL))
    }

    fun note(message: String) = app.label(message, 13, Tv.TEXT2).apply {
        setLineSpacing(app.dp(2).toFloat(), 1f)
        setPadding(app.dp(14), app.dp(8), app.dp(14), app.dp(10))
        group().addView(this, linear(FILL))
    }

    fun entry(title: String, subtitle: String, symbol: Icon, tone: Int = Tv.ACCENT, action: () -> Unit) =
        preference(app.row(title, subtitle, symbol, tone, action), inset = 56)

    fun open(title: String, subtitle: String, symbol: Icon, tone: Int = Tv.ACCENT, build: MobileForm.() -> Unit) =
        entry(title, subtitle, symbol, tone) {
            app.page(title) { MobileForm(app, it).build() }
        }

    fun caption(title: String) = app.label(title, 13, Tv.TEXT2, true).apply {
        val list = group()
        val top = if (list.childCount > 0 && list.getChildAt(list.childCount - 1) is EditText) 3 else 11
        list.addView(this, linear(FILL, start = app.dp(15), end = app.dp(14), top = app.dp(top), bottom = app.dp(6)))
    }

    fun field(
        title: String, value: String = "", hint: String = "", secret: Boolean = false,
        pin: Boolean = false, multiple: Boolean = false,
    ): EditText {
        val caption = caption(title)
        return EditText(app).apply {
            id = View.generateViewId()
            caption.labelFor = id
            isSaveEnabled = false
            if (Build.VERSION.SDK_INT >= 26) importantForAutofill = View.IMPORTANT_FOR_AUTOFILL_NO
            inputType = when {
                pin -> InputType.TYPE_CLASS_NUMBER or InputType.TYPE_NUMBER_VARIATION_PASSWORD
                secret -> InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_PASSWORD
                multiple -> InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_FLAG_MULTI_LINE or InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS
                else -> InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS
            }
            if (pin) {
                filters = arrayOf(InputFilter.LengthFilter(4))
                letterSpacing = 0.3f
            }
            setSingleLine(!multiple)
            app.styleInput(this)
            if (multiple) minLines = 2
            if (pin) textSize = 20f
            gravity = Gravity.START or if (multiple) Gravity.TOP else Gravity.CENTER_VERTICAL
            setOnFocusChangeListener { _, focused -> caption.setTextColor(if (focused) Tv.ACCENT else Tv.TEXT2) }
            this.hint = hint
            setText(value)
            group().addView(this, linear(FILL, start = app.dp(13), end = app.dp(13), bottom = app.dp(10)))
        }
    }

    fun toggle(title: String, on: Boolean, set: (Boolean) -> Unit = {}) =
        switch(title, on, set).also { preference(it) }

    fun switch(title: String, on: Boolean, set: (Boolean) -> Unit) = Switch(app).apply {
        text = title
        textSize = 15f
        minHeight = app.dp(52)
        setPadding(app.dp(14), app.dp(8), app.dp(14), app.dp(8))
        switchPadding = app.dp(12)
        thumbTintList = checkedTint(Tv.ACCENT, 0xFFB5BDCC.toInt())
        trackTintList = checkedTint(0xAA818FEB.toInt(), 0x45BDCAE1)
        setTextColor(Tv.WHITE)
        isChecked = on
        setOnCheckedChangeListener { _, checked ->
            try {
                set(checked)
            } catch (error: Exception) {
                isChecked = !checked
                app.toast(EngineBrowser.describe(error).substringBefore('\n'))
            }
        }
    }

    fun <T> choice(title: String, choices: List<Pair<T, String>>, value: T, set: (T) -> Unit) {
        var current = value
        val valueLabel = app.label(choices.label(current), 14, Tv.ACCENT).apply {
            gravity = Gravity.END
            maxLines = 2
            ellipsize = TextUtils.TruncateAt.END
        }
        fun showChoices() {
            val selected = choices.indexOfFirst { it.first == current }
            AlertDialog.Builder(app).setTitle(title)
                .setSingleChoiceItems(choices.map { it.second }.toTypedArray(), selected) { dialog, i ->
                    dialog.dismiss()
                    if (!body.isAttachedToWindow) return@setSingleChoiceItems
                    app.work {
                        val (next, name) = choices[i]
                        set(next)
                        current = next
                        valueLabel.text = name
                    }
                }.setNegativeButton("取消", null).show()
        }
        preference(app.row {
            minimumHeight = app.dp(52)
            setPadding(app.dp(14), app.dp(8), app.dp(12), app.dp(8))
            addView(app.label(title), linear(0, weight = 1.1f))
            addView(valueLabel, linear(0, start = app.dp(8), weight = 1f))
            addView(app.icon(Icon.UNFOLD_MORE, app.dp(18), Tv.TEXT3))
            with(app) { touch(::showChoices) }
        })
    }

    fun action(title: String, busy: String = "处理中…", primary: Boolean = false, block: suspend () -> Unit): TextView {
        panel = null
        lateinit var button: TextView
        fun runAction() {
            if (!button.isEnabled) return
            button.isEnabled = false
            button.alpha = 0.68f
            button.text = busy
            app.work {
                try { block() } finally {
                    button.isEnabled = true
                    button.alpha = 1f
                    button.text = title
                }
            }
        }
        button = if (primary) app.primary(title, ::runAction) else app.button(title, ::runAction)
        body.addView(button, linear(FILL, top = app.dp(if (body.childCount == 0) 0 else 12)))
        return button
    }

    fun submit(title: String = "保存", busy: String = "正在保存…", block: suspend () -> Unit) =
        action(title, busy, primary = true) { block(); app.back() }

    fun confirm(title: String, message: String, yes: String, action: () -> Unit) {
        AlertDialog.Builder(app).setTitle(title).setMessage(message).setNegativeButton("取消", null)
            .setPositiveButton(yes) { _, _ -> if (body.isAttachedToWindow) action() }.show()
    }
}

internal val EditText.typed get() = text.toString()

internal fun mobilePassword(stored: String, entered: String, clear: Boolean, changed: Boolean): String = when {
    clear && entered.isNotEmpty() -> throw FormException("已填写密码，请关闭「改用空密码」或清空输入框")
    clear || entered.isNotEmpty() -> entered
    changed && stored.isNotEmpty() -> throw FormException("账号或连接地址已变更，请重新输入密码或确认使用空密码")
    else -> stored
}

internal fun MobileActivity.playbackSettings(body: LinearLayout) = MobileForm(this, body).playback()

/** Both layouts use the same forms and check the current parental restrictions on every visit. */
internal fun MobileActivity.settingsCategories(
    phoneMode: (() -> Unit)? = null,
    add: (String, String, Icon, Int, MobileForm.() -> Unit) -> Unit,
) {
    val kids = browser.settings.parental()
    add("播放", "快进 快退 缓冲 预加载 清除缓存 选源 资源排序 优先服务器 硬件解码 硬解 连续播放 下载限速 暂停下载", Icon.PLAY_CIRCLE_OUTLINED, 0xFF4C8DFF.toInt()) { playback() }
    add("片头片尾", "自动跳过 前情提要 章节名称 媒体服务器标记 片段来源", Icon.FAST_FORWARD_OUTLINED, 0xFFFF9F43.toInt()) { skips() }
    add("弹幕", "弹幕源 弹幕服务器 自定义 弹弹play 数量 字号 不透明度 显示区域 速度 顶部 底部 繁简转换 颜色 屏蔽词", Icon.CHAT_OUTLINED, 0xFFFF6B9A.toInt()) { comments() }
    add("字幕", "默认 语言 字号 字体 大小 样式 颜色 边缘 描边粗细 位置 HDR 亮度", Icon.CLOSED_CAPTION_OUTLINED, 0xFF328CBA.toInt()) { subtitles() }
    if (!kids.enabled) {
        add("媒体服务器", "添加 账号 线路 地址 片库索引 Emby Jellyfin Plex 飞牛", Icon.DNS_OUTLINED, 0xFF34C77B.toInt()) {
            action("添加服务器", primary = true) { app.editServer() }
            for (server in browser.visibleServers()) {
                entry(nameOf(server), kindName(server.kind) + " · ${server.lines.size} 条线路", Icon.DNS_OUTLINED) { app.manageServer(server.id) }
            }
        }
        add("接口与网络", "代理 客户端 设备名称 User-Agent UA 元数据 TMDB 外部评分 在线字幕 OpenSubtitles 射手网", Icon.HUB_OUTLINED, 0xFF1EB6C9.toInt()) { network() }
        add("同步配置", "WebDAV 连接设置 局域网互传 发送 接收 配对 备份 二维码", Icon.SYNC, 0xFF6C7CFF.toInt()) { mobileSync() }
    }
    if (phoneMode != null) phoneMode() else {
        add("界面与窗口", "", Icon.ASPECT_RATIO, Tv.ACCENT) {
            entry("界面模式", "自动识别、手机与平板、电视", Icon.ASPECT_RATIO) { chooseUiMode() }
        }
    }
    add("家长控制", "儿童模式 年龄分级 PIN 密码", Icon.SHIELD_OUTLINED, 0xFFFF5D5D.toInt()) { parental() }
    add("关于与更新", "Viora 版本 自动检查 测试版 ${browser.identity.appVersion}", Icon.INFO_OUTLINED, 0xFF8A93A6.toInt()) { about() }
}

internal fun MobileActivity.settingsPage(body: LinearLayout) {
    val search = EditText(this).apply {
        hint = "搜索设置"
        isSingleLine = true
        isSaveEnabled = false
        styleInput(this)
        setCompoundDrawablesWithIntrinsicBounds(IconDrawable(Icon.SEARCH, Tv.TEXT3, dp(18)), null, null, null)
        compoundDrawablePadding = dp(6)
        setText(settingsQuery)
        setSelection(length())
    }
    body.addView(search, linear(FILL, bottom = dp(12)))
    // Index only visible actions. Searching must never reintroduce a restricted category.
    val rows = mutableListOf<Pair<String, View>>()
    fun item(title: String, keywords: String, icon: Icon, tone: Int, click: () -> Unit) {
        rows += "$title $keywords".lowercase() to row(title, "", icon, tone, click)
    }
    settingsCategories(phoneMode = {
        item("界面模式", "界面与窗口 自动识别 手机 平板 电视 TV", Icon.ASPECT_RATIO, 0xFFA06BFF.toInt()) { chooseUiMode() }
    }) { title, keywords, icon, tone, build ->
        item(title, keywords, icon, tone) { page(title) { MobileForm(this, it).build() } }
    }
    val form = MobileForm(this, body)
    val panel = form.group()
    val spaces = Regex("\\s+")
    fun filter(query: String) {
        settingsQuery = query
        val words = query.trim().lowercase().split(spaces)
        panel.removeAllViews()
        for ((terms, view) in rows) {
            if (!words.all(terms::contains)) continue
            form.preference(view, inset = 54)
        }
        if (panel.childCount == 0) panel.addView(emptyState(Icon.SEARCH, "没有找到相关设置"), linear(FILL))
    }
    filter(settingsQuery)
    search.doAfterTextChanged { filter(it.toString()) }
    if (browser.settings.parental().enabled) body.addView(label("退出儿童模式后可管理服务器、接口、配置同步和应用更新。", 13, Tv.TEXT2),
        linear(FILL, top = dp(10)))
}

private fun MobileForm.playback() {
    val p = options
    choice("快进和快退", PlaybackOptions.SEEKS.map { it to "$it 秒" }, p.seekSeconds) { p.seekSeconds = it }
    choice("播放缓冲上限", PlaybackOptions.BUFFERS.map { it to "$it MB" }, p.bufferMb) { p.bufferMb = it }
    choice("资源排序", SourceOrder.entries.map { it to it.label }, p.order) { p.order = it; app.refresh() }
    val servers = browser.visibleServers()
    // Only 优先服务器 ordering uses a pinned server; the stable app showed the choice only then.
    if (servers.isNotEmpty() && p.order == SourceOrder.SERVER) {
        choice("优先服务器", listOf("" to "自动") + servers.map { it.id to nameOf(it) }, p.pinnedServer.orEmpty()) {
            p.pinnedServer = it.ifEmpty { null }
        }
    }
    toggle("硬件解码", p.hardwareDecoding) { p.hardwareDecoding = it }
    toggle("自动帧率切换", p.autoFrameRate) { p.autoFrameRate = it }
    note("按片源帧率切换屏幕刷新率，减少画面顿挫；仅支持多刷新率的屏幕。")
    toggle("隧道播放", p.tunneling) { p.tunneling = it }
    note("部分设备音画同步更好；出现黑屏或卡顿时请关闭。")
    toggle("播放预加载", p.preload) { p.preload = it; app.refresh() }
    note("预加载会额外使用流量。")
    if (p.preload) choice("预加载大小", PlaybackOptions.WARMS.map { it to "$it MB" }, p.warmMb) { p.warmMb = it }
    toggle("连续播放 3 集后询问是否继续", p.askStillWatching) { p.askStillWatching = it }
    toggle("退出播放后清除缓存", p.clearCacheOnExit) { p.clearCacheOnExit = it }
    action("立即清除播放缓存") {
        withContext(Dispatchers.IO) { PlayCache.clear(app) }
        app.toast("播放缓存已清除")
    }
    section("下载")
    downloadControls()
}

internal fun MobileForm.downloadControls() {
    val limit = browser.downloads(app.downloadDir).speedLimit()
    choice("下载限速", downloadSpeedLimits().map { it to if (it == 0u) "不限速" else "$it MB/s" }, limit) {
        browser.setSpeedLimit(it, app.downloadDir)
    }
    entry("播放时暂停下载", if (browser.pauseWhilePlaying) "已开启" else "已关闭", Icon.PAUSE_CIRCLE_OUTLINE) {
        app.work { browser.setPauseWhilePlaying(!browser.pauseWhilePlaying, app.downloadDir); app.refresh() }
    }
}

private fun MobileForm.subtitles() {
    val p = options
    choice("默认字幕", SubtitleDefault.entries.map { it to it.label }, p.subtitle) { p.subtitle = it }
    choice("字幕大小", PlaybackOptions.SUBTITLE_SCALES, p.subtitleScale) { p.subtitleScale = it }
    choice("字幕颜色", SubtitleLook.COLORS, p.subtitleLook.color) { p.subtitleLook = p.subtitleLook.copy(color = it) }
    choice("字幕边缘", SubtitleLook.EDGES, p.subtitleLook.edge) { p.subtitleLook = p.subtitleLook.copy(edge = it) }
    choice("描边粗细", SubtitleLook.OUTLINES, p.subtitleLook.outline) { p.subtitleLook = p.subtitleLook.copy(outline = it) }
    choice("字幕位置", listOf(100 to "底部", 95 to "上移 5%", 90 to "上移 10%", 80 to "上移 20%"), p.subtitlePosition) { p.subtitlePosition = it }
    choice("HDR 字幕亮度", PlaybackOptions.HDR_SUBTITLES, p.hdrSubtitles) { p.hdrSubtitles = it }
}

private fun MobileForm.skips() {
    val p = options
    val modes = SkipMode.entries.map { it to it.label }
    choice("片头", modes, p.skips.intro) { p.skips = p.skips.copy(intro = it) }
    choice("前情提要", modes, p.skips.recap) { p.skips = p.skips.copy(recap = it) }
    choice("片尾", modes, p.skips.credits) { p.skips = p.skips.copy(credits = it) }
    toggle("第一集不自动跳过片头", p.skips.firstEpisodeException) { p.skips = p.skips.copy(firstEpisodeException = it) }
    section("片段来源")
    val marks = browser.markCount
    if (marks == 0) {
        entry("手动标记", "播放时在菜单「片头片尾标记」里标记，最优先使用", Icon.BOOKMARK_BORDER) {
            app.toast("在播放时打开菜单「片头片尾标记」，以当前播放位置标记")
        }
    } else {
        entry("手动标记 · 已标记 $marks 部", "点按全部清除", Icon.DELETE_OUTLINE, Tv.WARN) {
            confirm("清除所有手动标记？", "已标记的 $marks 部剧集和电影需要重新标记。", "全部清除") {
                browser.clearMarks()
                app.toast("已清除所有手动标记")
                app.refresh()
            }
        }
    }
    toggle("使用媒体服务器标记", saved.segments().serverMarkers) { saved.saveSegments(saved.segments().copy(serverMarkers = it)) }
    toggle("按章节名称识别", saved.segments().chapterNames) { saved.saveSegments(saved.segments().copy(chapterNames = it)) }
    if (saved.parental().enabled) return
    section("片头片尾数据库（从上到下优先）")
    val sources = saved.segments().sources
    sources.forEachIndexed { i, source ->
        ordered(source.label, i, sources.lastIndex) { by ->
            saved.segments().let { s -> saved.saveSegments(s.copy(sources = s.sources.moved(i, by))) }
        }
        open(source.label, if (source.enabled) "已启用" else "未启用", Icon.FAST_FORWARD_OUTLINED, PEACH) {
            val enabled = toggle("启用", source.enabled)
            val base = field("服务地址", source.baseUrl)
            val key = field("个人 Key", source.apiKey, secret = true)
            submit {
                val next = source.copy(enabled = enabled.isChecked, baseUrl = mobileUrl(base.typed, true), apiKey = key.typed)
                val current = saved.segments()
                saved.saveSegments(current.copy(sources = current.sources.map { if (it.id == source.id) next else it }))
            }
        }
    }
}

private fun MobileForm.comments() {
    val p = options
    val d = saved.danmaku
    toggle("播放时显示弹幕", d.enabled) { on -> browser.editDanmaku { copy(enabled = on) } }
    section("弹幕源")
    if (danmakuBuiltinAvailable()) toggle("内置弹幕源（弹弹play）", d.useBuiltin) { on ->
        browser.editDanmaku { copy(useBuiltin = on) }
    } else note("此版本未内置弹弹play。")
    if (!saved.parental().enabled) {
        fun edit(i: Int) {
            val existing = d.servers.getOrNull(i)
            app.page(if (existing == null) "添加弹幕源" else "编辑弹幕源 ${i + 1}") {
                with(MobileForm(app, it)) {
                    val input = field("danmu_api 地址", existing.orEmpty(), "https://example.com/token", secret = true)
                    if (existing != null) note("清空地址并保存即可删除。")
                    submit {
                        if (saved.parental().enabled) throw FormException("儿童模式下不能修改弹幕源")
                        browser.editDanmaku(d.servers) { replace(i, input.typed) }
                    }
                }
            }
        }
        d.servers.forEachIndexed { i, address ->
            val title = "自定义弹幕源 ${i + 1}"
            val toggle = switch("$title\n${EngineSettings.Danmaku.host(address)}", i !in d.disabledServers) { on ->
                browser.editDanmaku(d.servers) { switch(i, on) }
            }
            preference(app.row {
                addView(toggle, linear(0, weight = 1f))
                addView(app.tool(Icon.EDIT, "编辑$title") { edit(i) })
            })
        }
        if (d.servers.size < EngineSettings.Danmaku.LIMIT)
            entry("添加弹幕源", "最多 ${EngineSettings.Danmaku.LIMIT} 个自定义源", Icon.ADD, LILAC) { edit(d.servers.size) }
        else note("自定义弹幕源已达上限（${EngineSettings.Danmaku.LIMIT} 个）。")
    }
    section("显示与过滤")
    choice("每集弹幕数量", PlaybackOptions.COUNTS.map { it to if (it == 0) "不限" else "$it 条" }, p.danmakuCount) { p.danmakuCount = it }
    choice("字号", PlaybackOptions.DANMAKU_FONTS, p.danmakuFont) { p.danmakuFont = it }
    choice("不透明度", PlaybackOptions.DANMAKU_OPACITIES, p.danmakuOpacity) { p.danmakuOpacity = it }
    choice("显示区域", PlaybackOptions.DANMAKU_AREAS, p.danmakuArea) { p.danmakuArea = it }
    choice("速度", PlaybackOptions.DANMAKU_SPEEDS, p.danmakuSpeed) { p.danmakuSpeed = it }
    toggle("显示顶部和底部弹幕", p.danmakuFixed) { p.danmakuFixed = it }
    choice("繁简转换", listOf(DanmakuConvert.NONE to "原样", DanmakuConvert.T2S to "转简体", DanmakuConvert.S2T to "转繁体"), p.convert) { p.convert = it }
    choice("颜色", listOf(DanmakuColorMode.NONE to "原样", DanmakuColorMode.WHITE to "纯白", DanmakuColorMode.PARTIAL to "部分彩色", DanmakuColorMode.ALL to "全部彩色"), p.colors) { p.colors = it }
    open("屏蔽词", "已设置 ${p.blockedCount} 个", Icon.SPEAKER_NOTES_OFF_OUTLINED, PEACH) {
        val words = field("弹幕屏蔽词，用逗号分隔", p.blockWords, multiple = true)
        val search = field("搜索结果屏蔽词", p.searchBlockWords, multiple = true)
        submit { p.saveBlockWords(words.typed, search.typed) }
    }
}

internal fun mobileUrl(value: String, httpsOnly: Boolean = false): String {
    val text = value.trim()
    if (text.isEmpty()) return ""
    val url = runCatching { URI(text) }.getOrNull()
    if (url == null || url.host.isNullOrBlank() || url.userInfo != null || url.fragment != null ||
        url.scheme?.lowercase() !in (if (httpsOnly) setOf("https") else setOf("http", "https")) ||
        url.port == 0 || url.port > 65535 || url.rawAuthority.endsWith(':')
    ) throw FormException(if (httpsOnly) "请填写完整的 HTTPS 地址" else "请填写完整的 HTTP 或 HTTPS 地址")
    return text
}

private fun MobileForm.network() {
    if (saved.parental().enabled) return
    open("媒体服务器请求", "设备名称和 User-Agent", Icon.DNS_OUTLINED) {
        val client = field("客户端名称", options.clientName, browser.identity.clientName)
        val device = field("设备名称", options.deviceName, browser.deviceName)
        val ua = field("播放 User-Agent", saved.userAgent, browser.identity.userAgent)
        val all = toggle("接口和图片也使用此 User-Agent", options.uaForApi)
        submit {
            options.clientName = client.typed
            options.deviceName = device.typed
            saved.userAgent = ua.typed
            options.uaForApi = all.isChecked
            browser.reconnect()
        }
    }
    open("反向代理", hostOf(saved.proxyBase) ?: "未启用", Icon.ALT_ROUTE, SKY) {
        val base = field("代理地址，留空停用", saved.proxyBase, "https://proxy.example.com/")
        val tmdb = toggle("TMDB", saved.tmdb.useProxy)
        val ratings = toggle("外部评分", saved.ratingsProxied)
        val segments = toggle("片头片尾数据库", saved.segments().useProxy)
        val update = toggle("应用更新", browser.local(SettingsPage.UPDATE_PROXY))
        note("媒体服务器的每条线路可以在服务器管理页单独设置。内网地址始终直连。")
        submit {
            val proxy = proxyAddress(base.typed)
            val use = proxy.isNotEmpty()
            if (use) mobileUrl(proxy, ratings.isChecked)
            saved.proxyBase = proxy
            saved.tmdb = saved.tmdb.copy(useProxy = use && tmdb.isChecked)
            saved.ratingsProxied = use && ratings.isChecked
            saved.saveSegments(saved.segments().copy(useProxy = use && segments.isChecked))
            browser.setLocal(SettingsPage.UPDATE_PROXY, use && update.isChecked)
            browser.reconnect()
        }
    }
    open("TMDB 元数据", if (tmdbBuiltinAvailable()) "内置令牌或个人 Key" else "配置个人 Key", Icon.MOVIE_FILTER_OUTLINED, PEACH) { tmdb() }
    open("在线字幕", "OpenSubtitles 与射手网", Icon.CLOSED_CAPTION_OUTLINED, MINT) {
        val current = saved.subtitles
        val user = field("OpenSubtitles 用户名", current.osUsername)
        val password = field("OpenSubtitles 密码", current.osPassword, secret = true)
        val token = field("射手网 Token", current.assrtToken, secret = true)
        submit("保存并测试", "正在测试…") {
            saved.subtitles = EngineSettings.Subtitles(user.typed, password.typed, token.typed)
            if (token.typed.isNotBlank()) tested("射手网（伪）连接失败：") {
                browser.testAssrt()?.let { "射手网（伪）连接成功：每分钟可请求 $it 次" } ?: "射手网（伪）连接成功"
            }
            if (user.typed.isBlank() || password.typed.isEmpty()) app.toast("OpenSubtitles 将匿名使用")
            else tested("OpenSubtitles 登录失败：") { browser.testOpenSubtitles(); "OpenSubtitles 登录成功" }
        }
    }
    section("外部评分（从上到下优先）")
    val services = saved.ratings()
    services.forEachIndexed { i, service ->
        val name = when (service.id) { "omdb" -> "OMDb"; "trakt" -> "Trakt"; else -> "MDBList" }
        ordered(name, i, services.lastIndex) { by -> saved.saveRatings(saved.ratings().moved(i, by)) }
        open(name, if (service.enabled && service.configured) "已启用" else "未启用", Icon.STAR, PEACH) {
            val enabled = toggle("启用", service.enabled)
            val key = field(if (service.id == "trakt") "Trakt Client ID" else "API Key", service.apiKey, secret = true)
            if (service.id == "omdb") note("可以直接粘贴 OMDb 申请邮件里的示例链接。")
            val base = field("自定义服务地址，可选", service.baseUrl)
            submit("保存并测试", "正在测试…") {
                val typed = key.typed.trim()
                val normal = if (typed.isEmpty()) "" else runCatching { ratingNormalizeKey(service.provider, typed) }.getOrNull()
                    ?: throw FormException("请检查 Key")
                val next = service.copy(enabled = enabled.isChecked && (normal.isNotEmpty() || service.builtIn),
                    apiKey = normal, baseUrl = mobileUrl(base.typed, true))
                saved.saveRatings(saved.ratings().map { if (it.id == service.id) next else it })
                if (!next.configured) app.toast("$name 凭据已清除")
                else if (next.enabled) tested("配置已保存；连接测试暂不可用：") {
                    browser.testRating(service.provider)?.let { "配置已保存；$it" } ?: "$name 连接成功"
                }
            }
        }
    }
    toggle("同步评分凭据", saved.ratingsSyncKeys()) { saved.setRatingsSyncKeys(it) }
    note("开启后自行填写的 Key 和 Client ID 也会加入配置同步；默认只同步开关与地址。")
}

internal fun mobilePin(value: String): String = value.takeIf { it.length == 4 && it.all { c -> c in '0'..'9' } }
    ?: throw FormException("请输入 4 位数字")

private fun MobileForm.parental() {
    val current = saved.parental()
    fun save(title: String, busy: String = "正在保存…", change: () -> Unit) = action(title, busy, primary = true) {
        change()
        browser.reconnect()
        // This category is already the root in two-pane mode. Rebuild the rail with the new restrictions.
        if (app.hasSettingsRail) app.refresh() else app.back()
    }
    note("儿童模式会隐藏标为 R18 的服务器，按年龄筛选影片并限制配置变更。")
    if (current.enabled) {
        note("当前年龄限制为 ${current.maxAge} 岁")
        val pin = field("家长 PIN", pin = true)
        save("退出儿童模式", "正在验证…") {
            val remaining = retryAfter - android.os.SystemClock.elapsedRealtime()
            if (remaining > 0) throw FormException("请在 ${remaining / 1000 + 1} 秒后再试")
            if (!saved.disableParental(mobilePin(pin.typed))) {
                pin.text.clear()
                if (++failures >= 3) retryAfter = android.os.SystemClock.elapsedRealtime() + failures.coerceAtMost(15) * 2_000L
                throw FormException("PIN 不正确")
            }
            failures = 0
        }
    } else {
        var age = current.maxAge
        choice("年龄分级", listOf(7, 12, 16).map { it to "$it 岁" }, age) { age = it }
        val hide = toggle("隐藏没有分级的内容", current.blockUnrated)
        val pin = field("设置 4 位家长 PIN", pin = true)
        val repeat = field("再次输入 PIN", pin = true)
        note("请记住 PIN，退出儿童模式时需要验证。")
        save("开启儿童模式") {
            val value = mobilePin(pin.typed)
            if (value != repeat.typed) throw FormException("两次输入的 PIN 不一致")
            saved.enableParental(age, value, hide.isChecked)
        }
    }
}

// Leaving and reopening the page must not reset the retry delay.
private var failures = 0
private var retryAfter = 0L

private fun MobileForm.about() {
    section("Viora ${browser.identity.appVersion}")
    if (!saved.parental().enabled) {
        open("更新地址", browser.updateSourceLabel, Icon.LINK, SKY) {
            val url = field("更新清单，${browser.updateManifestHint}", browser.updateManifest, "https://example.com/latest.json")
            submit { browser.updateManifest = mobileUrl(url.typed, true) }
        }
        toggle("启动时自动检查更新", browser.local(SettingsPage.AUTO_UPDATE, true)) { browser.setLocal(SettingsPage.AUTO_UPDATE, it) }
        toggle("接收测试版", browser.updateBeta) { browser.updateBeta = it }
        action("检查更新", "正在检查…", primary = true) { app.runUpdateCheck(false) }
    }
    action("导出日志") { app.shareLog() }
    note("音频解码使用 FFmpeg（LGPL 2.1+）。影视元数据、图片与推荐来自 TMDB。")
    note("This product uses the TMDB API but is not endorsed or certified by TMDB.")
}

internal fun MobileActivity.checkMobileUpdate(automatic: Boolean = false) {
    work { runUpdateCheck(automatic) }
}

private suspend fun MobileActivity.runUpdateCheck(automatic: Boolean) {
    if (browser.settings.parental().enabled || automatic && !browser.local(SettingsPage.AUTO_UPDATE, true)) return
    if (!browser.hasUpdateSource) {
        if (!automatic) toast("请先填写原生版更新清单地址")
        return
    }
    val info = try {
        browser.checkUpdate(Build.SUPPORTED_ABIS.firstOrNull())
    } catch (cancelled: CancellationException) {
        throw cancelled
    } catch (error: Exception) {
        if (!automatic) throw error
        AppLog.write("operation=check_update outcome=failed errorCode=${error.javaClass.simpleName}")
        return
    }
    if (info == null) {
        if (!automatic) toast("已是最新版本")
        return
    }
    if (isFinishing || isDestroyed || browser.settings.parental().enabled) return
    AlertDialog.Builder(this).setTitle("发现新版本 ${info.label}")
        .setMessage(info.notes.take(600).ifBlank { "是否下载并安装？" }).setNegativeButton("稍后", null)
        .setPositiveButton("下载并安装") { _, _ -> work { installUpdate(info) } }.show()
}

private fun MobileActivity.installUpdate(info: UpdateInfo) {
    if (Build.VERSION.SDK_INT >= 26 && !packageManager.canRequestPackageInstalls()) {
        toast("请允许安装应用，然后返回重新检查更新")
        startActivity(Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES, Uri.parse("package:$packageName")))
        return
    }
    page("下载更新") { body ->
        val progress = label("准备下载…")
        body.addView(progress)
        work {
            var done = false
            try {
                val file = browser.downloadUpdate(info, File(cacheDir, UpdateFileProvider.DIR)) { received, total ->
                    progress.post {
                        if (!done) progress.text = if (total != null && total > 0) "已下载 ${received * 100 / total}%"
                            else "已下载 ${received / 1_048_576} MB"
                    }
                }
                startActivity(Intent(Intent.ACTION_VIEW).setDataAndType(
                    UpdateFileProvider.uri(this@installUpdate, file.name), UpdateFileProvider.APK_TYPE,
                ).addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION))
                progress.text = "校验通过，请在系统界面完成安装。"
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                progress.text = "更新失败，${EngineBrowser.describe(failure)}"
                body.addView(button("重试") { refresh() })
                throw failure
            } finally {
                done = true
            }
        }
    }
}

private fun <T> List<T>.moved(at: Int, by: Int) = toMutableList().apply { add(at + by, removeAt(at)) }

/** 上移 and 下移 for an ordered list of services, as a row of two small buttons above its entry. */
private fun MobileForm.ordered(name: String, at: Int, last: Int, move: (Int) -> Unit) {
    if (last == 0) return
    preference(app.row {
        setPadding(app.dp(14), app.dp(4), app.dp(8), app.dp(4))
        addView(app.label("${at + 1}. $name", 13, Tv.TEXT2, true), linear(0, weight = 1f))
        for ((by, title) in listOf(-1 to "上移", 1 to "下移")) {
            val enabled = at + by in 0..last
            addView(app.button(title) { move(by); app.refresh() }.apply {
                isEnabled = enabled
                alpha = if (enabled) 1f else 0.38f
                contentDescription = "$title$name"
                minHeight = app.dp(40)
            }, linear(start = app.dp(6)))
        }
    })
}

/** Runs the test after saving: what was typed is kept whatever the answer. */
private suspend fun MobileForm.tested(failed: String, test: suspend () -> String) = app.toast(try {
    test()
} catch (cancelled: CancellationException) {
    throw cancelled
} catch (failure: Exception) {
    failed + EngineBrowser.describe(failure).lineSequence().first()
})

/** 导出日志 on a phone: the system share sheet, so it can be saved or sent to the developer. */
internal fun MobileActivity.shareLog() {
    val text = AppLog.text("Viora ${browser.identity.appVersion}（原生版） · Android ${Build.VERSION.RELEASE} · ${Build.MODEL} · 服务器 ${browser.store.servers().size} 台")
    val send = Intent(Intent.ACTION_SEND).apply {
        type = "text/plain"
        putExtra(Intent.EXTRA_SUBJECT, "Viora 日志")
        putExtra(Intent.EXTRA_TEXT, text)
    }
    runCatching { startActivity(Intent.createChooser(send, "导出日志")) }.onFailure { toast("没有可以接收日志的应用") }
}

/** TMDB key and address; home's 「设置 TMDB」 opens this directly. */
private fun MobileForm.tmdb() {
    val current = saved.tmdb
    val key = field("API Key 或读取令牌", current.apiKey, secret = true)
    val base = field("自定义 API 地址，可选", current.baseUrl, "https://api.themoviedb.org/3")
    submit("保存并测试", "正在测试…") {
        saved.tmdb = current.copy(apiKey = key.typed, baseUrl = mobileUrl(base.typed, true))
        if (key.typed.isBlank() && !tmdbBuiltinAvailable()) app.toast("已清除 TMDB 设置")
        else tested("已保存，但 TMDB 连接失败：") { browser.testTmdb(); "TMDB 连接成功" }
    }
}

internal fun MobileActivity.openTmdbSettings() = page("TMDB 元数据") { MobileForm(this, it).tmdb() }
