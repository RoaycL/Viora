package com.viora.nativeplayer.tv

import java.io.File
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder

class SubtitlePreferenceTest {
    @get:Rule val folder = TemporaryFolder()

    @Test fun onlyCanonicalPreferenceIsReadAndOtherSettingsSurviveCorruption() {
        val directory = folder.root
        val subtitle = PlaybackSetting.SUBTITLE
        val file = File(directory, "native_subtitle_v1")
        File(directory, "native_seek_step_v1").writeText("15\n")
        assertEquals(PlaybackSetting.Choice(0, true), subtitle.read(directory))
        for (id in 0..4) {
            file.writeText("$id\n")
            assertEquals(PlaybackSetting.Choice(id, true), subtitle.read(directory))
        }
        for (invalid in listOf("01", "5", "-1", "4\n0", "off", "3\n\n", "0".repeat(10_000))) {
            file.writeText(invalid)
            assertEquals(PlaybackSetting.Choice(0, false), subtitle.read(directory))
            assertEquals(15, PlaybackSetting.SEEK_SECONDS.read(directory).value)
            assertEquals(invalid, file.readText())
        }
    }

    @Test fun wireKeepsEmbeddedFlagLanguageAndExactUtf8ByteCounts() {
        val rows = listOf(SubtitleRow("zh", "繁", true), SubtitleRow(null, null, false))
        assertArrayEquals(byteArrayOf(2,0, 1, 2,0, 'z'.code.toByte(), 'h'.code.toByte(), 3,0) +
            "繁".toByteArray() + byteArrayOf(0, 0,0, 0,0), subtitlePacket(rows))
    }

    @Test fun excessiveOrInvalidTitlesCannotBiasTheSelectionByTruncation() {
        val empty = SubtitleRow(null, null, false)
        assertNull(subtitlePacket(List(129) { empty }))
        assertNull(subtitlePacket(listOf(empty, SubtitleRow("en", "简".repeat(86), false))))
        assertNull(subtitlePacket(listOf(SubtitleRow(null, "\uD800", true))))
        assertNull(subtitlePacket(List(128) { SubtitleRow("a".repeat(256), "b".repeat(256), false) }))
    }
}
