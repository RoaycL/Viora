package com.viora.nativeplayer.tv

import android.app.AlertDialog
import android.util.Log
import android.view.Gravity
import android.view.View
import android.widget.LinearLayout
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.async
import kotlinx.coroutines.coroutineScope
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
import uniffi.viora_engine.TmdbEpisode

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
    private val hero = MobileHero(app, if (series || home?.item?.kind == ItemKind.EPISODE) "剧集" else "电影")
    private val ratings = app.label("", 14, Tv.RATING, true).apply { visibility = View.GONE }
    private val overview = app.column()
    private var summary: String? = null
    private var tmdb: TmdbDetail? = null
    private val picker = app.column()
    private val controls = app.column()
    private val actions = app.row()
    private val account = app.label("", 12, Tv.TEXT3)
    private val versions = app.column()
    private val divider = View(app).apply { setBackgroundColor(Tv.LINE) }
    private var downloadButton: View? = null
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
        val playback = column {
            addView(controls, linear(FILL))
            addView(actions, linear(FILL))
            addView(account, linear(FILL))
            addView(column {
                background = surface()
                addView(picker, linear(FILL))
                addView(divider, linear(FILL, dp(1), start = dp(16), end = dp(16)))
                addView(versions, linear(FILL))
            }, linear(FILL, top = dp(6)))
        }
        account.visibility = View.GONE
        divider.visibility = View.GONE
        body.addView(detailLayout(hero, playback), linear(FILL))
        body.addView(ratings, linear(FILL, top = dp(16)))
        body.addView(overview, linear(FILL))
        describe()
        artwork(hero.picture) {
            val path = card?.backdropPath ?: card?.posterPath
            if (path != null) PlaybackRequest(browser.tmdbImage(path, "w780"), emptyList())
            else home?.let { browser.picture(it, 960, true) ?: browser.picture(it, 960) }
        }

        loading()
        val tmdbId = card?.id ?: home?.item?.takeIf { it.kind != ItemKind.EPISODE }?.tmdbId?.toLongOrNull()
        work {
            val detail = tmdbId?.let { quietly { browser.tmdbTitle(series, it) } }
            if (detail != null) enrich(detail)
            val scores = quietly {
                if (detail != null) browser.ratingsOf(detail) else home?.let { h ->
                    // An episode is rated through its series' IDs, with the season and episode numbers.
                    val parent = h.item.seriesId?.takeIf { h.item.kind == ItemKind.EPISODE }
                        ?.let { quietly { browser.item(h.serverId, it) } }
                    browser.ratingsOf(h.item, parent)
                }.orEmpty()
            }.orEmpty()
            ratings.text = scores.joinToString("   ") { "${ratingLabel(it.source)} ${it.short}" }
            ratings.visibility = if (scores.isEmpty()) View.GONE else View.VISIBLE
        }
        request {
            val first = home
            if (first != null) addCopy(first)
            val episode = first?.item?.kind == ItemKind.EPISODE
            val parent = if (episode) {
                val seriesId = first.item.seriesId ?: return@request
                ServerItem(first.serverId, browser.item(first.serverId, seriesId)).also {
                    picker.addView(row("查看全剧", it.item.name, Icon.FORMAT_LIST_NUMBERED) { detail(it) })
                }
            } else first
            val seen = mutableSetOf<Pair<String, String>>()
            if (parent != null) seen += parent.serverId to parent.item.id
            fun add(batch: List<ServerItem>) {
                for (copy in batch) {
                    if (!seen.add(copy.serverId to copy.item.id)) continue
                    if (episode) request {
                        val target = selection.episode
                        if (target?.number != null) {
                            for (item in browser.episodesOf(copy)) {
                                if (item.episodeNumber == target.number && (item.seasonNumber ?: 1) == target.season &&
                                    uniffi.viora_engine.samePlaybackItem(first.item, item, true))
                                    loadSource(ServerItem(copy.serverId, item))
                            }
                        }
                    } else addCopy(copy)
                }
            }
            add(browser.copiesOf(parent, series || episode, card?.id?.toString() ?: parent?.item?.tmdbId,
                parent?.item?.imdbId ?: tmdb?.imdbId, (tmdb?.card ?: card).takeIf { parent == null }) { add(it) })
        }
    }

    private fun describe() {
        val i = home?.item
        fun preferred(value: String?, translated: String?) =
            if (value.isNullOrBlank() || !PlayerRules.chinese(value) && PlayerRules.chinese(translated)) translated ?: value else value
        hero.heading.text = if (i?.kind == ItemKind.EPISODE) PlayerRules.title(i) else preferred(i?.name, card?.title)
        val original = (card?.originalTitle ?: i?.originalTitle)?.takeUnless { it.isBlank() || it == hero.heading.text.toString() }
        hero.original.text = original
        hero.original.visibility = if (original == null) View.GONE else View.VISIBLE
        hero.score.text = PlayerRules.score(i?.communityRating ?: card?.rating)
        val length = if (series) (tmdb?.seasons ?: i?.childCount)?.let { "$it 季" }
            else i?.runtimeMs?.takeIf { it > 0 }?.let(PlayerRules::duration) ?: tmdb?.runtimeMinutes?.let { "$it 分钟" }
        val genres = i?.genres?.takeIf { it.isNotEmpty() } ?: card?.genres.orEmpty()
        hero.facts.text = listOfNotNull(i?.year ?: card?.year, length,
            genres.take(3).joinToString(" / ").ifBlank { null }).joinToString("  ·  ")
        hero.facts.visibility = if (hero.facts.text.isEmpty()) View.GONE else View.VISIBLE
        val description = preferred(i?.overview, card?.overview)
        if (summary != description) {
            summary = description
            overview.removeAllViews()
            if (!description.isNullOrBlank()) overview.addView(app.description("剧情简介", description), linear(FILL))
        }
    }

    private fun enrich(detail: TmdbDetail) {
        tmdb = detail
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
                val refreshed = browser.item(copy.serverId, copy.item.id)
                if (uniffi.viora_engine.samePlaybackItem(copy.item, refreshed, false)) loadSource(ServerItem(copy.serverId, refreshed))
            } else loadSource(copy)
            return
        }
        request { coroutineScope {
            // The server's own 下一集 comes first, as on TV and in the stable app.
            val next = if (own) async { quietly { browser.on(copy.serverId).nextUp(copy.item.id) } } else null
            val items = browser.episodesOf(copy)
            val added = items.map { ServerItem(copy.serverId, it) }
            for (episode in added) episodes.getOrPut(MobileEpisode.of(episode)) { mutableListOf() }.add(episode)
            if (added.isEmpty()) return@coroutineScope
            val suggested = next?.await()
            ordered = episodes.keys.sortedWith(MobileEpisode.order)
            selection.suggest(copy.serverId, items, ordered.first(), suggested)
            showPicker()
            added.filter { MobileEpisode.of(it) == selection.episode }.forEach(::loadSource)
            selection.episode?.let { loadCatalog(it.season) }
        } }
    }

    /** TMDB's list of a season: episodes not on any server yet still show, with when they air. */
    private val catalog = mutableMapOf<Int, List<TmdbEpisode>?>()

    private fun loadCatalog(season: Int) {
        val id = card?.id ?: home?.item?.tmdbId?.toLongOrNull() ?: return
        if (!series || season in catalog) return
        catalog[season] = null
        app.work {
            val list = quietly { browser.tmdbSeason(id, season) }.orEmpty()
            catalog[season] = list
            if (list.isNotEmpty() && body.isAttachedToWindow) showPicker()
        }
    }

    private fun showPicker(): Unit = with(app) {
        picker.removeAllViews()
        val keys = ordered
        val at = selection.episode
        val seasons = keys.map { it.season }.distinct()
        fun choose(key: MobileEpisode) {
            if (key == selection.episode) return
            loadCatalog(key.season)
            selection.select(key)
            sourceJobs.forEach { it.cancel() }
            sourceJobs.clear()
            sources.clear()
            fetching = 0
            sourceError = null
            showPicker()
            episodes[key].orEmpty().forEach(::loadSource)
            render()
        }
        val inLibrary = keys.filter { it.season == at?.season }.ifEmpty { keys.filter { it.season == seasons.first() } }
        val season0 = inLibrary.first().season
        val listed = catalog[season0].orEmpty()
        // Merge TMDB's full season with what the servers have. A server still answering is not a missing episode.
        val current = (inLibrary + listed.map { MobileEpisode(season0, it.number) }.filter { it !in episodes })
            .distinct().sortedWith(MobileEpisode.order)
        val today = java.text.SimpleDateFormat("yyyy-MM-dd", java.util.Locale.ROOT).format(java.util.Date())
        fun label(key: MobileEpisode): String {
            val have = episodes[key]?.first()?.item
            val tmdbEpisode = listed.firstOrNull { it.number == key.number }
            val name = have?.name ?: tmdbEpisode?.name.orEmpty()
            val mark = if (have?.userData?.played == true) " ✓" else ""
            val aired = tmdbEpisode?.airDate?.takeIf { it.length == 10 }
            val status = when {
                have != null -> ""
                aired != null && aired > today -> " · 预计 $aired 播出"
                pending == 0 -> " · 无资源"
                else -> ""
            }
            return PlayerRules.episodeLabel(key.number, name).ifBlank { name } + mark + status
        }
        fun pickEpisode() = select("选集", current.map(::label), current.indexOf(at)) { choose(current[it]) }
        val currentLabel = at?.takeIf { it in episodes }?.let(::label) ?: "请重新选集"
        val season = PlayerRules.seasonLabel(current.first().season)
        if (seasons.size == 1) {
            picker.addView(row("$season · 共 ${current.size} 集", currentLabel, Icon.FORMAT_LIST_NUMBERED, action = ::pickEpisode))
        } else {
            picker.addView(row {
                val change = button(season) {
                    select("选季", seasons.map(PlayerRules::seasonLabel), seasons.indexOf(at?.season)) { index ->
                        if (seasons[index] != at?.season) choose(keys.first { it.season == seasons[index] })
                    }
                }.apply {
                    setPadding(dp(10), dp(6), dp(6), dp(6))
                    setCompoundDrawablesWithIntrinsicBounds(null, null, IconDrawable(Icon.EXPAND_MORE, Tv.ACCENT, dp(18)), null)
                    textSize = 14f
                }
                addView(change, linear(dp(94), start = dp(10)))
                addView(row("选集 · 共 ${current.size} 集", currentLabel, ::pickEpisode), linear(0, weight = 1f))
            }, linear(FILL))
        }
    }

    private fun loadSource(copy: ServerItem) {
        sourceJobs += request(source = true) {
            val local = browser.localCopy(copy.serverId, copy.item.id, browser.scopeOf(copy.serverId))?.let(browser::downloadedSource)
            if (local != null) {
                sources += local
                render()
            }
            val found = browser.sourcesOf(copy.serverId, copy.item)
            currentCoroutineContext().ensureActive()
            val fresh = home?.takeIf { it.serverId == copy.serverId && it.item.id == copy.item.id }
            if (local != null && found.any(local::sameVersion)) sources.removeAll(local::sameVersion)
            sources += if (fresh == null) found else found.map { it.copy(item = fresh.item) }
        }
    }

    private fun render() {
        rendering?.cancel()
        if (sources.isEmpty()) return draw(emptyList(), null, null, null)
        val available = sources.toList()
        val server = home?.serverId
        rendering = app.work {
            var reason = ""
            val ranked = withContext(Dispatchers.IO) { browser.ranked(available, server) { reason = it } }
            val chosen = selection.selected(ranked)
            val position = chosen?.let { quietly { withContext(Dispatchers.IO) { browser.resumeAcross(ranked, it) } } }
            val state = chosen?.takeIf(::downloadable)?.let { quietly { withContext(Dispatchers.IO) { browser.downloadOf(it, app.downloadDir)?.state } } }
            draw(ranked, chosen, position, state, reason)
        }
    }

    private fun downloadable(o: PlayerSource) = !o.source.isRemote && (o.item.kind == ItemKind.MOVIE || o.item.kind == ItemKind.EPISODE)

    private fun loading() = with(app) {
        controls.addView(row {
            gravity = Gravity.CENTER
            background = surface()
            minimumHeight = dp(52)
            addView(spinner(dp(18), Tv.ACCENT))
            addView(label("正在获取资源…", 14, Tv.TEXT2), linear(start = dp(10)))
        }, linear(FILL))
    }

    private fun draw(ranked: List<PlayerSource>, chosen: PlayerSource?, position: Long?, state: DownloadState?, reason: String = ""): Unit = with(app) {
        controls.removeAllViews()
        versions.removeAllViews()
        downloadButton?.let(actions::removeView)
        downloadButton = null
        account.visibility = if (account.text.isNotEmpty() && chosen?.serverId != home?.serverId) View.VISIBLE else View.GONE
        if (chosen != null) {
            val label = when {
                position == null -> "重试读取续播位置"
                position > 0 -> "继续播放 · ${PlayerRules.clock(position)}"
                else -> "立即播放"
            }
            fun start(ms: Long?) {
                work {
                    if (browser.localCopy(chosen.serverId, chosen.item.id, chosen.accountScope, chosen.source.id) == null)
                        browser.requireOwner(chosen.serverId, chosen.accountScope)
                    val start = ms ?: browser.resumeAcross(ranked, chosen)
                    play(EnginePlayerActivity.intent(app, chosen, start, selection.manual))
                }
            }
            controls.addView(row {
                val play = primary(label) { start(position) }.apply { minHeight = dp(52) }
                addView(leadingIcon(play, if (position == null) Icon.REFRESH else Icon.PLAY_ARROW, 22), linear(0, weight = 1f))
                if (position != 0L) addView(detailAction(Icon.REPLAY, "从头播放", Tv.TEXT2) { start(0L) }.apply {
                    minHeight = dp(52)
                    setPadding(dp(2), dp(4), dp(2), dp(4))
                    background = surface(14)
                }, linear(dp(68), start = dp(10)))
            }, linear(FILL))
            if (downloadable(chosen)) {
                val action = download(chosen, state)
                downloadButton = action
                actions.addView(action, linear(0, weight = 1f))
            }
        }
        if (ranked.isNotEmpty()) {
            fun caption(o: PlayerSource) = "${o.serverName} · ${EngineBrowser.versionCaption(o.source)}"
            val why = if (selection.manual) "手动选择" else reason
            val title = if (ranked.size == 1) "播放版本" else "切换版本 · ${ranked.size} 个 · $why"
            versions.addView(row(title, chosen?.let(::caption) ?: "上次选择的版本不可用，请重新选择", Icon.SWAP_HORIZ) {
                app.versionPage(ranked, chosen) { picked ->
                    selection.choose(picked)
                    app.back()
                }
            })
        } else if (pending + fetching > 0) loading()
        val failure = sourceError ?: loadError
        if (failure != null) versions.addView(row("部分资源加载失败，点按重试", failure, Icon.REFRESH, Tv.WARN, app::refresh))
        else if (ranked.isEmpty() && pending + fetching == 0) {
            if (browser.visibleServers().isEmpty() && !browser.settings.parental().enabled) {
                versions.addView(row("添加服务器", "连接片库后查找播放资源", Icon.ADD) { editServer() })
            } else {
                versions.addView(row("暂无可播放资源", "点按重新查找", Icon.SEARCH_OFF, action = app::refresh))
            }
        }
        divider.visibility = if (picker.childCount > 0 && versions.childCount > 0) View.VISIBLE else View.GONE
    }

    private fun download(o: PlayerSource, state: DownloadState?): View = with(app) {
        val (icon, label) = when (state) {
            DownloadState.DONE -> Icon.DOWNLOAD_DONE to "离线播放"
            DownloadState.DOWNLOADING, DownloadState.QUEUED -> Icon.PAUSE_CIRCLE_OUTLINE to "暂停下载"
            DownloadState.PAUSED -> Icon.DOWNLOADING to "继续下载"
            DownloadState.FAILED -> Icon.REFRESH to "重试下载"
            null -> Icon.DOWNLOAD to "下载此版本"
        }
        detailAction(icon, label, if (state == DownloadState.DONE) Tv.OK else Tv.TEXT2) {
            if (updatingDownload) return@detailAction
            fun start(selection: uniffi.viora_engine.DownloadSelection?) = work {
                updatingDownload = true
                try {
                    if (state == DownloadState.DONE) {
                        val entry = browser.localCopy(o.serverId, o.item.id, o.accountScope, o.source.id)
                        if (entry == null || entry.source.id != o.source.id) toast("离线文件不完整，请在下载页重新下载")
                        else play(EnginePlayerActivity.offline(app, entry))
                    } else {
                        downloadDir.mkdirs()
                        toast(browser.toggleDownload(o, downloadDir, selection))
                    }
                } finally {
                    updatingDownload = false
                    currentCoroutineContext().ensureActive()
                    render()
                }
            }
            if (state == null) chooseDownload(browser.downloadChoices(o.source)) { if (body.isAttachedToWindow) start(it) }
            else start(null)
        }.apply { isEnabled = !updatingDownload }
    }

    private fun marks(target: ServerItem) = with(app) {
        val owner = browser.scopeOf(target.serverId)
        val data = target.item.userData
        var index = 0
        fun mark(title: String, symbol: Icon, active: Boolean, update: suspend () -> Unit) {
            actions.addView(detailAction(symbol, title, if (active) Tv.ACCENT else Tv.TEXT2) {
                work {
                    for (i in 0 until index) actions.getChildAt(i).isEnabled = false
                    try {
                        browser.requireOwner(target.serverId, owner)
                        update()
                        refresh()
                    } finally {
                        for (i in 0 until index) actions.getChildAt(i).isEnabled = true
                    }
                }
            }, index++, linear(0, weight = 1f))
        }
        val favorite = data?.favorite == true
        val played = data?.played == true
        if (browser.record(target.serverId)?.kind != ServerKind.PLEX) {
            mark(if (favorite) "取消收藏" else "收藏", if (favorite) Icon.FAVORITE else Icon.FAVORITE_BORDER, favorite) {
                browser.setFavorite(target, !favorite)
            }
        }
        mark(if (played) "标记未看" else "标记已看", if (played) Icon.CHECK_CIRCLE else Icon.VISIBILITY, played) {
            browser.setPlayed(target, !played)
        }
        account.text = "观看标记同步至 ${browser.serverName(target.serverId)}"
    }

    private fun select(title: String, labels: List<String>, selected: Int, pick: (Int) -> Unit) {
        AlertDialog.Builder(app).setTitle(title).setSingleChoiceItems(labels.toTypedArray(), selected) { dialog, index ->
            dialog.dismiss()
            if (body.isAttachedToWindow) pick(index)
        }.setNegativeButton("取消", null).show()
    }
}
