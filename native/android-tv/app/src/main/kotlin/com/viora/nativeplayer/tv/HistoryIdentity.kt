package com.viora.nativeplayer.tv

// Keep the first (most recent) entry per key *within* each feed. This is not
// the fuzzy, year-tolerant grouping used by catalog search.
private val movieNoise = Regex("[\\s\\p{Z}\\p{P}\\p{S}]+")
internal fun historyIdentity(
    item: CatalogRefresh.Row, providers: Map<String, String>, year: Int?, seriesName: String?, seriesId: String?,
): String? {
    if (item.type == "Episode") return (seriesName?.takeIf { it.isNotBlank() } ?: seriesId)?.let { "ep:$it" }
    for (source in listOf("tmdb", "imdb", "tvdb")) {
        val id = providers[source]
        if (!id.isNullOrEmpty()) return "$source:$id"
    }
    // Width, case and punctuation only; no script conversion in the native preview.
    val title = buildString {
        for (c in item.title) append(if (c in '\uFF01'..'\uFF5E') c - 0xFEE0 else c)
    }.lowercase().replace(movieNoise, "")
    return if (title.isEmpty()) "id:${item.id}" else "title:$title:${year ?: ""}"
}
