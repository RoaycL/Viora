package com.viora.nativeplayer.tv

import java.io.ByteArrayOutputStream
import java.nio.ByteBuffer
import java.nio.ByteOrder

internal class FavoriteTitle(
    val item: CatalogRefresh.Row,
    val providers: Map<String, String>,
    val year: Int?,
)

// Mirrors title_norm.dart except traditional-to-simplified script conversion.
// Matching, ID priority, alias arrival order and year tolerance are owned by Rust.
private val suffix = Regex("""[(\[【]\s*[0-9]{4}\s*[)\]】]|第\s*[0-9一二三四五六七八九十]+\s*[季部]|\bseason\s*[0-9]+\b""")
private val noise = Regex("""[\s\p{Z}\p{P}\p{S}]+""")
internal fun normalizeFavoriteTitle(title: String) = buildString {
    for (c in title) append(when (c) {
        '\u3000' -> ' '
        in '\uFF01'..'\uFF5E' -> c - 0xFEE0
        else -> c
    })
}.lowercase().replace(suffix, "").replace(noise, "")

internal fun groupFavorites(items: List<FavoriteTitle>): List<CatalogRefresh.Row> {
    if (items.isEmpty()) return emptyList()
    require(items.size <= 1_000)
    val wire = ByteArrayOutputStream()
    fun short(value: Int) {
        require(value in 0..65535)
        wire.write(value)
        wire.write(value ushr 8)
    }
    fun field(value: String) {
        val bytes = value.toByteArray()
        require(wire.size() + bytes.size + 2 <= 256 * 1024)
        short(bytes.size)
        wire.write(bytes)
    }
    short(items.size)
    for (entry in items) {
        wire.write(when (entry.item.type) {
            "Movie" -> 1
            "Series" -> 2
            else -> throw IllegalArgumentException("Expected a favorite movie or series")
        })
        short(entry.year ?: 0)
        field(entry.item.id)
        field(normalizeFavoriteTitle(entry.item.title))
        field(entry.providers["tmdb"].orEmpty())
        field(entry.providers["imdb"].orEmpty())
        field(entry.providers["tvdb"].orEmpty())
    }
    val primary = ByteArray(items.size * 2)
    val count = RustCore.favoritePrimary(wire.toByteArray(), primary)
    require(count in 1..items.size)
    val indices = ByteBuffer.wrap(primary).order(ByteOrder.LITTLE_ENDIAN)
    var previous = -1
    return List(count) {
        val index = indices.short.toInt()
        require(index in (previous + 1) until items.size)
        previous = index
        items[index].item
    }
}
