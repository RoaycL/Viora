package com.viora.nativeplayer.tv

import android.text.Editable
import android.text.TextWatcher
import android.view.Gravity
import android.view.View
import android.view.inputmethod.EditorInfo
import android.widget.LinearLayout
import java.util.concurrent.atomic.AtomicBoolean
import kotlinx.coroutines.Job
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
        fun cards(titles: List<AggregatedTitle>) = titles.map { app.cards.poster(it) { returned() } }
        val (titles, missed) = browser.favorites { show("${it.size} 部作品 · 同步中", cards(it), true) { View(app) } }
        show("${titles.size} 部作品${missing(missed)}", cards(titles), false) {
            if (missed.isNotEmpty()) app.hint(Icon.CLOUD_OFF, "暂时无法获取完整收藏", "有服务器没有响应，请稍后刷新", PillButton(app, "重试", Icon.REFRESH) { returned() })
            else app.hint(Icon.FAVORITE_BORDER, "还没有收藏", "在作品详情页点「收藏」，就会出现在这里")
        }
    }
}

internal class HistoryPage(app: EngineTvActivity) : CollectionPage(app, "观看记录", Shape.LANDSCAPE) {
    override suspend fun load() {
        fun cards(h: History) = (h.resume + h.played).map { app.cards.watched(it, { returned() }) }
        fun note(h: History) = "继续观看 ${h.resume.size} · 最近看过 ${h.played.size}"
        val all = browser.history { show(note(it) + " · 同步中", cards(it), true) { View(app) } }
        show(note(all) + missing(all.missed), cards(all), false) { app.hint(Icon.HISTORY, "还没有观看记录", "看过的电影和剧集会出现在这里，下次从上次停下的地方接着看") }
    }
}

/** 搜索 (lib/features/search/search_page.dart): the servers' titles by name, pinyin or initials. */
internal class SearchPage(app: EngineTvActivity) : TvPage(app) {
    private val head = LineBox(app, block = true)
    private val box = Field(app, null, hint = "搜索电影、剧集", action = EditorInfo.IME_ACTION_SEARCH) { go() }
    private val status = app.text(18, Tv.TEXT3, value = ABOUT)
    private val under = LineBox(app, block = true)
    override val view = wall(Shape.POSTER, head)
    private var asked: Job? = null
    private var searched = ""
    private var found: List<AggregatedTitle> = emptyList()
    private var kind = 0
    private var busy = false

    override fun start() {
        head.gravity = Gravity.CENTER_HORIZONTAL
        head.setPadding(0, Tv.PAGE_TOP, 0, 8)
        box.box.setPadding(76, 0, 28, 0)
        box.box.setTextSize(android.util.TypedValue.COMPLEX_UNIT_PX, 26f)
        head.addView(LineBox(app).apply {
            gravity = Gravity.CENTER_VERTICAL
            addView(android.widget.FrameLayout(app).apply {
                addView(box, FILL, WRAP)
                addView(app.icon(Icon.SEARCH, 32, Tv.TEXT2), frame(32, 32, Gravity.CENTER_VERTICAL or Gravity.START, left = 26))
            }, linear(880))
            addView(PillButton(app, "搜索", onPress = ::go), linear(start = 16))
        })
        head.addView(status, linear(top = 16))
        head.addView(under, linear(FILL))
        box.box.addTextChangedListener(object : TextWatcher {
            override fun beforeTextChanged(s: CharSequence?, a: Int, b: Int, c: Int) = Unit
            override fun onTextChanged(s: CharSequence?, a: Int, b: Int, c: Int) = Unit
            override fun afterTextChanged(s: Editable?) = say()
        })
        idle()
    }

    private fun go() { search(box.value) }

    private fun say() {
        val text = box.value.trim()
        status.text = if (busy) "正在查询其他服务器…" else if (text.isNotEmpty() && text != searched) "按输入法的搜索键开始" else ABOUT
    }

    private fun clear() {
        under.removeAllViews()
        under.forget()
    }

    /** Nothing searched yet: what was searched before, or a hint. */
    private fun idle() {
        clear()
        val recent = browser.recentSearches()
        if (recent.isEmpty()) {
            under.addView(app.hint(Icon.MANAGE_SEARCH, "想看什么？", "输入片名，在所有服务器里一起找；同一部作品在几台服务器上都有，会合并成一张卡片"), linear(FILL, top = 56))
            return
        }
        under.gravity = Gravity.CENTER_HORIZONTAL
        under.addView(app.row {
            addView(app.text(24, face = Tv.BOLD, value = "最近搜索"))
            addView(Chip(app, "清除", high = 44, size = 18) { browser.forgetSearches(); box.box.requestFocus(); idle() }, linear(start = 16))
        }, linear(top = 56))
        var line: LinearLayout? = null
        var used = 0
        for (q in recent) {
            val width = 90 + q.sumOf { (if (it.code > 0x2E80) 22 else 12).toInt() }.coerceAtMost(420)
            if (line == null || used + width > 1400) {
                line = app.row().also { under.addView(it, linear(top = 18)) }
                used = 0
            }
            line.addView(Chip(app, q, icon = Icon.HISTORY) { box.value = q; search(q) }, linear(start = 6, end = 6))
            used += width + 12
        }
    }

    internal fun search(typed: String) {
        val text = typed.trim()
        if (text.isEmpty()) return
        if (box.value.trim() != text) box.value = text
        browser.rememberSearch(text)
        searched = text
        busy = true
        kind = 0
        found = emptyList()
        asked?.cancel()
        results()
        asked = scope.launch {
            try {
                val (all, missed) = browser.search(text) {
                    if (isActive && it != found) {
                        found = it
                        results()
                    }
                }
                if (!isActive) return@launch
                busy = false
                if (all.isEmpty() || all != found) {
                    found = all
                    results()
                } else say()
                if (missed.isNotEmpty()) status.text = "没有连上：${missed.joinToString("、")}"
                view.post { if (!busy && box.value.trim() == text && view.count > 0 && box.box.isFocused) view.focusCard() }
            } catch (cancelled: kotlinx.coroutines.CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                busy = false
                say()
                clear()
                view.cards(emptyList())
                under.addView(app.hint(Icon.CLOUD_OFF, "搜索失败", EngineBrowser.describe(failure), PillButton(app, "重试", Icon.REFRESH) { search(text) }), linear(FILL, top = 80))
            }
        }
    }

    private fun of(t: AggregatedTitle, k: Int) = k == 0 || (t.copies.first().item.kind == ItemKind.SERIES || t.copies.first().item.kind == ItemKind.EPISODE) == (k == 2)

    private fun results() {
        say()
        val had = under.hasFocus()
        clear()
        if (found.isEmpty()) {
            view.cards(emptyList())
            under.addView(if (busy) app.hint(Icon.TRAVEL_EXPLORE, "正在各服务器上查找「$searched」…", "本地索引里没有，稍等服务器返回") else app.hint(Icon.SEARCH_OFF, "没有找到「$searched」", "换个关键词试试，或者用拼音首字母（如 sgdlr）"), linear(FILL, top = 96))
            if (had) box.box.requestFocus()
            return
        }
        var chosen: View? = null
        under.addView(LineBox(app).apply {
            gravity = Gravity.CENTER_VERTICAL
            addView(app.text(28, face = Tv.BOLD, value = "「$searched」"))
            addView(app.text(22, Tv.TEXT3, value = "${found.size} 部作品"), linear(0, WRAP, weight = 1f, start = 12))
            KINDS.forEachIndexed { i, label ->
                val chip = Chip(app, "$label ${found.count { of(it, i) }}", i == kind, high = 52, size = 20) { kind = i; results() }
                if (i == kind) chosen = chip
                addView(chip, linear(end = if (i == KINDS.lastIndex) 24 else 10))
            }
        }, linear(FILL, top = 40, bottom = 16))
        if (had) chosen?.requestFocus()
        view.cards(found.filter { of(it, kind) }.map { t ->
            val o = t.copies.first()
            // Search shows the copy count, so it never needs a server-name lookup.
            val base = app.cards.poster(o)
            Card(base.key, base.title, listOfNotNull(o.item.year?.toString(), if (o.item.kind == ItemKind.SERIES) "剧集" else "电影").joinToString(" · "), base.pic,
                resources = t.copies.size, onMenu = base.onMenu, onPlay = base.onPlay, onOpen = base.onOpen)
        })
    }

    private companion object {
        const val ABOUT = "片名、拼音首字母（如 sgdlr）或全拼都可以 · 同时搜索所有服务器，同一部作品合并显示"
        val KINDS = listOf("全部", "电影", "剧集")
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
        block.status.text = "${PlayerRules.resolution(e.source)} · $status"
        block.status.setTextColor(if (e.state == DownloadState.FAILED) Tv.BAD else Tv.TEXT3)
        block.track.visibility = if (e.state != DownloadState.DONE && part != null) View.VISIBLE else View.GONE
        block.bar.layoutParams = block.bar.layoutParams.apply { width = (640 * (part ?: 0.0)).toInt() }
        val goes = e.positionMs > 0 && !e.played
        val drawn = "${e.state} $goes"
        if (block.drawn == drawn) return
        block.drawn = drawn
        val had = block.buttons.hasFocus()
        block.buttons.removeAllViews()
        val queue = browser.downloads(app.downloadDir)
        // The newest state counts when the button is pressed, not the one drawn with it.
        fun now(act: (DownloadEntry) -> Unit) { queue.entries().firstOrNull { it.id == e.id }?.let(act) }
        fun go() = now { one -> run { browser.resumeDownload(one, app.downloadDir); draw() } }
        val main = when (e.state) {
            DownloadState.DONE -> PillButton(app, if (goes) "继续播放" else "播放", Icon.PLAY_ARROW) { now { app.startActivity(EnginePlayerActivity.offline(app, it)) } }
            DownloadState.DOWNLOADING, DownloadState.QUEUED -> PillButton(app, "暂停", Icon.PAUSE) { queue.pause(e.id); draw() }
            DownloadState.PAUSED -> PillButton(app, "继续下载", Icon.DOWNLOAD) { go() }
            DownloadState.FAILED -> PillButton(app, "重试", Icon.REFRESH) { go() }
        }
        block.buttons.addView(main)
        block.buttons.addView(CircleButton(app, Icon.DELETE_OUTLINE, if (e.state == DownloadState.DONE) "删除下载的文件" else "取消下载") {
            now { one ->
                fun remove() = run { queue.remove(one.id); draw() }
                // A finished file is gone for good; one still on its way starts again with a click.
                if (one.state == DownloadState.DONE) stage.confirm("删除下载的文件？", "《${PlayerRules.title(one.item)}》会从这台设备上删除，要看的话得重新下载。", "删除", Icon.DELETE_FOREVER, danger = true) { remove() } else remove()
            }
        }, linear(68, 68, start = 16))
        if (had) main.requestFocus()
    }
}
