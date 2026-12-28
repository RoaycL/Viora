package com.viora.nativeplayer.tv

import android.app.Activity
import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Paint
import android.os.Bundle
import android.os.Handler
import android.provider.Settings
import android.view.FrameMetrics
import android.view.Window
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import java.io.ByteArrayOutputStream
import java.io.File
import java.util.concurrent.atomic.AtomicInteger
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.MainScope
import kotlinx.coroutines.cancel
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import uniffi.viora_engine.PlaybackRequest

/** Real TV library wall, with no server or account required. Only the artwork is synthetic. */
class PosterProbeActivity : Activity() {
    private val scope = MainScope()
    private lateinit var wall: WallView
    val frames = ArrayList<FrameMetrics>()
    val fetched = AtomicInteger()
    var recording = false
    var lostReports = 0
    var moves = 0
    var position = -1
    var furthest = 0
    val offset get() = wall.contentOffset
    val focusedHasPicture get() = (wall.findViewHolderForAdapterPosition(position + 1) as? CardHolder)?.card?.hasPicture == true
    private val listener = Window.OnFrameMetricsAvailableListener { _, metrics, dropped ->
        if (recording) {
            frames.add(FrameMetrics(metrics))
            lostReports += dropped
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        FocusBox.animations = Settings.Global.getFloat(contentResolver, Settings.Global.ANIMATOR_DURATION_SCALE, 1f) > 0f
        val mode = intent.getStringExtra("mode")
        val stage = Stage(this)
        setContentView(stage.root)
        WindowCompat.getInsetsController(window, stage.root).hide(WindowInsetsCompat.Type.systemBars())
        val directory = File(cacheDir, "wall-probe")
        val jpeg = poster()
        val loader = PosterLoader(this, scope, directory) { _, file ->
            Thread.sleep(30) // simulated LAN
            file.writeBytes(jpeg)
            fetched.incrementAndGet()
            true
        }
        val header = column {
            setPadding(0, Tv.PAGE_TOP, 0, 24)
            addView(context.text(42, value = "媒体库"))
        }
        wall = WallView(this, Shape.POSTER, CardPool(loader), header)
        stage.pages.addView(wall, FILL, FILL)
        wall.onScroll = { furthest = maxOf(furthest, it) }
        val cards = List(600) { i ->
            val id = "probe/$i"
            val pic = if (mode == "no-images") null else Pic(id) { PlaybackRequest("probe://$i", emptyList()) }
            Card(id, "测试影片 $i", "${2000 + i % 25} · ★ 7.5", pic, watched = i % 5 == 0,
                onFocus = {
                    if (recording && position != i) moves++
                    position = i
                }) {}
        }
        window.addOnFrameMetricsAvailableListener(listener, Handler(mainLooper))
        scope.launch {
            withContext(Dispatchers.IO) {
                directory.listFiles()?.forEach { it.delete() }
                if (mode == "disk") for (card in cards) loader.diskFile(card.key, Shape.POSTER.w).writeBytes(jpeg)
            }
            wall.cards(cards)
        }
    }

    fun focusFirst() = wall.focusCard()

    override fun onDestroy() {
        window.removeOnFrameMetricsAvailableListener(listener)
        scope.cancel()
        super.onDestroy()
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
}
