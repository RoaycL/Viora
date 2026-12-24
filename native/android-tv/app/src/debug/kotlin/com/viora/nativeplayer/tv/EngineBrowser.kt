package com.viora.nativeplayer.tv

import uniffi.viora_engine.ClientIdentity
import uniffi.viora_engine.EngineException
import uniffi.viora_engine.ItemKind
import uniffi.viora_engine.MediaLibrary
import uniffi.viora_engine.MediaItem
import uniffi.viora_engine.MediaSource
import uniffi.viora_engine.ReportKind
import uniffi.viora_engine.ServerAccount
import uniffi.viora_engine.ServerKind
import uniffi.viora_engine.ServerLine
import uniffi.viora_engine.ServerRecord
import uniffi.viora_engine.Store

/**
 * Debug trial of the Rust engine: sign in, list libraries, list one library.
 *
 * The engine does the network and storage; this class only keeps the signed-in
 * account. The password and token stay in memory and are never written: the store
 * keeps the kind, address and username so the form can be filled next time.
 */
internal class EngineBrowser(storePath: String, appVersion: String, deviceName: String) : AutoCloseable {
    data class Saved(val kind: ServerKind, val address: String, val username: String)

    /** One stream to hand to the system player, plus what progress reports need. */
    data class Playback(
        val title: String,
        val url: String,
        val headers: Map<String, String>,
        val startMs: Long,
        val source: MediaSource,
        val playSessionId: String?,
    )

    private val store = Store.open(storePath)
    private val identity = ClientIdentity(
        clientName = "Viora TV",
        deviceName = deviceName,
        installId = store.deviceId(),
        appVersion = appVersion,
        userAgent = "Viora/$appVersion (Android TV)",
    )
    @Volatile private var account: ServerAccount? = null

    fun lastServer(): Saved? = store.server(SERVER_ID)?.let { record ->
        val line = record.lines.firstOrNull { it.id == record.activeLineId } ?: record.lines.firstOrNull()
        line?.let { Saved(record.kind, it.url, record.username) }
    }

    /** Signs in and lists the libraries. A failed sign-in keeps no account. */
    suspend fun signIn(kind: ServerKind, address: String, username: String, password: String): List<MediaLibrary> {
        account?.close()
        account = null
        val url = address.trim().trimEnd('/')
        val user = username.trim()
        val next = ServerAccount(kind, url, user, identity)
        try {
            val session = next.login(password)
            val libraries = next.libraries()
            account = next
            remember(kind, url, user, session.userId)
            return libraries
        } catch (failure: Throwable) {
            next.close()
            throw failure
        }
    }

    /** The whole library, or an error; never a partial list. */
    suspend fun items(libraryId: String): List<MediaItem> = signedIn().libraryItems(libraryId)

    /** All episodes of a series, in order. */
    suspend fun episodes(series: MediaItem): List<MediaItem> = signedIn().episodes(series.id, null)

    /** The first source the server offers, opened for playback from the saved position. */
    suspend fun playback(item: MediaItem): Playback {
        val account = signedIn()
        val info = account.playbackInfo(item.id, true)
        val source = info.sources.firstOrNull()
            ?: throw EngineException.ItemUnavailable("${item.name}: the server offers no playable version")
        val request = account.streamRequest(source, info.playSessionId)
        val resume = item.userData?.takeUnless { it.played }?.positionMs ?: 0L
        return Playback(
            title = caption(item),
            url = request.url,
            headers = request.headers.associate { it.name to it.value },
            startMs = resume.coerceAtLeast(0L),
            source = source,
            playSessionId = info.playSessionId,
        )
    }

    /** Start / progress / stop for the server's "continue watching". */
    suspend fun report(kind: ReportKind, playback: Playback, positionMs: Long, paused: Boolean) =
        signedIn().report(kind, playback.source, positionMs.coerceAtLeast(0L), playback.playSessionId, paused)

    private fun signedIn(): ServerAccount = checkNotNull(account) { "Sign in before listing a library." }

    fun signOut() {
        account?.close()
        account = null
    }

    override fun close() {
        signOut()
        store.close()
    }

    private fun remember(kind: ServerKind, address: String, username: String, userId: String) {
        val line = ServerLine(id = "main", name = "主线路", url = address, proxied = false, latencyMs = null)
        store.saveServer(
            ServerRecord(
                id = SERVER_ID, kind = kind, name = address, lines = listOf(line), activeLineId = line.id,
                username = username, userId = userId, userAgent = null, adult = false, aggregate = true,
                indexEnabled = false, note = null, lastAccessMs = System.currentTimeMillis(),
                movieCount = null, seriesCount = null,
            ),
        )
    }

    companion object {
        /** One remembered server for the trial page. */
        const val SERVER_ID = "engine-trial"

        /** What a person sees; the engine's own text names the step that failed. */
        fun describe(failure: Throwable): String {
            val headline = when (failure) {
                is EngineException.InvalidAddress -> "地址不对，示例：http://192.168.1.10:8096"
                is EngineException.AuthRejected -> "用户名或密码错误"
                is EngineException.Timeout -> "连接超时，请检查地址和网络"
                is EngineException.Transport -> "连不上服务器，请检查地址、端口和网络"
                is EngineException.ServerException -> "服务器出错了，稍后再试"
                is EngineException.InvalidResponse -> "服务器的回应看不懂，可能选错了服务器类型"
                is EngineException.InvalidArgument -> "请填写完整"
                is EngineException.RateLimited -> "请求太频繁，稍后再试"
                is EngineException.ItemUnavailable -> "这部片子现在放不了"
                else -> "出错了"
            }
            val detail = failure.message?.takeIf { it.isNotBlank() } ?: failure.javaClass.simpleName
            return "$headline\n$detail"
        }

        fun caption(item: MediaItem): String = buildString {
            if (item.kind == ItemKind.EPISODE) {
                item.seasonNumber?.let { append("S").append(it) }
                item.episodeNumber?.let { append("E").append(it) }
                if (isNotEmpty()) append(" · ")
            }
            append(item.name)
            item.year?.let { append(" · ").append(it) }
            when (item.kind) {
                ItemKind.SERIES -> append(" · 剧集")
                ItemKind.MOVIE -> append(" · 电影")
                else -> Unit
            }
        }
    }
}
