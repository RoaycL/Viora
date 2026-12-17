package com.viora.nativeplayer.tv

import com.viora.nativeplayer.tv.CatalogRefresh.Page
import com.viora.nativeplayer.tv.CatalogRefresh.Row
import com.viora.nativeplayer.tv.ReadOnlyCatalogSource.Reply
import com.viora.nativeplayer.tv.ReadOnlyCatalogSource.View
import com.viora.nativeplayer.tv.ReadOnlyLibraryPage.Result
import org.junit.Assert.*
import org.junit.Test

class ReadOnlyLibraryPageTest {
    private val a = View("Same label")
    private val b = View("Same label")
    private val movie = Row("item-a", "Visible movie", "Movie")
    private val source = FixtureReadOnlyCatalogSource(listOf(a, b)) { _, _ -> error("no implicit reads") }
    private val current = ReadOnlyLibraryPage(source)

    @Test fun exactOwnerAndViewNotTheirLabelsDeterminePublication() {
        val stale = requireNotNull(current.open(a))
        assertNull(current.open(View(a.title)))
        val now = requireNotNull(current.open(b))
        assertNull(current.accept(stale, Reply(source, a, 0, Page(200, 0, emptyList()))))
        assertSame(Result.Error, current.accept(now, Reply(source, a, 0, Page(200, 0, emptyList()))))
        val anotherOwner = FixtureReadOnlyCatalogSource(listOf(b)) { _, _ -> error("no implicit reads") }
        val again = requireNotNull(current.open(b))
        assertSame(Result.Error, current.accept(again, Reply(anotherOwner, b, 0, Page(200, 0, emptyList()))))
        assertNull(current.accept(again, Reply(source, b, 0, Page(200, 0, emptyList()))))
    }

    @Test fun closingAndRebindingEvenSameOwnerNeverRevivesAnOldReply() {
        val old = requireNotNull(current.open(a))
        current.close()
        val rebound = ReadOnlyLibraryPage(source)
        val now = requireNotNull(rebound.open(a))
        assertNull(current.accept(old, Reply(source, a, 0, Page(200, 1, listOf(movie)))))
        assertNull(rebound.accept(old, Reply(source, a, 0, Page(401, null, null))))
        assertEquals(Result.Rows(listOf(movie.title), 1, false),
            rebound.accept(now, Reply(source, a, 0, Page(200, 1, listOf(movie)))))
        assertNull(rebound.accept(now, Reply(source, a, 0, Page(200, 0, emptyList()))))
    }

    @Test fun blankPartialAndCompleteAreNotInterchangeable() {
        fun receive(page: Page?) = current.accept(requireNotNull(current.open(a)), Reply(source, a, 0, page))
        assertSame(Result.Empty, receive(Page(200, 0, emptyList())))
        assertEquals(Result.Rows(listOf(movie.title), 175, true), receive(Page(200, 175, listOf(movie))))
        assertEquals(Result.Rows(listOf(movie.title), 1, false), receive(Page(200, 1, listOf(movie))))
        val invalid = listOf(
            null, Page(401, 0, emptyList()), Page(200, 5, emptyList()), Page(200, null, emptyList()),
            Page(200, 0, listOf(movie)), Page(200, 2, listOf(movie, movie)), Page(200, 1, listOf(movie.copy(type = "Episode"))),
            Page(200, 101, List(101) { movie.copy(id = "item-$it") }),
            Page(200, 100, List(100) { movie.copy(id = "item-$it", title = "界".repeat(1_024)) }),
        )
        invalid.forEach { assertSame(Result.Error, receive(it)) }
        assertSame(Result.Error, current.accept(requireNotNull(current.open(a)),
            Reply(source, a, 2, Page(200, 20, listOf(movie)))))
    }

    @Test fun callbackCapturesThePageBeforeItsCallerCanReplaceRows() {
        val rows = mutableListOf(movie)
        val reply = Reply(source, a, 0, Page(200, 1, rows))
        rows[0] = movie.copy(title = "replaced")
        assertEquals(Result.Rows(listOf(movie.title), 1, false), current.accept(requireNotNull(current.open(a)), reply))
    }
}
