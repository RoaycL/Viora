package com.viora.nativeplayer.tv

import android.app.AlertDialog
import android.widget.FrameLayout
import android.widget.LinearLayout
import android.widget.RadioButton
import android.widget.ScrollView
import android.widget.Switch
import java.io.File
import kotlinx.coroutines.CancellationException
import uniffi.viora_engine.AttachmentRole
import uniffi.viora_engine.AttachmentState
import uniffi.viora_engine.DownloadEntry
import uniffi.viora_engine.DownloadSelection
import uniffi.viora_engine.MediaSource
import uniffi.viora_engine.StreamKind

/** What can be saved with a version, and what is chosen so far. One panel shows all of it at once. */
internal class DownloadChoices(source: MediaSource, val comments: Boolean) {
    /** Each external subtitle file: its place among the version's tracks and its name. */
    val tracks: List<Pair<UInt, String>> = source.streams.mapIndexedNotNull { index, track ->
        if (track.kind != StreamKind.SUBTITLE || !track.isExternal || EngineBrowser.subtitleMime(track.codec) == null) null
        else index.toUInt() to "${track.title ?: track.language ?: "字幕 ${track.index}"} · ${track.codec}"
    }
    val empty get() = tracks.isEmpty() && !comments
    var main: UInt? = null
        private set
    var second: UInt? = null
        private set
    var danmaku = false

    /** One track can't be both: choosing it in one list takes it out of the other. */
    fun chooseMain(track: UInt?) { main = track; if (track != null && second == track) second = null }
    fun chooseSecond(track: UInt?) { second = track; if (track != null && main == track) main = null }

    /** Null = the video alone. */
    fun selection() = if (main == null && second == null && !danmaku) null else DownloadSelection(main, second, danmaku)
}

internal fun EngineBrowser.downloadChoices(source: MediaSource) = DownloadChoices(source, danmakuConfig() != null)

/** 下载此版本 on TV: every choice in one dialog. */
internal fun Stage.chooseDownload(choices: DownloadChoices, accept: (DownloadSelection?) -> Unit) {
    if (choices.empty) return accept(null)
    dialog("下载此版本") { close ->
        val list = context.column()
        val marks = ArrayList<() -> Unit>()
        fun group(title: String, now: () -> UInt?, pick: (UInt?) -> Unit) {
            list.addView(context.text(20, Tv.TEXT3, value = title), linear(top = if (list.childCount == 0) 0 else 24, bottom = 4))
            for ((track, name) in listOf<Pair<UInt?, String>>(null to "不保存") + choices.tracks) {
                val line = PickLine(context, name) { pick(track); marks.forEach { it() } }
                marks += { line.picked = now() == track }
                list.addView(line, linear(FILL, top = 8))
            }
        }
        if (choices.tracks.isNotEmpty()) {
            group("主字幕", { choices.main }, choices::chooseMain)
            group("副字幕", { choices.second }, choices::chooseSecond)
        }
        marks.forEach { it() }
        if (choices.comments) list.addView(SwitchLine(context, "保存弹幕", choices.danmaku) { choices.danmaku = it }, linear(FILL, top = if (list.childCount == 0) 0 else 24))
        // The sheet lets focused buttons glow over its edge; the frame keeps a long list off the buttons below.
        val scroll = LimitedScroll(context, 700).apply { addView(list, frame(FILL)) }
        addView(FrameLayout(context).apply { addView(scroll, frame(FILL)) }, linear(FILL, top = 20))
        val start = PillButton(context, "开始下载", Icon.DOWNLOAD) { close(); accept(choices.selection()) }
        addView(buttons(PillButton(context, "取消", onPress = close), start))
        start
    }
}

/** 下载此版本 on a phone: the same choices, in one touch dialog. */
internal fun MobileActivity.chooseDownload(choices: DownloadChoices, accept: (DownloadSelection?) -> Unit) {
    if (choices.empty) return accept(null)
    val list = LinearLayout(this).apply {
        orientation = LinearLayout.VERTICAL
        setPadding(dp(20), dp(8), dp(20), dp(4))
    }
    val marks = ArrayList<() -> Unit>()
    fun group(title: String, now: () -> UInt?, pick: (UInt?) -> Unit) {
        list.addView(label(title, 13, Tv.TEXT2, true), linear(FILL, top = dp(12)))
        for ((track, name) in listOf<Pair<UInt?, String>>(null to "不保存") + choices.tracks) {
            val line = RadioButton(this).apply {
                text = name
                textSize = 15f
                minHeight = dp(48)
                setTextColor(Tv.WHITE)
                buttonTintList = checkedTint(Tv.ACCENT, 0xFFB5BDCC.toInt())
                setOnClickListener { pick(track); marks.forEach { it() } }
            }
            marks += { line.isChecked = now() == track }
            list.addView(line, linear(FILL))
        }
    }
    if (choices.tracks.isNotEmpty()) {
        group("主字幕", { choices.main }, choices::chooseMain)
        group("副字幕", { choices.second }, choices::chooseSecond)
    }
    marks.forEach { it() }
    if (choices.comments) list.addView(Switch(this).apply {
        text = "保存弹幕"
        textSize = 15f
        minHeight = dp(52)
        thumbTintList = checkedTint(Tv.ACCENT, 0xFFB5BDCC.toInt())
        trackTintList = checkedTint(0xAA818FEB.toInt(), 0x45BDCAE1)
        setTextColor(Tv.WHITE)
        isChecked = choices.danmaku
        setOnCheckedChangeListener { _, on -> choices.danmaku = on }
    }, linear(FILL, top = dp(8)))
    AlertDialog.Builder(this).setTitle("下载此版本").setView(ScrollView(this).apply { addView(list) })
        .setNegativeButton("取消", null).setPositiveButton("开始下载") { _, _ -> accept(choices.selection()) }.show()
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
