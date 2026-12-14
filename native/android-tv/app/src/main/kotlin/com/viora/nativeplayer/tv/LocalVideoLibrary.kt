package com.viora.nativeplayer.tv

internal enum class LibraryResult { ADDED, DUPLICATE, FULL }

/** Short-lived entries explicitly selected through the system document picker. */
internal class LocalVideoLibrary<T : Any> {
    private val entries = mutableListOf<Pair<T, String>>()
    val items: List<Pair<T, String>> get() = entries

    fun add(document: T, title: String): LibraryResult {
        if (entries.any { it.first == document }) return LibraryResult.DUPLICATE
        if (entries.size == 32) return LibraryResult.FULL
        entries.add(document to title)
        return LibraryResult.ADDED
    }
}
