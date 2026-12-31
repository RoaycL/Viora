package com.viora.nativeplayer.tv

import java.io.File
import kotlinx.coroutines.CancellationException
import uniffi.viora_engine.AttachmentRole
import uniffi.viora_engine.AttachmentState
import uniffi.viora_engine.DownloadEntry
import uniffi.viora_engine.DownloadSelection
import uniffi.viora_engine.MediaSource
import uniffi.viora_engine.StreamKind

/** TV and touch share the same choices, while using their own native menus. */
internal fun EngineBrowser.chooseDownload(
    source: MediaSource, select: (String, List<String>, Int, (Int) -> Unit) -> Unit,
    accept: (DownloadSelection?) -> Unit,
) {
    val tracks = source.streams.mapIndexedNotNull { index, track ->
        if (track.kind != StreamKind.SUBTITLE || !track.isExternal || EngineBrowser.subtitleMime(track.codec) == null) null
        else index.toUInt() to "${track.title ?: track.language ?: "字幕 ${track.index}"} · ${track.codec}"
    }
    val comments = danmakuConfig() != null
    fun save(main: UInt?, second: UInt?) {
        if (!comments) accept(DownloadSelection(main, second, false))
        else select("离线弹幕", listOf("一并保存弹幕", "不保存弹幕"), 0) { accept(DownloadSelection(main, second, it == 0)) }
    }
    if (tracks.isEmpty() && !comments) return accept(null)
    val options = buildList {
        add("仅下载视频")
        if (comments) add("视频和弹幕")
        if (tracks.isNotEmpty()) add("选择外挂字幕…")
    }
    select("下载此版本", options, 0) { action ->
        when {
            action == 0 -> accept(null)
            comments && action == 1 -> accept(DownloadSelection(null, null, true))
            else -> select("主字幕", tracks.map { it.second } + "不使用主字幕", 0) { at ->
                val main = tracks.getOrNull(at)?.first
                val other = tracks.filterNot { it.first == main }
                if (other.isEmpty()) save(main, null)
                else select("副字幕", listOf("不使用副字幕") + other.map { it.second }, 0) { second ->
                    save(main, other.getOrNull(second - 1)?.first)
                }
            }
        }
    }
}

internal val DownloadEntry.attachmentStatus: String get() = attachments.joinToString(" · ") {
    val name = when (it.role) {
        AttachmentRole.PRIMARY -> "主字幕"
        AttachmentRole.SECONDARY -> "副字幕"
        AttachmentRole.DANMAKU -> "弹幕"
    }
    name + when (it.state) {
        AttachmentState.PENDING -> "保存中"
        AttachmentState.READY -> "已保存"
        AttachmentState.FAILED -> "：" + (it.error ?: "保存失败")
    }
}

internal val DownloadEntry.canRetryAttachments get() =
    attachments.none { it.state == AttachmentState.PENDING } && attachments.any { it.state == AttachmentState.FAILED }

internal suspend fun EngineBrowser.saveAttachments(
    entry: DownloadEntry, dir: File, selection: DownloadSelection?, initial: MediaSource? = null, fresh: MediaSource? = null,
) {
    if (!allowsDownload(entry.serverId, entry.account, entry.item)) throw FormException("下载账号已切换，请重新选择")
    val subtitles = if (selection != null) selection.primary != null || selection.secondary != null
        else entry.attachments.any { it.role != AttachmentRole.DANMAKU && it.state == AttachmentState.FAILED }
    val account: uniffi.viora_engine.ServerAccount?
    val actual: MediaSource
    try {
        account = if (subtitles) on(entry.serverId) else null
        actual = fresh ?: if (account == null) entry.source
            else selectedSource(account.playbackInfo(entry.item.id, true), entry.source.id)
    } catch (cancelled: CancellationException) {
        throw cancelled
    } catch (failure: Exception) {
        // The comments service can recover while the media server remains offline.
        if (selection != null || entry.attachments.none { it.role == AttachmentRole.DANMAKU && it.state == AttachmentState.FAILED } ||
            !allowsDownload(entry.serverId, entry.account, entry.item)) throw failure
        downloads(dir).saveAttachments(entry.id, entry.addedMs, entry.source, emptyList(),
            DownloadSelection(null, null, true), danmakuConfig())
        return
    }
    val version = initial ?: actual
    val files = account?.subtitleRequests(actual).orEmpty()
    // Use fresh signed URLs in picker order. Never substitute a different track.
    val byTrack = actual.streams.withIndex().filter { it.value.kind == StreamKind.SUBTITLE && it.value.isExternal }
        .groupBy { (_, s) -> listOf(s.index, s.guid, s.codec, s.language, s.title) }
    val requests = version.streams.map { s ->
        val match = byTrack[listOf(s.index, s.guid, s.codec, s.language, s.title)]?.singleOrNull() ?: return@map null
        files.getOrNull(match.index)?.let { forPlayback(entry.serverId, it) }
    }
    if (account != null) requireOwner(entry.serverId, entry.account, account)
    downloads(dir).saveAttachments(entry.id, entry.addedMs, version, requests, selection, danmakuConfig())
}
