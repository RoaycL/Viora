package com.viora.nativeplayer.tv

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Test

class PreviewMovieTest {
    private val source = EmbySourceDecoder.Source("second", "visit", 500)
    private val row = CatalogRefresh.Row("movie", "Fixture Movie", "Movie")

    @Test fun onlyTheSelectedMovieCanPlayEvenWithDuplicateTitlesOrReorderedRows() {
        val movie = PreviewMovie("movie", 12345, source)
        assertNull(movie.urlFor(row.copy(id = "another")))
        assertNull(movie.urlFor(row.copy(type = "Series")))
        assertNull(movie.urlFor(row.copy(id = "http://other.invalid/")))
        assertEquals(
            "http://127.0.0.1:12345/stream.mp4?MediaSourceId=second&PlaySessionId=visit",
            movie.urlFor(row.copy(title = "A different title")),
        )
    }

    @Test fun invalidPortOrFixtureIdentityIsRejectedBeforePlayback() {
        for (port in listOf(0, 65536)) {
            assertThrows(IllegalArgumentException::class.java) { PreviewMovie("movie", port, source) }
        }
        val invalid = listOf(
            source.copy(session = null), source.copy(version = "second&extra=x"),
            source.copy(session = "visit#fragment"), source.copy(session = "a".repeat(129)),
        )
        for (bad in invalid) {
            assertThrows(IllegalArgumentException::class.java) { PreviewMovie("movie", 12345, bad) }
        }
    }
}
