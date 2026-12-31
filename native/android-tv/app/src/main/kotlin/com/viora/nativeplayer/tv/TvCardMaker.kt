package com.viora.nativeplayer.tv

import kotlinx.coroutines.launch
import uniffi.viora_engine.AggregatedTitle
import uniffi.viora_engine.ItemKind
import uniffi.viora_engine.PlaybackRequest
import uniffi.viora_engine.ServerItem
import uniffi.viora_engine.TmdbCard
import uniffi.viora_engine.TmdbPerson

/** Cards and pictures of what the servers and TMDB say, the same on every page. */
internal class CardMaker(private val app: EngineTvActivity) {
    private val browser get() = app.browser

    fun key(o: ServerItem) = "${o.serverId}/${o.item.id}"

    fun serverPic(o: ServerItem, width: Int, backdrop: Boolean = false): Pic? {
        val tag = (if (backdrop) o.item.backdropImageTag else o.item.primaryImageTag)?.ifEmpty { null } ?: return null
        return Pic("${key(o)}|${if (backdrop) "backdrop" else "primary"}|$tag") { browser.picture(o, width, backdrop) }
    }

    /** The title as its server has it as a picture; an episode's is its series' business. */
    fun logoPic(o: ServerItem): Pic? {
        val tag = o.item.logoImageTag?.ifEmpty { null }?.takeIf { o.item.kind != ItemKind.EPISODE } ?: return null
        return Pic("${key(o)}|logo|$tag") { browser.logo(o, 640) }
    }

    fun tmdbPic(path: String?, size: String): Pic? =
        if (path.isNullOrEmpty()) null else Pic("tmdb|$path|$size") { PlaybackRequest(browser.tmdbImage(path, size), emptyList()) }

    /** A wide picture: the backdrop, or an episode's own still. */
    fun wide(o: ServerItem, width: Int = Shape.LANDSCAPE.w): Pic? = serverPic(o, width, backdrop = true) ?: serverPic(o, width)

    private fun name(o: ServerItem) = if (o.item.kind == ItemKind.EPISODE) o.item.seriesName ?: o.item.name else o.item.name

    fun open(o: ServerItem) = app.push(DetailPage(app, o))
    fun open(card: TmdbCard) = app.push(DetailPage(app, card))

    /** Plays the best version there; the detail page is where one can choose. */
    fun play(o: ServerItem) {
        app.scope.launch {
            try {
                browser.localCopy(o.serverId, o.item.id, browser.scopeOf(o.serverId))?.let {
                    return@launch app.play(browser.downloadedSource(it))
                }
                val options = browser.ranked(browser.sourcesOf(o.serverId, o.item), o.serverId)
                val best = options.firstOrNull() ?: throw FormException("没有可播放的版本")
                app.play(best)
            } catch (cancelled: kotlinx.coroutines.CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                app.stage.toast("播放失败：" + EngineBrowser.describe(failure))
            }
        }
    }

    /** 选集: the series at this episode; a movie's own page. */
    fun openSeries(o: ServerItem, next: Boolean = false) {
        val series = o.item.seriesId.takeIf { o.item.kind == ItemKind.EPISODE } ?: return open(o)
        app.scope.launch {
            try {
                val whole = browser.item(o.serverId, series)
                val season = o.item.seasonNumber.takeUnless { next }
                app.push(DetailPage(app, ServerItem(o.serverId, whole), season, o.item.episodeNumber.takeIf { season != null }))
            } catch (cancelled: kotlinx.coroutines.CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                app.stage.toast(EngineBrowser.describe(failure))
            }
        }
    }

    private fun mark(o: ServerItem, done: String, changed: (() -> Unit)?, send: suspend () -> Unit) {
        app.scope.launch {
            try {
                send()
                app.stage.toast(done)
                changed?.invoke()
            } catch (cancelled: kotlinx.coroutines.CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                app.stage.toast("操作失败：" + EngineBrowser.describe(failure))
            }
        }
    }

    /** What a long press offers for a title on a server. */
    fun menu(o: ServerItem, start: () -> Unit = { play(o) }, changed: (() -> Unit)? = null) {
        val item = o.item
        val playable = item.kind == ItemKind.MOVIE || item.kind == ItemKind.EPISODE
        val favorite = item.userData?.favorite == true
        val played = item.userData?.played == true
        app.stage.menu(name(o), listOfNotNull(
            if (playable) MenuItem(if ((item.userData?.positionMs ?: 0L) > 0 && !played) "继续播放" else "播放", Icon.PLAY_ARROW) { start() } else null,
            MenuItem("查看详情", Icon.INFO_OUTLINED) { open(o) },
            if (item.kind == ItemKind.EPISODE && item.seriesId != null) MenuItem("选集", Icon.FORMAT_LIST_NUMBERED) { openSeries(o) } else null,
            if (item.userData == null) null else MenuItem(if (favorite) "取消收藏" else "收藏", if (favorite) Icon.FAVORITE else Icon.FAVORITE_BORDER) {
                mark(o, if (favorite) "已取消收藏" else "已收藏", changed) { browser.setFavorite(o, !favorite) }
            },
            if (item.userData == null) null else MenuItem(if (played) "标记为未看" else "标记为已看", if (played) Icon.CHECK_CIRCLE else Icon.CHECK) {
                mark(o, if (played) "已标记为未看" else "已标记为已看", changed) { browser.setPlayed(o, !played) }
            },
        ), browser.serverName(o.serverId))
    }

    fun poster(o: ServerItem, changed: (() -> Unit)? = null, onFocus: (() -> Unit)? = null): Card {
        val playable = o.item.kind == ItemKind.MOVIE || o.item.kind == ItemKind.EPISODE
        return Card(key(o), name(o), PlayerRules.posterLine(o.item), serverPic(o, Shape.POSTER.w), watched = o.item.userData?.played == true,
            onMenu = { menu(o, changed = changed) }, onPlay = if (playable) ({ play(o) }) else null, onFocus = onFocus) { open(o) }
    }

    /** One title that may be on several servers: says on how many. */
    fun poster(t: AggregatedTitle, names: Map<String, String>? = null, changed: (() -> Unit)? = null): Card {
        val o = t.copies.first()
        val servers = t.copies.map { it.serverId }.distinct()
        val where = if (servers.size > 1) "${servers.size} 台服务器" else names?.get(o.serverId) ?: browser.serverName(o.serverId)
        val playable = o.item.kind == ItemKind.MOVIE || o.item.kind == ItemKind.EPISODE
        return Card(key(o), name(o), listOf(PlayerRules.posterLine(o.item), where).filter(String::isNotEmpty).joinToString(" · "), serverPic(o, Shape.POSTER.w),
            watched = o.item.userData?.played == true, onMenu = { menu(o, changed = changed) }, onPlay = if (playable) ({ play(o) }) else null) { open(o) }
    }

    /** 观看记录 and 继续观看: how far on the picture, when and where below. */
    fun watched(o: ServerItem, changed: (() -> Unit)? = null, onFocus: (() -> Unit)? = null,
                server: String = browser.serverName(o.serverId), continueWatching: Boolean = false): Card {
        val item = o.item
        val at = item.userData?.positionMs ?: 0L
        val played = item.userData?.played == true
        val length = item.runtimeMs ?: 0L
        val left = if (length > 0 && at > 0 && !played) length - at else 0L
        val at0 = browser.lastPlayedOf(o)
        val whenText = PlayerRules.ago(at0.takeIf { it > 0 })
        return Card(
            key(o), name(o),
            listOf(whenText.ifEmpty { if (left > 0) "剩 " + PlayerRules.duration(left) else "" }, server).filter(String::isNotEmpty).joinToString(" · "),
            wide(o),
            suffix = if (item.kind == ItemKind.EPISODE && item.seasonNumber != null && item.episodeNumber != null) "第 ${item.seasonNumber} 季 · ${item.episodeNumber} 集" else null,
            caption = if (played) "已看完" else if (at > 0) "看到 " + PlayerRules.clock(at) else null,
            progress = if (played) 1f else if (length > 0 && at > 0) at.toFloat() / length else null,
            onMenu = { menu(o, changed = changed) }, onPlay = { play(o) }, onFocus = onFocus,
        ) { if (played && continueWatching) openSeries(o, next = true) else play(o) }
    }

    fun title(c: TmdbCard, onFocus: (() -> Unit)? = null): Card = Card("tmdb-${if (c.isTv) "tv" else "movie"}-${c.id}", c.title, PlayerRules.posterLine(c),
        tmdbPic(c.posterPath, "w342"), onFocus = onFocus) { open(c) }

    fun person(p: TmdbPerson): Card = Card("person-${p.id}", p.name, p.role, tmdbPic(p.profilePath, "w185")) {
        app.push(TitlesPage(app, p.name, "参与的作品") { browser.person(p.id).credits })
    }
}
