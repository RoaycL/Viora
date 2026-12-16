package com.viora.nativeplayer.tv

import android.system.ErrnoException
import android.system.Os
import java.io.File
import java.io.IOException
import java.io.RandomAccessFile
import java.util.concurrent.Executors

/** Native-only settings. Keep the existing seek file compatible; never open stable Flutter data. */
internal enum class PlaybackSetting(
    private val filename: String,
    val options: List<Int>,
    val default: Int,
) {
    BUFFER_MIB("native_buffer_mib_v1", listOf(64, 256, 512, 1024, 2048), 256),
    SUBTITLE("native_subtitle_v1", listOf(0, 1, 2, 3, 4), 0),
    SEEK_SECONDS("native_seek_step_v1", listOf(5, 10, 15, 30), 10);

    data class Choice(val value: Int, val readable: Boolean)

    fun read(directory: File): Choice {
        val file = File(directory, filename)
        try {
            if (!file.exists()) return Choice(default, directory.isDirectory && directory.canRead())
            if (file.isFile) RandomAccessFile(file, "r").use { input ->
                // Read a single bounded record; never accept a valid prefix of a corrupt file.
                val size = input.length()
                if (size !in 1L..5L) return Choice(default, false)
                val bytes = ByteArray(size.toInt())
                input.readFully(bytes)
                val value = String(bytes, Charsets.US_ASCII).removeSuffix("\n")
                options.firstOrNull { it.toString() == value }?.let { return Choice(it, true) }
            }
        } catch (_: IOException) {
            // Report a corrupt/unreadable preference separately from a clean first run.
        } catch (_: SecurityException) {
            // Same fallback if Android refuses access.
        }
        return Choice(default, false)
    }

    fun save(directory: File, value: Int, complete: (Boolean) -> Unit) {
        require(value in options) { "Unsupported $name choice: $value" }
        executor.execute {
            val ok = try {
                val temp = File.createTempFile("playback-", ".tmp", directory)
                try {
                    temp.outputStream().use {
                        it.write("$value\n".toByteArray(Charsets.US_ASCII))
                        it.fd.sync()
                    }
                    Os.rename(temp.absolutePath, File(directory, filename).absolutePath)
                    true
                } finally {
                    temp.delete()
                }
            } catch (_: IOException) {
                false
            } catch (_: ErrnoException) {
                false
            } catch (_: SecurityException) {
                false
            }
            complete(ok)
        }
    }

    companion object {
        // Opening a player immediately after OK must observe the preceding save, not race fsync.
        private val executor = Executors.newSingleThreadExecutor { job ->
            Thread(job, "viora-playback-settings").apply { isDaemon = true }
        }

        fun load(directory: File, complete: (Map<PlaybackSetting, Choice>) -> Unit) {
            executor.execute { complete(entries.associateWith { it.read(directory) }) }
        }
    }
}
