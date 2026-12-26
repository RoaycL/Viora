package com.viora.nativeplayer.tv

import android.app.Activity
import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Paint
import android.os.Bundle
import android.view.FrameMetrics
import android.view.ViewGroup
import android.view.Window
import android.widget.FrameLayout
import java.io.ByteArrayOutputStream
import java.io.File
import kotlinx.coroutines.MainScope
import kotlinx.coroutines.cancel
import uniffi.viora_engine.ItemKind
import uniffi.viora_engine.MediaItem
import uniffi.viora_engine.PlaybackRequest

/**
 * Debug only: the real poster wall over 600 synthetic titles whose posters are
 * 600x900 JPEGs (decoded and scaled like server posters, without a network), so a
 * probe can hold DPAD keys and count slow frames. Never in Release.
 */
class PosterProbeActivity : Activity() {
    private val scope = MainScope()
    private lateinit var grid: PosterGrid
    private val durationsNs = ArrayList<Long>()
    @Volatile var recording = false

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        File(cacheDir, "posters").deleteRecursively()
        val jpeg = poster()
        // Without images: the same grid and focus moves, to tell the posters' cost from the device's.
        val images = intent.getBooleanExtra(EXTRA_IMAGES, true)
        val loader = PosterLoader(this, scope, { item, _ -> PlaybackRequest("probe://${item.id}", emptyList()) }) { _, file ->
            if (!images) return@PosterLoader false
            Thread.sleep(30) // a fast LAN server
            file.writeBytes(jpeg)
            true
        }
        val items = (1..600).map { title(it) }
        grid = PosterGrid(this, loader, { it.name }, onClick = {}, onLongClick = {})
        setContentView(FrameLayout(this).apply {
            setBackgroundColor(0xFF10131C.toInt())
            addView(grid, FrameLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT))
        })
        grid.show(items)
        grid.post { grid.focusAt(0) }
        window.addOnFrameMetricsAvailableListener(Window.OnFrameMetricsAvailableListener { _, metrics, _ ->
            if (recording) synchronized(durationsNs) { durationsNs += metrics.getMetric(FrameMetrics.TOTAL_DURATION) }
        }, android.os.Handler(mainLooper))
    }

    fun frames(): List<Long> = synchronized(durationsNs) { durationsNs.toList() }

    override fun onDestroy() {
        scope.cancel()
        super.onDestroy()
    }

    companion object {
        const val EXTRA_IMAGES = "images"
    }

    private fun poster(): ByteArray {
        val bitmap = Bitmap.createBitmap(600, 900, Bitmap.Config.ARGB_8888)
        val canvas = Canvas(bitmap)
        val paint = Paint()
        for (i in 0 until 30) {
            paint.color = Color.rgb((i * 37) % 255, (i * 91) % 255, (i * 53) % 255)
            canvas.drawRect(0f, i * 30f, 600f, i * 30f + 30f, paint)
        }
        return ByteArrayOutputStream().also { bitmap.compress(Bitmap.CompressFormat.JPEG, 85, it) }.toByteArray()
    }

    private fun title(i: Int) = MediaItem(
        id = "p$i", name = "测试影片 $i", originalTitle = null, kind = ItemKind.MOVIE, year = 2000 + i % 25,
        genres = emptyList(), overview = null, tmdbId = null, imdbId = null, tvdbId = null, addedMs = null,
        runtimeMs = null, communityRating = null, officialRating = null, primaryImageTag = "t$i",
        backdropImageTag = null, userData = null, seriesId = null, seriesName = null, seasonId = null,
        seasonNumber = null, episodeNumber = null, childCount = null,
    )
}
