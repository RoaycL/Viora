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
    @Test fun backMirrorsStableTabsAndClosesAChildBeforeLeavingItsPage() {
        for (page in TvShellLayout.tabs - TvShellPage.HOME + TvShellPage.SEARCH) {
            assertEquals(TvShellBack.FOCUS_TAB, TvShellLayout.back(page, true, false))
            assertEquals(TvShellBack.HOME_CONTENT, TvShellLayout.back(page, false, false))
        }
        assertEquals(TvShellBack.CLOSE_CATALOG, TvShellLayout.back(TvShellPage.LIBRARY, true, true))
        for (inContent in listOf(true, false)) {
            assertEquals(TvShellBack.CONFIRM_EXIT, TvShellLayout.back(TvShellPage.HOME, inContent, false))
        }
    }

    @Test fun tabNavigationDisarmsExitWithoutReenablingSystemBackEcho() {
        val back = TvBack()
        assertFalse(back.confirmExit(100))
        back.press(200, 4, 1, 200, true)
        assertTrue(back.release(200, 4, 1, 200, false))
        back.disarmExit()
        assertFalse(back.system(201, 4))
        assertFalse(back.confirmExit(300))
        assertTrue(back.confirmExit(301))
    }
}
