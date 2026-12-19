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
        executor.execute { complete(write(directory, value) { rename -> rename(); true }) }
    }

    private fun write(
        directory: File, value: Int, renameFile: (File, File) -> Unit = ::renameOnAndroid,
        publish: (() -> Unit) -> Boolean,
    ): Boolean =
        try {
            val temp = File.createTempFile("playback-", ".tmp", directory)
            try {
                temp.outputStream().use {
                    it.write("$value\n".toByteArray(Charsets.US_ASCII))
                    it.fd.sync()
                }
                publish {
                    renameFile(temp, File(directory, filename))
                    if (this == SEEK_SECONDS) seekGeneration = Any()
                }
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

    private fun seekState(directory: File): NativeSeekState? {
        check(this == SEEK_SECONDS)
        val file = File(directory, filename)
        try {
            val scope = directory.canonicalFile
            if (!directory.isDirectory || !directory.canRead() ||
                file.canonicalFile != File(scope, filename)) return null
            if (!file.exists()) return NativeSeekState(null, default, seekGeneration, 0L, scope)
            if (!file.isFile) return null
            val modified = file.lastModified()
            return RandomAccessFile(file, "r").use { input ->
                val size = input.length()
                if (size !in 1L..5L) return null
                val bytes = ByteArray(size.toInt())
                input.readFully(bytes)
                if (input.read() != -1 || file.lastModified() != modified || !file.isFile) return null
                val raw = String(bytes, Charsets.US_ASCII)
                val value = options.firstOrNull { it.toString() == raw.removeSuffix("\n") } ?: return null
                NativeSeekState(raw, value, seekGeneration, modified, scope)
            }
        } catch (_: IOException) {
            return null
        } catch (_: SecurityException) {
            return null
        }
    }

    companion object {
        // Opening a player immediately after OK must observe the preceding save, not race fsync.
        private val executor = Executors.newSingleThreadExecutor { job ->
            Thread(job, "viora-playback-settings").apply { isDaemon = true }
        }

        private var seekGeneration = Any() // confined to the serialized playback-settings writer

        fun previewSeekImport(directory: File, seconds: Int, complete: (SeekImportAttempt?) -> Unit) {
            require(seconds in SEEK_SECONDS.options)
            executor.execute {
                complete(SEEK_SECONDS.seekState(directory)?.let { SeekImportAttempt(it, seconds) })
            }
        }

        fun confirmSeekImport(
            directory: File, attempt: SeekImportAttempt,
            renameFile: (File, File) -> Unit = ::renameOnAndroid,
            complete: (SeekImportResult) -> Unit,
        ) {
            executor.execute {
                val choice = SEEK_SECONDS
                val already = attempt.preflight(choice.seekState(directory))
                if (already != null) {
                    complete(already)
                    return@execute
                }
                var refused: SeekImportResult? = null
                val written = choice.write(directory, attempt.after, renameFile) { rename ->
                    // Revalidate immediately before the atomic publication,
                    // after fsync; normal TV seeks use this same queue.
                    refused = attempt.preflight(choice.seekState(directory))
                    refused == null && attempt.publish(rename)
                }
                complete(when {
                    refused != null -> requireNotNull(refused)
                    attempt.cancelled() -> SeekImportResult.CANCELLED
                    !written -> SeekImportResult.FAILED
                    choice.seekState(directory)?.raw == "${attempt.after}\n" -> SeekImportResult.SAVED
                    else -> SeekImportResult.FAILED
                })
            }
        }

        fun load(directory: File, complete: (Map<PlaybackSetting, Choice>) -> Unit) {
            executor.execute { complete(entries.associateWith { it.read(directory) }) }
        }
    }
}

private fun renameOnAndroid(temp: File, target: File) {
    Os.rename(temp.absolutePath, target.absolutePath)
}
