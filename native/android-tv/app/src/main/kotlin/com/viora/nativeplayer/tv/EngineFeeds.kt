package com.viora.nativeplayer.tv

import android.util.Log
import java.util.concurrent.ConcurrentLinkedQueue
import java.util.concurrent.ConcurrentHashMap
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.Deferred
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.launch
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
import uniffi.viora_engine.ParentalConfig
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
import uniffi.viora_engine.TitleProbe
import uniffi.viora_engine.groupTitles
import uniffi.viora_engine.confirmedCopies
import uniffi.viora_engine.playbackTitleKey
import uniffi.viora_engine.samePlaybackItem
import uniffi.viora_engine.parentalAllowsItem
import uniffi.viora_engine.parentalServerVisible
import uniffi.viora_engine.tmdbEnabled

// One list from every server: 继续观看, 最近入库, 收藏, 观看记录, 搜索, and a title's versions wherever
// they are (lib/data/aggregate). The Windows app has the same in EngineTrialSession.*.cs.

/** Titles from every server; [missed] names the ones that didn't answer. */
internal class ServerFeed(val items: List<ServerItem>, val missed: List<String>)

internal const val SIDE_TIMEOUT_MS = 8_000L
/** Another server's index is refreshed when older than this. */
internal const val SIDE_INDEX_MAX_AGE_MS = 6 * 60 * 60 * 1000L
private const val HISTORY_LIMIT = 60
/** Number of distinct cards in the home row. */
private const val CONTINUE_LIMIT = 40
private const val LATEST_LIMIT = 24
private const val SEARCH_LIMIT = 100
/** What one server is asked for, and how long it may take. */
private const val LIVE_LIMIT = 20
private const val LIVE_TIMEOUT_MS = 5_000L
private const val RENAMED_LIMIT = 10
private const val WATCHED_ON = "local.watched_on.v2"
private const val LAST_SERVERS_KEPT = 500
private const val RECENT = "search.recent.v2."
private const val RECENT_LIMIT = 10

/**
 * Only the caller merges results or touches the page. A slow first request must not hold back
 * later ones. Drain replies already waiting together, with the final batch left to the caller.
 */
private suspend fun <T> List<Deferred<T>>.receiveReplies(
    merge: (T) -> Boolean,
    changed: (suspend () -> Unit)?,
) {
    if (changed == null || size < 2) {
        awaitAll().forEach { merge(it) }
        return
    }
    val ready = Channel<Deferred<T>>(size)
    for (request in this) request.invokeOnCompletion { ready.trySend(request) }
    var left = size
    while (left > 0) {
        var reply = ready.receive()
        var dirty = false
        while (true) {
            if (merge(reply.await())) dirty = true
            left--
            reply = ready.tryReceive().getOrNull() ?: break
        }
        currentCoroutineContext().ensureActive()
        if (dirty && left > 0) changed()
    }
}

private class ServerReply(
    val id: String, val account: ServerAccount?, val items: List<MediaItem>?, val failure: EngineException? = null,
)

private suspend fun EngineBrowser.everywhere(
    read: suspend (String, ServerAccount) -> List<MediaItem>, partial: (suspend (ServerFeed) -> Unit)? = null,
): ServerFeed = coroutineScope {
    val records = withContext(Dispatchers.IO) { visibleServers() }
    val replies = mutableMapOf<String, ServerReply>()
    // Keep configured order for ties. An account can be removed while waiting on another one.
    fun feed(): ServerFeed {
        val items = mutableListOf<ServerItem>()
        val missed = mutableListOf<String>()
        for (record in records) {
            val reply = replies[record.id] ?: continue
            if (reply.items == null || reply.account !== accountOf(record.id)) missed += nameOf(record)
            else reply.items.mapTo(items) { ServerItem(record.id, it) }
        }
        return ServerFeed(items, missed)
    }
    val asked = records.map { record ->
        async(Dispatchers.IO) {
            val account = quietly { signedIn(record.id) }
            try {
                val items = account?.let { withTimeoutOrNull(SIDE_TIMEOUT_MS * 2) { read(record.id, it) } }
                if (account != null) {
                    if (items != null) reached(record.id, "read") else unreached(record.id, EngineException.Timeout("read"), "read")
                }
                ServerReply(record.id, account, items)
            } catch (_: EngineException.Unsupported) {
                ServerReply(record.id, account, emptyList()) // Plex has no favorites
            } catch (e: EngineException) {
                unreached(record.id, e, "read")
                ServerReply(record.id, account, null, e)
            }
        }
    }
    asked.receiveReplies({ reply ->
        replies[reply.id] = reply
        !reply.items.isNullOrEmpty()
    }, partial?.let { show -> {
        val next = feed()
        if (next.items.isNotEmpty()) show(next)
    } })
    val result = feed()
    if (result.missed.size == records.size) replies.values.firstNotNullOfOrNull { it.failure }?.let { throw it }
    result
}

/** When a title was last watched: what its server says, else this device's own note. 0 when unknown. */
internal fun EngineBrowser.lastPlayedOf(o: ServerItem): Long = o.item.userData?.lastPlayedMs ?: store.lastPlayed(scopeOf(o.serverId), o.item.id) ?: 0L

private suspend fun EngineBrowser.readHistory(id: String, account: ServerAccount): List<MediaItem> = withContext(Dispatchers.IO) {
    val scope = scopeOf(id)
    val entries = account.watchHistory(HISTORY_LIMIT)
    requireOwner(id, scope, account)
    // A resume list can lag a stop or an interrupted play. Use the same account-scoped
    // Rust decision as Play, including backwards seeks and newer remote completions.
    entries.map { item -> withLocalPlay(scope, item) }
}

internal fun EngineBrowser.withLocalPlay(scope: String, item: MediaItem): MediaItem =
    store.localPlay(scope, item.id, item.userData)?.let { item.copy(userData = it) } ?: item

private suspend fun EngineBrowser.newest(feed: ServerFeed): List<ServerItem> = withContext(Dispatchers.IO) {
    // Resolving a scope reads the server record and may open the credential store.
    // Resolve it once per server in this sort, only for entries without a remote time.
    val scopes = mutableMapOf<String, String>()
    feed.items.map { item ->
        val time = item.item.userData?.lastPlayedMs ?: store.lastPlayed(
            scopes.getOrPut(item.serverId) { scopeOf(item.serverId) }, item.item.id,
        ) ?: 0L
        item to time
    }.sortedByDescending { it.second }.map { it.first }
}

/** 继续观看: what was begun and what was finished on any server, newest first, one card a series. */
internal suspend fun EngineBrowser.continueWatching(
    unavailable: (List<String>) -> Unit = {}, partial: (suspend (List<ServerItem>) -> Unit)? = null,
): List<ServerItem> {
    suspend fun sort(feed: ServerFeed) = PlayerRules.oncePerTitle(newest(feed), CONTINUE_LIMIT)
    val feed = everywhere(::readHistory, partial?.let { show -> { show(sort(it)) } })
    if (feed.missed.isNotEmpty()) unavailable(feed.missed)
    return sort(feed)
}

// Bind every saved account, including temporarily hidden servers. Only visible servers are
// contacted or included in ranked queries. A slow login must not hold up another server's sync.
private suspend fun EngineBrowser.bindIndexes() = withContext(Dispatchers.IO) {
    val readable = mutableMapOf<String, String>()
    store.bindIndexAccounts(indexScopes(readable))
    readable
}

// A server that stopped answering is skipped until a background check finds it again.
// A sign-in that outlasts the wait goes on; pages stop waiting for it meanwhile.
private suspend fun EngineBrowser.signedIn(id: String, retryOffline: Boolean = false): ServerAccount? {
    accountOf(id)?.let { return it }
    if (!retryOffline && unreachable(id)) return null
    val opened = withTimeoutOrNull(SIDE_TIMEOUT_MS) { listOf(open(id)) }
    if (opened == null) unreached(id, EngineException.Timeout("sign-in"), "signIn")
    return opened?.single()
}

private enum class IndexState { CURRENT, UPDATED, MISSED }

// Decide which indexes can be reused before publishing local rows. Another page
// can complete a sync while the caller is rendering that first snapshot.
private suspend fun EngineBrowser.freshIndexes(ids: Collection<String>, bound: Map<String, String>) = withContext(Dispatchers.IO) {
    val now = System.currentTimeMillis()
    ids.mapNotNull { id ->
        val scope = bound[id] ?: return@mapNotNull null
        val at = store.indexSyncedAt(id) ?: return@mapNotNull null
        if (id in indexed || now - at in 0 until SIDE_INDEX_MAX_AGE_MS) id to scope else null
    }.toMap()
}

private suspend fun EngineBrowser.refreshIndex(id: String, freshScope: String?, account: ServerAccount?): IndexState {
    if (account == null || account !== accountOf(id)) return IndexState.MISSED
    if (freshScope != null && freshScope == scopeOf(id)) return IndexState.CURRENT
    val done = withTimeoutOrNull(SIDE_TIMEOUT_MS * 4) { quietly { ensureIndex(id) } != null }
    // A failed refresh can still serve an earlier complete index for this account.
    if (done == true) return IndexState.UPDATED
    return if (account === accountOf(id) && store.indexSyncedAt(id) != null) IndexState.CURRENT else IndexState.MISSED
}

/** Recently added from the visible local indexes, then from each completed refresh. */
internal suspend fun EngineBrowser.recentlyAdded(
    unavailable: (List<String>) -> Unit = {}, partial: suspend (List<ServerItem>) -> Unit,
): List<ServerItem> = coroutineScope {
    val bound = bindIndexes()
    val servers = visibleServers().filter { it.indexEnabled }
    val ids = servers.map { it.id }
    val fresh = freshIndexes(ids, bound)
    suspend fun read(owners: Map<String, String>) = withContext(Dispatchers.IO) {
        store.indexLatestFor(LATEST_LIMIT.toUInt(), ids.filter { it in owners }).mapNotNull { it.copies.firstOrNull() }
    }
    var owners = bound
    var shown = read(owners)
    if (shown.isNotEmpty()) partial(shown)
    val missed = mutableListOf<String>()
    val asked = servers.map { server -> async(Dispatchers.IO) {
        server to refreshIndex(server.id, fresh[server.id], signedIn(server.id))
    } }
    var changed = false
    asked.receiveReplies({ (server, state) ->
        if (state == IndexState.MISSED) missed += nameOf(server)
        if (state == IndexState.UPDATED) changed = true
        changed
    }) {
        owners = bindIndexes()
        val next = read(owners)
        changed = false
        if (next != shown) {
            shown = next
            partial(next)
        }
    }
    val current = bindIndexes()
    if (missed.isNotEmpty()) unavailable(missed)
    if (changed || current != owners) read(current) else shown
}

/** Movies and series marked as favorites anywhere; the same title on several servers is one. */
internal suspend fun EngineBrowser.favorites(partial: (suspend (List<AggregatedTitle>) -> Unit)? = null): Pair<List<AggregatedTitle>, List<String>> {
    suspend fun group(feed: ServerFeed) = withContext(Dispatchers.Default) { groupTitles(feed.items) }
    val feed = everywhere({ _, account -> account.favorites() }, partial?.let { show -> { show(group(it)) } })
    return group(feed) to feed.missed
}

internal class History(val resume: List<ServerItem>, val played: List<ServerItem>, val missed: List<String>)

/** 没看完的 and 看完的, newest first on each side, one entry per series. */
internal suspend fun EngineBrowser.history(partial: (suspend (History) -> Unit)? = null): History {
    suspend fun sort(feed: ServerFeed): History = withContext(Dispatchers.Default) {
        val (going, done) = newest(feed).partition { it.item.userData?.let { d -> !d.played && d.positionMs > 0 } == true }
        History(PlayerRules.oncePerTitle(going), PlayerRules.oncePerTitle(done), feed.missed)
    }
    return sort(everywhere(::readHistory, partial?.let { show -> { show(sort(it)) } }))
}

private sealed interface SearchReply {
    class Live(val server: ServerRecord, val account: ServerAccount?, val items: List<ServerItem>?) : SearchReply
    class Aliases(val items: List<ServerItem>) : SearchReply
    class Index(val server: ServerRecord, val state: IndexState) : SearchReply
}

/** Local results first, then other names and live copies, always in configured server order. */
internal suspend fun EngineBrowser.search(query: String, partial: (suspend (List<AggregatedTitle>) -> Unit)? = null): Pair<List<AggregatedTitle>, List<String>> = coroutineScope {
    val available = visibleServers()
    if (available.isEmpty()) throw FormException("还没有登录媒体服务器，到「资源库」添加一台")
    val servers = available.filterNot { local("search_excluded.${it.id}") }
    if (servers.isEmpty()) throw FormException("没有参与全局搜索的服务器，请在媒体服务器设置中开启")
    val visible = servers.filter { it.indexEnabled }.map { it.id }
    // Check the owner before the first indexed result, even when a server is unreachable.
    // A single character never starts a login, sync, TMDB lookup or live search.
    val bound = bindIndexes()
    var readable = bound
    suspend fun indexed() = withContext(Dispatchers.IO) {
        store.searchIndexFor(query, SEARCH_LIMIT.toUInt(), visible.filter { it in readable })
    }
    if (query.trim().let { it.codePointCount(0, it.length) } < 2) return@coroutineScope indexed() to emptyList()

    val fresh = freshIndexes(visible, bound)
    var local = if (partial == null) emptyList() else indexed()
    var refreshLocal = partial == null
    val owners = servers.associate { it.id to accountOf(it.id) }
    val live = mutableMapOf<String, SearchReply.Live>()
    var renamed = emptyList<ServerItem>()
    val silent = mutableSetOf<String>()
    fun all(): List<AggregatedTitle> {
        // A removed or switched account must also disappear from earlier index and alias hits.
        val stale = servers.mapNotNullTo(mutableSetOf()) { server ->
            val owner = owners[server.id] ?: live[server.id]?.account
            server.id.takeIf { owner != null && owner !== accountOf(it) }
        }
        val remote = servers.flatMap { live[it.id]?.items.orEmpty() }
        if (remote.isEmpty() && renamed.isEmpty() && stale.isEmpty()) return local
        val items = local.flatMap { it.copies } + renamed.filter { it.serverId in readable } + remote
        return groupTitles(if (stale.isEmpty()) items else items.filterNot { it.serverId in stale })
    }
    var shown = local
    if (shown.isNotEmpty()) partial?.invoke(shown)
    val asked = buildList<Deferred<SearchReply>> {
        for (record in servers) {
            val login = async { signedIn(record.id) }
            add(async {
                val account = login.await()
                val items = account?.let {
                    withTimeoutOrNull(LIVE_TIMEOUT_MS) { quietly { it.search(query, LIVE_LIMIT) } }
                }
                SearchReply.Live(record, account, items?.map { ServerItem(record.id, it) })
            })
            if (record.indexEnabled) add(async(Dispatchers.IO) {
                SearchReply.Index(record, refreshIndex(record.id, fresh[record.id], login.await()))
            })
        }
        // Aliases can only resolve into a readable index or one about to sign in.
        if (tmdbOn && visible.any { it in bound || hasPassword(it) }) add(async {
            val cards = withTimeoutOrNull(LIVE_TIMEOUT_MS) { quietly { tmdb { it.search(query) } } }.orEmpty()
            val items = withContext(Dispatchers.IO) {
                cards.take(RENAMED_LIMIT).flatMap { store.indexByTmdb(if (it.isTv) ItemKind.SERIES else ItemKind.MOVIE, it.id.toString(), null) }.filter { it.serverId in visible }
            }
            SearchReply.Aliases(items)
        })
    }
    asked.receiveReplies({ reply ->
        when (reply) {
            is SearchReply.Live -> {
                if (reply.items == null) silent += nameOf(reply.server)
                live[reply.server.id] = reply
                !reply.items.isNullOrEmpty()
            }
            is SearchReply.Aliases -> {
                renamed = reply.items
                renamed.isNotEmpty()
            }
            is SearchReply.Index -> {
                if (reply.state == IndexState.MISSED) silent += nameOf(reply.server)
                if (reply.state == IndexState.UPDATED) refreshLocal = true
                refreshLocal && shown.isEmpty()
            }
        }
    }, partial?.let { show -> {
        // Do not scan the whole catalog for every server. A cold start needs a first
        // result, then the final snapshot picks up any additional changes.
        if (refreshLocal && shown.isEmpty()) {
            readable = bindIndexes()
            local = indexed()
            refreshLocal = false
        }
        val next = all()
        if (shown != next) {
            shown = next
            show(next)
        }
    } })
    val current = bindIndexes()
    if (refreshLocal || current != readable) {
        readable = current
        local = indexed()
    }
    all() to servers.map(::nameOf).filter { it in silent }.distinct()
}

// ---- 最近搜索 ----

// Never import unscoped legacy history into another login or kids profile.
private fun EngineBrowser.recentKey(): String {
    val profiles = visibleServers().filterNot { local("search_excluded.${it.id}") }.map {
        scopeOf(it.copy(userId = null))
    }.sorted()
    val kids = settings.parental()
    val scope = "${kids.enabled}-${kids.maxAge}-${kids.blockUnrated}/" + profiles.joinToString("/")
    val digest = java.security.MessageDigest.getInstance("SHA-256").digest(scope.toByteArray())
    return RECENT + digest.joinToString("") { "%02x".format(it) }
}

internal fun EngineBrowser.recentSearches(): List<String> = recentSearches(recentKey())

private fun EngineBrowser.recentSearches(key: String): List<String> {
    val raw = store.setting(key) ?: return emptyList()
    return try {
        val array = JSONArray(raw)
        (0 until array.length()).mapNotNull { array.opt(it) as? String }.filter(String::isNotBlank).take(RECENT_LIMIT)
    } catch (_: org.json.JSONException) { emptyList() }
}

internal fun EngineBrowser.rememberSearch(query: String) {
    val key = recentKey()
    store.setSetting(key, JSONArray((listOf(query) + recentSearches(key).filterNot { it.equals(query, true) }).take(RECENT_LIMIT)).toString())
}

internal fun EngineBrowser.forgetSearches(query: String? = null) {
    val key = recentKey()
    store.setSetting(key, query?.let { JSONArray(recentSearches(key) - it).toString() })
}

// ---- 详情: the same title on every server ----

private fun detailProbe(home: ServerItem?, series: Boolean, tmdbId: String?, imdbId: String?, card: TmdbCard?): TitleProbe {
    val title = home?.item
    return TitleProbe(if (series) ItemKind.SERIES else ItemKind.MOVIE, card?.title ?: title?.name.orEmpty(),
        card?.originalTitle ?: title?.originalTitle, card?.year ?: title?.year, tmdbId ?: title?.tmdbId,
        imdbId ?: title?.imdbId, title?.tvdbId)
}

private suspend fun EngineBrowser.detailCopies(
    home: ServerItem?, probe: TitleProbe, owners: Map<String, String>, live: Map<String, SearchReply.Live>,
) = withContext(Dispatchers.IO) {
    val visible = visibleServers().associateBy { it.id }
    val local = store.indexCopies(probe).filter {
        visible[it.serverId]?.let { s -> s.aggregate && s.indexEnabled && owners[s.id] == scopeOf(s) } == true
    }
    val remote = visible.values.filter { it.aggregate }.flatMap { server ->
        live[server.id]?.takeIf { it.account === accountOf(server.id) }?.items.orEmpty()
    }
    (listOfNotNull(home?.takeIf { it.serverId in visible }) + confirmedCopies(probe, local + remote)).distinctBy { it.serverId to it.item.id }
}

internal suspend fun EngineBrowser.localCopiesOf(home: ServerItem?, series: Boolean, card: TmdbCard?) =
    detailCopies(home, detailProbe(home, series, card?.id?.toString(), null, card), bindIndexes(), emptyMap())

/** Publish bound indexes first. Only aggregation controls live lookup, even without a local index. */
internal suspend fun EngineBrowser.copiesOf(
    home: ServerItem?, series: Boolean, tmdbId: String?, imdbId: String?, card: TmdbCard? = null,
    playback: Boolean = false, only: Set<String>? = null, missed: (String) -> Unit = {},
    retryOffline: Boolean = false,
    partial: (suspend (List<ServerItem>) -> Unit)? = null,
): List<ServerItem> = coroutineScope {
    val probe = detailProbe(home, series, tmdbId, imdbId, card)
    val servers = visibleServers().filter { it.aggregate && (only == null || it.id in only) }
    val bound = bindIndexes()
    val live = mutableMapOf<String, SearchReply.Live>()
    suspend fun read(owners: Map<String, String>) = detailCopies(home, probe, owners, live)
    var shown = read(bound)
    if (shown.isNotEmpty()) partial?.invoke(shown)
    // Avoid a full inventory during playback when an index or live search already found the title.
    val known = shown.mapTo(hashSetOf()) { it.serverId }
    val fresh = freshIndexes(servers.filter { it.indexEnabled }.map { it.id }, bound)
    val asked = buildList<Deferred<SearchReply>> {
        for (server in servers) {
            if (playback && server.id == home?.serverId) continue
            val login = async { quietly { signedIn(server.id, retryOffline && only?.contains(server.id) == true) } }
            if (server.id != home?.serverId && (probe.name.isNotBlank() || !probe.originalTitle.isNullOrBlank())) add(async {
                val account = login.await()
                val items = account?.let { quietly { it.searchCopies(probe) } }
                if (playback && server.indexEnabled && server.id !in known && items?.isEmpty() == true) {
                    val indexed = quietly { refreshIndex(server.id, fresh[server.id], account) }
                    if (indexed == null || indexed == IndexState.MISSED) missed(server.id)
                }
                SearchReply.Live(server, account, items?.map { ServerItem(server.id, it) })
            })
            if (!playback && server.indexEnabled) add(async(Dispatchers.IO) {
                SearchReply.Index(server, quietly { refreshIndex(server.id, fresh[server.id], login.await()) } ?: IndexState.MISSED)
            })
        }
    }
    asked.receiveReplies({ reply ->
        when (reply) {
            is SearchReply.Live -> {
                if (reply.items == null) missed(reply.server.id)
                live[reply.server.id] = reply
                playback || !reply.items.isNullOrEmpty()
            }
            is SearchReply.Index -> reply.state == IndexState.UPDATED
            is SearchReply.Aliases -> false
        }
    }, partial?.let { show -> {
        val next = read(bindIndexes())
        if (shown != next) { shown = next; show(next) }
    } })
    read(bindIndexes())
}

internal suspend fun EngineBrowser.episodesOf(series: ServerItem): List<MediaItem> {
    val server = series.serverId
    val owner = scopeOf(server)
    val local = withContext(Dispatchers.IO) { store.downloadedEpisodes(server, owner, series.item.id) }
    suspend fun read(): List<MediaItem> {
        val account = on(server)
        val scope = scopeOf(server)
        val rows = account.episodes(series.item.id, null)
        requireOwner(server, scope, account)
        return rows.filter { it.kind == ItemKind.EPISODE && (it.seriesId.isNullOrBlank() || it.seriesId == series.item.id) }
    }
    if (local.isEmpty()) return read()
    val remote = quietly { withTimeoutOrNull(3_000) { read() } }
    if (!allowsDownload(server, owner, local.first())) return emptyList()
    return remote?.takeIf { it.isNotEmpty() } ?: local
}

internal suspend fun EngineBrowser.item(server: String, id: String): MediaItem = on(server).item(id)

/** The versions of one movie or episode on its server. */
internal suspend fun EngineBrowser.sourcesOf(server: String, item: MediaItem): List<PlayerSource> {
    val record = store.server(server) ?: return emptyList()
    val account = on(server)
    val scope = scopeOf(server)
    val info = playbackInfoCache()?.sources(server, scope, item.id, account) {
        requireOwner(server, scope, account)
        account.playbackInfo(item.id, true)
    } ?: account.playbackInfo(item.id, true)
    requireOwner(server, scope, account)
    return info.sources.map { PlayerSource(server, nameOf(record), record.kind, item, it, scope) }
}

/** Discover the parent before matching an episode. Never compare an episode ID with a series ID. */
private suspend fun EngineBrowser.playbackPeers(
    home: ServerItem, missed: (String) -> Unit, only: Set<String>? = null,
    knownParent: MediaItem? = null, rememberParent: (MediaItem) -> Unit = {}, retryOffline: Boolean = false, visit: (ServerItem) -> Unit,
) {
    val episode = home.item.kind == ItemKind.EPISODE
    val title = if (!episode) home.item else {
        val seriesId = home.item.seriesId?.takeIf { it.isNotBlank() } ?: return
        val indexed = knownParent?.takeIf { it.id == seriesId } ?: if (bindIndexes()[home.serverId] == scopeOf(home.serverId))
            store.indexItem(home.serverId, seriesId) else null
        indexed ?: quietly { on(home.serverId).item(seriesId) } ?: return missed(home.serverId)
    }
    if (episode && title.id != home.item.seriesId) return missed(home.serverId)
    if (title.kind != (if (episode) ItemKind.SERIES else ItemKind.MOVIE)) return
    if (episode) rememberParent(title)
    if (title.tmdbId.isNullOrBlank() && title.imdbId.isNullOrBlank() && title.tvdbId.isNullOrBlank()) return
    val seen = mutableSetOf(home.serverId to title.id)
    fun add(all: List<ServerItem>) {
        for (copy in all) if (seen.add(copy.serverId to copy.item.id) && samePlaybackItem(title, copy.item, false)) visit(copy)
    }
    add(copiesOf(ServerItem(home.serverId, title), episode, title.tmdbId, title.imdbId, playback = true,
        only = only, missed = missed, retryOffline = retryOffline, partial = { add(it) }))
}

/** One failed server or an expired budget must not discard another server's usable replies. */
internal suspend fun EngineBrowser.sourcesEverywhere(
    home: ServerItem, budgetMs: Long = SIDE_TIMEOUT_MS * 2, only: Set<String>? = null, expectedOwner: String? = null,
    missed: (Set<String>) -> Unit = {}, partial: suspend (List<PlayerSource>) -> Unit = {},
): List<PlayerSource> = withContext(Dispatchers.IO) {
    require(budgetMs > 0) { "获取播放资源的等待时间必须大于 0 毫秒" }
    val servers = visibleServers()
    if (servers.none { it.id == home.serverId }) return@withContext emptyList()
    val owner = scopeOf(home.serverId)
    if (expectedOwner != null && expectedOwner != owner) throw FormException("服务器账号已切换，请重新选择影片")
    val started = System.nanoTime()
    val replies = ConcurrentLinkedQueue<PlayerSource>()
    val errors = ConcurrentLinkedQueue<Exception>()
    val failed = ConcurrentLinkedQueue<String>()
    val completed = java.util.concurrent.ConcurrentHashMap.newKeySet<String>()
    fun current(): List<PlayerSource> {
        val owners = visibleServers().filter { it.id == home.serverId || it.aggregate }.associate { it.id to scopeOf(it) }
        if (owners[home.serverId] != owner) return emptyList()
        return replies.filter { accountOf(it.serverId) != null && owners[it.serverId] == it.accountScope }.distinctBy { it.version }.sortedBy { it.serverId != home.serverId }
    }
    suspend fun fetch(copy: ServerItem) {
        val id = copy.serverId
        if (only != null && id !in only) return
        // Another server that stopped answering is skipped until a background check finds it.
        if (copy !== home && unreachable(id)) return
        try {
            val sources = withTimeoutOrNull(SIDE_TIMEOUT_MS) {
                val account = on(id)
                val scope = scopeOf(id)
                val targets = if (copy === home || home.item.kind != ItemKind.EPISODE) listOf(copy.item)
                    else episodesOf(copy).filter {
                        (it.seriesId.isNullOrBlank() || it.seriesId == copy.item.id) && samePlaybackItem(home.item, it, true)
                    }
                requireOwner(id, scope, account)
                targets.flatMap { sourcesOf(id, it) }.also { requireOwner(id, scope, account) }
            } ?: throw EngineException.Timeout("获取播放资源超时")
            completed += id
            reached(id, "sources")
            if (sources.isNotEmpty()) {
                replies.addAll(sources)
                partial(current())
            }
        } catch (cancelled: CancellationException) {
            throw cancelled
        } catch (failure: Exception) {
            AppLog.write("operation=playback_sources outcome=failed primary=${copy === home} errorCode=${failure.javaClass.simpleName}")
            unreached(id, failure, "sources")
            errors.add(failure)
            failed.add(id)
        }
    }
    val complete = withTimeoutOrNull(budgetMs) {
        launch { fetch(home) }
        playbackPeers(home, { if (only == null || it in only) failed.add(it) }, only) { copy -> launch { fetch(copy) } }
    } != null
    val found = current()
    if (!complete) {
        AppLog.write("operation=playback_sources outcome=timeout received=${found.size}")
        failed.addAll(servers.filter { it.id !in completed && (it.id == home.serverId || it.aggregate) && (only == null || it.id in only) }.map { it.id })
        errors.add(EngineException.Timeout("获取播放资源超时"))
    }
    val failures = failed.toSet()
    val outcome = when {
        !complete -> "timeout"
        failures.isNotEmpty() -> if (found.isEmpty()) "failed" else "partial"
        found.isEmpty() -> "empty"
        else -> "ok"
    }
    AppLog.write("operation=playback_sources outcome=$outcome received=${found.size} failed=${failures.size} elapsedMs=${(System.nanoTime() - started) / 1_000_000}")
    missed(failures)
    if (found.isEmpty()) errors.peek()?.let { throw it }
    found
}

/** A slow peer must not make the player wait once a compatible version is available. */
internal suspend fun EngineBrowser.fallbackSource(
    o: PlayerSource, tried: Set<PlayerSource.Version>, at: Long, budgetMs: Long,
): PlayerSource? = coroutineScope {
    val ready = CompletableDeferred<PlayerSource?>()
    val lookup = launch(Dispatchers.IO) {
        fun pick(batch: List<PlayerSource>) = ranked(batch, o.serverId).firstOrNull {
            it.version !in tried && uniffi.viora_engine.compatibleResume(at, o.resumeRuntimeMs, it.resumeRuntimeMs)
        }
        try {
            val remaining = quietly {
                sourcesEverywhere(ServerItem(o.serverId, o.item), budgetMs, expectedOwner = o.accountScope) { batch -> pick(batch)?.let(ready::complete) }
            }
            ready.complete(remaining?.let(::pick))
        } finally {
            ready.complete(null)
        }
    }
    try { ready.await() } finally { lookup.cancel() }
}

/**
 * This server's own episodes only, as the stable app used them: enough to know the next
 * episode in the same season without waiting for every other library. Never complete, so
 * it cannot bridge seasons on its own.
 */
internal suspend fun EngineBrowser.ownEpisodeSlots(o: PlayerSource): List<EpisodeSlot> = withContext(Dispatchers.IO) {
    val seriesId = o.item.seriesId ?: throw FormException("服务器没有说这一集属于哪部剧")
    val account = on(o.serverId)
    requireOwner(o.serverId, o.accountScope, account)
    val refs = account.episodes(seriesId, null).also { requireOwner(o.serverId, o.accountScope, account) }.mapNotNull {
        if (it.kind != ItemKind.EPISODE || !it.seriesId.isNullOrBlank() && it.seriesId != seriesId) null
        else EpisodeRef(o.serverId, o.accountScope, it.copy(seriesId = seriesId))
    }
    episodeSlots(o, refs, complete = false)
}

/** Include the current server even when the parent metadata is unavailable or aggregation is off. */
internal suspend fun EngineBrowser.episodeQueue(
    o: PlayerSource, retry: EpisodeBatch? = null, budgetMs: Long = SIDE_TIMEOUT_MS, manualRetry: Boolean = false,
): EpisodeBatch = withContext(Dispatchers.IO) {
    val seriesId = o.item.seriesId ?: throw FormException("服务器没有说这一集属于哪部剧")
    requireOwner(o.serverId, o.accountScope)
    val found = ConcurrentLinkedQueue<List<EpisodeRef>>()
    val missed = ConcurrentHashMap<String, String>()
    val completed = ConcurrentHashMap.newKeySet<String>()
    val previous = retry?.takeIf { batch -> batch.origin?.let {
        it.server == o.serverId && it.scope == o.accountScope && it.item.seriesId == seriesId
    } == true }
    val only = previous?.failures?.keys
    val home = ServerItem(o.serverId, o.item)
    val requested = visibleServers().filter { (it.id == o.serverId || it.aggregate) && (only == null || it.id in only) }.map { it.id }
    // An explicit retry may contact failed peers once. Autoplay still observes
    // the cooldown, even if a previously opened account remains in memory.
    val force = manualRetry && only != null
    val eligible = requested.filterTo(mutableSetOf()) { id ->
        if (force || id == o.serverId || !unreachable(id)) true
        else { missed[id] = "离线"; false }
    }
    var parentItem = previous?.parent
    suspend fun load(id: String, parent: String) {
        try {
            val account = on(id)
            val scope = scopeOf(id)
            if (id == o.serverId) requireOwner(id, o.accountScope, account)
            val items = account.episodes(parent, null).also { requireOwner(id, scope, account) }.mapNotNull {
                if (it.kind != ItemKind.EPISODE || !it.seriesId.isNullOrBlank() && it.seriesId != parent) null
                else EpisodeRef(id, scope, it.copy(seriesId = parent))
            }
            found.add(items)
            completed.add(id)
            if (force) reached(id, "episodeRetry")
            if (id == o.serverId && parent == seriesId && items.none { it.matches(o) }) missed[id] = "缺少当前集"
        } catch (cancelled: CancellationException) {
            missed[id] = "超时"
            throw cancelled
        } catch (failure: Exception) {
            missed[id] = if (failure is EngineException.Timeout) "超时" else "请求失败"
            AppLog.write("operation=episode_queue stage=episodes outcome=failed errorCode=${failure.javaClass.simpleName}")
        }
    }
    val complete = withTimeoutOrNull(budgetMs) {
        if (o.serverId in eligible) launch { load(o.serverId, seriesId) }
        if (eligible.any { it != o.serverId }) playbackPeers(home, { id ->
            if (id == o.serverId) eligible.filter { it != id }.forEach { missed[it] = "剧集信息未就绪" }
            else if (id in eligible) missed[id] = "查询失败"
        }, eligible, parentItem, { parentItem = it }, retryOffline = force) { copy ->
            if (copy.serverId in eligible) launch { load(copy.serverId, copy.item.id) }
        }
    } != null
    requireOwner(o.serverId, o.accountScope)
    if (!complete) for (id in requested) if (id !in completed) missed.putIfAbsent(id, "超时")
    val owners = visibleServers().filter { it.id == o.serverId || it.aggregate }.associate { it.id to scopeOf(it) }
    val failures = missed.filterKeys { it in owners }
    val prior = previous?.entries.orEmpty().filter { it.server !in requested || it.server in failures && it.server !in completed }
    val candidates = (prior + found.flatten()).filter { owners[it.server] == it.scope }
    if (failures.isNotEmpty()) AppLog.write("operation=episode_queue outcome=partial missed=${failures.size} retry=${retry != null}")
    val slots = episodeSlots(o, candidates, complete && failures.isEmpty())
    if (failures.isEmpty()) EpisodeBatch(slots)
    else EpisodeBatch(slots, failures, candidates, parentItem, EpisodeRef(o.serverId, o.accountScope, o.item))
}

private fun titleKey(item: MediaItem, scope: String): String? {
    val key = playbackTitleKey(item).takeIf { it.isNotBlank() } ?: return null
    return if (item.kind == ItemKind.EPISODE) "$scope/$key" else key
}

private fun EngineBrowser.json(key: String) = store.setting(key)?.let { runCatching { JSONObject(it) }.getOrNull() } ?: JSONObject()

/** This title (for an episode its series) plays from [server]: that server's versions come first next time. */
internal fun EngineBrowser.rememberServer(item: MediaItem, server: String) {
    val all = json(WATCHED_ON)
    val scope = scopeOf(server).takeIf { it.isNotEmpty() } ?: return
    val key = titleKey(item, scope) ?: return
    if (all.optString(key) == scope) return
    all.remove(key)
    while (all.length() >= LAST_SERVERS_KEPT) all.remove(all.keys().next())
    store.setSetting(WATCHED_ON, all.put(key, scope).toString())
}

/** A title's versions in the order 设置 → 播放 asks for; [home] is the server being browsed. */
internal fun EngineBrowser.ranked(found: List<PlayerSource>, home: String?, reason: (String) -> Unit = {}): List<PlayerSource> {
    if (found.size <= 1) {
        reason(if (found.isEmpty()) "" else "唯一版本")
        return found.toList()
    }
    val order = options.order
    val known = found.map { it.serverId }.distinct().associateWith { lineCost(it, order == SourceOrder.SPEED) }
    // Translated names can differ. Conflicting memories fall back to policy.
    val saved = json(WATCHED_ON)
    val remembered = if (saved.length() == 0) null else found.asSequence()
        .distinctBy { it.accountScope to it.item.id }
        .filter { titleKey(it.item, it.accountScope)?.let(saved::opt) == it.accountScope }
        .map { it.serverId }.distinct().singleOrNull()
    val pin = options.pinnedServer
    val ranked = PlayerRules.rank(found, home, order, pin, remembered) { known[it] }
    val best = ranked.first()
    reason(when {
        order == SourceOrder.SERVER && best.serverId == pin -> "指定服务器"
        best.serverId == remembered -> "上次选择"
        order == SourceOrder.QUALITY && best.serverId == home -> "当前服务器 · 画质优先"
        order == SourceOrder.SERVER -> "指定服务器不可用 · 按画质"
        order == SourceOrder.SPEED -> if (known[best.serverId] == null) "线路未测速 · 按画质" else "线路表现"
        order == SourceOrder.BITRATE && (best.source.bitrate ?: 0L) > 0L -> "高码率"
        order == SourceOrder.HDR && PlayerRules.range(best.source) != "SDR" -> PlayerRules.range(best.source)
        order == SourceOrder.SUBTITLE && PlayerRules.preferredSubtitle(best.source, false) -> "中文字幕"
        order == SourceOrder.BILINGUAL && PlayerRules.preferredSubtitle(best.source, true) -> "双语字幕"
        else -> "综合画质"
    })
    return ranked
}

/** Keep observed stalls separate from the displayed ping. An unmeasured fixed route never borrows a backup's RTT. */
internal data class LineSample(val lineId: String, val at: Long, val startupMs: Int, val stalls: Int) {
    fun fresh(line: String, now: Long) = lineId == line && now - at in 0..600_000L
}

internal fun EngineBrowser.sampleLine(server: String, lineId: String, startupMs: Long?) {
    val now = System.nanoTime() / 1_000_000
    val old = lineSamples[server]?.takeIf { it.fresh(lineId, now) }
    val stalls = old?.stalls ?: 0
    lineSamples[server] = LineSample(lineId, now, startupMs?.coerceIn(0, 30_000)?.toInt() ?: old?.startupMs ?: 0,
        if (startupMs == null) minOf(5, stalls + 1) else stalls / 2)
}

private fun EngineBrowser.lineCost(server: String, recent: Boolean): Int? {
    val line = store.server(server)?.let { uniffi.viora_engine.bestLine(it) } ?: return null
    val sample = lineSamples[server]?.takeIf { recent && it.fresh(line.id, System.nanoTime() / 1_000_000) }
        ?: return line.latencyMs
    val cost = (line.latencyMs ?: sample.startupMs).toLong() + maxOf(0, sample.startupMs - 1_000) / 4 + sample.stalls * 500L
    return cost.coerceAtMost(Int.MAX_VALUE.toLong()).toInt()
}

internal fun EngineBrowser.latencyOf(server: String) = lineCost(server, false)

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
internal suspend fun EngineBrowser.toggleDownload(o: PlayerSource, dir: java.io.File, selection: uniffi.viora_engine.DownloadSelection? = null): String {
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
    val entry = downloads(dir).add(o.serverId, o.accountScope, o.item, source, request)
    if (selection != null) try {
        saveAttachments(entry, dir, selection, o.source, source)
    } catch (cancelled: CancellationException) { throw cancelled }
    catch (error: Exception) { return "视频已加入下载，附件保存失败：" + EngineBrowser.describe(error) }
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

internal fun ParentalConfig.allowsDownload(item: MediaItem?): Boolean =
    !enabled || (item != null && parentalAllowsItem(this, item, null))

/** Downloads to list, newest first: of the account now used on each server, and what kids mode allows. */
internal fun EngineBrowser.downloadsShown(dir: java.io.File): List<DownloadEntry> {
    val entries = downloads(dir).entries()
    if (entries.isEmpty()) return entries
    val parental = settings.parental()
    // The queue updates several times per second. Resolve each server's account once
    // for this draw, and distinguish hidden (null) from removed (absent) servers.
    val wanted = entries.mapTo(HashSet()) { it.serverId }
    val owners = store.servers().filter { it.id in wanted }.associate { server ->
        server.id to if (parentalServerVisible(server)) scopeOf(server) else null
    }
    return entries.filter { e ->
        if (e.serverId in owners) owners[e.serverId] == e.account && parental.allowsDownload(e.item)
        else !parental.enabled
    }.sortedByDescending { it.addedMs }
}

internal fun EngineBrowser.allowsDownload(server: String, owner: String, item: MediaItem): Boolean {
    val parental = settings.parental()
    val record = store.server(server) ?: return !parental.enabled
    return (!parental.enabled || !record.adult) && owner == scopeOf(record) && parental.allowsDownload(item)
}

internal fun EngineBrowser.downloadedSource(e: DownloadEntry) = PlayerSource(
    e.serverId, serverName(e.serverId), store.server(e.serverId)?.kind ?: uniffi.viora_engine.ServerKind.EMBY,
    e.item, e.source, e.account,
)

internal suspend fun EngineBrowser.localCopy(server: String, item: String, owner: String, version: String? = null) =
    withContext(Dispatchers.IO) {
        store.playableDownload(server, item, owner, version)?.takeIf { allowsDownload(server, owner, it.item) }
    }

internal fun MediaItem.matchesEpisodeCopy(saved: MediaItem): Boolean =
    uniffi.viora_engine.matchesDownloadItem(this, saved)

/** Recheck visibility when acting on a row. The account may have changed since it was drawn. */
internal fun EngineBrowser.currentDownload(id: String, dir: java.io.File): DownloadEntry =
    downloadsShown(dir).firstOrNull { it.id == id }
        ?: throw FormException("此下载已删除或账号已切换，请刷新")

/** Compare the exact row the user confirmed again under the engine's queue lock. */
internal suspend fun EngineBrowser.removeDownload(shown: DownloadEntry, dir: java.io.File) = withContext(Dispatchers.IO) {
    if (!allowsDownload(shown.serverId, shown.account, shown.item) ||
        !downloads(dir).removeIfCurrent(shown.id, shown.addedMs, shown.state))
        throw FormException("下载状态或账号已变更，请重新选择操作")
}

internal fun DownloadEntry.withProgress(id: String, addedMs: Long, seq: ULong, received: Long, total: Long?): DownloadEntry? =
    if (state == DownloadState.DOWNLOADING && this.id == id && this.addedMs == addedMs && seq > progressSeq)
        copy(received = received, total = total, progressSeq = seq)
    else null

internal fun EngineBrowser.playableDownload(id: String, dir: java.io.File): DownloadEntry {
    val entry = currentDownload(id, dir)
    if (entry.state != DownloadState.DONE) throw FormException("此下载尚未完成，请在下载页查看进度")
    return downloads(dir).playable(entry.serverId, entry.item.id, entry.account, entry.source.id)
        ?: throw FormException("离线文件缺失或不完整，请检查存储设备或重新下载")
}

// ---- 播放页: danmaku by hand, 片头片尾 marks ----

internal suspend fun EngineBrowser.danmakuFind(target: DanmakuTarget, keyword: String): List<DanmakuAnime> =
    danmakuConfig()?.let { uniffi.viora_engine.danmakuSearch(it, keyword, target.season, target.movie) }.orEmpty()

internal suspend fun EngineBrowser.danmakuPick(anime: DanmakuAnime, episode: DanmakuEpisode): DanmakuTrack {
    val config = danmakuConfig() ?: throw FormException("还没有配置弹幕服务器")
    return uniffi.viora_engine.danmakuLoad(config, anime.server, episode.episodeId, "${anime.title} · ${episode.title}")
}

/** Commit only once the player has accepted a nonempty track for the current request. */
internal fun EngineBrowser.rememberDanmakuPick(target: DanmakuTarget, anime: DanmakuAnime, episode: DanmakuEpisode, index: Int, shiftMs: Long) {
    val offset = target.episode?.let { (episode.number ?: (index + 1)) - it } ?: 0
    uniffi.viora_engine.danmakuSetChoice(store, target.key, DanmakuChoice(anime.server, anime.animeId, anime.title, offset, shiftMs))
}

internal fun EngineBrowser.danmakuShift(target: DanmakuTarget): Long = uniffi.viora_engine.danmakuChoice(store, target.key)?.shiftMs ?: 0L

internal fun EngineBrowser.setDanmakuShift(target: DanmakuTarget, ms: Long) = uniffi.viora_engine.danmakuSetChoice(store, target.key,
    uniffi.viora_engine.danmakuChoice(store, target.key)?.copy(shiftMs = ms) ?: DanmakuChoice(null, null, null, 0, ms))

/** One mark per season or movie, on this device like the stable app. */
internal fun EngineBrowser.mark(o: ServerItem): ManualMark = store.segmentMark(o.serverId, o.item).let {
    ManualMark(it.introStartMs, it.introEndMs, it.creditsFromEndMs)
}

internal fun EngineBrowser.saveMark(o: ServerItem, mark: ManualMark) = store.saveSegmentMark(
    o.serverId, o.item, uniffi.viora_engine.SegmentMark(mark.introStartMs, mark.introEndMs, mark.creditsFromEndMs),
)

internal val EngineBrowser.markCount: Int get() = store.segmentMarkCount()
internal fun EngineBrowser.clearMarks() = store.clearSegmentMarks()
