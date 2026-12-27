package com.viora.nativeplayer.tv

import android.app.AlertDialog
import android.text.InputType
import android.view.inputmethod.EditorInfo
import android.view.inputmethod.InputMethodManager
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.TextView
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.withContext
import uniffi.viora_engine.AggregatedTitle
import uniffi.viora_engine.ItemKind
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

internal fun MobileActivity.mine() = page("我的") { body ->
    val form = MobileForm(this, body)
    form.entry("观看记录", "继续观看与最近播放", Icon.HISTORY, action = ::selectHistory)
    form.entry("收藏", "所有服务器的收藏", Icon.FAVORITE, 0xFFFF93AD.toInt()) {
        page("收藏") { items ->
            load(items, "收藏") {
                val (all, missed) = browser.favorites()
                unavailable(items, missed)
                showGrid(items, all.mapNotNull { it.copies.firstOrNull()?.let(::card) })
            }
        }
    }
    form.entry("下载", "离线播放和下载管理", Icon.DOWNLOAD, 0xFF80D8C5.toInt()) { page("下载", ::downloadsPage) }
}

internal fun MobileActivity.unavailable(body: LinearLayout, names: List<String>) {
    if (names.isNotEmpty()) body.addView(row("部分服务器未响应，点按重试", names.joinToString("、"),
        Icon.CLOUD_OFF, Tv.WARN, ::refresh).apply { background = surface() }, linear(FILL, bottom = dp(6)))
}

internal fun MobileActivity.history(body: LinearLayout) {
    load(body, "观看记录") {
        val history = browser.history()
        unavailable(body, history.missed)
        showGrid(body, (history.resume + history.played).map(::card))
    }
}

internal fun MobileActivity.library(body: LinearLayout) {
    val kids = browser.settings.parental().enabled
    val servers = browser.visibleServers()
    if (servers.isEmpty()) body.addView(emptyState(Icon.DNS_OUTLINED, "还没有可用的服务器"), linear(FILL))
    else body.addView(label("我的服务器", 14, Tv.ACCENT, true), linear(FILL, start = dp(4), top = dp(2)))
    for (record in servers) {
        body.addView(row {
            background = surface()
            setPadding(0, dp(6), dp(6), dp(6))
            addView(row {
                addView(kindLogo(this@library, record.kind, dp(36)), linear(dp(36), dp(36), start = dp(14)))
                addView(column {
                    addView(label(nameOf(record), 16, bold = true))
                    addView(label(kindName(record.kind), 13, Tv.TEXT2), linear(top = dp(3)))
                }, linear(0, start = dp(12), weight = 1f))
                minimumHeight = dp(64)
                if (kids) addView(icon(Icon.CHEVRON_RIGHT, dp(18), Tv.TEXT3))
                touch { serverLibrary(record.id, nameOf(record)) }
            }, linear(0, weight = 1f))
            if (!kids) addView(tool(Icon.TUNE, "管理${nameOf(record)}") { manageServer(record.id) })
        }, linear(FILL, top = dp(10)))
    }
    if (!kids) {
        val add = if (servers.isEmpty()) primary("添加服务器") { editServer() } else button("添加服务器") { editServer() }
        body.addView(leadingIcon(add, Icon.ADD), linear(FILL, top = dp(14)))
    }
}

private fun MobileActivity.serverLibrary(server: String, name: String) = page(name) { body ->
    load(body, "继续观看") { slot ->
        shelf(slot, "继续观看", browser.resumeOf(server, 24).map { card(ServerItem(server, it)) })
    }
    load(body, "媒体库") { slot ->
        val libraries = browser.librariesOf(server)
        if (libraries.isEmpty()) slot.addView(emptyState(Icon.VIDEO_LIBRARY_OUTLINED, "此账号暂无媒体库"), linear(FILL))
        val form = MobileForm(this, slot)
        for (item in libraries) form.entry(item.name, "", Icon.VIDEO_LIBRARY_OUTLINED) {
            libraryWall(server, item.id, item.name)
        }
    }
    load(body, "最近入库") { slot ->
        shelf(slot, "最近入库", browser.latestOf(server, null, 30).map { card(ServerItem(server, it)) })
    }
}

private fun MobileActivity.libraryWall(server: String, id: String, title: String) {
    var sort = 0
    val labels = arrayOf("最近添加", "名称", "上映时间", "评分")
    page(title) { body ->
        load(body, "影片") {
            val items = browser.itemsOf(server, id)
            val change = button("按${labels[sort]}排序") {}
            body.addView(change, linear(FILL))
            fun draw() = work {
                val sorted = withContext(Dispatchers.Default) { sortLibrary(items, sort) }
                change.text = "${items.size} 项  ·  按${labels[sort]}排序"
                showGrid(body, sorted.map { card(ServerItem(server, it)) })
            }
            var drawing = draw()
            change.setOnClickListener {
                AlertDialog.Builder(this).setTitle("排序").setSingleChoiceItems(labels, sort) { d, i ->
                    d.dismiss()
                    drawing.cancel()
                    sort = i
                    drawing = draw()
                }.show()
            }
        }
    }
}

internal fun MobileActivity.search() {
    var query = ""
    var filter = 0
    page("搜索") { body ->
        val box = EditText(this).apply {
            hint = "片名、拼音首字母或全拼"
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
                val form = MobileForm(this, body)
                for (word in recent) form.entry(word, "", Icon.HISTORY) { submit(word) }
            }
        } else {
            var entries = emptyList<ServerItem>()
            var loading = true
            fun draw(reset: Boolean = false) {
                val filtered = entries.filter {
                    val tv = it.item.kind == ItemKind.SERIES || it.item.kind == ItemKind.EPISODE
                    filter == 0 || tv == (filter == 2)
                }
                if (loading && filtered.isEmpty() && !reset) return
                // The final batch can equal the last partial list. Still commit it so a pending
                // return position is resolved against the complete result, after ListAdapter's diff.
                showGrid(body, filtered.map(::card), incremental = !reset, complete = !loading)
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
                    entries = groups.mapNotNull { it.copies.firstOrNull() }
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
