package com.viora.nativeplayer.tv

import android.util.Log
import java.net.URI
import java.util.UUID
import kotlinx.coroutines.CancellationException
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

private fun EngineBrowser.change(id: String, change: (ServerRecord) -> ServerRecord) {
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
    change(id) { r -> r.copy(lines = r.lines.map { l -> lines.firstOrNull { it.id == l.id }?.let { l.copy(latencyMs = it.latencyMs) } ?: l }) }
    if (id !in offline && store.server(id)?.name?.isEmpty() == true) quietly {
        accountOf(id)?.publicInfo()?.serverName?.ifEmpty { null }?.let { name -> change(id) { r -> if (r.name.isEmpty()) r.copy(name = name) else r } }
    }
    count(id)
    return store.server(id)
}

/** 电影 / 剧集 on the card come from the server's index. */
internal fun EngineBrowser.count(id: String) {
    if (store.indexSyncedAt(id) == null) return
    val counts = store.indexCounts(id)
    change(id) { it.copy(movieCount = counts.movies.toInt(), seriesCount = counts.series.toInt()) }
}

/** Uses this line from now on (null = the fastest). */
internal suspend fun EngineBrowser.useLine(id: String, lineId: String?) {
    change(id) { it.copy(activeLineId = lineId) }
    val open = accountOf(id) != null
    drop(id)
    if (open) on(id)
}

/** A new sign-in with the saved password. */
internal suspend fun EngineBrowser.signInAgain(id: String) {
    if (!hasPassword(id)) throw FormException("没有保存密码，请在「编辑」里填上再保存")
    drop(id)
    forgetSession(id)
    open(id) ?: throw FormException("登录失败：连不上这台服务器，或者用户名、密码不对")
}

/** Reads the whole server into the local index again. */
internal suspend fun EngineBrowser.syncAgain(id: String) {
    if (store.server(id)?.indexEnabled != true) return
    on(id)
    ensureIndex(id, force = true)
}

/** Moves the card [by] places among the ones that show: a hidden server between two cards must not swallow the step. */
internal fun EngineBrowser.move(id: String, by: Int) {
    val shown = visibleServers().map { it.id }
    val target = shown.getOrNull(shown.indexOf(id).takeIf { it >= 0 }?.plus(by) ?: return) ?: return
    val ids = store.servers().map { it.id }.toMutableList()
    val to = ids.indexOf(target)
    ids.remove(id)
    ids.add(to, id)
    store.reorderServers(ids)
    settings.touch()
}

/** Forgets a server: its sign-in, password and index. Nothing changes on the server. */
internal fun EngineBrowser.removeServer(id: String) {
    drop(id)
    keepPassword(id, null)
    forgetSession(id)
    store.removeServer(id)
    offline -= id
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

internal fun EngineBrowser.setLineProxied(id: String, lineId: String, on: Boolean) {
    change(id) { r -> r.copy(lines = r.lines.map { if (it.id == lineId) it.copy(proxied = on, latencyMs = null) else it }) }
    drop(id)
}

// ---- 添加 / 编辑 ----

internal fun EngineBrowser.draft(id: String?): ServerDraft {
    val r = id?.let(store::server) ?: return ServerDraft(null, ServerKind.EMBY, "", listOf("" to ""), false, "", "", "", false, false)
    return ServerDraft(r.id, r.kind, r.name, r.lines.map { it.name to ServerDraft.withoutScheme(it.url) },
        r.lines.firstOrNull()?.url?.startsWith("https://", true) == true, r.username, passwordOf(r.id), r.userAgent.orEmpty(),
        r.lines.any { it.proxied }, r.adult)
}

/** Measures the lines, signs in and saves. Nothing is saved when that fails. */
internal suspend fun EngineBrowser.saveServer(draft: ServerDraft): ServerRecord {
    val before = draft.id?.let(store::server)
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
    val userId = try {
        // Only an existing line of this account can continue a saved sign-in.
        val selected = bestLine(record)
        val same = before?.takeIf { old ->
            old.username == user && old.lines.any { it.id == selected?.id && it.proxied == selected.proxied } &&
                passwordOf(old.id) == draft.password
        }?.let { savedSession(it.id) }
        val works = same != null && try {
            account.restore(same.first, same.second)
            account.libraries()
            true
        } catch (_: EngineException.AuthRejected) {
            false
        }
        val id = if (works) same!!.first else account.login(draft.password).let { fresh ->
            secrets.put(EngineBrowser.SESSION + record.id, JSONObject().put("userId", fresh.userId).put("token", fresh.token).toString())
            fresh.userId
        }
        if (record.name.isEmpty()) quietly { record = record.copy(name = account.publicInfo().serverName) }
        id
    } catch (failure: Throwable) {
        account.close()
        throw failure
    }
    store.saveServer(record.copy(userId = userId))
    // An empty password is a real one for some servers; the vault can't hold it, so the sign-in alone stays.
    keepPassword(record.id, draft.password)
    offline -= record.id
    indexed -= record.id
    settings.touch()
    take(record.id, account, userId)
    return checkNotNull(store.server(record.id))
}

// ---- a server's own page ----

internal suspend fun EngineBrowser.librariesOf(id: String): List<MediaLibrary> = on(id).libraries()

/** The whole library, or an error; never a partial list. */
internal suspend fun EngineBrowser.itemsOf(id: String, library: String): List<MediaItem> = on(id).libraryItems(library)

internal suspend fun EngineBrowser.resumeOf(id: String, count: Int): List<MediaItem> = on(id).resume(count)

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
