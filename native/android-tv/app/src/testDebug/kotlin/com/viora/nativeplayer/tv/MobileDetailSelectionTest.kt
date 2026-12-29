package com.viora.nativeplayer.tv

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertNull
import org.junit.Test
import uniffi.viora_engine.ItemKind
import uniffi.viora_engine.MediaItem
import uniffi.viora_engine.MediaSource
import uniffi.viora_engine.ServerItem
import uniffi.viora_engine.ServerKind
import uniffi.viora_engine.UserData

class MobileDetailSelectionTest {
    private fun copy(server: String, season: Int?, number: Int?) = ServerItem(server,
        MediaItem("ep", "正片", null, ItemKind.EPISODE, null, emptyList(), null, null, null, null, null,
            null, null, null, null, null, null, "series", "剧名", null, season, number, null))

    @Test
    fun returningToResultsFindsTheOriginalServerAfterAnotherServerInsertsRows() {
        fun poster(server: String) = MobileCard("同名", "", null, source = copy(server, 1, 1)) {}
        val anchor = PosterAnchor(9, -43, "slow", "ep")
        val early = List(3) { poster("fast") }
        assertEquals(2, anchor.position(early))
        assertEquals(3, anchor.position(early + poster("slow")))
        assertEquals(-1, anchor.position(emptyList()))
    }

    @Test
    fun specialsAndUnnumberedEpisodesCannotSilentlyPickAnotherServersFile() {
        fun key(server: String, season: Int?, number: Int?) = MobileEpisode.of(copy(server, season, number))
        assertEquals(key("a", null, 2), key("b", 1, 2))
        assertNotEquals(key("a", 0, 2), key("b", 1, 2))
        assertNotEquals(key("a", 1, null), key("b", 1, null))
        assertNotEquals(key("a", 1, null), key("a", 1, 0))
    }

    @Test
    fun missingSeasonProgressStartsAtNextEpisodeButLateRepliesDoNotMoveThePicker() {
        val first = copy("a", null, 1).item.copy(id = "one", userData = UserData(0L, true, false, 300L))
        val next = copy("a", null, 2).item.copy(id = "two")
        val special = copy("a", 0, 1).item.copy(id = "special", userData = UserData(500L, false, false, 400L))
        val ordered = listOf(special, next, first).map { MobileEpisode.of(ServerItem("a", it)) }.sortedWith(MobileEpisode.order)
        assertEquals(listOf(MobileEpisode(1, 1), MobileEpisode(1, 2), MobileEpisode(0, 1)), ordered)
        val pick = MobileDetailSelection(null)
        pick.suggest("a", listOf(special, next, first), ordered.first())
        assertEquals(MobileEpisode(1, 2), pick.episode)
        pick.select(MobileEpisode(0, 1))
        pick.suggest("b", listOf(first, next), ordered.first())
        assertEquals(MobileEpisode(0, 1), pick.episode)
    }

    @Test
    fun singleServerCanContinueToAnUnnumberedFileButMergedCopiesCannot() {
        val first = copy("a", 1, 1).item.copy(id = "one", userData = UserData(0, true, false, 300L))
        val extra = copy("a", 1, null).item.copy(id = "extra")
        val later = copy("a", 2, 1).item.copy(id = "later")
        val episodes = listOf(later, extra, first)
        val pick = MobileDetailSelection(null)
        pick.suggest("a", episodes, MobileEpisode(1, 1))
        assertEquals(extra, PlayerRules.neighbour(episodes, first.id, 1))
        assertEquals(MobileEpisode(1, null, "a" to extra.id), pick.episode)
        assertEquals(later, PlayerRules.startEpisode(episodes))
    }

    @Test
    fun explicitVersionSurvivesLateReorderingButNeverFollowsAChangedAccount() {
        val first = copy("a", 1, 2)
        val pick = MobileDetailSelection(first)
        val a = PlayerSource("a", "A", ServerKind.JELLYFIN, first.item,
            MediaSource("m", "ep", "mkv", null, null, null, null, false, null, emptyList()), "user")
        val b = a.copy(serverId = "b")
        pick.choose(a)
        assertEquals(a, pick.selected(listOf(b, a)))
        assertNull(pick.selected(listOf(b, a.copy(accountScope = "changed"))))
        assertNull(pick.selected(listOf(a.copy(source = a.source.copy(id = "new")))))
        pick.select(MobileEpisode.of(copy("a", 1, 3)))
        assertEquals(b, pick.selected(listOf(b)))
    }
}
