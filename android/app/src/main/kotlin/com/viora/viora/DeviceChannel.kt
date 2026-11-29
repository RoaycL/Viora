package com.viora.viora

import android.app.Activity
import android.app.UiModeManager
import android.content.Context
import android.content.pm.PackageManager
import android.content.res.Configuration
import android.media.AudioManager
import android.provider.Settings
import io.flutter.plugin.common.BinaryMessenger
import io.flutter.plugin.common.MethodChannel
import kotlin.math.roundToInt

/**
 * 设备类型、屏幕亮度、媒体音量（手机播放页的手势用）。
 *
 * - isTv：系统是电视模式、声明了 Leanback，或者没有触摸屏，就当电视（遥控器操作）；其他当手机 / 平板
 * - getBrightness / setBrightness：只改本应用窗口的亮度（0~1；负数 = 跟随系统），不改系统设置，不用权限
 * - getVolume / setVolume：系统媒体音量（0~1）
 */
class DeviceChannel(private val activity: Activity, messenger: BinaryMessenger) {
    init {
        MethodChannel(messenger, "viora/device").setMethodCallHandler { call, result ->
            try {
                when (call.method) {
                    "isTv" -> result.success(isTv())
                    "getBrightness" -> result.success(brightness())
                    "setBrightness" -> {
                        val value = call.argument<Double>("value") ?: -1.0
                        val window = activity.window
                        val attrs = window.attributes
                        attrs.screenBrightness = if (value < 0) -1f else value.toFloat().coerceIn(0.01f, 1f)
                        window.attributes = attrs
                        result.success(null)
                    }
                    "getVolume" -> {
                        val audio = audio()
                        val max = audio.getStreamMaxVolume(AudioManager.STREAM_MUSIC).coerceAtLeast(1)
                        result.success(audio.getStreamVolume(AudioManager.STREAM_MUSIC).toDouble() / max)
                    }
                    "setVolume" -> {
                        val value = (call.argument<Double>("value") ?: 0.0).coerceIn(0.0, 1.0)
                        val audio = audio()
                        val max = audio.getStreamMaxVolume(AudioManager.STREAM_MUSIC)
                        audio.setStreamVolume(AudioManager.STREAM_MUSIC, (value * max).roundToInt(), 0)
                        result.success(null)
                    }
                    else -> result.notImplemented()
                }
            } catch (e: Exception) {
                result.error("device_failed", e.message, null)
            }
        }
    }

    private fun audio() = activity.getSystemService(Context.AUDIO_SERVICE) as AudioManager

    private fun isTv(): Boolean {
        val ui = activity.getSystemService(Context.UI_MODE_SERVICE) as? UiModeManager
        if (ui?.currentModeType == Configuration.UI_MODE_TYPE_TELEVISION) return true
        val pm = activity.packageManager
        if (pm.hasSystemFeature(PackageManager.FEATURE_LEANBACK)) return true
        return !pm.hasSystemFeature(PackageManager.FEATURE_TOUCHSCREEN)
    }

    /** 当前窗口亮度；跟随系统时读系统亮度（0~255 换算成 0~1，读不到按 0.5） */
    private fun brightness(): Double {
        val own = activity.window.attributes.screenBrightness
        if (own >= 0) return own.toDouble()
        return try {
            Settings.System.getInt(activity.contentResolver, Settings.System.SCREEN_BRIGHTNESS) / 255.0
        } catch (e: Exception) {
            0.5
        }
    }
}
