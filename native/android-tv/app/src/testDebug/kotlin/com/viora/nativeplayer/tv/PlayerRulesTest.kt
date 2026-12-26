package com.viora.nativeplayer.tv

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test
import uniffi.viora_engine.ItemKind
import uniffi.viora_engine.MediaItem
import uniffi.viora_engine.MediaSource
import uniffi.viora_engine.MediaStream
import uniffi.viora_engine.SegmentType
import uniffi.viora_engine.ServerKind
import uniffi.viora_engine.SkipSegment
import uniffi.viora_engine.StreamKind
import uniffi.viora_engine.UserData
import uniffi.viora_engine.VideoRange

/** The stable app's rules around the player, without an engine or a screen. */
class PlayerRulesTest {
    private fun item(kind: ItemKind, season: Int? = null, number: Int? = null, positionMs: Long = 0, played: Boolean = false, id: String = "$season-$number") =
        MediaItem(id, "第 $number 集", null, kind, null, emptyList(), null, null, null, null, null, null, null, null, null, null,
            UserData(positionMs, played, false, null), null, "剧名", null, season, number, null)

    private fun version(server: String, width: Int, bitrate: Long = 0, item: MediaItem = item(ItemKind.MOVIE)) =
        PlayerSource(server, server, ServerKind.JELLYFIN, item, MediaSource("$server$width", item.id, "mkv", null, null, bitrate, null, false, null,
            listOf(MediaStream(0, null, StreamKind.VIDEO, "hevc", null, null, true, false, width, width * 9 / 16, null, null, null, VideoRange.SDR, null))))

    @Test
    fun episodesGoOnInSeasonOrderAndSpecialsStayAmongThemselves() {
        val all = listOf(item(ItemKind.EPISODE, 0, 1), item(ItemKind.EPISODE, 2, 1), item(ItemKind.EPISODE, 1, 2), item(ItemKind.EPISODE, 1, 1))
        assertEquals("2-1", PlayerRules.neighbour(all, "1-2", 1)?.id)
        assertEquals("1-1", PlayerRules.neighbour(all, "1-2", -1)?.id)
        assertNull(PlayerRules.neighbour(all, "2-1", 1))
        assertNull(PlayerRules.neighbour(all, "0-1", 1))
        assertEquals(listOf(1, 2, 0), PlayerRules.seasons(all))
        assertEquals("剧名 第 2 季 第 1 集", PlayerRules.title(all[1]))
    }

    @Test
    fun versionsAreRankedAsTheSettingSays() {
        val all = listOf(version("a", 1920, 8_000_000), version("b", 3840, 40_000_000), version("a", 3840, 20_000_000))
        fun ids(order: SourceOrder, home: String? = null, pinned: String? = null, late: Map<String, Int> = emptyMap(), remembered: String? = null) =
            PlayerRules.rank(all, home, order, pinned, remembered) { late[it] }.map { it.source.id }
        assertEquals(listOf("b3840", "a3840", "a1920"), ids(SourceOrder.QUALITY))
        assertEquals(listOf("a3840", "a1920", "b3840"), ids(SourceOrder.QUALITY, home = "a"))
        assertEquals("b3840", ids(SourceOrder.SPEED, late = mapOf("a" to 900, "b" to 20)).first())
        assertEquals("a3840", ids(SourceOrder.SERVER, pinned = "a").first())
        assertEquals("a3840", ids(SourceOrder.SERVER, pinned = "b", remembered = "a").first())
    }

    @Test
    fun skippingFollowsTheModes() {
        val intro = SkipSegment(SegmentType.INTRO, 10_000, 90_000, "server", 1.0)
        val credits = SkipSegment(SegmentType.CREDITS, 1_000_000, 1_200_000, "server", 1.0)
        val modes = SkipModes(SkipMode.AUTO, SkipMode.BUTTON, SkipMode.AUTO, firstEpisodeException = true)
        fun at(ms: Long, episode: Int, next: Boolean = true, length: Long = 1_200_000) =
            PlayerRules.skip(listOf(intro, credits), ms, length, item(ItemKind.EPISODE, 1, episode), next, modes) { false }
        assertEquals(true, at(20_000, 2)?.automatic)
        assertEquals("the first 片头 only gets a button", false, at(20_000, 1)?.automatic)
        assertNull(at(95_000, 2))
        assertEquals(true, at(1_100_000, 2)?.nextEpisode)
        assertEquals("a scene after the credits is not lost", false, at(1_100_000, 2, length = 1_260_000)?.nextEpisode)
        assertEquals(false, at(1_100_000, 2, next = false)?.nextEpisode)
        // A mark by hand replaces what the sources said.
        val merged = ManualMark(introEndMs = 45_000).over(listOf(intro, credits), 1_200_000)
        assertEquals(listOf(0L to 45_000L, 1_000_000L to 1_200_000L), merged.map { it.startMs to it.endMs })
    }

    @Test
    fun theDefaultSubtitleIsFound() {
        val tracks = listOf(SubtitlePick.Track(0, "English", "eng", false), SubtitlePick.Track(1, "繁體中文", "chi", false), SubtitlePick.Track(2, "简体中文", "chi", true))
        assertEquals(2, SubtitlePick.pick(tracks, SubtitleDefault.ZH_HANS))
        assertEquals(1, SubtitlePick.pick(tracks, SubtitleDefault.ZH_HANT))
        assertEquals(0, SubtitlePick.pick(tracks, SubtitleDefault.EN))
        assertNull(SubtitlePick.pick(tracks.take(1), SubtitleDefault.ZH_HANT))
    }

    @Test
    fun theWordsOfThePlayer() {
        assertEquals("1:02:03", PlayerRules.clock(3_723_000))
        assertEquals("已缓冲 1 分 5 秒", PlayerRules.downloadStatus(0.0, 65_000))
        assertEquals("0 KB/s", PlayerRules.downloadStatus(0.0, 1_000))
        assertEquals("推后 1.5 秒", PlayerRules.shift(1_500))
        assertEquals("声音提前 100 毫秒", PlayerRules.audioDelay(-100))
        assertEquals("上移 10%", PlayerRules.subtitleLift(90))
        assertEquals("a held key speeds up", listOf(6_000L, 24_000L, 60_000L), listOf(500L, 2_000L, 5_000L).map { PlayerRules.holdMs(it, 100) })
    }
}
