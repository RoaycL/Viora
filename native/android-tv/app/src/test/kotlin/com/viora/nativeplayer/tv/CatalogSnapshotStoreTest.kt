package com.viora.nativeplayer.tv

import com.viora.nativeplayer.tv.CatalogRefresh.Result.Published
import com.viora.nativeplayer.tv.CatalogRefresh.Row
import com.viora.nativeplayer.tv.CatalogSnapshotStore.Read
import java.io.IOException
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertThrows
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder

class CatalogSnapshotStoreTest {
    @get:Rule val temp = TemporaryFolder()
    private val row = Row("a", "影片 🎬", "Movie")

    @Test fun restartsPreserveRowsButOtherScopesDoNotSeeThem() {
        val root = temp.newFolder()
        CatalogSnapshotStore(root).write(Published("serverA:viewerA:all", listOf(row)))
        val restarted = CatalogSnapshotStore(root)
        assertEquals(Read.Ready(listOf(row)), restarted.read("serverA:viewerA:all"))
        assertEquals(Read.Missing, restarted.read("serverA:viewerB:all"))
        assertEquals(Read.Missing, restarted.read("serverA:viewerA:favorites"))
        restarted.write(Published("serverA:viewerA:all", emptyList()))
        assertEquals(Read.Ready(emptyList()), restarted.read("serverA:viewerA:all"))
    }

    @Test fun corruptionAndWrongScopeAreNotEmptyOrPublishable() {
        val root = temp.newFolder()
        val store = CatalogSnapshotStore(root)
        store.write(Published("scope-a", listOf(row)))
        val owned = root.listFiles()!!.single()
        store.write(Published("scope-b", emptyList()))
        val other = root.listFiles()!!.single { it != owned }
        assertNotEquals(owned, other)
        owned.copyTo(other, overwrite = true)
        assertEquals(Read.Unreadable, store.read("scope-b"))
        val data = owned.readBytes()
        data[data.lastIndex] = (data.last().toInt() xor 1).toByte()
        owned.writeBytes(data)
        assertEquals(Read.Unreadable, store.read("scope-a"))
        owned.writeBytes(data.copyOf(8))
        assertEquals(Read.Unreadable, store.read("scope-a"))
    }

    @Test fun rejectedReplacementLeavesTheOldSnapshot() {
        val root = temp.newFolder()
        val store = CatalogSnapshotStore(root)
        store.write(Published("scope", listOf(row)))
        assertThrows(IllegalArgumentException::class.java) {
            store.write(Published("scope", listOf(row, row)))
        }
        val large = List(1100) { Row("id-$it", "文".repeat(1600), "Series") }
        assertThrows(IOException::class.java) { store.write(Published("scope", large)) }
        assertEquals(Read.Ready(listOf(row)), CatalogSnapshotStore(root).read("scope"))
        assertEquals(1, root.listFiles()!!.size)
    }
}
