package com.viora.nativeplayer.tv

import java.io.File
import java.nio.file.Files
import java.nio.file.StandardCopyOption
import java.util.UUID
import org.junit.Assert.*
import org.junit.Assume.assumeTrue
import org.junit.Test

class ProviderDraftStoreTest {
    private fun validType(code: Int, size: Int) = if (code !in 1..4) -1 else if (size !in 1..256) -2 else 0

    private fun move(temp: File, file: File) {
        Files.move(temp.toPath(), file.toPath(), StandardCopyOption.ATOMIC_MOVE, StandardCopyOption.REPLACE_EXISTING)
    }

    private fun store(directory: File, rename: (File, File) -> Unit = ::move) =
        ProviderDraftStore(directory, ::validType, rename)

    private fun temp(action: (File) -> Unit) {
        val path = Files.createTempDirectory("viora-tv-drafts-test").toFile()
        try { action(path) } finally { path.deleteRecursively() }
    }

    private fun view(store: ProviderDraftStore) = store.read() as ProviderDraftStore.Read.Snapshot
    private fun saved(result: ProviderDraftStore.Mutation) = result as ProviderDraftStore.Mutation.Saved

    @Test fun privateBoundedLifecycleKeepsExactIdentityDespiteDuplicateTitles() = temp { dir ->
        val store = store(dir)
        val start = view(store)
        assertFalse(start.present)
        assertTrue(start.rows.isEmpty())
        val keep = File(dir, "native_seek_step_v1").apply { writeText("15\n") }
        val first = saved(store.add(start, DraftProvider.EMBY, "  影音厅  "))
        val relaunch = store(dir)
        var second = saved(relaunch.add(view(relaunch), DraftProvider.JELLYFIN, "影音厅"))
        val keys = second.snapshot.rows.map { it.key }
        assertEquals(2, keys.toSet().size)
        assertTrue(second.snapshot.present)
        assertEquals(listOf("影音厅", "影音厅"), second.snapshot.rows.map { it.label })
        assertEquals(first.focus, keys[0])
        assertEquals(second.focus, keys[1])
        second = saved(relaunch.edit(second.snapshot, keys[1], "  客厅  "))
        assertEquals(keys, second.snapshot.rows.map { it.key })
        assertEquals(DraftProvider.JELLYFIN, second.snapshot.rows[1].provider)
        assertEquals("客厅", second.snapshot.rows[1].label)
        val one = saved(relaunch.remove(second.snapshot, keys[1]))
        assertEquals(first.focus, one.focus)
        val none = saved(relaunch.remove(one.snapshot, keys[0]))
        assertTrue(none.snapshot.present)
        assertNull(none.focus)
        assertEquals(emptyList<ProviderDraft>(), view(store(dir)).rows)
        assertEquals("15\n", keep.readText())
        assertEquals(setOf(ProviderDraftStore.NAME, keep.name), dir.list()!!.toSet())
    }

    @Test fun moveSwapsOnlyAdjacentUuidsAndKeepsExactFocusAndDurableOrder() = temp { dir ->
        var writes = 0
        val store = store(dir) { part, file -> writes++; move(part, file) }
        val first = saved(store.add(view(store), DraftProvider.EMBY, "同名"))
        val second = saved(store.add(first.snapshot, DraftProvider.EMBY, "同名"))
        val third = saved(store.add(second.snapshot, DraftProvider.EMBY, "同名"))
        val original = third.snapshot.rows
        val selected = second.focus!!
        val earlier = saved(store.move(third.snapshot, selected, ProviderDraftStore.Move.EARLIER))
        assertEquals(selected, earlier.focus)
        assertEquals(listOf(original[1], original[0], original[2]), earlier.snapshot.rows)
        assertEquals(4, writes)
        val reopened = store(dir)
        assertEquals(earlier.snapshot.rows, view(reopened).rows)
        val later = saved(store.move(view(reopened), selected, ProviderDraftStore.Move.LATER))
        assertEquals(selected, later.focus)
        assertEquals(original, later.snapshot.rows)
        assertEquals(5, writes)
        // Same order, names and UUIDs is not permission to reuse an old menu snapshot.
        assertEquals(ProviderDraftStore.Mutation.Stale,
            store.move(third.snapshot, selected, ProviderDraftStore.Move.EARLIER))
        assertEquals(5, writes)
        assertEquals(original, view(reopened).rows)
    }

    @Test fun impossibleStaleAndFailedMovesDoNotReplaceTheExistingFile() = temp { dir ->
        var writes = 0
        val store = store(dir) { part, file -> writes++; move(part, file) }
        val missing = view(store)
        val first = saved(store.add(missing, DraftProvider.EMBY, "同名"))
        val second = saved(store.add(first.snapshot, DraftProvider.EMBY, "同名"))
        val firstKey = first.focus!!
        val secondKey = second.focus!!
        val selected = second.snapshot
        val path = File(dir, ProviderDraftStore.NAME)
        val before = path.readBytes()
        for ((snapshot, id, direction) in listOf(
            Triple(missing, firstKey, ProviderDraftStore.Move.LATER),
            Triple(first.snapshot, firstKey, ProviderDraftStore.Move.LATER),
            Triple(selected, firstKey, ProviderDraftStore.Move.EARLIER),
            Triple(selected, secondKey, ProviderDraftStore.Move.LATER),
            Triple(selected, UUID.randomUUID(), ProviderDraftStore.Move.LATER),
        )) {
            assertEquals(ProviderDraftStore.Mutation.Stale, store.move(snapshot, id, direction))
        }
        assertEquals(2, writes)
        assertArrayEquals(before, path.readBytes())
        val unavailable = store(dir) { _, _ -> throw java.io.IOException("synthetic rename failure") }
        assertEquals(ProviderDraftStore.Mutation.Unavailable,
            unavailable.move(view(unavailable), firstKey, ProviderDraftStore.Move.LATER))
        assertArrayEquals(before, path.readBytes())
        assertEquals(listOf(ProviderDraftStore.NAME), dir.list()!!.toList())
    }

    @Test fun capAndUtf8BoundsCannotModifyASavedDraft() = temp { dir ->
        val store = store(dir)
        var snapshot = view(store)
        for (i in 0 until 32) {
            val provider = DraftProvider.entries[i % DraftProvider.entries.size]
            snapshot = saved(store.add(snapshot, provider, if (i == 0) "猫".repeat(85) + "a" else "名称")).snapshot
        }
        assertEquals(32, snapshot.rows.size)
        val data = File(dir, ProviderDraftStore.NAME)
        val prior = data.readBytes()
        assertEquals(ProviderDraftStore.Mutation.Full, store.add(snapshot, DraftProvider.EMBY, "超过上限"))
        for (bad in listOf(" ", "猫".repeat(86), "a".repeat(257), "a\u0000b", "a\nb", "\ud800")) {
            assertEquals(ProviderDraftStore.Mutation.InvalidLabel, store.edit(snapshot, snapshot.rows[0].key, bad))
        }
        assertArrayEquals(prior, data.readBytes())
        assertEquals(snapshot, view(store))
        assertTrue(data.length() <= 5 + 32 * (16 + 1 + 2 + 256))
    }

    @Test fun malformedCountIdsUtf8AndSpansStayCorruptAndAreNeverOverwritten() = temp { dir ->
        val store = store(dir)
        val first = saved(store.add(view(store), DraftProvider.PLEX, "One"))
        val expected = saved(store.add(first.snapshot, DraftProvider.FNOS, "Two")).snapshot
        val file = File(dir, ProviderDraftStore.NAME)
        val good = file.readBytes()
        // Each fixture row above uses three ASCII bytes. Corrupt one
        // independent part at a time without accessing foreign settings.
        val rowLength = 16 + 1 + 2 + 3
        val broken = listOf(
            good.copyOf().apply { this[0] = 0 },
            good.copyOf().apply { this[4] = 33 },
            good.copyOf().apply { fill(0, 5, 21) },
            good.copyOf().apply { copyInto(this, 5 + rowLength, 5, 21) },
            good.copyOf().apply { this[21] = 99 },
            good.copyOf().apply { this[22] = 1; this[23] = 1 },
            good.copyOf().apply { this[24] = 0xff.toByte() },
            good.copyOf().apply { this[24] = ' '.code.toByte() },
            good.copyOf(good.size - 1),
            good + byteArrayOf(0),
            ByteArray(9_000),
        )
        for (bad in broken) {
            file.writeBytes(bad)
            assertEquals(ProviderDraftStore.Read.Corrupt, store.read())
            assertEquals(ProviderDraftStore.Mutation.Corrupt, store.remove(expected, first.focus!!))
            assertArrayEquals(bad, file.readBytes())
        }
    }

    @Test fun staleExactRowAndAbaCannotModifyADifferentDraft() = temp { dir ->
        val a = store(dir)
        val b = store(dir)
        val start = view(a)
        val first = saved(a.add(start, DraftProvider.JELLYFIN, "标签"))
        val key = first.focus!!
        assertEquals(ProviderDraftStore.Mutation.Stale, b.add(start, DraftProvider.EMBY, "另一条"))
        val renamed = saved(b.edit(first.snapshot, key, "新标签"))
        val restored = saved(b.edit(renamed.snapshot, key, "标签"))
        assertEquals(first.snapshot.rows, restored.snapshot.rows)
        assertEquals(ProviderDraftStore.Mutation.Stale, a.remove(first.snapshot, key))
        assertEquals(ProviderDraftStore.Mutation.Stale, a.edit(first.snapshot, key, "错代"))
        assertEquals(restored.snapshot, view(a))
    }

    @Test fun successfulPublicationMustBeRereadAndFailedRenameKeepsPriorFile() = temp { dir ->
        val real = store(dir)
        val first = saved(real.add(view(real), DraftProvider.PLEX, "原名"))
        val oldFile = File(dir, ProviderDraftStore.NAME).readBytes()
        val brokenWrite = store(dir) { _, _ -> throw java.io.IOException("synthetic writer failure") }
        assertEquals(ProviderDraftStore.Mutation.Unavailable, brokenWrite.edit(view(brokenWrite), first.focus!!, "新名"))
        val noWrite = store(dir) { _, _ -> }
        assertEquals(ProviderDraftStore.Mutation.Unavailable, noWrite.edit(view(noWrite), first.focus!!, "未落盘"))
        assertArrayEquals(oldFile, File(dir, ProviderDraftStore.NAME).readBytes())
        assertEquals(listOf(ProviderDraftStore.NAME), dir.list()!!.toList())
    }

    @Test fun sharedRustDraftContractRunsThroughTvJni() {
        assumeTrue(System.getProperty("os.name")?.startsWith("Linux", ignoreCase = true) == true)
        RustCore.checkAbi()
        for (provider in 1..4) {
            assertEquals(0, RustCore.providerDraft(provider, 1))
            assertEquals(0, RustCore.providerDraft(provider, 256))
            assertEquals(-2, RustCore.providerDraft(provider, 0))
            assertEquals(-2, RustCore.providerDraft(provider, 257))
        }
        assertEquals(-1, RustCore.providerDraft(0, 32))
        assertEquals(-1, RustCore.providerDraft(5, 32))
    }
}
