package com.viora.nativeplayer.tv

import java.io.File
import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Assume.assumeTrue
import org.junit.Before
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder

class VaultFailureTest {
    @get:Rule val dir = TemporaryFolder()

    @Before fun requireHost() {
        assumeTrue("requires the host engine library", System.getProperty("viora.engine.host") != null)
    }

    private fun open(vault: SecretVault) = EngineBrowser(
        File(dir.root, "engine.sqlite").absolutePath, "0.18.0", "test", vault,
        stablePrefs = File(dir.root, "FlutterSharedPreferences.xml"),
    )

    @Test fun lockedFieldsAreNotClearedOrExportedAsBlanks() {
        val saved = MemoryVault()
        saved.put("tmdb.apiKey", "previous")
        val locked = object : SecretVault by saved {
            override fun get(key: String): String? = null
            override fun read(key: String): String? = throw FormException("locked")
        }
        open(locked).use { app ->
            val form = app.settings.tmdb
            assertEquals("", form.apiKey)
            assertTrue(runCatching { app.settings.tmdb = form.copy(useProxy = true) }.exceptionOrNull() is FormException)
            assertTrue(runCatching { app.payload() }.exceptionOrNull() is FormException)
            assertFalse(app.settings.tmdb.useProxy)
        }
        assertEquals("previous", saved.get("tmdb.apiKey"))
    }

    @Test fun failedCredentialWriteCanResumeOnTheNextLaunchWithoutReimportingTheServer() {
        val config = """{"version":1,"servers":[{"id":"s1","type":"jellyfin","username":"me",
            "lines":[{"id":"line","url":"https://media.example"}]}]}"""
        File(dir.root, "FlutterSharedPreferences.xml").writeText(JSONObject().put("flutter.viora.config.v1", config).toString())
        val legacy = mapOf("viora.server.s1.password" to "old-value")
        val unavailable = object : SecretVault by MemoryVault() {
            override fun put(key: String, value: String?) = throw FormException("locked")
        }
        open(unavailable).use { app ->
            assertTrue(runCatching { app.importStableOnce { legacy } }.exceptionOrNull() is FormException)
            assertEquals(1, app.store.servers().size)
            assertNull(app.store.setting("tv.stable_imported"))
        }
        val saved = MemoryVault()
        open(saved).use { app ->
            app.importStableOnce { legacy }
            assertEquals("old-value", saved.get("pw.s1"))
            assertEquals(1, app.store.servers().size)
            assertNull(app.importStableOnce { error("already migrated") })
        }
    }
}
