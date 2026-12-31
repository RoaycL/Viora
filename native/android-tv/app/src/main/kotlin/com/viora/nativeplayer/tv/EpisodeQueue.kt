package com.viora.nativeplayer.tv

import uniffi.viora_engine.ItemKind
import uniffi.viora_engine.MediaItem

/** File IDs are unique only within an account. Season/episode numbers belong to a confirmed series. */
internal data class EpisodeRef(val server: String, val scope: String, val item: MediaItem) {
    fun matches(o: PlayerSource) = server == o.serverId && scope == o.accountScope && item.id == o.item.id
    val numbered get() = (item.seasonNumber ?: -1) >= 0 && (item.episodeNumber ?: 0) > 0
}

internal class EpisodeSlot(val copies: List<EpisodeRef>, val ambiguous: Boolean, private val canCrossSeason: Boolean) {
    val primary get() = copies.first()
    val item get() = primary.item
    fun contains(o: PlayerSource) = copies.any { it.matches(o) }

    /** Gaps and unnumbered or contradictory entries need an explicit choice before jumping. */
    fun follows(current: MediaItem): Boolean {
        val season = item.seasonNumber ?: return false
        val from = current.seasonNumber ?: return false
        val number = item.episodeNumber ?: return false
        val previous = current.episodeNumber ?: return false
        if (ambiguous || number <= 0 || previous <= 0 || season < 0 || from < 0) return false
        return if (from == season) number.toLong() == previous + 1L
            else canCrossSeason && from != 0 && season.toLong() == from + 1L && number == 1
    }
}

// Parent/season/episode have already matched. Compare each provider once,
// so an ID-less copy cannot bridge incompatible IDs or trigger pairwise FFI.
private inline fun List<EpisodeRef>.conflictingId(field: (MediaItem) -> String?): Boolean {
    var known: String? = null
    for (copy in this) {
        val id = field(copy.item)?.trim()?.takeIf { it.isNotEmpty() } ?: continue
        if (known != null && id != known) return true
        known = id
    }
    return false
}

/** Group after parent matching. No other server may override a conflicting file on the home server. */
internal fun episodeSlots(o: PlayerSource, entries: List<EpisodeRef>, complete: Boolean = true): List<EpisodeSlot> {
    // The playing snapshot and the later listing can supply different IDs
    // for the same file. Keep all observations while displaying just one row.
    fun fileKey(row: EpisodeRef) = Triple(row.server, row.scope, row.item.id)
    val reports = (listOf(EpisodeRef(o.serverId, o.accountScope, o.item)) + entries)
        .filter { it.item.kind == ItemKind.EPISODE }.groupBy(::fileKey)
    val unique = reports.values.map { it.first() }
        .sortedWith(compareBy({ it.server != o.serverId }, { it.server }, { it.item.seriesId }, { it.item.id }))
    val (numbered, unknown) = unique.partition { it.numbered }
    // An unknown season, a missing episode number in the outgoing season, or
    // a partial response means the last numbered episode may not be the finale.
    val canCrossSeason = complete && entries.any { it.matches(o) } &&
        unknown.none { (it.item.seasonNumber ?: -1) < 0 }
    val unknownEnds = unknown.mapTo(mutableSetOf()) { it.item.seasonNumber }
    val slots = numbered.groupBy { it.item.seasonNumber to it.item.episodeNumber }.flatMap { (key, candidates) ->
        val observed = if (candidates.size == 1) reports.getValue(fileKey(candidates.first()))
            else candidates.flatMap { reports.getValue(fileKey(it)) }
        val conflict = observed.size > 1 && (observed.any {
            it.item.seasonNumber != key.first || it.item.episodeNumber != key.second
        } || observed.conflictingId { it.tmdbId } || observed.conflictingId { it.imdbId } || observed.conflictingId { it.tvdbId })
        if (conflict) candidates.map { EpisodeSlot(listOf(it), true, false) }
        else listOf(EpisodeSlot(candidates, false, canCrossSeason && key.first?.minus(1) !in unknownEnds))
    }
    val unnamed = unknown.filter { it.server == o.serverId }.map { EpisodeSlot(listOf(it), true, false) }
    return (slots + unnamed).sortedWith(compareBy(
        { if (it.item.seasonNumber == 0) Int.MAX_VALUE else it.item.seasonNumber ?: 1 },
        { it.item.episodeNumber ?: Int.MAX_VALUE },
    ))
}

internal fun List<EpisodeSlot>.neighbour(o: PlayerSource, step: Int): EpisodeSlot? {
    val current = indexOfFirst { it.contains(o) }
    if (current < 0 || step == 0) return null
    var index = current + step
    // Keep conflicting copies in the panel, but never treat one as another episode.
    while (index in indices && this[index].item.seasonNumber == o.item.seasonNumber &&
        this[index].item.episodeNumber == o.item.episodeNumber) index += step
    val target = getOrNull(index)?.takeIf { (it.item.seasonNumber == 0) == (o.item.seasonNumber == 0) } ?: return null
    // A conflict at either end requires confirmation, including on queue reuse.
    return if (this[current].ambiguous) EpisodeSlot(target.copies, true, false) else target
}
