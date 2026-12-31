package com.viora.nativeplayer.tv

import uniffi.viora_engine.ItemKind
import uniffi.viora_engine.MediaItem
import uniffi.viora_engine.ServerItem

/** Numbered episodes can share versions. Missing numbers are not evidence of a match. */
internal data class MobileEpisode(val season: Int, val number: Int?, val unnumbered: Pair<String, String>? = null) {
    companion object {
        val order = compareBy<MobileEpisode>({ it.season == 0 }, { it.season }, { it.number ?: Int.MAX_VALUE })

        fun of(copy: ServerItem): MobileEpisode {
            val i = copy.item
            return MobileEpisode(i.seasonNumber ?: 1, i.episodeNumber,
                if (i.episodeNumber == null) copy.serverId to i.id else null)
        }
    }
}

/** Keep explicit choices across redraws and back navigation without retaining views or playback URLs. */
internal class MobileDetailSelection(first: ServerItem?) {
    var episode = first?.takeIf { it.item.kind == ItemKind.EPISODE }?.let(MobileEpisode::of)
        private set
    private var version: PlayerSource.Version? = null
    val manual get() = version != null

    /** Run the progress rule on a single server's IDs. A late reply must not move the picker. */
    fun suggest(server: String, items: List<MediaItem>, fallback: MobileEpisode, nextUp: MediaItem? = null) {
        if (episode != null) return
        // The server's NextUp wins when it names a numbered episode it has.
        val next = nextUp?.takeIf { it.episodeNumber != null }?.let { MobileEpisode(it.seasonNumber ?: 1, it.episodeNumber) }
        episode = next ?: PlayerRules.startEpisode(items, singleServer = true)?.let { MobileEpisode.of(ServerItem(server, it)) } ?: fallback
    }

    fun select(at: MobileEpisode) {
        if (episode != at) version = null
        episode = at
    }

    fun choose(o: PlayerSource) {
        version = o.version
    }

    // An explicitly selected version that disappeared must not open a different copy.
    fun selected(ranked: List<PlayerSource>): PlayerSource? =
        if (version == null) ranked.firstOrNull() else ranked.firstOrNull { it.version == version }
}
