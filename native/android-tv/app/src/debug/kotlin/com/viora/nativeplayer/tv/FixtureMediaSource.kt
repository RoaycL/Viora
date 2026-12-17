package com.viora.nativeplayer.tv

import android.net.Uri
import androidx.media3.common.C
import androidx.media3.common.MediaItem
import androidx.media3.common.MimeTypes
import androidx.media3.common.PlaybackException
import androidx.media3.common.util.UnstableApi
import androidx.media3.datasource.BaseDataSource
import androidx.media3.datasource.DataSource
import androidx.media3.datasource.DataSourceException
import androidx.media3.datasource.DataSpec
import androidx.media3.exoplayer.source.MediaSource
import androidx.media3.exoplayer.source.MergingMediaSource
import androidx.media3.exoplayer.source.ProgressiveMediaSource
import androidx.media3.exoplayer.upstream.DefaultLoadErrorHandlingPolicy
import androidx.media3.exoplayer.upstream.LoadErrorHandlingPolicy
import java.io.Closeable
import java.io.IOException
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicLong

/** An inert Media3 source with one sequential, revocable transport window. */
@androidx.annotation.OptIn(UnstableApi::class)
internal class FixtureMediaSource(
    private val provider: HttpsProvider,
    private val receipt: HttpsProvider.PlaybackReceipt,
    private val observer: Observer = noObserver,
) : DataSource.Factory, Closeable {
    interface Observer {
        fun opened(epoch: Long, position: Long)
        fun dispatch(epoch: Long, first: Long, last: Long)
        fun delivered(epoch: Long, first: Long, last: Long)
    }

    companion object {
        @JvmField val URI: Uri = Uri.parse("viora-fixture:///verified.mp4")
        private const val WINDOW_BYTES = 32_768L
        private const val NEED_RANGE = -2
        private val noObserver = object : Observer {
            override fun opened(epoch: Long, position: Long) = Unit
            override fun dispatch(epoch: Long, first: Long, last: Long) = Unit
            override fun delivered(epoch: Long, first: Long, last: Long) = Unit
        }
    }

    private val terminal = AtomicBoolean()
    private val epoch = AtomicLong()
    private val lease = receipt.lease
    // Reopen waits for the earlier read to unwind. Close never waits on io,
    // so it can cancel a blocked request without retiring the whole receipt.
    private val io = Any()

    private val total = try {
        provider.fixtureMediaLength(receipt)
    } catch (failure: ProviderFailure) {
        throw IllegalStateException("Synthetic media receipt unavailable: " + failure.problem.name)
    }

    @JvmOverloads
    fun mediaSource(caption: FixtureCatalogCaption? = null): MediaSource {
        val owned = caption?.takeIf { it.matches(receipt) }
        val item = MediaItem.Builder().setUri(URI).setMimeType(MimeTypes.VIDEO_MP4)
            .setSubtitleConfigurations(owned?.let { listOf(it.configuration) }.orEmpty()).build()
        val media = ProgressiveMediaSource.Factory(this)
            .setContinueLoadingCheckIntervalBytes(WINDOW_BYTES.toInt())
            .setLoadErrorHandlingPolicy(object : DefaultLoadErrorHandlingPolicy(0) {
                override fun getRetryDelayMsFor(loadErrorInfo: LoadErrorHandlingPolicy.LoadErrorInfo) = C.TIME_UNSET
                override fun getFallbackSelectionFor(
                    fallbackOptions: LoadErrorHandlingPolicy.FallbackOptions,
                    loadErrorInfo: LoadErrorHandlingPolicy.LoadErrorInfo,
                ): LoadErrorHandlingPolicy.FallbackSelection? = null
            })
            .createMediaSource(item)
        return if (owned == null) media else MergingMediaSource(media, owned.mediaSource())
    }

    override fun createDataSource(): DataSource = Source()

    override fun close() {
        if (terminal.compareAndSet(false, true)) provider.revokeFixtureReceipt(receipt)
    }

    private class Open(
        val epoch: Long,
        var position: Long,
        var remaining: Long,
        val ticket: HttpsProvider.FixtureRead = HttpsProvider.FixtureRead(),
    )

    private inner class Source : BaseDataSource(true) {
        private val state = Any()
        private var open: Open? = null

        override fun open(dataSpec: DataSpec): Long = synchronized(state) {
            if (open != null || terminal.get() || dataSpec.uri != URI ||
                dataSpec.uriPositionOffset != 0L || dataSpec.httpMethod != DataSpec.HTTP_METHOD_GET ||
                dataSpec.httpBody != null)
                throw IOException("Synthetic media open rejected")
            if (!fixtureAllowsExtractorHeaders(dataSpec.httpRequestHeaders))
                throw IOException("Synthetic media extractor headers rejected")
            if (dataSpec.position !in 0L..total)
                throw DataSourceException(PlaybackException.ERROR_CODE_IO_READ_POSITION_OUT_OF_RANGE)
            val available = total - dataSpec.position
            val requested = dataSpec.length
            val unbounded = requested == C.LENGTH_UNSET.toLong()
            val count = if (unbounded) available else minOf(requested, available)
            if (!unbounded && requested <= 0L) throw IOException("Invalid synthetic media length")
            val next = Open(epoch.incrementAndGet(), dataSpec.position, count)
            if (!lease.begin(next) || terminal.get()) {
                lease.end(next)
                throw IOException("Synthetic media receipt busy or revoked")
            }
            try {
                transferInitializing(dataSpec)
                open = next
                transferStarted(dataSpec)
                observer.opened(next.epoch, next.position)
                // Media3 returns the declared length for bounded requests even
                // when the actual readable tail is shorter.
                if (unbounded) count else requested
            } catch (failure: RuntimeException) {
                close()
                lease.end(next)
                throw failure
            }
        }

        override fun getUri(): Uri? = synchronized(state) {
            val next = open ?: return null
            if (terminal.get()) null else lease.use(next) { URI }
        }

        override fun read(buffer: ByteArray, offset: Int, length: Int): Int = synchronized(io) {
            if (length < 0 || offset < 0 || offset > buffer.size - length)
                throw IOException("Invalid Media3 read bounds")
            val next: Open
            val first: Long
            val last: Long
            synchronized(state) {
                next = open ?: throw IOException("Synthetic media reader closed")
                val served = withLease(next) { window ->
                    when {
                        length == 0 -> 0
                        next.remaining == 0L -> C.RESULT_END_OF_INPUT
                        window.hasBytes -> copy(next, window, buffer, offset, length)
                        else -> NEED_RANGE
                    }
                }
                if (served != NEED_RANGE) return served
                first = next.position
                last = first + minOf(WINDOW_BYTES, next.remaining) - 1
                withLease(next) { observer.dispatch(next.epoch, first, last) }
            }
            val bytes = try {
                provider.readFixtureRange(receipt, first, last, next.ticket)
            } catch (failure: ProviderFailure) {
                throw IOException("Synthetic media range rejected: " + failure.problem.name)
            }
            synchronized(state) {
                try {
                    if (open !== next || bytes.size.toLong() != last - first + 1)
                        throw IOException("Synthetic media read superseded or incomplete")
                    withLease(next) { window ->
                        window.install(bytes)
                        observer.delivered(next.epoch, first, last)
                        copy(next, window, buffer, offset, length)
                    }
                } catch (failure: Exception) {
                    lease.use(next) { it.discard() }
                    bytes.fill(0)
                    throw failure
                }
            }
        }

        private fun <T : Any> withLease(next: Open, read: (FixtureReceiptLease.Window) -> T): T =
            lease.use(next) {
                if (terminal.get()) throw IOException("Synthetic media source disposed")
                read(it)
            } ?: throw IOException("Synthetic media receipt revoked")

        private fun copy(next: Open, window: FixtureReceiptLease.Window, into: ByteArray, offset: Int, asked: Int): Int {
            val count = window.copy(into, offset, asked)
            next.position += count
            next.remaining -= count
            bytesTransferred(count)
            return count
        }

        override fun close() {
            synchronized(state) {
                val prior = open ?: return
                open = null
                provider.cancelFixtureRead(prior.ticket)
                lease.end(prior)
                transferEnded()
            }
        }
    }
}
