package com.viora.nativeplayer.tv

import androidx.media3.common.C
import androidx.media3.common.Format
import androidx.media3.common.TrackSelectionOverride
import androidx.media3.common.TrackSelectionParameters
import androidx.media3.common.Tracks
import androidx.media3.common.util.UnstableApi

private const val SUBTITLE_CYCLE_LIMIT = 128
internal const val SUBTITLE_CYCLE_OFF = -1

/** Exact supported indices only. A nullable result means leave the player alone. */
internal fun nextSubtitleIndex(count: Int, disabled: Boolean, pending: Set<Int>, rendered: Set<Int>): Int? {
    if (count !in 1..SUBTITLE_CYCLE_LIMIT ||
        pending.any { it !in SUBTITLE_CYCLE_OFF until count } || rendered.any { it !in 0 until count }) return null
    val current = when {
        disabled -> SUBTITLE_CYCLE_OFF
        pending.size == 1 -> pending.single()
        rendered.size == 1 -> rendered.single()
        pending.isEmpty() && rendered.isEmpty() -> SUBTITLE_CYCLE_OFF
        else -> return null
    }
    return if (current == count - 1) SUBTITLE_CYCLE_OFF else current + 1
}

internal data class SubtitleShortcutChoice(val parameters: TrackSelectionParameters, val format: Format?)

@androidx.annotation.OptIn(UnstableApi::class)
internal fun nextSubtitleTrackShortcut(
    tracks: Tracks,
    parameters: TrackSelectionParameters,
): SubtitleShortcutChoice? {
    val options = ArrayList<Pair<Tracks.Group, Int>>()
    val selected = HashSet<Int>()
    val pending = HashSet<Int>()
    for (group in tracks.groups) {
        if (group.type != C.TRACK_TYPE_TEXT) continue
        val override = parameters.overrides[group.mediaTrackGroup]
        for (index in 0 until group.length) {
            if (!group.isTrackSupported(index)) continue
            val position = options.size
            if (position >= SUBTITLE_CYCLE_LIMIT) return null
            options.add(group to index)
            if (group.isTrackSelected(index)) selected.add(position)
            // Media3 publishes parameters before the renderer settles. Honor a still
            // supported single exact override (or explicit empty/off override).
            if (override != null) {
                if (override.trackIndices.isEmpty()) pending.add(SUBTITLE_CYCLE_OFF)
                else if (override.trackIndices.singleOrNull() == index) pending.add(position)
            }
        }
    }
    val next = nextSubtitleIndex(options.size, C.TRACK_TYPE_TEXT in parameters.disabledTrackTypes, pending, selected)
        ?: return null
    val builder = parameters.buildUpon()
    if (next == SUBTITLE_CYCLE_OFF) {
        // Same as Flutter's Exo selectTrack(null): disable text, retain the
        // remembered per-item override. A later fresh C starts at the first track.
        return SubtitleShortcutChoice(builder.setTrackTypeDisabled(C.TRACK_TYPE_TEXT, true).build(), null)
    }
    val (group, index) = options[next]
    return SubtitleShortcutChoice(builder.setOverrideForType(TrackSelectionOverride(group.mediaTrackGroup, index))
        .setTrackTypeDisabled(C.TRACK_TYPE_TEXT, false).build(), group.getTrackFormat(index))
}
