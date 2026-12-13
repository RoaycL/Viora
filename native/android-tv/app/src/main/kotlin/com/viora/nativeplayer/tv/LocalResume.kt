package com.viora.nativeplayer.tv

import android.content.Context
import android.content.SharedPreferences
import android.net.Uri
import android.os.CancellationSignal
import android.os.Handler
import android.os.Looper
import android.provider.DocumentsContract.Document
import android.provider.OpenableColumns
import android.util.Log
import java.io.File
import java.util.concurrent.Executors

/** Reads just two optional provider fields off the UI thread. No retained URI grant. */
internal object LocalResume {
    private val io = Executors.newSingleThreadExecutor()
    private val main = Handler(Looper.getMainLooper())

    fun load(context: Context, uri: Uri, ready: (String?, ResumeSession) -> Unit): CancellationSignal {
        val app = context.applicationContext
        val signal = CancellationSignal()
        // Drop the activity reference even if a faulty provider ignores cancellation.
        var callback: ((String?, ResumeSession) -> Unit)? = ready
        signal.setOnCancelListener { callback = null }
        val timeout = Runnable {
            val pending = callback ?: return@Runnable
            signal.cancel()
            Log.w("VioraTV", "resume_lookup_timeout")
            pending(null, ResumeSession(0) {})
        }
        main.postDelayed(timeout, 3_000L)
        io.execute {
            if (signal.isCanceled) return@execute
            val entry = try {
                val key = identity(app, uri, signal)
                val prefs = app.getSharedPreferences("local-resume-v1", Context.MODE_PRIVATE)
                val stored = prefs.getLong(key, 0L)
                key to ResumeSession(stored) { ms -> save(prefs, key, ms) }
            } catch (_: RuntimeException) {
                if (!signal.isCanceled) Log.w("VioraTV", "resume_lookup_failed")
                null to ResumeSession(0) {}
            }
            main.post {
                main.removeCallbacks(timeout)
                val pending = callback
                callback = null
                pending?.invoke(entry.first, entry.second)
            }
        }
        return signal
    }

    private fun save(prefs: SharedPreferences, key: String, positionMs: Long) {
        // apply() synchronously publishes the new value to subsequent opens. Android
        // drains the ordered disk writes on lifecycle transitions, including onStop.
        val edit = prefs.edit()
        if (positionMs > 0) edit.putLong(key, positionMs) else edit.remove(key)
        edit.apply()
    }

    private fun identity(context: Context, uri: Uri, signal: CancellationSignal): String {
        if (uri.scheme == "file") {
            val file = File(requireNotNull(uri.path))
            return resumeKey(uri.toString(), file.length(), file.lastModified())
        }
        val fields = arrayOf(OpenableColumns.SIZE, Document.COLUMN_LAST_MODIFIED)
        var size: Long? = null
        var modified: Long? = null
        try {
            context.contentResolver.query(uri, fields, null, null, null, signal)?.use { row ->
                if (row.moveToFirst()) {
                    fun read(column: String): Long? {
                        val i = row.getColumnIndex(column)
                        return if (i < 0 || row.isNull(i)) null else row.getLong(i)
                    }
                    size = read(OpenableColumns.SIZE)?.takeIf { it >= 0 }
                    modified = read(Document.COLUMN_LAST_MODIFIED)?.takeIf { it > 0 }
                }
            }
        } catch (_: IllegalArgumentException) {
            // Some pickers expose only the opaque document URI and reject optional columns.
            Log.i("VioraTV", "resume_metadata_unavailable")
        }
        return resumeKey(uri.toString(), size, modified)
    }
}
