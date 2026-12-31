package com.viora.nativeplayer.tv

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test
import uniffi.viora_engine.DownloadSelection
import uniffi.viora_engine.DownloadState
import uniffi.viora_engine.ItemKind
import uniffi.viora_engine.MediaItem
import uniffi.viora_engine.MediaSource
import uniffi.viora_engine.MediaStream
import uniffi.viora_engine.SegmentType
import uniffi.viora_engine.ServerItem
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
            listOf(MediaStream(0, null, StreamKind.VIDEO, "hevc", null, null, true, false, width, width * 9 / 16, null, null, null, VideoRange.SDR, null))), "scope-$server")

    @Test
    fun queuedActionsSurviveTheStartOfADownloadButCannotDeleteACompletedFile() {
        with(DownloadState.QUEUED) {
            assertEquals(true, allowsAction(DownloadState.DOWNLOADING, remove = false))
            assertEquals(true, allowsAction(DownloadState.DOWNLOADING, remove = true))
            assertEquals(false, allowsAction(DownloadState.PAUSED, remove = false))
            assertEquals(true, allowsAction(DownloadState.PAUSED, remove = true))
            assertEquals(false, allowsAction(DownloadState.DONE, remove = false))
            assertEquals(false, allowsAction(DownloadState.DONE, remove = true))
        }
        assertEquals(true, DownloadState.FAILED.allowsAction(DownloadState.PAUSED, remove = false))
        assertEquals(false, DownloadState.DONE.allowsAction(DownloadState.QUEUED, remove = true))
    }

    @Test
    fun downloadChoicesNeverUseOneTrackTwiceAndNothingChosenMeansTheVideoAlone() {
        val source = version("one", 1920).source
        val video = source.streams.single()
        val file = video.copy(kind = StreamKind.SUBTITLE, codec = "srt", title = "简体中文", isExternal = true)
        val choices = DownloadChoices(source.copy(streams = listOf(video, file.copy(isExternal = false), file, file.copy(title = "English"))), comments = true)
        assertEquals(listOf(2u to "简体中文 · srt", 3u to "English · srt"), choices.tracks)
        assertNull(choices.selection())
        choices.chooseMain(2u)
        choices.chooseSecond(3u)
        choices.danmaku = true
        assertEquals(DownloadSelection(2u, 3u, true), choices.selection())
        choices.chooseSecond(2u)
        assertEquals(DownloadSelection(null, 2u, true), choices.selection())
        choices.chooseMain(2u)
        assertEquals(DownloadSelection(2u, null, true), choices.selection())
        assertEquals(true, DownloadChoices(source, comments = false).empty)
    }

    @Test
    fun episodeCallbacksCannotFollowAnItemIdToAnotherServerOrAccount() {
        val first = version("one", 1920, item = item(ItemKind.EPISODE, 1, 1))
        assertEquals(true, first.sameItem(version("one", 3840, item = first.item)))
        assertEquals(false, first.sameItem(version("two", 1920, item = first.item)))
        assertEquals(false, first.sameItem(first.copy(accountScope = "another")))
        assertEquals(false, first.sameItem(first.copy(item = item(ItemKind.EPISODE, 1, 2))))
    }

    @Test
    fun sameServerCopiesOpenTheSelectedMovieOrParentSeriesEvenWhenSourceIdsRepeat() {
        val first = version("b", 1920, item = item(ItemKind.MOVIE, id = "1"))
        val selected = version("b", 1920, item = item(ItemKind.MOVIE, id = "2"))
        val copies = listOf(ServerItem("a", selected.item), ServerItem("b", first.item), ServerItem("b", selected.item))
        assertEquals(first.source.id, selected.source.id)
        assertEquals(false, selected.sameVersion(first))
        assertEquals(false, selected.sameVersion(selected.copy(accountScope = "other")))
        assertEquals(copies.last(), selected.libraryCopy(copies))
        val shows = copies.map { it.copy(item = it.item.copy(kind = ItemKind.SERIES)) }
        val episode = selected.copy(item = item(ItemKind.EPISODE, 1, 1).copy(seriesId = "2"))
        assertEquals(shows.last(), episode.libraryCopy(shows))
        assertNull(episode.libraryCopy(shows.take(1)))
    }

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
    fun episodeRetryNamesOnlyTheNumberAndAnyChangeOfSeason() {
        val current = item(ItemKind.EPISODE, 1, 1)
        assertEquals("第 2 集", PlayerRules.episodeShort(item(ItemKind.EPISODE, 1, 2).copy(name = "开端"), current))
        assertEquals("第 2 季 第 1 集", PlayerRules.episodeShort(item(ItemKind.EPISODE, 2, 1), current))
        assertEquals("特别篇 第 1 集", PlayerRules.episodeShort(item(ItemKind.EPISODE, 0, 1), current))
        assertEquals("第 1 集", PlayerRules.episodeShort(item(ItemKind.EPISODE, 2, 1), null))
        assertEquals("下一集", PlayerRules.episodeShort(item(ItemKind.EPISODE, 2), current))
    }

    @Test
    fun missingSeriesNamesCannotEraseUnrelatedContinueWatchingCards() {
        val a = item(ItemKind.EPISODE, 1, 1).copy(seriesName = null, seriesId = "same")
        val b = a.copy(id = "second", seriesName = "", seriesId = null)
        val cards = listOf(ServerItem("a", a), ServerItem("a", a.copy(id = "next")), ServerItem("b", a),
            ServerItem("b", b), ServerItem("b", b.copy(id = "third")))
        assertEquals(listOf(cards[0], cards[2], cards[3], cards[4]), PlayerRules.oncePerTitle(cards))
        val earlier = item(ItemKind.EPISODE, 1, 10_002, positionMs = 5_000)
        val later = item(ItemKind.EPISODE, 2, 1, positionMs = 2_000)
        assertEquals(later, PlayerRules.startEpisode(listOf(earlier, later)))
    }

    @Test
    fun releaseSortUsesGregorianYearsAndPutsInvalidYearsLast() {
        val movie = item(ItemKind.MOVIE)
        for (year in listOf(1, 1900, 1901, 1970, 2000, 2001, 2101, 9999)) {
            val first = java.time.LocalDate.of(year, 1, 1).toEpochDay() * 86_400_000L
            assertEquals(first, PlayerRules.released(movie.copy(year = year)))
        }
        assertEquals(Long.MIN_VALUE, PlayerRules.released(movie.copy(year = Int.MAX_VALUE)))
        assertEquals(42L, PlayerRules.released(movie.copy(year = 0, premiereMs = 42L)))
    }

    @Test
    fun aLongUnseasonedSeriesCannotHideTheNextContinueWatchingTitle() {
        val episodes = (1..40).map { item(ItemKind.EPISODE, null, it, played = it == 39) }
        val cards = episodes.map { ServerItem("a", it) }
        val first = ServerItem("b", item(ItemKind.MOVIE, id = "first").copy(name = ""))
        val second = ServerItem("b", first.item.copy(id = "second"))
        assertEquals(listOf(cards.first(), first, second), PlayerRules.oncePerTitle(cards + first + second, 3))
        assertEquals(40, PlayerRules.startEpisode(episodes)?.episodeNumber)
        assertEquals(1, PlayerRules.seasonList(emptyList(), episodes).single().first)
        assertEquals(40, PlayerRules.seasonEpisodes(emptyList(), episodes, 1).size)
    }

    @Test
    fun continuingAfterACompletedEpisodeSkipsCopiesAndDoesNotDependOnServerSpecificIds() {
        val first = item(ItemKind.EPISODE, 1, 1, played = true, id = "shared-id")
        val same = item(ItemKind.EPISODE, 1, 1, id = "different-id")
        val next = item(ItemKind.EPISODE, 1, 2, id = "shared-id")
        val last = item(ItemKind.EPISODE, 1, 3, played = true)
        assertEquals(next, PlayerRules.startEpisode(listOf(first, same, next)))
        assertEquals(last, PlayerRules.startEpisode(listOf(next, first, last, same)))
        assertEquals(first, PlayerRules.startEpisode(listOf(first, same)))
    }

    @Test
    fun latencyBandsDoNotDependOnServerCompletionOrder() {
        // native/fixtures/playback-contract-v1.json: B beats A and C beats B on quality,
        // yet C is 160 ms behind A. All six delivery orders must select the same source.
        val versions = listOf(version("A", 1280), version("B", 1920), version("C", 3840))
        val delays = mapOf("A" to 30, "B" to 110, "C" to 190)
        for (first in versions) for (second in versions - first) {
            val input = listOf(first, second) + (versions - first - second)
            fun rank(order: SourceOrder, pinned: String? = null, remembered: String? = null) =
                PlayerRules.rank(input, null, order, pinned, remembered, delays::get).joinToString("") { it.serverId }
            assertEquals("BAC", rank(SourceOrder.SPEED))
            assertEquals("CBA", rank(SourceOrder.QUALITY))
            assertEquals("ABC", rank(SourceOrder.SERVER, "A", "B"))
        }
    }

    @Test
    fun missingAndInvalidMeasurementsNeverBeatAKnownDelayOrMergeDifferentAccounts() {
        val a = version("a", 1280)
        val b = version("b", 3840)
        val c = version("c", 3840)
        val other = a.copy(accountScope = "scope-b")
        val measured = mapOf("a" to Int.MAX_VALUE, "c" to -1)
        assertEquals(listOf(a, other, b, c), PlayerRules.rank(
            listOf(c, other, b, a, a), null, SourceOrder.SPEED, latency = measured::get))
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
        assertEquals("b3840", ids(SourceOrder.SERVER, pinned = "b", remembered = "a").first())
    }

    @Test
    fun missingEpisodesUsePeerAccountsButGapsAndSpecialsNeverAutoplay() {
        val first = item(ItemKind.EPISODE, 1, 1, id = "shared").copy(seriesId = "parent-a")
        val now = version("a", 1920, item = first)
        val second = EpisodeRef("b", "scope-b", first.copy(episodeNumber = 2, seriesId = "parent-b"))
        val third = EpisodeRef("a", "scope-a", first.copy(id = "3", episodeNumber = 3))
        val special = third.copy(item = third.item.copy(id = "special", seasonNumber = 0))
        val slots = episodeSlots(now, listOf(special, third, second))
        val next = slots.neighbour(now, 1)!!
        assertEquals(second, next.primary)
        assertEquals(true, next.follows(first))
        assertEquals(false, next.contains(now))
        assertEquals(false, next.contains(version("b", 1920, item = second.item).copy(accountScope = "replaced")))
        assertEquals(false, episodeSlots(now, listOf(third)).neighbour(now, 1)!!.follows(first))
        assertNull(slots.neighbour(now.copy(item = third.item), 1))
        assertEquals(2, PlayerRules.oncePerTitle(listOf(ServerItem("a", first),
            ServerItem("a", first.copy(id = "remake", seriesId = "remake")))).size)
    }

    @Test
    fun ownEpisodeWinsOverAContradictingCopyOnAnotherServer() {
        val first = item(ItemKind.EPISODE, 1, 1, id = "a1").copy(seriesId = "parent-a", tmdbId = "1")
        val now = version("a", 1920, item = first)
        val second = EpisodeRef("a", now.accountScope, first.copy(id = "a2", episodeNumber = 2, tmdbId = "2"))
        val peer = EpisodeRef("b", "scope-b", second.item.copy(id = "b2", seriesId = "parent-b", tmdbId = "99"))
        val slots = episodeSlots(now, listOf(second, peer))
        val next = slots.neighbour(now, 1)!!
        assertEquals(second, next.primary)
        assertEquals(false, next.ambiguous)
        assertEquals(true, next.follows(first))
        assertEquals(1, slots.count { it.item.episodeNumber == 2 })
    }

    @Test
    fun onlyACompleteListCanEstablishTheEndOfASeason() {
        val first = item(ItemKind.EPISODE, 1, 1).copy(seriesId = "parent")
        val now = version("a", 1920, item = first)
        val own = EpisodeRef("a", now.accountScope, first)
        val peer = EpisodeRef("b", "scope-b", item(ItemKind.EPISODE, 2, 1).copy(seriesId = "translated"))
        fun canAdvance(entries: List<EpisodeRef>, complete: Boolean) =
            episodeSlots(now, entries, complete).neighbour(now, 1)!!.follows(first)
        assertEquals(false, canAdvance(listOf(peer), complete = false))
        assertEquals(false, canAdvance(listOf(peer), complete = true))
        assertEquals(false, canAdvance(listOf(own, peer), complete = false))
        assertEquals(true, canAdvance(listOf(own, peer), complete = true))
        val consecutive = peer.copy(item = peer.item.copy(seasonNumber = 1, episodeNumber = 2))
        assertEquals(true, canAdvance(listOf(consecutive), complete = false))
    }

    @Test
    fun missingMetadataOrContradictoryIdsAtEitherEndBlockAutoplay() {
        val first = item(ItemKind.EPISODE, 1, 8).copy(tmdbId = "101")
        val now = version("a", 1920, item = first)
        val own = EpisodeRef("a", now.accountScope, first)
        val other = EpisodeRef("b", "scope-b", first.copy(tmdbId = "201"))
        val unknown = other.copy(server = "c", item = first.copy(tmdbId = null))
        val next = other.copy(item = first.copy(id = "9", episodeNumber = 9, tmdbId = "209"))
        val season = other.copy(item = item(ItemKind.EPISODE, 2, 1))
        for (rows in listOf(listOf(own, unknown, other, next), listOf(next, other, unknown, own))) {
            val queue = episodeSlots(now, rows)
            val target = queue.neighbour(now, 1)!!
            assertEquals(next, target.primary)
            assertEquals(false, target.follows(first))
            assertEquals(listOf(own, next), queue.flatMap { it.copies })
        }
        val conflict = next.copy(server = "c", item = next.item.copy(tmdbId = "309"))
        assertEquals(false, episodeSlots(now, listOf(own, next, conflict)).neighbour(now, 1)!!.follows(first))
        val missing = now.copy(item = first.copy(seasonNumber = null))
        val entries = listOf(own.copy(item = missing.item), season)
        assertEquals(false, episodeSlots(missing, entries).neighbour(missing, 1)!!.follows(missing.item))
        val unnumbered = other.copy(item = first.copy(id = "extra", episodeNumber = null))
        assertEquals(false, episodeSlots(now, listOf(own, unnumbered, season)).neighbour(now, 1)!!.follows(first))
    }

    @Test
    fun theCurrentFileKeepsIdEvidenceFromBothPlaybackAndTheEpisodeList() {
        val sparse = item(ItemKind.EPISODE, 1, 1)
        val now = version("a", 1920, item = sparse)
        val own = EpisodeRef("a", now.accountScope, sparse.copy(tmdbId = "101"))
        val peer = EpisodeRef("b", "scope-b", sparse.copy(tmdbId = "201"))
        val bridge = EpisodeRef("c", "scope-c", sparse)
        val next = peer.copy(item = item(ItemKind.EPISODE, 1, 2))
        for (input in listOf(listOf(own, bridge, peer, next), listOf(next, peer, bridge, own))) {
            val queue = episodeSlots(now, input)
            assertEquals(false, queue.neighbour(now, 1)!!.follows(now.item))
            assertEquals(2, queue.size)
            assertEquals(1, queue.count { it.contains(now) })
            assertEquals(false, queue.any { it.primary == peer })
        }
        val changed = now.copy(item = sparse.copy(tmdbId = "201"))
        val listing = listOf(own, next)
        assertEquals(false, episodeSlots(changed, listing).neighbour(changed, 1)!!.follows(changed.item))
        assertEquals(true, episodeSlots(now, listing).neighbour(now, 1)!!.follows(now.item))
    }

    @Test
    fun chineseLanguageEvidenceIsIndependentOfRegionAndBilingualLabels() {
        val uk = SubtitlePick.Track(9, "English [en-GB]", "en_GB", false)
        val plain = SubtitlePick.Track(21, null, "zh", false)
        val simplified = SubtitlePick.Track(30, null, "zh-Hans", true)
        assertEquals(21, SubtitlePick.pick(listOf(uk, plain), SubtitleDefault.ZH_HANS))
        assertEquals(30, SubtitlePick.pick(listOf(plain, simplified), SubtitleDefault.ZH_HANS))
        assertEquals(9, SubtitlePick.pick(listOf(plain, uk), SubtitleDefault.EN))
        assertNull(SubtitlePick.pick(listOf(uk), SubtitleDefault.ZH_HANS))

        fun cut(id: String, label: String, lang: String, rate: Long, width: Int = 1920): PlayerSource {
            val version = version("a", width, rate)
            val video = version.source.streams.single()
            val sub = video.copy(kind = StreamKind.SUBTITLE, title = label, language = lang)
            return version.copy(source = version.source.copy(id = id, streams = listOf(video, sub)))
        }
        val es = cut("es", "English/Spanish Bilingual", "es", 9_000_000)
        val cn = cut("cn", "简体中文", "zh", 4_000_000)
        val dual = cut("dual", "中英双语", "zh", 3_000_000, 1280)
        assertEquals(cn, PlayerRules.rank(listOf(es, cn), null, SourceOrder.SUBTITLE).first())
        assertEquals(true, PlayerRules.preferredSubtitle(es.source, bilingual = true))
        for (input in listOf(listOf(cn, dual), listOf(dual, cn))) {
            val panel = PlayerRules.rank(input, null, SourceOrder.BILINGUAL)
            assertEquals(dual, panel.first())
            assertEquals(dual, PlayerRules.episodeVersion(panel, cn.source, SourceOrder.BILINGUAL))
        }
    }

    @Test
    fun refreshedSubtitleListKeepsLocalFilesAndRebindsServerTracksToNewUrls() {
        val primary = EngineBrowser.Subtitle("https://old/1", "text/vtt", "zh", "中文", true, 1)
        val second = primary.copy(url = "https://old/2", streamIndex = 2)
        val local = EngineBrowser.Subtitle("file:/cache/downloaded.srt", "application/x-subrip", "en", "English", false)
        val vanished = primary.copy(url = "https://old/3", streamIndex = 3)
        val fresh = listOf(second.copy(url = "https://new/2"), primary.copy(url = "https://new/1"))
        val list = reopenSubtitles(listOf(primary, second, local, vanished), fresh)
        assertEquals(listOf(fresh[1], fresh[0], local), list)
        assertEquals(listOf(local), reopenSubtitles(list, emptyList()))
    }

    @Test
    fun explicitVersionPreferencesUseMetadataBeforeResolution() {
        val large = version("a", 3840, 10_000_000)
        val small = version("b", 1920, 20_000_000)
        val video = small.source.streams.single().copy(range = VideoRange.HDR10)
        val preferred = small.copy(source = small.source.copy(streams = listOf(
            video, video.copy(kind = StreamKind.SUBTITLE, title = "中英双语"),
        )))
        for (order in listOf(SourceOrder.HDR, SourceOrder.BITRATE, SourceOrder.SUBTITLE, SourceOrder.BILINGUAL)) {
            assertEquals(preferred, PlayerRules.rank(listOf(large, preferred), "a", order).first())
        }
    }

    @Test
    fun skippingFollowsTheModes() {
        val intro = SkipSegment(SegmentType.INTRO, 10_000, 90_000, "server", 1.0)
        val credits = SkipSegment(SegmentType.CREDITS, 1_000_000, 1_200_000, "server", 1.0)
        val modes = SkipModes(SkipMode.AUTO, SkipMode.BUTTON, SkipMode.AUTO, firstEpisodeException = true)
        fun at(ms: Long, episode: Int, next: Boolean = true, length: Long = 1_200_000) =
            modes.session(item(ItemKind.EPISODE, 1, episode)).use {
                it.setSegments(listOf(intro, credits))
                it.poll(ms, length, true, 0, next).action
            }
        assertEquals(true, at(20_000, 2)?.automatic)
        assertEquals("the first 片头 only gets a button", false, at(20_000, 1)?.automatic)
        assertNull(at(95_000, 2))
        assertEquals(true, at(1_100_000, 2)?.nextEpisode)
        assertEquals("a scene after the credits is not lost", false, at(1_100_000, 2, length = 1_260_000)?.nextEpisode)
        assertEquals(false, at(1_100_000, 2, next = false)?.nextEpisode)
        // A mark by hand replaces what the sources said.
        val merged = ManualMark(introEndMs = 45_000).over(listOf(intro, credits), 1_200_000)
        assertEquals(listOf(0L to 45_000L, 1_000_000L to 1_200_000L), merged.map { it.startMs to it.endMs })
        assertEquals(0L, ManualMark(Long.MIN_VALUE, 45_000).segments(120_000).single().startMs)
        val episode = item(ItemKind.EPISODE, 1, 2)
        modes.session(episode).use {
            it.setSegments(merged)
            val startup = it.autoIntro()
            assertEquals(45_000L, startup?.endMs)
            it.start(45_000, startup)
            assertNull(it.poll(1000, 1_200_000, true, 0, null).action)
            assertNull(it.poll(1_100_000, 1_200_000, true, 1, null).action)
            assertNull(it.poll(10_000, 1_200_000, true, 2, true).action)
        }
        modes.session(episode).use {
            it.setSegments(merged)
            val action = it.poll(10_000, 1_200_000, true, 3, true).action!!
            assertEquals(true, action.automatic)
            it.activate(action, 3)
            it.seekFailed()
            assertEquals(false, it.poll(10_000, 1_200_000, true, 4, true).action?.automatic)
        }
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
    }
}
