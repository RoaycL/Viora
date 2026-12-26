package com.viora.nativeplayer.tv

import android.util.Log
import java.util.concurrent.ConcurrentHashMap
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import org.json.JSONArray
import org.json.JSONObject
import uniffi.viora_engine.AggregatedTitle
import uniffi.viora_engine.DanmakuAnime
import uniffi.viora_engine.DanmakuChoice
import uniffi.viora_engine.DanmakuEpisode
import uniffi.viora_engine.DanmakuTarget
import uniffi.viora_engine.DanmakuTrack
import uniffi.viora_engine.DownloadEntry
import uniffi.viora_engine.DownloadState
import uniffi.viora_engine.EngineException
import uniffi.viora_engine.ExternalRating
import uniffi.viora_engine.ItemKind
import uniffi.viora_engine.MediaItem
import uniffi.viora_engine.PlaybackRequest
import uniffi.viora_engine.RatingKind
import uniffi.viora_engine.RatingQuery
import uniffi.viora_engine.RatingSource
import uniffi.viora_engine.RatingsResolver
import uniffi.viora_engine.ServerAccount
import uniffi.viora_engine.ServerItem
import uniffi.viora_engine.ServerRecord
import uniffi.viora_engine.TmdbCard
import uniffi.viora_engine.TmdbClient
import uniffi.viora_engine.TmdbDetail
import uniffi.viora_engine.TmdbEpisode
import uniffi.viora_engine.TmdbPersonPage
import uniffi.viora_engine.UserData
import uniffi.viora_engine.groupTitles
import uniffi.viora_engine.tmdbEnabled

// One list from every server: 继续观看, 最近入库, 收藏, 观看记录, 搜索, and a title's versions wherever
// they are (lib/data/aggregate). The Windows app has the same in EngineTrialSession.*.cs.

/** Titles from every server; [missed] names the ones that didn't answer. */
internal class ServerFeed(val items: List<ServerItem>, val missed: List<String>)

internal const val SIDE_TIMEOUT_MS = 8_000L
/** Another server's index is refreshed when older than this. */
internal const val SIDE_INDEX_MAX_AGE_MS = 6 * 60 * 60 * 1000L
private const val HISTORY_LIMIT = 60
/** The stable home shows this many of the titles last watched, before one series becomes one card. */
private const val CONTINUE_LIMIT = 40
private const val LATEST_LIMIT = 24
private const val SEARCH_LIMIT = 100
/** What one server is asked for, and how long it may take. */
private const val LIVE_LIMIT = 20
private const val LIVE_TIMEOUT_MS = 5_000L
private const val RENAMED_LIMIT = 10
private const val WATCHED_ON = "local.watched_on"
private const val LAST_SERVERS_KEPT = 500
private const val MARKS = "player.manualSegments"
private const val RECENT = "search.recent"
private const val RECENT_LIMIT = 10

/**
 * One list from every server. [partial] gets what has come in so far, so a page has something to
 * show while the slower ones answer.
 */
private suspend fun EngineBrowser.everywhere(
    read: suspend (String, ServerAccount) -> List<MediaItem>, partial: (suspend (ServerFeed) -> Unit)? = null,
): ServerFeed = coroutineScope {
    val records = visibleServers().filter { it.aggregate }
    val items = ConcurrentHashMap<String, List<MediaItem>>()
    val missed = ConcurrentHashMap.newKeySet<String>()
    var failure: Exception? = null
    fun feed() = ServerFeed(records.flatMap { r -> items[r.id].orEmpty().map { ServerItem(r.id, it) } }, records.filter { it.id in missed }.map(::nameOf))
    suspend fun ask(record: ServerRecord) {
        val account = withTimeoutOrNull(SIDE_TIMEOUT_MS) { open(record.id) }
        val found = account?.let {
            try {
                withTimeoutOrNull(SIDE_TIMEOUT_MS * 2) { read(record.id, it) }
            } catch (_: EngineException.Unsupported) {
                emptyList() // Plex has no favorites
            } catch (e: EngineException) {
                failure = e
                null
            }
        }
        if (found == null) missed += record.id else items[record.id] = found
    }
    val asked = records.map { async { ask(it) } }
    if (partial != null) for (one in asked.dropLast(1)) {
        one.await()
        if (items.isNotEmpty() && asked.any { !it.isCompleted }) partial(feed())
    }
    asked.awaitAll()
    failure?.takeIf { items.isEmpty() }?.let { throw it }
    feed()
}

/** When a title was last watched: what its server says, else this device's own note. 0 when unknown. */
internal fun EngineBrowser.lastPlayedOf(o: ServerItem): Long = o.item.userData?.lastPlayedMs ?: store.lastPlayed(scopeOf(o.serverId), o.item.id) ?: 0L

private suspend fun EngineBrowser.readHistory(id: String, account: ServerAccount): List<MediaItem> = withContext(Dispatchers.IO) {
    val scope = scopeOf(id)
    val resume = async { account.resume(HISTORY_LIMIT) }
    val played = account.recentlyPlayed(HISTORY_LIMIT)
    val entries = (resume.await() + played).distinctBy { it.id }
    requireOwner(id, scope, account)
    // A resume list can lag a stop or an interrupted play. Use the same account-scoped
    // Rust decision as Play, including backwards seeks and newer remote completions.
    entries.map { item ->
        val remote = item.userData
        val position = store.resumePosition(scope, item.id, remote)
        val displayed = remote?.takeUnless { it.played }?.positionMs ?: 0L
        if (position == displayed) return@map item
        val at = store.lastPlayed(scope, item.id) ?: remote?.lastPlayedMs
        item.copy(userData = UserData(position, false, remote?.favorite == true, at))
    }
}

private suspend fun EngineBrowser.newest(feed: ServerFeed): List<ServerItem> = withContext(Dispatchers.IO) {
    feed.items.map { it to lastPlayedOf(it) }.sortedByDescending { it.second }.map { it.first }
}

/** 继续观看: what was begun and what was finished on any server, newest first, one card a series. */
internal suspend fun EngineBrowser.continueWatching(partial: (suspend (List<ServerItem>) -> Unit)? = null): List<ServerItem> {
    suspend fun sort(feed: ServerFeed) = PlayerRules.oncePerTitle(newest(feed).take(CONTINUE_LIMIT))
    return sort(everywhere(::readHistory, partial?.let { show -> { show(sort(it)) } }))
}

/**
 * 最近入库 from the local indexes, the same title on several servers once. [partial] gets what is
 * indexed already; the indexes are then brought up to date.
 */
internal suspend fun EngineBrowser.recentlyAdded(partial: suspend (List<ServerItem>) -> Unit): List<ServerItem> {
    suspend fun read() = withContext(Dispatchers.IO) {
        val visible = visibleServers().map { it.id }.toSet()
        store.indexLatest(LATEST_LIMIT.toUInt()).mapNotNull { t -> t.copies.firstOrNull { it.serverId in visible } }
    }
    partial(read())
    withContext(Dispatchers.IO) { prepareServers(all = true) }
    return read()
}

/** Movies and series marked as favorites anywhere; the same title on several servers is one. */
internal suspend fun EngineBrowser.favorites(partial: (suspend (List<AggregatedTitle>) -> Unit)? = null): Pair<List<AggregatedTitle>, List<String>> {
    val feed = everywhere({ _, account -> account.favorites() }, partial?.let { show -> { show(groupTitles(it.items)) } })
    return groupTitles(feed.items) to feed.missed
}

internal class History(val resume: List<ServerItem>, val played: List<ServerItem>, val missed: List<String>)

/** 没看完的 and 看完的, newest first on each side, one entry per series. */
internal suspend fun EngineBrowser.history(partial: (suspend (History) -> Unit)? = null): History {
    suspend fun sort(feed: ServerFeed): History {
        val (going, done) = newest(feed).partition { it.item.userData?.let { d -> !d.played && d.positionMs > 0 } == true }
        return History(PlayerRules.oncePerTitle(going), PlayerRules.oncePerTitle(done), feed.missed)
    }
    return sort(everywhere(::readHistory, partial?.let { show -> { show(sort(it)) } }))
}

/**
 * Titles by name, pinyin or initials on every server (lib/features/search/search_page.dart). What the
 * local indexes know shows at once through [partial]; then each server is asked itself, which finds
 * what is not indexed, and TMDB for the other names of a title. Also names the servers that can't be reached.
 */
internal suspend fun EngineBrowser.search(query: String, partial: (suspend (List<AggregatedTitle>) -> Unit)? = null): Pair<List<AggregatedTitle>, List<String>> = coroutineScope {
    val servers = visibleServers()
    if (servers.isEmpty()) throw FormException("还没有登录媒体服务器，到「资源库」添加一台")
    val visible = servers.map { it.id }.toSet()
    suspend fun indexed() = withContext(Dispatchers.IO) { store.searchIndex(query, SEARCH_LIMIT.toUInt()).flatMap { it.copies }.filter { it.serverId in visible } }
    var local = indexed()
    val live = ConcurrentHashMap<String, List<ServerItem>>()
    var renamed = emptyList<ServerItem>()
    val silent = ConcurrentHashMap.newKeySet<String>()
    fun all() = groupTitles(local + renamed + servers.flatMap { live[it.id].orEmpty() })
    partial?.invoke(all())
    // One letter matches half a library: only the indexes answer that.
    val worth = query.trim().let { it.codePointCount(0, it.length) } >= 2
    val asked = buildList {
        if (worth) for (record in servers) add(async {
            val account = withTimeoutOrNull(SIDE_TIMEOUT_MS) { open(record.id) }
            if (account == null) silent += nameOf(record)
            else live[record.id] = withTimeoutOrNull(LIVE_TIMEOUT_MS) { quietly { account.search(query, LIVE_LIMIT) } }.orEmpty().map { ServerItem(record.id, it) }
        })
        if (worth && tmdbOn) add(async {
            val cards = withTimeoutOrNull(LIVE_TIMEOUT_MS) { quietly { tmdb { it.search(query) } } }.orEmpty()
            renamed = withContext(Dispatchers.IO) {
                cards.take(RENAMED_LIMIT).flatMap { store.indexByTmdb(if (it.isTv) ItemKind.SERIES else ItemKind.MOVIE, it.id.toString(), null) }.filter { it.serverId in visible }
            }
        })
        add(async {
            silent += withContext(Dispatchers.IO) { prepareServers(all = true) }
            local = indexed()
        })
    }
    for (one in asked) {
        one.await()
        if (partial != null && asked.any { !it.isCompleted }) partial(all())
    }
    all() to servers.map(::nameOf).filter { it in silent }.distinct()
}

// ---- 最近搜索 ----

internal fun EngineBrowser.recentSearches(): List<String> =
    runCatching { JSONArray(store.setting(RECENT) ?: "[]").let { a -> (0 until a.length()).map(a::getString) } }.getOrDefault(emptyList())

internal fun EngineBrowser.rememberSearch(query: String) = store.setSetting(RECENT,
    JSONArray((listOf(query) + recentSearches().filterNot { it.equals(query, true) }).take(RECENT_LIMIT)).toString())

internal fun EngineBrowser.forgetSearches() = store.setSetting(RECENT, null)

// ---- 详情: the same title on every server ----

/** This movie or series on every saved server: by TMDB / IMDb id through the index, [home] itself first. */
internal suspend fun EngineBrowser.copiesOf(home: ServerItem?, series: Boolean, tmdbId: String?, imdbId: String?): List<ServerItem> = withContext(Dispatchers.IO) {
    val found = ArrayList<ServerItem>()
    if (home != null) found += home
    if (tmdbId == null && imdbId == null) return@withContext found
    prepareServers()
    for (copy in store.indexByTmdb(if (series) ItemKind.SERIES else ItemKind.MOVIE, tmdbId.orEmpty(), imdbId)) {
        if (found.none { it.serverId == copy.serverId && it.item.id == copy.item.id } && accountOf(copy.serverId) != null) found += copy
    }
    found
}

/** What the indexes know already about a TMDB title: for the 「已有」 marks, without waiting for any server. */
internal fun EngineBrowser.knownCopy(card: TmdbCard): ServerItem? {
    val visible = visibleServers().map { it.id }.toSet()
    return store.indexByTmdb(if (card.isTv) ItemKind.SERIES else ItemKind.MOVIE, card.id.toString(), null).firstOrNull { it.serverId in visible }
}

internal suspend fun EngineBrowser.episodesOf(series: ServerItem): List<MediaItem> = on(series.serverId).episodes(series.item.id, null)

internal suspend fun EngineBrowser.item(server: String, id: String): MediaItem = on(server).item(id)

/** The versions of one movie or episode on its server. */
internal suspend fun EngineBrowser.sourcesOf(server: String, item: MediaItem): List<PlayerSource> {
    val record = store.server(server) ?: return emptyList()
    val account = on(server)
    val scope = scopeOf(server)
    val sources = account.playbackInfo(item.id, true).sources
    requireOwner(server, scope, account)
    return sources.map { PlayerSource(server, nameOf(record), record.kind, item, it, scope) }
}

/** Every version of this movie or episode on every server; one that fails is left out. */
internal suspend fun EngineBrowser.sourcesEverywhere(home: ServerItem): List<PlayerSource> = coroutineScope {
    val item = home.item
    val episode = item.kind == ItemKind.EPISODE
    val title = if (!episode) home else item.seriesId?.let { id -> quietly { ServerItem(home.serverId, on(home.serverId).item(id)) } }
    val copies = (title?.let { copiesOf(it, episode, it.item.tmdbId, it.item.imdbId) }).orEmpty()
    val own = async { sourcesOf(home.serverId, item) }
    own.await() + copies.filterNot { it === title }.map { copy ->
        async {
            quietly {
                val target = if (!episode) copy.item else episodesOf(copy).firstOrNull {
                    it.episodeNumber != null && it.episodeNumber == item.episodeNumber && (it.seasonNumber ?: 1) == (item.seasonNumber ?: 1)
                }
                target?.let { sourcesOf(copy.serverId, it) }
            }.orEmpty()
        }
    }.awaitAll().flatten()
}

private fun titleKey(item: MediaItem) = (if (item.kind == ItemKind.EPISODE) item.seriesName ?: item.name else item.name).trim().lowercase()

private fun EngineBrowser.json(key: String) = store.setting(key)?.let { runCatching { JSONObject(it) }.getOrNull() } ?: JSONObject()

/** This title (for an episode its series) plays from [server]: that server's versions come first next time. */
internal fun EngineBrowser.rememberServer(item: MediaItem, server: String) {
    val all = json(WATCHED_ON)
    val key = titleKey(item)
    if (all.optString(key) == server) return
    all.remove(key)
    while (all.length() >= LAST_SERVERS_KEPT) all.remove(all.keys().next())
    store.setSetting(WATCHED_ON, all.put(key, server).toString())
}

/** A title's versions in the order 设置 → 播放 asks for; [home] is the server being browsed. */
internal fun EngineBrowser.ranked(found: List<PlayerSource>, home: String?): List<PlayerSource> {
    val remembered = found.firstOrNull()?.let { json(WATCHED_ON).optString(titleKey(it.item)) }?.takeIf { id -> found.any { it.serverId == id } }
    val known = found.map { it.serverId }.distinct().associateWith(::latencyOf)
    return PlayerRules.rank(found, home, options.order, options.pinnedServer, remembered) { known[it] }
}

/** How far away the server was when its lines were last measured: the line in use, else the nearest. */
internal fun EngineBrowser.latencyOf(server: String) =
    store.server(server)?.let { r -> r.lines.firstOrNull { it.id == r.activeLineId }?.latencyMs ?: r.lines.mapNotNull { it.latencyMs }.minOrNull() }

internal suspend fun EngineBrowser.setFavorite(o: ServerItem, favorite: Boolean) = on(o.serverId).setFavorite(o.item.id, favorite)

internal suspend fun EngineBrowser.setPlayed(o: ServerItem, played: Boolean) = on(o.serverId).setPlayed(o.item.id, played)

/** The title as a picture, from its server. */
internal suspend fun EngineBrowser.logo(o: ServerItem, width: Int): PlaybackRequest? = open(o.serverId)?.logoRequest(o.item, width.toUInt())

/** The poster (or first backdrop) scaled by the server to about [width] pixels. */
internal suspend fun EngineBrowser.picture(o: ServerItem, width: Int, backdrop: Boolean = false): PlaybackRequest? {
    val account = open(o.serverId) ?: return null
    return if (backdrop) account.backdropRequest(o.item, width.toUInt()) else account.imageRequest(o.item, width.toUInt())
}

// ---- TMDB 和评分 ----

/** With a key of the user's own or the built-in one. */
internal val EngineBrowser.tmdbOn: Boolean get() = tmdbEnabled(tmdbConfig())

internal suspend fun <T> EngineBrowser.tmdb(read: suspend (TmdbClient) -> T): T = TmdbClient(store, identity, tmdbConfig()).use { read(it) }

/** TMDB's page of the title, or null without TMDB. */
internal suspend fun EngineBrowser.tmdbTitle(tv: Boolean, id: Long): TmdbDetail? = if (tmdbOn) tmdb { it.title(tv, id) } else null

internal suspend fun EngineBrowser.tmdbSeason(id: Long, season: Int): List<TmdbEpisode> = if (tmdbOn) tmdb { it.season(id, season) } else emptyList()

internal suspend fun EngineBrowser.person(id: Long): TmdbPersonPage = tmdb { it.person(id) }

internal suspend fun EngineBrowser.ratingsOf(item: MediaItem, series: MediaItem? = null): List<ExternalRating> {
    val kind = when (item.kind) {
        ItemKind.MOVIE -> RatingKind.MOVIE
        ItemKind.SERIES -> RatingKind.SERIES
        ItemKind.EPISODE -> RatingKind.EPISODE
        else -> return emptyList()
    }
    if (listOf(item.imdbId, item.tmdbId, series?.imdbId, series?.tmdbId).all { it == null }) return emptyList()
    val episode = kind == RatingKind.EPISODE
    return rate(RatingQuery(kind, item.imdbId, item.tmdbId?.toLongOrNull(), series?.imdbId, series?.tmdbId?.toLongOrNull(),
        item.seasonNumber.takeIf { episode }, item.episodeNumber.takeIf { episode }))
}

internal suspend fun EngineBrowser.ratingsOf(title: TmdbDetail): List<ExternalRating> =
    rate(RatingQuery(if (title.card.isTv) RatingKind.SERIES else RatingKind.MOVIE, title.imdbId, title.card.id, null, null, null, null))

private suspend fun EngineBrowser.rate(query: RatingQuery): List<ExternalRating> =
    RatingsResolver(store, identity, settings.ratingsConfig()).use { resolver ->
        // One service down does not hide the others.
        resolver.active().flatMap { quietly { resolver.resolve(it, query).data.ratings }.orEmpty() }.distinctBy { it.source }
    }

internal fun ratingLabel(source: RatingSource) = when (source) {
    RatingSource.IMDB -> "IMDb"
    RatingSource.ROTTEN_TOMATOES -> "烂番茄"
    RatingSource.METACRITIC -> "Metacritic"
    RatingSource.TRAKT -> "Trakt"
}

// ---- 下载 ----

/** This version's download on its own server's account, if there is one. */
internal fun EngineBrowser.downloadOf(o: PlayerSource, dir: java.io.File): DownloadEntry? =
    downloads(dir).find(o.serverId, o.item.id, o.accountScope, o.source.id)?.takeIf { it.source.id == o.source.id }

/** Starts, pauses or goes on with the download of one version; says what it did. */
internal suspend fun EngineBrowser.toggleDownload(o: PlayerSource, dir: java.io.File): String {
    requireOwner(o.serverId, o.accountScope)
    val known = downloadOf(o, dir)
    when (known?.state) {
        DownloadState.DOWNLOADING, DownloadState.QUEUED -> {
            downloads(dir).pause(known.id)
            return "已暂停下载"
        }
        DownloadState.PAUSED, DownloadState.FAILED -> {
            resumeDownload(known, dir)
            return "继续下载"
        }
        DownloadState.DONE -> return "已下载，到「下载」页播放或删除"
        null -> Unit
    }
    val account = on(o.serverId)
    val info = account.playbackInfo(o.item.id, true)
    val source = selectedSource(info, o.source.id)
    val request = forPlayback(o.serverId, account.streamRequest(source, info.playSessionId))
    requireOwner(o.serverId, o.accountScope, account)
    downloads(dir).add(o.serverId, o.accountScope, o.item, source, request)
    return "已开始下载，可在「下载」页查看进度"
}

/** Goes on with a stopped download from its own server; it needs a fresh address. */
internal suspend fun EngineBrowser.resumeDownload(entry: DownloadEntry, dir: java.io.File) {
    if (store.server(entry.serverId) == null) throw FormException("服务器已删除，无法继续下载")
    val account = on(entry.serverId)
    requireOwner(entry.serverId, entry.account, account)
    val request = forPlayback(entry.serverId, account.streamRequest(entry.source, null))
    requireOwner(entry.serverId, entry.account, account)
    downloads(dir).resume(entry.id, request)
}

/** Downloads to list, newest first: of the account now used on each server, and what kids mode allows. */
internal fun EngineBrowser.downloadsShown(dir: java.io.File): List<DownloadEntry> {
    val kids = settings.parental().enabled
    val visible = visibleServers().map { it.id }.toSet()
    return downloads(dir).entries().filter { e ->
        if (store.server(e.serverId) == null) !kids else e.serverId in visible && scopeOf(e.serverId) == e.account
    }.sortedByDescending { it.addedMs }
}

// ---- 播放页: danmaku by hand, 片头片尾 marks ----

internal suspend fun EngineBrowser.danmakuFind(target: DanmakuTarget, keyword: String): List<DanmakuAnime> =
    danmakuConfig()?.let { uniffi.viora_engine.danmakuSearch(it, keyword, target.season, target.movie) }.orEmpty()

/** Loads a hand-picked episode and remembers the pick: the season's other episodes follow it. */
internal suspend fun EngineBrowser.danmakuPick(target: DanmakuTarget, anime: DanmakuAnime, episode: DanmakuEpisode, index: Int): DanmakuTrack {
    val config = danmakuConfig() ?: throw FormException("还没有配置弹幕服务器")
    val offset = target.episode?.let { (episode.number ?: (index + 1)) - it } ?: 0
    uniffi.viora_engine.danmakuSetChoice(store, target.key, DanmakuChoice(anime.server, anime.animeId, anime.title, offset, danmakuShift(target)))
    return uniffi.viora_engine.danmakuLoad(config, anime.server, episode.episodeId, "${anime.title} · ${episode.title}")
}

internal fun EngineBrowser.danmakuShift(target: DanmakuTarget): Long = uniffi.viora_engine.danmakuChoice(store, target.key)?.shiftMs ?: 0L

internal fun EngineBrowser.setDanmakuShift(target: DanmakuTarget, ms: Long) = uniffi.viora_engine.danmakuSetChoice(store, target.key,
    uniffi.viora_engine.danmakuChoice(store, target.key)?.copy(shiftMs = ms) ?: DanmakuChoice(null, null, null, 0, ms))

/** One mark per season or movie, on this device like the stable app. */
private fun markKey(o: ServerItem) = o.item.let { i ->
    if (i.kind == ItemKind.EPISODE) "${o.serverId}/${i.seriesId ?: i.id}#s${i.seasonNumber ?: 0}" else "${o.serverId}/${i.id}"
}

internal fun EngineBrowser.mark(o: ServerItem): ManualMark {
    val saved = json(MARKS).optJSONObject(markKey(o)) ?: return ManualMark()
    fun ms(key: String) = if (saved.isNull(key)) null else saved.optLong(key)
    return ManualMark(ms("introStart"), ms("introEnd"), ms("creditsFromEnd"))
}

internal fun EngineBrowser.saveMark(o: ServerItem, mark: ManualMark) {
    val all = json(MARKS)
    if (mark.isEmpty) all.remove(markKey(o)) else all.put(markKey(o), JSONObject()
        .put("introStart", mark.introStartMs ?: JSONObject.NULL).put("introEnd", mark.introEndMs ?: JSONObject.NULL)
        .put("creditsFromEnd", mark.creditsFromEndMs ?: JSONObject.NULL))
    store.setSetting(MARKS, all.toString())
}

internal val EngineBrowser.markCount: Int get() = json(MARKS).length()
internal fun EngineBrowser.clearMarks() = store.setSetting(MARKS, null)
