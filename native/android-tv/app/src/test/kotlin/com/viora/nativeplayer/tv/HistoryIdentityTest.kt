package com.viora.nativeplayer.tv

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertNull
import org.junit.Test

class HistoryIdentityTest {
    private fun key(title: String, year: Int? = 2022, ids: Map<String, String> = emptyMap()) =
        historyIdentity(CatalogRefresh.Row("film", title, "Movie"), ids, year, null, null)

    @Test fun providerPriorityWinsOverDisplayNameAndLowerPriorityIds() {
        val providers = mapOf("tmdb" to "1", "imdb" to "2", "tvdb" to "3")
        assertEquals(key("A", ids = providers), key("B", 2015, mapOf("tmdb" to "1")))
        assertEquals("imdb:2", key("B", ids = providers + ("tmdb" to "")))
        assertEquals("tvdb:3", key("B", ids = mapOf("tvdb" to "3")))
        assertNotEquals(key("A", ids = providers), key("A", ids = mapOf("imdb" to "1")))
    }

    @Test fun widthCaseAndPunctuationDoNotMergeDifferentYears() {
        assertEquals(key("Film 1"), key(" ＦＩＬＭ－１！"))
        assertNotEquals(key("Film 1"), key("Film 1", 2023))
        assertNotEquals(key("Film 1"), key("Film 1", null))
    }

    @Test fun episodeUsesSeriesNotSharedEpisodeTitleOrMovieIdentifiers() {
        val first = CatalogRefresh.Row("pilot-a", "Pilot", "Episode")
        val other = CatalogRefresh.Row("pilot-b", "Finale", "Episode")
        assertEquals(historyIdentity(first, emptyMap(), 2024, "Series", "1"),
            historyIdentity(other, mapOf("tmdb" to "7"), 2025, "Series", "2"))
        assertEquals("ep:2", historyIdentity(other, emptyMap(), null, "", "2"))
        assertNull(historyIdentity(first, emptyMap(), null, null, null))
    }
}
