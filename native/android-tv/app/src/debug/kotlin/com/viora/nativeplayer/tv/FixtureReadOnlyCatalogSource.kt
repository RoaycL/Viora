package com.viora.nativeplayer.tv

/** Debug-only adapter. No transport, storage or launcher uses this type. */
@androidx.annotation.VisibleForTesting
internal class FixtureReadOnlyCatalogSource(
    views: List<ReadOnlyCatalogSource.View>,
    private val read: (ReadOnlyCatalogSource.View, (ReadOnlyCatalogSource.Reply) -> Unit) -> Unit,
) : ReadOnlyCatalogSource(views) {
    override fun firstPage(view: ReadOnlyCatalogSource.View, done: (ReadOnlyCatalogSource.Reply) -> Unit) = read(view, done)
}
