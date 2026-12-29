package com.viora.nativeplayer.tv

import java.net.Inet4Address
import java.net.InetAddress
import java.net.NetworkInterface
import java.net.ServerSocket
import java.security.MessageDigest
import java.security.SecureRandom
import java.text.SimpleDateFormat
import java.util.ArrayDeque
import java.util.Date
import java.util.Locale
import java.util.concurrent.CopyOnWriteArraySet
import java.util.concurrent.atomic.AtomicBoolean
import kotlin.concurrent.thread
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import org.json.JSONObject
import uniffi.viora_engine.EngineLogger
import uniffi.viora_engine.Level
import uniffi.viora_engine.RatingKind
import uniffi.viora_engine.RatingProviderId
import uniffi.viora_engine.RatingQuery
import uniffi.viora_engine.RatingsResolver
import uniffi.viora_engine.SettingsSection
import uniffi.viora_engine.SyncMode
import uniffi.viora_engine.SyncSection
import uniffi.viora_engine.WebDavConfig
import uniffi.viora_engine.setLogger
import uniffi.viora_engine.webdavReset
import uniffi.viora_engine.webdavSync
import uniffi.viora_engine.webdavTest

/** WebDAV 同步: by hand from 设置, and by itself after the start and after changes. */
internal class WebDavRunner(private val browser: EngineBrowser) {
    data class State(val running: Boolean = false, val message: String? = null, val failed: Boolean = false,
        val atMs: Long = 0, val applied: Boolean = false)

    /** Called on any thread. */
    val listeners = CopyOnWriteArraySet<() -> Unit>()
    @Volatile var state = State()
        private set(value) {
            field = value
            for (listener in listeners) listener()
        }
    private val busy = AtomicBoolean()
    private var waiting: Job? = null
    @Volatile private var syncedHash: String? = null
    @Volatile private var pausedUntil = 0L

    private fun flag(key: String) = browser.settings.read(SettingsSection.WEBDAV).optBoolean(key, true)
    val auto get() = flag("autoSync")
    var enabled: Boolean
        get() = flag("enabled")
        set(value) {
            browser.settings.edit(SettingsSection.WEBDAV) { put("enabled", value) }
            if (value) plan(2_000, asked = true)
        }

    /** Checks the address and keeps it. Another place or passphrase is a first sync: both sides are merged. */
    suspend fun save(typed: WebDavConfig, auto: Boolean) {
        val next = typed.copy(url = typed.url.trim(), username = typed.username.trim(), path = typed.path.trim().ifEmpty { "Viora/viora-config.json" })
        if (next.url.isNotEmpty()) webdavTest(next)
        val before = browser.webDav(strict = true)
        if (before.url != next.url || before.username != next.username || before.path != next.path || before.passphrase != next.passphrase) {
            webdavReset(browser.store, next)
        }
        browser.secrets.putAll(mapOf(EngineBrowser.WEBDAV_PASSWORD to next.password, EngineBrowser.WEBDAV_PASSPHRASE to next.passphrase))
        browser.settings.edit(SettingsSection.WEBDAV) {
            put("url", next.url).put("path", next.path).put("username", next.username).put("autoSync", auto)
            if (!has("enabled")) put("enabled", true)
        }
    }

    /** One sync; what it did, in words. Only one runs at a time. */
    suspend fun sync(mode: SyncMode = SyncMode.AUTO): String {
        val config = browser.webDav(strict = true)
        if (config.url.isEmpty()) throw FormException("还没有填写 WebDAV 地址")
        if (!enabled) throw FormException("WebDAV 同步已关闭")
        if (!busy.compareAndSet(false, true)) return "正在同步…"
        state = state.copy(running = true, applied = false)
        try {
            val outcome = webdavSync(browser.store, config, browser.host, mode)
            val text = when (mode) {
                SyncMode.UPLOAD -> "已用本机配置覆盖云端"
                SyncMode.DOWNLOAD -> "已用云端配置覆盖本机：${outcome.applied ?: "没有变化"}"
                else -> EngineBrowser.describe(outcome)
            }
            syncedHash = hash()
            pausedUntil = 0
            state = State(message = text, atMs = System.currentTimeMillis(), applied = outcome.applied != null)
            return text
        } catch (cancelled: CancellationException) {
            state = state.copy(running = false)
            throw cancelled
        } catch (failure: Exception) {
            state = State(message = EngineBrowser.lanMessage(failure), failed = true, atMs = System.currentTimeMillis())
            throw failure
        } finally {
            busy.set(false)
        }
    }

    /** 自动同步: one run soon after the start, then 8 s after the last change here. */
    fun start() {
        if (browser.settings.changed != null) return
        browser.settings.changed = { plan(8_000, asked = false) }
        plan(3_000, asked = true)
    }

    private var ask = false

    @Synchronized private fun plan(delayMs: Long, asked: Boolean) {
        ask = ask || asked
        waiting?.cancel()
        waiting = browser.work.launch {
            delay(delayMs)
            // From here on another change starts its own wait; this run goes on.
            browser.work.launch { runBySelf() }
        }
    }

    private suspend fun runBySelf() = try {
        val asked = synchronized(this) { ask.also { ask = false } }
        // Unchanged here, or it just failed: the server is left alone.
        val wanted = enabled && auto && browser.webDav().url.isNotEmpty() && (asked || System.currentTimeMillis() >= pausedUntil && hash() != syncedHash)
        if (wanted) sync()
        Unit
    } catch (cancelled: CancellationException) {
        throw cancelled
    } catch (failure: Exception) {
        pausedUntil = System.currentTimeMillis() + 30 * 60_000
        AppLog.write("webdav auto sync: ${failure.javaClass.simpleName}, paused for 30 minutes")
    }

    /** What would be synced, without the fields that differ every time. */
    private fun hash(): String {
        val payload = JSONObject(browser.payload(SyncSection.entries - SyncSection.WEBDAV))
        for (key in listOf("from", "rev", "updatedAt")) payload.remove(key)
        // The order of the keys may differ from run to run.
        val text = payload.keys().asSequence().sorted().joinToString("\n") { "$it=${payload.get(it)}" }
        return MessageDigest.getInstance("SHA-256").digest(text.toByteArray()).joinToString("") { "%02x".format(it) }
    }
}

// ---- 设置 → 接口与网络: does it answer? ----

/** Asks TMDB for one well-known film with what is saved. */
internal suspend fun EngineBrowser.testTmdb() {
    if (!tmdbOn) throw FormException("还没有填写 API Key")
    tmdb { it.title(false, 550) }
}

/** How the service answers for one film; null when it gave ratings. */
internal suspend fun EngineBrowser.testRating(id: RatingProviderId): String? {
    val config = settings.ratingsConfig()
    return RatingsResolver(store, identity, config.copy(providers = config.providers.filter { it.id == id })).use { resolver ->
        val result = resolver.resolve(id, RatingQuery(RatingKind.MOVIE, "tt3896198", null, null, null, null, null))
        result.error ?: if (result.data.ratings.isEmpty()) "测试作品暂无评分" else null
    }
}

internal suspend fun EngineBrowser.testAssrt(): Long? = subtitleSearch().use { it.assrtQuota() }
internal suspend fun EngineBrowser.testOpenSubtitles() = subtitleSearch().use { it.testOpensubtitlesLogin() }

// ---- 日志 ----

/** The last lines the app and the engine wrote, for 导出日志; what looks like a key or a token is blanked. */
internal object AppLog {
    private const val KEPT = 3_000
    private val lines = ArrayDeque<String>()
    private fun logClock() = SimpleDateFormat("MM-dd HH:mm:ss.SSS", Locale.ROOT)
    private val stamp = logClock()
    private val rules = listOf(
        Regex("([?&](?:api_?key|access_token|token|x-plex-token|x-emby-token|password|pw)=)[^&#\\s\"']+", RegexOption.IGNORE_CASE) to "$1***",
        Regex("((?:X-Emby-Token|X-Plex-Token|Authorization|X-Emby-Authorization|Authx)\\s*[:=]\\s*)[^\\s,;}]+", RegexOption.IGNORE_CASE) to "$1***",
        Regex("(Token=\")[^\"]*(\")") to "$1***$2",
        Regex("(\\w+://)[^/\\s:@]+:[^/\\s@]+@") to "$1***@",
    )
    /** What the last run left when it crashed. */
    private var crash = ""

    fun redact(line: String) = rules.fold(line) { text, (what, by) -> what.replace(text, by) }

    fun write(line: String) = synchronized(lines) {
        lines.addLast("${stamp.format(Date())} ${redact(line)}")
        while (lines.size > KEPT) lines.removeFirst()
    }

    fun text(head: String): String = synchronized(lines) {
        head + "\n" + lines.joinToString("\n") + if (crash.isEmpty()) "\n" else "\n\n上次异常退出：\n$crash\n"
    }

    /** Takes the engine's lines, and keeps a crash for the next start. */
    fun listen(dir: java.io.File) {
        setLogger(object : EngineLogger {
            override fun log(level: Level, message: String) { if (level != Level.DEBUG) write("[$level] $message") }
        })
        val file = java.io.File(dir, "last-crash.txt")
        crash = runCatching { file.readText() }.getOrDefault("")
        val before = Thread.getDefaultUncaughtExceptionHandler()
        Thread.setDefaultUncaughtExceptionHandler { thread, failure ->
            // A crash must not race the formatter or wait for the log writer's lock.
            runCatching { file.writeText(redact("${logClock().format(Date())} ${thread.name}\n${android.util.Log.getStackTraceString(failure)}")) }
            before?.uncaughtException(thread, failure)
        }
    }
}

/** 导出日志 on a TV: one text on the local network for five minutes, at an address nobody can guess. */
internal class LogShare(private val text: String) : AutoCloseable {
    private val socket = ServerSocket(0)
    private val path = "/log/" + SecureRandom().let { r -> (1..16).map { "abcdefghijkmnpqrstuvwxyz23456789"[r.nextInt(32)] }.joinToString("") }
    /** Null when the TV is on no local network. */
    val url: String? = localAddress()?.let { "http://$it:${socket.localPort}$path" }

    init {
        thread(isDaemon = true, name = "log-share") {
            val until = System.currentTimeMillis() + 5 * 60_000
            runCatching {
                while (true) {
                    socket.soTimeout = (until - System.currentTimeMillis()).toInt().coerceAtLeast(1)
                    socket.accept().use { client ->
                        // One slow phone must not hold up the rest for long.
                        runCatching {
                            client.soTimeout = 3_000
                            val request = client.getInputStream().bufferedReader()
                            val asked = request.readLine()?.split(' ')?.getOrNull(1)
                            // Read to the end, or closing cuts the answer off.
                            while (!request.readLine().isNullOrEmpty()) Unit
                            val found = asked == path
                            val body = (if (found) text else "").toByteArray()
                            client.getOutputStream().apply {
                                write(("HTTP/1.1 ${if (found) "200 OK" else "404 Not Found"}\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: ${body.size}\r\n" +
                                    "Content-Disposition: inline; filename=\"viora-log.txt\"\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n").toByteArray())
                                write(body)
                                flush()
                            }
                        }
                    }
                }
            }
            close()
        }
    }

    override fun close() { runCatching { socket.close() } }

    private fun localAddress(): String? = runCatching {
        NetworkInterface.getNetworkInterfaces().asSequence().filter { it.isUp && !it.isLoopback }.flatMap { it.inetAddresses.asSequence() }
            .firstOrNull { it is Inet4Address && (it as InetAddress).isSiteLocalAddress }?.hostAddress
    }.getOrNull()
}
