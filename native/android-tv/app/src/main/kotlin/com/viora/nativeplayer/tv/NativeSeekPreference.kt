package com.viora.nativeplayer.tv

import android.content.Context
import android.system.ErrnoException
import android.system.Os
import java.io.File
import java.io.IOException
import java.util.concurrent.Executors

/** Preview settings are isolated from stable Flutter and the system. */
internal object NativeSeekPreference {
    const val defaultSeconds = 10
    val options = listOf(5, 10, 15, 30)
    private val executor = Executors.newSingleThreadExecutor { job ->
        Thread(job, "viora-seek-preference").apply { isDaemon = true }
    }

    private fun file(context: Context) = File(context.applicationContext.filesDir, "native_seek_step_v1")

    fun read(context: Context): Pair<Int, Boolean> {
        return try {
            RustCore.checkAbi()
            val file = file(context)
            if (!file.exists()) return defaultSeconds to true
            if (file.length() !in 1L..4L) return defaultSeconds to false
            val seconds = file.readText(Charsets.US_ASCII).trim().toIntOrNull() ?: return defaultSeconds to false
            val valid = RustCore.preferredSeekMs(seconds) > 0
            (if (valid) seconds else defaultSeconds) to valid
        } catch (_: IOException) {
            defaultSeconds to false
        } catch (_: SecurityException) {
            defaultSeconds to false
        } catch (_: LinkageError) {
            defaultSeconds to false
        }
    }

    fun milliseconds(context: Context): Long {
        val value = RustCore.preferredSeekMs(read(context).first)
        return if (value > 0) value else 10_000L
    }

    fun write(context: Context, seconds: Int, complete: (Boolean) -> Unit) {
        val app = context.applicationContext
        executor.execute {
            val ok = try {
                RustCore.checkAbi()
                if (RustCore.preferredSeekMs(seconds) <= 0) false
                else {
                    val dest = file(app)
                    val temp = File.createTempFile("seek-", ".tmp", app.filesDir)
                    try {
                        temp.outputStream().use {
                            it.write("$seconds\n".toByteArray(Charsets.US_ASCII))
                            it.fd.sync()
                        }
                        Os.rename(temp.absolutePath, dest.absolutePath)
                        true
                    } finally {
                        temp.delete()
                    }
                }
            } catch (_: IOException) {
                false
            } catch (_: ErrnoException) {
                false
            } catch (_: SecurityException) {
                false
            } catch (_: LinkageError) {
                false
            }
            complete(ok)
        }
    }
}
