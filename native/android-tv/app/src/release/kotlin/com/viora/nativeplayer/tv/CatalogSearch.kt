package com.viora.nativeplayer.tv

import android.widget.Button
import android.widget.TextView
import java.util.concurrent.Executor

/** No preview title store, query controls or search requests in Release. */
@Suppress("UNUSED_PARAMETER")
internal class CatalogSearch(activity: MainActivity, worker: Executor) {
    val hasSnapshot: Boolean get() = false
    fun replace(rows: List<CatalogRefresh.Row>?, playable: CatalogRefresh.Row? = null) = Unit
    fun show(tab: Button, status: TextView): Boolean = false
    fun focus() = Unit
    fun hide() = Unit
}
