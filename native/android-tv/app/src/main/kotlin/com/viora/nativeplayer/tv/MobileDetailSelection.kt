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
    private var version: Version? = null
    private data class Version(val server: String, val account: String, val item: String, val source: String)

    private fun key(o: PlayerSource) = Version(o.serverId, o.accountScope, o.item.id, o.source.id)

    /** Run the progress rule on a single server's IDs. A late reply must not move the picker. */
    fun suggest(server: String, items: List<MediaItem>, fallback: MobileEpisode) {
        if (episode != null) return
        val normalized = items.map { if (it.seasonNumber == null) it.copy(seasonNumber = 1) else it }
        episode = PlayerRules.startEpisode(normalized)?.let { MobileEpisode.of(ServerItem(server, it)) } ?: fallback
    }

    fun select(at: MobileEpisode) {
        if (episode != at) version = null
        episode = at
    }

    fun choose(o: PlayerSource) {
        version = key(o)
    }

    // An explicitly selected version that disappeared must not open a different copy.
    fun selected(ranked: List<PlayerSource>): PlayerSource? =
        if (version == null) ranked.firstOrNull() else ranked.firstOrNull { key(it) == version }
}
