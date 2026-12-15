package com.viora.nativeplayer.tv

/** An already selected synthetic source. Snapshot text is never interpreted as a URI. */
internal class PreviewMovie(
    private val itemId: String,
    port: Int,
    source: EmbySourceDecoder.Source,
    val resumeTicks: Long = -1L,
) {
    private val url: String

    init {
        require(port in 1..65535) { "Invalid fixture port" }
        val key = Regex("[A-Za-z0-9_-]{1,128}")
        require(key.matches(itemId) && key.matches(source.version) && key.matches(source.session.orEmpty())) {
            "Invalid fixture item, version or session"
        }
        url = "http://127.0.0.1:$port/stream.mp4?MediaSourceId=${source.version}&PlaySessionId=${source.session}"
    }

    fun urlFor(row: CatalogRefresh.Row): String? =
        url.takeIf { row.type == "Movie" && row.id == itemId }
}
