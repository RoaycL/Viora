package com.viora.nativeplayer.tv

import java.io.File
import java.nio.file.Files
import javax.crypto.Cipher
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec
import org.json.JSONArray
import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class StableImportTest {
    @Test fun passwordsAndSignInsComeOutOfTheStableVault() {
        val dir = Files.createTempDirectory("stable").toFile()
        fun server(id: String, kind: String, user: String?) = JSONObject().put("id", id).put("type", kind).put("name", id)
            .put("username", "u").put("userId", user).put("password", "").put("lines", JSONArray())
        val config = JSONObject().put("deviceId", "flutter-device").put("servers", JSONArray(listOf(server("a", "emby", "ua"), server("b", "plex", "ub"), server("c", "emby", null))))
        val prefs = File(dir, "FlutterSharedPreferences.xml").apply { writeText(JSONObject().put("flutter.viora.config.v1", config.toString()).toString()) }
        val held = mapOf("viora.server.a.password" to "sealed-pw", "viora.server.a.token" to "sealed-tok", "viora.server.b.token" to "plex-tok", "viora.webdav.password" to "dav")
        val vault = MemoryVault()
        EngineBrowser(File(dir, "engine.sqlite").path, "0.2.0", "Test TV", vault, stablePrefs = prefs, stableVault = { held }).use { app ->
            val said = app.takeMigrationNotice().orEmpty()
            assertNull(app.takeMigrationNotice())
            assertEquals("flutter-device", app.identity.installId)
            assertEquals("sealed-pw", app.passwordOf("a"))
            assertEquals("ua" to "sealed-tok", app.savedSession("a"))
            assertEquals("ub" to "plex-tok", app.savedSession("b"))
            assertTrue(said, "服务器 3 台" in said && "1 台服务器的密码没能读出来" in said && "sealed" !in said)
            assertNull(app.importStableOnce { error("asked again") })
        }
        dir.deleteRecursively()
    }

    @Test fun interruptedMediaImportRetriesOnlyThatStageOnRestart() {
        val dir = Files.createTempDirectory("stable-media").toFile()
        val prefs = File(dir, "FlutterSharedPreferences.xml").apply {
            writeText("""<map><string name="flutter.viora.manualSegments.v1">{"tmdb:movie:731":{"introEnd":2345}}</string></map>""")
        }
        val index = File(dir, "downloads.json").apply { writeText("[") }
        fun open() = EngineBrowser(File(dir, "engine.sqlite").path, "0.2.0", "Test phone", handheld = true, stablePrefs = prefs)
        try {
            open().use { app ->
                app.importStableOnce()
                assertTrue(app.stableMediaPending())
                assertTrue(runCatching { app.importStableMediaOnce(index, emptyList()) }.exceptionOrNull() is uniffi.viora_engine.EngineException.InvalidResponse)
            }
            index.writeText("[]")
            open().use { app ->
                assertNull(app.importStableOnce { error("credentials already imported") })
                assertTrue(app.stableMediaPending())
                app.importStableMediaOnce(index, emptyList())
                val marks = JSONObject(app.store.setting("player.manualSegments")!!)
                assertEquals(2345, marks.getJSONObject("tmdb:movie:731").getInt("introEnd"))
                assertNull(app.store.setting("local.stable_import_pending"))
                // Simulate a stop between the Rust commit and clearing the retry flag.
                app.store.setSetting("local.stable_import_pending", "1")
            }
            index.writeText("[")
            open().use { app ->
                assertTrue(!app.stableMediaPending())
                assertNull(app.importStableMediaOnce(index, emptyList()))
            }
        } finally {
            dir.deleteRecursively()
        }
    }

    @Test fun aValueSealedLikeTheStableAppOpens() {
        val key = SecretKeySpec(ByteArray(16) { it.toByte() }, "AES")
        val iv = ByteArray(12) { 7 }
        val cipher = Cipher.getInstance("AES/GCM/NoPadding").apply { init(Cipher.ENCRYPT_MODE, key, GCMParameterSpec(128, iv)) }
        assertEquals("密码 pw", StableVault.open(key, iv + cipher.doFinal("密码 pw".toByteArray())))
    }
}
