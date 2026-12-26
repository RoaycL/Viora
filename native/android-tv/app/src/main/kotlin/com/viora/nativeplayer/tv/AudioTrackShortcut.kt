package com.viora.nativeplayer.tv

import android.view.InputDevice
import android.view.KeyEvent
import androidx.media3.common.C
import androidx.media3.common.Format
import androidx.media3.common.TrackSelectionOverride
import androidx.media3.common.TrackSelectionParameters
import androidx.media3.common.Tracks

internal fun isAudioTrackShortcut(event: KeyEvent): Boolean = isBareTrackShortcut(event, KeyEvent.KEYCODE_A)
internal fun isSubtitleTrackShortcut(event: KeyEvent): Boolean = isBareTrackShortcut(event, KeyEvent.KEYCODE_C)

/** Generated fallbacks and IME keys keep their original route. */
private fun isBareTrackShortcut(event: KeyEvent, keyCode: Int): Boolean =
    event.keyCode == keyCode && event.action == KeyEvent.ACTION_DOWN &&
        event.repeatCount == 0 && !event.isCanceled && event.hasNoModifiers() &&
        event.isFromSource(InputDevice.SOURCE_KEYBOARD) &&
        event.flags and (KeyEvent.FLAG_SOFT_KEYBOARD or KeyEvent.FLAG_FALLBACK) == 0

/** Cycle only supported audio. No title/URI lookup or remembered preference. */
@androidx.annotation.OptIn(androidx.media3.common.util.UnstableApi::class)
internal fun nextAudioTrackOverride(
    tracks: Tracks,
    playingFormat: Format?,
    parameters: TrackSelectionParameters?,
): TrackSelectionOverride? {
    val options = buildList {
        for (group in tracks.groups) {
            if (group.type != C.TRACK_TYPE_AUDIO) continue
            for (position in 0 until group.length) {
                if (group.isTrackSupported(position)) add(group to position)
            }
        }
    }
    if (options.size < 2) return null
    // Media3 publishes changed parameters before the renderer changes. A second fresh
    // press must advance from that exact user intent, not from a still-audible old track.
    val overrides = parameters?.takeUnless { C.TRACK_TYPE_AUDIO in it.disabledTrackTypes }?.overrides
    if (overrides != null) {
        var requested = -1
        for (i in options.indices) {
            val (group, index) = options[i]
            val override = overrides[group.mediaTrackGroup] ?: continue
            if (override.mediaTrackGroup != group.mediaTrackGroup || override.trackIndices.singleOrNull() != index) {
                continue
            }
            if (requested >= 0) {
                requested = -1 // Ambiguous overrides do not describe an exact pending choice.
                break
            }
            requested = i
        }
        if (requested >= 0) {
            val (group, index) = options[(requested + 1) % options.size]
            return TrackSelectionOverride(group.mediaTrackGroup, index)
        }
    }
    // Adaptive playback can report several selected tracks. Prefer the actual renderer format.
    val playing = if (playingFormat == null) -1 else options.indexOfFirst { (group, index) ->
        group.isTrackSelected(index) && group.getTrackFormat(index) == playingFormat
    }
    val selected = if (playing >= 0) playing else options.indexOfFirst { (group, index) ->
        group.isTrackSelected(index)
    }
    // Flutter treats the first audio track as current when no selection is reported.
    val (group, index) = options[(selected.coerceAtLeast(0) + 1) % options.size]
    return TrackSelectionOverride(group.mediaTrackGroup, index)
}
