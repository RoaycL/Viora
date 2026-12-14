package com.viora.nativeplayer.tv

import org.junit.Assert.assertEquals
import org.junit.Assert.assertSame
import org.junit.BeforeClass
import org.junit.Test
import com.viora.nativeplayer.tv.CatalogRefresh.Page
import com.viora.nativeplayer.tv.CatalogRefresh.Result
import com.viora.nativeplayer.tv.CatalogRefresh.Row

class CatalogRefreshTest {
    companion object {
        @JvmStatic @BeforeClass fun load() = RustCore.checkAbi()
    }

    private val movie = Row("movie", "Movie title", "Movie")
    private val series = Row("series", "Series title", "Series")
    private fun settled(shelf: CatalogRefresh): List<Row> {
        shelf.accept(shelf.start("scope-one"), Page(200, 1, listOf(movie))) as Result.Published
        return shelf.snapshot
    }

    @Test fun shortPagesPublishOnlyAfterTheLastRow() {
        val shelf = CatalogRefresh()
        val old = settled(shelf)
        val refresh = shelf.start("scope-one")
        val next = shelf.accept(refresh, Page(200, 2, listOf(series))) as Result.More
        assertSame(old, shelf.snapshot)
        assertEquals(1, next.request.offset)
        assertEquals(Result.Published("scope-one", listOf(series, movie)), shelf.accept(next.request, Page(200, 2, listOf(movie))))
    }

    @Test fun timeoutMissingAndRepeatedPagesLeaveSnapshotUntouched() {
        val shelf = CatalogRefresh()
        val old = settled(shelf)
        for ((page, error) in listOf(
            Page(-1, null, null) to -2, Page(401, null, null) to -5,
            Page(200, 2, listOf(series)) to -9, Page(200, null, emptyList()) to -9,
            Page(200, 3, listOf(movie)) to -9, Page(200, 2, emptyList()) to -9,
        )) {
            val next = shelf.accept(shelf.start("scope-one"), Page(200, 2, listOf(series))) as Result.More
            assertEquals(Result.Rejected(error), shelf.accept(next.request, page))
            assertSame(old, shelf.snapshot)
            assertEquals(Result.Stale, shelf.accept(next.request, Page(200, 2, listOf(movie))))
        }
    }

    @Test fun newerGenerationWinsAndChangingAccountCannotExposeOldRows() {
        val shelf = CatalogRefresh()
        settled(shelf)
        val stale = shelf.start("scope-one")
        val active = shelf.start("scope-two")
        assertEquals(emptyList<Row>(), shelf.snapshot)
        assertEquals(Result.Stale, shelf.accept(stale, Page(200, 1, listOf(movie))))
        assertEquals(Result.Published("scope-two", emptyList()), shelf.accept(active, Page(200, 0, emptyList())))
        assertEquals(emptyList<Row>(), shelf.snapshot)
    }
}
