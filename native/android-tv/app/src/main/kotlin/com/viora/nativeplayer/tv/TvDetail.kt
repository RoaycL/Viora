package com.viora.nativeplayer.tv

import android.graphics.Bitmap
import android.graphics.Typeface
import android.view.Gravity
import android.view.KeyEvent
import android.view.View
import android.view.ViewGroup
import android.widget.FrameLayout
import android.widget.ImageView
import android.widget.LinearLayout
import androidx.recyclerview.widget.LinearLayoutManager
import androidx.recyclerview.widget.RecyclerView
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale
import kotlinx.coroutines.joinAll
import kotlinx.coroutines.launch
import uniffi.viora_engine.DownloadState
import uniffi.viora_engine.ExternalRating
import uniffi.viora_engine.ItemKind
import uniffi.viora_engine.MediaItem
import uniffi.viora_engine.RatingSource
import uniffi.viora_engine.ServerItem
import uniffi.viora_engine.StreamKind
import uniffi.viora_engine.TmdbCard
import uniffi.viora_engine.TmdbDetail
import uniffi.viora_engine.TmdbEpisode
import uniffi.viora_engine.UserData

/**
 * 详情 (lib/features/detail, lib/features/tmdb/tmdb_detail_page.dart): it shows what the card already
 * knew, and each answer (the server, TMDB, the other servers, the ratings) fills in its own part when
 * it comes. The same steps as the Windows app's ShellWindow.EngineDetail.cs.
 */
internal class DetailPage private constructor(app: EngineTvActivity, private var home: ServerItem?, private val card: TmdbCard?, private var season: Int?, private var episode: Int?) : TvPage(app) {
    constructor(app: EngineTvActivity, home: ServerItem, season: Int? = null, episode: Int? = null) : this(app, home, null, season, episode)
    constructor(app: EngineTvActivity, card: TmdbCard) : this(app, null, card, null, null)

    override val view = FrameLayout(app)
    private val series = home?.item?.kind == ItemKind.SERIES || card?.isTv == true
    private var parent: MediaItem? = null
    private var nextUp: MediaItem? = null
    private var tmdb: TmdbDetail? = null
    private var logo: Bitmap? = null
    /** The browsed server's own; only for the name it has there (it is usually in English). */
    private var ownLogo: Bitmap? = null
    private var ratings: List<ExternalRating> = emptyList()
    private var tmdbKnown = false
    private var nextKnown = card != null
    private var copiesKnown = false
    private var painted = false
    private var copies: List<ServerItem> = emptyList()
    /** Each copy's episodes; null when that server did not answer. */
    private val episodes = HashMap<String, List<MediaItem>?>()
    private val asking = HashSet<String>()
    private val seasons = HashMap<Int, List<TmdbEpisode>?>()
    private var asked = HashSet<Pair<String, String>>()
    private val options = ArrayList<PlayerSource>()
    private var target: String? = null
    private var chosen: PlayerSource.Version? = null
    private var pending = 0
    private var words = "" to ""

    private val item get() = home?.item
    private val isEpisode get() = item?.kind == ItemKind.EPISODE

    private val backdrop = Backdrop(app, fadeFrom = 0.42f)
    private val lines = lines(top = 0, bottom = 160)
    private val upper = app.column()
    private val buttons = LineBox(app)
    private val seasonStrip = StripView(app)
    private val episodeRow = RowView(app, "", Shape.LANDSCAPE, app.pool)
    private val episodeNote = app.text(22, Tv.TEXT3)
    private val sourceHead = app.row()
    private val sourceNote = app.text(20, Tv.TEXT3)
    private val groups = LineBox(app)
    private val sources = StripView(app)
    private val moreLine = LineBox(app)
    private val facts = app.column()
    private val cast = RowView(app, "演职员", Shape.PERSON, app.pool)
    private val similar = RowView(app, "相似推荐", Shape.POSTER, app.pool)

    val describe get() = "${if (home == null) "tmdb" else "library"} title, tmdb ${tmdb != null}, logo ${logo != null}, its own ${ownLogo != null}, copies ${copies.size}, versions ${options.size}, loading $loading, ratings ${ratings.size}" +
        if (series) ", at $target, episodes ${place().third.size}" else ""

    override fun start() {
        view.addView(backdrop, FILL, FILL)
        view.addView(lines, FILL, FILL)
        lines.onScroll = { backdrop.alpha = (1f - it / 1400f).coerceIn(0.3f, 1f) }
        val head = object : LinearLayout(app), Line {
            override fun focusTarget() = buttons.focusTarget()
        }.apply {
            orientation = LinearLayout.VERTICAL
            gravity = Gravity.BOTTOM
            clipChildren = false
            clipToPadding = false
            minimumHeight = 734
            setPadding(Tv.SAFE, 72, Tv.SAFE, 56)
            addView(upper, linear(1000))
            addView(buttons, linear(FILL, top = 36))
            buttons.gravity = Gravity.CENTER_VERTICAL
        }
        lines.add(head, inset = false)
        lines.add(seasonStrip, inset = false, top = 8)
        lines.add(episodeRow, inset = false)
        lines.add(episodeNote, top = 12)
        sourceHead.gravity = Gravity.BOTTOM
        sourceHead.addView(app.text(28, 0xEBFFFFFF.toInt(), Tv.BOLD, value = "播放资源"))
        sourceHead.addView(sourceNote, linear(start = 16))
        lines.add(sourceHead, top = 24)
        lines.add(groups, w = WRAP, top = 18)
        lines.add(sources, inset = false)
        lines.add(moreLine, w = WRAP)
        lines.add(facts, top = 28)
        lines.add(cast, top = 36, inset = false)
        lines.add(similar, inset = false)
        for (v in listOf(seasonStrip, episodeRow, episodeNote, sourceHead, groups, sources, moreLine, facts, cast, similar)) v.visibility = View.GONE
        backdrop.show(null, home?.item?.id ?: "tmdb-${card?.id}")
        showTop()
        showSources()
        scope.launch { load() }
    }

    override fun focusFirst() = lines.focusFirst()

    /** Back goes to the top first, where the buttons are. */
    override fun back(): Boolean {
        if (buttons.hasFocus() || lines.scrollY < 400) return false
        return buttons.focusTarget()?.requestFocus() == true
    }

    /** After playing: the servers know a new position. */
    override fun returned() {
        scope.launch {
            kotlinx.coroutines.delay(1_000)
            step { loadHome() }
            for (copy in copies) askEpisodes(copy)
            if (!series) for ((server, one) in options.map { it.serverId to it.item }.distinctBy { it.first to it.second.id }) launch {
                step { renew(server, listOf(browser.item(server, one.id))) }
            }
        }
    }

    private fun renew(server: String, items: List<MediaItem>) {
        for (i in options.indices) if (options[i].serverId == server) items.firstOrNull { it.id == options[i].item.id }?.let { options[i] = options[i].copy(item = it) }
    }

    private suspend fun load() {
        val first = home
        val metadata = listOf(scope.launch { step { loadHome() } }, scope.launch { step { loadTmdb() } })
        if (!isEpisode) step { showCopies(browser.localCopiesOf(first, series, card)) }
        metadata.joinAll()
        // Other servers are asked with TMDB's ids when the library had none.
        step { loadCopies() }
        step {
            val t = tmdb
            val i = item
            ratings = if (t != null && (first == null || i?.imdbId == null && i?.tmdbId != null)) browser.ratingsOf(t) else i?.let { browser.ratingsOf(it, parent) }.orEmpty()
            showTop()
        }
    }

    /** One source failing leaves the rest of the page as it is. */
    private suspend fun step(block: suspend () -> Unit) {
        quietly { block() }
        showBelow()
    }


    // ---- what the servers and TMDB say ----

    private suspend fun loadHome() {
        val h = home ?: return
        scope.launch { quietly { paint() } }
        if (series) scope.launch {
            step { try { nextUp = browser.on(h.serverId).nextUp(h.item.id) } finally { nextKnown = true } }
        }
        val fresh = browser.item(h.serverId, h.item.id)
        home = ServerItem(h.serverId, fresh)
        showTop()
        if (ownLogo == null) app.cards.logoPic(ServerItem(h.serverId, fresh))?.let { pic ->
            scope.launch {
                ownLogo = quietly { app.images.get(pic, 640, 160, full = true) } ?: return@launch
                showTop()
            }
        }
        val above = fresh.seriesId
        if (fresh.kind == ItemKind.EPISODE && above != null && parent == null) parent = browser.item(h.serverId, above)
    }

    private suspend fun paint() {
        if (painted) return
        val pic = home?.let { app.cards.wide(it, 1280) } ?: app.cards.tmdbPic(tmdb?.card?.backdropPath ?: card?.backdropPath, "w1280")
        val art = app.images.get(pic, 1280, 720, full = true) ?: return
        if (painted) return
        painted = true
        backdrop.show(art, "")
    }

    private suspend fun loadTmdb() {
        if (card != null) scope.launch { quietly { paint() } }
        try {
            val id = card?.id ?: item?.tmdbId?.toLongOrNull()?.takeIf { !isEpisode }
            if (id != null) tmdb = browser.tmdbTitle(series, id)
        } finally {
            tmdbKnown = true
        }
        val t = tmdb ?: return
        showTop()
        showMore(t)
        scope.launch { quietly { paint() } }
        if (!t.logoPath.isNullOrEmpty()) scope.launch {
            logo = app.images.get(app.cards.tmdbPic(t.logoPath, "w500"), 640, 160, full = true)
            showTop()
        }
    }

    private fun showCopies(batch: List<ServerItem>) {
        copies = batch
        for (copy in copies) if (!episodes.containsKey(key(copy))) askEpisodes(copy)
    }

    private suspend fun loadCopies() {
        val title = if (isEpisode) parent else item
        val origin = home?.let { h -> title?.let { ServerItem(h.serverId, it) } }
        try {
            if (home != null && origin == null) return
            val id = title?.tmdbId ?: (tmdb?.card?.id ?: card?.id)?.toString()
            showCopies(browser.copiesOf(origin, series || isEpisode, id, title?.imdbId ?: tmdb?.imdbId,
                (tmdb?.card ?: card).takeIf { home == null }) { batch ->
                showCopies(batch)
                showBelow()
            })
        } finally {
            copiesKnown = true
        }
        showTop()
    }

    private fun key(copy: ServerItem) = "${copy.serverId}/${copy.item.id}"

    /** A series' episodes on one server. */
    private fun askEpisodes(copy: ServerItem) {
        val k = key(copy)
        if (copy.item.kind != ItemKind.SERIES || !asking.add(k)) return
        scope.launch {
            step {
                var found: List<MediaItem>? = null
                try {
                    found = browser.episodesOf(copy)
                    renew(copy.serverId, found)
                } finally {
                    episodes[k] = found ?: episodes[k]
                    asking -= k
                }
            }
        }
    }

    // ---- which episode ----

    private val library get() = copies.flatMap { episodes[key(it)].orEmpty() }
    private val episodesKnown get() = copiesKnown && asking.isEmpty()
    private val allSeasons get() = PlayerRules.seasonList(tmdb?.seasonList.orEmpty(), library)

    private fun begin(): Pair<Int, Int>? = (nextUp?.takeIf { it.episodeNumber != null } ?: PlayerRules.startEpisode(library))
        ?.let { i -> i.episodeNumber?.let { e -> (i.seasonNumber ?: 1) to e } }

    private fun place(): Triple<Int, Int, List<TmdbEpisode>> {
        val all = allSeasons
        val begin = begin()
        var s = season ?: begin?.first ?: all.firstOrNull()?.first ?: 1
        if (all.isNotEmpty() && all.none { it.first == s }) s = all[0].first
        val list = PlayerRules.seasonEpisodes(seasons[s].orEmpty(), library, s)
        return Triple(s, episode ?: begin?.takeIf { it.first == s }?.second ?: list.firstOrNull()?.number ?: 1, list)
    }

    /** TMDB's list of the season on the screen. */
    private fun askSeason(s: Int) {
        val t = tmdb ?: return
        if (t.seasonList.none { it.number == s } || seasons.containsKey(s)) return
        seasons[s] = null
        scope.launch { step { seasons[s] = quietly { browser.tmdbSeason(t.card.id, s) }.orEmpty() } }
    }

    // ---- 播放资源 ----

    /** Asks every copy not asked yet for its versions of what is chosen now. */
    private fun askSources() {
        if (series && !nextKnown && episode == null) return // else the first episode is asked everywhere, then the right one
        val at = if (series) place() else null
        val now = if (at != null) "S${at.first}E${at.second}" else ""
        if (now != target) {
            target = now
            chosen = null
            pending = 0
            options.clear()
            asked = HashSet()
        }
        val h = home
        if (isEpisode && h != null) ask(h.serverId, h.item)
        for (copy in copies) {
            if (copy.item.kind == ItemKind.MOVIE) { ask(copy.serverId, copy.item); continue }
            val (s, number) = if (isEpisode) (item!!.seasonNumber ?: 1) to item!!.episodeNumber else at!!.first to at.second
            if (number == null || copy.item.kind != ItemKind.SERIES) continue
            for (same in episodes[key(copy)].orEmpty()) {
                if ((same.seasonNumber ?: 1) != s || same.episodeNumber != number) continue
                if (isEpisode && !uniffi.viora_engine.samePlaybackItem(item!!, same, true)) continue
                ask(copy.serverId, same)
            }
        }
    }

    private fun ask(server: String, one: MediaItem) {
        // A → B → A is two distinct requests for A. Its old reply must neither
        // replace the current versions nor decrement the new pending count.
        val batch = asked
        if (!batch.add(server to one.id)) return
        pending++
        scope.launch {
            step {
                val local = browser.localCopy(server, one.id, browser.scopeOf(server))?.let(browser::downloadedSource)
                if (asked !== batch) return@step
                if (local != null) {
                    options += local
                    showBelow()
                }
                var found: List<PlayerSource> = emptyList()
                try {
                    // The index does not know how far a movie was watched.
                    val fresh = if (one.kind == ItemKind.MOVIE && server != home?.serverId) browser.item(server, one.id) else one
                    if (fresh === one || uniffi.viora_engine.samePlaybackItem(one, fresh, false))
                        found = browser.sourcesOf(server, fresh)
                } finally {
                    if (asked === batch) {
                        pending--
                        options.removeAll { it.serverId == server && it.item.id == one.id }
                        options += found
                        if (local != null && found.none(local::sameVersion)) options += local
                    }
                }
            }
        }
    }

    private var recommendation = ""
    private val ordered get() = browser.ranked(options, home?.serverId) { recommendation = it }
    private fun picked(list: List<PlayerSource>) = if (chosen == null) list.firstOrNull() else list.firstOrNull { it.version == chosen }
    private val loading get() = pending > 0 || !copiesKnown || series && (!episodesKnown || !nextKnown)

    private var warmed: PlayerSource.Version? = null
    private var warming: kotlinx.coroutines.Job? = null

    /** 播放预加载: somebody who stays on this page for a moment is likely to press 播放. */
    private fun warm(selected: PlayerSource?) {
        val o = selected ?: return
        if (loading || warmed == o.version) return
        warmed = o.version
        warming?.cancel()
        warming = scope.launch {
            kotlinx.coroutines.delay(1_500)
            quietly { browser.preload(app.applicationContext, o, browser.resumeAcross(options, o)) }
        }
    }

    private fun play(o: PlayerSource, fromStart: Boolean = false, manual: Boolean = chosen == o.version) {
        val at = if (fromStart) 0L else quietly { browser.resumeAcross(options, o) }
        if (at == null) stage.toast("读取续播位置失败，请重试或选择从头播放") else app.play(o, at, manual)
    }

    // ---- drawing ----

    private fun showBelow() {
        if (series) {
            val (s, e, list) = place()
            askSeason(s)
            showEpisodes(s, e, list)
        }
        askSources()
        showSources()
        showButtons()
    }

    private fun showTop() {
        val i = item
        val c = tmdb?.card ?: card
        // A library that is not in Chinese shows TMDB's Chinese words.
        val translate = i != null && !isEpisode && c != null && !PlayerRules.chinese(i.name) && PlayerRules.chinese(c.title)
        val title = if (i == null || translate) c!!.title else i.name
        val overview = if (i == null || i.overview.isNullOrBlank() || !PlayerRules.chinese(i.overview) && PlayerRules.chinese(c?.overview)) c?.overview ?: i?.overview.orEmpty() else i.overview.orEmpty()
        val genres = if (i == null || translate) c!!.genres else i.genres
        val count = if (series) tmdb?.seasons ?: allSeasons.count { it.first > 0 } else 0
        val length = if (i != null) i.runtimeMs else tmdb?.runtimeMinutes?.times(60_000L)
        words = title to overview.trim()
        upper.removeAllViews()
        val art = (ownLogo.takeIf { title == i?.name } ?: logo).takeIf { !isEpisode }
        if (art != null) {
            val k = minOf(640f / art.width, 160f / art.height)
            upper.addView(ImageView(app).apply { setImageBitmap(art); scaleType = ImageView.ScaleType.FIT_XY; contentDescription = title }, linear((art.width * k).toInt(), (art.height * k).toInt()))
        } else {
            val size = if (title.length > 8) 72 else 100
            upper.addView(app.text(size, face = Tv.BLACK, lines = 2, value = title, height = 1.1f).apply { letterSpacing = 2f / size })
        }
        val under = when {
            isEpisode -> i!!.seriesName?.let { "$it  ${PlayerRules.episodeCode(i).orEmpty()}" }
            i == null -> c!!.originalTitle?.takeIf { it != title }
            else -> null
        }
        if (!under.isNullOrEmpty()) upper.addView(app.text(22, Tv.TEXT2, lines = 2, value = under), linear(top = 12))
        val line = listOfNotNull(
            if (i == null) (if (series) "剧集" else "电影") else null, (i?.year ?: c?.year.takeIf { i == null })?.toString(), genres.take(3).joinToString(" / ").ifEmpty { null },
            length?.takeIf { !series && it > 0 }?.let(PlayerRules::duration), "$count 季".takeIf { count > 0 }, i?.officialRating?.ifEmpty { null },
        ).joinToString("  •  ")
        if (line.isNotEmpty()) upper.addView(app.text(22, 0xD1FFFFFF.toInt(), value = line), linear(top = 22))
        addRatings(i, c)
        if (i == null && !tmdb?.tagline.isNullOrEmpty()) upper.addView(app.text(22, lines = 2, value = tmdb!!.tagline!!).apply { setTypeface(typeface, Typeface.ITALIC) }, linear(top = 18))
        if (words.second.isNotEmpty()) upper.addView(app.text(24, 0xCCFFFFFF.toInt(), lines = if (i == null) 4 else 3, value = words.second, height = 1.6f), linear(top = 16))
        showButtons()
    }

    private fun addRatings(i: MediaItem?, c: TmdbCard?) {
        val line = app.row()
        fun one(value: Double) = String.format(Locale.ROOT, "%.1f", value)
        fun badge(mark: View, w: Int, value: String, says: String) = line.addView(app.row {
            contentDescription = says
            addView(mark, linear(w, if (w == WRAP) 24 else w))
            addView(app.text(20, face = Tv.BOLD, value = value), linear(start = 8))
        }, linear(end = 22))
        i?.communityRating?.takeIf { it > 0 }?.let { badge(app.icon(Icon.STAR, 26, 0xFFFFC94D.toInt()), 26, one(it), "媒体库 ${one(it)}") }
        if (i == null) c?.rating?.takeIf { it > 0 }?.let { badge(app.text(17, 0xFF01B4E4.toInt(), Tv.BLACK, value = "TMDB").apply { gravity = Gravity.CENTER }, WRAP, one(it), "TMDB ${one(it)}") }
        for (r in ratings) {
            val says = "${ratingLabel(r.source)} ${r.short}"
            when (r.source) {
                RatingSource.IMDB -> badge(app.text(15, 0xFF000000.toInt(), Tv.BLACK, value = "IMDb").apply {
                    background = Tv.round(0xFFF5C518.toInt(), 4f)
                    gravity = Gravity.CENTER
                    setPadding(6, 0, 6, 0)
                }, WRAP, r.short, says)
                RatingSource.ROTTEN_TOMATOES -> badge(app.icon(Icon.ROTTEN_TOMATOES, 24, 0xFFFA320A.toInt()), 24, r.short, says)
                RatingSource.METACRITIC -> badge(app.icon(Icon.METACRITIC, 24, 0xFFFFCC34.toInt()), 24, r.short, says)
                RatingSource.TRAKT -> badge(app.icon(Icon.TRAKT, 24, 0xFFED1C24.toInt()), 24, r.short, says)
            }
        }
        if (line.childCount == 0) return
        val scopeName = if (series) "整剧评分" else if (isEpisode) "单集评分" else null
        if (scopeName != null) upper.addView(app.text(18, Tv.TEXT3, value = scopeName), linear(top = 14))
        upper.addView(line, linear(top = if (scopeName != null) 6 else 14))
    }

    private var saidButtons = ""

    private fun showButtons() {
        val list = ordered
        val o = picked(list)
        warm(o)
        val resume = if (o == null) 0L else quietly { browser.resumeAcross(list, o) }
        val code = o?.item?.let(PlayerRules::episodeCode)?.let { " $it" }.orEmpty()
        val label = when {
            o == null && loading -> "正在获取资源"
            o == null && chosen != null -> "所选版本不可用，请重新选择"
            o == null && series -> "暂无${target?.ifEmpty { null }?.let { " $it" }.orEmpty()} 资源"
            o == null -> "暂无可播放资源"
            resume == null -> "重试读取续播位置"
            resume > 0 -> "继续$code · ${PlayerRules.clock(resume)}"
            else -> "播放$code"
        }
        val i = item
        val favorite = i?.userData?.favorite == true
        val played = i?.userData?.played == true
        val download = o?.takeIf { !it.source.isRemote && (it.item.kind == ItemKind.MOVIE || it.item.kind == ItemKind.EPISODE) }
        val state = download?.let { runCatching { browser.downloadOf(it, app.downloadDir)?.state }.getOrNull() }
        // Rebuilt only when something changed: the focus may be on a button.
        val libraryCopy = if (home == null) o?.libraryCopy(copies) ?: copies.firstOrNull() else null
        val said = "$label ${o?.version} $resume $favorite $played $state ${download != null} ${words.second.isNotEmpty()} ${i != null} ${libraryCopy?.let(::key)}"
        if (said == saidButtons) return
        saidButtons = said
        val focused = (0 until buttons.childCount).firstOrNull { buttons.getChildAt(it).hasFocus() }?.let { buttons.getChildAt(it).tag }
        val had = buttons.hasFocus()
        buttons.removeAllViews()
        buttons.forget()
        fun put(name: String, v: View, gap: Int = 16) { v.tag = name; buttons.addView(v, if (v is CircleButton) linear(68, 68, end = gap) else linear(end = gap)) }
        put("play", PillButton(app, label, if (o != null || loading) Icon.PLAY_ARROW else Icon.BLOCK, large = true, onPress = o?.let { { play(it) } }), 24)
        if (o != null && resume != 0L) put("restart", PillButton(app, "从头播放", Icon.REPLAY) { play(o, fromStart = true) })
        val h = home
        if (isEpisode && i?.seriesId != null && h != null) put("series", PillButton(app, "选集", Icon.FORMAT_LIST_NUMBERED) { app.cards.openSeries(h) })
        if (words.second.isNotEmpty()) put("overview", PillButton(app, "完整简介", Icon.SUBJECT) {
            stage.detailOverview(words.first, words.second) { buttons.findViewWithTag<View>("overview") }
        })
        if (i != null) {
            put("favorite", CircleButton(app, if (favorite) Icon.FAVORITE else Icon.FAVORITE_BORDER, if (favorite) "取消收藏" else "收藏") {
                mark({ it.copy(favorite = !favorite) }, if (favorite) "已取消收藏" else "已收藏") { browser.setFavorite(home!!, !favorite) }
            })
            put("played", CircleButton(app, if (played) Icon.CHECK_CIRCLE else Icon.CHECK, if (played) "标记未看" else "标记已看") {
                mark({ it.copy(played = !played, positionMs = 0) }, if (played) "已标记为未看" else "已标记为已看") { browser.setPlayed(home!!, !played) }
            })
        }
        if (download != null) put("download", CircleButton(app, when (state) {
            DownloadState.DONE -> Icon.DOWNLOAD_DONE
            DownloadState.DOWNLOADING, DownloadState.QUEUED -> Icon.DOWNLOADING
            else -> Icon.DOWNLOAD
        }, if (state == DownloadState.DONE) "已下载，打开下载页" else "下载这个版本") {
            if (state == DownloadState.DONE) {
                app.select(EngineTvActivity.Tab.DOWNLOADS)
                app.focusContent()
            } else {
                fun start(selection: uniffi.viora_engine.DownloadSelection?) = run("下载失败：") {
                    app.downloadDir.mkdirs()
                    stage.toast(browser.toggleDownload(download, app.downloadDir, selection))
                    showButtons()
                }
                if (state != null) start(null)
                else browser.chooseDownload(download.source, { title, rows, index, pick ->
                    stage.choose(title, rows.mapIndexed { i, label -> i to label }, index, pick = pick)
                }) { start(it) }
            }
        })
        if (libraryCopy != null) {
            put("library", CircleButton(app, Icon.VIDEO_LIBRARY_OUTLINED, "媒体库详情") { app.cards.open(libraryCopy) })
        }
        if (had) ((0 until buttons.childCount).map(buttons::getChildAt).firstOrNull { it.tag == focused } ?: buttons.focusTarget())?.requestFocus()
    }

    private fun mark(change: (UserData) -> UserData, done: String, send: suspend () -> Unit) {
        val before = home ?: return
        home = ServerItem(before.serverId, before.item.copy(userData = change(before.item.userData ?: UserData(0L, false, false, null))))
        showButtons()
        scope.launch {
            try {
                send()
                stage.toast(done)
            } catch (cancelled: kotlinx.coroutines.CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                home = before
                showButtons()
                stage.toast("操作失败：" + EngineBrowser.describe(failure))
            }
        }
    }

    private var drawnSeasons = ""
    private var drawnEpisodes = ""

    private fun seasonButton(all: List<Pair<Int, String>>, selected: Int, pick: (Int) -> Unit): View {
        val current = all.indexOfFirst { it.first == selected }.coerceAtLeast(0)
        val label = app.text(22, value = all[current].second).apply { maxWidth = 470 }
        val arrow = app.icon(Icon.UNFOLD_MORE, 24)
        return FocusBox(app, 34f, zoom = 1.03f, ring = false).apply {
            contentDescription = "选择季，${label.text}，共 ${all.size} 季"
            addView(app.row {
                setPadding(24, 0, 24, 0)
                addView(label)
                addView(arrow, linear(24, 24, start = 18))
            }, frame(h = 68))
            paint = { focused ->
                background = Tv.round(if (focused) Tv.WHITE else 0x33FFFFFF, 34f)
                label.setTextColor(if (focused) Tv.INK else Tv.WHITE)
                arrow.tint(if (focused) Tv.INK else Tv.WHITE)
            }
            onOpen = {
                stage.detailPanel("选择季 · 共 ${all.size} 季", seasonStrip::focusTarget) { close, dismiss ->
                    seasonList(all, current, close) { number ->
                        dismiss()
                        if (allSeasons.any { it.first == number }) pick(number)
                    }
                }
            }
        }
    }

    /** The list keeps focus while rows recycle, even if a held key outruns layout. */
    private fun seasonList(all: List<Pair<Int, String>>, current: Int, close: View, pick: (Int) -> Unit): View {
        var at = current
        val order = LinearLayoutManager(app)
        val list = RecyclerView(app).apply {
            layoutManager = order
            itemAnimator = null
            isFocusable = true
            descendantFocusability = ViewGroup.FOCUS_BLOCK_DESCENDANTS
            isVerticalScrollBarEnabled = true
            overScrollMode = View.OVER_SCROLL_NEVER
            setPadding(8, 8, 8, 8)
        }
        class Row : RecyclerView.ViewHolder(app.row {
            layoutParams = RecyclerView.LayoutParams(FILL, 72).apply { bottomMargin = 12 }
            setPadding(24, 0, 24, 0)
        }) {
            val label = app.text(22)
            val check = app.icon(Icon.CHECK, 24)
            init {
                (itemView as LinearLayout).apply {
                    addView(label, linear(0, weight = 1f))
                    addView(check)
                }
            }
        }
        val rows = object : RecyclerView.Adapter<Row>() {
            override fun getItemCount() = all.size
            override fun onCreateViewHolder(parent: ViewGroup, viewType: Int) = Row()
            override fun onBindViewHolder(holder: Row, position: Int) {
                val (number, name) = all[position]
                val focused = list.isFocused && position == at
                val ink = if (focused) Tv.INK else Tv.WHITE
                holder.itemView.background = Tv.round(when { focused -> Tv.WHITE; position == current -> 0x33FFFFFF; else -> 0x0DFFFFFF }, 14f)
                holder.itemView.isSelected = position == current
                holder.label.text = name
                holder.label.setTextColor(ink)
                holder.check.visibility = if (position == current) View.VISIBLE else View.GONE
                holder.check.tint(ink)
                holder.itemView.setOnClickListener { pick(number) }
            }
        }
        list.adapter = rows
        fun reveal() {
            list.contentDescription = all[at].second
            order.scrollToPositionWithOffset(at, (list.height - 16 - 84) / 2)
        }
        list.addOnLayoutChangeListener { _, _, top, _, bottom, _, oldTop, _, oldBottom ->
            if (bottom - top != oldBottom - oldTop) reveal()
        }
        list.setOnFocusChangeListener { _, focused ->
            rows.notifyItemChanged(at)
            if (focused && list.height > 0) reveal()
        }
        list.setOnKeyListener { _, code, event ->
            when (code) {
                KeyEvent.KEYCODE_DPAD_CENTER, KeyEvent.KEYCODE_ENTER, KeyEvent.KEYCODE_NUMPAD_ENTER, KeyEvent.KEYCODE_BUTTON_A ->
                    if (event.action == KeyEvent.ACTION_UP && !event.isCanceled) pick(all[at].first)
                in KeyEvent.KEYCODE_DPAD_UP..KeyEvent.KEYCODE_DPAD_RIGHT -> if (event.action == KeyEvent.ACTION_DOWN) {
                    val next = when (code) {
                        KeyEvent.KEYCODE_DPAD_UP -> at - 1
                        KeyEvent.KEYCODE_DPAD_DOWN -> (at + 1).coerceAtMost(all.lastIndex)
                        else -> -1
                    }
                    if (next < 0) close.requestFocus()
                    else if (next != at) {
                        rows.notifyItemChanged(at)
                        at = next
                        rows.notifyItemChanged(at)
                        reveal()
                    }
                }
                else -> return@setOnKeyListener false
            }
            true
        }
        return list
    }

    private fun showEpisodes(s: Int, e: Int, list: List<TmdbEpisode>) {
        val all = allSeasons
        val shown = "$s: $all"
        if (shown != drawnSeasons) {
            drawnSeasons = shown
            val had = seasonStrip.hasFocus()
            seasonStrip.visibility = if (all.size < 2) View.GONE else View.VISIBLE
            seasonStrip.line.removeAllViews()
            seasonStrip.line.forget()
            fun pick(number: Int) { season = number; episode = null; showBelow() }
            if (all.size in 2..6) for ((number, name) in all) seasonStrip.line.addView(Chip(app, name, number == s) { pick(number) }, linear(end = 12))
            else if (all.size > 6) seasonStrip.line.addView(seasonButton(all, s, ::pick))
            if (had) (seasonStrip.line.let { l -> (0 until l.childCount).map(l::getChildAt).firstOrNull { (it as? Chip)?.chosen == true } } ?: seasonStrip.focusTarget())?.requestFocus()
        }
        if (list.isEmpty()) {
            val waiting = !tmdbKnown || !episodesKnown || seasons.containsKey(s) && seasons[s] == null
            drawnEpisodes = ""
            episodeRow.visibility = View.GONE
            episodeNote.visibility = View.VISIBLE
            episodeNote.text = if (waiting) "正在加载剧集…" else "没有找到这一季的剧集信息"
            return
        }
        episodeNote.visibility = View.GONE
        val have = HashMap<Int, ServerItem>()
        for (copy in copies) for (one in episodes[key(copy)].orEmpty()) if ((one.seasonNumber ?: 1) == s) one.episodeNumber?.let { have.putIfAbsent(it, ServerItem(copy.serverId, one)) }
        // A server that did not answer is not a missing episode.
        val sure = episodesKnown && copies.isNotEmpty() && copies.all { episodes[key(it)] != null }
        val today = SimpleDateFormat("yyyy-MM-dd", Locale.ROOT).format(Date())
        val cards = list.map { one ->
            val o = have[one.number]
            val aired = one.airDate?.takeIf { it.length == 10 }
            val upcoming = aired != null && aired > today
            val status = listOfNotNull("未播出".takeIf { upcoming }, if (o != null) "已入库" else "无资源".takeIf { sure && !upcoming }).joinToString(" · ")
            val on = one.number == e
            val data = o?.item?.userData
            val length = o?.item?.runtimeMs ?: 0L
            fun activate(menu: Boolean) {
                val manual = target == "S${s}E${one.number}" && chosen != null
                val selected = if (manual) picked(ordered) else null
                if (manual && selected == null) return stage.toast("所选版本不可用，请重新选择")
                val copy = selected?.let { ServerItem(it.serverId, it.item) } ?: o ?: return
                val start = { if (selected == null) app.cards.play(copy) else play(selected, manual = true) }
                if (menu) app.cards.menu(copy, start) { returned() } else start()
            }
            Card(
                "$s/${one.number}", "${one.number}. ${one.name}",
                listOfNotNull(if (aired != null) (if (upcoming) "预计播出 " else "") + aired else "播出日期待定".takeIf { o == null || tmdb != null }, one.runtimeMinutes?.takeIf { it > 0 }?.let { "$it 分钟" }).joinToString(" · "),
                o?.let { app.cards.serverPic(it, Shape.LANDSCAPE.w) } ?: app.cards.tmdbPic(one.stillPath, "w500"),
                tag = status.ifEmpty { "已选择".takeIf { on } }, tagIcon = Icon.CHECK_CIRCLE.takeIf { on },
                progress = if (data?.played == true) 1f else if (length > 0 && (data?.positionMs ?: 0) > 0) data!!.positionMs.toFloat() / length else null,
                chosen = on, onMenu = o?.let { { activate(true) } }, onPlay = o?.let { { activate(false) } },
            ) {
                val ready = picked(ordered)
                if (e == one.number && target == "S${s}E$e" && ready != null) play(ready) else { season = s; episode = one.number; showBelow() }
            }
        }
        val drawn = cards.joinToString("\n") { "${it.key} ${it.title} ${it.subtitle} ${it.tag} ${it.chosen} ${it.progress} ${it.pic?.identity}" }
        if (drawn == drawnEpisodes) return
        val first = drawnEpisodes.isEmpty()
        drawnEpisodes = drawn
        episodeRow.visibility = View.VISIBLE
        episodeRow.title(all.singleOrNull()?.second ?: "选集", "共 ${list.size} 集")
        episodeRow.cards(cards, if (first) list.indexOfFirst { it.number == e } else 0)
    }

    private var drawnSources = ""
    private var group: String? = null
    private var open = false

    private fun showSources() {
        val list = ordered
        val o = picked(list)
        warm(o)
        val empty = when {
            browser.visibleServers().isEmpty() -> "还没有添加服务器"
            series && copies.isEmpty() -> "暂未找到资源"
            series -> place().let { "暂未找到第 ${it.first} 季第 ${it.second} 集的播放资源" }
            else -> "暂未找到播放资源"
        }
        val names = GROUPS.filter { g -> list.any { PlayerRules.resolutionGroup(it.source) == g } }
        val shown = group?.takeIf { it in names } ?: o?.let { PlayerRules.resolutionGroup(it.source) }
        val drawn = "$loading $empty $target ${o?.version} $shown $open\n${list.joinToString("\n") { it.version.toString() }}"
        if (drawn == drawnSources) return
        drawnSources = drawn
        val caption = if (series) target else if (isEpisode) PlayerRules.episodeCode(item!!) else null
        sourceHead.visibility = View.VISIBLE
        sourceNote.text = listOfNotNull(if (list.isEmpty()) null else "${list.size} 个版本 · ${list.map { it.serverId }.distinct().size} 台服务器", caption?.ifEmpty { null },
            (if (chosen == null) recommendation else "手动选择").takeIf { list.size > 1 && o != null },
            "正在获取其他服务器的资源…".takeIf { list.isNotEmpty() && loading }).joinToString(" · ")
        val was = listOf(groups, sources, moreLine).firstOrNull { it.hasFocus() }
        val at = was?.findFocus()?.tag
        groups.visibility = View.VISIBLE
        groups.removeAllViews()
        groups.forget()
        sources.line.removeAllViews()
        sources.line.forget()
        moreLine.removeAllViews()
        moreLine.forget()
        facts.removeAllViews()
        if (o == null) {
            if (chosen != null && list.isNotEmpty()) groups.addView(Chip(app, "所选版本已失效 · 查看其他版本") {
                chosen = null; showSources(); showButtons()
            })
            else groups.addView(Chip(app, if (loading) "正在获取资源" else empty) {})
            for (v in listOf(sources, moreLine, facts)) v.visibility = View.GONE
        } else {
            for (g in names) groups.addView(Chip(app, "$g · ${list.count { PlayerRules.resolutionGroup(it.source) == g }}", g == shown) { group = g; showSources() }.apply { tag = g }, linear(end = 12))
            for (one in list) if (PlayerRules.resolutionGroup(one.source) == shown) sources.line.addView(sourceCard(one, one.version == o.version).apply { tag = one.version }, linear(440, 220, end = 24))
            moreLine.addView(PillButton(app, if (open) "收起媒体信息" else "展开媒体信息", if (open) Icon.EXPAND_LESS else Icon.EXPAND_MORE) { open = !open; showSources() }.apply { tag = "more" })
            sources.visibility = View.VISIBLE
            moreLine.visibility = View.VISIBLE
            facts.visibility = if (open) View.VISIBLE else View.GONE
            if (open) mediaFacts(o)
        }
        if (was != null) (view.findViewWithTag<View>(at ?: "").takeIf { at != null } ?: groups.focusTarget())?.requestFocus()
    }

    private fun sourceCard(o: PlayerSource, on: Boolean) = FocusBox(app, 16f).apply {
        glows = false
        val s = o.source
        contentDescription = "${PlayerRules.resolution(s)} ${PlayerRules.range(s)} ${o.serverName}${if (on) "，已选择" else ""}"
        addView(app.column {
            setPadding(24, 20, 20, 18)
            addView(app.row {
                PlayerRules.resolution(s).takeIf { it != "未知" }?.let { addView(formatBadge(app, it, Tv.WHITE), linear(h = 30, end = 10)) }
                addView(rangeBadge(app, PlayerRules.range(s)), linear(h = 30))
                addView(View(app), linear(0, 1, weight = 1f))
                addView(if (on) app.icon(Icon.CHECK_CIRCLE, 30) else app.text(18, Tv.TEXT3, value = s.container.substringBefore(',').uppercase()))
            }, linear(FILL, 30))
            addView(app.text(20, value = listOfNotNull(s.size?.let(PlayerRules::size), s.bitrate?.let(PlayerRules::bitrate)).joinToString("   ")), linear(top = 10))
            addView(app.text(18, Tv.TEXT3, value = PlayerRules.specs(s)), linear(top = 6))
            addView(View(app), linear(1, 0, weight = 1f))
            addView(View(app).apply { setBackgroundColor(0x1AFFFFFF) }, linear(FILL, 1))
            addView(app.row {
                addView(kindLogo(app, o.kind, 24), linear(24, 24, end = 10))
                addView(app.text(18, face = Tv.MEDIUM, value = o.serverName), linear(0, WRAP, weight = 1f))
                browser.latencyOf(o.serverId)?.let { ms -> addView(app.text(18, if (ms < 150) Tv.OK else Tv.WARN, value = "$ms ms"), linear(start = 10)) }
            }, linear(FILL, top = 12))
        }, FILL, FILL)
        paint = { focused -> background = Tv.round(if (focused) 0x40FFFFFF else 0x12FFFFFF, 16f, if (on) 2 else 1, if (on) 0xB3FFFFFF.toInt() else 0x1FFFFFFF) }
        onOpen = { if (on) play(o, manual = true) else { chosen = o.version; showSources(); showButtons() } }
        onPlay = { play(o, manual = true) }
        onMenu = {
            stage.menu(o.serverName, listOf(MenuItem("播放这个版本", Icon.PLAY_ARROW) { play(o, manual = true) },
                MenuItem("从头播放", Icon.REPLAY) { play(o, fromStart = true, manual = true) }),
                "${PlayerRules.resolution(s)} · ${PlayerRules.range(s)}")
        }
    }

    /** 「展开媒体信息」: what the server says about the video, the sound and the subtitles. */
    private fun mediaFacts(o: PlayerSource) {
        val s = o.source
        val video = PlayerRules.video(s)
        val audio = s.streams.filter { it.kind == StreamKind.AUDIO }
        val a = audio.firstOrNull { it.isDefault } ?: audio.firstOrNull()
        val subtitles = s.streams.filter { it.kind == StreamKind.SUBTITLE }
        s.name?.ifEmpty { null }?.let { facts.addView(app.text(22, Tv.TEXT2, lines = 2, value = it), linear(bottom = 20)) }
        val line = app.row { gravity = Gravity.TOP }
        fun card(title: String, vararg rows: Pair<String, String?>) = line.addView(app.column {
            setPadding(28, 22, 28, 22)
            background = Tv.round(0x12FFFFFF, 16f, 1, 0x1FFFFFFF)
            addView(app.text(22, face = Tv.BOLD, value = title), linear(bottom = 14))
            for ((name, value) in rows) if (!value.isNullOrBlank()) addView(app.row {
                gravity = Gravity.TOP
                addView(app.text(18, Tv.TEXT3, value = name), linear(120))
                addView(app.text(18, lines = 2, value = value), linear(0, WRAP, weight = 1f))
            }, linear(FILL, top = 5, bottom = 5))
        }, linear(540, end = 28))
        if (video != null) card("视频", "标题" to video.title, "分辨率" to video.width?.let { "$it × ${video.height ?: "?"}" }, "色彩范围" to PlayerRules.range(s), "文件大小" to s.size?.let(PlayerRules::size),
            "码率" to s.bitrate?.let(PlayerRules::bitrate), "帧率" to video.frameRate?.let(PlayerRules::fps), "编码" to video.codec?.uppercase(), "深度" to video.bitDepth?.let { "$it bit" })
        if (a != null) card(if (audio.size > 1) "音频 · 共 ${audio.size} 条" else "音频", "标题" to a.title, "语言" to PlayerRules.language(a.language), "编码" to a.codec?.uppercase(),
            "声道数" to a.channels?.toString(), "声道布局" to a.channels?.let(PlayerRules::channels))
        if (subtitles.isNotEmpty()) card("字幕 · 共 ${subtitles.size} 条", *(subtitles.take(10).map { t ->
            (if (t.isExternal) "外挂" else "内封") to (t.title ?: listOfNotNull(PlayerRules.language(t.language), t.codec?.uppercase()).joinToString(" · "))
        } + if (subtitles.size > 10) listOf("" to "…") else emptyList()).toTypedArray())
        facts.addView(line)
        o.item.addedMs?.let { facts.addView(app.text(20, Tv.TEXT3, value = "入库时间  " + SimpleDateFormat("yyyy-MM-dd HH:mm", Locale.ROOT).format(Date(it))), linear(top = 24)) }
    }

    private fun showMore(t: TmdbDetail) {
        cast.visibility = if (t.cast.isEmpty()) View.GONE else View.VISIBLE
        cast.cards(t.cast.map(app.cards::person))
        similar.visibility = if (t.recommendations.isEmpty()) View.GONE else View.VISIBLE
        similar.cards(t.recommendations.map { app.cards.title(it) })
    }

    private companion object { val GROUPS = listOf("4K", "1080P", "其他") }
}
