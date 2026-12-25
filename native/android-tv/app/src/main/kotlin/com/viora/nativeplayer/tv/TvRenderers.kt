package com.viora.nativeplayer.tv

import android.content.Context
import android.hardware.display.DisplayManager
import android.media.MediaCodecInfo.CodecProfileLevel
import android.media.MediaCrypto
import android.os.Handler
import android.os.Looper
import android.view.Display
import androidx.annotation.OptIn
import androidx.media3.common.Format
import androidx.media3.common.MimeTypes
import androidx.media3.common.util.CodecSpecificDataUtil
import androidx.media3.common.util.UnstableApi
import androidx.media3.exoplayer.DefaultRenderersFactory
import androidx.media3.exoplayer.ForwardingRenderer
import androidx.media3.exoplayer.Renderer
import androidx.media3.exoplayer.audio.AudioSink
import androidx.media3.exoplayer.audio.ForwardingAudioSink
import androidx.media3.exoplayer.mediacodec.MediaCodecAdapter
import androidx.media3.exoplayer.mediacodec.MediaCodecInfo
import androidx.media3.exoplayer.mediacodec.MediaCodecSelector
import androidx.media3.exoplayer.text.TextOutput
import androidx.media3.exoplayer.text.TextRenderer
import androidx.media3.exoplayer.video.MediaCodecVideoRenderer
import androidx.media3.exoplayer.video.VideoRendererEventListener

/**
 * Media3's renderers with what the stable app adds (android/.../exo/DolbyVisionRenderers.kt):
 * Dolby Vision profile 7 as its HDR10 base layer where the TV can't do better, 音画同步, 字幕延迟,
 * and FFmpeg after the system's own sound decoders, so passthrough stays as it is.
 */
@OptIn(UnstableApi::class)
internal class TvRenderers(private val app: Context, private val second: TextOutput, private val onBaseLayer: () -> Unit) : DefaultRenderersFactory(app) {
    /** 音画同步: the picture follows the sound's clock, so a clock that is ahead shows the picture earlier. Positive = sound later. */
    @Volatile var audioDelayUs = 0L
    /** Positive = subtitles later. */
    @Volatile var subtitleDelayUs = 0L

    init {
        setEnableDecoderFallback(true)
        setExtensionRendererMode(EXTENSION_RENDERER_MODE_ON)
    }

    override fun buildAudioSink(context: Context, enableFloatOutput: Boolean, enableAudioOutputPlaybackParams: Boolean): AudioSink? {
        val sink = super.buildAudioSink(context, enableFloatOutput, enableAudioOutputPlaybackParams) ?: return null
        return object : ForwardingAudioSink(sink) {
            override fun getCurrentPositionUs(sourceEnded: Boolean): Long {
                val at = super.getCurrentPositionUs(sourceEnded)
                val delay = audioDelayUs
                return if (at == AudioSink.CURRENT_POSITION_NOT_SET || delay == 0L) at else (at + delay).coerceAtLeast(0)
            }
        }
    }

    override fun buildTextRenderers(context: Context, output: TextOutput, outputLooper: Looper, extensionRendererMode: Int, out: ArrayList<Renderer>) {
        val built = ArrayList<Renderer>()
        super.buildTextRenderers(context, output, outputLooper, extensionRendererMode, built)
        // 第二字幕. The last one: TwoSubtitles gives it its track, Media3 itself never picks it.
        built += TextRenderer(second, outputLooper)
        built.mapTo(out) { text ->
            object : ForwardingRenderer(text) {
                override fun render(positionUs: Long, elapsedRealtimeUs: Long) = super.render(positionUs - subtitleDelayUs, elapsedRealtimeUs)
            }
        }
    }

    override fun buildVideoRenderers(
        context: Context, extensionRendererMode: Int, mediaCodecSelector: MediaCodecSelector, enableDecoderFallback: Boolean,
        eventHandler: Handler, eventListener: VideoRendererEventListener, allowedVideoJoiningTimeMs: Long, out: ArrayList<Renderer>,
    ) {
        val built = ArrayList<Renderer>()
        super.buildVideoRenderers(context, extensionRendererMode, mediaCodecSelector, enableDecoderFallback, eventHandler, eventListener, allowedVideoJoiningTimeMs, built)
        val at = built.indexOfFirst { it is MediaCodecVideoRenderer }
        if (at >= 0) built[at] = BaseLayerRenderer(app, onBaseLayer, MediaCodecVideoRenderer.Builder(context)
            .setCodecAdapterFactory(codecAdapterFactory)
            .setMediaCodecSelector(mediaCodecSelector)
            .setAllowedJoiningTimeMs(allowedVideoJoiningTimeMs)
            .setEnableDecoderFallback(enableDecoderFallback)
            .setEventHandler(eventHandler)
            .setEventListener(eventListener)
            .setMaxDroppedFramesToNotify(MAX_DROPPED_VIDEO_FRAME_COUNT_TO_NOTIFY))
        out.addAll(built)
    }
}

/**
 * Dolby Vision profile 7 (UHD Blu-ray remuxes) is an HDR10 picture with an extra layer an HEVC decoder
 * skips. Media3 calls it unsupported where no Dolby Vision decoder takes it; the base layer plays fine.
 */
@OptIn(UnstableApi::class)
private class BaseLayerRenderer(private val app: Context, private val onBaseLayer: () -> Unit, builder: Builder) : MediaCodecVideoRenderer(builder) {
    private fun isProfile7(format: Format) = format.sampleMimeType == MimeTypes.VIDEO_DOLBY_VISION &&
        CodecSpecificDataUtil.getCodecProfileAndLevel(format)?.first == CodecProfileLevel.DolbyVisionProfileDvheDtb

    private fun base(format: Format) = format.buildUpon().setSampleMimeType(MimeTypes.VIDEO_H265).setCodecs(null).build()

    @Suppress("DEPRECATION")
    private fun playable(selector: MediaCodecSelector, format: Format): Boolean = runCatching {
        val display = (app.getSystemService(Context.DISPLAY_SERVICE) as DisplayManager).getDisplay(Display.DEFAULT_DISPLAY)
        display.hdrCapabilities?.supportedHdrTypes?.contains(Display.HdrCapabilities.HDR_TYPE_DOLBY_VISION) == true &&
            selector.getDecoderInfos(MimeTypes.VIDEO_DOLBY_VISION, false, false).any { it.isFormatFunctionallySupported(app, format) }
    }.getOrDefault(false)

    private fun seen(selector: MediaCodecSelector, format: Format) = if (isProfile7(format) && !playable(selector, format)) base(format) else format

    override fun supportsFormat(mediaCodecSelector: MediaCodecSelector, format: Format) = super.supportsFormat(mediaCodecSelector, seen(mediaCodecSelector, format))

    override fun getDecoderInfos(mediaCodecSelector: MediaCodecSelector, format: Format, requiresSecureDecoder: Boolean): List<MediaCodecInfo> =
        super.getDecoderInfos(mediaCodecSelector, seen(mediaCodecSelector, format), requiresSecureDecoder)

    override fun getMediaCodecConfiguration(codecInfo: MediaCodecInfo, format: Format, crypto: MediaCrypto?, codecOperatingRate: Float): MediaCodecAdapter.Configuration {
        val fallback = isProfile7(format) && codecInfo.codecMimeType == MimeTypes.VIDEO_H265
        if (fallback) onBaseLayer()
        return super.getMediaCodecConfiguration(codecInfo, if (fallback) base(format) else format, crypto, codecOperatingRate)
    }
}
