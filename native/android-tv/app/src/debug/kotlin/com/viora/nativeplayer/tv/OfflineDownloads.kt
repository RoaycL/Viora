package com.viora.nativeplayer.tv

import android.content.Intent
import android.net.Uri
import android.system.ErrnoException
import android.system.Os
import android.system.OsConstants
import android.text.TextUtils
import android.view.View
import android.widget.Button
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.TextView
import androidx.media3.common.MediaItem
import androidx.media3.common.util.UnstableApi
import androidx.media3.datasource.ByteArrayDataSource
import androidx.media3.exoplayer.source.ProgressiveMediaSource
import java.io.File
import java.io.IOException
import java.security.MessageDigest
import java.util.UUID
import java.util.concurrent.Executors

/**
 * Synthetic Downloads, installed only by instrumentation in this process. No launcher
 * extra, Flutter storage, database, provider credentials or network dependency.
 */
@androidx.annotation.OptIn(UnstableApi::class)
internal class OfflineDownloads(private val activity: MainActivity) {
    data class Key(val server: String, val account: String, val item: String, val source: String)

    // Only the completed state is eligible; incomplete metadata never grants playback.
    data class Record(
        val key: Key, val title: String, val done: Boolean, val received: Long, val total: Long?, val sha256: String,
    )

    private class Fixture(val directory: File, val server: String, val account: String, val rows: List<Record>)
    private class Shelf(val tab: Button, val status: TextView, val view: ScrollView, val list: LinearLayout) {
        var focus: Button? = null
        var launch: Button? = null
        var returning: Button? = null
    }

    private var fixture: Fixture? = null
    private var shelf: Shelf? = null
    private var worker: java.util.concurrent.ExecutorService? = null
    val available: Boolean get() = fixture != null

    @androidx.annotation.VisibleForTesting
    fun bind(root: File, server: String, account: String, records: List<Record>) {
        check(root.absoluteFile.parentFile == activity.filesDir.absoluteFile && root.name.matches(directoryName))
        check(server.matches(keyPart) && account.matches(keyPart) && records.size <= 16)
        fixture = Fixture(root, server, account, records.toList())
        activity.refreshOfflineDownloads()
    }

    @androidx.annotation.VisibleForTesting
    fun unbind() {
        fixture = null
        activity.refreshOfflineDownloads()
    }

    fun show(tab: Button, status: TextView): Boolean {
        val selected = fixture ?: return false
        val content = activity.findViewById<LinearLayout>(R.id.home_content)
        val list = LinearLayout(activity).apply {
            id = R.id.offline_download_list
            orientation = LinearLayout.VERTICAL
        }
        val scroll = ScrollView(activity).apply { addView(list) }
        val panel = Shelf(tab, status, scroll, list)
        shelf = panel
        content.addView(scroll, content.indexOfChild(status), LinearLayout.LayoutParams(
            LinearLayout.LayoutParams.MATCH_PARENT, 0, 1f,
        ))
        status.setText(R.string.offline_download_loading)
        submit {
            val duplicates = selected.rows.groupingBy(Record::key).eachCount()
            val coreReady = try {
                RustCore.checkAbi()
                true
            } catch (failure: LinkageError) {
                reportMissingCore(failure)
                false
            }
            val playable = if (coreReady) selected.rows.filter { duplicates[it.key] == 1 && verified(selected, it) != null } else emptyList()
            activity.runOnUiThread {
                if (!current(panel, selected)) return@runOnUiThread
                for (record in playable) add(panel, selected, record)
                link(panel)
                status.setText(when {
                    selected.rows.isEmpty() -> R.string.offline_download_empty
                    playable.isEmpty() -> R.string.offline_download_unavailable
                    playable.size != selected.rows.size -> R.string.offline_download_partial
                    else -> R.string.offline_download_ready
                })
            }
        }
        return true
    }

    private fun add(panel: Shelf, selected: Fixture, record: Record) {
        panel.list.addView(Button(activity).apply {
            id = View.generateViewId()
            text = record.title
            isAllCaps = false
            maxLines = 1
            ellipsize = TextUtils.TruncateAt.END
            setTextColor(-1)
            setBackgroundResource(R.drawable.home_tab)
            setOnFocusChangeListener { _, focused ->
                if (focused) panel.focus = this else if (panel.launch === this) panel.launch = null
            }
            setOnClickListener { launch(panel, selected, record, this) }
        })
    }

    private fun link(panel: Shelf) {
        val list = panel.list
        for (i in 0 until list.childCount) {
            val row = list.getChildAt(i)
            row.nextFocusUpId = if (i == 0) panel.tab.id else list.getChildAt(i - 1).id
            row.nextFocusDownId = if (i == list.childCount - 1) row.id else list.getChildAt(i + 1).id
            row.nextFocusLeftId = row.id
            row.nextFocusRightId = row.id
        }
    }

    private fun launch(panel: Shelf, selected: Fixture, record: Record, row: Button) {
        if (!current(panel, selected) || panel.launch != null || !row.isFocused) return
        panel.launch = row
        submit {
            val verified = verified(selected, record)
            activity.runOnUiThread {
                if (panel.launch !== row) return@runOnUiThread
                panel.launch = null
                if (!current(panel, selected) || !row.isFocused || !activity.hasWindowFocus()) return@runOnUiThread
                if (verified == null) {
                    panel.tab.requestFocus()
                    panel.list.removeView(row)
                    panel.focus = null
                    link(panel)
                    panel.status.setText(R.string.offline_download_changed)
                    return@runOnUiThread
                }
                val token = "viora.offline.${UUID.randomUUID()}"
                val playback = OfflinePlayback(verified.uri, ProgressiveMediaSource.Factory {
                    // Media3 can open/seek repeatedly, but cannot reopen the original path.
                    ByteArrayDataSource(verified.bytes)
                }.createMediaSource(MediaItem.fromUri(verified.uri)))
                pending = Pending(token, playback)
                panel.returning = row
                try {
                    // The non-exported activity consumes this one-shot, process-private token;
                    // there are no playback, storage or network extras, even on this Intent.
                    activity.startActivity(Intent(activity, PlaybackActivity::class.java).setAction(token))
                } catch (_: android.content.ActivityNotFoundException) {
                    pending = null
                    panel.returning = null
                    panel.status.setText(R.string.offline_download_changed)
                }
            }
        }
    }

    private class Verified(val uri: Uri, val bytes: ByteArray)

    private fun verified(fixture: Fixture, record: Record): Verified? {
        val key = record.key
        val total = record.total ?: return null
        if (key.server != fixture.server || key.account != fixture.account ||
            !key.item.matches(keyPart) || !key.source.matches(keyPart) || record.title.isBlank() ||
            record.title.length > 256 || !record.done || total !in 1L..262_144L || record.received != total ||
            !record.sha256.matches(digestFormat)) return null

        val file = File(fixture.directory, "${key.item}.${key.source}.mp4")
        return try {
            // Only a direct, instrumentation-created child of internal filesDir is allowed.
            // O_NOFOLLOW refuses final symlinks; O_NONBLOCK avoids blocking before fstat on a FIFO.
            if (!OsConstants.S_ISDIR(Os.lstat(fixture.directory.path).st_mode)) return null
            // Like Windows, fail closed if a part for this exact copy coexists.
            try {
                Os.lstat(file.path + ".part")
                return null
            } catch (absence: ErrnoException) {
                if (absence.errno != OsConstants.ENOENT) return null
            }
            val fd = Os.open(file.path, OsConstants.O_RDONLY or OsConstants.O_NOFOLLOW or OsConstants.O_NONBLOCK, 0)
            try {
                val stat = Os.fstat(fd)
                if (!OsConstants.S_ISREG(stat.st_mode) || stat.st_size !in 1L..262_144L) return null
                if (stat.st_size != total) return null
                val bytes = ByteArray(total.toInt())
                var offset = 0
                while (offset < bytes.size) {
                    val n = Os.read(fd, bytes, offset, bytes.size - offset)
                    if (n <= 0) return null
                    offset += n
                }
                val intact = Os.read(fd, ByteArray(1), 0, 1) == 0 &&
                    MessageDigest.getInstance("SHA-256").digest(bytes).joinToString("") { "%02x".format(it) } ==
                    record.sha256
                val state = RustCore.offlineStatus(MATCH, DONE, record.received, total, FINAL, offset.toLong(),
                    if (intact) 1 else 0)
                if (state == READY) Verified(Uri.fromFile(file), bytes) else null
            } finally {
                Os.close(fd)
            }
        } catch (failure: LinkageError) {
            reportMissingCore(failure)
            null
        } catch (_: ErrnoException) {
            null
        } catch (_: IOException) {
            null
        } catch (_: SecurityException) {
            null
        }
    }

    private fun reportMissingCore(failure: LinkageError) {
        android.util.Log.e("VioraTV", "operation=offline_download stage=verify_core outcome=unavailable code=${failure.javaClass.simpleName}")
    }

    private fun current(panel: Shelf, selected: Fixture) =
        shelf === panel && fixture === selected && !activity.isFinishing && !activity.isDestroyed

    fun focus() {
        val panel = shelf ?: return
        (panel.focus ?: panel.list.getChildAt(0))?.requestFocus()
    }

    fun hide() {
        val panel = shelf ?: return
        shelf = null
        activity.findViewById<LinearLayout>(R.id.home_content).removeView(panel.view)
    }

    fun pause() { shelf?.launch = null }

    fun resume() {
        val panel = shelf ?: return
        val row = panel.returning ?: return
        panel.returning = null
        if (row.parent === panel.list) row.requestFocus()
    }

    fun destroy() {
        shelf = null
        fixture = null
        worker?.shutdownNow()
    }

    private fun submit(task: () -> Unit) {
        val queue = worker ?: Executors.newSingleThreadExecutor { Thread(it, "viora-offline-fixture") }
            .also { worker = it }
        queue.execute(task)
    }

    private class Pending(val token: String, val playback: OfflinePlayback)

    companion object {
        // Wire values from viora_offline_status_v1. The C/JNI bridge accepts only known tags.
        private const val MATCH = 1
        private const val DONE = 4
        private const val FINAL = 3
        private const val READY = 1
        private val keyPart = Regex("[a-z0-9][a-z0-9_-]{0,63}")
        private val directoryName = Regex("viora-download-smoke-[a-f0-9-]{36}")
        private val digestFormat = Regex("[a-f0-9]{64}")
        // Only called on the main thread. A missing token (including process death) fails closed.
        private var pending: Pending? = null

        fun take(action: String?): OfflinePlayback? {
            val entry = pending?.takeIf { it.token == action } ?: return null
            pending = null
            return entry.playback
        }
    }
}
