package com.viora.nativeplayer.tv

import android.annotation.SuppressLint
import android.content.Context
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.graphics.BitmapRegionDecoder
import android.graphics.Rect
import android.util.Log
import android.view.View
import android.widget.FrameLayout
import android.widget.ImageView
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import uniffi.viora_engine.Previews

/**
 * The frames of one file. A server's sheet holds a hundred of them and would take 20 MB decoded,
 * so the last few stay as JPEGs and only the frame asked for is decoded.
 */
internal class FramePictures(private val source: Previews) {
    private val sheets = LinkedHashMap<UInt, ByteArray>()
    private val one = Mutex()
    private var closed = false

    suspend fun at(ms: Long): Bitmap? = withContext(Dispatchers.IO) {
        one.withLock {
            if (closed) return@withLock null
            val cell = source.cell(ms)
            // Taken out and put back: the last one used is the last to go.
            val jpeg = sheets.remove(cell.sheet) ?: source.sheet(cell.sheet)
            sheets[cell.sheet] = jpeg
            while (sheets.size > KEPT) sheets.remove(sheets.keys.first())
            if (cell.width == 0u) return@withLock BitmapFactory.decodeByteArray(jpeg, 0, jpeg.size)
            @Suppress("DEPRECATION") val decoder = BitmapRegionDecoder.newInstance(jpeg, 0, jpeg.size, false) ?: return@withLock null
            try {
                val frame = Rect(cell.x.toInt(), cell.y.toInt(), (cell.x + cell.width).toInt(), (cell.y + cell.height).toInt())
                // The last sheet may be shorter than the others.
                if (frame.right > decoder.width || frame.bottom > decoder.height) null else decoder.decodeRegion(frame, null)
            } finally {
                decoder.recycle()
            }
        }
    }

    /** Waits for a frame being read, then lets the pictures go. */
    suspend fun close() = one.withLock {
        if (closed) return@withLock
        closed = true
        sheets.clear()
        source.close()
    }

    private companion object { const val KEPT = 4 }
}

/** The frame a seek would land on. The last one stays until the next is ready, so it doesn't flicker. */
@SuppressLint("ViewConstructor")
internal class FrameThumb(context: Context, private val scope: CoroutineScope, private val size: Int) : FrameLayout(context) {
    private val image = ImageView(context).apply { scaleType = ImageView.ScaleType.FIT_XY; clipRound(4f) }
    private var asked: Job? = null
    var pictures: FramePictures? = null
        set(value) {
            field = value
            asked?.cancel()
            image.setImageDrawable(null)
            visibility = if (value == null) View.GONE else View.VISIBLE
        }

    init {
        setPadding(2, 2, 2, 2)
        background = Tv.round(Tv.INK, 6f, 2, 0x66FFFFFF)
        addView(image, LayoutParams(size - 4, (size - 4) * 9 / 16))
        visibility = View.GONE
    }

    fun show(ms: Long) {
        val from = pictures ?: return
        asked?.cancel()
        asked = scope.launch {
            val frame = try {
                from.at(ms)
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                Log.i("VioraEngine", "preview: ${failure.javaClass.simpleName}")
                null
            } ?: return@launch
            val height = (size - 4) * frame.height / frame.width.coerceAtLeast(1)
            if (image.layoutParams.height != height) image.layoutParams = LayoutParams(size - 4, height)
            image.setImageBitmap(frame)
        }
    }
}
