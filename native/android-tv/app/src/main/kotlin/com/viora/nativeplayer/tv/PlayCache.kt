package com.viora.nativeplayer.tv

import android.content.Context
import android.net.Uri
import androidx.annotation.OptIn
import androidx.media3.common.util.UnstableApi
import androidx.media3.database.StandaloneDatabaseProvider
import androidx.media3.datasource.DataSource
import androidx.media3.datasource.DataSpec
import androidx.media3.datasource.DefaultHttpDataSource
import androidx.media3.datasource.cache.CacheDataSource
import androidx.media3.datasource.cache.CacheWriter
import androidx.media3.datasource.cache.LeastRecentlyUsedCacheEvictor
import androidx.media3.datasource.cache.SimpleCache
import java.io.File
import java.io.InterruptedIOException
import java.util.concurrent.ConcurrentHashMap
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.runInterruptible
import uniffi.viora_engine.PlaybackRequest

/**
 * 播放预加载 (lib/player/preload.dart): the beginning, the index at the end and the place to go on at
 * are read before a title is started, so the disk of the server is awake and its redirects are known.
 * What was read stays on disk, and the player starts from it instead of asking again.
 */
@OptIn(UnstableApi::class)
internal object PlayCache {
    private const val LIMIT = 512L * 1024 * 1024
    private const val AGAIN_MS = 5 * 60_000L
    private const val LEAST = 256 * 1024L
    private var cache: SimpleCache? = null
    private val warmed = ConcurrentHashMap<String, Long>()

    @Synchronized private fun of(context: Context): SimpleCache = cache ?: context.applicationContext.let { app ->
        SimpleCache(File(app.cacheDir, "play"), LeastRecentlyUsedCacheEvictor(LIMIT), StandaloneDatabaseProvider(app)).also { cache = it }
    }

    /** Names a file without its address, which carries a token and changes. */
    fun key(accountScope: String, source: uniffi.viora_engine.MediaSource) = "$accountScope|${source.itemId}|${source.id}|${source.size ?: 0}"

    fun http(headers: Map<String, String>) = DefaultHttpDataSource.Factory()
        .setDefaultRequestProperties(headers.filterKeys { !it.equals("User-Agent", true) })
        .setUserAgent(headers.entries.firstOrNull { it.key.equals("User-Agent", true) }?.value ?: "Viora")
        .setAllowCrossProtocolRedirects(true)
        .setConnectTimeoutMs(20_000)
        .setReadTimeoutMs(30_000)

    /** Reads [url] from what was preloaded where there is something, everything else from [upstream]. Playing writes nothing. */
    fun reading(context: Context, url: String, key: String, upstream: DataSource.Factory): DataSource.Factory = CacheDataSource.Factory()
        .setCache(of(context))
        .setUpstreamDataSourceFactory(upstream)
        .setCacheKeyFactory { spec -> if (spec.uri.toString() == url) key else spec.uri.toString() }
        .setCacheWriteDataSinkFactory(null)
        .setFlags(CacheDataSource.FLAG_IGNORE_CACHE_ON_ERROR)

    /** Reads about [bytes] of a version; at most once in five minutes. Fails silently: playing then just starts as usual. */
    suspend fun warm(context: Context, key: String, source: uniffi.viora_engine.MediaSource, atMs: Long, bytes: Long, request: suspend () -> PlaybackRequest) {
        val now = System.currentTimeMillis()
        if (warmed[key]?.let { now - it < AGAIN_MS } == true) return
        warmed[key] = now
        try {
            val asked = request()
            val http = http(asked.headers.associate { it.name to it.value })
            val part = (bytes * 0.4).toLong().coerceAtLeast(LEAST)
            val tail = (bytes * 0.2).toLong().coerceAtLeast(LEAST)
            val size = source.size ?: 0
            val length = source.runtimeMs ?: 0
            val resume = atMs > 30_000 && length > 0
            val head = if (resume) part else part * 2
            val spots = buildList {
                add(0L to head)
                // A server that ignores ranges would send the whole film for a piece of its end.
                if (size > head * 4 && ranges(http, asked.url)) {
                    add(size - tail to tail)
                    if (resume) add((size * (atMs.toDouble() / length)).toLong().coerceIn(0, size - part) to part)
                }
            }
            val into = CacheDataSource.Factory().setCache(of(context)).setUpstreamDataSourceFactory(http)
            coroutineScope {
                spots.map { (from, count) ->
                    async(Dispatchers.IO) {
                        val spec = DataSpec.Builder().setUri(Uri.parse(asked.url)).setKey(key).setPosition(from).setLength(count).build()
                        val writer = CacheWriter(into.createDataSource(), spec, null, null)
                        try {
                            runInterruptible { writer.cache() }
                        } catch (_: InterruptedIOException) {
                        }
                    }
                }.awaitAll()
            }
        } catch (cancelled: CancellationException) {
            warmed.remove(key)
            throw cancelled
        } catch (failure: Exception) {
            warmed.remove(key)
            android.util.Log.i("VioraEngine", "preload: ${failure.javaClass.simpleName}")
        }
    }

    private suspend fun ranges(http: DefaultHttpDataSource.Factory, url: String): Boolean = runInterruptible(Dispatchers.IO) {
        val probe = http.createDataSource()
        try {
            probe.open(DataSpec.Builder().setUri(Uri.parse(url)).setPosition(0).setLength(1).build())
            probe.responseCode == 206
        } finally {
            probe.close()
        }
    }

    fun size(context: Context): Long = runCatching { of(context).cacheSpace }.getOrDefault(0)

    fun clear(context: Context) {
        warmed.clear()
        runCatching { of(context).let { c -> c.keys.toList().forEach(c::removeResource) } }
    }
}

/** Preloads one version as 设置 → 播放 asks for. */
internal suspend fun EngineBrowser.preload(context: Context, o: PlayerSource, atMs: Long) {
    val options = options
    if (!options.preload || localCopy(o.serverId, o.item.id, o.accountScope, o.source.id) != null) return
    PlayCache.warm(context, PlayCache.key(o.accountScope, o.source), o.source, atMs, options.warmMb.toLong() shl 20) {
        val account = on(o.serverId)
        requireOwner(o.serverId, o.accountScope, account)
        forPlayback(o.serverId, account.streamRequest(o.source, null)).also { requireOwner(o.serverId, o.accountScope, account) }
    }
}
