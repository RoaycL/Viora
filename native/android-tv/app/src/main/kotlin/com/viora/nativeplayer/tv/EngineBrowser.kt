package com.viora.nativeplayer.tv

import uniffi.viora_engine.ClientIdentity
import uniffi.viora_engine.EngineException
import uniffi.viora_engine.FfiConverterTypeServerAccount
import uniffi.viora_engine.ItemKind
import uniffi.viora_engine.MediaLibrary
import uniffi.viora_engine.MediaItem
import uniffi.viora_engine.MediaSource
import uniffi.viora_engine.Header
import uniffi.viora_engine.PlaybackInfo
import uniffi.viora_engine.PlaybackRequest
import uniffi.viora_engine.PlexPin
import uniffi.viora_engine.plexCheckPin
import uniffi.viora_engine.plexCreatePin
import uniffi.viora_engine.StreamKind
import uniffi.viora_engine.PlaybackRun
import uniffi.viora_engine.ResumeCopy
import uniffi.viora_engine.ServerAccount
import uniffi.viora_engine.ServerKind
import java.io.File
import java.util.concurrent.ConcurrentHashMap
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Deferred
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.job
import kotlinx.coroutines.withContext
import kotlinx.coroutines.async
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import org.json.JSONArray
import uniffi.viora_engine.LanImportHandler
import uniffi.viora_engine.LanImportReply
import uniffi.viora_engine.LanReceiver
import uniffi.viora_engine.LanTarget
import org.json.JSONObject
import uniffi.viora_engine.SettingsSection
import uniffi.viora_engine.SyncSection
import uniffi.viora_engine.settingsGet
import uniffi.viora_engine.syncApplyPayload
import uniffi.viora_engine.syncBuildPayload
import uniffi.viora_engine.ServerRecord
import uniffi.viora_engine.Store
import android.os.SystemClock
import android.util.Log
import uniffi.viora_engine.SegmentConfig
import uniffi.viora_engine.SegmentType
import uniffi.viora_engine.SkipSegment
import uniffi.viora_engine.segmentConfigDefaults
import uniffi.viora_engine.SyncAction
import uniffi.viora_engine.SyncHost
import uniffi.viora_engine.SyncOutcome
import uniffi.viora_engine.WebDavConfig
import uniffi.viora_engine.syncMergeServers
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
import uniffi.viora_engine.DanmakuReport
import uniffi.viora_engine.danmakuBuiltinAvailable
import uniffi.viora_engine.danmakuChoice
import uniffi.viora_engine.danmakuReport
import uniffi.viora_engine.danmakuTarget

// UniFFI guards the receiver against concurrent close(), but lowers object arguments
// by cloning their raw handles. Own a separate reference before passing an account
// as an argument so a logout cannot free it between the ownership check and the call.
internal fun ServerAccount.retainForCall(): ServerAccount =
    callWithHandle(FfiConverterTypeServerAccount::lift)

internal val PlayerSource.resumeRuntimeMs: Long?
    get() = source.runtimeMs?.takeIf { it > 0 } ?: item.runtimeMs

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
    val deviceName: String,
    /** Passwords, session tokens and WebDAV / danmaku secrets; the Keystore on a device. */
    internal val secrets: SecretVault = MemoryVault(),
    private val handheld: Boolean = false,
    private val stablePrefs: File? = null,
    stableVault: (() -> Map<String, String>)? = null,
    internal val playbackWarning: (String) -> Unit = {},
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
        val serverId: String,
        val accountScope: String,
        /** True once the server transcodes because this device could not decode the file. */
        val transcoded: Boolean = false,
        val item: MediaItem? = null,
        val downloadId: String? = null,
        val downloadedCommentsAt: Long? = null,
        val restored: ServerAccount? = null,
    ) {
        val offline get() = downloadId != null
    }

    /** An external subtitle file; embedded ones the player finds in the stream itself. */
    data class Subtitle(
        val url: String, val mimeType: String, val language: String?, val label: String, val isDefault: Boolean,
        val streamIndex: Int? = null,
    )

    // Opening the store creates it. Only a clean takeover can arm recovery,
    // never a later launch with an old preferences file beside a native DB.
    private val firstUpgrade = stablePrefs != null && !File(storePath).exists() && stablePrefs.isFile
    internal val store = Store.open(storePath).also {
        if (firstUpgrade) it.setSetting(STABLE_PENDING, "1")
    }
    // Import before deviceId() creates a new identity. The old parental PIN
    // depends on that ID and must work on the very first native screen.
    private var migrationNotice = try {
        stableVault?.let { importStableOnce(it) }
    } catch (failure: Exception) {
        Log.w("VioraEngine", "operation=stable_import outcome=failed errorCode=${failure.javaClass.simpleName}")
        "旧版配置未完整导入，请重启重试。若登录信息缺失，请重新登录"
    }

    fun takeMigrationNotice() = migrationNotice.also { migrationNotice = null }

    internal val identity = ClientIdentity(
        clientName = if (handheld) "Viora Android" else "Viora TV",
        deviceName = deviceName,
        installId = store.deviceId(),
        appVersion = appVersion,
        userAgent = if (handheld) "Viora/$appVersion (Android)" else "Viora/$appVersion (Android TV)",
    )
    /** Proxy, UA, TMDB, subtitles, ratings, kids mode: the stable app's settings, kept in the engine. */
    val settings = EngineSettings(store, secrets, store.deviceId()).also { it.applyParental() }
    val options = PlaybackOptions(settings)

    internal class Opened(val account: ServerAccount, val userId: String?)

    /** Every server signed in now, by id. All are equal; [serverId] is only the one opened last. */
    private val opened = ConcurrentHashMap<String, Opened>()
    /** Sign-ins under way: whoever asks for a server meanwhile waits for the same one. */
    private val opening = HashMap<String, Deferred<Opened?>>()
    /** Serialize short local commits, never a network call. Acquire before opening when both are needed. */
    internal val serverWrites = Any()
    /** Reconnecting the same user creates a new account even when the scope stays the same. */
    private val indexing = HashMap<Pair<ServerAccount, String>, Deferred<Unit>>()
    /** Sign-ins and index reads go on when the page that asked for them is gone. */
    internal val work = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val playbackInfos = PlaybackInfoCache<PlaybackInfo>(work, SystemClock::elapsedRealtime) { it.sources.isNotEmpty() }

    /** The server opened last: the home page starts with it and its versions come first. */
    @Volatile var serverId: String? = null
        private set
    /** Servers whose index was brought up to date in this session. */
    internal val indexed: MutableSet<String> = ConcurrentHashMap.newKeySet()
    internal val lineSamples = ConcurrentHashMap<String, LineSample>()
    /** Tested since the start, and no line answered. */
    internal val offline: MutableSet<String> = ConcurrentHashMap.newKeySet()
    /** Servers skipped because they stopped answering, and when to check them again (EngineReachability.kt). */
    internal val reach = uniffi.viora_engine.ServerReachability()
    internal val recheckStarted = java.util.concurrent.atomic.AtomicBoolean(false)
    internal val probedAtStart = java.util.concurrent.atomic.AtomicBoolean(false)
    internal val rechecking = java.util.concurrent.atomic.AtomicBoolean(false)
    internal val foregroundCheckAt = java.util.concurrent.atomic.AtomicLong(0)

    /** Server id to password, for the sync payload and merge. */
    private fun passwords(): HashMap<String, String> = HashMap<String, String>().apply {
        for (record in store.servers()) secrets.read(PW + record.id)?.let { put(record.id, it) }
    }

    private fun section(section: SettingsSection): JSONObject =
        settingsGet(store, section)?.let { runCatching { JSONObject(it) }.getOrNull() } ?: JSONObject()

    /** What the sync and merge read from the vault: `server.<id>` passwords and the shared keys. */
    private fun syncSecrets(): HashMap<String, String> = HashMap<String, String>().apply {
        for (key in secrets.keys()) {
            when {
                key.startsWith(PW) -> secrets.read(key)?.let { put("server." + key.removePrefix(PW), it) }
                key.startsWith(SESSION) -> Unit
                else -> secrets.read(key)?.let { put(key, it) }
            }
        }
    }

    fun lastServer(): Saved? {
        val id = store.setting(LAST_SERVER) ?: return null
        return store.server(id)?.let(::saved)
    }

    /** The line to use: the user's pick, else the fastest measured, else the first (through the proxy when marked). */
    internal fun saved(record: ServerRecord): Saved {
        val line = bestLine(record)
        val address = line?.let { runCatching { lineAddress(it, settings.proxyBase) }.getOrNull() ?: it.url }.orEmpty()
        return Saved(record.kind, address, record.username)
    }

    // A preview or takeover rehearsal never follows the production feed. An explicit
    // latest.json overrides GitHub on a production install and can be cleared to restore it.
    val hasUpdateSource get() = BuildConfig.GITHUB_UPDATES || updateManifest.isNotBlank()
    val updateSourceLabel get() = if (updateManifest.isNotBlank()) hostOf(updateManifest) ?: "自定义地址"
        else if (BuildConfig.GITHUB_UPDATES) "GitHub · RoaycL/Viora" else "未配置，暂不检查更新"
    val updateManifestHint get() = if (BuildConfig.GITHUB_UPDATES) "留空使用 GitHub 发布页" else "留空关闭更新检查"

    var updateManifest: String
        get() = store.setting(UPDATE_MANIFEST).orEmpty()
        set(value) = store.setSetting(UPDATE_MANIFEST, value.trim().ifEmpty { null })

    var updateBeta: Boolean
        get() = store.setting(UPDATE_BETA) == "1"
        set(value) = store.setSetting(UPDATE_BETA, if (value) "1" else null)

    /** A newer package for this TV, or null when up to date. */
    suspend fun checkUpdate(abi: String?): UpdateInfo? {
        val manifest = updateManifest
        require(BuildConfig.GITHUB_UPDATES || manifest.isNotBlank()) { "还没有填更新地址" }
        val current = checkNotNull(appVersionParse(identity.appVersion)) { "读不出这个版本号：${identity.appVersion}" }
        return updateCheck(identity, UpdateConfig("RoaycL", "Viora", manifest, updateBeta, settings.proxyBase, local(SettingsPage.UPDATE_PROXY)),
            UpdatePlatform.ANDROID, abi, current)
    }

    /** Downloads the package into [dir] and checks its SHA-256; returns the file. */
    suspend fun downloadUpdate(info: UpdateInfo, dir: java.io.File, progress: (Long, Long?) -> Unit): java.io.File =
        java.io.File(updateDownload(identity, info, settings.proxyBase, dir.absolutePath, object : UpdateProgress {
            override fun progress(received: Long, total: Long?) = progress(received, total)
        }))

    /** The WebDAV form as last used; the password and passphrase are in the vault. */
    fun webDav(strict: Boolean = false): WebDavConfig {
        fun credential(key: String) = (if (strict) secrets.read(key) else secrets.get(key)).orEmpty()
        val saved = section(SettingsSection.WEBDAV)
        fun text(key: String, default: String = "") = saved.optString(key, default).ifEmpty { default }
        return WebDavConfig(
            url = text("url"), path = text("path", "Viora/viora-config.json"), username = text("username"),
            password = credential(WEBDAV_PASSWORD), passphrase = credential(WEBDAV_PASSPHRASE),
        )
    }

    /**
     * 从稳定版导入: the takeover package (same application ID as the stable app) inherits the
     * stable app's data folder, so its shared_preferences file sits next to ours. Servers,
     * settings and play times come over once; existing ones stay. Passwords, sign-ins and keys come
     * from [vault], the stable app's credential store; a server without any asks at sign-in.
     * Returns null when there is nothing to import or it was done before.
     */
    fun importStableOnce(vault: () -> Map<String, String> = { emptyMap() }): String? {
        val prefs = stablePrefs ?: return null
        if (store.setting(STABLE_PENDING) != "1" || store.setting(STABLE_IMPORTED) != null || !prefs.isFile) return null
        val summary = store.importFlutterPrefs(prefs.readText(), vault())
        var moved = 0
        val signedIn = HashSet<String>()
        val wanting = HashSet<String>()
        for (secret in summary.secrets) {
            val value = secret.value
            val server = secret.serverId
            if (secret.field == "token") {
                // Still signed in where the stable app was; a refused token falls back to the password.
                val user = server?.let(store::server)?.userId
                if (!value.isNullOrEmpty() && !user.isNullOrEmpty() && savedSession(server, strict = true) == null) {
                    keepSession(server, user, value)
                    check(savedSession(server, strict = true) == (user to value)) { "旧版登录信息保存失败，请重新登录" }
                    signedIn += server
                }
                continue
            }
            val key = when (secret.field) {
                "password" -> secret.serverId?.let { PW + it }
                "webdav_password" -> WEBDAV_PASSWORD
                "webdav_passphrase" -> WEBDAV_PASSPHRASE
                "opensubtitles_password" -> EngineSettings.OS_PASSWORD
                "tmdb_api_key" -> EngineSettings.TMDB_KEY
                "assrt_token" -> EngineSettings.ASSRT_TOKEN
                "danmaku_servers" -> EngineSettings.DANMAKU_SERVERS
                else -> secret.field.takeIf { it.startsWith("segments.") || it.startsWith("ratings.") }
            } ?: continue
            if (!value.isNullOrEmpty()) {
                if (secrets.read(key).isNullOrEmpty()) {
                    secrets.put(key, value)
                    check(secrets.read(key) == value) { "旧版凭据保存失败，请检查设备密钥库" }
                    moved++
                }
            } else if (secret.field == "password" && server != null) {
                wanting += server
            }
        }
        // The sign-in form opens on an imported server, so only its password may be missing.
        if (store.setting(LAST_SERVER) == null) store.servers().firstOrNull()?.let { store.setSetting(LAST_SERVER, it.id) }
        store.setSetting(STABLE_IMPORTED, "1")
        if (summary.serversAdded == 0u && summary.settings == 0u && summary.playTimes == 0u && moved == 0) return null
        val parts = mutableListOf("服务器 ${summary.serversAdded} 台", "设置 ${summary.settings} 项")
        if (summary.playTimes > 0u) parts += "播放时间 ${summary.playTimes} 条"
        if (moved > 0) parts += "$moved 个密码或 Key"
        var text = "已从旧版导入：" + parts.joinToString("，")
        // Some have no password at all (Plex, or an account without one): being signed in is enough.
        val missing = (wanting - signedIn).size
        Log.i("VioraEngine", "operation=stable_import outcome=done servers=${summary.serversAdded} credentials=$moved missing=$missing")
        if (missing > 0) text += "。$missing 台服务器的密码没能读出来，登录时再输一次"
        return text
    }

    // The config marker alone can predate this migration. Resume only work
    // explicitly started by this upgrade, and only after credentials are safe.
    fun stableMediaPending() = stablePrefs != null && store.setting(STABLE_PENDING) == "1" &&
        store.setting(STABLE_IMPORTED) != null && store.setting(STABLE_MEDIA) == null

    @Synchronized fun importStableMediaOnce(index: File, roots: List<String>): String? {
        val prefs = stablePrefs ?: return null
        if (!stableMediaPending()) return null
        val result = store.importLegacyMedia(prefs.absolutePath, index.absolutePath, roots)
        if (store.setting(STABLE_MEDIA) != null) store.setSetting(STABLE_PENDING, null)
        return result
    }

    /** WebDAV sync by hand and by itself. */
    val webDavSync = WebDavRunner(this)

    /** What this device would send: [sections] with their keys and passwords. */
    internal fun payload(sections: List<SyncSection> = SyncSection.entries): String =
        syncBuildPayload(store, sections, syncSecrets(), "${if (handheld) "Android" else "Android TV"} · ${options.deviceName.ifEmpty { deviceName }}")

    internal val host = object : SyncHost {
        override fun payload(): String = this@EngineBrowser.payload()

        override fun apply(remote: String, replaceServers: Boolean): String = synchronized(serverWrites) {
            val applied = syncApplyPayload(store, remote, syncSecrets(), replaceServers)
            try {
                val updates = buildMap<String, String?> {
                    // sync_apply_payload includes both changed and removed server credentials.
                    for ((key, value) in applied.secrets) {
                        if (key.startsWith("server.")) {
                            val id = key.removePrefix("server.")
                            put(PW + id, value)
                            put(SESSION + id, null)
                        } else put(key, value)
                    }
                }
                if (updates.isNotEmpty()) secrets.putAll(updates)
                applied.summary.ifEmpty { "没有变化" }
            } finally {
                // The engine may already have committed new server identities.
                reconnect()
                settings.applyParental()
            }
        }
    }

    /**
     * 局域网接收配置 (the stable app's protocol): a phone browser or another Viora sends
     * servers and settings with the code on screen. Merged like a sync, servers kept.
     * [changed] runs on a background thread when the code changes or it closes;
     * [imported] with the summary after each import.
     */
    suspend fun lanReceive(changed: () -> Unit, imported: (String) -> Unit): LanReceiver =
        uniffi.viora_engine.lanReceive("Viora · ${options.deviceName.ifEmpty { deviceName }}", identity.appVersion, object : LanImportHandler {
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

    suspend fun lanSend(address: String, code: String, sections: List<SyncSection>): String {
        if (sections.isEmpty()) throw FormException("请至少选择一项发送内容")
        return uniffi.viora_engine.lanSend(address, code, payload(sections))
    }

    /** A code to enter at plex.tv/link; [plexToken] tells when it is linked. */
    suspend fun plexPin(): PlexPin = plexCreatePin(identity)

    /** The Plex account token once the code is linked, else null. Pass it as the password. */
    suspend fun plexToken(pin: PlexPin): String? = plexCheckPin(identity, pin.id)

    // ---- 登录 ----

    /** Signs in, saves the server and lists its libraries. A failed sign-in keeps no account. */
    suspend fun signIn(kind: ServerKind, address: String, username: String, password: String): List<MediaLibrary> {
        val url = address.trim().trimEnd('/')
        val user = username.trim()
        val next = ServerAccount(kind, url, user, named())
        try {
            val session = next.login(password)
            val libraries = next.libraries()
            synchronized(serverWrites) {
                val id = checkNotNull(remember(kind, url, user, password)) { "The server was not saved." }
                keepSession(id, session.userId, session.token)
                take(id, next, session.userId)
            }
            return libraries
        } catch (failure: Throwable) {
            next.close()
            throw failure
        }
    }

    private fun keepSession(id: String, userId: String, token: String) =
        secrets.put(SESSION + id, JSONObject().put("userId", userId).put("token", token).toString())

    internal fun savedSession(id: String, strict: Boolean = false): Pair<String, String>? {
        val raw = if (strict) secrets.read(SESSION + id) else secrets.get(SESSION + id)
        val session = raw?.let { runCatching { JSONObject(it) }.getOrNull() } ?: return null
        val user = session.optString("userId")
        val token = session.optString("token")
        return if (user.isNotEmpty() && token.isNotEmpty()) user to token else null
    }

    /** The account of a server signed in now, else null. */
    internal fun accountOf(id: String): ServerAccount? = opened[id]?.account

    /** Puts [account] in place as this server's connection and makes it the server opened last. */
    internal fun take(id: String, account: ServerAccount, userId: String?) {
        synchronized(opening) {
            opening.remove(id)
            connected(id, Opened(account, userId))
        }
        use(id)
    }

    /** Login and session restore share this path. Replaying a failed stop must not delay either. */
    private fun connected(id: String, next: Opened) {
        lineSamples.remove(id)
        indexed.remove(id)
        playbackInfos.clear(id)
        opened.put(id, next)?.account?.close()
        work.launch {
            try {
                val scope = scopeOf(id)
                val count = next.account.retainForCall().use { held ->
                    if (accountOf(id) !== next.account) return@launch
                    store.replayPlayback(id, scope, held)
                }
                if (count > 0) AppLog.write("operation=playback_replay outcome=ok count=$count")
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                if (accountOf(id) !== next.account) return@launch
                val line = "operation=playback_replay outcome=failed errorCode=${failure.javaClass.simpleName}"
                Log.i("VioraEngine", line)
                AppLog.write(line)
                playbackWarning("未能向服务器补交播放进度，下次连接时会重试")
            }
        }
    }

    /** Makes a saved server the one opened last. */
    fun use(id: String) {
        serverId = id
        store.setSetting(LAST_SERVER, id)
    }

    /** The names, the UA or the proxy changed: every server is opened anew with them when it is next needed. */
    internal fun reconnect() = signOut()

    /** Forgets the open connection, not the sign-in: the next use opens it again as the server is saved now. */
    internal fun drop(id: String) = synchronized(serverWrites) {
        lineSamples.remove(id)
        synchronized(opening) {
            opening.remove(id)
            indexed.remove(id)
            playbackInfos.clear(id)
            opened.remove(id)
        }?.account?.close()
    }

    /** Signs the server in without asking (saved session, else saved password) unless it is; null if neither works. */
    internal suspend fun open(id: String): ServerAccount? {
        val asked = synchronized(opening) {
            accountOf(id)?.let { return it }
            opening[id] ?: run {
                // The browser owns the request even if its last waiting page goes away.
                work.async {
                    val found = openSaved(id) ?: return@async null
                    synchronized(opening) {
                        if (opening[id] !== coroutineContext.job) {
                            found.account.close()
                            return@async null
                        }
                        connected(id, found)
                    }
                    found
                }.also { request ->
                    opening[id] = request
                    request.invokeOnCompletion { synchronized(opening) { opening.remove(id, request) } }
                }
            }
        }
        // Never give a stale waiter a different account that subsequently took this ID.
        return asked.await()?.account?.takeIf { it === accountOf(id) }
    }

    /** The server's account, or an error that says what to do. */
    internal suspend fun on(id: String): ServerAccount = open(id) ?: throw FormException(
        when {
            store.server(id) == null -> "服务器不存在"
            hasPassword(id) || savedSession(id) != null -> "连不上「${serverName(id)}」，或者登录已经失效"
            else -> "「${serverName(id)}」没有保存的密码，请在资源库长按它，选「编辑」填上"
        },
    )

    private suspend fun openSaved(id: String): Opened? {
        val attempt = currentCoroutineContext().job
        fun current() = synchronized(opening) { opening[id] === attempt }
        val (record, session) = synchronized(serverWrites) {
            if (!current()) return null
            val record = store.server(id) ?: return null
            record to savedSession(id, strict = true)
        }
        val address = saved(record).address
        if (address.isEmpty()) return null
        session?.let { (user, token) ->
            val next = ServerAccount(record.kind, address, record.username, identityFor(record))
            try {
                restoreSaved(next, id, user, token)
                next.libraries()
                // The token had run out and the engine signed in again: keep the new one.
                next.session()?.takeIf { it.token != token && it.userId == user }?.let { fresh ->
                    synchronized(serverWrites) { if (current()) keepSession(record.id, fresh.userId, fresh.token) }
                }
                return Opened(next, user)
            } catch (expired: EngineException.AuthRejected) {
                next.close()
                synchronized(serverWrites) {
                    if (!current()) return null
                    forgetSession(id)
                }
            } catch (failure: Exception) {
                next.close()
                if (failure is CancellationException) throw failure
                Log.i("VioraEngine", "restore: ${failure.javaClass.simpleName}")
                unreached(id, failure, "restore")
                // A server that is down must not be asked for a password login as well.
                if (reachFailure(failure)) return null
            }
        }
        val password = synchronized(serverWrites) {
            if (!current()) return null
            secrets.read(PW + id)
        } ?: return null
        val next = ServerAccount(record.kind, address, record.username, identityFor(record))
        return try {
            val session = next.login(password)
            synchronized(serverWrites) {
                // A late automatic login must not overwrite a replacement account.
                if (!current()) {
                    next.close()
                    return null
                }
                keepSession(record.id, session.userId, session.token)
                Opened(next, session.userId)
            }
        } catch (failure: Exception) {
            next.close()
            if (failure is CancellationException || failure is FormException) throw failure
            Log.i("VioraEngine", "sign-in: ${failure.javaClass.simpleName}")
            unreached(id, failure, "login")
            null
        }
    }

    /** The last server signed in, when none is yet. False when nothing saved works. */
    suspend fun ready(): Boolean {
        val visible = visibleServers().map { it.id }
        serverId?.let { if (it in visible && accountOf(it) != null) return true }
        val order = listOfNotNull(store.setting(LAST_SERVER)?.takeIf { it in visible }) + visible
        for (id in order.distinct()) if (open(id) != null) {
            use(id)
            return true
        }
        return false
    }

    /**
     * Restores a saved session and hands the engine the saved password, so a token that stops
     * working later signs in again by itself (the stable app's 401 → login → retry).
     */
    internal suspend fun restoreSaved(account: ServerAccount, id: String, user: String, token: String) {
        account.restore(user, token)
        secrets.get(PW + id)?.takeIf { it.isNotEmpty() }?.let { account.rememberPassword(it) }
    }

    fun hasPassword(id: String) = !secrets.get(PW + id).isNullOrEmpty()
    fun passwordOf(id: String) = secrets.get(PW + id).orEmpty()
    internal fun keepPassword(id: String, password: String?) = secrets.put(PW + id, password)
    internal fun forgetSession(id: String) = secrets.put(SESSION + id, null)

    // ---- what the servers are told ----

    /** 「Viora TV」 and the TV's name, unless 设置 has others. */
    internal fun named() = identity.copy(
        clientName = options.clientName.ifEmpty { identity.clientName }, deviceName = options.deviceName.ifEmpty { deviceName },
    )

    private fun playbackAgent(record: ServerRecord?) = record?.userAgent?.ifEmpty { null } ?: settings.userAgent.ifEmpty { identity.userAgent }

    /**
     * API and picture requests keep Viora's own UA unless 设置 says otherwise; 飞牛 signs its cloud
     * links for the UA that asked, so there both are always the same.
     */
    internal fun identityFor(record: ServerRecord) =
        if (record.kind == ServerKind.FNOS || options.uaForApi) named().copy(userAgent = playbackAgent(record)) else named()

    /** A stream's request with the 播放 UA of its server. */
    internal fun forPlayback(id: String, request: PlaybackRequest) = request.copy(
        headers = request.headers.filterNot { it.name.equals("User-Agent", true) } + Header("User-Agent", playbackAgent(store.server(id))),
    )

    // ---- 本机索引 ----

    /** A synced user id keeps an index bound. Only a local sign-in can put it on screen. */
    internal fun indexScopes(readable: MutableMap<String, String>? = null): Map<String, String> = buildMap {
        for (record in store.servers()) {
            if (!record.indexEnabled) continue
            val active = opened[record.id]
            val local = active?.userId ?: savedSession(record.id)?.first
            val user = local ?: record.userId
            if (active == null && user.isNullOrEmpty()) continue
            val scope = accountScope(record.id, record.kind, record.username, user)
            put(record.id, scope)
            if (!local.isNullOrEmpty()) readable?.put(record.id, scope)
        }
    }

    internal fun scopeOf(id: String): String = store.server(id)?.let(::scopeOf).orEmpty()

    internal fun scopeOf(record: ServerRecord): String = accountScope(record.id, record.kind, record.username,
        opened[record.id]?.userId ?: savedSession(record.id)?.first ?: record.userId)

    /** A suspended operation must still belong to the account that supplied the item. */
    internal fun requireOwner(id: String, scope: String?, account: ServerAccount? = accountOf(id)) {
        if (account == null || scope.isNullOrEmpty() || scope != scopeOf(id) || account !== accountOf(id)) {
            throw FormException("服务器账号已切换，请使用原账号重新选择影片")
        }
    }

    internal fun playbackInfoCache(): PlaybackInfoCache<PlaybackInfo>? {
        if (options.preload) return playbackInfos
        playbackInfos.clear()
        return null
    }

    internal fun selectedSource(info: PlaybackInfo, sourceId: String): MediaSource =
        info.sources.firstOrNull { it.id == sourceId } ?: throw FormException("所选版本已不可用，请重新选择版本")

    /** Brings one signed-in server's index up to date; at most once a session unless [force]. */
    internal suspend fun ensureIndex(id: String, force: Boolean = false) {
        val account = accountOf(id) ?: throw FormException("服务器已断开，请重新登录后更新索引")
        val scope = scopeOf(id)
        if (force) return updateIndex(id, account, scope, true)
        // The browser owns the sync. Leaving one page only cancels its wait.
        val key = account to scope
        val pending = synchronized(indexing) {
            indexing[key]?.takeUnless { it.isCompleted } ?: work.async {
                updateIndex(id, account, scope, false)
            }.also { task ->
                indexing[key] = task
                task.invokeOnCompletion { synchronized(indexing) { indexing.remove(key, task) } }
            }
        }
        pending.await()
        requireOwner(id, scope, account)
    }

    private suspend fun updateIndex(id: String, account: ServerAccount, scope: String, force: Boolean) {
        val scopes = indexScopes()
        if (id !in scopes) throw FormException("当前服务器没有启用索引")
        requireOwner(id, scope, account)
        if (!force && id in indexed && store.indexSyncedAt(id) != null) return
        // Every known server stays bound, so one server's sync keeps the others' indexes.
        store.bindIndexAccounts(scopes)
        val result = account.retainForCall().use { held ->
            requireOwner(id, scope, account)
            syncIndex(store, held, id, scope, force)
        }
        synchronized(opening) {
            if (!result.written || account !== accountOf(id) || scope != scopeOf(id)) {
                throw FormException("账号已变更或已有新的同步请求，本次索引未生效")
            }
            indexed += id
        }
        count(id)
    }

    // ---- 本机开关（不同步） ----

    fun local(key: String, fallback: Boolean = false) = store.setting("local.$key")?.let { it == "1" } ?: fallback
    fun setLocal(key: String, value: Boolean) = store.setSetting("local.$key", if (value) "1" else "0")
    fun localText(key: String) = store.setting("local.$key").orEmpty()
    fun setLocalText(key: String, value: String) = store.setSetting("local.$key", value)

    // ---- TMDB ----

    internal fun tmdbConfig(): TmdbConfig {
        val tmdb = settings.tmdb
        val kids = settings.parental()
        return TmdbConfig(
            apiKey = tmdb.apiKey,
            baseUrl = tmdb.baseUrl,
            proxyBase = if (tmdb.useProxy) settings.proxyBase else "",
            kidsMaxAge = kids.maxAge.takeIf { kids.enabled },
            utcOffsetMinutes = java.util.TimeZone.getDefault().getOffset(System.currentTimeMillis()) / 60_000,
        )
    }

    /** A TMDB image address (no headers needed). */
    fun tmdbImage(path: String, size: String): String = uniffi.viora_engine.tmdbImageUrl(tmdbConfig(), path, size)

    internal fun subtitleSearch(): SubtitleSearch {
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
        // The sources know an episode by its series' ids and its numbers, never by the episode's own id.
        val title = if (!episode) item else item.seriesId?.takeUnless { playback.offline }?.let { quietly { accountOf(playback.serverId)?.item(it) } }
        val query = SubtitleQuery(
            title = if (episode) item.seriesName ?: title?.name ?: item.name else item.name,
            originalTitle = title?.originalTitle,
            year = title?.year,
            tmdbId = title?.tmdbId?.toLongOrNull(),
            imdbId = title?.imdbId,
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
        DOWNLOADERS.getOrPut(storePath) {
            Downloads(store, dir.absolutePath).also { queue ->
                store.setting(SPEED_LIMIT)?.toUIntOrNull()?.let(queue::setSpeedLimit)
            }
        }
    }

    private val downloadHolds = DownloadHolds(work)
    private val downloadPolicy = Mutex()

    fun setDownloadPlayer(owner: Any, online: Boolean, dir: () -> File) {
        downloadHolds.set(owner, online) { playing ->
            val queue = downloads(dir())
            downloadPolicy.withLock {
                // Rust tracks an open player independently of the preference. Initialize
                // the policy before the first hold, never in a detached startup task.
                if (playing) queue.setPauseWhilePlaying(pauseWhilePlaying)
                queue.setPlaying(playing)
            }
        }
    }

    /** Playing goes first: downloads wait while a film from a server is on. */
    val pauseWhilePlaying get() = store.setting(PAUSE_WHILE_PLAYING) != "0"

    suspend fun setPauseWhilePlaying(on: Boolean, dir: java.io.File) = downloadPolicy.withLock {
        withContext(Dispatchers.IO) {
            store.setSetting(PAUSE_WHILE_PLAYING, if (on) "1" else "0")
            downloads(dir).setPauseWhilePlaying(on)
        }
    }

    /** MB a second; 0 = as fast as it goes. */
    fun setSpeedLimit(limit: UInt, dir: java.io.File) {
        store.setSetting(SPEED_LIMIT, limit.toString())
        downloads(dir).setSpeedLimit(limit)
    }

    /** Only the transport changes. Keep the server, item and source for progress and extras. */
    fun offline(entry: DownloadEntry): Playback = Playback(
        title = caption(entry.item) + " · 已下载",
        url = java.io.File(entry.path).toURI().toString(),
        headers = emptyMap(),
        startMs = entry.positionMs.takeUnless { entry.played } ?: 0L,
        source = entry.source,
        playSessionId = null,
        subtitles = entry.attachments.filter { it.state == uniffi.viora_engine.AttachmentState.READY }
            .sortedBy { it.role.ordinal }.mapNotNull { saved ->
                val mime = subtitleMime(saved.codec) ?: return@mapNotNull null
                val path = saved.localPath ?: return@mapNotNull null
                val main = saved.role == uniffi.viora_engine.AttachmentRole.PRIMARY
                Subtitle(java.io.File(path).toURI().toString(), mime, saved.language, if (main) "离线主字幕" else "离线副字幕", main)
            },
        downloadedCommentsAt = entry.addedMs.takeIf { entry.attachments.any { a ->
            a.role == uniffi.viora_engine.AttachmentRole.DANMAKU && a.state == uniffi.viora_engine.AttachmentState.READY
        } },
        item = entry.item,
        serverId = entry.serverId,
        accountScope = entry.account,
        downloadId = entry.id,
    )

    // A cold player can restore saved credentials locally without a network probe.
    // This private handle belongs to the viewing, never to the browser's login map.
    internal suspend fun restoreForPlayback(what: Playback): ServerAccount? {
        if (!what.offline || accountOf(what.serverId) != null) return null
        val record = store.server(what.serverId) ?: return null
        val (user, token) = savedSession(record.id) ?: return null
        if (scopeOf(record) != what.accountScope) return null
        val account = quietly { ServerAccount(record.kind, saved(record).address, record.username, identityFor(record)) } ?: return null
        try {
            restoreSaved(account, record.id, user, token)
            return account
        } catch (failure: Exception) {
            account.close()
            if (failure is CancellationException) throw failure
            return null
        }
    }

    internal fun playbackAccount(what: Playback): ServerAccount? {
        val account = accountOf(what.serverId)
        if (!what.offline) requireOwner(what.serverId, what.accountScope, account)
        else if (what.item == null || !allowsDownload(what.serverId, what.accountScope, what.item))
            throw FormException("此下载不属于当前账号，或已被家长模式隐藏")
        return account ?: what.restored
    }

    internal fun resumePosition(o: PlayerSource): Long =
        store.resumeAcross(listOf(ResumeCopy(o.accountScope, o.item.id, o.item.userData, true, o.resumeRuntimeMs)))

    /** Versions of one server item share a bookmark. Let the engine compare the copies. */
    internal fun resumeAcross(options: List<PlayerSource>, chosen: PlayerSource?): Long =
        store.resumeAcross(options.filter {
            chosen == null || chosen.sameItem(it) || uniffi.viora_engine.samePlaybackItem(chosen.item, it.item, true)
        }.distinctBy { it.accountScope to it.item.id }.map {
            val selected = chosen?.takeIf(it::sameItem)
            val version = selected ?: it
            ResumeCopy(it.accountScope, it.item.id, version.item.userData, selected != null, version.resumeRuntimeMs)
        })

    /** Opens one version for playback. Every server's file starts where [startMs] says, else at its own place. */
    suspend fun playback(chosen: PlayerSource, startMs: Long? = null, prepared: Playback? = null, downloadId: String? = null): Playback {
        require(startMs == null || startMs >= 0) { "startMs must be non-negative or null to resume" }
        val local = localCopy(chosen.serverId, chosen.item.id, chosen.accountScope, chosen.source.id)
            ?.takeIf { downloadId != null || chosen.item.matchesEpisodeCopy(it.item) }
        if (downloadId != null && local?.id != downloadId) throw FormException("此下载已删除或账号已切换，请刷新")
        if (local != null) return offline(local).let { it.copy(startMs = startMs ?: it.startMs) }
        if (prepared != null && !prepared.offline && prepared.serverId == chosen.serverId && prepared.accountScope == chosen.accountScope &&
            prepared.source.itemId == chosen.item.id && prepared.source.id == chosen.source.id) {
            requireOwner(chosen.serverId, chosen.accountScope)
            return prepared.copy(startMs = startMs ?: prepared.startMs)
        }
        val account = on(chosen.serverId)
        requireOwner(chosen.serverId, chosen.accountScope, account)
        val started = SystemClock.elapsedRealtime()
        val cached = playbackInfoCache()?.take(chosen.serverId, chosen.accountScope, chosen.item.id, account)
        // A prepared answer that failed or came back empty is asked for again, never shown as an error.
        val reused = cached?.let {
            try { it.await().takeIf { info -> info.sources.isNotEmpty() } }
            catch (e: kotlinx.coroutines.CancellationException) { throw e }
            catch (e: Exception) { null }
        }
        val info = reused ?: account.playbackInfo(chosen.item.id, true)
        val elapsed = SystemClock.elapsedRealtime() - started
        AppLog.write("operation=playback playbackInfoMs=$elapsed cache=${if (reused == null) "miss" else "hit"}")
        requireOwner(chosen.serverId, chosen.accountScope, account)
        return playbackRequest(chosen, startMs, account, info)
    }

    /** Test a different transport with a temporary account. The saved route and active login never change. */
    internal suspend fun playbackOnLine(chosen: PlayerSource, lineId: String, at: Long): Playback {
        require(at >= 0) { "播放位置不能为负数" }
        val id = chosen.serverId
        val active = on(id)
        requireOwner(id, chosen.accountScope, active)
        val server = store.server(id) ?: throw FormException("服务器已移除")
        val line = server.lines.firstOrNull { it.id == lineId } ?: throw FormException("线路已移除，请重新选择")
        val (user, token) = savedSession(id) ?: throw FormException("请先登录服务器")
        if (accountScope(id, server.kind, server.username, user) != chosen.accountScope)
            throw FormException("服务器账号已切换，请重新登录")
        val address = lineAddress(line, settings.proxyBase)
        return ServerAccount(server.kind, address, server.username, identityFor(server)).use { temp ->
            restoreSaved(temp, id, user, token)
            val info = temp.playbackInfo(chosen.item.id, true)
            val what = playbackRequest(chosen, at, temp, info)
            requireOwner(id, chosen.accountScope, active)
            what
        }
    }

    private suspend fun playbackRequest(chosen: PlayerSource, startMs: Long?, account: ServerAccount, info: PlaybackInfo): Playback {
        val source = selectedSource(info, chosen.source.id)
        val request = forPlayback(chosen.serverId, account.streamRequest(source, info.playSessionId))
        val subtitles = source.streams.filter { it.kind == StreamKind.SUBTITLE && it.isExternal }.mapNotNull { stream ->
            val mime = subtitleMime(stream.codec) ?: return@mapNotNull null
            account.subtitleRequest(source, stream)?.let {
                Subtitle(it.url, mime, stream.language, stream.title ?: stream.language ?: "外挂字幕 ${stream.index}", stream.isDefault, stream.index)
            }
        }
        requireOwner(chosen.serverId, chosen.accountScope)
        return Playback(
            title = PlayerRules.title(chosen.item),
            url = request.url,
            headers = request.headers.associate { it.name to it.value },
            startMs = startMs ?: resumePosition(chosen.copy(source = source)),
            source = source,
            playSessionId = info.playSessionId,
            subtitles = subtitles,
            serverId = chosen.serverId,
            item = chosen.item,
            accountScope = chosen.accountScope,
        )
    }

    /**
     * Intro / recap / credits / preview times for what is playing: the server's markers,
     * the online databases chosen in 设置 → 片头片尾, then chapter names. Cached in the store.
     */
    suspend fun segments(playback: Playback, durationMs: Long, config: SegmentConfig = settings.segmentConfig()): List<SkipSegment> {
        val item = playback.item ?: return emptyList()
        val account = playbackAccount(playback) ?: return emptyList()
        if (playback.offline) {
            val cached = account.cachedSegments(store, item, playback.source.id, durationMs, config)
            if (cached.isNotEmpty()) return cached
        }
        val result = account.segments(store, item, playback.source.id, durationMs, config)
        for (failure in result.failures) Log.i("VioraEngine", "segments: ${failure.provider} ${failure.kind}")
        return result.segments
    }

    /** A server test can finish after a sync replaced or reordered the list. */
    internal fun editDanmaku(expected: List<String>? = null, change: EngineSettings.Danmaku.() -> EngineSettings.Danmaku) =
        synchronized(serverWrites) {
            val current = settings.danmaku
            if (expected != null && current.servers != expected) throw FormException("弹幕源已变更，请重新打开设置")
            settings.danmaku = current.change()
        }

    /** The danmaku servers in use, or null when none is set. */
    internal fun danmakuConfig(): DanmakuConfig? {
        val s = settings.danmaku
        val active = s.activeServers
        if (active.isEmpty() && !(s.useBuiltin && danmakuBuiltinAvailable())) return null
        val o = options
        return DanmakuConfig(active, s.useBuiltin, o.convert, o.colors, o.blockWords, o.searchBlockWords, o.danmakuCount)
    }

    /** Keep source outcomes even without a playable track. Null means off or unavailable. */
    suspend fun danmaku(playback: Playback, rematch: Boolean = false, retry: List<String> = emptyList(),
        manual: Boolean = false): Pair<DanmakuReport, Long>? {
        val item = playback.item ?: return null
        val target = danmakuTarget(playback.serverId, item)
        if (!rematch && retry.isEmpty()) {
            if (!manual && !settings.danmaku.enabled) return null
            if (playback.downloadId != null && playback.downloadedCommentsAt != null) {
                val track = store.downloadComments(playback.downloadId, playback.downloadedCommentsAt)
                return DanmakuReport(track, emptyList()) to (danmakuChoice(store, target.key)?.shiftMs ?: 0L)
            }
        }
        val config = danmakuConfig() ?: return null
        val report = danmakuReport(store, config, target, rematch, retry)
        return report to (danmakuChoice(store, target.key)?.shiftMs ?: 0L)
    }

    /**
     * The same version, transcoded by the server to H.264/AAC. The stream starts at
     * the beginning so side-loaded subtitles stay aligned; the player seeks to [atMs].
     */
    suspend fun transcoded(playback: Playback, atMs: Long): Playback {
        require(!playback.offline) { "Downloaded files cannot be transcoded by a server" }
        require(atMs >= 0) { "atMs must be non-negative" }
        val account = on(playback.serverId)
        requireOwner(playback.serverId, playback.accountScope, account)
        val request = forPlayback(playback.serverId, account.transcodeRequest(playback.source, playback.playSessionId, null, 0L))
        requireOwner(playback.serverId, playback.accountScope, account)
        return playback.copy(
            url = request.url,
            headers = request.headers.associate { it.name to it.value },
            startMs = atMs,
            transcoded = true,
        )
    }

    /** Only a player that is ready to show the title owns a run. Preloading never claims one. */
    internal fun openPlayback(playback: Playback): PlaybackRun {
        // Recheck the account and kids mode after the player has prepared the file.
        val account = playbackAccount(playback)
        return account?.retainForCall().use { held ->
            store.openPlayback(playback.serverId, playback.accountScope, held, playback.source,
                playback.playSessionId, playback.downloadId)
        }
    }

    /** Closes every connection; saved sign-ins stay, and the next use opens them with the settings of then. */
    fun signOut() = synchronized(serverWrites) {
        val previous = synchronized(opening) {
            opening.clear()
            indexed.clear()
            playbackInfos.clear()
            opened.values.toList().also { opened.clear() }
        }
        previous.forEach { it.account.close() }
    }

    override fun close() {
        work.cancel()
        signOut()
        // Cancellation is asynchronous. Cleanup in a child can still need the store.
        work.coroutineContext.job.invokeOnCompletion { store.close() }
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
        private const val STABLE_IMPORTED = "tv.stable_imported"
        private const val STABLE_PENDING = "local.stable_import_pending"
        private const val STABLE_MEDIA = "stable.localMedia.v1"
        internal const val PW = "pw."
        internal const val SESSION = "session."
        private val DOWNLOADERS = HashMap<String, Downloads>()
        private const val SPEED_LIMIT = "downloads.speed_limit"
        private const val PAUSE_WHILE_PLAYING = "downloads.pause_while_playing"
        internal const val WEBDAV_PASSWORD = "webdav.password"
        internal const val WEBDAV_PASSPHRASE = "webdav.passphrase"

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
            if (failure is FormException) return failure.message.orEmpty()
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

/** An online player holds the shared queue until its last Activity closes. */
internal class DownloadHolds(private val scope: CoroutineScope) {
    private val owners = HashSet<Any>()
    private var pending: Job? = null

    @Synchronized
    fun set(owner: Any, active: Boolean, apply: suspend (Boolean) -> Unit) {
        val wasHeld = owners.isNotEmpty()
        if (active) owners.add(owner) else owners.remove(owner)
        if (wasHeld == owners.isNotEmpty()) return
        // Link before dispatch. IO workers can start in any order and setPlaying can suspend.
        val previous = pending
        pending = scope.launch {
            previous?.join()
            try {
                apply(active)
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                AppLog.write("operation=download stage=playback_hold active=$active outcome=failed errorCode=${failure.javaClass.simpleName}")
            }
        }
    }
}
