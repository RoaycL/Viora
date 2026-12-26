package com.viora.nativeplayer.tv

import java.io.ByteArrayOutputStream
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.nio.charset.CharacterCodingException
import java.text.Normalizer

internal fun queryBytes(text: String): ByteArray? =
    if (text.length > 256) null else strictUtf8(text)?.takeIf { it.size <= 256 }

private fun strictUtf8(text: String): ByteArray? = try {
    text.encodeToByteArray(throwOnInvalidSequence = true)
} catch (_: CharacterCodingException) {
    null // Never replace an unpaired surrogate with '?' and silently match a different title.
}

// Only the row authorized by the complete live catalog can offer playback.
// Duplicate labels are ambiguous in a title-only list. Use the source offset,
// not the first title match, and require exact identity again after login.
internal fun searchMovieIndex(rows: List<CatalogRefresh.Row>, movie: CatalogRefresh.Row): Int? {
    if (movie.type != "Movie") return null
    fun label(title: String) = Normalizer.normalize(title, Normalizer.Form.NFKC).trim().lowercase()
    val title = label(movie.title)
    return rows.indices.singleOrNull { rows[it].id == movie.id || label(rows[it].title) == title }
        ?.takeIf { rows[it] == movie }
}

// null is an incomplete search, never an authoritative zero. Transport only
// titles and indices, not IDs, credentials or a playback-capable selection.
internal fun searchTitles(
    query: ByteArray,
    titles: List<String>,
    match: (ByteArray, ByteArray) -> Int = RustCore::searchSnapshot,
): List<Int>? {
    if (query.size > 256 || titles.size > 1_000) return null
    val wire = ByteArrayOutputStream()
    fun word(value: Int) {
        wire.write(value)
        wire.write(value ushr 8)
    }
    word(query.size)
    wire.write(query)
    word(titles.size)
    for (title in titles) {
        if (title.length !in 1..512) return null
        val bytes = strictUtf8(title) ?: return null
        if (bytes.size > 512 || wire.size() + 2 + bytes.size > 256 * 1024) return null
        word(bytes.size)
        wire.write(bytes)
    }

    val limit = minOf(100, titles.size)
    val out = ByteArray(limit * 2)
    val count = match(wire.toByteArray(), out)
    if (count !in 0..limit) return null
    val indices = ByteBuffer.wrap(out).order(ByteOrder.LITTLE_ENDIAN)
    val seen = BooleanArray(titles.size)
    return List(count) {
        val index = indices.short.toInt()
        if (index !in titles.indices || seen[index]) return null
        seen[index] = true
        index
    }
}
