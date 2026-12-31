package com.viora.nativeplayer.tv

import android.app.AlertDialog
import android.text.InputType
import android.view.View
import android.view.accessibility.AccessibilityNodeInfo
import android.view.inputmethod.EditorInfo
import android.view.inputmethod.InputMethodManager
import android.widget.EditText
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.TextView
import androidx.core.view.accessibility.AccessibilityNodeInfoCompat
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.launch
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.withContext
import uniffi.viora_engine.AggregatedTitle
import uniffi.viora_engine.ItemKind
import uniffi.viora_engine.MediaLibrary
import uniffi.viora_engine.ServerItem

/** Keep a failure local to its row so that e.g. a TMDB timeout cannot hide the user's library. */
internal fun MobileActivity.load(body: LinearLayout, title: String, fetch: suspend (LinearLayout) -> Unit) {
    val slot = column()
    body.addView(slot, linear(FILL))
    fun retry() {
        slot.removeAllViews()
        val waiting = row {
            addView(spinner(dp(16), Tv.ACCENT))
            addView(label(title, 14, Tv.TEXT3), linear(start = dp(10)))
        }
        slot.addView(waiting, linear(FILL, top = dp(16), bottom = dp(16)))
        work {
            try {
                fetch(slot)
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                slot.addView(row("$title · 点按重试", EngineBrowser.describe(failure), Icon.REFRESH, Tv.WARN) {
                    retry()
                }.apply { background = surface() }, linear(FILL, top = dp(8)))
            } finally {
                slot.removeView(waiting)
            }
        }
    }
    retry()
}

internal fun MobileActivity.mine() = page("") { body ->
    val count = browser.visibleServers().size
    body.addView(row {
        addView(icon(Icon.PERSON, dp(38), 0xFFC3C6CE.toInt()).apply {
            scaleType = ImageView.ScaleType.CENTER
            background = Tv.round(0xFF2A2D38.toInt(), dp(34).toFloat())
        }, linear(dp(68), dp(68)))
        addView(column {
            addView(label("我的", 21, bold = true).apply {
                if (android.os.Build.VERSION.SDK_INT >= 28) isAccessibilityHeading = true
            })
            addView(label(if (count == 0) "还没有添加服务器" else "已添加 $count 台服务器", 14, Tv.TEXT2), linear(top = dp(4)))
        }, linear(0, start = dp(16), weight = 1f))
    }, linear(FILL, top = dp(6), bottom = dp(18)))
    val form = MobileForm(this, body)
    form.entry("观看记录", "", Icon.HISTORY, 0xFFF68937.toInt(), ::selectHistory)
    form.entry("收藏", "", Icon.FAVORITE, 0xFFFF4668.toInt()) {
        page("收藏") { items ->
            load(items, "收藏") {
                suspend fun draw(titles: List<AggregatedTitle>, complete: Boolean) {
                    val cards = withContext(Dispatchers.Default) { titles.mapNotNull { it.copies.firstOrNull()?.let(::card) } }
                    showGrid(items, cards, incremental = true, complete = complete)
                }
                val (all, missed) = browser.favorites { draw(it, false) }
                unavailable(items, missed)
                draw(all, true)
            }
        }
    }
    form.entry("下载", "", Icon.DOWNLOAD, 0xFF21BAAC.toInt()) { page("下载", ::downloadsPage) }
}

internal fun MobileActivity.unavailable(body: LinearLayout, names: List<String>) {
    if (names.isNotEmpty()) body.addView(row("部分服务器未响应，点按重试", names.joinToString("、"),
        Icon.CLOUD_OFF, Tv.WARN, ::refresh).apply { background = surface() }, linear(FILL, bottom = dp(6)))
}

internal fun MobileActivity.history(body: LinearLayout) {
    load(body, "观看记录") {
        suspend fun draw(history: History, complete: Boolean) {
            val cards = withContext(Dispatchers.Default) { (history.resume + history.played).map { watchedCard(it) } }
            showGrid(body, cards, incremental = true, complete = complete)
        }
        val history = browser.history { draw(it, false) }
        unavailable(body, history.missed)
        draw(history, true)
    }
}

internal fun MobileActivity.library(body: LinearLayout) {
    val kids = browser.settings.parental().enabled
    val servers = browser.visibleServers()
    if (servers.isEmpty()) body.addView(column {
        background = surface()
        setPadding(dp(20), dp(24), dp(20), dp(24))
        addView(label("还没有可用的服务器", 17, bold = true))
        if (!kids) addView(label("点右上角添加 Emby、Jellyfin、Plex 或飞牛影视服务器。添加后就能在这里浏览媒体库。", 14, Tv.TEXT2)
            .apply { setLineSpacing(dp(4).toFloat(), 1f) }, linear(FILL, top = dp(10)))
    }, linear(FILL, top = dp(8)))
    else body.addView(row {
        addView(label("我的服务器", 14, Tv.ACCENT, true), linear(0, start = dp(4), weight = 1f))
        addView(button(if (libraryProbing) "测速中…" else "测速全部") { probeAll(servers.map { it.id }, quiet = false) }.apply {
            minHeight = dp(40)
            setPadding(dp(12), dp(4), dp(12), dp(4))
        })
    }, linear(FILL, top = dp(2)))
    // The stable app measured every server quietly the first time 资源库 opened.
    if (servers.isNotEmpty() && !libraryProbed) {
        libraryProbed = true
        probeAll(servers.map { it.id }, quiet = true)
    }
    servers.forEachIndexed { at, record ->
        val fastest = record.lines.firstOrNull { it.id == record.activeLineId } ?: record.lines.filter { it.latencyMs != null }.minByOrNull { it.latencyMs!! }
        val status = when {
            record.lines.isNotEmpty() && record.lines.all { it.latencyMs == null } && libraryProbed && !libraryProbing -> "未连通"
            fastest?.latencyMs != null -> "${fastest.name} · ${fastest.latencyMs} ms"
            else -> null
        }
        body.addView(row {
            background = surface()
            setPadding(0, dp(6), dp(6), dp(6))
            addView(row {
                addView(kindLogo(this@library, record.kind, dp(36)), linear(dp(36), dp(36), start = dp(14)))
                addView(column {
                    addView(label(nameOf(record), 16, bold = true))
                    addView(label(listOfNotNull(kindName(record.kind), status).joinToString("  ·  "), 13,
                        if (status == "未连通") Tv.WARN else Tv.TEXT2), linear(top = dp(3)))
                }, linear(0, start = dp(12), weight = 1f))
                minimumHeight = dp(64)
                if (kids) addView(icon(Icon.CHEVRON_RIGHT, dp(18), Tv.TEXT3))
                touch { serverLibrary(record.id, nameOf(record)) }
                // Long press moves the card, as the stable app's menu did.
                if (!kids && servers.size > 1) setOnLongClickListener {
                    val moves = listOfNotNull(
                        ("向前移动" to -1).takeIf { at > 0 },
                        ("向后移动" to 1).takeIf { at < servers.lastIndex },
                    )
                    AlertDialog.Builder(this@library).setTitle(nameOf(record))
                        .setItems(moves.map { it.first }.toTypedArray()) { _, which ->
                            browser.move(record.id, moves[which].second)
                            refresh()
                        }.show()
                    true
                }
            }, linear(0, weight = 1f))
            if (!kids) addView(tool(Icon.TUNE, "管理${nameOf(record)}") { manageServer(record.id) })
        }, linear(FILL, top = dp(10)))
    }
}

// Kept for the app's life: going back to 资源库 must not measure again, nor forget a run in progress.
private var libraryProbed = false
private var libraryProbing = false

private fun MobileActivity.probeAll(ids: List<String>, quiet: Boolean) {
    if (libraryProbing || ids.isEmpty()) return
    libraryProbing = true
    if (!quiet) toast("正在测速 ${ids.size} 台服务器…")
    detached {
        try {
            coroutineScope { ids.forEach { id -> launch { runCatching { browser.probe(id) } } } }
        } finally {
            libraryProbing = false
        }
        if (!quiet) toast("测速完成")
        if (onLibraryRoot) refresh()
    }
}

private fun MobileActivity.serverLibrary(server: String, name: String) = page(name) { body ->
    load(body, "继续观看") { slot ->
        shelf(slot, "继续观看", browser.resumeOf(server, 16).map { watchedCard(ServerItem(server, it), continueWatching = true) })
    }
    load(body, "媒体库") { slot ->
        val libraries = browser.librariesOf(server)
        if (libraries.isEmpty()) slot.addView(emptyState(Icon.VIDEO_LIBRARY_OUTLINED, "此账号暂无媒体库"), linear(FILL))
        val form = MobileForm(this, slot)
        for (item in libraries) form.entry(item.name, "", Icon.VIDEO_LIBRARY_OUTLINED) {
            libraryWall(server, item)
        }
    }
    load(body, "最近入库") { slot ->
        shelf(slot, "最近入库", browser.latestOf(server, null, 30).map { card(ServerItem(server, it)) })
    }
}

private fun MobileActivity.libraryWall(server: String, library: MediaLibrary) {
    var sort = 0
    val labels = arrayOf("最近添加", "名称", "上映时间", "评分")
    page(library.name) { body ->
        val data = LibraryWallData(browser, server, library) { card(it) }
        load(body, "影片") {
            data.load(sort)
            val change = button("按${labels[sort]}排序") {}
            body.addView(change, linear(FILL))
            var drawing: Job? = null
            var retry: View? = null
            lateinit var fetchPage: suspend () -> Unit
            fun draw(append: Boolean) {
                change.text = "${data.total} 项  ·  按${labels[sort]}排序"
                showGrid(body, data.cards, incremental = append, complete = data.next == null) {
                    if (data.next != null && data.next != 0 && retry == null && drawing?.isActive != true) {
                        drawing = work { fetchPage() }
                    }
                }
            }
            fetchPage = {
                retry?.let(body::removeView)
                retry = null
                try {
                    val append = data.next != 0
                    data.load(sort)
                    draw(append)
                } catch (cancelled: CancellationException) {
                    throw cancelled
                } catch (failure: Exception) {
                    retry = row("影片 · 点按重试", EngineBrowser.describe(failure), Icon.REFRESH, Tv.WARN) {
                        drawing = work { fetchPage() }
                    }.also { body.addView(it, linear(FILL)) }
                }
            }
            draw(false)
            change.setOnClickListener {
                AlertDialog.Builder(this).setTitle("排序").setSingleChoiceItems(labels, sort) { d, i ->
                    d.dismiss()
                    if (sort == i) return@setSingleChoiceItems
                    drawing?.cancel()
                    sort = i
                    data.reset()
                    if (data.paged) {
                        change.text = "按${labels[sort]}排序"
                        clearLibraryGrid()
                    }
                    drawing = work { fetchPage() }
                }.show()
            }
        }
    }
}

internal fun MobileActivity.search() {
    var query = ""
    var filter = 0
    page("搜索") { body ->
        val prompt = "片名、拼音首字母或全拼"
        val box = object : EditText(this) {
            override fun onSizeChanged(w: Int, h: Int, oldw: Int, oldh: Int) {
                super.onSizeChanged(w, h, oldw, oldh)
                val room = w - compoundPaddingLeft - compoundPaddingRight
                hint = if (paint.measureText(prompt) > room) "片名或拼音" else prompt
            }

            override fun onInitializeAccessibilityNodeInfo(info: AccessibilityNodeInfo) {
                super.onInitializeAccessibilityNodeInfo(info)
                AccessibilityNodeInfoCompat.wrap(info).hintText = prompt
            }
        }.apply {
            setText(query)
            setSelection(query.length)
            inputType = InputType.TYPE_CLASS_TEXT
            isSingleLine = true
            imeOptions = EditorInfo.IME_ACTION_SEARCH
            styleInput(this)
        }
        fun submit(raw: String) {
            val value = raw.trim()
            if (value.isEmpty()) return toast("请输入片名或拼音")
            query = value
            filter = 0
            browser.rememberSearch(value)
            refresh()
        }
        box.addTextChangedListener(object : android.text.TextWatcher {
            override fun beforeTextChanged(s: CharSequence?, start: Int, count: Int, after: Int) = Unit
            override fun onTextChanged(s: CharSequence?, start: Int, before: Int, count: Int) = Unit
            override fun afterTextChanged(text: android.text.Editable?) {
                // Clearing the box drops the old results and brings back recent searches, as the stable app did.
                if (text.isNullOrEmpty() && query.isNotEmpty()) {
                    query = ""
                    filter = 0
                    box.post(::refresh)
                }
            }
        })
        box.setOnEditorActionListener { _, action, _ ->
            if (action == EditorInfo.IME_ACTION_SEARCH) { submit(box.text.toString()); true } else false
        }
        body.addView(row {
            addView(box, linear(0, weight = 1f))
            addView(primary("搜索") { submit(box.text.toString()) }, linear(start = dp(8)))
        })
        if (query.isBlank()) {
            box.requestFocus()
            box.post { if (box.hasFocus()) getSystemService(InputMethodManager::class.java).showSoftInput(box, 0) }
            val recent = browser.recentSearches()
            if (recent.isNotEmpty()) {
                body.addView(row {
                    addView(label("最近搜索", 16, bold = true), linear(0, weight = 1f))
                    addView(tool(Icon.DELETE_OUTLINE, "清除搜索记录") { browser.forgetSearches(); refresh() })
                }, linear(FILL, top = dp(10)))
                for (word in recent) body.addView(row {
                    addView(button(word) { submit(word) }, linear(0, weight = 1f))
                    addView(tool(Icon.DELETE_OUTLINE, "删除搜索记录 $word") { browser.forgetSearches(word); refresh() })
                }, linear(FILL, top = dp(4)))
            }
        } else {
            var entries = emptyList<Pair<ServerItem, Int>>()
            var loading = true
            fun draw(reset: Boolean = false) {
                val filtered = entries.filter { (it, _) ->
                    val tv = it.item.kind == ItemKind.SERIES || it.item.kind == ItemKind.EPISODE
                    filter == 0 || tv == (filter == 2)
                }
                if (loading && filtered.isEmpty() && !reset) return
                // The final batch can equal the last partial list. Still commit it so a pending
                // return position is resolved against the complete result, after ListAdapter's diff.
                showGrid(body, filtered.map { (it, copies) -> card(it, copies) }, incremental = !reset, complete = !loading)
            }
            body.addView(row {
                background = surface(16)
                setPadding(dp(3), dp(3), dp(3), dp(3))
                fun selectFilter() {
                    for (i in 0 until childCount) (getChildAt(i) as TextView).apply {
                        isSelected = filter == i
                        background = if (isSelected) Tv.round(0x33A9B6FF, dp(12).toFloat()) else null
                        setTextColor(if (isSelected) Tv.ACCENT else Tv.TEXT2)
                    }
                }
                listOf("全部", "电影", "剧集").forEachIndexed { index, title ->
                    addView(button(title) {
                        if (filter == index) return@button
                        filter = index
                        selectFilter()
                        draw(reset = true)
                    }, linear(0, weight = 1f))
                }
                selectFilter()
            }, linear(FILL, top = dp(10), bottom = dp(8)))
            load(body, "搜索结果") { slot ->
                loading = true
                suspend fun display(groups: List<AggregatedTitle>) {
                    currentCoroutineContext().ensureActive()
                    entries = groups.mapNotNull { group -> group.copies.firstOrNull()?.let { it to group.copies.size } }
                    draw()
                }
                val (found, missed) = browser.search(query, ::display)
                loading = false
                display(found)
                unavailable(slot, missed)
            }
        }
    }
}
