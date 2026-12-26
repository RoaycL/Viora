package com.viora.nativeplayer.tv

import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.io.DataInputStream
import java.io.DataOutputStream
import java.io.File
import java.io.FileInputStream
import java.io.FileOutputStream
import java.io.IOException
import java.security.MessageDigest

/** App-private TV snapshot IO; one catalog worker owns writes per directory. */
internal class CatalogSnapshotStore(private val directory: File) {
    sealed interface Read {
        data object Missing : Read
        data object Unreadable : Read
        data class Ready(val rows: List<CatalogRefresh.Row>) : Read
    }

    fun read(scope: String): Read {
        val key = key(scope)
        val target = target(key)
        if (!target.exists()) return Read.Missing
        return try {
            DataInputStream(FileInputStream(target)).use { input ->
                if (input.readInt() != MAGIC) return Read.Unreadable
                val length = input.readInt()
                if (length !in 1..MAX_BYTES) return Read.Unreadable
                val checksum = ByteArray(32).also { input.readFully(it) }
                val bytes = ByteArray(length).also { input.readFully(it) }
                if (input.read() != -1 || !MessageDigest.isEqual(checksum, digest(bytes))) return Read.Unreadable
                decode(key, bytes)
            }
        } catch (_: IOException) {
            Read.Unreadable
        } catch (_: SecurityException) {
            Read.Unreadable
        }
    }

    /** Only pass a completed, current-generation snapshot. Errors never truncate the previous file. */
    @Throws(IOException::class)
    fun write(snapshot: CatalogRefresh.Result.Published) {
        val key = key(snapshot.scope)
        val rows = snapshot.rows
        require(rows.size <= MAX_ROWS) { "Too many catalog rows" }
        val buffer = ByteArrayOutputStream()
        val seen = HashSet<String>()
        DataOutputStream(buffer).use { output ->
            output.writeUTF(key)
            output.writeInt(rows.size)
            for (row in rows) {
                require(encodedRowBytes(row) >= 0 && seen.add(row.id)) { "Invalid catalog snapshot row" }
                output.writeUTF(row.id)
                output.writeUTF(row.title)
                output.writeUTF(row.type)
                if (buffer.size() > MAX_BYTES) throw IOException("Catalog snapshot exceeds local size limit")
            }
        }
        val bytes = buffer.toByteArray()
        if (!directory.mkdirs() && !directory.isDirectory) throw IOException("Catalog snapshot directory unavailable")
        val temp = File.createTempFile("catalog-", ".tmp", directory)
        try {
            FileOutputStream(temp).use { stream ->
                val output = DataOutputStream(stream)
                output.writeInt(MAGIC)
                output.writeInt(bytes.size)
                output.write(digest(bytes))
                output.write(bytes)
                output.flush()
                stream.fd.sync()
            }
            // Both paths are in the app-private directory. Android/Linux rename replaces the entry atomically.
            if (!temp.renameTo(target(key))) throw IOException("Could not replace catalog snapshot")
        } finally {
            // Ignore a cleanup failure; do not mask the useful original write error.
            temp.delete()
        }
    }

    private fun decode(key: String, bytes: ByteArray): Read {
        return DataInputStream(ByteArrayInputStream(bytes)).use { input ->
            if (input.readUTF() != key) return Read.Unreadable
            val count = input.readInt()
            if (count !in 0..MAX_ROWS || count > bytes.size / 6) return Read.Unreadable
            val rows = ArrayList<CatalogRefresh.Row>(count)
            val seen = HashSet<String>()
            repeat(count) {
                val row = CatalogRefresh.Row(input.readUTF(), input.readUTF(), input.readUTF())
                if (encodedRowBytes(row) < 0 || !seen.add(row.id)) return Read.Unreadable
                rows.add(row)
            }
            if (input.read() != -1) return Read.Unreadable
            Read.Ready(java.util.Collections.unmodifiableList(rows))
        }
    }

    private fun target(key: String) = File(directory, "$key.v1")
    private fun key(scope: String): String {
        require(validScope(scope)) { "Invalid catalog scope" }
        return digest(scope.toByteArray(Charsets.UTF_8)).joinToString("") { "%02x".format(it.toInt() and 255) }
    }

    private fun digest(bytes: ByteArray) = MessageDigest.getInstance("SHA-256").digest(bytes)
    companion object {
        private const val MAGIC = 0x56435331
        private const val MAX_ROWS = 100_000
        const val MAX_BYTES = 4 * 1024 * 1024
        const val KEY_AND_COUNT_BYTES = 2 + 64 + 4

        fun validScope(scope: String): Boolean = scope.isNotBlank() && scope.length <= 256 && utfBytes(scope) >= 0

        fun encodedRowBytes(row: CatalogRefresh.Row): Int {
            if (row.id.isBlank() || row.id.length > 256 ||
                row.title.isBlank() || row.title.length > 4096 ||
                (row.type != "Movie" && row.type != "Series")) return -1
            val id = utfBytes(row.id)
            val title = utfBytes(row.title)
            if (id < 0 || title < 0) return -1
            return 6 + id + title + row.type.length
        }

        // DataOutputStream.writeUTF counts bytes per UTF-16 unit, not code point.
        // Reject unpaired surrogates so VCS1 files also open in the WinUI reader.
        private fun utfBytes(value: String): Int {
            var bytes = 0
            for ((index, char) in value.withIndex()) {
                if (char.isHighSurrogate() && value.getOrNull(index + 1)?.isLowSurrogate() != true ||
                    char.isLowSurrogate() && value.getOrNull(index - 1)?.isHighSurrogate() != true) return -1
                bytes += when (char.code) {
                    in 1..127 -> 1
                    in 0..2047 -> 2
                    else -> 3
                }
            }
            return bytes
        }
    }
}
