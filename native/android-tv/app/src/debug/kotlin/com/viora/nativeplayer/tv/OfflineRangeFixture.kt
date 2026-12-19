package com.viora.nativeplayer.tv

import android.content.Context
import android.os.SystemClock
import android.system.ErrnoException
import android.system.Os
import android.system.OsConstants
import java.io.File
import java.io.FileDescriptor
import java.io.IOException
import java.net.HttpURLConnection
import java.net.Proxy
import java.net.URL
import java.security.MessageDigest
import java.util.UUID
import java.util.function.LongPredicate

/**
 * Explicitly run by instrumentation, never by the launcher or a provider.
 * One synthetic copy in a caller-created private root, with one synchronous writer.
 * The filename, fixture validator and expected digest are fixed test inputs.
 */
internal class OfflineRangeFixture(context: Context, private val root: File) {
    enum class Result { PAUSED, READY, RESPONSE, BODY, INTEGRITY, CANCELLED, BUSY }

    private data class Checkpoint(val bytes: Long, val digest: String)
    @Volatile private var checkpoint: Checkpoint
    val completed get() = checkpoint.bytes == TOTAL

    // The UI can abandon a queued or in-flight attempt. A previously accepted rename
    // wins, otherwise cancellation forbids both publication and checkpoint advancement.
    class Attempt {
        @Volatile var cancelled = false
            private set
        @Volatile var pausing = false
            private set
        @Synchronized fun cancel() { cancelled = true }
        @Synchronized fun pause() { pausing = true }
    }

    private val part = File(root, "second.captured.mp4.part")
    private val finalFile = File(root, "second.captured.mp4")

    private val receipt = File(root, "second.captured.mp4.checkpoint")
    private val directory: Pair<Long, Long>

    init {
        require(root.absoluteFile.parentFile == context.filesDir.absoluteFile &&
            root.name.matches(Regex("viora-download-smoke-[0-9a-f-]{36}"))) {
            "Expected isolated Downloads fixture root"
        }
        directory = directoryId()
        checkpoint = checkNotNull(restore()) { "Uncommitted or changed Downloads files" }
    }

    private fun directoryId(): Pair<Long, Long> {
        val stat = Os.lstat(root.path)
        require(OsConstants.S_ISDIR(stat.st_mode)) { "Expected private Downloads directory" }
        return stat.st_dev to stat.st_ino
    }

    fun pausedBytes(): Long {
        check(matchesPrefix()) { "Missing or changed Downloads prefix" }
        return checkpoint.bytes
    }

    // The receipt cannot select a path, URL, identity or byte allocation. Derive a
    // bounded candidate from the files, then compare its exact canonical receipt.
    // Neither an orphan part nor a complete but uncommitted file grants access.
    private fun restore(): Checkpoint? {
        if (directoryId() != directory) return null
        val partial = size(part)
        val published = size(finalFile)
        if (partial == null && published == null) {
            return if (size(receipt) == null) Checkpoint(0, "") else null
        }
        val saved = when {
            partial != null && partial in 1 until TOTAL && published == null ->
                Checkpoint(partial, digest(part, partial) ?: return null)
            partial == null && published == TOTAL && digest(finalFile, TOTAL) == SHA256 ->
                Checkpoint(TOTAL, SHA256)
            else -> return null
        }
        val expected = encode(saved)
        return saved.takeIf { receiptMatches(expected) }
    }

    private fun receiptMatches(expected: ByteArray): Boolean =
        size(receipt) == expected.size.toLong() && readExact(receipt, expected.size.toLong())?.contentEquals(expected) == true

    private fun matchesPrefix() = !completed && restore() == checkpoint

    private fun encode(saved: Checkpoint): ByteArray = with(KEY) {
        "v1|${root.name}|$server|$account|$item|$source|$ETAG|$TOTAL|$SHA256|${saved.bytes}|${saved.digest}\n"
            .toByteArray(Charsets.US_ASCII)
    }

    @JvmOverloads
    fun transfer(port: Int, pause: LongPredicate, attempt: Attempt = Attempt()): Result {
        require(port in 1024..65535)
        // One fixed copy per private directory, including across separately opened readers.
        if (!synchronized(writers) { writers.add(directory) }) return Result.BUSY
        return try {
            if (attempt.cancelled) Result.CANCELLED
            else if (!matchesPrefix()) Result.INTEGRITY
            else download(port, pause, attempt)
        } finally {
            synchronized(writers) { writers.remove(directory) }
        }
    }

    private fun download(port: Int, pause: LongPredicate, attempt: Attempt): Result {
        val offset = checkpoint.bytes
        val connection = URL("http://127.0.0.1:$port/viora-download-fixture")
            .openConnection(Proxy.NO_PROXY) as HttpURLConnection
        connection.instanceFollowRedirects = false
        connection.useCaches = false
        connection.connectTimeout = 1_500
        connection.readTimeout = 1_500
        connection.setRequestProperty("Accept-Encoding", "identity")
        connection.setRequestProperty("Connection", "close")
        if (offset != 0L) {
            connection.setRequestProperty("Range", "bytes=$offset-")
            connection.setRequestProperty("If-Range", ETAG)
        }
        val deadline = SystemClock.elapsedRealtime() + 5_000
        val stage = File(root, "range-" + UUID.randomUUID() + ".part")
        val next = File(root, stage.name + ".checkpoint")
        var stageCreated = false
        var nextCreated = false
        try {
            val status = connection.responseCode
            // Don't use header getters that silently choose one of multiple values.
            // The fixture contract only supports an identity-encoded, framed response.
            if (attempt.cancelled) return Result.CANCELLED
            if (connection.header("Content-Type")?.trimStart()?.startsWith("multipart/", true) == true ||
                connection.header("Transfer-Encoding") != null ||
                connection.header("Content-Encoding").let { it != null && !it.equals("identity", true) }) {
                return Result.RESPONSE
            }
            val length = connection.header("Content-Length")?.takeIf { it.matches(DECIMAL) }?.toLongOrNull() ?: -1
            val range = connection.header("Content-Range")
            val (first, last, all) = if (range == null) Triple(-1L, -1L, -1L) else {
                val match = RANGE.matchEntire(range) ?: return Result.RESPONSE
                val (_, start, end, total) = match.groupValues
                Triple(start.toLongOrNull() ?: return Result.RESPONSE, end.toLongOrNull() ?: return Result.RESPONSE,
                    total.toLongOrNull() ?: return Result.RESPONSE)
            }
            val strong = if (connection.header("ETag") == ETAG) 1 else 0
            fun policy(received: Long, complete: Int) =
                RustCore.rangeStatus(status, offset, TOTAL, first, last, all, length, strong, received, complete)

            val plan = policy(-1, 0)
            if ((plan != FRESH && plan != APPEND) || strong != 1) return Result.RESPONSE
            if (attempt.cancelled || directoryId() != directory) return Result.CANCELLED
            val out = Os.open(stage.path, OsConstants.O_WRONLY or OsConstants.O_CREAT or
                OsConstants.O_EXCL or OsConstants.O_NOFOLLOW, 384 /* 0600 */)
            stageCreated = true
            val buf = ByteArray(1024)
            val base = if (plan == APPEND) offset else 0L
            var count = 0L
            var paused = false
            try {
                // Rejected or interrupted retries never alter the saved prefix.
                if (plan == APPEND) {
                    val prefix = readExact(part, offset) ?: return Result.INTEGRITY
                    if (sha256(prefix) != checkpoint.digest) return Result.INTEGRITY
                    write(out, prefix, prefix.size)
                }
                connection.inputStream.use { input ->
                    while (true) {
                        if (attempt.cancelled) return Result.CANCELLED
                        if (SystemClock.elapsedRealtime() >= deadline) return Result.BODY
                        val n = input.read(buf, 0, buf.size - ((base + count) % buf.size).toInt())
                        if (attempt.cancelled) return Result.CANCELLED
                        // Pause may arrive while blocked in read. Never stage that next chunk.
                        if (attempt.pausing && count > 0 && base + count < TOTAL) {
                            paused = true
                            break
                        }
                        if (n < 0) break
                        if (n == 0 || n > length - count) return Result.BODY
                        write(out, buf, n)
                        count += n
                        if (base + count < TOTAL && (pause.test(base + count) || attempt.pausing)) {
                            paused = true
                            break
                        }
                    }
                }
                Os.fsync(out)
            } finally {
                Os.close(out)
            }
            if (!paused && policy(count, 1) != COMPLETE) return Result.BODY
            val received = base + count
            val hash = digest(stage, received) ?: return Result.INTEGRITY
            if (!paused && (received != TOTAL || hash != SHA256)) return Result.INTEGRITY
            // A shorter interrupted 200 must never replace a longer saved prefix.
            if (paused && received <= offset) return Result.CANCELLED
            if (directoryId() != directory) return Result.INTEGRITY
            val saved = Checkpoint(received, hash)
            val bytes = encode(saved)
            val index = Os.open(next.path, OsConstants.O_WRONLY or OsConstants.O_CREAT or
                OsConstants.O_EXCL or OsConstants.O_NOFOLLOW, 384 /* 0600 */)
            nextCreated = true
            try {
                write(index, bytes, bytes.size)
                Os.fsync(index)
            } finally {
                Os.close(index)
            }
            if (!matchesPrefix()) return Result.INTEGRITY
            synchronized(attempt) {
                if (attempt.cancelled || (!paused && attempt.pausing)) return Result.CANCELLED
                // Commit the receipt last. A crash between renames leaves a mismatched
                // pair, which restore() refuses rather than guessing the next offset.
                Os.rename(stage.path, if (paused) part.path else finalFile.path)
                if (!paused && offset != 0L) Os.remove(part.path)
                Os.rename(next.path, receipt.path)
                checkpoint = saved
            }
            return if (paused) Result.PAUSED else Result.READY
        } catch (_: IOException) {
            return Result.BODY
        } finally {
            connection.disconnect()
            if (stageCreated && directoryId() == directory) {
                if (size(stage) != null) Os.remove(stage.path)
                if (nextCreated && size(next) != null) Os.remove(next.path)
            }
        }
    }

    private fun HttpURLConnection.header(name: String): String? {
        val values = headerFields.entries.filter { it.key?.equals(name, true) == true }.flatMap { it.value }
        if (values.isEmpty()) return null
        if (values.size != 1) throw IOException("Duplicate Downloads fixture header: $name")
        return values.single()
    }

    private fun digest(file: File, length: Long): String? = readExact(file, length)?.let(::sha256)

    private fun sha256(bytes: ByteArray) =
        MessageDigest.getInstance("SHA-256").digest(bytes).joinToString("") { "%02x".format(it) }

    private fun readExact(file: File, length: Long): ByteArray? = withRegular(file) { fd, observed ->
        if (observed != length || observed !in 1..TOTAL) return@withRegular null
        val bytes = ByteArray(observed.toInt())
        var at = 0
        while (at < bytes.size) {
            val n = Os.read(fd, bytes, at, bytes.size - at)
            if (n <= 0) return@withRegular null
            at += n
        }
        if (Os.read(fd, ByteArray(1), 0, 1) != 0) return@withRegular null
        bytes
    }

    private fun size(file: File): Long? {
        try {
            return withRegular(file) { _, n -> n }
        } catch (failure: ErrnoException) {
            if (failure.errno == OsConstants.ENOENT) return null
            throw failure
        }
    }

    private inline fun <T> withRegular(file: File, action: (FileDescriptor, Long) -> T): T {
        val fd = Os.open(file.path, OsConstants.O_RDONLY or OsConstants.O_NOFOLLOW or OsConstants.O_NONBLOCK, 0)
        try {
            val stat = Os.fstat(fd)
            check(OsConstants.S_ISREG(stat.st_mode)) { "Expected regular Downloads fixture file" }
            return action(fd, stat.st_size)
        } finally {
            Os.close(fd)
        }
    }

    private fun write(fd: FileDescriptor, buf: ByteArray, count: Int) {
        var at = 0
        while (at < count) {
            val n = Os.write(fd, buf, at, count - at)
            if (n <= 0) throw IOException("Short Downloads fixture write")
            at += n
        }
    }

    companion object {
        private val writers = mutableSetOf<Pair<Long, Long>>()
        val KEY = OfflineDownloads.Key("fixture-server", "fixture-viewer", "second", "captured")
        const val TOTAL = 2_507L
        private const val ETAG = "\"viora-v1\""
        const val SHA256 = "16b7614123344644d1f37a71d4b3f3333ae9d950d508c99599e6459ecfaabf54"
        private val DECIMAL = Regex("[0-9]{1,19}")
        private val RANGE = Regex("bytes ([0-9]{1,19})-([0-9]{1,19})/([0-9]{1,19})")
        private const val FRESH = 1
        private const val APPEND = 2
        private const val COMPLETE = 3
    }
}
