package com.viora.nativeplayer.tv

import androidx.media3.common.C
import androidx.media3.common.Player
import androidx.media3.common.TrackSelectionOverride
import androidx.media3.common.Tracks
import androidx.media3.common.util.UnstableApi
import java.io.ByteArrayOutputStream
import java.nio.charset.CharacterCodingException

internal data class SubtitleRow(val language: String?, val label: String?, val external: Boolean)

// Preserve the full snapshot or reject it. Truncation can change the winning language.
internal fun subtitlePacket(rows: List<SubtitleRow>): ByteArray? {
    if (rows.size > 128) return null
    val bytes = ByteArrayOutputStream()
    fun short(value: Int) {
        bytes.write(value)
        bytes.write(value ushr 8)
    }
    short(rows.size)
    for (row in rows) {
        bytes.write(if (row.external) 1 else 0)
        for (value in listOf(row.language.orEmpty(), row.label.orEmpty())) {
            if (value.length > 256) return null
            val field = try {
                value.encodeToByteArray(throwOnInvalidSequence = true)
            } catch (_: CharacterCodingException) {
                return null
            }
            if (field.size > 256 || bytes.size() + 2 + field.size > 65536) return null
            short(field.size)
            bytes.write(field)
        }
    }
    return bytes.toByteArray()
}

/** One instance for each opened player. Only its first supported subtitle list is eligible. */
@androidx.annotation.OptIn(UnstableApi::class)
internal class SubtitlePreference(private val preference: Int) {
    private var applied = preference == 0

    fun applyOnce(player: Player, tracks: Tracks): Boolean {
        if (applied || !tracks.isTypeSupported(C.TRACK_TYPE_TEXT)) return true
        applied = true // set BEFORE applying the override: Media3 reports the new tracks again
        val current = player.trackSelectionParameters
        if (current.overrides.keys.any { it.type == C.TRACK_TYPE_TEXT } ||
            C.TRACK_TYPE_TEXT in current.disabledTrackTypes) return true

        val choices = mutableListOf<TrackSelectionOverride>()
        val rows = mutableListOf<SubtitleRow>()
        // Off needs no labels, so even an oversized title cannot prevent disabling text.
        if (preference != 4) {
            val externalIds = player.currentMediaItem?.localConfiguration?.subtitleConfigurations
                ?.mapNotNull { it.id }?.toSet().orEmpty()
            for (group in tracks.groups) {
                if (group.type != C.TRACK_TYPE_TEXT) continue
                for (index in 0 until group.length) {
                    if (!group.isTrackSupported(index)) continue
                    if (rows.size >= 128) return false
                    val format = group.getTrackFormat(index)
                    rows.add(SubtitleRow(format.language, format.label, format.id in externalIds))
                    choices.add(TrackSelectionOverride(group.mediaTrackGroup, index))
                }
            }
            if (rows.isEmpty()) return false
        }
        val packet = subtitlePacket(rows) ?: return false
        val decision = try {
            RustCore.pickSubtitle(preference, packet)
        } catch (_: LinkageError) {
            return false
        }
        val builder = current.buildUpon()
        when (decision) {
            0 -> return true // leave the source/engine choice entirely unchanged
            1 -> builder.setTrackTypeDisabled(C.TRACK_TYPE_TEXT, true)
            else -> builder.setOverrideForType(choices.getOrNull(decision - 2) ?: return false)
        }
        player.trackSelectionParameters = builder.build()
        return true
    }
}
