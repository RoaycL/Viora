package com.viora.nativeplayer.tv

import android.util.Log
import java.net.URI
import java.util.UUID
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.launch
import org.json.JSONObject
import uniffi.viora_engine.EngineException
import uniffi.viora_engine.LineProbe
import uniffi.viora_engine.MediaItem
import uniffi.viora_engine.MediaLibrary
import uniffi.viora_engine.PlaybackRequest
import uniffi.viora_engine.ServerAccount
import uniffi.viora_engine.ServerKind
import uniffi.viora_engine.ServerLine
import uniffi.viora_engine.ServerRecord
import uniffi.viora_engine.bestLine
import uniffi.viora_engine.isLanHost
import uniffi.viora_engine.lineAddress
import uniffi.viora_engine.lineUrlValid
import uniffi.viora_engine.parentalServerVisible
import uniffi.viora_engine.probeLines
import uniffi.viora_engine.ItemKind

// 资源库: each server's own speed test, line, sign-in and place, and the add / edit form
// (lib/features/library). Every function names its server; none of them changes the page's own.

/** Something the person can put right; the message is shown as it is. */
internal class FormException(message: String) : Exception(message)

/** Runs [block] for what is nice to have: a failure is logged and gives null, a cancelled page still stops. */
internal inline fun <T> quietly(block: () -> T): T? = try {
    block()
} catch (cancelled: CancellationException) {
    throw cancelled
} catch (failure: Exception) {
    Log.i("VioraEngine", "skipped: ${failure.javaClass.simpleName}")
    AppLog.write("skipped: ${failure.javaClass.simpleName}: ${failure.message}")
    null
}

/** What the 添加服务器 form holds. Lines are name to address, as typed. */
internal data class ServerDraft(
    val id: String?, val kind: ServerKind, val name: String, val lines: List<Pair<String, String>>, val https: Boolean,
    val username: String, val password: String, val userAgent: String, val proxied: Boolean, val adult: Boolean,
) {
    val hasLan get() = split(lines).any { (_, url) -> hostOf("http://" + withoutScheme(url))?.let(::isLanHost) == true }

    /** The lines to save; one that was there before keeps its id. */
    fun parse(before: List<ServerLine>): List<ServerLine> {
        val result = ArrayList<ServerLine>()
        for ((name, typed) in split(lines)) {
            val url = "${if (https) "https" else "http"}://${withoutScheme(typed)}".trimEnd('/')
            if (!lineUrlValid(url)) throw FormException("线路地址无效：$typed")
            result += ServerLine(before.firstOrNull { it.url.trimEnd('/') == url }?.id ?: newId(),
                name.ifEmpty { if (result.isEmpty()) "主线路" else "线路 ${result.size + 1}" }, url, proxied, null)
        }
        return result.ifEmpty { throw FormException("请至少填写一个服务器地址") }
    }

    companion object {
        private val SCHEME = Regex("^[a-zA-Z][a-zA-Z0-9+.-]*://")
        private val HTTP = Regex("(?:^|[|\\s])(https?)://", RegexOption.IGNORE_CASE)

        fun withoutScheme(url: String) = url.trim().replace(SCHEME, "")

        /** An address with its protocol typed or pasted: whether that is https. Null without one. */
        fun schemeIn(text: String): Boolean? = HTTP.find(text)?.groupValues?.get(1)?.equals("https", true)

        /** Every name to address: several lines or 「名称 | 地址」 pasted into one box come apart. */
        fun split(typed: List<Pair<String, String>>): List<Pair<String, String>> = typed.flatMap { (name, box) ->
            box.split('\r', '\n', ';', '；').map(String::trim).filter(String::isNotEmpty).mapIndexed { i, part ->
                if ('|' in part) part.substringBefore('|').trim() to part.substringAfter('|').trim() else (if (i == 0) name.trim() else "") to part
            }
        }
    }
}

internal fun newId() = UUID.randomUUID().toString().replace("-", "")
internal fun hostOf(url: String): String? = runCatching { URI(url).host }.getOrNull()

internal fun kindName(kind: ServerKind) = when (kind) {
    ServerKind.EMBY -> "Emby"
    ServerKind.JELLYFIN -> "Jellyfin"
    ServerKind.PLEX -> "Plex"
    ServerKind.FNOS -> "飞牛影视"
}

internal fun nameOf(record: ServerRecord): String =
    record.name.ifEmpty { record.lines.firstOrNull()?.let { hostOf(it.url) } ?: record.username }

internal fun EngineBrowser.serverName(id: String): String = store.server(id)?.let(::nameOf).orEmpty()

/** The servers to show, in the user's order: in kids mode without the ones marked R18. */
internal fun EngineBrowser.visibleServers(): List<ServerRecord> = store.servers().filter { parentalServerVisible(it) }

internal fun EngineBrowser.record(id: String): ServerRecord? = store.server(id)

private fun EngineBrowser.change(id: String, change: (ServerRecord) -> ServerRecord) = synchronized(serverWrites) {
    val record = store.server(id) ?: return
    val next = change(record)
    store.saveServer(next)
    if (next.copy(lastAccessMs = record.lastAccessMs) != record) settings.touch()
}

internal fun EngineBrowser.touchServer(id: String) = change(id) { it.copy(lastAccessMs = System.currentTimeMillis()) }

/** Measures every line and brings the card's numbers up to date. */
internal suspend fun EngineBrowser.probe(id: String): ServerRecord? {
    val record = store.server(id) ?: return null
    val saved = savedSession(id)
    suspend fun measure(user: String?, token: String?) =
        probeLines(LineProbe(record.kind, record.username, record.lines, settings.proxyBase, user, token, 5_000u), identityFor(record))
    var lines = measure(saved?.first, saved?.second)
    // A saved sign-in that ran out reads as "no line works": only the addresses then.
    if (saved != null && lines.all { it.latencyMs == null }) lines = measure(null, null)
    if (lines.all { it.latencyMs == null }) offline += id else offline -= id
    if (id in offline) unreached(id, EngineException.Timeout("probe"), "probe") else reached(id, "probe")
    val before = saved(record).address
    change(id) { r -> r.copy(lines = r.lines.map { l -> lines.firstOrNull { it.id == l.id }?.let { l.copy(latencyMs = it.latencyMs) } ?: l }) }
    // The stable app picks the fastest line for every request: an open sign-in on a line that
    // stopped answering moves to the one that answers now (the user's pick stays).
    val after = store.server(id)
    if (id !in offline && after != null && saved(after).address != before && accountOf(id) != null &&
        lines.none { it.latencyMs != null && sameAddress(it, before) }
    ) {
        AppLog.write("operation=line stage=switch reason=probe")
        try {
            useLine(id, after.activeLineId)
        } catch (failure: Exception) {
            if (failure is kotlinx.coroutines.CancellationException) throw failure
            AppLog.write("operation=line stage=switch outcome=failed errorCode=${failure.javaClass.simpleName}")
        }
    }
    if (id !in offline && store.server(id)?.name?.isEmpty() == true) quietly {
        accountOf(id)?.publicInfo()?.serverName?.ifEmpty { null }?.let { name -> change(id) { r -> if (r.name.isEmpty()) r.copy(name = name) else r } }
    }
    count(id)
    return store.server(id)
}

private fun EngineBrowser.sameAddress(line: ServerLine, address: String): Boolean =
    (runCatching { lineAddress(line, settings.proxyBase) }.getOrNull() ?: line.url) == address

/**
 * The stable app's start-up speed test (probeAllServers): a second after the start every server's
 * lines are timed, four at once, so requests go to the fastest line that answers and servers that
 * answer on no line are left out right away.
 */
internal fun EngineBrowser.probeAllAtStart() {
    if (!probedAtStart.compareAndSet(false, true)) return
    work.launch {
        kotlinx.coroutines.delay(1_000)
        val slots = kotlinx.coroutines.sync.Semaphore(4)
        kotlinx.coroutines.coroutineScope {
            visibleServers().forEach { s ->
                launch {
                    slots.acquire()
                    try {
                        quietly { probe(s.id) }
                    } finally {
                        slots.release()
                    }
                }
            }
        }
    }
}

/** 电影 / 剧集 on the card come from the server's index. */
internal fun EngineBrowser.count(id: String) {
    if (store.indexSyncedAt(id) == null) return
    val counts = store.indexCounts(id)
    change(id) { it.copy(movieCount = counts.movies.toInt(), seriesCount = counts.series.toInt()) }
}

/** Uses this line from now on (null = the fastest). */
internal suspend fun EngineBrowser.useLine(id: String, lineId: String?) {
    val wasOpen = synchronized(serverWrites) {
        change(id) { it.copy(activeLineId = lineId) }
        (accountOf(id) != null).also { drop(id) }
    }
    if (wasOpen) on(id)
}

/** A new sign-in with the saved password. */
internal suspend fun EngineBrowser.signInAgain(id: String) {
    synchronized(serverWrites) {
        if (secrets.read(EngineBrowser.PW + id).isNullOrEmpty()) throw FormException("没有保存密码，请在「编辑」里填上再保存")
        forgetSession(id)
        drop(id)
    }
    open(id) ?: throw FormException("登录失败：连不上这台服务器，或者用户名、密码不对")
}

/** Reads the whole server into the local index again. */
internal suspend fun EngineBrowser.syncAgain(id: String) {
    if (store.server(id)?.indexEnabled != true) return
    on(id)
    ensureIndex(id, force = true)
}

/** Moves the card [by] places among the ones that show: a hidden server between two cards must not swallow the step. */
internal fun EngineBrowser.move(id: String, by: Int) = synchronized(serverWrites) {
    val shown = visibleServers().map { it.id }
    val target = shown.getOrNull(shown.indexOf(id).takeIf { it >= 0 }?.plus(by) ?: return) ?: return
    val ids = store.servers().map { it.id }.toMutableList()
    val to = ids.indexOf(target)
    ids.remove(id)
    ids.add(to, id)
    store.reorderServers(ids)
    settings.touch()
}

// Call under serverWrites. Stage both credentials in one vault commit before
// changing the server. Compensate a refused database write while still locked.
private inline fun EngineBrowser.commitServer(id: String, password: String?, session: String?, save: () -> Unit) {
    val updates = mapOf(EngineBrowser.PW + id to password, EngineBrowser.SESSION + id to session)
    val prior = updates.keys.associateWith(secrets::read)
    secrets.putAll(updates)
    try {
        save()
    } catch (failure: Exception) {
        try {
            secrets.putAll(prior)
        } catch (rollback: Exception) {
            failure.addSuppressed(rollback)
            AppLog.write("operation=server_write stage=vault_rollback outcome=failed errorCode=${rollback.javaClass.simpleName}")
        }
        throw failure
    }
}

/** Forgets a server: its sign-in, password and index. Nothing changes on the server. */
internal fun EngineBrowser.removeServer(id: String) = synchronized(serverWrites) {
    commitServer(id, null, null) { store.removeServer(id) }
    drop(id)
    offline -= id
    reach.forget(id)
    settings.touch()
    if (store.setting(EngineBrowser.LAST_SERVER) == id) store.setSetting(EngineBrowser.LAST_SERVER, store.servers().firstOrNull()?.id)
}

/** Whether the server is asked when a title's versions are looked for. */
internal fun EngineBrowser.setAggregate(id: String, on: Boolean) = change(id) { it.copy(aggregate = on) }

/** Off drops the server's local index; on reads the whole library again. */
internal suspend fun EngineBrowser.setIndexed(id: String, on: Boolean) {
    change(id) { it.copy(indexEnabled = on) }
    if (on) syncAgain(id) else {
        // Servers left out of the list lose their index.
        store.bindIndexAccounts(indexScopes())
        indexed -= id
    }
}

internal fun EngineBrowser.setLineProxied(id: String, lineId: String, on: Boolean) = synchronized(serverWrites) {
    change(id) { r -> r.copy(lines = r.lines.map { if (it.id == lineId) it.copy(proxied = on, latencyMs = null) else it }) }
    drop(id)
}

// ---- 添加 / 编辑 ----

internal fun EngineBrowser.draft(id: String?): ServerDraft {
    val r = id?.let(store::server) ?: return ServerDraft(id, ServerKind.EMBY, "", listOf("" to ""), false, "", "", "", false, false)
    return ServerDraft(r.id, r.kind, r.name, r.lines.map { it.name to ServerDraft.withoutScheme(it.url) },
        r.lines.firstOrNull()?.url?.startsWith("https://", true) == true, r.username, passwordOf(r.id), r.userAgent.orEmpty(),
        r.lines.any { it.proxied }, r.adult)
}

// Background probes, index counts and recent access are not configuration changes.
private fun ServerRecord.configuration() = copy(
    lines = lines.map { it.copy(latencyMs = null) }, lastAccessMs = null, movieCount = null, seriesCount = null,
)

/** Measures the lines, signs in and saves. Nothing is saved when that fails. */
internal suspend fun EngineBrowser.saveServer(draft: ServerDraft): ServerRecord {
    val (before, oldPassword, oldSession) = synchronized(serverWrites) {
        val old = draft.id?.let { store.server(it) ?: throw FormException("这台服务器已删除，请返回资源库") }
        if (old != null && old.kind != draft.kind) throw FormException("服务器类型已变更，请重新打开编辑页")
        Triple(old, old?.let { secrets.read(EngineBrowser.PW + it.id) }, old?.let { savedSession(it.id, strict = true) })
    }
    val lines = draft.parse(before?.lines.orEmpty())
    val user = draft.username.trim()
    if (draft.proxied && settings.proxyBase.isEmpty() && lines.any { hostOf(it.url)?.let(::isLanHost) != true }) {
        throw FormException("线路要走反向代理，但还没有在「设置 → 接口与网络」填写反向代理地址")
    }
    var record = (before ?: ServerRecord(newId(), draft.kind, "", emptyList(), null, user, null, null, false, true, true, null, null, null, null)).copy(
        name = draft.name.trim(), lines = lines, username = user, adult = draft.adult,
        userAgent = draft.userAgent.trim().ifEmpty { null }, lastAccessMs = System.currentTimeMillis(),
    )
    if (record.activeLineId != null && lines.none { it.id == record.activeLineId }) record = record.copy(activeLineId = null)
    val probed = probeLines(LineProbe(record.kind, user, lines, settings.proxyBase, null, null, 8_000u), identityFor(record))
    if (probed.all { it.latencyMs == null }) throw FormException("所有线路都连不上，请检查地址、端口或代理设置")
    record = record.copy(lines = probed)

    val account = ServerAccount(record.kind, saved(record).address, user, identityFor(record))
    try {
        val selected = bestLine(record)
        val same = oldSession?.takeIf {
            before != null && before.username == user && oldPassword.orEmpty() == draft.password &&
                before.lines.any { it.id == selected?.id && it.proxied == selected.proxied }
        }
        val restored = same != null && try {
            account.restore(same.first, same.second)
            account.libraries()
            true
        } catch (_: EngineException.AuthRejected) {
            false
        }
        val (userId, token) = if (restored) checkNotNull(same) else account.login(draft.password).let { it.userId to it.token }
        if (restored && draft.password.isNotEmpty()) account.rememberPassword(draft.password)
        if (record.name.isEmpty()) quietly { record = record.copy(name = account.publicInfo().serverName) }
        val context = currentCoroutineContext()
        synchronized(serverWrites) {
            context.ensureActive()
            if (before != null) {
                val current = store.server(record.id)
                if (current == null || current.configuration() != before.configuration() ||
                    secrets.read(EngineBrowser.PW + record.id) != oldPassword || savedSession(record.id, strict = true) != oldSession) {
                    AppLog.write("operation=server_edit stage=commit outcome=discarded reason=${if (current == null) "removed" else "changed"}")
                    throw FormException("保存期间服务器已删除或已变更，请返回资源库重新选择")
                }
                record = record.copy(movieCount = current.movieCount, seriesCount = current.seriesCount)
            }
            record = record.copy(userId = userId)
            val session = JSONObject().put("userId", userId).put("token", token).toString()
            commitServer(record.id, draft.password, session) { store.saveServer(record) }
            offline -= record.id
            reach.forget(record.id)
            take(record.id, account, userId)
        }
    } catch (failure: Throwable) {
        if (account !== accountOf(record.id)) account.close()
        throw failure
    }
    settings.touch()
    return record
}

// ---- a server's own page ----

internal suspend fun EngineBrowser.librariesOf(id: String): List<MediaLibrary> = on(id).libraries()

/** The whole library, or an error; never a partial list. */
internal suspend fun EngineBrowser.itemsOf(id: String, library: String): List<MediaItem> = on(id).libraryItems(library)

internal suspend fun EngineBrowser.resumeOf(id: String, count: Int): List<MediaItem> = withContext(Dispatchers.IO) {
    val account = on(id)
    val scope = scopeOf(id)
    val entries = account.resume(count)
    requireOwner(id, scope, account)
    entries.map { withLocalPlay(scope, it) }
}

internal suspend fun EngineBrowser.latestOf(id: String, library: String?, count: Int): List<MediaItem> = on(id).latest(library, count)

/** The signed-in user's picture on a server (Emby and Jellyfin); null when it can't be reached. */
internal suspend fun EngineBrowser.avatar(id: String, width: Int): PlaybackRequest? = open(id)?.avatarRequest(width.toUInt())

/** A library's own picture, asked for like a poster. */
internal suspend fun EngineBrowser.libraryPicture(id: String, library: MediaLibrary, width: Int): PlaybackRequest? {
    if (library.primaryImageTag.isNullOrEmpty()) return null
    val item = MediaItem(library.id, library.name, null, ItemKind.OTHER, null, emptyList(), null, null, null, null, null, null,
        null, null, library.primaryImageTag, null, null, null, null, null, null, null, null)
    return accountOf(id)?.imageRequest(item, width.toUInt())
}

/** 「emby.a.com/proxy」 as typed becomes 「https://emby.a.com/proxy/」. */
internal fun proxyAddress(typed: String): String {
    var text = typed.trim()
    if (text.isEmpty()) return ""
    if ("://" !in text) text = "https://$text"
    val url = runCatching { URI(text) }.getOrNull()
    if (url == null || url.scheme?.lowercase() !in setOf("http", "https") || url.host.isNullOrEmpty() || url.query != null || url.fragment != null) {
        throw FormException("反向代理地址不对，应该像 https://proxy.example.com/")
    }
    return text.trimEnd('/') + "/"
}
