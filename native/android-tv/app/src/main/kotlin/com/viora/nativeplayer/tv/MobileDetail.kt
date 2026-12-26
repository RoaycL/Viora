package com.viora.nativeplayer.tv

import android.app.AlertDialog
import android.graphics.drawable.GradientDrawable
import android.util.Log
import android.view.Gravity
import android.view.View
import android.widget.FrameLayout
import android.widget.ImageView
import android.widget.LinearLayout
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.withContext
import uniffi.viora_engine.DownloadState
import uniffi.viora_engine.ItemKind
import uniffi.viora_engine.PlaybackRequest
import uniffi.viora_engine.ServerItem
import uniffi.viora_engine.ServerKind
import uniffi.viora_engine.TmdbCard
import uniffi.viora_engine.TmdbDetail
import uniffi.viora_engine.TmdbPerson

internal fun MobileActivity.detail(item: ServerItem) {
    val selection = MobileDetailSelection(item)
    page(if (item.item.kind == ItemKind.MOVIE) "电影详情" else "剧集详情") {
        MobileDetail(this, it, selection, item, null).show()
    }
}

internal fun MobileActivity.detail(card: TmdbCard) {
    val selection = MobileDetailSelection(null)
    page(if (card.isTv) "剧集详情" else "电影详情") {
        MobileDetail(this, it, selection, null, card).show()
    }
}

/** One rendering of a detail page. Only the selection outlives its views and requests. */
private class MobileDetail(
    val app: MobileActivity, val body: LinearLayout, val selection: MobileDetailSelection,
    var home: ServerItem?, var card: TmdbCard?,
) {
    private val browser = app.browser
    private val series = home?.item?.kind == ItemKind.SERIES || card?.isTv == true
    private val heading = app.label("", 24, bold = true)
    private val meta = app.label("", 14, Tv.TEXT2)
    private val ratings = app.label("", 14, Tv.RATING)
    private val overview = app.label("", 15, Tv.TEXT2)
    private val picker = app.column()
    private val controls = app.column()
    private val actions = app.column()
    private val episodes = linkedMapOf<MobileEpisode, MutableList<ServerItem>>()
    private var ordered = emptyList<MobileEpisode>()
    private val sourceJobs = mutableListOf<Job>()
    private val sources = mutableListOf<PlayerSource>()
    private var pending = 0
    private var fetching = 0
    private var loadError: String? = null
    private var sourceError: String? = null
    private var updatingDownload = false
    private var rendering: Job? = null

    fun show() = with(app) {
        val hero = FrameLayout(app).apply {
            background = Tv.round(Tv.PANEL, dp(16).toFloat())
            clipToOutline = true
        }
        val image = object : ImageView(app) {
            override fun onMeasure(widthSpec: Int, heightSpec: Int) {
                val width = MeasureSpec.getSize(widthSpec)
                setMeasuredDimension(width, (width * 9 / 16).coerceAtMost(dp(320)))
            }
        }.apply { scaleType = ImageView.ScaleType.CENTER_CROP }
        hero.addView(image, frame(FILL))
        hero.addView(column {
            background = GradientDrawable(GradientDrawable.Orientation.TOP_BOTTOM, intArrayOf(0, Tv.INK))
            setPadding(dp(16), dp(42), dp(16), dp(16))
            addView(heading)
            addView(meta, linear(FILL, top = dp(4)))
        }, frame(FILL, WRAP, Gravity.BOTTOM))
        body.addView(hero, linear(FILL))
        body.addView(picker, linear(FILL))
        body.addView(controls, linear(FILL, top = dp(10)))
        body.addView(actions, linear(FILL))
        body.addView(ratings, linear(FILL, top = dp(14)))
        overview.setLineSpacing(dp(4).toFloat(), 1f)
        body.addView(overview, linear(FILL, top = dp(6)))
        describe()
        artwork(image) {
            val path = card?.backdropPath ?: card?.posterPath
            if (path != null) PlaybackRequest(browser.tmdbImage(path, "w780"), emptyList())
            else home?.let { browser.picture(it, 960, true) ?: browser.picture(it, 960) }
        }

        controls.addView(label("正在获取资源…", color = Tv.TEXT2))
        val tmdbId = card?.id ?: home?.item?.takeIf { it.kind != ItemKind.EPISODE }?.tmdbId?.toLongOrNull()
        work {
            val detail = tmdbId?.let { quietly { browser.tmdbTitle(series, it) } }
            if (detail != null) enrich(detail)
            val scores = quietly {
                if (detail != null) browser.ratingsOf(detail) else home?.let { browser.ratingsOf(it.item) }.orEmpty()
            }.orEmpty()
            ratings.text = scores.joinToString("   ") { "${ratingLabel(it.source)} ${it.short}" }
            if (scores.isEmpty()) ratings.visibility = View.GONE
        }
        request {
            val first = home ?: card?.let { withContext(Dispatchers.IO) { browser.knownCopy(it) } }
            if (first != null) addCopy(first)
            val episode = first?.item?.kind == ItemKind.EPISODE
            val parent = if (episode) {
                val seriesId = first.item.seriesId ?: return@request
                ServerItem(first.serverId, browser.item(first.serverId, seriesId)).also {
                    picker.addView(row("查看全剧", it.item.name) { detail(it) })
                }
            } else first
            val visible = browser.visibleServers().map { it.id }.toSet()
            val copies = browser.copiesOf(parent, series || episode, card?.id?.toString() ?: parent?.item?.tmdbId, parent?.item?.imdbId)
            for (copy in copies) {
                if (copy.serverId !in visible || copy === parent) continue
                if (episode) request {
                    val target = selection.episode
                    if (target?.number != null) {
                        for (item in browser.episodesOf(copy)) {
                            if (item.episodeNumber == target.number && (item.seasonNumber ?: 1) == target.season)
                                loadSource(ServerItem(copy.serverId, item))
                        }
                    }
                } else addCopy(copy)
            }
        }
    }

    private fun describe() {
        val i = home?.item
        fun preferred(value: String?, translated: String?) =
            if (value.isNullOrBlank() || !PlayerRules.chinese(value) && PlayerRules.chinese(translated)) translated ?: value else value
        heading.text = if (i?.kind == ItemKind.EPISODE) PlayerRules.title(i) else preferred(i?.name, card?.title)
        overview.text = preferred(i?.overview, card?.overview)
        meta.text = listOfNotNull(i?.year ?: card?.year, PlayerRules.score(i?.communityRating ?: card?.rating),
            i?.runtimeMs?.takeIf { it > 0 }?.let(PlayerRules::duration),
            (i?.genres ?: card?.genres).orEmpty().take(3).joinToString(" / ").ifBlank { null }).joinToString(" · ")
    }

    private fun enrich(detail: TmdbDetail) {
        card = detail.card
        describe()
        app.shelf(body, "演职员", detail.cast.map(app::card))
        app.shelf(body, "相似推荐", detail.recommendations.map(app::card))
    }

    // A slow or unreachable second server must never gate playback from a responsive one.
    private fun request(source: Boolean = false, block: suspend () -> Unit): Job = app.work {
        if (source) fetching++ else pending++
        try {
            block()
        } catch (cancelled: CancellationException) {
            throw cancelled
        } catch (failure: Exception) {
            currentCoroutineContext().ensureActive()
            val operation = if (source) "sources" else "detail"
            Log.w("VioraEngine", "operation=mobile_$operation outcome=failed errorCode=${failure.javaClass.simpleName}")
            val message = EngineBrowser.describe(failure).lineSequence().first()
            if (source) sourceError = message else loadError = message
        } finally {
            currentCoroutineContext().ensureActive()
            if (source) fetching-- else pending--
            render()
        }
    }

    private fun addCopy(copy: ServerItem) {
        if (home == null) home = copy
        val own = home === copy
        if (own) request {
            val fresh = ServerItem(copy.serverId, browser.item(copy.serverId, copy.item.id))
            home = fresh
            describe()
            marks(fresh)
            for (index in sources.indices) {
                val o = sources[index]
                if (o.serverId == fresh.serverId && o.item.id == fresh.item.id) sources[index] = o.copy(item = fresh.item)
            }
        }
        if (!series) {
            // The local title index omits the other server's playback position.
            if (!own && copy.item.kind == ItemKind.MOVIE) request {
                loadSource(ServerItem(copy.serverId, browser.item(copy.serverId, copy.item.id)))
            } else loadSource(copy)
            return
        }
        request {
            val items = browser.episodesOf(copy)
            val added = items.map { ServerItem(copy.serverId, it) }
            for (episode in added) episodes.getOrPut(MobileEpisode.of(episode)) { mutableListOf() }.add(episode)
            if (added.isEmpty()) return@request
            ordered = episodes.keys.sortedWith(MobileEpisode.order)
            selection.suggest(copy.serverId, items, ordered.first())
            showPicker()
            added.filter { MobileEpisode.of(it) == selection.episode }.forEach(::loadSource)
        }
    }

    private fun showPicker(): Unit = with(app) {
        picker.removeAllViews()
        val keys = ordered
        val at = selection.episode
        val seasons = keys.map { it.season }.distinct()
        fun choose(key: MobileEpisode) {
            if (key == selection.episode) return
            selection.select(key)
            sourceJobs.forEach { it.cancel() }
            sourceJobs.clear()
            sources.clear()
            fetching = 0
            sourceError = null
            showPicker()
            episodes.getValue(key).forEach(::loadSource)
            render()
        }
        if (seasons.size > 1) picker.addView(row("选季", at?.let { PlayerRules.seasonLabel(it.season) }.orEmpty()) {
            select("选季", seasons.map(PlayerRules::seasonLabel), seasons.indexOf(at?.season)) { index ->
                val season = seasons[index]
                if (season != at?.season) choose(keys.first { it.season == season })
            }
        })
        val current = keys.filter { it.season == at?.season }.ifEmpty { keys.filter { it.season == seasons.first() } }
        fun label(key: MobileEpisode): String {
            val i = episodes.getValue(key).first().item
            val mark = if (i.userData?.played == true) " ✓" else ""
            return PlayerRules.episodeLabel(key.number, i.name).ifBlank { i.name } + mark
        }
        val season = if (seasons.size == 1) PlayerRules.seasonLabel(seasons.first()) + " · " else ""
        picker.addView(row("${season}选集 · 共 ${current.size} 集", at?.takeIf { it in episodes }?.let(::label) ?: "请重新选集") {
            select("选集", current.map(::label), current.indexOf(at)) { choose(current[it]) }
        })
    }

    private fun loadSource(copy: ServerItem) {
        sourceJobs += request(source = true) {
            val found = browser.sourcesOf(copy.serverId, copy.item)
            currentCoroutineContext().ensureActive()
            val fresh = home?.takeIf { it.serverId == copy.serverId && it.item.id == copy.item.id }
            sources += if (fresh == null) found else found.map { it.copy(item = fresh.item) }
        }
    }

    private fun render() {
        rendering?.cancel()
        if (sources.isEmpty()) return draw(emptyList(), null, null, null)
        val available = sources.toList()
        val server = home?.serverId
        rendering = app.work {
            val ranked = withContext(Dispatchers.IO) { browser.ranked(available, server) }
            val chosen = selection.selected(ranked)
            val position = chosen?.let { quietly { withContext(Dispatchers.IO) { browser.resumeAcross(ranked, it) } } }
            val state = chosen?.takeIf(::downloadable)?.let { quietly { withContext(Dispatchers.IO) { browser.downloadOf(it, app.downloadDir)?.state } } }
            draw(ranked, chosen, position, state)
        }
    }

    private fun downloadable(o: PlayerSource) = !o.source.isRemote && (o.item.kind == ItemKind.MOVIE || o.item.kind == ItemKind.EPISODE)

    private fun draw(ranked: List<PlayerSource>, chosen: PlayerSource?, position: Long?, state: DownloadState?): Unit = with(app) {
        controls.removeAllViews()
        if (chosen != null) {
            val label = when {
                position == null -> "重试读取续播位置"
                position > 0 -> "继续播放 · ${PlayerRules.clock(position)}"
                else -> "立即播放"
            }
            fun start(ms: Long?) {
                work {
                    browser.requireOwner(chosen.serverId, chosen.accountScope)
                    val start = ms ?: browser.resumeAcross(ranked, chosen)
                    browser.rememberServer(chosen.item, chosen.serverId)
                    play(EnginePlayerActivity.intent(app, chosen, start))
                }
            }
            controls.addView(button(label) { start(position) }.apply {
                setTextColor(Tv.INK)
                background = Tv.round(Tv.ACCENT, dp(14).toFloat())
            }, linear(FILL))
            val line = row()
            if (position != 0L) line.addView(button("从头播放") { start(0L) }, linear(0, weight = 1f))
            if (downloadable(chosen)) {
                line.addView(download(chosen, state), linear(0, start = if (line.childCount > 0) dp(8) else 0, weight = 1f))
            }
            if (line.childCount > 0) controls.addView(line, linear(FILL, top = dp(8)))
        }
        if (ranked.isNotEmpty()) {
            fun caption(o: PlayerSource) = "${o.serverName} · ${EngineBrowser.versionCaption(o.source)}"
            controls.addView(row("切换版本 · ${ranked.size}", chosen?.let(::caption) ?: "上次选择的版本不可用，请重新选择") {
                select("切换播放版本", ranked.map(::caption), ranked.indexOf(chosen)) { index ->
                    selection.choose(ranked[index])
                    render()
                }
            })
        } else if (pending + fetching > 0) controls.addView(label("正在获取资源…", color = Tv.TEXT2))
        val failure = sourceError ?: loadError
        if (failure != null) controls.addView(row("部分资源加载失败，点按重试", failure, app::refresh))
        else if (ranked.isEmpty() && pending + fetching == 0) controls.addView(row("暂无可播放资源", "点按重新查找", app::refresh))
    }

    private fun download(o: PlayerSource, state: DownloadState?): View = with(app) {
        val label = when (state) {
            DownloadState.DONE -> "离线播放"
            DownloadState.DOWNLOADING, DownloadState.QUEUED -> "暂停下载"
            DownloadState.PAUSED -> "继续下载"
            DownloadState.FAILED -> "重试下载"
            null -> "下载此版本"
        }
        button(label) {
            if (!updatingDownload) work {
                updatingDownload = true
                try {
                    browser.requireOwner(o.serverId, o.accountScope)
                    if (state == DownloadState.DONE) {
                        val entry = withContext(Dispatchers.IO) { browser.downloads(downloadDir).playable(o.serverId, o.item.id, o.accountScope, o.source.id) }
                        if (entry == null || entry.source.id != o.source.id) toast("离线文件不完整，请在下载页重新下载")
                        else play(EnginePlayerActivity.offline(app, entry))
                    } else {
                        downloadDir.mkdirs()
                        toast(browser.toggleDownload(o, downloadDir))
                    }
                } finally {
                    updatingDownload = false
                    currentCoroutineContext().ensureActive()
                    render()
                }
            }
        }.apply { isEnabled = !updatingDownload }
    }

    private fun marks(target: ServerItem) = with(app) {
        val owner = browser.scopeOf(target.serverId)
        val data = target.item.userData
        val line = row()
        fun mark(title: String, update: suspend () -> Unit) {
            line.addView(button(title) {
                work {
                    for (i in 0 until line.childCount) line.getChildAt(i).isEnabled = false
                    try {
                        browser.requireOwner(target.serverId, owner)
                        update()
                        refresh()
                    } finally {
                        for (i in 0 until line.childCount) line.getChildAt(i).isEnabled = true
                    }
                }
            }, linear(0, start = if (line.childCount > 0) dp(8) else 0, weight = 1f))
        }
        val favorite = data?.favorite == true
        val played = data?.played == true
        if (browser.record(target.serverId)?.kind != ServerKind.PLEX) {
            mark(if (favorite) "取消收藏" else "收藏") { browser.setFavorite(target, !favorite) }
        }
        mark(if (played) "标记未看" else "标记已看") { browser.setPlayed(target, !played) }
        actions.addView(label(browser.serverName(target.serverId), 13, Tv.TEXT2))
        actions.addView(line, linear(FILL, top = dp(6)))
    }

    private fun select(title: String, labels: List<String>, selected: Int, pick: (Int) -> Unit) {
        AlertDialog.Builder(app).setTitle(title).setSingleChoiceItems(labels.toTypedArray(), selected) { dialog, index ->
            dialog.dismiss()
            if (body.isAttachedToWindow) pick(index)
        }.setNegativeButton("取消", null).show()
    }
}

internal fun MobileActivity.card(person: TmdbPerson): MobileCard {
    val pic = person.profilePath?.let { path ->
        Pic("tmdb|$path|w185") { PlaybackRequest(browser.tmdbImage(path, "w185"), emptyList()) }
    }
    return MobileCard(person.name, person.role.orEmpty(), pic) {
        page(person.name) { body ->
            val loading = label("正在加载作品…", color = Tv.TEXT2)
            body.addView(loading)
            work {
                try {
                    val result = browser.person(person.id)
                    val bio = result.person?.biography ?: person.biography
                    if (!bio.isNullOrBlank()) body.addView(label(bio, color = Tv.TEXT2))
                    if (result.credits.isEmpty()) body.addView(label("暂无作品", color = Tv.TEXT3))
                    else shelf(body, "参与作品", result.credits.map(::card))
                } catch (cancelled: CancellationException) {
                    throw cancelled
                } catch (failure: Exception) {
                    body.addView(row("作品加载失败，点按重试", EngineBrowser.describe(failure), ::refresh))
                } finally {
                    body.removeView(loading)
                }
            }
        }
    }
}
