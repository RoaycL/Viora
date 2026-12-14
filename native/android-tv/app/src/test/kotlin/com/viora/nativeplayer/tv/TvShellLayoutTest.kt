package com.viora.nativeplayer.tv

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class TvShellLayoutTest {
    @Test fun orderAndDebounceMirrorTheStableTopBar() {
        assertEquals(listOf(TvShellPage.HOME, TvShellPage.LIBRARY, TvShellPage.FAVORITES,
            TvShellPage.HISTORY, TvShellPage.DOWNLOADS, TvShellPage.SETTINGS), TvShellLayout.tabs)
        assertEquals(280L, TvShellLayout.focusDelayMs)
        assertFalse(TvShellLayout.preview(TvShellPage.SEARCH))
        assertTrue(TvShellLayout.tabs.all(TvShellLayout::preview))
    }
}
