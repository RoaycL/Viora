package com.viora.nativeplayer.tv

import android.util.Log
import java.io.File
import kotlinx.coroutines.async
import kotlinx.coroutines.coroutineScope
import uniffi.viora_engine.Chapter
import uniffi.viora_engine.EngineException
import uniffi.viora_engine.MediaSource
import uniffi.viora_engine.Previews
import uniffi.viora_engine.RemoteSubtitle
import uniffi.viora_engine.ServerAccount
import uniffi.viora_engine.SubtitleLanguage

// More of what the player asks its server for: pictures for the timeline, chapters, and
// subtitles (the server's own plugins next to OpenSubtitles and 射手网).

private const val SUBTITLES_PER_SOURCE = 30

/** The timeline's pictures for what is playing; null when its server made none. */
internal suspend fun EngineBrowser.previews(playback: EngineBrowser.Playback): Previews? =
    if (playback.offline) null else accountOf(playback.serverId)?.previews(playback.source.itemId, playback.source.id)

/** The chapters its server knows; empty when fewer than two. */
internal suspend fun EngineBrowser.chapters(playback: EngineBrowser.Playback): List<Chapter> =
    if (playback.offline) emptyList() else accountOf(playback.serverId)?.chapters(playback.source.itemId).orEmpty()

/** One subtitle a search found. [fetch] gives it ready for the player; null when the server has it but doesn't list it yet. */
internal class FoundSubtitle(val name: String, val detail: String, val fetch: suspend (File) -> EngineBrowser.Subtitle?)

/** [denied]: this account may not use the server's plugins. */
internal class FoundSubtitles(val found: List<FoundSubtitle>, val errors: List<String>, val denied: Boolean)

/** The server's subtitle plugins and the online sources, asked at once; the server's come first. */
internal suspend fun EngineBrowser.findSubtitles(playback: EngineBrowser.Playback, language: SubtitleLanguage): FoundSubtitles = coroutineScope {
    val account = if (playback.offline) null else accountOf(playback.serverId)
    var denied = false
    val server = async {
        try {
            account?.searchSubtitles(playback.source.itemId, if (language == SubtitleLanguage.CHINESE) "chi" else "eng").orEmpty()
        } catch (_: EngineException.AuthRejected) {
            denied = true
            emptyList()
        } catch (failure: EngineException) { // no plugin there: only said when nothing else is found
            Log.i("VioraEngine", "server subtitles: ${failure.javaClass.simpleName}")
            emptyList<RemoteSubtitle>()
        }
    }
    val online = onlineSubtitles(playback, language)
    fun line(vararg parts: String?) = parts.filterNot { it.isNullOrEmpty() }.joinToString(" · ")
    val mine = server.await().take(SUBTITLES_PER_SOURCE).map { r ->
        FoundSubtitle(r.name, line("服务器", r.provider, r.format?.uppercase(), r.downloads?.let { "$it 次下载" })) { fromServer(account!!, playback.source, r) }
    }
    FoundSubtitles(mine + online.subtitles.map { o ->
        FoundSubtitle(o.name, line(o.provider, o.language, o.format?.uppercase(), o.downloads?.let { "$it 次下载" })) { dir -> downloadSubtitle(o, dir) }
    }, online.errors, denied)
}

/** The server fetches it and keeps it next to the video, then it plays like its other subtitles. */
private suspend fun fromServer(account: ServerAccount, source: MediaSource, one: RemoteSubtitle): EngineBrowser.Subtitle? {
    val stream = account.fetchSubtitle(source, one.id) ?: return null
    val mime = EngineBrowser.subtitleMime(stream.codec) ?: return null
    return account.subtitleRequest(source, stream)?.let {
        EngineBrowser.Subtitle(it.url, mime, stream.language, stream.title ?: one.name.take(60), isDefault = true)
    }
}
