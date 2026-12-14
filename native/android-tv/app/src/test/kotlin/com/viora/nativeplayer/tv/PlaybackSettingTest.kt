package com.viora.nativeplayer.tv

import java.io.File
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder

class PlaybackSettingTest {
    @get:Rule val folder = TemporaryFolder()

    @Test fun savedChoiceRemainsSeparateFromTheHeapClampedMedia3Target() {
        RustCore.checkAbi()
        val mib = 1L shl 20
        val settings = folder.root
        val file = File(settings, "native_buffer_mib_v1")
        assertEquals(PlaybackSetting.Choice(256, true), PlaybackSetting.BUFFER_MIB.read(settings))
        file.writeText("2048\n")
        val saved = PlaybackSetting.BUFFER_MIB.read(settings)
        assertEquals(PlaybackSetting.Choice(2048, true), saved)
        assertEquals(96 shl 20, RustCore.playbackBufferBytes(saved.value, 512 * mib, 2560 * mib, false, true))
        assertEquals(128 shl 20, RustCore.playbackBufferBytes(saved.value, 512 * mib, 2560 * mib + 1, false, true))
        assertEquals(96 shl 20, RustCore.playbackBufferBytes(saved.value, 512 * mib, 0, true, false))
        assertEquals(214_748_364, RustCore.playbackBufferBytes(saved.value, 512 * mib, 0, false, false))
        assertEquals(Int.MAX_VALUE, RustCore.playbackBufferBytes(saved.value, Long.MAX_VALUE, 0, false, true))
        assertEquals(-1, RustCore.playbackBufferBytes(257, 512 * mib, 0, false, true))
        assertEquals("2048\n", file.readText())
    }

    @Test fun invalidBufferIsNotASilentResetAndCannotInvalidateTheExistingSeekStep() {
        val settings = folder.root
        val file = File(settings, "native_buffer_mib_v1")
        File(settings, "native_seek_step_v1").writeText("15\n")
        for (bad in listOf("", "512\n1", "512\n\n", "-1", "257", "+64", "6".repeat(100_000))) {
            file.writeText(bad)
            assertEquals(PlaybackSetting.Choice(256, false), PlaybackSetting.BUFFER_MIB.read(settings))
            assertEquals(PlaybackSetting.Choice(15, true), PlaybackSetting.SEEK_SECONDS.read(settings))
            assertEquals(bad, file.readText())
        }
    }

    @Test fun failedSaveReportsFailureAndSubsequentPlayerLoadSeesOldValues() {
        val settings = folder.root
        File(settings, "native_buffer_mib_v1").writeText("64\n")
        val finished = CountDownLatch(1)
        var saved: Boolean? = null
        var loaded: PlaybackSetting.Choice? = null
        PlaybackSetting.BUFFER_MIB.save(File(settings, "missing-directory"), 2048) { saved = it }
        PlaybackSetting.load(settings) {
            loaded = it.getValue(PlaybackSetting.BUFFER_MIB)
            finished.countDown()
        }
        assertTrue(finished.await(5, TimeUnit.SECONDS))
        assertEquals(false, saved)
        assertEquals(PlaybackSetting.Choice(64, true), loaded)
    }
}
