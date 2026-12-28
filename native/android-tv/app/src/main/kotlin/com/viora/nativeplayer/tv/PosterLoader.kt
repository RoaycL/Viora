package com.viora.nativeplayer.tv

import android.content.Context
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.util.LruCache
import java.io.File
import java.net.HttpURLConnection
import java.net.URL
import java.security.MessageDigest
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.Job
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import uniffi.viora_engine.PlaybackRequest

/**
 * Posters for a poster wall, tuned for TV boxes with slow CPUs and little memory:
 * each image is asked for at the cell's width (the server scales it), decoded with
 * inSampleSize as RGB_565 (half the memory of ARGB), kept in a memory cache sized to
 * the heap and on disk. While scrolling, disk hits still decode but new downloads wait.
 */
internal class PosterLoader(
    context: Context,
    private val scope: CoroutineScope,
    directory: File = File(context.cacheDir, "posters"),
    /** Writes the image to the file; HTTP with the request's headers (a probe swaps in its own). */
    private val fetch: (PlaybackRequest, File) -> Boolean = ::download,
) {
    // The disk file is the encoded image. The in-memory bitmap also depends on sampling and colour depth.
    private data class DecodeKey(val identity: String, val width: Int, val height: Int, val full: Boolean)

    private val memory = object : LruCache<DecodeKey, Bitmap>((Runtime.getRuntime().maxMemory() / 8).toInt()) {
        override fun sizeOf(key: DecodeKey, value: Bitmap) = value.byteCount
    }
    private val disk = directory.apply { mkdirs() }
    @OptIn(ExperimentalCoroutinesApi::class)
    private val io = Dispatchers.IO.limitedParallelism(4)

    /** False while the grid flings: network loads wait, cached ones still show. */
    val idle = MutableStateFlow(true)

    /** Preserve existing disk names. Hash only on IO, never while RecyclerView binds a row. */
    fun diskFile(identity: String, width: Int): File {
        val bytes = MessageDigest.getInstance("SHA-1").digest("$identity|$width".toByteArray())
        return File(disk, bytes.toHexString())
    }

    /** Any picture: [identity] names it (never its URL), [source] says where to fetch it. */
    fun load(identity: String, width: Int, height: Int, source: suspend () -> PlaybackRequest?, into: (Bitmap?) -> Unit): Job? =
        load(identity, width, height, false, source, into)

    /** A memory hit calls [into] immediately and returns null. [full] avoids colour banding on backdrops. */
    fun load(identity: String, width: Int, height: Int, full: Boolean, source: suspend () -> PlaybackRequest?, into: (Bitmap?) -> Unit): Job? {
        val key = DecodeKey(identity, width, height, full)
        memory.get(key)?.let { into(it); return null }
        return scope.launch {
            val bitmap = withContext(io) {
                val file = diskFile(identity, width)
                if (!file.isFile) {
                    idle.first { it }
                    val req = runCatching { source() }.getOrNull() ?: return@withContext null
                    ensureActive()
                    if (!fetch(req, file)) return@withContext null
                }
                ensureActive()
                decode(file, width, height, full)
            }
            if (bitmap != null) memory.put(key, bitmap)
            into(bitmap)
        }
    }

    private fun decode(file: File, width: Int, height: Int, full: Boolean): Bitmap? {
        val bounds = BitmapFactory.Options().apply { inJustDecodeBounds = true }
        BitmapFactory.decodeFile(file.path, bounds)
        if (bounds.outWidth <= 0) {
            file.delete()
            return null
        }
        var sample = 1
        while (bounds.outWidth / (sample * 2) >= width && bounds.outHeight / (sample * 2) >= height) sample *= 2
        return BitmapFactory.decodeFile(file.path, BitmapFactory.Options().apply {
            inSampleSize = sample
            inPreferredConfig = if (full) Bitmap.Config.ARGB_8888 else Bitmap.Config.RGB_565
        })
    }
}

/** GET with the request's headers into [file]; only an image answer is kept. */
private fun download(req: PlaybackRequest, file: File): Boolean = runCatching {
    val connection = URL(req.url).openConnection() as HttpURLConnection
    connection.connectTimeout = 8_000
    connection.readTimeout = 15_000
    for (h in req.headers) connection.setRequestProperty(h.name, h.value)
    try {
        if (connection.responseCode !in 200..299) return@runCatching false
        if (connection.contentType?.startsWith("image/") == false) return@runCatching false
        // A recycled card can still be finishing its download when the same poster reappears.
        val part = File.createTempFile("poster-", ".part", file.parentFile)
        try {
            connection.inputStream.use { input -> part.outputStream().use { input.copyTo(it) } }
            part.renameTo(file)
        } finally {
            part.delete()
        }
    } finally {
        connection.disconnect()
    }
}.getOrDefault(false)
