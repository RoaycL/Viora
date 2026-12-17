package com.viora.nativeplayer.tv

import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class SearchTitlesTest {
    @Test fun titleOnlyLittleEndianWireAndAuthoritativeOrder() {
        val titles = listOf("cat", "猫")
        val hits = searchTitles("A".toByteArray(), titles) { input, output ->
            assertArrayEquals(byteArrayOf(1, 0, 65, 2, 0, 3, 0, 99, 97, 116, 3, 0) + "猫".toByteArray(), input)
            output[0] = 1
            2
        }
        assertEquals(titles.reversed(), hits)
    }

    @Test fun malformedQueriesAndOversizedLateRowsNeverProducePartialResults() {
        assertEquals(256, queryBytes("🎬".repeat(64))?.size)
        assertNull(queryBytes("🎬".repeat(65)))
        assertNull(queryBytes("\ud800"))
        for (titles in listOf(
            listOf("first", "猫".repeat(171)), listOf("first", "\udc00"), List(1001) { "a" },
            List(511) { "x".repeat(512) },
        )) {
            assertNull(searchTitles(byteArrayOf(65), titles) { _, _ -> error("invalid snapshot reached JNI") })
        }
    }

    @Test fun negativeDuplicateOrForeignIndicesAreNotNoMatches() {
        val titles = listOf("A", "B")
        val bytes = byteArrayOf(65)
        for (count in listOf(-2, -1, 2, 3)) {
            assertNull(searchTitles(bytes, titles) { _, _ -> count })
        }
        assertNull(searchTitles(bytes, titles) { _, out -> out[0] = 2; 1 })
        assertEquals(emptyList<String>(), searchTitles(bytes, titles) { _, _ -> 0 })
    }
}
