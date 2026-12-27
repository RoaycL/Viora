package com.viora.nativeplayer.tv

import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Test
import uniffi.viora_engine.ServerKind

class MobileSettingsTest {
    private val draft = ServerDraft("server", ServerKind.EMBY, "home", listOf("home" to "home.lan:8096"),
        false, "viewer", "held", "", false, false)
    private val form = draft.copy(password = "")

    @Test fun wideSettingsUseTheDesignBreakpointButKeepFormsReadable() {
        // Same tablet rotated, then resized into a split-screen window.
        assertEquals(true, wideSettings(1280, 800, 1f))
        assertEquals(false, wideSettings(800, 1280, 1f))
        assertEquals(false, wideSettings(720, 800, 1f))
        // The upper scale cap is 0.9. A long landscape handset can fit both panes,
        // unless accessibility sizing leaves too little room for inputs and values.
        assertEquals(false, wideSettings(989, 720, 1f))
        assertEquals(true, wideSettings(990, 720, 1f))
        assertEquals(true, wideSettings(800, 400, 1f))
        assertEquals(false, wideSettings(800, 400, 2f))
        assertEquals(false, wideSettings(540, 320, 1f))
    }

    @Test fun editKeepsOnlyTheSameAccountAndDestination() {
        assertEquals("held", form.mobileEdit(draft, false, "renamed | http://home.lan:8096/").password)
        assertThrows(FormException::class.java) { form.copy(username = "other").mobileEdit(draft, false, "home.lan:8096") }
        assertThrows(FormException::class.java) { form.mobileEdit(draft, false, "home.lan:8096\nother.lan:8096") }
        assertThrows(FormException::class.java) { form.mobileEdit(draft, false, "https://home.lan:8096") }
        assertThrows(FormException::class.java) { form.copy(proxied = true).mobileEdit(draft, false, "home.lan:8096") }
        assertThrows(FormException::class.java) { form.mobileEdit(draft, false, "home.lan:8096", mergedRoutes = true) }
        assertEquals("", form.mobileEdit(draft, true, "other.lan:8096").password)
    }

    @Test fun webDavPasswordIsNeverReusedImplicitlyForAnotherDestination() {
        assertThrows(FormException::class.java) { mobilePassword("old", "", clear = false, changed = true) }
        assertThrows(FormException::class.java) { mobilePassword("old", "new", clear = true, changed = false) }
        assertEquals("old", mobilePassword("old", "old", clear = false, changed = true))
        assertEquals("old", mobilePassword("old", "", clear = false, changed = false))
        assertEquals("", mobilePassword("old", "", clear = true, changed = true))
    }

    @Test fun pastedLinesKeepNamesAndDoNotSilentlyDowngrade() {
        val added = form.copy(id = null).mobileEdit(null, false, "A | https://a.lan:443/path\r\nB | b.lan:8920")
        assertEquals(true, added.https)
        assertEquals(listOf("A" to "https://a.lan:443/path", "B" to "b.lan:8920"), added.lines)
        for (invalid in listOf("", "http://a;https://b", "ftp://a", "a;http://a/", "host:70000",
            "a?token=abc", "user:password@host:123", "a#fragment", "https://")) {
            assertThrows(FormException::class.java) { form.mobileEdit(null, false, invalid) }
        }
    }

    @Test fun tokenOnlyPlexNeedsAnActualToken() {
        val plex = form.copy(kind = ServerKind.PLEX, username = "")
        assertThrows(FormException::class.java) { plex.mobileEdit(null, true, "host:32400") }
        assertEquals("new", plex.copy(password = "new").mobileEdit(null, false, "host:32400").password)
    }

    @Test fun pinRetainsLeadingZeroAndRejectsNonAsciiDigits() {
        assertEquals("0009", mobilePin("0009"))
        for (bad in listOf("１２３４", "123", "1 23", "12345")) {
            assertThrows(FormException::class.java) { mobilePin(bad) }
        }
    }

    @Test fun secureServiceAddressesRejectCredentialsAndNonHttps() {
        assertEquals("https://media.test/a", mobileUrl(" https://media.test/a ", true))
        assertEquals("", mobileUrl("  ", true))
        for (bad in listOf("http://test", "file:///a", "https://a@b", "https://a:0", "https://a:", "https://", "data:text/plain,test")) {
            assertThrows(FormException::class.java) { mobileUrl(bad, true) }
        }
    }
}
