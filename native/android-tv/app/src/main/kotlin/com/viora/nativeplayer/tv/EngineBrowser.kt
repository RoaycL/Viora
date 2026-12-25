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
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.withTimeoutOrNull
import org.json.JSONArray
import uniffi.viora_engine.LanImportHandler
import uniffi.viora_engine.LanImportReply
import uniffi.viora_engine.LanReceiver
import uniffi.viora_engine.LanTarget
import org.json.JSONObject
import uniffi.viora_engine.SettingsSection
import uniffi.viora_engine.SyncSection
import uniffi.viora_engine.settingsGet
import uniffi.viora_engine.settingsSet
import uniffi.viora_engine.syncApplyPayload
import uniffi.viora_engine.syncBuildPayload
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
import uniffi.viora_engine.webdavSync
import uniffi.viora_engine.accountScope
import uniffi.viora_engine.TmdbCard
import uniffi.viora_engine.TmdbClient
import uniffi.viora_engine.TmdbConfig
import uniffi.viora_engine.TmdbRow
import uniffi.viora_engine.tmdbEnabled
import uniffi.viora_engine.OnlineSubtitle
import uniffi.viora_engine.SubtitleLanguage
import uniffi.viora_engine.SubtitleQuery
import uniffi.viora_engine.SubtitleSearch
import uniffi.viora_engine.SubtitleSearchResult
import uniffi.viora_engine.SubtitleSourcesConfig
import uniffi.viora_engine.subtitleSave
import uniffi.viora_engine.DownloadEntry
import uniffi.viora_engine.DownloadListener
import uniffi.viora_engine.DownloadState
import uniffi.viora_engine.Downloads
import uniffi.viora_engine.LineProbe
import uniffi.viora_engine.UpdateConfig
import uniffi.viora_engine.UpdateInfo
import uniffi.viora_engine.UpdatePlatform
import uniffi.viora_engine.UpdateProgress
import uniffi.viora_engine.appVersionParse
import uniffi.viora_engine.updateCheck
import uniffi.viora_engine.updateDownload
import uniffi.viora_engine.ServerLine
import uniffi.viora_engine.bestLine
import uniffi.viora_engine.lineAddress
import uniffi.viora_engine.probeLines
import uniffi.viora_engine.syncIndex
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
 * The TV app's media-server side, on the Rust engine: sign in, browse, play, sync.
 *
 * The engine does the network and storage; this class only keeps the signed-in
 * account. Passwords and session tokens go to [secrets] (the Android Keystore on a
 * device), never to the engine's store, which keeps kind, address and username.
 * WebDAV sync carries the servers and settings between devices in the stable app's format.
 */
internal class EngineBrowser(
    private val storePath: String,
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
        /** A downloaded file: nothing is reported to the server. */
        val offline: Boolean = false,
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
    /** Proxy, UA, TMDB, subtitles, ratings, kids mode: the stable app's settings, kept in the engine. */
    val settings = EngineSettings(store, secrets, store.deviceId()).also { it.applyParental() }
    /** For the player: the user's own UA from 设置, else Viora's. */
    val userAgent: String get() = settings.userAgent.ifEmpty { identity.userAgent }

    /** The store id of the signed-in server. */
    @Volatile var serverId: String? = null
        private set
    @Volatile private var userId: String? = null
    /** The index of the signed-in server was brought up to date in this session. */
    @Volatile private var indexed: String? = null
    /** Other saved servers signed in for a search across servers: id to (account, user id). */
    private val others = java.util.concurrent.ConcurrentHashMap<String, Pair<ServerAccount, String?>>()
    /** Search results that live on another server than the current one: item id to server id. */
    private val itemServer = java.util.concurrent.ConcurrentHashMap<String, String>()
    /** Servers the last search couldn't reach, by name. */
    @Volatile var searchMissed: List<String> = emptyList()
        private set

    /** Server id to password, for the sync payload and merge. */
    private fun passwords(): HashMap<String, String> = HashMap<String, String>().apply {
        for (record in store.servers()) secrets.get(PW + record.id)?.let { put(record.id, it) }
    }

    private fun forget(id: String) {
        secrets.put(PW + id, null)
        secrets.put(SESSION + id, null)
    }

    private fun section(section: SettingsSection): JSONObject =
        settingsGet(store, section)?.let { runCatching { JSONObject(it) }.getOrNull() } ?: JSONObject()

    /** What the sync and merge read from the vault: `server.<id>` passwords and the shared keys. */
    private fun syncSecrets(): HashMap<String, String> = HashMap<String, String>().apply {
        for (key in secrets.keys()) {
            when {
                key.startsWith(PW) -> secrets.get(key)?.let { put("server." + key.removePrefix(PW), it) }
                key.startsWith(SESSION) -> Unit
                else -> secrets.get(key)?.let { put(key, it) }
            }
        }
    }

    fun lastServer(): Saved? {
        val id = store.setting(LAST_SERVER) ?: return null
        return store.server(id)?.let(::saved)
    }

    /** Every server in the store, e.g. after a sync, with the password if one is known. */
    fun savedServers(): List<Pair<Saved, String?>> = store.servers().map { saved(it) to secrets.get(PW + it.id) }

    /** The line to use: the user's pick, else the fastest measured, else the first (through the proxy when marked). */
    private fun saved(record: ServerRecord): Saved {
        val line = bestLine(record)
        val address = line?.let { runCatching { lineAddress(it, settings.proxyBase) }.getOrNull() ?: it.url }.orEmpty()
        return Saved(record.kind, address, record.username)
    }

    /** The current (or last) server's lines with a fresh latency each (null = can't be reached). */
    suspend fun probeServerLines(): Pair<ServerRecord, List<ServerLine>>? {
        val id = serverId ?: store.setting(LAST_SERVER) ?: return null
        val record = store.server(id) ?: return null
        val session = secrets.get(SESSION + id)?.let { runCatching { JSONObject(it) }.getOrNull() }
        val probed = probeLines(LineProbe(
            kind = record.kind, username = record.username, lines = record.lines, proxyBase = settings.proxyBase,
            userId = session?.optString("userId")?.ifEmpty { null }, token = session?.optString("token")?.ifEmpty { null },
            timeoutMs = 4_000u,
        ), identity)
        val updated = record.copy(lines = probed)
        store.saveServer(updated)
        return updated to probed
    }

    /**
     * Where the native app's updates are described (a latest.json address). Blank by
     * default: the GitHub releases hold the stable Flutter app, whose packages and
     * version numbers are not this app's, so they must never be offered as an update.
     */
    var updateManifest: String
        get() = store.setting(UPDATE_MANIFEST).orEmpty()
        set(value) = store.setSetting(UPDATE_MANIFEST, value.trim().ifEmpty { null })

    var updateBeta: Boolean
        get() = store.setting(UPDATE_BETA) == "1"
        set(value) = store.setSetting(UPDATE_BETA, if (value) "1" else null)

    /** A newer package for this TV, or null when up to date. */
    suspend fun checkUpdate(abi: String?): UpdateInfo? {
        val manifest = updateManifest
        require(manifest.isNotEmpty()) { "还没有填更新地址" }
        val current = checkNotNull(appVersionParse(identity.appVersion)) { "读不出这个版本号：${identity.appVersion}" }
        return updateCheck(identity, UpdateConfig("", "", manifest, updateBeta, settings.proxyBase, false),
            UpdatePlatform.ANDROID, abi, current)
    }

    /** Downloads the package into [dir] and checks its SHA-256; returns the file. */
    suspend fun downloadUpdate(info: UpdateInfo, dir: java.io.File, progress: (Long, Long?) -> Unit): java.io.File =
        java.io.File(updateDownload(identity, info, settings.proxyBase, dir.absolutePath, object : UpdateProgress {
            override fun progress(received: Long, total: Long?) = progress(received, total)
        }))

    /** Picks a line (null = automatic, the fastest); the next sign-in uses it. */
    fun chooseLine(lineId: String?) {
        val id = serverId ?: store.setting(LAST_SERVER) ?: return
        val record = store.server(id) ?: return
        store.saveServer(record.copy(activeLineId = lineId))
    }

    /** The WebDAV form as last used; the password and passphrase are in the vault. */
    fun webDav(): WebDavConfig {
        val saved = section(SettingsSection.WEBDAV)
        fun text(key: String, default: String = "") = saved.optString(key, default).ifEmpty { default }
        return WebDavConfig(
            url = text("url"), path = text("path", "Viora/viora-config.json"), username = text("username"),
            password = secrets.get(WEBDAV_PASSWORD).orEmpty(), passphrase = secrets.get(WEBDAV_PASSPHRASE).orEmpty(),
        )
    }

    private fun rememberWebDav(config: WebDavConfig) {
        settingsSet(store, SettingsSection.WEBDAV, section(SettingsSection.WEBDAV).apply {
            put("url", config.url.trim())
            put("path", config.path.trim())
            put("username", config.username.trim())
        }.toString())
        secrets.put(WEBDAV_PASSWORD, config.password)
        secrets.put(WEBDAV_PASSPHRASE, config.passphrase)
    }

    /**
     * 从稳定版导入: the takeover package (same application ID as the stable app) inherits the
     * stable app's data folder, so its shared_preferences file sits next to ours. Servers,
     * settings and play times come over once; existing ones stay. Passwords the stable app kept in
     * its own encrypted store can't be read: those servers ask for the password at sign-in.
     * Returns null when there is nothing to import or it was done before.
     */
    fun importStableOnce(prefs: java.io.File): String? {
        if (store.setting(STABLE_IMPORTED) != null || !prefs.isFile) return null
        val summary = store.importFlutterPrefs(prefs.readText())
        store.setSetting(STABLE_IMPORTED, "1")
        var moved = 0
        var missing = 0
        for (secret in summary.secrets) {
            val key = when (secret.field) {
                "password" -> secret.serverId?.let { PW + it }
                "webdav_password" -> WEBDAV_PASSWORD
                "webdav_passphrase" -> WEBDAV_PASSPHRASE
                "opensubtitles_password" -> EngineSettings.OS_PASSWORD
                "tmdb_api_key" -> EngineSettings.TMDB_KEY
                "assrt_token" -> EngineSettings.ASSRT_TOKEN
                "danmaku_servers" -> DANMAKU_SERVERS
                else -> null // tokens: a fresh sign-in makes a new one
            } ?: continue
            val value = secret.value
            if (!value.isNullOrEmpty()) {
                if (secrets.get(key).isNullOrEmpty()) secrets.put(key, value)
                moved++
            } else if (secret.field == "password") {
                missing++
            }
        }
        // The sign-in form opens on an imported server, so only its password may be missing.
        if (store.setting(LAST_SERVER) == null) store.servers().firstOrNull()?.let { store.setSetting(LAST_SERVER, it.id) }
        if (summary.serversAdded == 0u && summary.settings == 0u && summary.playTimes == 0u) return null
        val parts = mutableListOf("服务器 ${summary.serversAdded} 台", "设置 ${summary.settings} 项")
        if (summary.playTimes > 0u) parts += "播放时间 ${summary.playTimes} 条"
        if (moved > 0) parts += "$moved 个密码或 Key"
        var text = "已从旧版导入：" + parts.joinToString("，")
        if (missing > 0) text += "。$missing 台服务器的密码旧版加密存着，登录时再输一次"
        return text
    }

    /** One WebDAV sync of servers and settings; see the engine's `webdav_sync` for the rules. */
    suspend fun sync(config: WebDavConfig, mode: SyncMode = SyncMode.AUTO): SyncOutcome {
        // Saved first: the WebDAV section is part of what syncs, so the next run sees no change.
        rememberWebDav(config)
        return webdavSync(store, config, host, mode)
    }

    private val host = object : SyncHost {
        override fun payload(): String =
            syncBuildPayload(store, SyncSection.entries, syncSecrets(), "Android TV · $deviceName")

        override fun apply(remote: String, replaceServers: Boolean): String {
            val applied = syncApplyPayload(store, remote, syncSecrets(), replaceServers)
            applied.servers?.let { merge ->
                // A new password makes the old session useless: sign in with the new one next time.
                for (credential in merge.credentials) {
                    secrets.put(PW + credential.serverId, credential.password)
                    secrets.put(SESSION + credential.serverId, null)
                }
                for (id in merge.removedIds) forget(id)
            }
            for ((key, value) in applied.secrets) {
                if (key.startsWith("server.")) secrets.put(PW + key.removePrefix("server."), value) else secrets.put(key, value)
            }
            return applied.summary.ifEmpty { "没有变化" }
        }
    }

    /**
     * 局域网接收配置 (the stable app's protocol): a phone browser or another Viora sends
     * servers and settings with the code on screen. Merged like a sync, servers kept.
     * [changed] runs on a background thread when the code changes or it closes;
     * [imported] with the summary after each import.
     */
    suspend fun lanReceive(changed: () -> Unit, imported: (String) -> Unit): LanReceiver =
        uniffi.viora_engine.lanReceive("Viora · $deviceName", identity.appVersion, object : LanImportHandler {
            override fun import(payload: String, from: String): LanImportReply = try {
                val summary = host.apply(payload, false)
                imported(if (from.isEmpty()) summary else "来自$from：$summary")
                LanImportReply(true, summary)
            } catch (failure: Exception) {
                LanImportReply(false, lanMessage(failure))
            }

            override fun changed() = changed()
        }, null)

    /** Devices on this network with 接收配置 open. */
    suspend fun lanDiscover(): List<LanTarget> = uniffi.viora_engine.lanDiscover(700u, null, null)

    /** Sends every server and setting (keys included, as the stable app does) to [address]. */
    suspend fun lanSend(address: String, code: String): String = uniffi.viora_engine.lanSend(address, code, host.payload())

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
            userId = session.userId
            serverId = remember(kind, url, user, password)?.also { id ->
                secrets.put(SESSION + id, JSONObject().apply {
                    put("userId", session.userId)
                    put("token", session.token)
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
        val session = secrets.get(SESSION + id)?.let { runCatching { JSONObject(it) }.getOrNull() }
        val userId = session?.optString("userId")
        val token = session?.optString("token")
        if (!userId.isNullOrEmpty() && !token.isNullOrEmpty()) {
            val next = ServerAccount(record.kind, address, record.username, identity)
            try {
                next.restore(userId, token)
                val libraries = next.libraries()
                account?.close()
                account = next
                serverId = id
                this.userId = userId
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

    /** One line of the home page: a title, then server items or TMDB cards (with the server copy, if any). */
    sealed class HomeEntry {
        data class Header(val text: String) : HomeEntry()
        data class Item(val item: MediaItem) : HomeEntry()
        data class Card(val card: TmdbCard, val onServer: MediaItem?) : HomeEntry()
    }

    private fun tmdbConfig(): TmdbConfig {
        val tmdb = settings.tmdb
        val kids = settings.parental()
        return TmdbConfig(
            apiKey = tmdb.apiKey,
            baseUrl = "",
            proxyBase = if (tmdb.useProxy) settings.proxyBase else "",
            kidsMaxAge = kids.maxAge.takeIf { kids.enabled },
            utcOffsetMinutes = java.util.TimeZone.getDefault().getOffset(System.currentTimeMillis()) / 60_000,
        )
    }

    /**
     * The stable app's home: 继续观看, 最新入库, then TMDB rows when a TMDB key (own or
     * built-in) is there. A TMDB title found on this server (local index) plays from it.
     */
    suspend fun home(): List<HomeEntry> {
        val account = signedIn()
        val out = mutableListOf<HomeEntry>()
        fun section(title: String, items: List<MediaItem>) {
            if (items.isEmpty()) return
            out += HomeEntry.Header(title)
            items.mapTo(out) { HomeEntry.Item(it) }
        }
        section("继续观看", account.resume(HOME_ROW))
        section("最新入库", account.latest(null, HOME_ROW))
        val config = tmdbConfig()
        if (tmdbEnabled(config)) {
            val failures = mutableListOf<String>()
            TmdbClient(store, identity, config).use { tmdb ->
                for ((row, title) in TMDB_ROWS) {
                    val cards = try {
                        tmdb.row(row)
                    } catch (failure: EngineException) {
                        failures += title
                        Log.w("VioraEngine", "tmdb row $row: ${failure.javaClass.simpleName}")
                        continue
                    }
                    if (cards.isEmpty()) continue
                    out += HomeEntry.Header("$title · TMDB")
                    cards.take(HOME_ROW).mapTo(out) { HomeEntry.Card(it, onServer(it)) }
                }
            }
            if (failures.isNotEmpty()) out += HomeEntry.Header("TMDB 暂时读不到：${failures.joinToString("、")}")
        }
        return out
    }

    /** The stable home page: a hero carousel, then rows of server titles and TMDB cards. */
    data class HomePage(
        val hero: List<HomeEntry>,
        val heroBadge: String,
        val shelves: List<Pair<String, List<HomeEntry>>>,
        val notes: List<String>,
        val people: List<uniffi.viora_engine.TmdbPerson> = emptyList(),
        val networks: List<uniffi.viora_engine.TmdbNetwork> = emptyList(),
    )

    /**
     * Like the stable app's home: the hero is TMDB 今日趋势 (titles with a backdrop) or, without
     * TMDB, the latest titles; then 继续观看, 最近入库 and the TMDB rows.
     */
    suspend fun homePage(): HomePage = coroutineScope {
        val account = signedIn()
        val resume = async { runCatching { account.resume(HOME_ROW) }.getOrDefault(emptyList()) }
        val latest = async { runCatching { account.latest(null, HOME_ROW) }.getOrDefault(emptyList()) }
        val shelves = mutableListOf<Pair<String, List<HomeEntry>>>()
        val notes = mutableListOf<String>()
        resume.await().takeIf { it.isNotEmpty() }?.let { shelves += "继续观看" to it.map { item -> HomeEntry.Item(item) } }
        latest.await().takeIf { it.isNotEmpty() }?.let { shelves += "最近入库" to it.map { item -> HomeEntry.Item(item) } }
        var hero: List<HomeEntry> = emptyList()
        var badge = "最近入库"
        var people: List<uniffi.viora_engine.TmdbPerson> = emptyList()
        var networks: List<uniffi.viora_engine.TmdbNetwork> = emptyList()
        val config = tmdbConfig()
        if (tmdbEnabled(config)) {
            val failures = mutableListOf<String>()
            TmdbClient(store, identity, config).use { tmdb ->
                val rows = HOME_TMDB_ROWS.map { (row, title) -> title to async { runCatching { tmdb.row(row) } } }
                val trending = async { runCatching { tmdb.row(TmdbRow.TRENDING_DAY) } }
                val popular = async { runCatching { tmdb.popularPeople() } }
                trending.await().getOrNull()?.filter { !it.backdropPath.isNullOrEmpty() }?.take(HERO_COUNT)
                    ?.takeIf { it.isNotEmpty() }?.let { cards ->
                        hero = cards.map { HomeEntry.Card(it, onServer(it)) }
                        badge = "今日趋势"
                    }
                for ((title, row) in rows) {
                    val cards = row.await().getOrElse {
                        failures += title
                        Log.w("VioraEngine", "tmdb row $title: ${it.javaClass.simpleName}")
                        null
                    } ?: continue
                    if (cards.isEmpty()) continue
                    shelves += title to cards.take(HOME_ROW).map { HomeEntry.Card(it, onServer(it)) }
                }
                people = popular.await().getOrDefault(emptyList()).take(HOME_ROW)
            }
            networks = uniffi.viora_engine.tmdbNetworks()
            if (failures.isNotEmpty()) notes += "TMDB 暂时读不到：${failures.joinToString("、")}"
        }
        if (hero.isEmpty()) {
            hero = latest.await().filter { !it.backdropImageTag.isNullOrEmpty() }.take(HERO_COUNT).map { HomeEntry.Item(it) }
        }
        HomePage(hero, badge, shelves, notes, people, networks)
    }

    /** A person's work from TMDB, each with this server's copy when it has one. */
    suspend fun personCredits(id: Long): List<HomeEntry> =
        TmdbClient(store, identity, tmdbConfig()).use { it.person(id) }.credits.map { HomeEntry.Card(it, onServer(it)) }

    /** A network's shows from TMDB, each with this server's copy when it has one. */
    suspend fun networkTitles(id: Long): List<HomeEntry> =
        TmdbClient(store, identity, tmdbConfig()).use { it.network(id) }.map { HomeEntry.Card(it, onServer(it)) }

    /** One title by id on the current server (a hand-over from another page). */
    suspend fun item(id: String): MediaItem = signedIn().item(id)

    /** The newest titles of one library (or all of them). */
    suspend fun latest(libraryId: String?, count: Int): List<MediaItem> = signedIn().latest(libraryId, count)

    /** The first backdrop scaled by the server to about [width] pixels. */
    suspend fun backdropRequest(item: MediaItem, width: Int): uniffi.viora_engine.PlaybackRequest? =
        (itemServer[item.id]?.let { others[it]?.first } ?: account)?.backdropRequest(item, width.toUInt())

    /** A library's own picture, asked for like a poster. */
    suspend fun libraryImageRequest(library: MediaLibrary, width: Int): uniffi.viora_engine.PlaybackRequest? {
        if (library.primaryImageTag.isNullOrEmpty()) return null
        val item = MediaItem(library.id, library.name, null, ItemKind.OTHER, null, emptyList(), null, null, null, null, null, null,
            null, null, library.primaryImageTag, null, null, null, null, null, null, null, null)
        return account?.imageRequest(item, width.toUInt())
    }

    /** A TMDB image address (no headers needed). */
    fun tmdbImage(path: String, size: String): String = uniffi.viora_engine.tmdbImageUrl(tmdbConfig(), path, size)

    /** Every saved server, newest access first. */
    fun servers(): List<ServerRecord> = store.servers().sortedByDescending { it.lastAccessMs ?: 0L }

    /**
     * Makes a saved server the current one: a server signed in on the side switches over;
     * any other is signed in with what the Keystore kept. Null when nothing is saved for it.
     */
    suspend fun openServer(id: String): List<MediaLibrary>? {
        if (id == serverId) return signedIn().libraries()
        if (others.containsKey(id)) return switchTo(id)
        val previous = store.setting(LAST_SERVER)
        store.setSetting(LAST_SERVER, id)
        val found = try {
            resume()
        } catch (failure: Throwable) {
            previous?.let { store.setSetting(LAST_SERVER, it) }
            throw failure
        }
        if (found == null) previous?.let { store.setSetting(LAST_SERVER, it) } else indexed = null
        return found
    }

    /** This server's copy of a TMDB title, through the local index (brought up to date once a session). */
    suspend fun onServer(card: TmdbCard): MediaItem? {
        val id = serverId ?: return null
        ensureIndex()
        val kind = if (card.isTv) ItemKind.SERIES else ItemKind.MOVIE
        return store.indexByTmdb(kind, card.id.toString(), null).firstOrNull { it.serverId == id }?.item
    }

    private suspend fun ensureIndex() {
        val account = signedIn()
        val id = checkNotNull(serverId) { "Sign in first." }
        val scopes = indexScopes()
        val scope = scopes[id] ?: return
        if (indexed != scope) {
            // Every known server stays bound, so the current one's sync keeps the others' indexes.
            store.bindIndexAccounts(scopes)
            syncIndex(store, account, id, scope, false)
            indexed = scope
        }
    }

    /** Index identity of every saved server whose user is known (signed in now, or a saved session). */
    private fun indexScopes(): Map<String, String> = store.servers().filter { it.indexEnabled }.mapNotNull { record ->
        val user = when (record.id) {
            serverId -> userId
            else -> if (others.containsKey(record.id)) others[record.id]?.second
                else savedSession(record.id)?.first ?: record.userId
        }
        if (record.id != serverId && user.isNullOrEmpty()) null
        else record.id to accountScope(record.id, record.kind, record.username, user)
    }.toMap()

    private fun savedSession(id: String): Pair<String, String>? {
        val session = secrets.get(SESSION + id)?.let { runCatching { JSONObject(it) }.getOrNull() } ?: return null
        val user = session.optString("userId")
        val token = session.optString("token")
        return if (user.isNotEmpty() && token.isNotEmpty()) user to token else null
    }

    /** Another saved server signed in without asking: saved session, else saved password. Null if neither works. */
    private suspend fun openSide(record: ServerRecord): Pair<ServerAccount, String?>? {
        val address = saved(record).address
        if (address.isEmpty()) return null
        savedSession(record.id)?.let { (user, token) ->
            val next = ServerAccount(record.kind, address, record.username, identity)
            try {
                next.restore(user, token)
                next.libraries()
                return next to user
            } catch (cancelled: CancellationException) {
                next.close()
                throw cancelled
            } catch (_: Exception) {
                next.close()
            }
        }
        val password = secrets.get(PW + record.id) ?: return null
        val next = ServerAccount(record.kind, address, record.username, identity)
        return try {
            val session = next.login(password)
            secrets.put(SESSION + record.id, JSONObject().apply {
                put("userId", session.userId)
                put("token", session.token)
            }.toString())
            next to session.userId
        } catch (cancelled: CancellationException) {
            next.close()
            throw cancelled
        } catch (_: Exception) {
            next.close()
            null
        }
    }

    /**
     * Signs the other saved servers in (at most once per session) and brings their
     * indexes up to date when older than [SIDE_INDEX_MAX_AGE_MS]. A server that can't be
     * reached in time is left out and named in [searchMissed]; the search still runs.
     */
    private suspend fun prepareOtherServers() = coroutineScope {
        val missed = java.util.Collections.synchronizedList(ArrayList<String>())
        val records = store.servers().filter { it.indexEnabled && it.aggregate && it.id != serverId }
        records.filter { !others.containsKey(it.id) }.map { record ->
            async {
                val side = withTimeoutOrNull(SIDE_TIMEOUT_MS) { openSide(record) }
                if (side != null) others[record.id] = side else missed += record.name.ifEmpty { record.username }
            }
        }.awaitAll()
        val scopes = indexScopes()
        store.bindIndexAccounts(scopes)
        records.mapNotNull { record -> others[record.id]?.let { record to it.first } }.map { (record, side) ->
            async {
                val scope = scopes[record.id] ?: return@async
                val at = store.indexSyncedAt(record.id)
                if (at != null && System.currentTimeMillis() - at < SIDE_INDEX_MAX_AGE_MS) return@async
                val done = withTimeoutOrNull(SIDE_TIMEOUT_MS * 4) {
                    runCatching { syncIndex(store, side, record.id, scope, false) }.isSuccess
                }
                if (done != true && at == null) missed += record.name.ifEmpty { record.username }
            }
        }.awaitAll()
        searchMissed = missed.toList()
    }

    private fun subtitleSearch(): SubtitleSearch {
        val own = settings.subtitles
        return SubtitleSearch(SubtitleSourcesConfig(own.osUsername, own.osPassword, own.assrtToken), identity.appVersion)
    }

    /**
     * Online subtitles (OpenSubtitles, 射手网) for what is playing: by TMDB / IMDb id when the
     * server knows them, else by title, season and episode. Failed sources come back as lines.
     */
    suspend fun onlineSubtitles(playback: Playback, language: SubtitleLanguage = SubtitleLanguage.CHINESE): SubtitleSearchResult {
        val item = checkNotNull(playback.item) { "Nothing is playing." }
        val episode = item.kind == ItemKind.EPISODE
        val query = SubtitleQuery(
            title = if (episode) item.seriesName ?: item.name else item.name,
            originalTitle = item.originalTitle,
            year = item.year,
            tmdbId = item.tmdbId?.toLongOrNull(),
            imdbId = item.imdbId,
            season = item.seasonNumber.takeIf { episode },
            episode = item.episodeNumber.takeIf { episode },
        )
        return subtitleSearch().use { it.search(query, language) }
    }

    /** Downloads one online subtitle into [dir] and returns it ready for the player. */
    suspend fun downloadSubtitle(online: OnlineSubtitle, dir: java.io.File): Subtitle {
        val file = subtitleSearch().use { it.download(online) }
        val path = subtitleSave(dir.absolutePath, file)
        val mime = subtitleMime(path.substringAfterLast('.', "")) ?: "application/x-subrip"
        return Subtitle(java.io.File(path).toURI().toString(), mime, online.language,
            "${online.provider} · ${online.name}".take(60), isDefault = true)
    }

    /**
     * Downloads keep going after the page closes: one engine downloader per store for
     * the whole process (it holds its own reference to the store).
     */
    fun downloads(dir: java.io.File): Downloads = synchronized(DOWNLOADERS) {
        DOWNLOADERS.getOrPut(storePath) { Downloads(store, dir.absolutePath) }
    }

    private fun scopeOf(id: String): String? {
        val record = store.server(id) ?: return null
        return accountScope(id, record.kind, record.username, userId)
    }

    /** Starts (or resumes) downloading one version of a movie or episode from the signed-in server. */
    suspend fun download(item: MediaItem, info: PlaybackInfo, source: MediaSource, dir: java.io.File): DownloadEntry {
        val account = signedIn()
        val id = checkNotNull(serverId) { "Sign in first." }
        val request = account.streamRequest(source, info.playSessionId)
        return downloads(dir).add(id, checkNotNull(scopeOf(id)), item, source, request)
    }

    /** Continues a paused or failed download; it needs a fresh address from its own server. */
    suspend fun resumeDownload(entry: DownloadEntry, dir: java.io.File) {
        val account = signedIn()
        check(entry.serverId == serverId) { "先登录这个下载所在的服务器" }
        downloads(dir).resume(entry.id, account.streamRequest(entry.source, null))
    }

    /** A finished download as a local playback (no server reports). */
    fun offline(entry: DownloadEntry): Playback = Playback(
        title = caption(entry.item) + " · 已下载",
        url = java.io.File(entry.path).toURI().toString(),
        headers = emptyMap(),
        startMs = entry.positionMs.takeUnless { entry.played } ?: 0L,
        source = entry.source,
        playSessionId = null,
        subtitles = emptyList(),
        item = entry.item,
        offline = true,
    )

    /** 继续观看 first, then what was played recently, without repeats. */
    suspend fun history(): List<MediaItem> {
        val account = signedIn()
        val resume = account.resume(HISTORY_LIMIT)
        val seen = resume.map { it.id }.toMutableSet()
        return resume + account.recentlyPlayed(HISTORY_LIMIT).filter { seen.add(it.id) }
    }

    suspend fun favorites(): List<MediaItem> = signedIn().favorites()

    /**
     * Title search on the signed-in server through the engine's local index (pinyin
     * and initials work). The first search of a session brings the index up to date.
     */
    suspend fun search(query: String): List<MediaItem> {
        val id = checkNotNull(serverId) { "Sign in before searching." }
        ensureIndex()
        prepareOtherServers()
        itemServer.clear()
        return store.searchIndex(query, SEARCH_LIMIT.toUInt()).mapNotNull { title ->
            // The current server's copy when it has one, else a copy on a server signed in now.
            val copy = title.copies.firstOrNull { it.serverId == id }
                ?: title.copies.firstOrNull { others.containsKey(it.serverId) }
                ?: return@mapNotNull null
            if (copy.serverId != id) itemServer[copy.item.id] = copy.serverId
            copy.item
        }
    }

    /** The other server a search result lives on, or null when it's on the current one. */
    fun serverOf(item: MediaItem): String? = itemServer[item.id]

    /** Display name of a saved server. */
    fun serverName(id: String): String = store.server(id)?.let { it.name.ifEmpty { it.username } }.orEmpty()

    /** The caption, plus the server's name for a search result from another server. */
    fun captionOf(item: MediaItem): String =
        caption(item) + (serverOf(item)?.let { " · 在「${serverName(it)}」" } ?: "")

    /**
     * Makes a server signed in for search the current one (the old current one stays
     * signed in on the side) and lists its libraries.
     */
    suspend fun switchTo(id: String): List<MediaLibrary> {
        val (next, user) = others.remove(id) ?: throw IllegalStateException("That server is not signed in.")
        val libraries = try {
            next.libraries()
        } catch (failure: Throwable) {
            next.close()
            throw failure
        }
        val previous = account
        val previousId = serverId
        if (previous != null && previousId != null) others[previousId] = previous to userId else previous?.close()
        account = next
        serverId = id
        userId = user
        indexed = null
        store.setSetting(LAST_SERVER, id)
        // Results from the new current server no longer need the hop; the old one's do.
        val moved = itemServer.filterValues { it == id }.keys
        moved.forEach { itemServer.remove(it) }
        return libraries
    }

    /** All episodes of a series, in order. */
    suspend fun episodes(series: MediaItem): List<MediaItem> = signedIn().episodes(series.id, null)

    /** The versions the server offers; at least one, or an error naming the title. */
    suspend fun versions(item: MediaItem): PlaybackInfo {
        val info = signedIn().playbackInfo(item.id, true)
        if (info.sources.isEmpty()) throw EngineException.ItemUnavailable("${item.name}: the server offers no playable version")
        return info
    }

    /** A title's details: the server's facts, TMDB (overview, cast) and external ratings when available. */
    data class Detail(
        val title: String,
        val lines: List<String>,
        /** TMDB cast (with photos) and 相似推荐, each recommendation with this server's copy when it has one. */
        val cast: List<uniffi.viora_engine.TmdbPerson> = emptyList(),
        val similar: List<HomeEntry> = emptyList(),
        /** TMDB's title artwork (logo), shown in place of the title text like the stable detail page. */
        val logoPath: String? = null,
    )

    suspend fun detail(item: MediaItem): Detail {
        val lines = mutableListOf<String>()
        val facts = listOfNotNull(
            item.year?.toString(),
            item.runtimeMs?.takeIf { it > 0 }?.let { "${it / 60_000} 分钟" },
            item.officialRating,
            item.communityRating?.takeIf { it > 0 }?.let { "服务器评分 %.1f".format(it) },
            item.genres.takeIf { it.isNotEmpty() }?.joinToString(" / "),
        )
        if (facts.isNotEmpty()) lines += facts.joinToString(" · ")
        var overview = item.overview?.trim().orEmpty()
        val tmdbId = item.tmdbId?.toLongOrNull()
        val config = tmdbConfig()
        var cast = emptyList<uniffi.viora_engine.TmdbPerson>()
        var similar = emptyList<HomeEntry>()
        var logo: String? = null
        if (tmdbId != null && item.kind != ItemKind.EPISODE && uniffi.viora_engine.tmdbEnabled(config)) {
            runCatching {
                uniffi.viora_engine.TmdbClient(store, identity, config).use { it.title(item.kind == ItemKind.SERIES, tmdbId) }
            }.onSuccess { d ->
                d.tagline?.takeIf { it.isNotBlank() }?.let { lines += "「$it」" }
                if (overview.isEmpty()) overview = d.card.overview
                d.seasons?.let { lines += "共 $it 季" }
                cast = d.cast
                logo = d.logoPath?.takeIf { it.isNotBlank() }
                similar = d.recommendations.map { HomeEntry.Card(it, runCatching { onServer(it) }.getOrNull()) }
            }.onFailure { Log.i("VioraEngine", "detail tmdb: ${it.javaClass.simpleName}") }
        }
        val ratings = ratings(item)
        if (ratings.isNotEmpty()) lines += "评分：" + ratings.joinToString("　")
        if (overview.isNotEmpty()) lines += overview
        return Detail(caption(item), lines, cast, similar, logo)
    }

    /** IMDb / 烂番茄 / Metacritic / Trakt from the providers that have a key; failures stay out. */
    private suspend fun ratings(item: MediaItem): List<String> {
        val kind = when (item.kind) {
            ItemKind.MOVIE -> uniffi.viora_engine.RatingKind.MOVIE
            ItemKind.SERIES -> uniffi.viora_engine.RatingKind.SERIES
            ItemKind.EPISODE -> uniffi.viora_engine.RatingKind.EPISODE
            else -> return emptyList()
        }
        if (item.imdbId == null && item.tmdbId == null) return emptyList()
        val query = uniffi.viora_engine.RatingQuery(kind, item.imdbId, item.tmdbId?.toLongOrNull(), null, null,
            item.seasonNumber.takeIf { kind == uniffi.viora_engine.RatingKind.EPISODE },
            item.episodeNumber.takeIf { kind == uniffi.viora_engine.RatingKind.EPISODE })
        return runCatching {
            uniffi.viora_engine.RatingsResolver(store, identity, settings.ratingsConfig()).use { resolver ->
                resolver.active().flatMap { resolver.resolve(it, query).data.ratings }
            }
        }.getOrDefault(emptyList()).distinctBy { it.source }.map { "${ratingLabel(it.source)} ${it.formatted}" }
    }

    /** The poster scaled by the server to about [width] pixels; null without one or when signed out. */
    suspend fun posterRequest(item: MediaItem, width: Int): uniffi.viora_engine.PlaybackRequest? =
        (itemServer[item.id]?.let { others[it]?.first } ?: account)?.imageRequest(item, width.toUInt())

    /** Adds to or removes from the server's favorites (Plex servers have none). */
    suspend fun setFavorite(item: MediaItem, favorite: Boolean) = signedIn().setFavorite(item.id, favorite)

    /** Marks watched or unwatched on the server. */
    suspend fun setPlayed(item: MediaItem, played: Boolean) = signedIn().setPlayed(item.id, played)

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
     * the online databases chosen in 设置 → 片头片尾, then chapter names. Cached in the store.
     */
    suspend fun segments(playback: Playback, durationMs: Long, config: SegmentConfig = settings.segmentConfig()): List<SkipSegment> {
        val item = playback.item ?: return emptyList()
        val result = signedIn().segments(store, item, playback.source.id, durationMs, config)
        for (failure in result.failures) Log.i("VioraEngine", "segments: ${failure.provider} ${failure.kind}")
        return result.segments
    }

    /** Danmaku settings; server addresses carry a token, so they live in [secrets]. */
    data class DanmakuSettings(val enabled: Boolean, val servers: List<String>, val useBuiltin: Boolean)

    fun danmakuSettings(): DanmakuSettings {
        val saved = section(SettingsSection.DANMAKU)
        fun flag(key: String) = saved.optBoolean(key, true)
        // A JSON array, the format the sync uses; older trial builds saved one per line.
        val raw = secrets.get(DANMAKU_SERVERS).orEmpty()
        val list = runCatching { JSONArray(raw).let { a -> (0 until a.length()).map { a.optString(it) } } }
            .getOrElse { raw.lines() }
        val servers = list.map(String::trim).filter(String::isNotEmpty)
        return DanmakuSettings(flag("enabled"), servers, flag("useBuiltin"))
    }

    fun saveDanmakuSettings(settings: DanmakuSettings) {
        settingsSet(store, SettingsSection.DANMAKU, section(SettingsSection.DANMAKU).apply {
            put("enabled", settings.enabled)
            put("useBuiltin", settings.useBuiltin)
        }.toString())
        val servers = settings.servers.map { danmakuNormalizeServer(it) }.filter(String::isNotEmpty).distinct().take(3)
        secrets.put(DANMAKU_SERVERS, JSONArray(servers).toString().takeIf { servers.isNotEmpty() })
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

    /** Start / progress / stop for the server's "continue watching"; a downloaded file reports nothing. */
    suspend fun report(kind: ReportKind, playback: Playback, positionMs: Long, paused: Boolean) {
        if (playback.offline) return
        signedIn().report(kind, playback.source, positionMs.coerceAtLeast(0L), playback.playSessionId, paused)
    }

    fun downloadCaption(entry: DownloadEntry): String {
        val percent = entry.total?.takeIf { it > 0 }?.let { " ${entry.received * 100 / it}%" } ?: ""
        val state = when (entry.state) {
            DownloadState.QUEUED -> "排队中"
            DownloadState.DOWNLOADING -> "下载中$percent"
            DownloadState.PAUSED -> "已暂停$percent"
            DownloadState.DONE -> "已下载"
            DownloadState.FAILED -> "失败：${entry.error.orEmpty()}"
        }
        return "${caption(entry.item)} · $state"
    }

    private fun signedIn(): ServerAccount = checkNotNull(account) { "Sign in before listing a library." }

    fun signOut() {
        account?.close()
        account = null
        others.values.forEach { it.first.close() }
        others.clear()
        itemServer.clear()
        serverId = null
        userId = null
        indexed = null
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
        val server = JSONObject().apply {
            put("type", kind.name.lowercase())
            put("name", "")
            put("lines", JSONArray().put(JSONObject().put("name", "主线路").put("url", address)))
            put("username", username)
            put("password", password)
        }
        syncMergeServers(store, JSONArray().put(server).toString(), passwords(), false)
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
        const val LAST_SERVER = "tv.last_server"
        const val UPDATE_MANIFEST = "update.manifest_url"
        const val UPDATE_BETA = "update.include_beta"
        private const val DANMAKU_SERVERS = "danmaku.servers"
        private const val STABLE_IMPORTED = "tv.stable_imported"
        private const val PW = "pw."
        private const val SESSION = "session."
        private val DOWNLOADERS = HashMap<String, Downloads>()
        private const val HISTORY_LIMIT = 60
        private const val HOME_ROW = 20
        private val TMDB_ROWS = listOf(TmdbRow.TRENDING_WEEK to "本周热门", TmdbRow.NOW_PLAYING to "正在热映", TmdbRow.ON_THE_AIR to "正在播出的剧")
        private const val SEARCH_LIMIT = 100
        private const val HERO_COUNT = 8
        private val HOME_TMDB_ROWS = listOf(
            TmdbRow.NOW_PLAYING to "正在热映",
            TmdbRow.ON_THE_AIR to "正在播出",
            TmdbRow.TRENDING_WEEK to "本周趋势",
            TmdbRow.ANIME_TODAY to "今日动漫",
            TmdbRow.TOP_RATED_TV to "高分剧集",
        )
        private const val WEBDAV_PASSWORD = "webdav.password"
        private const val WEBDAV_PASSPHRASE = "webdav.passphrase"

        fun ratingLabel(source: uniffi.viora_engine.RatingSource) = when (source) {
            uniffi.viora_engine.RatingSource.IMDB -> "IMDb"
            uniffi.viora_engine.RatingSource.ROTTEN_TOMATOES -> "烂番茄"
            uniffi.viora_engine.RatingSource.METACRITIC -> "Metacritic"
            uniffi.viora_engine.RatingSource.TRAKT -> "Trakt"
        }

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
        /** LAN sync failures are already worded for people: the part after the category. */
        fun lanMessage(failure: Throwable): String =
            (failure.message ?: "").substringAfter(": ", failure.message ?: "").ifEmpty { describe(failure) }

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

        /** A side server answers sign-in within this, or the search goes on without it. */
        private const val SIDE_TIMEOUT_MS = 8_000L
        /** Another server's index is refreshed before a search when older than this. */
        private const val SIDE_INDEX_MAX_AGE_MS = 6 * 60 * 60 * 1000L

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
