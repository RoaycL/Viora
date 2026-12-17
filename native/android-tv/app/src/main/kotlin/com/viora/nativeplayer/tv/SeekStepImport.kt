package com.viora.nativeplayer.tv

import android.app.Activity
import android.app.AlertDialog
import android.content.ActivityNotFoundException
import android.content.ContentResolver
import android.content.Intent
import android.net.Uri
import android.os.CancellationSignal
import android.os.Handler
import android.os.Looper
import android.os.ParcelFileDescriptor
import android.system.Os
import android.system.OsConstants
import android.view.ViewTreeObserver
import androidx.activity.ComponentActivity
import androidx.activity.result.contract.ActivityResultContracts
import java.lang.ref.WeakReference
import java.util.concurrent.RejectedExecutionException
import java.util.concurrent.SynchronousQueue
import java.util.concurrent.ThreadPoolExecutor
import java.util.concurrent.TimeUnit

/** Release TV only: one explicit local document grant can propose one native setting. */
internal class SeekStepImport(
    private val host: ComponentActivity,
    private val onSettings: () -> Boolean,
    private val status: (Int) -> Unit,
    private val applied: (Int) -> Unit,
) {
    private class Session {
        val signal = CancellationSignal()
        var deadline: Runnable? = null
        var attempt: SeekImportAttempt? = null
        var dialog: AlertDialog? = null
        var confirmed = false
    }

    private val main = Handler(Looper.getMainLooper())
    private var picking = false
    private var active: Session? = null
    val busy: Boolean get() = picking || active != null

    private val picker = host.registerForActivityResult(ActivityResultContracts.StartActivityForResult()) { result ->
        if (!picking) return@registerForActivityResult // Ignore a restored/unowned result.
        picking = false
        if (!visible() || result.resultCode == Activity.RESULT_CANCELED) return@registerForActivityResult
        val uri = result.data?.data
        if (result.resultCode != Activity.RESULT_OK || uri == null || !isDocument(uri.scheme, uri.authority)) {
            status(R.string.seek_import_invalid)
            return@registerForActivityResult
        }
        read(uri)
    }

    fun choose() {
        if (!visible() || busy) return
        picking = true
        try {
            picker.launch(Intent(Intent.ACTION_OPEN_DOCUMENT).apply {
                type = "application/json"
                addCategory(Intent.CATEGORY_OPENABLE)
                putExtra(Intent.EXTRA_LOCAL_ONLY, true)
            })
        } catch (_: ActivityNotFoundException) {
            picking = false
            status(R.string.seek_import_no_picker)
        } catch (_: SecurityException) {
            picking = false
            status(R.string.seek_import_invalid)
        }
    }

    fun leaveSettings() {
        active?.let {
            discard(it)
            if (visible()) status(R.string.seek_import_cancelled)
        }
    }

    fun destroy() {
        picking = false
        leaveSettings()
    }

    private fun visible() = !host.isFinishing && !host.isDestroyed && onSettings()
    private fun current(session: Session) = visible() && active === session

    private fun read(uri: Uri) {
        val session = Session()
        active = session
        val resolver = host.applicationContext.contentResolver
        val receiver = WeakReference(this)
        val signal = session.signal
        session.deadline = Runnable {
            if (current(session)) {
                discard(session)
                status(R.string.seek_import_read_timeout)
            }
        }.also { main.postDelayed(it, 4_000L) }
        status(R.string.seek_import_reading)
        try {
            reader.execute {
                val next = readPlan(resolver, uri, signal)
                receiver.get()?.let { controller -> controller.main.post { controller.preview(session, next) } }
            }
        } catch (_: RejectedExecutionException) {
            discard(session)
            status(R.string.seek_import_read_timeout)
        }
    }

    private fun preview(session: Session, after: Int?) {
        if (!current(session)) return
        session.deadline?.let(main::removeCallbacks)
        session.deadline = null
        if (after == null) {
            discard(session)
            status(R.string.seek_import_invalid)
            return
        }
        PlaybackSetting.previewSeekImport(host.filesDir, after) { attempt ->
            main.post {
                if (!current(session)) {
                    attempt?.cancel()
                } else if (attempt == null || attempt.before.seconds == attempt.after) {
                    discard(session)
                    status(if (attempt == null) R.string.seek_import_unreadable else R.string.seek_import_unchanged)
                } else {
                    session.attempt = attempt
                    confirmDialog(session, attempt)
                }
            }
        }
    }

    private fun confirmDialog(session: Session, attempt: SeekImportAttempt) {
        val dialog = AlertDialog.Builder(host)
            .setTitle(R.string.seek_import_confirm_title)
            .setMessage(host.getString(R.string.seek_import_confirm_message, attempt.before.seconds, attempt.after))
            .setNegativeButton(android.R.string.cancel) { _, _ -> cancelPreview(session) }
            .setPositiveButton(R.string.seek_import_apply) { _, _ -> save(session, attempt) }
            .create()
        session.dialog = dialog
        dialog.setOnCancelListener { cancelPreview(session) }
        dialog.setOnDismissListener { if (!session.confirmed) cancelPreview(session) }
        dialog.show()

        val decor = dialog.window?.decorView ?: run { cancelPreview(session); return }
        val cancel = dialog.getButton(AlertDialog.BUTTON_NEGATIVE)
        val apply = dialog.getButton(AlertDialog.BUTTON_POSITIVE)
        // OnShow may run before this window gets input focus. Keep Apply out of the
        // default focus path until the owned window has actually focused Cancel.
        apply.isEnabled = false
        cancel.isFocusableInTouchMode = true
        cancel.requestFocus()
        val initialFocus = object : ViewTreeObserver.OnWindowFocusChangeListener {
            override fun onWindowFocusChanged(hasFocus: Boolean) {
                if (!hasFocus || !current(session) || session.dialog !== dialog || !dialog.isShowing) return
                if (!cancel.hasFocus()) cancel.requestFocus()
                if (!cancel.hasFocus()) return
                decor.viewTreeObserver.removeOnWindowFocusChangeListener(this)
                // One-shot: subsequent user navigation and window refocus are not overridden.
                apply.isEnabled = true
            }
        }
        decor.viewTreeObserver.addOnWindowFocusChangeListener(initialFocus)
        initialFocus.onWindowFocusChanged(decor.hasWindowFocus())
    }

    private fun cancelPreview(session: Session) {
        if (active !== session) return
        discard(session)
        if (visible()) status(R.string.seek_import_cancelled)
    }

    private fun save(session: Session, attempt: SeekImportAttempt) {
        if (!current(session) || !attempt.confirm()) return
        session.confirmed = true
        PlaybackSetting.confirmSeekImport(host.filesDir, attempt) { result ->
            main.post {
                // A committed value still updates the row if the app paused
                // just after rename; before rename stop cancels the permit.
                if (result == SeekImportResult.SAVED && !host.isFinishing && !host.isDestroyed) applied(attempt.after)
                if (active === session) {
                    discard(session)
                    if (visible()) status(when (result) {
                        SeekImportResult.SAVED -> R.string.seek_import_saved
                        SeekImportResult.UNCHANGED -> R.string.seek_import_unchanged
                        SeekImportResult.STALE -> R.string.seek_import_stale
                        SeekImportResult.UNREADABLE -> R.string.seek_import_unreadable
                        SeekImportResult.CANCELLED -> R.string.seek_import_cancelled
                        SeekImportResult.FAILED -> R.string.playback_setting_save_failed
                    })
                }
            }
        }
    }

    private fun discard(session: Session) {
        if (active !== session) return
        active = null
        session.deadline?.let(main::removeCallbacks)
        session.deadline = null
        session.attempt?.cancel()
        session.dialog?.setOnDismissListener(null)
        session.dialog?.dismiss()
        session.dialog = null
        // Cancellation can call through Binder, never block the TV's UI.
        try { canceller.execute { session.signal.cancel() } } catch (_: RejectedExecutionException) { }
    }

    companion object {
        private fun singleWorker(name: String) = ThreadPoolExecutor(
            1, 1, 0L, TimeUnit.MILLISECONDS, SynchronousQueue<Runnable>(),
        ) { work -> Thread(work, name).apply { isDaemon = true } }

        // A misbehaving provider cannot create an unbounded queue of reads;
        // the preview expires even if its document provider does not respond.
        private val reader = singleWorker("viora-seek-plan")
        private val canceller = singleWorker("viora-seek-cancel")

        private fun readPlan(resolver: ContentResolver, uri: Uri, signal: CancellationSignal): Int? {
            return try {
                val descriptor = resolver.openFileDescriptor(uri, "r", signal) ?: return null
                ParcelFileDescriptor.AutoCloseInputStream(descriptor).use { file ->
                    val fd = descriptor.fileDescriptor
                    val stat = Os.fstat(fd)
                    if (!OsConstants.S_ISREG(stat.st_mode) || stat.st_size !in 1L..SeekStepPlan.MAX_BYTES.toLong())
                        return null
                    val bytes = ByteArray(stat.st_size.toInt())
                    try {
                        var offset = 0
                        while (offset < bytes.size) {
                            signal.throwIfCanceled()
                            val count = file.read(bytes, offset, bytes.size - offset)
                            if (count <= 0) return null
                            offset += count
                        }
                        if (file.read() != -1 || Os.fstat(fd).st_size != stat.st_size) return null
                        SeekStepPlan.decode(bytes)
                    } finally {
                        bytes.fill(0)
                    }
                }
            } catch (_: Exception) {
                null
            }
        }
    }
}
