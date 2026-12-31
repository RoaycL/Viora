package com.viora.nativeplayer.tv

import androidx.annotation.OptIn
import androidx.media3.common.AudioAttributes
import androidx.media3.common.C
import androidx.media3.common.Format
import androidx.media3.common.MimeTypes
import androidx.media3.common.Timeline
import androidx.media3.common.TrackGroup
import androidx.media3.common.TrackSelectionParameters
import androidx.media3.common.util.UnstableApi
import androidx.media3.exoplayer.RendererCapabilities
import androidx.media3.exoplayer.RendererConfiguration
import androidx.media3.exoplayer.source.MediaSource
import androidx.media3.exoplayer.source.TrackGroupArray
import androidx.media3.exoplayer.trackselection.DefaultTrackSelector
import androidx.media3.exoplayer.trackselection.FixedTrackSelection
import androidx.media3.exoplayer.trackselection.TrackSelector
import androidx.media3.exoplayer.trackselection.TrackSelectorResult
import androidx.media3.exoplayer.upstream.BandwidthMeter

/** Keep side-loaded IDs stable when the same file is reopened on a different line.
 * Only local files can retain their URLs. Server tracks must come from the new playback request. */
internal fun reopenSubtitles(
    previous: List<EngineBrowser.Subtitle>, fresh: List<EngineBrowser.Subtitle>,
): List<EngineBrowser.Subtitle> {
    val remaining = fresh.toMutableList()
    return buildList {
        for (old in previous) {
            if (old.url.startsWith("file:", ignoreCase = true)) {
                add(old)
                continue
            }
            val index = remaining.indexOfFirst { it.streamIndex == old.streamIndex &&
                it.language == old.language && it.mimeType == old.mimeType && (it.streamIndex != null || it.label == old.label) }
            if (index >= 0) add(remaining.removeAt(index))
        }
        addAll(remaining)
    }
}

/** Kinds Media3 draws as plain lines; ASS goes to libass, which has one place, and PGS and the like are pictures. */
@OptIn(UnstableApi::class)
internal fun isPlainText(format: Format): Boolean {
    val plain = setOf(MimeTypes.APPLICATION_SUBRIP, MimeTypes.TEXT_VTT, MimeTypes.APPLICATION_MP4VTT, MimeTypes.APPLICATION_TX3G, MimeTypes.APPLICATION_TTML)
    // Parsed while it is read, a track is "cues" and keeps its own kind in codecs.
    return format.sampleMimeType in plain || format.sampleMimeType == MimeTypes.APPLICATION_MEDIA3_CUES && format.codecs in plain
}

/**
 * Media3 picks one track of a kind. This leaves the picking to [first] and hands one more text
 * track ([second]) to the last text renderer, for two subtitles at once.
 */
@OptIn(UnstableApi::class)
internal class TwoSubtitles(private val first: DefaultTrackSelector) : TrackSelector() {
    data class Second(val group: TrackGroup, val index: Int)

    /** Read on the playback thread. */
    @Volatile var second: Second? = null
        set(value) {
            if (field == value) return
            field = value
            if (started) invalidate(first.parameters)
        }
    private var started = false

    override fun init(listener: InvalidationListener, bandwidthMeter: BandwidthMeter) {
        super.init(listener, bandwidthMeter)
        first.init(listener, bandwidthMeter)
        started = true
    }

    override fun release() {
        started = false
        first.release()
        super.release()
    }

    override fun selectTracks(renderers: Array<out RendererCapabilities>, groups: TrackGroupArray, period: MediaSource.MediaPeriodId, timeline: Timeline): TrackSelectorResult {
        val result = first.selectTracks(renderers, groups, period, timeline)
        val texts = renderers.indices.filter { renderers[it].trackType == C.TRACK_TYPE_TEXT }
        val extra = second ?: return result
        val at = texts.lastOrNull()?.takeIf { texts.size > 1 && result.selections[it] == null } ?: return result
        // Another file, or the first subtitle is this one now: only one can read a track.
        if (groups.indexOf(extra.group) < 0 || result.selections.any { it?.trackGroup == extra.group }) return result
        val settings = result.rendererConfigurations.copyOf().also { it[at] = RendererConfiguration.DEFAULT }
        val selections = result.selections.copyOf().also { it[at] = FixedTrackSelection(extra.group, extra.index) }
        return TrackSelectorResult(settings, selections, result.tracks, result.info)
    }

    override fun onSelectionActivated(info: Any?) = first.onSelectionActivated(info)
    override fun onParametersActivated(parameters: TrackSelectionParameters?) = first.onParametersActivated(parameters)
    override fun getParameters(): TrackSelectionParameters = first.parameters
    override fun setParameters(parameters: TrackSelectionParameters) = first.setParameters(parameters)
    override fun isSetParametersSupported() = first.isSetParametersSupported
    override fun setAudioAttributes(attributes: AudioAttributes) = first.setAudioAttributes(attributes)
    override fun getRendererCapabilitiesListener(): RendererCapabilities.Listener? = first.rendererCapabilitiesListener
}
