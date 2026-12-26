package com.viora.nativeplayer.tv

import android.app.AlertDialog
import android.graphics.drawable.GradientDrawable
import android.text.InputType
import android.view.Gravity
import android.view.View
import android.view.inputmethod.EditorInfo
import android.widget.EditText
import android.widget.FrameLayout
import android.widget.ImageView
import android.widget.LinearLayout
import androidx.recyclerview.widget.LinearLayoutManager
import androidx.recyclerview.widget.PagerSnapHelper
import androidx.recyclerview.widget.RecyclerView
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import uniffi.viora_engine.ItemKind
import uniffi.viora_engine.PlaybackRequest
import uniffi.viora_engine.ServerItem
import uniffi.viora_engine.TmdbCard
import uniffi.viora_engine.TmdbRow
import uniffi.viora_engine.tmdbNetworks

/** Keep a failure local to its row so that e.g. a TMDB timeout cannot hide the user's library. */
private fun MobileActivity.load(body: LinearLayout, title: String, fetch: suspend (LinearLayout) -> Unit) {
    val slot = column()
    body.addView(slot, linear(FILL))
    fun retry() {
        slot.removeAllViews()
        val waiting = label("正在加载$title…", 14, Tv.TEXT3)
        slot.addView(waiting, linear(FILL, top = dp(10), bottom = dp(10)))
        work {
            try {
                fetch(slot)
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                slot.addView(row("$title · 点按重试", EngineBrowser.describe(failure)) { retry() })
            } finally {
                slot.removeView(waiting)
            }
        }
    }
    retry()
}

internal fun MobileActivity.home(body: LinearLayout) {
    val servers = browser.visibleServers()
    if (servers.isEmpty()) {
        body.addView(label("欢迎使用 Viora", 26, bold = true), linear(FILL, top = dp(10)))
        body.addView(label("连接 Emby、Jellyfin、Plex 或飞牛影视，在这里找到片库和继续观看。", 15, Tv.TEXT2),
            linear(FILL, top = dp(8), bottom = dp(14)))
        if (!browser.settings.parental().enabled) body.addView(button("添加服务器") { editServer() }, linear(FILL))
    }
    if (browser.tmdbOn) load(body, "今日趋势") { slot ->
        val cards = browser.tmdb { it.row(TmdbRow.TRENDING_DAY) }.filter { !it.backdropPath.isNullOrEmpty() }.take(8)
        if (cards.isNotEmpty()) slot.addView(featured(cards), linear(FILL, dp(224), top = dp(12)))
    }
    if (servers.isNotEmpty()) {
        load(body, "继续观看") { slot ->
            val entries = browser.continueWatching()
            shelf(slot, "继续观看", entries.map(::card))
        }
        load(body, "最近入库") { slot ->
            fun draw(entries: List<ServerItem>) {
                slot.removeAllViews()
                shelf(slot, "最近入库", entries.map(::card))
            }
            draw(browser.recentlyAdded { if (it.isNotEmpty()) draw(it) })
            if (slot.childCount == 0) slot.addView(row("浏览资源库", "暂时没有入库记录") { libraryPage() })
        }
    }
    if (!browser.tmdbOn) return
    for ((row, title) in listOf(TmdbRow.NOW_PLAYING to "正在热映", TmdbRow.ON_THE_AIR to "正在播出",
        TmdbRow.TRENDING_WEEK to "本周热门", TmdbRow.ANIME_TODAY to "今日动画", TmdbRow.TOP_RATED_TV to "高分剧集")) {
        load(body, title) { slot -> shelf(slot, title, browser.tmdb { it.row(row) }.map(::card)) }
    }
    load(body, "热门人物") { slot ->
        shelf(slot, "热门人物", browser.tmdb { it.popularPeople() }.map(::card))
    }
    shelf(body, "播出平台", tmdbNetworks().map { network ->
        MobileCard(network.name, "正在播出", Pic("tmdb|${network.logoPath}|w300") {
            PlaybackRequest(browser.tmdbImage(network.logoPath, "w300"), emptyList())
        }) { titles(network.name) { browser.tmdb { it.network(network.id) } } }
    })
}

private fun MobileActivity.featured(cards: List<TmdbCard>): View {
    val list = RecyclerView(this)
    list.layoutManager = LinearLayoutManager(this, LinearLayoutManager.HORIZONTAL, false)
    PagerSnapHelper().attachToRecyclerView(list)
    class FeatureHolder(val box: FrameLayout) : RecyclerView.ViewHolder(box) {
        val photo = ImageView(this@featured).apply { scaleType = ImageView.ScaleType.CENTER_CROP }
        val text = label("", 23, bold = true).apply {
            setPadding(dp(16), dp(54), dp(16), dp(16))
            background = GradientDrawable(GradientDrawable.Orientation.TOP_BOTTOM, intArrayOf(0, 0xE6101018.toInt()))
        }
        val page = label("", 13, bold = true).apply {
            background = Tv.round(0x99000000.toInt(), dp(16).toFloat())
            setPadding(dp(12), dp(5), dp(12), dp(5))
        }
        init {
            box.layoutParams = RecyclerView.LayoutParams(FILL, FILL)
            box.background = Tv.round(Tv.PANEL, dp(18).toFloat())
            box.clipToOutline = true
            box.addView(photo, FILL, FILL)
            box.addView(text, frame(FILL, WRAP, Gravity.BOTTOM))
            box.addView(page, frame(gravity = Gravity.TOP or Gravity.END, top = dp(12), right = dp(12)))
        }
    }
    list.adapter = object : RecyclerView.Adapter<FeatureHolder>() {
        override fun getItemCount() = cards.size
        override fun onCreateViewHolder(parent: android.view.ViewGroup, type: Int) = FeatureHolder(FrameLayout(this@featured))
        override fun onBindViewHolder(holder: FeatureHolder, position: Int) {
            val title = cards[position]
            holder.text.text = title.title
            holder.page.text = "今日趋势  ${position + 1} / ${cards.size}"
            holder.box.touch { detail(title) }
            artwork(holder.photo) { PlaybackRequest(browser.tmdbImage(title.backdropPath.orEmpty(), "w1280"), emptyList()) }
        }
    }
    return list
}

private fun MobileActivity.titles(name: String, fetch: suspend () -> List<TmdbCard>) = page(name) { body ->
    load(body, "作品") { showGrid(body, fetch().map(::card)) }
}

internal fun MobileActivity.mine() = page("我的") { body ->
    body.addView(row("收藏", "所有服务器的收藏") {
        page("收藏") { items ->
            load(items, "收藏") {
                val (all, missed) = browser.favorites()
                unavailable(items, missed)
                showGrid(items, all.mapNotNull { it.copies.firstOrNull()?.let(::card) })
            }
        }
    })
    body.addView(row("下载", "离线播放和下载管理") { page("下载", ::downloadsPage) })
}

private fun MobileActivity.unavailable(body: LinearLayout, names: List<String>) {
    if (names.isNotEmpty()) body.addView(row("部分服务器未响应，点按重试", names.joinToString("、"), ::refresh))
}

internal fun MobileActivity.history(body: LinearLayout) {
    load(body, "观看记录") {
        val history = browser.history()
        unavailable(body, history.missed)
        showGrid(body, (history.resume + history.played).map(::card))
    }
}

private fun MobileActivity.libraryPage() = page("资源库", ::library)

internal fun MobileActivity.library(body: LinearLayout) {
    val kids = browser.settings.parental().enabled
    if (!kids) body.addView(button("添加服务器") { editServer() }, linear(FILL, bottom = dp(10)))
    val servers = browser.visibleServers()
    if (servers.isEmpty()) body.addView(label("还没有可用的服务器", 15, Tv.TEXT2))
    for (record in servers) {
        body.addView(row {
            addView(row(nameOf(record), kindName(record.kind)) {
                page(nameOf(record)) { library ->
                    load(library, "媒体库") { slot ->
                        val libraries = browser.librariesOf(record.id)
                        if (libraries.isEmpty()) slot.addView(label("此账号暂无媒体库", 15, Tv.TEXT2))
                        for (item in libraries) slot.addView(row(item.name) { libraryWall(record.id, item.id, item.name) })
                    }
                    load(library, "最近入库") { slot ->
                        shelf(slot, "最近入库", browser.latestOf(record.id, null, 30).map { card(ServerItem(record.id, it)) })
                    }
                }
            }, linear(0, weight = 1f))
            if (!kids) addView(tool(Icon.TUNE, "管理${nameOf(record)}") { manageServer(record.id) })
        }, linear(FILL))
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
            minHeight = dp(48)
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
            addView(button("搜索") { submit(box.text.toString()) })
        })
        if (query.isBlank()) {
            box.requestFocus()
            val recent = browser.recentSearches()
            if (recent.isNotEmpty()) {
                body.addView(row("清除搜索记录") { browser.forgetSearches(); refresh() })
                for (word in recent) body.addView(row(word) { submit(word) })
            }
        } else load(body, "搜索结果") {
            val (found, missed) = browser.search(query)
            unavailable(body, missed)
            val entries = found.mapNotNull { it.copies.firstOrNull() }
            fun draw() {
                val filtered = entries.filter {
                    val tv = it.item.kind == ItemKind.SERIES || it.item.kind == ItemKind.EPISODE
                    filter == 0 || tv == (filter == 2)
                }
                showGrid(body, filtered.map(::card))
            }
            body.addView(row {
                listOf("全部", "电影", "剧集").forEachIndexed { index, title ->
                    addView(button(title) {
                        filter = index
                        for (i in 0 until childCount) getChildAt(i).alpha = if (index == i) 1f else .65f
                        draw()
                    }.apply { alpha = if (filter == index) 1f else .65f }, linear(0, start = dp(3), end = dp(3), weight = 1f))
                }
            })
            draw()
        }
    }
}
