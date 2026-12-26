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
    val entries = column()
    body.addView(entries, linear(FILL))
    fun current(id: String) = browser.downloadsShown(downloadDir).firstOrNull { it.id == id }
        ?: throw FormException("此下载已删除或账号已切换，请刷新")
    fun act(id: String) = work {
        val entry = current(id)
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
            .setPositiveButton("删除") { _, _ -> work { queue.remove(current(entry.id).id) } }.show()
    }
    val updates = Channel<Unit>(Channel.CONFLATED)
    work {
        queue.setListener(object : DownloadListener {
            override fun changed() { updates.trySend(Unit) }
        })
        try {
            updates.trySend(Unit)
            for (update in updates) {
                val shown = browser.downloadsShown(downloadDir)
                entries.removeAllViews()
                if (shown.isEmpty()) entries.addView(label("暂无下载。在影片详情页选择版本后即可下载。", 15, Tv.TEXT2))
                for (entry in shown) {
                    entries.addView(row {
                        addView(row(PlayerRules.title(entry.item), downloadLabel(entry)) { act(entry.id) }, linear(0, weight = 1f))
                        addView(tool(Icon.DELETE_OUTLINE, "删除下载") { remove(entry) })
                    }, linear(FILL))
                }
                delay(500)
            }
        } finally {
            updates.close()
            queue.setListener(null)
        }
    }
}

private fun downloadLabel(entry: DownloadEntry): String {
    val size = PlayerRules.size(entry.received)
    return when (entry.state) {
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
}
