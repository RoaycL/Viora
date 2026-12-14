package com.viora.nativeplayer.tv

/** Stable lib/app/theme.dart, lib/ui/nav/top_tab_bar.dart and lib/app/shell.dart. */
internal enum class TvShellPage { HOME, LIBRARY, FAVORITES, HISTORY, DOWNLOADS, SETTINGS, SEARCH }

internal enum class TvShellBack { CLOSE_CATALOG, FOCUS_TAB, HOME_CONTENT, CONFIRM_EXIT }

internal object TvShellLayout {
    const val width = 1920
    const val safeH = 96
    const val topBar = 108
    const val pageGap = 36
    const val focusDelayMs = 280L
    val tabs = TvShellPage.entries.filter { it != TvShellPage.SEARCH }

    // Stable lib/app/app.dart:_handleBack: content → its tab → Home content.
    fun back(page: TvShellPage, inContent: Boolean, catalogOpen: Boolean): TvShellBack = when {
        page == TvShellPage.LIBRARY && catalogOpen -> TvShellBack.CLOSE_CATALOG
        page == TvShellPage.HOME -> TvShellBack.CONFIRM_EXIT
        inContent -> TvShellBack.FOCUS_TAB
        else -> TvShellBack.HOME_CONTENT
    }

    // Search keeps its explicit OK even when the other tabs follow focus.
    fun preview(page: TvShellPage): Boolean = page != TvShellPage.SEARCH
}
