package com.viora.nativeplayer.tv

import android.net.Uri
import androidx.media3.common.C
import androidx.media3.common.util.UnstableApi
import androidx.media3.datasource.BaseDataSource
import androidx.media3.datasource.DataSource
import androidx.media3.datasource.DataSpec
import java.io.Closeable
import java.io.IOException
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicLong

/**
 * One synthetic playback receipt. Media3 gets no HTTP URL or token. The only
 * pending bytes are one sequential transport window for this open; a seek
 * discards it. No file, replay cache, ordinary network fallback or Stop route.
 */
@androidx.annotation.OptIn(UnstableApi::class)
internal class FixtureMediaSource(
    private val provider: HttpsProvider,
    private val receipt: HttpsProvider.PlaybackReceipt,
    private val observer: Observer,
) : DataSource.Factory, Closeable {
    interface Observer {
        fun opened(epoch: Long, position: Long)
        fun dispatch(epoch: Long, first: Long, last: Long)
        fun delivered(epoch: Long, first: Long, last: Long)
    }

    companion object {
        @JvmField val URI: Uri = Uri.parse("viora-fixture:///verified.mp4")
        private const val WINDOW_BYTES = 32_768L
    }

    private val terminal = AtomicBoolean()
    private val epoch = AtomicLong()
    // A new DataSource/open waits for a cancelled predecessor to unwind.
    // close() never waits here and can cancel a blocked network operation.
    private val io = Any()
    // Terminal disposal and publication of bytes are linearized. Cancelling
    // still does not wait for the network call under io.
    private val publication = Any()

    override fun createDataSource(): DataSource = Source()

    override fun close() {
        synchronized(publication) {
            if (terminal.compareAndSet(false, true)) provider.revokeFixtureReceipt(receipt)
        }
    }

    private class Open(
        val epoch: Long,
        var position: Long,
        var remaining: Long,
        val ticket: HttpsProvider.FixtureRead = HttpsProvider.FixtureRead(),
        var pending: ByteArray? = null,
        var offset: Int = 0,
    ) {
        fun discard() {
            pending?.fill(0)
            pending = null
            offset = 0
        }
    }

    private inner class Source : BaseDataSource(true) {
        private val state = Any()
        private var open: Open? = null

        override fun open(dataSpec: DataSpec): Long = synchronized(state) {
            if (open != null || terminal.get() || dataSpec.uri != URI ||
                dataSpec.httpMethod != DataSpec.HTTP_METHOD_GET || dataSpec.httpBody != null ||
                dataSpec.position !in 0L..FixtureMediaRange.TOTAL)
                throw IOException("Synthetic media open rejected")
            if (!fixtureAllowsExtractorHeaders(dataSpec.httpRequestHeaders))
                throw IOException("Synthetic media extractor headers rejected")
            val available = FixtureMediaRange.TOTAL - dataSpec.position
            val count = if (dataSpec.length == C.LENGTH_UNSET.toLong()) available
                else minOf(dataSpec.length, available)
            if (count < 0L) throw IOException("Invalid synthetic media length")
            val next = Open(epoch.incrementAndGet(), dataSpec.position, count)
            transferInitializing(dataSpec)
            open = next
            transferStarted(dataSpec)
            observer.opened(next.epoch, next.position)
            count
        }

        override fun getUri(): Uri? = synchronized(state) { if (open != null && !terminal.get()) URI else null }

        override fun read(buffer: ByteArray, offset: Int, length: Int): Int = synchronized(io) {
            if (length < 0 || offset < 0 || offset > buffer.size - length)
                throw IOException("Invalid Media3 read bounds")
            val next: Open
            val first: Long
            val last: Long
            synchronized(state) {
                next = open ?: throw IOException("Synthetic media reader closed")
                if (terminal.get()) throw IOException("Synthetic media source disposed")
                if (length == 0) return 0
                if (next.remaining == 0L) return C.RESULT_END_OF_INPUT
                if (next.pending != null) return copy(next, buffer, offset, length)
                first = next.position
                last = first + minOf(WINDOW_BYTES, next.remaining) - 1
                observer.dispatch(next.epoch, first, last)
            }
            val bytes = try {
                provider.readFixtureRange(receipt, first, last, next.ticket)
            } catch (failure: ProviderFailure) {
                throw IOException("Synthetic media range rejected: " + failure.problem.name)
            }
            synchronized(state) {
                synchronized(publication) {
                    if (open !== next || terminal.get() || bytes.size.toLong() != last - first + 1) {
                        bytes.fill(0)
                        throw IOException("Synthetic media read superseded or incomplete")
                    }
                    next.pending = bytes
                    observer.delivered(next.epoch, first, last)
                    copy(next, buffer, offset, length)
                }
            }
        }

        // Called with state held, never copies from a retired open.
        private fun copy(next: Open, into: ByteArray, offset: Int, wanted: Int): Int = synchronized(publication) {
            if (terminal.get()) throw IOException("Synthetic media source disposed")
            val bytes = checkNotNull(next.pending)
            val count = minOf(wanted, bytes.size - next.offset)
            bytes.copyInto(into, offset, next.offset, next.offset + count)
            next.position += count
            next.remaining -= count
            next.offset += count
            if (next.offset == bytes.size) next.discard()
            bytesTransferred(count)
            count
        }

        override fun close() {
            synchronized(state) {
                val prior = open ?: return
                open = null
                provider.cancelFixtureRead(prior.ticket)
                prior.discard()
                transferEnded()
            }
        }
    }
}
