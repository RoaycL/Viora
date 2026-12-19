package com.viora.nativeplayer.tv

import androidx.media3.common.C
import androidx.media3.common.MediaItem
import androidx.media3.common.ParserException
import androidx.media3.common.Player
import androidx.media3.common.Tracks
import androidx.media3.common.text.CueGroup
import androidx.media3.common.util.UnstableApi
import androidx.media3.exoplayer.ExoPlayer
import androidx.media3.exoplayer.analytics.AnalyticsListener
import androidx.media3.exoplayer.source.LoadEventInfo
import androidx.media3.exoplayer.source.MediaLoadData
import java.io.IOException

// MergingMediaPeriod prefixes each exposed Format.id with its source
// index (primary video is 0). Child load/format events retain the raw ID.
internal fun subtitleFixtureSlot(ids: List<String?>, formatId: String?, merged: Boolean): Int {
    if (formatId == null) return -1
    return ids.withIndex().firstOrNull { (slot, id) ->
        id != null && formatId == (if (merged) "${slot + 1}:$id" else id)
    }?.index ?: -1
}

/** Failure-only observations for the three owned local WebVTT fixtures; never logs their values. */
@androidx.annotation.OptIn(UnstableApi::class)
internal class SubtitleCueEventProbe private constructor(
    private val player: ExoPlayer,
    private val configs: List<MediaItem.SubtitleConfiguration>,
) : AnalyticsListener {
    private class Slot {
        var starts = 0
        var retryStarts = 0
        var completes = 0
        var canceled = 0
        var errors = 0
        var parseErrors = 0
        var formatReads = 0
        var selectedCues = 0
        var matchedCues = 0
        var firstDoneAtMs = -1L
        var firstDoneEndMs = -1L
        var lastStartMs = -1L
        var maxReadBytes = 0L
    }

    private val ids = configs.map { it.id }
    private val slots = List(configs.size) { Slot() }
    private var nonempty = 0
    private var unbound = 0
    private var lastSelected = -1

    private fun cap(count: Int) = (count + 1).coerceAtMost(99)
    private fun ms(value: Long) = value.coerceIn(-1L, 10_001L)

    private fun load(info: LoadEventInfo, observe: (Slot) -> Unit) {
        runCatching {
            // Media3 marks progressive child load track type UNKNOWN. The owned exact
            // dataSpec URI, not its suffix or label, identifies the child.
            val slot = slots.getOrNull(configs.indexOfFirst { it.uri == info.dataSpec.uri }) ?: return
            slot.maxReadBytes = maxOf(slot.maxReadBytes, info.bytesLoaded.coerceIn(0L, 4096L))
            observe(slot)
        }
    }

    override fun onLoadStarted(
        eventTime: AnalyticsListener.EventTime, loadEventInfo: LoadEventInfo, mediaLoadData: MediaLoadData,
        retryCount: Int,
    ) = load(loadEventInfo) {
        it.starts = cap(it.starts)
        if (retryCount > 0) it.retryStarts = cap(it.retryStarts)
        it.lastStartMs = ms(mediaLoadData.mediaStartTimeMs)
    }

    override fun onLoadCompleted(
        eventTime: AnalyticsListener.EventTime, loadEventInfo: LoadEventInfo, mediaLoadData: MediaLoadData,
    ) = load(loadEventInfo) {
        if (it.completes == 0) {
            it.firstDoneAtMs = ms(eventTime.currentPlaybackPositionMs)
            it.firstDoneEndMs = ms(mediaLoadData.mediaEndTimeMs)
        }
        it.completes = cap(it.completes)
    }

    override fun onLoadCanceled(
        eventTime: AnalyticsListener.EventTime, loadEventInfo: LoadEventInfo, mediaLoadData: MediaLoadData,
    ) = load(loadEventInfo) { it.canceled = cap(it.canceled) }

    override fun onLoadError(
        eventTime: AnalyticsListener.EventTime, loadEventInfo: LoadEventInfo, mediaLoadData: MediaLoadData,
        error: IOException, wasCanceled: Boolean,
    ) = load(loadEventInfo) {
        it.errors = cap(it.errors)
        if (error is ParserException) it.parseErrors = cap(it.parseErrors)
    }

    override fun onDownstreamFormatChanged(eventTime: AnalyticsListener.EventTime, mediaLoadData: MediaLoadData) {
        runCatching {
            slots.getOrNull(subtitleFixtureSlot(ids, mediaLoadData.trackFormat?.id, merged = false))?.let { it.formatReads = cap(it.formatReads) }
        }
    }

    override fun onTracksChanged(eventTime: AnalyticsListener.EventTime, tracks: Tracks) {
        runCatching {
            var selected = -1
            var count = 0
            for (group in tracks.groups) {
                if (group.type != C.TRACK_TYPE_TEXT) continue
                for (i in 0 until group.length) if (group.isTrackSelected(i)) {
                    selected = subtitleFixtureSlot(ids, group.getTrackFormat(i).id, merged = true)
                    count++
                }
            }
            lastSelected = if (count == 1) selected else -1
        }
    }

    override fun onCues(eventTime: AnalyticsListener.EventTime, cueGroup: CueGroup) {
        runCatching {
            if (cueGroup.cues.isEmpty()) return
            nonempty = cap(nonempty)
            val slot = slots.getOrNull(lastSelected)
            if (slot == null) { unbound = cap(unbound); return }
            slot.selectedCues = cap(slot.selectedCues)
            val expected = "TV-${configs[lastSelected].language}"
            if (cueGroup.cues.any { it.text?.toString()?.equals(expected, ignoreCase = true) == true }) {
                slot.matchedCues = cap(slot.matchedCues)
            }
        }
    }

    fun summary(expectedId: String?) = buildString {
        append("expectedSlot=${subtitleFixtureSlot(ids, expectedId, merged = true)} selectedSlot=$lastSelected nonempty=$nonempty unbound=$unbound")
        append(" slots[start,retry,done,canceled,error,parse,format,cue,match,firstDoneAtMs,firstDoneEndMs,lastStartMs,maxBytes]=")
        slots.joinTo(this, separator = ";", prefix = "[", postfix = "]") {
            listOf(it.starts, it.retryStarts, it.completes, it.canceled, it.errors, it.parseErrors,
                it.formatReads, it.selectedCues, it.matchedCues, it.firstDoneAtMs, it.firstDoneEndMs,
                it.lastStartMs, it.maxReadBytes).joinToString(",")
        }
    }

    fun detach() = player.removeAnalyticsListener(this)

    companion object {
        fun attach(player: Player, configs: List<MediaItem.SubtitleConfiguration>): SubtitleCueEventProbe? {
            val exo = player as? ExoPlayer ?: return null
            if (configs.size != 3 || configs.any { it.uri.scheme != "file" || it.id == null } ||
                configs.map { it.uri }.toSet().size != 3 || configs.map { it.id }.toSet().size != 3) return null
            return SubtitleCueEventProbe(exo, configs.toList()).also { exo.addAnalyticsListener(it) }
        }
    }
}
