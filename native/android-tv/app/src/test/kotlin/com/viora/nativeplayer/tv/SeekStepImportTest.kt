package com.viora.nativeplayer.tv

import java.io.File
import java.nio.file.Files
import java.nio.file.StandardCopyOption
import java.util.concurrent.CompletableFuture
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class SeekStepImportTest {
    private fun plan(win: String = "15", tv: String = win) =
        """{"dryRun":true,"windows":{"seek-step-v1":$win,"subtitle-v1":4},"android-tv":{"native_seek_step_v1":$tv,"native_subtitle_v1":4,"native_buffer_mib_v1":512},"skipped":{"otherConfigFields":0,"otherPlaybackFields":1}}"""

    private fun decode(value: String) = SeekStepPlan.decode(value.toByteArray())

    @Test fun acceptsOnlyMatchingCanonicalSeekNumbersAndValidKnownIgnoredFields() {
        for (n in listOf(5, 10, 15, 30)) assertEquals(n, decode(plan(n.toString())))
        assertEquals(15, decode("""{"skipped":{"otherPlaybackFields":0,"otherConfigFields":2147483647},"windows":{"seek-step-v1":15},"dryRun":true,"android-tv":{"native_seek_step_v1":15}}"""))
        for (bad in listOf("15.0", "15e0", "015", "+15", "-0", "-15", "\"15\"", "null", "true", "0", "31", "4294967311")) {
            assertNull(bad, decode(plan(bad)))
            assertNull(bad, decode(plan("15", bad)))
        }
        assertNull(decode(plan("10", "15")))
        assertNull(decode(plan().replace("\"native_seek_step_v1\":15,", "")))
        assertNull(decode(plan().replace("\"seek-step-v1\":15,", "")))
        for (bad in listOf(
            plan().replace("\"subtitle-v1\":4", "\"subtitle-v1\":false"),
            plan().replace("\"native_subtitle_v1\":4", "\"native_subtitle_v1\":3"),
            plan().replace(",\"native_subtitle_v1\":4", ""),
            plan().replace("512", "512.0"),
            plan().replace("512", "256000"),
            plan().replace("\"otherConfigFields\":0", "\"otherConfigFields\":-0"),
            plan().replace("\"otherConfigFields\":0", "\"otherConfigFields\":2147483648"),
        )) assertNull(bad, decode(bad))
    }

    @Test fun rejectsUnknownSchemaDuplicateEscapesAndOversizeWithoutGoodPrefixParsing() {
        val valid = plan()
        for (bad in listOf(
            """{"version":1,"playback":{"seekStepSeconds":15}}""", "[]", "null", "{}",
            valid + "{}", valid.replace("true", "false"), valid.replace("\"dryRun\"", "\"scope\""),
            valid.replace("\"dryRun\":true,", ""), valid.replace("\"skipped\":", "\"other\":"),
            valid.replace("\"dryRun\":true,", "\"dryRun\":true,\"dryRun\":true,"),
            valid.replace("\"seek-step-v1\":15", "\"seek-step-v1\":15,\"seek-step-v1\":15"),
            valid.replace("\"native_seek_step_v1\":15", "\"native_seek_step_v1\":15,\"native_seek_step_v" + "\\" + "u0031\":15"),
            valid.replace("\"native_buffer_mib_v1\":512", "\"theme\":512"),
            valid.replace("\"otherPlaybackFields\":1", "\"excess\":1"),
            valid.replace("\"otherPlaybackFields\":1", "\"otherPlaybackFields\":1,\"extra\":1"),
            valid.replace("\"android-tv\"","\"Android-TV\""),
        )) assertNull(bad, decode(bad))
        assertNull(SeekStepPlan.decode(valid.toByteArray() + byteArrayOf(0xff.toByte())))
        assertEquals(15, decode(valid.padEnd(SeekStepPlan.MAX_BYTES)))
        assertNull(decode(valid.padEnd(SeekStepPlan.MAX_BYTES + 1)))
    }

    private fun <T> await(queue: ((T) -> Unit) -> Unit): T =
        CompletableFuture<T>().also { result -> queue { result.complete(it) } }.get(6, TimeUnit.SECONDS)

    private fun before(directory: File, seconds: Int): SeekImportAttempt? =
        await { PlaybackSetting.previewSeekImport(directory, seconds, it) }

    private fun linuxRename(temp: File, target: File) {
        Files.move(temp.toPath(), target.toPath(), StandardCopyOption.ATOMIC_MOVE, StandardCopyOption.REPLACE_EXISTING)
    }

    private fun apply(
        directory: File, attempt: SeekImportAttempt, rename: (File, File) -> Unit = ::linuxRename,
    ): SeekImportResult = await { PlaybackSetting.confirmSeekImport(directory, attempt, rename, it) }

    private fun temp(action: (File) -> Unit) {
        val path = Files.createTempDirectory("viora-seek-plan-test").toFile()
        try { action(path) } finally { path.deleteRecursively() }
    }

    @Test fun atomicConfirmChangesOnlySeekAndReReadsTheNewValue() = temp { directory ->
        val untouched = mapOf("native_subtitle_v1" to "3\n", "native_buffer_mib_v1" to "512\n", "flutter-preferences" to "<synthetic>")
        untouched.forEach { (name, value) -> File(directory, name).writeText(value) }
        val expected = before(directory, 30)!!
        assertEquals(10, expected.before.seconds)
        assertNull(expected.before.raw)
        assertTrue(expected.confirm())
        assertEquals(SeekImportResult.SAVED, apply(directory, expected))
        val seek = File(directory, "native_seek_step_v1")
        assertEquals("30\n", seek.readText())
        assertEquals(30, PlaybackSetting.SEEK_SECONDS.read(directory).value)
        assertEquals(SeekImportResult.CANCELLED, apply(directory, expected))
        val unchanged = before(directory, 30)!!
        assertTrue(unchanged.confirm())
        assertEquals(SeekImportResult.UNCHANGED, apply(directory, unchanged) { _, _ -> error("unchanged must not rename") })
        untouched.forEach { (name, value) -> assertEquals(value, File(directory, name).readText()) }
        assertEquals(untouched.keys + seek.name, directory.list()!!.toSet())
    }

    @Test fun cancelledPreviewAndQueuedConfirmationNeverPublish() = temp { directory ->
        val neverConfirmed = before(directory, 15)!!
        neverConfirmed.cancel()
        assertFalse(neverConfirmed.confirm())
        assertEquals(SeekImportResult.CANCELLED, apply(directory, neverConfirmed))
        val pending = before(directory, 5)!!
        assertTrue(pending.confirm())
        val started = CountDownLatch(1)
        val release = CountDownLatch(1)
        val result = CompletableFuture<SeekImportResult>()
        try {
            PlaybackSetting.previewSeekImport(directory, 15) {
                started.countDown()
                check(release.await(5, TimeUnit.SECONDS))
            }
            assertTrue(started.await(5, TimeUnit.SECONDS))
            PlaybackSetting.confirmSeekImport(directory, pending, { _, _ -> error("cancelled must not publish") }) {
                result.complete(it)
            }
            pending.cancel()
        } finally {
            release.countDown()
        }
        assertEquals(SeekImportResult.CANCELLED, result.get(6, TimeUnit.SECONDS))
        assertTrue(directory.list()!!.isEmpty())
    }

    @Test fun oldPreviewCannotOverwriteABAChangeMaterializedDefaultOrCorruption() = temp { directory ->
        val seek = File(directory, "native_seek_step_v1")
        val absent = before(directory, 15)!!
        seek.writeText("10\n")
        assertTrue(absent.confirm())
        assertEquals(SeekImportResult.STALE, apply(directory, absent))
        val stale = before(directory, 15)!!
        val oldModified = seek.lastModified()
        for (value in listOf(30, 10)) {
            val following = before(directory, value)!!
            assertTrue(following.confirm())
            assertEquals(SeekImportResult.SAVED, apply(directory, following))
        }
        assertTrue(seek.setLastModified(oldModified))
        assertEquals("10\n", seek.readText())
        assertTrue(stale.confirm())
        assertEquals(SeekImportResult.STALE, apply(directory, stale))
        val expired = before(directory, 5)!!
        seek.writeText("15-invalid-prefix")
        assertNull(before(directory, 30))
        assertTrue(expired.confirm())
        assertEquals(SeekImportResult.UNREADABLE, apply(directory, expired))
        assertEquals("15-invalid-prefix", seek.readText())
        assertEquals(listOf(seek.name), directory.list()!!.toList())
    }

    @Test fun atomicWriterMustReallyPublishAndRereadBeforeReportingSuccess() = temp { directory ->
        val ready = before(directory, 15)!!
        assertTrue(ready.confirm())
        // Model a false-positive publisher that reports no exception but did
        // not perform the rename. The real writer must not claim success.
        assertEquals(SeekImportResult.FAILED, apply(directory, ready) { _, _ -> })
        assertTrue(directory.list()!!.isEmpty())
    }
}
