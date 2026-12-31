package com.viora.nativeplayer.tv

// 失联服务器：the stable app's reachability pool. Another saved server that times out,
// can't be connected to or fails to sign in with a gateway error is left out of Home,
// search and aggregation and checked at once; while the checks fail it is checked again after
// 30 s, 1, 2, 5, 10, 20, then every 30 min, and at once when the app comes back.
// The rules live in the engine (reachability.rs).

import android.os.SystemClock
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.TimeoutCancellationException
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import uniffi.viora_engine.EngineException
import uniffi.viora_engine.LineProbe
import uniffi.viora_engine.ServerRecord
import uniffi.viora_engine.probeLines

private const val RECHECK_TICK_MS = 5_000L
private const val RECHECK_TIMEOUT_MS = 5_000u
private const val FOREGROUND_RECHECK_MS = 60_000L

/** What the offline state was measured for: an edited server starts over. */
internal fun EngineBrowser.reachTarget(r: ServerRecord): String =
    (listOf(r.kind.name, r.username, r.activeLineId.orEmpty(), settings.proxyBase, identityFor(r).userAgent) +
        r.lines.map { "${it.id}|${it.url}|${it.proxied}" }).joinToString("\n")

/** Left out of Home, search and aggregation until a check finds it again. Never the server being browsed. */
internal fun EngineBrowser.unreachable(id: String): Boolean =
    id != serverId && store.server(id)?.let { reach.offline(id, reachTarget(it)) } == true

/**
 * The server itself didn't answer, as opposed to one item or permission failing. A 5xx (522 from
 * a CDN, 502/503 from a proxy) counts while signing in; one page answering 5xx doesn't.
 */
internal fun reachFailure(e: Throwable, stage: String = "restore"): Boolean =
    e is TimeoutCancellationException || e is EngineException.Timeout || e is EngineException.Transport ||
        (e is EngineException.ServerException && (stage == "restore" || stage == "login"))

internal fun EngineBrowser.reached(id: String, stage: String) {
    if (!reach.reportSuccess(id)) return
    offline -= id
    AppLog.write("operation=reachability stage=$stage outcome=back")
}

internal fun EngineBrowser.unreached(id: String, error: Throwable, stage: String) {
    // Only the other servers are left out (the stable app's aggregation pool): the one being
    // browsed keeps its own sign-in and error messages.
    if (!reachFailure(error, stage) || id == serverId) return
    val record = store.server(id) ?: return
    // A page request only raises the suspicion and checks at once (a slow but
    // working server comes straight back); a failed check backs off.
    val check = stage == "recheck" || stage == "probe"
    val target = reachTarget(record)
    if (if (check) reach.reportFailure(id, target) else reach.reportSuspect(id, target))
        AppLog.write("operation=reachability stage=$stage outcome=offline errorCode=${error.javaClass.simpleName}")
    startRechecks()
    if (!check) work.launch { recheckDue() }
}

private fun EngineBrowser.startRechecks() {
    if (!recheckStarted.compareAndSet(false, true)) return
    work.launch {
        while (isActive) {
            delay(RECHECK_TICK_MS)
            recheckDue()
        }
    }
}

/** The app came back to the foreground: check every offline server now (at most once a minute). */
internal fun EngineBrowser.recheckOffline() {
    val now = SystemClock.elapsedRealtime()
    val last = foregroundCheckAt.get()
    if (last != 0L && now - last < FOREGROUND_RECHECK_MS) return
    if (reach.offlineIds().isEmpty() || !foregroundCheckAt.compareAndSet(last, now)) return
    reach.recheckAll()
    work.launch { recheckDue() }
}

private suspend fun EngineBrowser.recheckDue() {
    if (!rechecking.compareAndSet(false, true)) return
    try {
        val due = reach.due()
        if (due.isNotEmpty()) kotlinx.coroutines.coroutineScope { due.map { async { recheck(it) } }.awaitAll() }
    } catch (cancelled: CancellationException) {
        throw cancelled
    } catch (failure: Exception) {
        AppLog.write("operation=reachability stage=recheck outcome=failed errorCode=${failure.javaClass.simpleName}")
    } finally {
        rechecking.set(false)
    }
}

private suspend fun EngineBrowser.recheck(id: String) {
    // Removed or edited since: forget it, the next real request decides.
    val record = store.server(id)
    if (record == null || !reach.offline(id, reachTarget(record))) {
        reach.forget(id)
        return
    }
    val saved = savedSession(id)
    suspend fun answers(user: String?, token: String?) = try {
        probeLines(LineProbe(record.kind, record.username, record.lines, settings.proxyBase, user, token, RECHECK_TIMEOUT_MS), identityFor(record))
            .any { it.latencyMs != null }
    } catch (_: EngineException) {
        false
    }
    // An expired saved sign-in reads as "no line works": the addresses alone then.
    val up = answers(saved?.first, saved?.second) || (saved != null && answers(null, null))
    if (up) reached(id, "recheck") else unreached(id, EngineException.Timeout("recheck"), "recheck")
}
