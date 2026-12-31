package com.viora.nativeplayer.tv

import android.app.AlertDialog
import android.widget.LinearLayout
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.delay
import uniffi.viora_engine.DownloadEntry
import uniffi.viora_engine.DownloadListener
import uniffi.viora_engine.DownloadState

internal fun MobileActivity.downloadsPage(body: LinearLayout) {
    val queue = browser.downloads(downloadDir)
    MobileForm(this, body).downloadControls()
    val entries = column()
    body.addView(entries, linear(FILL, top = dp(12)))
    fun act(id: String) = work {
        val entry = browser.currentDownload(id, downloadDir)
        when (entry.state) {
            DownloadState.DONE -> play(EnginePlayerActivity.offline(this, entry))
            DownloadState.QUEUED, DownloadState.DOWNLOADING -> queue.pause(id)
            DownloadState.FAILED, DownloadState.PAUSED -> browser.resumeDownload(entry, downloadDir)
        }
    }
    fun remove(entry: DownloadEntry) {
        AlertDialog.Builder(this).setTitle("删除下载？")
            .setMessage("将移除此设备上的《${PlayerRules.title(entry.item)}》及下载文件。")
            .setNegativeButton("取消", null)
            .setPositiveButton("删除") { _, _ -> work { browser.removeDownload(entry, downloadDir) } }.show()
    }
    val updates = Channel<Unit>(Channel.CONFLATED)
    work {
        // Only one transfer runs at a time. Its label belongs to this page's UI thread.
        var active: Pair<DownloadEntry, android.widget.TextView>? = null
        queue.setListener(object : DownloadListener {
            override fun progress(id: String, addedMs: Long, progressSeq: ULong, received: Long, total: Long?) {
                entries.post {
                    val (entry, label) = active ?: return@post
                    if (!label.isAttachedToWindow) return@post
                    val latest = entry.withProgress(id, addedMs, progressSeq, received, total) ?: return@post
                    active = latest to label
                    label.text = downloadLabel(latest)
                }
            }
            override fun changed() { updates.trySend(Unit) }
        })
        try {
            updates.trySend(Unit)
            for (update in updates) {
                val shown = browser.downloadsShown(downloadDir)
                active = null
                entries.removeAllViews()
                if (shown.isEmpty()) entries.addView(emptyState(Icon.DOWNLOAD_FOR_OFFLINE,
                    "暂无下载。在影片详情页选择版本后即可下载。"), linear(FILL, top = dp(40)))
                for (entry in shown) {
                    val (symbol, tint) = when (entry.state) {
                        DownloadState.DONE -> Icon.PLAY_ARROW to 0xFF80D8C5.toInt()
                        DownloadState.FAILED -> Icon.REFRESH to Tv.WARN
                        DownloadState.PAUSED -> Icon.DOWNLOAD to Tv.ACCENT
                        else -> Icon.PAUSE to Tv.ACCENT
                    }
                    entries.addView(row {
                        background = surface()
                        val message = downloadLabel(entry)
                        val status = if (entry.state == DownloadState.DOWNLOADING)
                            label(message, 13, 0xFFACB5CB.toInt()).also { active = entry to it } else null
                        addView(rowWithStatus(PlayerRules.title(entry.item), message, symbol, tint, status) { act(entry.id) },
                            linear(0, weight = 1f))
                        if (entry.canRetryAttachments) addView(tool(Icon.REFRESH, "补下失败附件") {
                            work { browser.saveAttachments(entry, downloadDir, null) }
                        })
                        addView(tool(Icon.DELETE_OUTLINE, "删除下载") { remove(entry) })
                    }, linear(FILL, bottom = dp(10)))
                }
                delay(500)
            }
        } finally {
            active = null
            updates.close()
            queue.setListener(null)
        }
    }
}

private fun downloadLabel(entry: DownloadEntry): String {
    val size = PlayerRules.size(entry.received)
    val message = when (entry.state) {
        DownloadState.DONE -> when {
            entry.played -> "已看完 · 重新播放"
            entry.positionMs > 0L -> "继续播放 · ${PlayerRules.clock(entry.positionMs)}"
            else -> "离线播放 · $size"
        }
        DownloadState.FAILED -> "下载失败 · 点按重试  ${entry.error.orEmpty()}"
        DownloadState.PAUSED -> "已暂停 · 点按继续  $size"
        DownloadState.DOWNLOADING -> "下载中 · 点按暂停  $size" + (entry.total?.let { " / ${PlayerRules.size(it)}" } ?: "")
        DownloadState.QUEUED -> "等待下载 · 点按暂停"
    }
    return listOf(message, entry.attachmentStatus).filter { it.isNotEmpty() }.joinToString(" · ")
}
