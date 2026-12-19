package com.viora.nativeplayer.tv

import android.content.Intent
import androidx.activity.result.ActivityResultLauncher

/** Release has no certificate, token slot, label or reachable detail activity. */
@Suppress("UNUSED_PARAMETER")
internal class CatalogPortal private constructor() {
    val label: String get() = ""
    fun detail(owner: MainActivity): Intent? = null
    fun close(owner: MainActivity) = Unit

    fun register(owner: MainActivity, returned: () -> Unit): ActivityResultLauncher<Intent>? = null

    companion object {
        fun take(intent: Intent): CatalogPortal? = null
    }
}
