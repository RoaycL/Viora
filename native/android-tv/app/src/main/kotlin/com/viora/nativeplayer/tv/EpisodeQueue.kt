package com.viora.nativeplayer.tv

import uniffi.viora_engine.ItemKind
import uniffi.viora_engine.MediaItem
import uniffi.viora_engine.samePlaybackItem

/** File IDs are unique only within an account. Season/episode numbers belong to a confirmed series. */
internal data class EpisodeRef(val server: String, val scope: String, val item: MediaItem) {
    fun matches(o: PlayerSource) = server == o.serverId && scope == o.accountScope && item.id == o.item.id
}

internal class EpisodeSlot(val copies: List<EpisodeRef>, val ambiguous: Boolean, private val canCrossSeason: Boolean) {
    val primary get() = copies.first()
    val item get() = primary.item
    fun contains(o: PlayerSource) = copies.any { it.matches(o) }

    /** Gaps and unnumbered or contradictory entries need an explicit choice before jumping. */
    fun follows(current: MediaItem): Boolean {
        val season = item.seasonNumber ?: 1
        val from = current.seasonNumber ?: 1
        val number = item.episodeNumber ?: return false
        val previous = current.episodeNumber ?: return false
        if (ambiguous || number <= 0 || previous <= 0 || season < 0 || from < 0) return false
        return if (from == season) number.toLong() == previous + 1L
            else canCrossSeason && from != 0 && season.toLong() == from + 1L && number == 1
    }
}

/** Group after parent matching. No other server may override a conflicting file on the home server. */
internal fun episodeSlots(o: PlayerSource, entries: List<EpisodeRef>, complete: Boolean = true): List<EpisodeSlot> {
    // A synthetic current item cannot prove the end of a season after the primary server failed.
    val canCrossSeason = complete && entries.any { it.matches(o) }
    val unique = (listOf(EpisodeRef(o.serverId, o.accountScope, o.item)) + entries)
        .filter { it.item.kind == ItemKind.EPISODE }
        .distinctBy { Triple(it.server, it.scope, it.item.id) }
        .sortedWith(compareBy({ it.server != o.serverId }, { it.server }, { it.item.seriesId }))
    val numbered = unique.filter { it.item.episodeNumber != null }
        .groupBy { (it.item.seasonNumber ?: 1) to it.item.episodeNumber }
    val slots = numbered.values.map { candidates ->
        val first = candidates.first()
        val same = mutableListOf(first)
        for (other in candidates.drop(1)) {
            if (same.all { samePlaybackItem(it.item, other.item, true) }) same += other
        }
        // This server's own episode is authoritative (the stable app continued from its own
        // list): copies that contradict it are dropped, not turned into a manual choice.
        val home = first.server == o.serverId && first.scope == o.accountScope
        EpisodeSlot(same, !home && same.size != candidates.size, canCrossSeason)
    }
    val unnamed = unique.filter { it.server == o.serverId && it.item.episodeNumber == null }.map { EpisodeSlot(listOf(it), true, false) }
    return (slots + unnamed).sortedWith(compareBy(
        { if (it.item.seasonNumber == 0) Int.MAX_VALUE else it.item.seasonNumber ?: 1 },
        { it.item.episodeNumber ?: Int.MAX_VALUE },
    ))
}

internal fun List<EpisodeSlot>.neighbour(o: PlayerSource, step: Int): EpisodeSlot? {
    val current = indexOfFirst { it.contains(o) }
    if (current < 0) return null
    return getOrNull(current + step)?.takeIf { (it.item.seasonNumber == 0) == (o.item.seasonNumber == 0) }
}
