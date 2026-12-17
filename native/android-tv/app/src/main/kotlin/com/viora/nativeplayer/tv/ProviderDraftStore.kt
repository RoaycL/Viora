package com.viora.nativeplayer.tv

import android.system.ErrnoException
import android.system.Os
import java.io.File
import java.io.IOException
import java.io.RandomAccessFile
import java.nio.ByteBuffer
import java.nio.charset.CharacterCodingException
import java.util.Collections
import java.util.UUID

internal enum class DraftProvider(val wire: Int, val title: String) {
    EMBY(1, "Emby"), JELLYFIN(2, "Jellyfin"), PLEX(3, "Plex"), FNOS(4, "fnOS");

    companion object { fun fromWire(value: Int) = entries.firstOrNull { it.wire == value } }
}

internal data class ProviderDraft(val key: UUID, val provider: DraftProvider, val label: String)

/** Private TV-only file. This metadata never provides a route or grants playback. */
internal class ProviderDraftStore(
    private val directory: File,
    private val validate: (Int, Int) -> Int = ::validateDraftNative,
    private val rename: (File, File) -> Unit = ::writeDraftNative,
) {
    sealed interface Read {
        @ConsistentCopyVisibility
        data class Snapshot internal constructor(
            val rows: List<ProviderDraft>, val present: Boolean,
            internal val scope: File, internal val modified: Long, internal val revision: Any,
        ) : Read
        data object Corrupt : Read
        data object Unavailable : Read
    }

    enum class Move(val offset: Int) { EARLIER(-1), LATER(1) }

    sealed interface Mutation {
        data class Saved(val snapshot: Read.Snapshot, val focus: UUID?) : Mutation
        data object Stale : Mutation
        data object Full : Mutation
        data object InvalidLabel : Mutation
        data object Corrupt : Mutation
        data object Unavailable : Mutation
    }

    private val file = File(directory, NAME)

    fun read(): Read = synchronized(lock) { readLocked() }

    fun add(snapshot: Read.Snapshot, provider: DraftProvider, label: String): Mutation =
        update(snapshot) { rows ->
            if (rows.size >= CAPACITY) return@update Mutation.Full
            val value = normalize(provider, label) ?: return@update Mutation.InvalidLabel
            val key = UUID.randomUUID()
            if (key == emptyKey || rows.any { it.key == key }) return@update Mutation.Unavailable
            rows.add(ProviderDraft(key, provider, value))
            publish(rows, key)
        }

    fun edit(snapshot: Read.Snapshot, key: UUID, label: String): Mutation =
        update(snapshot) { rows ->
            val index = rows.indexOfFirst { it.key == key }
            if (index < 0) return@update Mutation.Stale
            val prior = rows[index]
            val value = normalize(prior.provider, label) ?: return@update Mutation.InvalidLabel
            if (value == prior.label) return@update Mutation.Saved(snapshot, key)
            rows[index] = prior.copy(label = value)
            publish(rows, key)
        }

    fun move(snapshot: Read.Snapshot, key: UUID, direction: Move): Mutation =
        update(snapshot) { rows ->
            val index = rows.indexOfFirst { it.key == key }
            val target = index + direction.offset
            if (index !in rows.indices || target !in rows.indices) return@update Mutation.Stale
            Collections.swap(rows, index, target)
            publish(rows, key)
        }

    fun remove(snapshot: Read.Snapshot, key: UUID): Mutation =
        update(snapshot) { rows ->
            val index = rows.indexOfFirst { it.key == key }
            if (index < 0) return@update Mutation.Stale
            rows.removeAt(index)
            publish(rows, rows.getOrNull(index.coerceAtMost(rows.lastIndex))?.key)
        }

    private inline fun update(
        expected: Read.Snapshot, change: (MutableList<ProviderDraft>) -> Mutation,
    ): Mutation = synchronized(lock) {
        try {
            when (val current = readLocked()) {
                Read.Corrupt -> Mutation.Corrupt
                Read.Unavailable -> Mutation.Unavailable
                is Read.Snapshot -> if (current != expected) Mutation.Stale else change(current.rows.toMutableList())
            }
        } catch (_: LinkageError) {
            Mutation.Unavailable
        }
    }

    private fun readLocked(): Read = try {
        val scope = directory.canonicalFile
        when {
            !scope.isDirectory || !scope.canRead() -> Read.Unavailable
            file.canonicalFile != File(scope, NAME) -> Read.Corrupt
            !file.exists() -> Read.Snapshot(emptyList(), false, scope, 0L, revision)
            !file.isFile -> Read.Corrupt
            else -> {
                val modified = file.lastModified()
                val data = RandomAccessFile(file, "r").use { input ->
                    val size = input.length()
                    if (size !in HEADER.toLong()..MAX_BYTES.toLong()) throw BadRecord()
                    ByteArray(size.toInt()).apply {
                        input.readFully(this)
                        if (input.read() != -1) throw BadRecord()
                    }
                }
                if (!file.isFile || file.lastModified() != modified) Read.Unavailable
                else Read.Snapshot(Collections.unmodifiableList(parse(data)), true, scope, modified, revision)
            }
        }
    } catch (_: BadRecord) {
        Read.Corrupt
    } catch (_: CharacterCodingException) {
        Read.Corrupt
    } catch (_: java.io.EOFException) {
        Read.Corrupt
    } catch (_: IOException) {
        Read.Unavailable
    } catch (_: SecurityException) {
        Read.Unavailable
    } catch (_: LinkageError) {
        Read.Unavailable
    }

    private fun parse(data: ByteArray): List<ProviderDraft> {
        val input = ByteBuffer.wrap(data)
        if (input.int != MAGIC) throw BadRecord()
        val count = input.get().toInt() and 0xff
        if (count > CAPACITY) throw BadRecord()
        val keys = HashSet<UUID>(count)
        val rows = ArrayList<ProviderDraft>(count)
        repeat(count) {
            if (input.remaining() < PREFIX) throw BadRecord()
            val key = UUID(input.long, input.long)
            if (key == emptyKey || !keys.add(key)) throw BadRecord()
            val provider = DraftProvider.fromWire(input.get().toInt()) ?: throw BadRecord()
            val size = input.short.toInt()
            if (size !in 1..256 || input.remaining() < size) throw BadRecord()
            val field = ByteArray(size).also { input.get(it) }
            val label = Charsets.UTF_8.newDecoder().decode(ByteBuffer.wrap(field)).toString()
            if (normalize(provider, label) != label) throw BadRecord()
            rows.add(ProviderDraft(key, provider, label))
        }
        if (input.hasRemaining()) throw BadRecord()
        return rows
    }

    private fun normalize(provider: DraftProvider, label: String): String? {
        val trimmed = label.trim { it.isWhitespace() || it == '\u0085' }
        if (trimmed.length !in 1..256 || trimmed.any(Char::isISOControl) ||
            !Charsets.UTF_8.newEncoder().canEncode(trimmed)) return null
        return trimmed.takeIf { validate(provider.wire, it.toByteArray(Charsets.UTF_8).size) == 0 }
    }

    private fun publish(rows: List<ProviderDraft>, focus: UUID?): Mutation {
        return try {
            val output = ByteBuffer.allocate(MAX_BYTES)
            output.putInt(MAGIC).put(rows.size.toByte())
            for (draft in rows) {
                val label = draft.label.toByteArray(Charsets.UTF_8)
                output.putLong(draft.key.mostSignificantBits).putLong(draft.key.leastSignificantBits)
                    .put(draft.provider.wire.toByte()).putShort(label.size.toShort()).put(label)
            }
            val temp = File.createTempFile("tv-provider-draft-", ".tmp", directory)
            try {
                temp.outputStream().use {
                    it.write(output.array(), 0, output.position())
                    it.fd.sync()
                }
                rename(temp, file)
                revision = Any()
            } finally {
                temp.delete()
            }
            val observed = readLocked()
            if (observed is Read.Snapshot && observed.present && observed.rows == rows) Mutation.Saved(observed, focus)
            else Mutation.Unavailable
        } catch (_: IOException) {
            Mutation.Unavailable
        } catch (_: ErrnoException) {
            Mutation.Unavailable
        } catch (_: SecurityException) {
            Mutation.Unavailable
        }
    }

    private class BadRecord : Exception()

    companion object {
        const val CAPACITY = 32
        internal const val NAME = "native_provider_drafts_v1"
        private const val MAGIC = 0x56544431 // VTD1; this is not the Windows data file.
        private const val HEADER = 5
        private const val PREFIX = 16 + 1 + 2
        private const val MAX_BYTES = HEADER + CAPACITY * (PREFIX + 256)
        private val lock = Any()
        private var revision = Any() // same-process, same native store writers, not serialized.
        private val emptyKey = UUID(0L, 0L)
    }
}

private val draftAbi by lazy { RustCore.checkAbi() }

private fun validateDraftNative(provider: Int, bytes: Int): Int {
    draftAbi
    return RustCore.providerDraft(provider, bytes)
}

private fun writeDraftNative(temp: File, file: File) {
    Os.rename(temp.absolutePath, file.absolutePath)
}
