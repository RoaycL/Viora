package com.viora.nativeplayer.tv

import uniffi.viora_engine.ClientIdentity
import uniffi.viora_engine.EngineException
import uniffi.viora_engine.ItemKind
import uniffi.viora_engine.MediaLibrary
import uniffi.viora_engine.MediaItem
import uniffi.viora_engine.MediaSource
import uniffi.viora_engine.PlaybackInfo
import uniffi.viora_engine.PlexPin
import uniffi.viora_engine.plexCheckPin
import uniffi.viora_engine.plexCreatePin
import uniffi.viora_engine.StreamKind
import uniffi.viora_engine.ReportKind
import uniffi.viora_engine.ServerAccount
import uniffi.viora_engine.ServerKind
import com.google.gson.JsonArray
import com.google.gson.JsonObject
import com.google.gson.JsonParser
import uniffi.viora_engine.ServerRecord
import uniffi.viora_engine.Store
import android.util.Log
import uniffi.viora_engine.SegmentConfig
import uniffi.viora_engine.SegmentType
import uniffi.viora_engine.SkipSegment
import uniffi.viora_engine.segmentConfigDefaults
import uniffi.viora_engine.SyncAction
import uniffi.viora_engine.SyncHost
import uniffi.viora_engine.SyncMode
import uniffi.viora_engine.SyncOutcome
import uniffi.viora_engine.WebDavConfig
import uniffi.viora_engine.syncMergeServers
import uniffi.viora_engine.syncServersPayload
import uniffi.viora_engine.webdavSync
import uniffi.viora_engine.DanmakuColorMode
import uniffi.viora_engine.DanmakuConfig
import uniffi.viora_engine.DanmakuConvert
import uniffi.viora_engine.DanmakuTrack
import uniffi.viora_engine.danmakuBuiltinAvailable
import uniffi.viora_engine.danmakuChoice
import uniffi.viora_engine.danmakuNormalizeServer
import uniffi.viora_engine.danmakuResolve
import uniffi.viora_engine.danmakuTarget

/**
 * Debug trial of the Rust engine: sign in, list libraries, list one library.
 *
 * The engine does the network and storage; this class only keeps the signed-in
 * account. Passwords and session tokens go to [secrets] (the Android Keystore on a
 * device), never to the engine's store, which keeps kind, address and username.
 * WebDAV sync carries the server list between devices in the stable app's format.
 */
internal class EngineBrowser(
    storePath: String,
    appVersion: String,
    private val deviceName: String,
    /** Passwords, session tokens and WebDAV / danmaku secrets; the Keystore on a device. */
    private val secrets: SecretVault = MemoryVault(),
) : AutoCloseable {
    data class Saved(val kind: ServerKind, val address: String, val username: String)

    /** One stream to hand to the system player, plus what progress reports need. */
    data class Playback(
        val title: String,
        val url: String,
        val headers: Map<String, String>,
        val startMs: Long,
        val source: MediaSource,
        val playSessionId: String?,
        val subtitles: List<Subtitle>,
        /** True once the server transcodes because this device could not decode the file. */
        val transcoded: Boolean = false,
        val item: MediaItem? = null,
    )

    /** An external subtitle file; embedded ones the player finds in the stream itself. */
    data class Subtitle(val url: String, val mimeType: String, val language: String?, val label: String, val isDefault: Boolean)

    private val store = Store.open(storePath)
    private val identity = ClientIdentity(
        clientName = "Viora TV",
        deviceName = deviceName,
        installId = store.deviceId(),
        appVersion = appVersion,
        userAgent = "Viora/$appVersion (Android TV)",
    )
    @Volatile private var account: ServerAccount? = null

    /** The store id of the signed-in server. */
    @Volatile var serverId: String? = null
        private set

    /** Server id to password, for the sync payload and merge. */
    private fun passwords(): HashMap<String, String> = HashMap<String, String>().apply {
        for (record in store.servers()) secrets.get(PW + record.id)?.let { put(record.id, it) }
    }

    private fun forget(id: String) {
        secrets.put(PW + id, null)
        secrets.put(SESSION + id, null)
    }

    fun lastServer(): Saved? {
        val id = store.setting(LAST_SERVER) ?: return null
        return store.server(id)?.let(::saved)
    }

    /** Every server in the store, e.g. after a sync, with the password if one is known. */
    fun savedServers(): List<Pair<Saved, String?>> = store.servers().map { saved(it) to secrets.get(PW + it.id) }

    private fun saved(record: ServerRecord): Saved {
        val line = record.lines.firstOrNull { it.id == record.activeLineId } ?: record.lines.firstOrNull()
        return Saved(record.kind, line?.url.orEmpty(), record.username)
    }

    /** The WebDAV form as last used; the password and passphrase only while the app runs. */
    fun webDav(): WebDavConfig {
        val saved = store.setting(WEBDAV)?.let { runCatching { JsonParser.parseString(it).asJsonObject }.getOrNull() }
        fun text(key: String, default: String = "") = saved?.get(key)?.takeIf { it.isJsonPrimitive }?.asString ?: default
        return WebDavConfig(
            url = text("url"), path = text("path", "Viora/viora-config.json"), username = text("username"),
            password = secrets.get(WEBDAV_PASSWORD).orEmpty(), passphrase = secrets.get(WEBDAV_PASSPHRASE).orEmpty(),
        )
    }

    private fun rememberWebDav(config: WebDavConfig) {
        store.setSetting(WEBDAV, JsonObject().apply {
            addProperty("url", config.url.trim())
            addProperty("path", config.path.trim())
            addProperty("username", config.username.trim())
        }.toString())
        secrets.put(WEBDAV_PASSWORD, config.password)
        secrets.put(WEBDAV_PASSPHRASE, config.passphrase)
    }

    /** One WebDAV sync of the server list; see the engine's `webdav_sync` for the rules. */
    suspend fun sync(config: WebDavConfig, mode: SyncMode = SyncMode.AUTO): SyncOutcome =
        webdavSync(store, config, host, mode).also { rememberWebDav(config) }

    private val host = object : SyncHost {
        override fun payload(): String = JsonObject().apply {
            addProperty("viora", 1)
            addProperty("from", "Android TV · $deviceName")
            add("servers", JsonParser.parseString(syncServersPayload(store, passwords())))
        }.toString()

        override fun apply(remote: String, replaceServers: Boolean): String {
            val servers = JsonParser.parseString(remote).asJsonObject.get("servers")
            if (servers == null || !servers.isJsonArray) return "云端没有服务器列表"
            val merge = syncMergeServers(store, servers.toString(), passwords(), replaceServers)
            // A new password makes the old session useless: sign in with the new one next time.
            for (credential in merge.credentials) {
                secrets.put(PW + credential.serverId, credential.password)
                secrets.put(SESSION + credential.serverId, null)
            }
            for (id in merge.removedIds) forget(id)
            return merge.summary.ifEmpty { "没有变化" }
        }
    }

    /** A code to enter at plex.tv/link; [plexToken] tells when it is linked. */
    suspend fun plexPin(): PlexPin = plexCreatePin(identity)

    /** The Plex account token once the code is linked, else null. Pass it as the password. */
    suspend fun plexToken(pin: PlexPin): String? = plexCheckPin(identity, pin.id)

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
            serverId = remember(kind, url, user, password)?.also { id ->
                secrets.put(SESSION + id, JsonObject().apply {
                    addProperty("userId", session.userId)
                    addProperty("token", session.token)
                }.toString())
            }
            return libraries
        } catch (failure: Throwable) {
            next.close()
            throw failure
        }
    }

    /**
     * Signs in to the last server again without asking: its saved session first (no
     * password sent), else its saved password. Null when nothing is saved.
     */
    suspend fun resume(): List<MediaLibrary>? {
        val id = store.setting(LAST_SERVER) ?: return null
        val record = store.server(id) ?: return null
        val address = saved(record).address
        val session = secrets.get(SESSION + id)?.let { runCatching { JsonParser.parseString(it).asJsonObject }.getOrNull() }
        val userId = session?.get("userId")?.asString
        val token = session?.get("token")?.asString
        if (!userId.isNullOrEmpty() && !token.isNullOrEmpty()) {
            val next = ServerAccount(record.kind, address, record.username, identity)
            try {
                next.restore(userId, token)
                val libraries = next.libraries()
                account?.close()
                account = next
                serverId = id
                return libraries
            } catch (expired: EngineException.AuthRejected) {
                next.close()
                secrets.put(SESSION + id, null)
            } catch (failure: Throwable) {
                next.close()
                throw failure
            }
        }
        val password = secrets.get(PW + id) ?: return null
        return signIn(record.kind, address, record.username, password)
    }

    /** The whole library, or an error; never a partial list. */
    suspend fun items(libraryId: String): List<MediaItem> = signedIn().libraryItems(libraryId)

    /** All episodes of a series, in order. */
    suspend fun episodes(series: MediaItem): List<MediaItem> = signedIn().episodes(series.id, null)

    /** The versions the server offers; at least one, or an error naming the title. */
    suspend fun versions(item: MediaItem): PlaybackInfo {
        val info = signedIn().playbackInfo(item.id, true)
        if (info.sources.isEmpty()) throw EngineException.ItemUnavailable("${item.name}: the server offers no playable version")
        return info
    }

    /** Opens one version for playback from the saved position. */
    suspend fun playback(item: MediaItem, info: PlaybackInfo, source: MediaSource): Playback {
        val account = signedIn()
        val request = account.streamRequest(source, info.playSessionId)
        val subtitles = source.streams.filter { it.kind == StreamKind.SUBTITLE && it.isExternal }.mapNotNull { stream ->
            val mime = subtitleMime(stream.codec) ?: return@mapNotNull null
            account.subtitleRequest(source, stream)?.let {
                Subtitle(it.url, mime, stream.language, stream.title ?: stream.language ?: "外挂字幕 ${stream.index}", stream.isDefault)
            }
        }
        val resume = item.userData?.takeUnless { it.played }?.positionMs ?: 0L
        return Playback(
            title = caption(item),
            url = request.url,
            headers = request.headers.associate { it.name to it.value },
            startMs = resume.coerceAtLeast(0L),
            source = source,
            playSessionId = info.playSessionId,
            subtitles = subtitles,
            item = item,
        )
    }

    /**
     * Intro / recap / credits / preview times for what is playing: the server's markers,
     * TheIntroDB and IntroDB (the stable app's defaults), then chapter names. Cached in the store.
     */
    suspend fun segments(playback: Playback, durationMs: Long, config: SegmentConfig = segmentConfigDefaults()): List<SkipSegment> {
        val item = playback.item ?: return emptyList()
        val result = signedIn().segments(store, item, playback.source.id, durationMs, config)
        for (failure in result.failures) Log.i("VioraEngine", "segments: ${failure.provider} ${failure.kind}")
        return result.segments
    }

    /** Danmaku settings; server addresses carry a token, so they live in [secrets]. */
    data class DanmakuSettings(val enabled: Boolean, val servers: List<String>, val useBuiltin: Boolean)

    fun danmakuSettings(): DanmakuSettings {
        val saved = store.setting(DANMAKU)?.let { runCatching { JsonParser.parseString(it).asJsonObject }.getOrNull() }
        fun flag(key: String) = saved?.get(key)?.takeIf { it.isJsonPrimitive }?.asBoolean ?: true
        val servers = secrets.get(DANMAKU_SERVERS).orEmpty().lines().map(String::trim).filter(String::isNotEmpty)
        return DanmakuSettings(flag("enabled"), servers, flag("useBuiltin"))
    }

    fun saveDanmakuSettings(settings: DanmakuSettings) {
        store.setSetting(DANMAKU, JsonObject().apply {
            addProperty("enabled", settings.enabled)
            addProperty("useBuiltin", settings.useBuiltin)
        }.toString())
        val servers = settings.servers.map { danmakuNormalizeServer(it) }.filter(String::isNotEmpty).distinct().take(3)
        secrets.put(DANMAKU_SERVERS, servers.joinToString("\n"))
    }

    private fun danmakuConfig(settings: DanmakuSettings) = DanmakuConfig(
        servers = settings.servers,
        useBuiltin = settings.useBuiltin,
        convert = DanmakuConvert.NONE,
        colorMode = DanmakuColorMode.NONE,
        blockWords = "",
        searchBlockWords = "解说,手语",
        maxCount = 3000,
    )

    /** One playing episode's danmaku and the viewer's time shift; null when off or nothing fits. */
    suspend fun danmaku(playback: Playback): Pair<DanmakuTrack, Long>? {
        val settings = danmakuSettings()
        val item = playback.item ?: return null
        val server = serverId ?: return null
        if (!settings.enabled || (settings.servers.isEmpty() && !(settings.useBuiltin && danmakuBuiltinAvailable()))) return null
        val target = danmakuTarget(server, item)
        val track = danmakuResolve(store, danmakuConfig(settings), target) ?: return null
        return track to (danmakuChoice(store, target.key)?.shiftMs ?: 0L)
    }

    /**
     * The same version, transcoded by the server to H.264/AAC. The stream starts at
     * the beginning so side-loaded subtitles stay aligned; the player seeks to [atMs].
     */
    suspend fun transcoded(playback: Playback, atMs: Long): Playback {
        val request = signedIn().transcodeRequest(playback.source, playback.playSessionId, null, 0L)
        return playback.copy(
            url = request.url,
            headers = request.headers.associate { it.name to it.value },
            startMs = atMs.coerceAtLeast(0L),
            transcoded = true,
        )
    }

    /** Start / progress / stop for the server's "continue watching". */
    suspend fun report(kind: ReportKind, playback: Playback, positionMs: Long, paused: Boolean) =
        signedIn().report(kind, playback.source, positionMs.coerceAtLeast(0L), playback.playSessionId, paused)

    private fun signedIn(): ServerAccount = checkNotNull(account) { "Sign in before listing a library." }

    fun signOut() {
        account?.close()
        account = null
        serverId = null
    }

    /** Signs out and forgets the saved password and session of the current (or last) server. */
    fun forgetCurrent() {
        (serverId ?: store.setting(LAST_SERVER))?.let(::forget)
        signOut()
    }

    override fun close() {
        signOut()
        store.close()
    }

    /** Adds or updates the server with the sync merge rules, so a synced copy is not duplicated. */
    private fun remember(kind: ServerKind, address: String, username: String, password: String): String? {
        val server = JsonObject().apply {
            addProperty("type", kind.name.lowercase())
            addProperty("name", "")
            add("lines", JsonArray().apply { add(JsonObject().apply { addProperty("name", "主线路"); addProperty("url", address) }) })
            addProperty("username", username)
            addProperty("password", password)
        }
        syncMergeServers(store, JsonArray().apply { add(server) }.toString(), passwords(), false)
        val id = store.servers().firstOrNull { record ->
            record.kind == kind && record.username == username &&
                record.lines.any { it.url.trimEnd('/').equals(address.trimEnd('/'), ignoreCase = true) }
        }?.id ?: return null
        // Plex signs in with an account token: keep it out of what syncs (its session still restores).
        secrets.put(PW + id, password.takeIf { kind != ServerKind.PLEX || username.isNotEmpty() })
        store.setSetting(LAST_SERVER, id)
        return id
    }

    companion object {
        /** The server the form shows first. */
        const val LAST_SERVER = "trial.last_server"
        const val WEBDAV = "trial.webdav"

        const val DANMAKU = "trial.danmaku"
        private const val DANMAKU_SERVERS = "danmaku.servers"
        private const val PW = "pw."
        private const val SESSION = "session."
        private const val WEBDAV_PASSWORD = "webdav.password"
        private const val WEBDAV_PASSPHRASE = "webdav.passphrase"

        fun skipLabel(kind: SegmentType) = when (kind) {
            SegmentType.INTRO -> "跳过片头"
            SegmentType.RECAP -> "跳过前情提要"
            SegmentType.CREDITS -> "跳过片尾"
            SegmentType.PREVIEW -> "跳过预告"
        }

        fun describe(outcome: SyncOutcome): String {
            val where = outcome.from?.let { "云端（$it）" } ?: "云端"
            return when (outcome.action) {
                SyncAction.UNCHANGED -> "已是最新"
                SyncAction.CREATED -> "云端还没有配置，已上传本机的服务器列表"
                SyncAction.UPLOADED -> "已上传本机的修改"
                SyncAction.DOWNLOADED -> "已从${where}下载：${outcome.applied.orEmpty()}"
                SyncAction.MERGED -> "已合并${where}的配置并上传：${outcome.applied.orEmpty()}"
            }
        }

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
                is EngineException.Unsupported -> "这台电视解不了这个文件，这类服务器暂时也不能转码"
                else -> "出错了"
            }
            val detail = failure.message?.takeIf { it.isNotBlank() } ?: failure.javaClass.simpleName
            return "$headline\n$detail"
        }

        /** Media3 MIME types for the subtitle formats servers hand out as files. */
        fun subtitleMime(codec: String?): String? = when (codec?.lowercase()) {
            "srt", "subrip" -> "application/x-subrip"
            "ass", "ssa" -> "text/x-ssa"
            "vtt", "webvtt" -> "text/vtt"
            "ttml" -> "application/ttml+xml"
            else -> null
        }

        /** "4K HDR · HEVC · 58.2 GB" style line for choosing between versions. */
        fun versionCaption(source: MediaSource): String {
            val video = source.streams.firstOrNull { it.kind == StreamKind.VIDEO }
            val parts = mutableListOf<String>()
            source.name?.takeIf { it.isNotBlank() }?.let(parts::add)
            video?.height?.let { h -> parts += when { h >= 2000 -> "4K"; h >= 1000 -> "1080p"; h >= 700 -> "720p"; else -> "${h}p" } }
            video?.codec?.let { parts += it.uppercase() }
            source.size?.takeIf { it > 0 }?.let { parts += "%.1f GB".format(it / 1e9) }
            if (parts.isEmpty()) parts += source.container
            return parts.joinToString(" · ")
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
