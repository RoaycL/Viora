package com.viora.nativeplayer.tv

import org.junit.Assert.assertEquals
import org.junit.Assert.assertSame
import org.junit.BeforeClass
import org.junit.Test
import org.junit.Rule
import org.junit.rules.TemporaryFolder
import com.viora.nativeplayer.tv.CatalogRefresh.Page
import com.viora.nativeplayer.tv.CatalogRefresh.Result
import com.viora.nativeplayer.tv.CatalogRefresh.Row

class CatalogRefreshTest {
    companion object {
        @JvmStatic @BeforeClass fun load() = RustCore.checkAbi()
    }

    @get:Rule val directory = TemporaryFolder()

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

    @Test fun requestsBelongToOneRefreshAndOnlyTheCurrentOneReachesDisk() {
        val store = CatalogSnapshotStore(directory.newFolder())
        val shelf = CatalogRefresh(store)
        val before = shelf.start("same")
        val anotherWorker = CatalogRefresh().start("same")
        assertEquals(Result.Stale, shelf.accept(anotherWorker, Page(200, 1, listOf(movie))))
        val newer = shelf.start("same")
        assertEquals(Result.Published("same", listOf(series)), shelf.accept(newer, Page(200, 1, listOf(series))))
        assertEquals(Result.Stale, shelf.accept(before, Page(200, 1, listOf(movie))))
        assertEquals(CatalogSnapshotStore.Read.Ready(listOf(series)), store.read("same"))
    }

    @Test fun finalSizeLimitUsesModifiedUtfAcrossPagesAndKeepsOldRows() {
        val store = CatalogSnapshotStore(directory.newFolder())
        val shelf = CatalogRefresh(store)
        val old = settled(shelf)
        var request = shelf.start("scope-one")
        val title = "界".repeat(1600) + "🎬"
        val total = 1100
        var rejected = false
        while (request.offset < total) {
            val lower = request.offset
            val rows = (lower until minOf(lower + 40, total)).map { Row("item-$it", title, "Movie") }
            when (val result = shelf.accept(request, Page(200, total, rows))) {
                is Result.More -> request = result.request
                else -> {
                    assertEquals(Result.Rejected(CatalogRefresh.SNAPSHOT_TOO_LARGE), result)
                    rejected = true
                    break
                }
            }
        }
        org.junit.Assert.assertTrue(rejected)
        assertSame(old, shelf.snapshot)
        assertEquals(CatalogSnapshotStore.Read.Ready(old), store.read("scope-one"))
    }

    @Test fun storeFailureAndUnpairedUnicodeDoNotPublish() {
        val file = directory.newFile()
        val store = CatalogSnapshotStore(file)
        val shelf = CatalogRefresh(store)
        val old = shelf.snapshot
        assertEquals(Result.Rejected(CatalogRefresh.SNAPSHOT_WRITE_FAILED),
            shelf.accept(shelf.start("scope-one"), Page(200, 1, listOf(movie))))
        assertSame(old, shelf.snapshot)
        for (bad in listOf(0xd800.toChar(), 0xdc00.toChar())) {
            assertEquals(Result.Rejected(-9), shelf.accept(shelf.start("scope-one"),
                Page(200, 1, listOf(movie.copy(title = "Title $bad")))))
            org.junit.Assert.assertThrows(IllegalArgumentException::class.java) { shelf.start("scope-$bad") }
        }
        assertSame(old, shelf.snapshot)
    }
}
