package com.viora.nativeplayer.tv

import android.content.Context
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.graphics.Color
import android.graphics.Typeface
import android.graphics.drawable.GradientDrawable
import android.util.LruCache
import android.view.Gravity
import android.view.View
import android.view.ViewGroup
import android.widget.FrameLayout
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.TextView
import androidx.recyclerview.widget.GridLayoutManager
import androidx.recyclerview.widget.RecyclerView
import java.io.File
import java.net.HttpURLConnection
import java.net.URL
import java.security.MessageDigest
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.Job
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import uniffi.viora_engine.MediaItem
import uniffi.viora_engine.PlaybackRequest

/**
 * Posters for a poster wall, tuned for TV boxes with slow CPUs and little memory:
 * each image is asked for at the cell's width (the server scales it), decoded with
 * inSampleSize as RGB_565 (half the memory of ARGB), kept in a memory cache sized to
 * the heap and on disk, and network loads wait while the grid is flinging so
 * focus moves never compete with downloads and decoding.
 */
internal class PosterLoader(
    context: Context,
    private val scope: CoroutineScope,
    private val request: suspend (MediaItem, Int) -> PlaybackRequest?,
    /** Writes the image to the file; HTTP with the request's headers (a probe swaps in its own). */
    private val fetch: (PlaybackRequest, File) -> Boolean = ::download,
) {
    private val memory = object : LruCache<String, Bitmap>((Runtime.getRuntime().maxMemory() / 8).toInt()) {
        override fun sizeOf(key: String, value: Bitmap) = value.byteCount
    }
    private val disk = File(context.cacheDir, "posters").apply { mkdirs() }
    @OptIn(ExperimentalCoroutinesApi::class)
    private val io = Dispatchers.IO.limitedParallelism(4)

    /** False while the grid flings: network loads wait, cached ones still show. */
    val idle = MutableStateFlow(true)

    private fun key(identity: String, width: Int): String {
        // What the image is and its size; no URL, so no token ends up in a file name.
        val raw = "$identity|$width"
        return MessageDigest.getInstance("SHA-1").digest(raw.toByteArray()).joinToString("") { "%02x".format(it) }
    }

    private fun identity(item: MediaItem) = "${item.id}|${item.primaryImageTag}"

    fun cached(item: MediaItem, width: Int): Bitmap? = memory.get(key(identity(item), width))

    fun cached(identity: String, width: Int): Bitmap? = memory.get(key(identity, width))

    fun load(item: MediaItem, width: Int, height: Int, into: (Bitmap?) -> Unit): Job? {
        if (item.primaryImageTag.isNullOrEmpty()) return null
        return load(identity(item), width, height, { request(item, width) }, into)
    }

    /** Any picture: [identity] names it (never its URL), [source] says where to fetch it. */
    fun load(identity: String, width: Int, height: Int, source: suspend () -> PlaybackRequest?, into: (Bitmap?) -> Unit): Job? =
        load(identity, width, height, false, source, into)

    /** [full] keeps every colour, for a picture that fills the screen (RGB_565 shows bands there). */
    fun load(identity: String, width: Int, height: Int, full: Boolean, source: suspend () -> PlaybackRequest?, into: (Bitmap?) -> Unit): Job? {
        val key = key(identity, width)
        memory.get(key)?.let { into(it); return null }
        return scope.launch {
            val bitmap = withContext(io) {
                val file = File(disk, key)
                if (!file.isFile) {
                    idle.first { it }
                    val req = runCatching { source() }.getOrNull() ?: return@withContext null
                    if (!fetch(req, file)) return@withContext null
                }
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
        val part = File(file.path + ".part")
        connection.inputStream.use { input -> part.outputStream().use { input.copyTo(it) } }
        part.renameTo(file)
    } finally {
        connection.disconnect()
    }
}.getOrDefault(false)

/** A poster wall: one card per title, focus grows the card (a hardware-layer animation). */
internal class PosterGrid(
    context: Context,
    private val loader: PosterLoader,
    private val caption: (MediaItem) -> String,
    private val onClick: (Int) -> Unit,
    private val onLongClick: (Int) -> Unit,
) : RecyclerView(context) {
    private val columns = 5
    private var items: List<MediaItem> = emptyList()
    private val density = resources.displayMetrics.density

    init {
        layoutManager = GridLayoutManager(context, columns)
        setHasFixedSize(true)
        itemAnimator = null // no change animations: they cost frames and flicker on rebinds
        setItemViewCacheSize(columns * 4)
        clipToPadding = false
        clipChildren = false
        val pad = (12 * density).toInt()
        setPadding(pad, pad, pad, pad)
        descendantFocusability = ViewGroup.FOCUS_AFTER_DESCENDANTS
        addOnScrollListener(object : OnScrollListener() {
            override fun onScrollStateChanged(recyclerView: RecyclerView, newState: Int) {
                loader.idle.value = newState != SCROLL_STATE_SETTLING
            }
        })
        adapter = Cards()
    }

    fun show(list: List<MediaItem>) {
        val same = list.size == items.size
        items = list
        if (same) adapter?.notifyItemRangeChanged(0, list.size) else adapter?.notifyDataSetChanged()
    }

    fun focusAt(position: Int = 0): Boolean {
        if (items.isEmpty()) return false
        val target = position.coerceIn(0, items.size - 1)
        findViewHolderForAdapterPosition(target)?.itemView?.let { return it.requestFocus() }
        scrollToPosition(target)
        post { findViewHolderForAdapterPosition(target)?.itemView?.requestFocus() }
        return true
    }

    private inner class Holder(val card: LinearLayout, val image: ImageView, val label: TextView) : ViewHolder(card) {
        var job: Job? = null
    }

    private inner class Cards : Adapter<Holder>() {
        override fun getItemCount() = items.size

        override fun onCreateViewHolder(parent: ViewGroup, viewType: Int): Holder {
            val cellWidth = (parent.width - parent.paddingLeft - parent.paddingRight) / columns
            val margin = (8 * density).toInt()
            val imageWidth = (cellWidth - 2 * margin).coerceAtLeast(1)
            val image = ImageView(context).apply {
                scaleType = ImageView.ScaleType.CENTER_CROP
                background = GradientDrawable().apply { setColor(0xFF1F2433.toInt()); cornerRadius = 8 * density }
                clipToOutline = true
            }
            val label = TextView(context).apply {
                setTextColor(Color.WHITE)
                textSize = 13f
                maxLines = 2
                gravity = Gravity.CENTER_HORIZONTAL
                setPadding(0, (6 * density).toInt(), 0, 0)
            }
            val card = LinearLayout(context).apply {
                orientation = LinearLayout.VERTICAL
                isFocusable = true
                isClickable = true
                layoutParams = LayoutParams(cellWidth, ViewGroup.LayoutParams.WRAP_CONTENT)
                setPadding(margin, margin, margin, margin)
                addView(image, LinearLayout.LayoutParams(imageWidth, imageWidth * 3 / 2))
                addView(label, LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT))
            }
            val holder = Holder(card, image, label)
            card.setOnFocusChangeListener { v, focused ->
                val scale = if (focused) 1.08f else 1f
                v.animate().scaleX(scale).scaleY(scale).setDuration(120).withLayer().start()
                v.elevation = if (focused) 8 * density else 0f
                label.setTypeface(null, if (focused) Typeface.BOLD else Typeface.NORMAL)
            }
            card.setOnClickListener { holder.bindingAdapterPosition.takeIf { it >= 0 }?.let(onClick) }
            card.setOnLongClickListener { holder.bindingAdapterPosition.takeIf { it >= 0 }?.let(onLongClick); true }
            return holder
        }

        override fun onBindViewHolder(holder: Holder, position: Int) {
            val item = items[position]
            holder.label.text = caption(item)
            holder.job?.cancel()
            val width = holder.image.layoutParams.width
            val height = holder.image.layoutParams.height
            holder.image.setImageBitmap(loader.cached(item, width))
            if (holder.image.drawable == null) {
                holder.job = loader.load(item, width, height) { bitmap ->
                    if (holder.bindingAdapterPosition == position) holder.image.setImageBitmap(bitmap)
                }
            }
        }

        override fun onViewRecycled(holder: Holder) {
            holder.job?.cancel()
            holder.job = null
            holder.image.setImageDrawable(null)
        }
    }
}
