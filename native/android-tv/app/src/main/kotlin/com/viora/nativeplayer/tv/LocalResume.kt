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
import android.widget.Toast
import java.io.File
import java.util.concurrent.Executors

/** Reads just two optional provider fields off the UI thread. No retained URI grant. */
internal object LocalResume {
    // A provider may ignore cancellation. Never let a hung query block a pending disk write.
    private val providers = Executors.newSingleThreadExecutor()
    private val io = Executors.newSingleThreadExecutor()
    private var writeFailed = false // only touched on io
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
        providers.execute {
            if (signal.isCanceled) return@execute
            val key = try {
                identity(app, uri, signal)
            } catch (_: RuntimeException) {
                if (!signal.isCanceled) Log.w("VioraTV", "resume_lookup_failed")
                null
            }
            // A reopen must wait for all earlier commits, including the previous player's stop.
            io.execute read@{
                if (signal.isCanceled) return@read
                val session = if (key == null) null else try {
                    val prefs = app.getSharedPreferences("local-resume-v1", Context.MODE_PRIVATE)
                    ResumeSession(prefs.getLong(key, 0L)) { ms -> io.execute { save(app, prefs, key, ms) } }
                } catch (failure: RuntimeException) {
                    Log.w("VioraTV", "operation=local_resume stage=read outcome=failed errorCode=${failure.javaClass.simpleName}")
                    null
                }
                main.post {
                    main.removeCallbacks(timeout)
                    val pending = callback
                    callback = null
                    if (session == null) pending?.invoke(null, ResumeSession(0) {}) else pending?.invoke(key, session)
                }
            }
        }
        return signal
    }

    private fun save(app: Context, prefs: SharedPreferences, key: String, positionMs: Long) {
        val error = try {
            val edit = prefs.edit()
            if (positionMs > 0) edit.putLong(key, positionMs) else edit.remove(key)
            if (edit.commit()) {
                writeFailed = false
                return
            }
            "commit_false"
        } catch (failure: RuntimeException) {
            failure.javaClass.simpleName
        }
        val line = "operation=local_resume stage=commit outcome=failed errorCode=$error"
        Log.e("VioraTV", line)
        AppLog.write(line)
        if (!writeFailed) main.post { Toast.makeText(app, R.string.resume_save_failed, Toast.LENGTH_LONG).show() }
        writeFailed = true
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
