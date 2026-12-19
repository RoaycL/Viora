package com.viora.nativeplayer.tv

import java.net.ProtocolException
import okhttp3.Protocol
import okhttp3.Response

/** Scalar framing for one authenticated, synthetic TLS fixture, never a player or downloader. */
internal object FixtureMediaRange {
    const val TOTAL = 847_742L
    const val ETAG = "\"viora-media-v1\""
    private const val MAX_BYTES = 65_536L
    private val contentRange = Regex("bytes (0|[1-9][0-9]{0,18})-(0|[1-9][0-9]{0,18})/([1-9][0-9]{0,18})")
    private val contentLength = Regex("[1-9][0-9]{0,4}")

    private external fun mediaRangeStatus(
        status: Int, wantFirst: Long, wantLast: Long, expectedTotal: Long, gotFirst: Long, gotLast: Long,
        gotTotal: Long, contentLength: Long, strongMatch: Int, received: Long, cleanEof: Int,
    ): Int

    fun validate(first: Long, last: Long) {
        if (first !in 0 until TOTAL || last !in first until TOTAL || last - first >= MAX_BYTES)
            reject(Problem.INPUT)
    }

    fun read(reply: Response, first: Long, last: Long): ByteArray {
        when (reply.code) {
            206 -> Unit
            401, 403 -> reject(Problem.REJECTED)
            in 300..399 -> reject(Problem.REDIRECT)
            in 500..599, 429 -> reject(Problem.UNAVAILABLE)
            else -> reject(Problem.MALFORMED)
        }
        val coding = reply.headers("Content-Encoding")
        if (reply.protocol != Protocol.HTTP_1_1 || reply.headers("Transfer-Encoding").isNotEmpty() ||
            reply.headers("Content-Type").singleOrNull() != "video/mp4" ||
            (coding.isNotEmpty() && coding.singleOrNull() != "identity"))
            reject(Problem.MALFORMED)
        val range = reply.headers("Content-Range").singleOrNull()?.let(contentRange::matchEntire)
            ?: reject(Problem.MALFORMED)
        val gotFirst = range.groupValues[1].toLongOrNull() ?: reject(Problem.MALFORMED)
        val gotLast = range.groupValues[2].toLongOrNull() ?: reject(Problem.MALFORMED)
        val gotTotal = range.groupValues[3].toLongOrNull() ?: reject(Problem.MALFORMED)
        val length = reply.headers("Content-Length").singleOrNull()?.takeIf(contentLength::matches)?.toLong()
            ?: reject(Problem.MALFORMED)
        val strong = if (reply.headers("ETag").singleOrNull() == ETAG) 1 else 0
        val body = reply.body ?: reject(Problem.MALFORMED)
        if (body.contentLength() != length || mediaRangeStatus(
                reply.code, first, last, TOTAL, gotFirst, gotLast, gotTotal, length, strong, -1, 0,
            ) != 1) reject(Problem.MALFORMED)

        val bytes = try {
            // Read only the approved length and require EOF of this HTTP body.
            // Connection: close prevents surplus transport data from being reused.
            body.source().readByteArray(length)
        } catch (_: java.io.EOFException) {
            reject(Problem.MALFORMED)
        } catch (_: ProtocolException) {
            reject(Problem.MALFORMED)
        }
        val clean = if (body.source().exhausted()) 1 else 0
        if (mediaRangeStatus(
                reply.code, first, last, TOTAL, gotFirst, gotLast, gotTotal, length, strong, bytes.size.toLong(), clean,
            ) != 2) reject(Problem.MALFORMED)
        return bytes
    }
}
