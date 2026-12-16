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
class OfflineRangeFixture(context: Context, private val root: File) {
    enum class Result { PAUSED, READY, RESPONSE, BODY, INTEGRITY }

    private val part = File(root, "second.captured.mp4.part")
    private val finalFile = File(root, "second.captured.mp4")

    init {
        require(root.absoluteFile.parentFile == context.filesDir.absoluteFile &&
            root.name.matches(Regex("viora-download-smoke-[0-9a-f-]{36}")) &&
            OsConstants.S_ISDIR(Os.lstat(root.path).st_mode)) { "Expected isolated Downloads fixture root" }
    }

    @Synchronized
    fun pausedBytes(): Long = size(part) ?: 0

    @Synchronized
    fun transfer(port: Int, pause: LongPredicate): Result {
        require(port in 1024..65535)
        check(size(finalFile) == null) { "Refusing to replace a completed Downloads fixture" }
        val offset = pausedBytes()
        if (offset !in 0L until TOTAL) return Result.INTEGRITY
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
        var stageCreated = false
        try {
            val status = connection.responseCode
            // Don't use header getters that silently choose one of multiple values.
            // The fixture contract only supports an identity-encoded, framed response.
            if (connection.header("Transfer-Encoding") != null ||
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
            val out = Os.open(stage.path, OsConstants.O_WRONLY or OsConstants.O_CREAT or
                OsConstants.O_EXCL or OsConstants.O_NOFOLLOW, 384 /* 0600 */)
            stageCreated = true
            val buf = ByteArray(1024)
            var count = 0L
            var paused = false
            try {
                // Rejected or interrupted retries never alter the saved prefix.
                if (plan == APPEND) withRegular(part) { prefix, actual ->
                    check(offset == actual) { "Downloads fixture prefix changed before resume" }
                    var remaining = offset
                    while (remaining != 0L) {
                        val n = Os.read(prefix, buf, 0, minOf(remaining, buf.size.toLong()).toInt())
                        check(n > 0) { "Downloads fixture prefix was truncated" }
                        write(out, buf, n)
                        remaining -= n
                    }
                    check(Os.read(prefix, buf, 0, 1) == 0) { "Downloads fixture prefix grew" }
                }
                connection.inputStream.use { input ->
                    while (true) {
                        if (SystemClock.elapsedRealtime() >= deadline) return Result.BODY
                        val n = input.read(buf)
                        if (n < 0) break
                        if (n == 0 || n > length - count) return Result.BODY
                        write(out, buf, n)
                        count += n
                        // Only the initial fixture start checkpoints on explicit pause.
                        if (offset == 0L && count < TOTAL && pause.test(count)) {
                            paused = true
                            break
                        }
                    }
                }
                Os.fsync(out)
            } finally {
                Os.close(out)
            }
            if (paused) {
                Os.rename(stage.path, part.path)
                return Result.PAUSED
            }
            if (policy(count, 1) != COMPLETE) return Result.BODY
            val intact = withRegular(stage) { fd, observed ->
                if (observed != TOTAL) return@withRegular false
                val digest = MessageDigest.getInstance("SHA-256")
                var read = 0L
                while (true) {
                    val n = Os.read(fd, buf, 0, buf.size)
                    if (n == 0) break
                    read += n
                    if (read > TOTAL) return@withRegular false
                    digest.update(buf, 0, n)
                }
                read == TOTAL && digest.digest().joinToString("") { "%02x".format(it) } == SHA256
            }
            if (!intact) return Result.INTEGRITY
            // Atomic media publication, then discard the old prefix. Until both steps
            // finish no completed row is given to OfflineDownloads. A coexisting
            // part (including after a crash here) fails closed in its verifier.
            Os.rename(stage.path, finalFile.path)
            if (offset != 0L) Os.remove(part.path)
            return Result.READY
        } catch (_: IOException) {
            return Result.BODY
        } finally {
            connection.disconnect()
            if (stageCreated && size(stage) != null) Os.remove(stage.path)
        }
    }

    private fun HttpURLConnection.header(name: String): String? {
        val values = headerFields.entries.filter { it.key?.equals(name, true) == true }.flatMap { it.value }
        if (values.isEmpty()) return null
        if (values.size != 1) throw IOException("Duplicate Downloads fixture header: $name")
        return values.single()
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
        private const val TOTAL = 2_507L
        private const val ETAG = "\"viora-v1\""
        private const val SHA256 = "16b7614123344644d1f37a71d4b3f3333ae9d950d508c99599e6459ecfaabf54"
        private val DECIMAL = Regex("[0-9]{1,19}")
        private val RANGE = Regex("bytes ([0-9]{1,19})-([0-9]{1,19})/([0-9]{1,19})")
        private const val FRESH = 1
        private const val APPEND = 2
        private const val COMPLETE = 3
    }
}
