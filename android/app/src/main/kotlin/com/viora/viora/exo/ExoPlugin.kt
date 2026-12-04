@file:OptIn(UnstableApi::class)

package com.viora.viora.exo

import android.app.Activity
import android.content.Context
import android.graphics.Color
import android.os.Build
import android.view.Display
import android.view.View
import android.view.ViewGroup
import android.view.WindowManager
import android.view.animation.DecelerateInterpolator
import androidx.annotation.OptIn
import androidx.media3.common.C
import androidx.media3.common.Player
import androidx.media3.common.text.Cue
import androidx.media3.common.text.CueGroup
import androidx.media3.common.util.UnstableApi
import androidx.media3.ui.AspectRatioFrameLayout
import androidx.media3.ui.PlayerView
import io.flutter.embedding.engine.FlutterEngine
import io.flutter.plugin.common.EventChannel
import io.flutter.plugin.common.MethodChannel
import io.flutter.plugin.common.StandardMessageCodec
import io.flutter.plugin.platform.PlatformView
import io.flutter.plugin.platform.PlatformViewFactory
import kotlin.math.abs
import kotlin.math.roundToInt

/**
 * Dart ↔ ExoPlayer 桥接：
 * - MethodChannel `viora/exo`：create / open / play / pause / seek / setRate / selectTrack / addSubtitle / dispose
 * - EventChannel `viora/exo/events`：所有播放器的事件，带 id
 * - PlatformView `viora/exo-view`：PlayerView（SurfaceView，支持 HDR 直通），参数 { id }
 */
class ExoPlugin(private val activity: Activity, engine: FlutterEngine) {
    private val players = mutableMapOf<Int, ExoController>()

    /** 每个播放器的画面视图和显示设置（视图可能晚于设置创建，创建时补上） */
    private val views = mutableMapOf<Int, PlayerView>()
    private val resizeModes = mutableMapOf<Int, Int>()
    private val subtitleScales = mutableMapOf<Int, Float>()
    private val subtitleBrightness = mutableMapOf<Int, Float>()
    private val subtitleLooks = mutableMapOf<Int, SubtitleLook>()

    /** 控制栏显示时字幕底边至少要在的高度（占画面高度的比例，0 = 不避让） */
    private val subtitleAvoid = mutableMapOf<Int, Float>()

    /** 让位时盯着字幕内容：自带位置、显示在画面上方的字幕（ASS 特效、WebVTT 定位）不跟着上移 */
    private val cueWatchers = mutableMapOf<Int, Player.Listener>()

    /** 上次算过的「当前字幕都在底部」：变了才重新摆字幕视图 */
    private val bottomCues = mutableMapOf<Int, Boolean>()

    private fun isBottomCue(cue: Cue): Boolean = when {
        cue.line == Cue.DIMEN_UNSET -> true
        cue.lineType == Cue.LINE_TYPE_FRACTION -> cue.line >= 0.5f
        // 行号：负数从底部数，正数从顶部数
        else -> cue.line < 0
    }

    private fun allBottom(id: Int): Boolean =
        players[id]?.player?.currentCues?.cues?.all(::isBottomCue) ?: true

    private fun watchCues(id: Int) {
        if (cueWatchers.containsKey(id)) return
        val player = players[id]?.player ?: return
        val listener = object : Player.Listener {
            override fun onCues(cueGroup: CueGroup) {
                val bottom = cueGroup.cues.all(::isBottomCue)
                if (bottomCues[id] != bottom && (subtitleAvoid[id] ?: 0f) > 0f) applyAvoid(id, animate = false)
            }
        }
        player.addListener(listener)
        cueWatchers[id] = listener
    }

    private fun unwatchCues(id: Int) {
        val listener = cueWatchers.remove(id) ?: return
        players[id]?.player?.removeListener(listener)
        bottomCues.remove(id)
    }

    /** 调了描边粗细时叠在原字幕视图上的那个（见 [SubtitleOverlay]） */
    private val overlays = mutableMapOf<Int, SubtitleOverlay>()

    private fun removeOverlay(id: Int) {
        overlays.remove(id)?.remove()
    }

    private fun applyView(id: Int) {
        val view = views[id] ?: return
        view.resizeMode = resizeModes[id] ?: AspectRatioFrameLayout.RESIZE_MODE_FIT
        val original = view.subtitleView ?: return
        val look = subtitleLooks[id] ?: SubtitleLook.DEFAULT
        val player = players[id]?.player
        if (player != null && look.needsOverlay(original.context)) {
            if (overlays[id]?.outline != look.outline) {
                removeOverlay(id)
                overlays[id] = SubtitleOverlay(original, player, look.outline)
            }
        } else {
            removeOverlay(id)
        }
        val subtitles = overlays[id]?.view ?: original
        subtitles.setApplyEmbeddedStyles(true)
        subtitles.setFractionalTextSize(
            androidx.media3.ui.SubtitleView.DEFAULT_TEXT_SIZE_FRACTION * (subtitleScales[id] ?: 1f)
        )
        look.applyTo(subtitles)
        subtitles.applyBrightness(subtitleBrightness[id] ?: 1f)
        applyAvoid(id, animate = false)
    }

    /**
     * 给控制栏让位：字幕视图整体上移到底边高于 [subtitleAvoid]，带平滑动画；本来就够高时不动。
     * 字幕视图在画面框（按片源比例缩放、可能有黑边）里，所以按它在 PlayerView 里的实际位置算
     */
    private fun applyAvoid(id: Int, animate: Boolean = true) {
        val view = views[id] ?: return
        val subtitles = overlays[id]?.view ?: view.subtitleView ?: return
        val fraction = subtitleAvoid[id] ?: 0f
        view.post {
            var lift = 0f
            val bottom = allBottom(id)
            bottomCues[id] = bottom
            if (fraction > 0f && bottom && view.height > 0 && subtitles.height > 0) {
                val sub = IntArray(2)
                val player = IntArray(2)
                subtitles.getLocationInWindow(sub)
                view.getLocationInWindow(player)
                // 位置里带着当前的上移量，先去掉；字幕默认在字幕视图底边往上 8% 处
                val subBottom = sub[1] - subtitles.translationY + subtitles.height
                val current = player[1] + view.height - subBottom +
                    subtitles.height * androidx.media3.ui.SubtitleView.DEFAULT_BOTTOM_PADDING_FRACTION
                lift = (fraction * view.height - current).coerceAtLeast(0f)
            }
            subtitles.animate().cancel()
            if (animate) {
                subtitles.animate().translationY(-lift).setDuration(240).setInterpolator(DecelerateInterpolator()).start()
            } else {
                subtitles.translationY = -lift
            }
        }
    }
    private var nextId = 1
    private var sink: EventChannel.EventSink? = null
    private var frameRateSwitch = false
    private var originalModeId: Int? = null

    init {
        val messenger = engine.dartExecutor.binaryMessenger
        EventChannel(messenger, "viora/exo/events").setStreamHandler(object : EventChannel.StreamHandler {
            override fun onListen(arguments: Any?, events: EventChannel.EventSink) {
                sink = events
            }

            override fun onCancel(arguments: Any?) {
                sink = null
            }
        })
        MethodChannel(messenger, "viora/exo").setMethodCallHandler { call, result ->
            try {
                val id = call.argument<Int>("id")
                val p = id?.let { players[it] }
                when (call.method) {
                    "create" -> {
                        val newId = nextId++
                        val bufferBytes = (call.argument<Number>("bufferBytes") ?: 256L * 1024 * 1024).toLong()
                        players[newId] = ExoController(
                            activity,
                            newId,
                            bufferBytes = bufferBytes,
                            emit = { e -> sink?.success(e + ("id" to newId)) },
                            onVideoFrameRate = { fps -> if (frameRateSwitch) switchDisplayMode(fps) },
                            onPlayingChanged = ::updateKeepScreenOn,
                        )
                        result.success(newId)
                    }
                    "open" -> {
                        frameRateSwitch = call.argument<Boolean>("frameRateSwitch") ?: false
                        p?.open(
                            url = call.argument<String>("url")!!,
                            headers = call.argument<Map<String, String>>("headers") ?: emptyMap(),
                            userAgent = call.argument<String>("userAgent") ?: "Viora",
                            startMs = (call.argument<Number>("startMs") ?: 0).toLong(),
                            tunneling = call.argument<Boolean>("tunneling") ?: false,
                            frameRateSwitch = frameRateSwitch,
                        )
                        result.success(null)
                    }
                    "play" -> { p?.play(); result.success(null) }
                    "pause" -> { p?.pause(); result.success(null) }
                    "seek" -> { p?.seek((call.argument<Number>("ms") ?: 0).toLong()); result.success(null) }
                    "setAudioDelay" -> { p?.setAudioDelay((call.argument<Number>("ms") ?: 0).toLong()); result.success(null) }
                    "setRate" -> { p?.setRate((call.argument<Number>("rate") ?: 1.0).toFloat()); result.success(null) }
                    "selectTrack" -> {
                        val type = if (call.argument<String>("type") == "audio") C.TRACK_TYPE_AUDIO else C.TRACK_TYPE_TEXT
                        p?.selectTrack(type, call.argument<String>("track"))
                        result.success(null)
                    }
                    "setVideoFit" -> {
                        if (id != null) {
                            resizeModes[id] = when (call.argument<String>("fit")) {
                                "cover" -> AspectRatioFrameLayout.RESIZE_MODE_ZOOM
                                "fill" -> AspectRatioFrameLayout.RESIZE_MODE_FILL
                                else -> AspectRatioFrameLayout.RESIZE_MODE_FIT
                            }
                            applyView(id)
                        }
                        result.success(null)
                    }
                    "setSubtitleScale" -> {
                        if (id != null) {
                            subtitleScales[id] = (call.argument<Number>("scale") ?: 1.0).toFloat()
                            applyView(id)
                        }
                        result.success(null)
                    }
                    "setSubtitleBrightness" -> {
                        if (id != null) {
                            subtitleBrightness[id] = (call.argument<Number>("brightness") ?: 1.0).toFloat()
                            applyView(id)
                        }
                        result.success(null)
                    }
                    "setSubtitleLook" -> {
                        if (id != null) {
                            subtitleLooks[id] = SubtitleLook.from(call.arguments as? Map<*, *>)
                            applyView(id)
                        }
                        result.success(null)
                    }
                    "setSubtitleAvoid" -> {
                        if (id != null) {
                            subtitleAvoid[id] = (call.argument<Number>("fraction") ?: 0.0).toFloat()
                            watchCues(id)
                            applyAvoid(id)
                        }
                        result.success(null)
                    }
                    "addSubtitle" -> {
                        p?.addSubtitle(call.argument<String>("url")!!, call.argument("title"), call.argument("language"))
                        result.success(null)
                    }
                    "dispose" -> {
                        if (id != null) unwatchCues(id)
                        p?.release()
                        players.remove(id)
                        resizeModes.remove(id)
                        subtitleScales.remove(id)
                        subtitleBrightness.remove(id)
                        subtitleLooks.remove(id)
                        subtitleAvoid.remove(id)
                        if (id != null) removeOverlay(id)
                        updateKeepScreenOn()
                        if (players.isEmpty()) restoreDisplayMode()
                        result.success(null)
                    }
                    else -> result.notImplemented()
                }
            } catch (e: Exception) {
                result.error("exo", e.message, null)
            }
        }
        engine.platformViewsController.registry.registerViewFactory("viora/exo-view", ViewFactory())
    }

    /**
     * 应用不可见了（按主页键、切换信号源、进屏保）：暂停所有播放器。
     * Dart 端也会在生命周期变化时暂停；这里是兜底——系统不给 Flutter 发生命周期事件、或 Dart 端来不及处理时也不会在后台出声
     */
    fun pauseAll() {
        players.values.forEach { if (it.player.isPlaying) it.pause() }
    }

    fun releaseAll() {
        players.values.forEach { it.release() }
        players.clear()
        updateKeepScreenOn()
        restoreDisplayMode()
    }

    // ───────────────────────── 屏幕常亮 ─────────────────────────

    /**
     * 播放中保持屏幕常亮，暂停 / 退出播放后恢复。ExoPlayer 和 PlayerView 都不会自己做这件事：
     * 不设的话长时间不按遥控器，电视会进屏保或休眠，应用被切到后台，内存紧张时被系统杀掉（看起来像闪退）
     */
    private fun updateKeepScreenOn() {
        val playing = players.values.any { it.player.isPlaying }
        activity.runOnUiThread {
            if (playing) {
                activity.window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
            } else {
                activity.window.clearFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
            }
        }
    }

    // ───────────────────────── 自动帧率（切换显示模式） ─────────────────────────

    @Suppress("DEPRECATION")
    private fun display(): Display? =
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) activity.display else activity.windowManager.defaultDisplay

    /** 选同分辨率下刷新率等于帧率（或其整数倍）的显示模式，例如 23.976 → 23.976Hz，25 → 50Hz */
    private fun switchDisplayMode(fps: Float) {
        val display = display() ?: return
        val current = display.mode
        val candidates = display.supportedModes.filter {
            it.physicalWidth == current.physicalWidth && it.physicalHeight == current.physicalHeight
        }
        val best = candidates.filter { abs(it.refreshRate - fps) < 0.05f }.minByOrNull { abs(it.refreshRate - fps) }
            ?: candidates.filter {
                val ratio = it.refreshRate / fps
                ratio > 1.5f && abs(ratio - ratio.roundToInt()) < 0.01f
            }.minByOrNull { it.refreshRate }
            ?: return
        if (best.modeId == current.modeId) return
        if (originalModeId == null) originalModeId = current.modeId
        activity.runOnUiThread {
            val attrs = activity.window.attributes
            attrs.preferredDisplayModeId = best.modeId
            activity.window.attributes = attrs
        }
    }

    private fun restoreDisplayMode() {
        if (originalModeId == null) return
        originalModeId = null
        activity.runOnUiThread {
            val attrs = activity.window.attributes
            attrs.preferredDisplayModeId = 0
            activity.window.attributes = attrs
        }
    }

    // ───────────────────────── 视图 ─────────────────────────

    private inner class ViewFactory : PlatformViewFactory(StandardMessageCodec.INSTANCE) {
        override fun create(context: Context, viewId: Int, args: Any?): PlatformView {
            val id = ((args as? Map<*, *>)?.get("id") as? Number)?.toInt()
            val view = PlayerView(context).apply {
                useController = false
                setShutterBackgroundColor(Color.BLACK)
                setKeepContentOnPlayerReset(true)
                resizeMode = AspectRatioFrameLayout.RESIZE_MODE_FIT
                // 不抢焦点：遥控器按键始终交给 Flutter 处理
                isFocusable = false
                isFocusableInTouchMode = false
                descendantFocusability = ViewGroup.FOCUS_BLOCK_DESCENDANTS
                subtitleView?.setApplyEmbeddedStyles(true)
                player = id?.let { players[it]?.player }
            }
            if (id != null) {
                views[id] = view
                applyView(id)
            }
            return object : PlatformView {
                override fun getView(): View = view

                override fun dispose() {
                    view.player = null
                    if (id != null && views[id] === view) {
                        removeOverlay(id)
                        views.remove(id)
                    }
                }
            }
        }
    }
}
