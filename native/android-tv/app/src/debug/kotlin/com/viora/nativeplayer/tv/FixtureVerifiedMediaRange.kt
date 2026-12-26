package com.viora.nativeplayer.tv

import java.io.EOFException
import java.io.IOException
import java.net.ProtocolException
import okhttp3.Protocol
import okhttp3.Response

internal object VerifiedRepresentationNative {
    init {
        val hostBridge = System.getProperty("viora.paths.bridge")
        if (hostBridge != null) System.load(hostBridge)
        else System.loadLibrary("viora_verified_fixture")
    }

    fun requireBridge() = Unit  // Forces this object's scoped native library load.

    external fun classify(
        status: Int, wantFirst: Long, wantLast: Long, expectedTotal: Long,
        gotFirst: Long, gotLast: Long, gotTotal: Long, contentLength: Long,
        expectedTag: ByteArray?, gotTag: ByteArray?, received: Long, cleanEof: Int,
    ): Int
}

/** Framing for an authenticated, read-only Debug fixture. Never exposes its tag to Media3. */
internal object FixtureVerifiedMediaRange {
    class Representation internal constructor(val length: Long, val tag: String)
    class Accepted(val first: Long, val last: Long, val media: Representation, val bytes: ByteArray)
    class Denied(val status: Int) : IOException("Synthetic representation rejected ($status)")

    fun validate(media: Representation, first: Long, last: Long) {
        if (first !in 0 until media.length || last !in first until media.length || last - first >= 65_536L)
            reject(Problem.INPUT)
    }

    private val range = Regex("bytes (0|[1-9][0-9]{0,18})-(0|[1-9][0-9]{0,18})/([1-9][0-9]{0,18})")
    private val length = Regex("[1-9][0-9]{0,4}")

    fun read(reply: Response, prior: Representation?, first: Long, last: Long): Accepted {
        val wantTag = prior?.tag?.toByteArray()
        val total = prior?.length ?: 0L
        if (reply.code != 206) {
            throw Denied(VerifiedRepresentationNative.classify(
                reply.code, first, last, total, 0, 0, 0, 0, wantTag, null, -1, 0,
            ))
        }
        val enc = reply.headers("Content-Encoding")
        if (reply.protocol != Protocol.HTTP_1_1 || reply.headers("Transfer-Encoding").isNotEmpty() ||
            reply.headers("Content-Type").singleOrNull() != "video/mp4" ||
            (enc.isNotEmpty() && enc.singleOrNull() != "identity")) throw Denied(-9)

        val span = reply.headers("Content-Range").singleOrNull()?.let(range::matchEntire) ?: throw Denied(-9)
        val start = span.groupValues[1].toLongOrNull() ?: throw Denied(-9)
        val end = span.groupValues[2].toLongOrNull() ?: throw Denied(-9)
        val observed = span.groupValues[3].toLongOrNull() ?: throw Denied(-9)
        val declared = reply.headers("Content-Length").singleOrNull()?.takeIf(length::matches)?.toLong()
            ?: throw Denied(-9)
        val body = reply.body ?: throw Denied(-9)
        if (body.contentLength() != declared) throw Denied(-9)

        // Pass field-content as exposed by the HTTP parser, with no
        // normalization, parsing into dates, or removal of quotes.
        val tag = reply.headers("ETag").singleOrNull() ?: throw Denied(-12)
        if (tag.length !in 2..256) throw Denied(-12)
        val seenTag = tag.toByteArray()
        fun outcome(received: Long, eof: Int) = VerifiedRepresentationNative.classify(
            reply.code, first, last, total, start, end, observed, declared, wantTag, seenTag, received, eof,
        )

        val preflight = outcome(-1, 0)
        if (preflight != 1) throw Denied(preflight)
        val bytes = try {
            body.source().readByteArray(declared)
        } catch (_: EOFException) {
            throw Denied(-13)
        } catch (_: ProtocolException) {
            throw Denied(-13)
        }
        try {
            val committed = outcome(bytes.size.toLong(), if (body.source().exhausted()) 1 else 0)
            if (committed != 2) throw Denied(committed)
            return Accepted(start, end, Representation(observed, tag), bytes)
        } catch (failure: Exception) {
            bytes.fill(0)
            throw failure
        }
    }
}
