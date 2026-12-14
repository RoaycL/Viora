package com.viora.nativeplayer.tv

import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class LocalVideoLibraryTest {
    @Test fun separatesIdentitiesWhenDisplayNamesAreIdentical() {
        val shelf = LocalVideoLibrary<String>()
        assertEquals(LibraryResult.ADDED, shelf.add("doc-a", "movie.mp4"))
        assertEquals(LibraryResult.ADDED, shelf.add("doc-b", "movie.mp4"))
        assertEquals(LibraryResult.DUPLICATE, shelf.add("doc-a", "renamed.mp4"))
        assertEquals(listOf("doc-a" to "movie.mp4", "doc-b" to "movie.mp4"), shelf.items)
    }

    @Test fun boundsEntriesAndDoesNotLeakIntoNewSession() {
        val shelf = LocalVideoLibrary<Int>()
        repeat(32) { assertEquals(LibraryResult.ADDED, shelf.add(it, "sample")) }
        assertEquals(LibraryResult.FULL, shelf.add(32, "overflow"))
        assertEquals(LibraryResult.DUPLICATE, shelf.add(0, "duplicate"))
        assertEquals((0 until 32).toList(), shelf.items.map { it.first })
        assertTrue(LocalVideoLibrary<Int>().items.isEmpty())
    }
}
