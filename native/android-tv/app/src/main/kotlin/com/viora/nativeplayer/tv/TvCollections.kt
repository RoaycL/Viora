package com.viora.nativeplayer.tv

import android.content.Intent
import android.icu.text.BreakIterator
import android.speech.RecognizerIntent
import android.text.Editable
import android.text.TextWatcher
import android.view.FocusFinder
import android.view.Gravity
import android.view.View
import android.view.inputmethod.EditorInfo
import android.view.inputmethod.InputMethodManager
import android.widget.FrameLayout
import android.widget.LinearLayout
import java.util.concurrent.atomic.AtomicBoolean
import kotlinx.coroutines.Job
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import uniffi.viora_engine.AggregatedTitle
import uniffi.viora_engine.DownloadEntry
import uniffi.viora_engine.DownloadListener
import uniffi.viora_engine.DownloadState
import uniffi.viora_engine.ItemKind
import uniffi.viora_engine.downloadSpeedLimits

/** 收藏 and 观看记录 (lib/features/collections): one wall from every server, filling as they answer. */
internal abstract class CollectionPage(app: EngineTvActivity, title: String, shape: Shape) : TvPage(app) {
    private val head = LineBox(app, block = true)
    private val heading = app.pageTitle(title, "同步中…")
    private var hint: View? = null
    private var asked: Job? = null
    final override val view = wall(shape, head)

    override fun start() {
        head.setPadding(0, Tv.PAGE_TOP, 0, 28)
        head.addView(heading, linear(FILL))
        read()
    }

    override fun returned() = read()

    protected abstract suspend fun load()

    private fun read() {
        asked?.cancel()
        asked = scope.launch {
            try {
                load()
            } catch (cancelled: kotlinx.coroutines.CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                heading.noteText("")
                if (view.count == 0) nothing(app.hint(Icon.CLOUD_OFF, "加载失败", EngineBrowser.describe(failure), PillButton(app, "重试", Icon.REFRESH, onPress = ::read)))
            }
        }
    }

    private fun nothing(what: View?) {
        val had = hint?.hasFocus() == true
        hint?.let(head::removeView)
        hint = what?.also { head.addView(it, linear(FILL, top = 80)) }
        if (had) app.ready(this)
    }

    /** [partial]: half an answer does not take away what is on the page already. */
    protected fun show(note: String, cards: List<Card>, partial: Boolean, empty: () -> View) {
        heading.noteText(note)
        if (partial && (cards.isEmpty() || view.count > cards.size)) return
        nothing(if (cards.isEmpty()) empty() else null)
        view.cards(cards) { view.post { app.ready(this) } }
    }

    protected fun missing(missed: List<String>) = if (missed.isEmpty()) "" else " · ${missed.joinToString("、")} 没有响应"
}

internal class FavoritesPage(app: EngineTvActivity) : CollectionPage(app, "收藏", Shape.POSTER) {
    override suspend fun load() {
        val names = withContext(Dispatchers.IO) { browser.visibleServers().associate { it.id to nameOf(it) } }
        suspend fun cards(titles: List<AggregatedTitle>) = withContext(Dispatchers.Default) {
            titles.map { app.cards.poster(it, names) { returned() } }
        }
        val (titles, missed) = browser.favorites { show("${it.size} 部作品 · 同步中", cards(it), true) { View(app) } }
        show("${titles.size} 部作品${missing(missed)}", cards(titles), false) {
            if (missed.isNotEmpty()) app.hint(Icon.CLOUD_OFF, "暂时无法获取完整收藏", "有服务器没有响应，请稍后刷新", PillButton(app, "重试", Icon.REFRESH) { returned() })
            else app.hint(Icon.FAVORITE_BORDER, "还没有收藏", "在作品详情页点「收藏」，就会出现在这里")
        }
    }
}

internal class HistoryPage(app: EngineTvActivity) : CollectionPage(app, "观看记录", Shape.LANDSCAPE) {
    override suspend fun load() {
        val names = withContext(Dispatchers.IO) { browser.visibleServers().associate { it.id to nameOf(it) } }
        suspend fun cards(h: History) = withContext(Dispatchers.IO) {
            (h.resume + h.played).map { app.cards.watched(it, { returned() }, server = names[it.serverId].orEmpty()) }
        }
        fun note(h: History) = "继续观看 ${h.resume.size} · 最近看过 ${h.played.size}"
        val all = browser.history { show(note(it) + " · 同步中", cards(it), true) { View(app) } }
        show(note(all) + missing(all.missed), cards(all), false) { app.hint(Icon.HISTORY, "还没有观看记录", "看过的电影和剧集会出现在这里，下次从上次停下的地方接着看") }
    }
}

/** 搜索 (lib/features/search/search_page.dart): the keyboard stays put as the results scroll. */
internal class SearchPage(app: EngineTvActivity) : TvPage(app) {
    private val box: Field = Field(app, "片名 / 拼音首字母（如 sgdlr）", hint = "时光代理人", action = EditorInfo.IME_ACTION_SEARCH) { go() }
    private val status = app.text(20, Tv.TEXT3, lines = 3, value = ABOUT)
    private val keyboard = LineBox(app, block = true)
    private val message = LineBox(app, block = true)
    private val grid = WallView(app, Shape.SEARCH_POSTER, app.pool, message, Tv.W - RESULTS)
    private var asked: Job? = null
    private var searched = ""
    private var resultKey: String? = null
    private var inResults = false
    private var inHeader = false
    private var summary = ABOUT

    override val view: FrameLayout = object : FrameLayout(app) {
        override fun focusSearch(focused: View, direction: Int): View? {
            if (!keyboard.hasFocus()) return super.focusSearch(focused, direction)
            val next = FocusFinder.getInstance().findNextFocus(keyboard, focused, direction)
            if (next != null) return next
            return when (direction) {
                FOCUS_UP -> app.barTarget(this@SearchPage)
                FOCUS_RIGHT -> resultTarget()
                else -> null
            } ?: focused
        }

        override fun requestChildFocus(child: View, focused: View) {
            super.requestChildFocus(child, focused)
            inResults = child === grid
            if (inResults) inHeader = message.hasFocus()
        }
    }

    override fun start() {
        grid.above = { app.barTarget(this) }
        grid.aside = { keyboard.focusTarget() }
        view.addView(grid, frame(FILL, FILL, left = RESULTS, top = Tv.PAGE_TOP))
        view.addView(keyboard, frame(560, WRAP, left = Tv.SAFE, top = Tv.PAGE_TOP))
        keyboard.addView(app.pageTitle("搜索"))
        keyboard.addView(box, linear(FILL, top = 32))
        // The search tab autofocuses the field for physical keyboards. Open the IME only on OK.
        box.box.showSoftInputOnFocus = false
        val outline = box.box.onFocusChangeListener
        box.box.setOnFocusChangeListener { field, focused ->
            outline?.onFocusChange(field, focused)
            if (!focused) box.hideKeyboard()
        }
        box.box.setOnClickListener {
            app.getSystemService(InputMethodManager::class.java)?.showSoftInput(it, InputMethodManager.SHOW_IMPLICIT)
        }
        box.box.addTextChangedListener(object : TextWatcher {
            override fun beforeTextChanged(s: CharSequence?, a: Int, b: Int, c: Int) = Unit
            override fun onTextChanged(s: CharSequence?, a: Int, b: Int, c: Int) = Unit
            override fun afterTextChanged(s: Editable?) {
                if (s.isNullOrBlank() && searched.isNotEmpty()) reset("")
                say()
            }
        })

        val speech = Intent(RecognizerIntent.ACTION_RECOGNIZE_SPEECH).apply {
            putExtra(RecognizerIntent.EXTRA_LANGUAGE_MODEL, RecognizerIntent.LANGUAGE_MODEL_FREE_FORM)
            putExtra(RecognizerIntent.EXTRA_LANGUAGE, "zh-CN")
            putExtra(RecognizerIntent.EXTRA_MAX_RESULTS, 1)
            putExtra(RecognizerIntent.EXTRA_PROMPT, "说出片名")
        }
        for ((i, letters) in KEYS.chunked(6).withIndex()) {
            val row = app.row()
            for (letter in letters) row.key(letter.toString()) { box.value += letter.lowercaseChar() }
            keyboard.addView(row, linear(top = if (i == 0) 24 else 10))
        }
        // Six rows of six fill the 560-wide keyboard. Wrap the optional speech key like Flutter.
        if (speech.resolveActivity(app.packageManager) != null) {
            keyboard.addView(app.row { key("语音", 170) { app.listenForTitle(speech) } }, linear(top = 10))
        }
        keyboard.addView(app.row {
            key("空格", 125) { box.value += " " }
            key("删除", 125) {
                val text = box.value
                if (text.isNotEmpty()) {
                    val chars = BreakIterator.getCharacterInstance()
                    chars.setText(text)
                    box.value = text.substring(0, chars.preceding(text.length))
                }
            }
            key("清空", 125) { box.value = "" }
            key("搜索", 125, ::go)
        }, linear(top = 10))
        status.accessibilityLiveRegion = View.ACCESSIBILITY_LIVE_REGION_POLITE
        keyboard.addView(status, linear(FILL, top = 20))
        recent()
    }

    private fun LinearLayout.key(label: String, width: Int = 80, click: () -> Unit) {
        val words = app.text(24, face = Tv.BOLD, value = label)
        addView(FocusBox(app, 14f, ring = false).apply {
            contentDescription = label
            addView(words, frame(gravity = Gravity.CENTER))
            glows = false
            paint = { focused ->
                background = Tv.round(if (focused) Tv.WHITE else 0x0FFFFFFF, radius)
                words.setTextColor(if (focused) Tv.INK else Tv.WHITE)
            }
            onOpen = click
        }, linear(width, 64, start = if (childCount == 0) 0 else 10))
    }

    private fun resultTarget(): View? {
        val control = if (message.isAttachedToWindow) message.focusTarget() else null
        return if (inHeader && control != null) control else grid.cardTarget(resultKey) ?: control
    }

    override fun focusFirst() = (if (inResults) resultTarget() else null)?.requestFocus() == true ||
        keyboard.focusTarget()?.requestFocus() == true

    internal fun heard(words: String) {
        val title = words.trim().trimEnd { it.isWhitespace() || it in "。．.，,！!？?" }
        if (title.isNotEmpty()) search(title)
    }

    private fun go() { search(box.value) }

    private fun say() {
        val typed = box.value.trim()
        status.text = if (typed.isNotEmpty() && typed != searched) "输入完成后按「搜索」" else summary
    }

    private fun recent() {
        val titles = browser.recentSearches()
        if (titles.isEmpty()) return
        message.addView(app.text(28, face = Tv.BOLD, value = "最近搜索"), linear(top = 12, bottom = 12))
        for (pair in titles.chunked(2)) message.addView(app.row {
            for (title in pair) {
                addView(Chip(app, title, icon = Icon.HISTORY) { search(title) }, linear(444, end = 4))
                addView(Chip(app, "删除", high = 48, size = 18) {
                    run("删除搜索记录失败：") {
                        browser.forgetSearches(title)
                        box.box.requestFocus()
                        reset("")
                    }
                }.apply { contentDescription = "删除搜索记录 $title" }, linear(96, end = 16))
            }
        }, linear(top = 16))
        message.addView(Chip(app, "清除历史", high = 48, size = 20) {
            run("清除历史失败：") {
                browser.forgetSearches()
                box.box.requestFocus()
                message.removeAllViews()
                message.forget()
            }
        }, linear(top = 24))
    }

    private fun reset(query: String) {
        asked?.cancel()
        searched = query
        resultKey = null
        inHeader = false
        summary = if (query.isEmpty()) ABOUT else "正在搜索…"
        if (grid.hasFocus()) keyboard.focusTarget()?.requestFocus()
        message.removeAllViews()
        message.forget()
        grid.cards(emptyList())
        grid.scrollToPosition(0)
        if (query.isEmpty()) recent()
    }

    internal fun search(typed: String) {
        val text = typed.trim()
        if (box.value.trim() != text) box.value = text
        reset(text)
        say()
        if (text.isEmpty()) return
        run("保存搜索历史失败：") { browser.rememberSearch(text) }
        asked = scope.launch {
            var found = emptyList<AggregatedTitle>()
            var displayed = emptyList<AggregatedTitle>()
            var kind = 0
            val filters = app.row()
            val empty = app.text(24, Tv.TEXT3, value = "没有找到相关内容")
            fun category(title: AggregatedTitle) = when (title.copies.first().item.kind) {
                ItemKind.SERIES, ItemKind.EPISODE -> 2
                else -> 1
            }
            fun draw() {
                val shown = if (kind == 0) found else found.filter { category(it) == kind }
                empty.visibility = if (shown.isEmpty() && found.isNotEmpty()) View.VISIBLE else View.GONE
                if (shown == displayed) return
                displayed = shown
                grid.cards(shown.map { title ->
                    val item = title.copies.first()
                    val base = app.cards.poster(item)
                    Card(base.key, base.title, listOfNotNull(item.item.year?.toString(), KINDS[category(title)]).joinToString(" · "), base.pic,
                        resources = title.copies.size, onMenu = base.onMenu, onPlay = base.onPlay,
                        onFocus = { resultKey = base.key }, onOpen = base.onOpen)
                })
            }
            // Keep each filter attached while slow servers change its count.
            val chips = mutableListOf<Chip>()
            for ((index, name) in KINDS.withIndex()) {
                val chip = Chip(app, name, index == kind, high = 52, size = 20) {
                    if (index != kind) {
                        chips[kind].chosen = false
                        kind = index
                        chips[kind].chosen = true
                        resultKey = null
                        draw()
                    }
                }
                chips += chip
                filters.addView(chip, linear(end = 12))
            }
            filters.addView(app.text(22, Tv.TEXT3, value = "「$text」").apply { gravity = Gravity.END }, linear(0, weight = 1f, end = 24))
            filters.visibility = View.INVISIBLE
            message.addView(filters, linear(FILL, 110))
            empty.visibility = View.GONE
            message.addView(empty)
            fun show(titles: List<AggregatedTitle>) {
                if (titles == found) return
                found = titles
                filters.visibility = if (found.isEmpty()) View.INVISIBLE else View.VISIBLE
                val series = found.count { category(it) == 2 }
                val counts = intArrayOf(found.size, found.size - series, series)
                chips.forEachIndexed { i, chip ->
                    val label = "${KINDS[i]} ${counts[i]}"
                    chip.label(label)
                    chip.contentDescription = label
                }
                draw()
            }
            try {
                val (all, missed) = browser.search(text) {
                    if (isActive) {
                        show(it)
                        summary = "已找到 ${it.size} 部作品，正在查询其他服务器…"
                        say()
                    }
                }
                if (!isActive) return@launch
                show(all)
                summary = "共 ${all.size} 部作品" + if (missed.isEmpty()) "" else " · 没有连上：${missed.joinToString("、")}"
                if (all.isEmpty() && missed.isEmpty()) empty.visibility = View.VISIBLE
                else if (all.isEmpty()) retry(text, "服务器没有响应")
            } catch (cancelled: kotlinx.coroutines.CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                if (!isActive) return@launch
                summary = "搜索失败：" + EngineBrowser.describe(failure)
                if (found.isEmpty()) retry(text, summary)
            }
            say()
        }
    }

    private fun retry(text: String, why: String) {
        message.addView(app.hint(Icon.CLOUD_OFF, "暂时无法获取完整结果", why, PillButton(app, "重试", Icon.REFRESH) { search(text) }), linear(FILL))
    }

    private companion object {
        const val ABOUT = "同时搜索所有服务器，同一部作品会合并显示"
        const val KEYS = "ABCDEFGHIJKLMNOPQRSTUVWXYZ1234567890"
        const val RESULTS = 560 + 56
        val KINDS = listOf("全部", "电影", "剧集")
    }
}

/** During the 300 ms redraw interval a cancel must never become a file deletion. */
internal fun DownloadState.allowsAction(current: DownloadState, remove: Boolean): Boolean = when {
    remove -> (this == DownloadState.DONE) == (current == DownloadState.DONE)
    else -> when (this) {
        DownloadState.QUEUED, DownloadState.DOWNLOADING -> current == DownloadState.QUEUED || current == DownloadState.DOWNLOADING
        DownloadState.PAUSED, DownloadState.FAILED -> current == DownloadState.PAUSED || current == DownloadState.FAILED
        DownloadState.DONE -> current == DownloadState.DONE
    }
}

/** 下载 (lib/features/downloads/downloads_page.dart). */
internal class DownloadsPage(app: EngineTvActivity) : TvPage(app) {
    private class Block(val line: LineBox, val status: android.widget.TextView, val track: View, val bar: View, val buttons: LinearLayout) { var drawn = "" }

    override val view = lines()
    private val note = app.pageTitle("下载", "")
    private val held = app.text(18, Tv.WARN, value = "正在播放，下载已暂停，关掉播放页后自动继续")
    private val speed = PillButton(app, "", Icon.SPEED) { chooseLimit() }
    private val pause = PillButton(app, "", Icon.PAUSE_CIRCLE_OUTLINE) { run { browser.setPauseWhilePlaying(!browser.pauseWhilePlaying, app.downloadDir); draw() } }
    private val blocks = HashMap<String, Block>()
    private var active: DownloadEntry? = null
    private var empty: View? = null
    private val waiting = AtomicBoolean()

    override fun start() {
        view.add(note)
        view.add(LineBox(app).apply {
            addView(speed, linear(end = 16))
            addView(pause)
        }, w = WRAP, top = 24)
        view.add(held, top = 12)
        app.downloadDir.mkdirs()
        // The downloader speaks from its own threads, many times a second.
        browser.downloads(app.downloadDir).setListener(object : DownloadListener {
            override fun progress(id: String, addedMs: Long, progressSeq: ULong, received: Long, total: Long?) {
                view.post {
                    if (!view.isAttachedToWindow) return@post
                    val latest = active?.withProgress(id, addedMs, progressSeq, received, total) ?: return@post
                    active = latest
                    blocks[id]?.let { fill(it, latest) }
                }
            }
            override fun changed() {
                if (waiting.getAndSet(true)) return
                view.postDelayed({ waiting.set(false); if (view.isAttachedToWindow) draw() }, 300)
            }
        })
        draw()
    }

    override fun close() {
        runCatching { browser.downloads(app.downloadDir).setListener(null) }
        super.close()
    }

    override fun returned() = draw()

    private fun limit(mb: UInt) = if (mb == 0u) "不限" else "$mb MB/s"

    private fun chooseLimit() = stage.choose("下载限速", downloadSpeedLimits().map { it to limit(it) }, browser.downloads(app.downloadDir).speedLimit(), "单个连接、一次只下一个") {
        browser.setSpeedLimit(it, app.downloadDir)
        draw()
    }

    internal fun draw() {
        val queue = browser.downloads(app.downloadDir)
        val entries = browser.downloadsShown(app.downloadDir)
        active = entries.firstOrNull { it.state == DownloadState.DOWNLOADING }
        note.noteText(if (entries.isEmpty()) "在详情页按「下载」，没有网络时也能在这里看" else "已下载 ${entries.count { it.state == DownloadState.DONE }} 个 · 共 ${entries.size} 个")
        speed.label = "限速：${limit(queue.speedLimit())}"
        pause.label = "播放时暂停下载：${if (browser.pauseWhilePlaying) "开" else "关"}"
        held.visibility = if (queue.waitingForPlayback()) View.VISIBLE else View.GONE
        for (gone in blocks.keys - entries.map { it.id }.toSet()) blocks.remove(gone)?.let {
            val had = it.line.hasFocus()
            view.column.removeView(it.line)
            if (had) view.focusFirst()
        }
        if (entries.isEmpty()) {
            if (empty == null) empty = app.hint(Icon.DOWNLOAD_FOR_OFFLINE, "还没有下载", "下载好的电影和剧集会列在这里，播放不走网络").also { view.add(it, top = 80) }
            return
        }
        empty?.let(view.column::removeView)
        empty = null
        entries.forEachIndexed { i, e ->
            val block = blocks.getOrPut(e.id) { newBlock(e).also { view.column.addView(it.line, 3 + i, linear(FILL, top = 28, start = Tv.SAFE, end = Tv.SAFE)) } }
            fill(block, e)
        }
    }

    private fun newBlock(e: DownloadEntry): Block {
        val status = app.text(18, Tv.TEXT3)
        val track = android.widget.FrameLayout(app).apply { background = Tv.round(0x22FFFFFF, 3f) }
        val bar = View(app).apply { background = Tv.round(Tv.ACCENT, 3f) }
        track.addView(bar, frame(0, 6))
        val buttons = app.row()
        val line = LineBox(app, block = true) {
            addView(app.text(22, value = listOfNotNull(e.item.seriesName, PlayerRules.episodeCode(e.item), e.item.name).joinToString("  ")))
            addView(status, linear(top = 6))
            addView(track, linear(640, 6, top = 10))
            addView(buttons, linear(top = 14))
        }
        return Block(line, status, track, bar, buttons)
    }

    private fun fill(block: Block, e: DownloadEntry) {
        val total = e.total ?: 0L
        val size = PlayerRules.size(if (total > 0) total else e.received)
        val part = if (total > 0) (e.received.toDouble() / total).coerceIn(0.0, 1.0) else null
        val status = when (e.state) {
            DownloadState.DONE -> if (e.played) "$size · 已看完" else if (e.positionMs > 0) "$size · 看到 ${PlayerRules.clock(e.positionMs)}" else size
            DownloadState.DOWNLOADING -> "下载中 ${part?.let { String.format(java.util.Locale.ROOT, "%.1f%%", it * 100) }.orEmpty()} · ${PlayerRules.size(e.received)} / $size"
            DownloadState.QUEUED -> "等待下载"
            DownloadState.PAUSED -> "已暂停 · ${PlayerRules.size(e.received)} / $size"
            DownloadState.FAILED -> "下载失败：${e.error ?: "未知错误"}"
        }
        block.status.text = listOf(PlayerRules.resolution(e.source), status, e.attachmentStatus).filter { it.isNotEmpty() }.joinToString(" · ")
        block.status.setTextColor(if (e.state == DownloadState.FAILED) Tv.BAD else Tv.TEXT3)
        block.track.visibility = if (e.state != DownloadState.DONE && part != null) View.VISIBLE else View.GONE
        block.bar.layoutParams = block.bar.layoutParams.apply { width = (640 * (part ?: 0.0)).toInt() }
        val goes = e.positionMs > 0 && !e.played
        val drawn = "${e.addedMs} ${e.state} $goes ${e.canRetryAttachments}"
        if (block.drawn == drawn) return
        block.drawn = drawn
        val had = block.buttons.hasFocus()
        block.buttons.removeAllViews()
        val queue = browser.downloads(app.downloadDir)
        // The newest state counts when the button is pressed, not the one drawn with it.
        fun now(remove: Boolean = false, act: suspend (DownloadEntry) -> Unit) = run {
            try {
                val current = browser.currentDownload(e.id, app.downloadDir)
                if (e.addedMs != current.addedMs || !e.state.allowsAction(current.state, remove))
                    throw FormException("下载状态已变更，请重新选择操作")
                act(current)
            } finally {
                if (isActive) draw()
            }
        }
        fun go() = now { browser.resumeDownload(it, app.downloadDir) }
        val main = when (e.state) {
            DownloadState.DONE -> PillButton(app, if (goes) "继续播放" else "播放", Icon.PLAY_ARROW) { now { app.startActivity(EnginePlayerActivity.offline(app, it)) } }
            DownloadState.DOWNLOADING, DownloadState.QUEUED -> PillButton(app, "暂停", Icon.PAUSE) { now { queue.pause(it.id) } }
            DownloadState.PAUSED -> PillButton(app, "继续下载", Icon.DOWNLOAD) { go() }
            DownloadState.FAILED -> PillButton(app, "重试", Icon.REFRESH) { go() }
        }
        block.buttons.addView(main)
        if (e.canRetryAttachments) block.buttons.addView(PillButton(app, "补下失败附件", Icon.REFRESH) {
            now { browser.saveAttachments(it, app.downloadDir, null) }
        }, linear(start = 16))
        block.buttons.addView(CircleButton(app, Icon.DELETE_OUTLINE, if (e.state == DownloadState.DONE) "删除下载的文件" else "取消下载") {
            fun remove() = now(remove = true) { browser.removeDownload(e, app.downloadDir) }
            if (e.state == DownloadState.DONE) stage.confirm("删除下载的文件？", "《${PlayerRules.title(e.item)}》会从这台设备上删除，要看的话得重新下载。", "删除", Icon.DELETE_FOREVER, danger = true) { remove() }
            else remove()
        }, linear(68, 68, start = 16))
        if (had) main.requestFocus()
    }
}
