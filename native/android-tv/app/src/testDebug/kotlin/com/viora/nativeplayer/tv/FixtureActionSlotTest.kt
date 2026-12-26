package com.viora.nativeplayer.tv

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertSame
import org.junit.Assert.assertTrue
import org.junit.Test

class FixtureActionSlotTest {
    @Test fun aPrivateActionIsExactOneUseAndCanOnlyBeCancelledByItsOwner() {
        val discarded = mutableListOf<String>()
        val slots = FixtureActionSlot<String>("test.", discarded::add)
        val first = Any()
        val other = Any()
        val key = slots.offer(first, "old")
        assertTrue(key.startsWith("test."))
        assertNull(slots.take(key + "x"))
        slots.cancel(other)
        assertEquals("old", slots.take(key))
        assertNull(slots.take(key))
        assertTrue(discarded.isEmpty())

        val previous = slots.offer(first, "will be discarded")
        val next = slots.offer(other, "latest")
        assertNull(slots.take(previous))
        slots.cancel(first)
        assertEquals(listOf("will be discarded"), discarded)
        assertEquals("latest", slots.take(next))
        slots.offer(first, "scope ended")
        slots.cancel(first)
        assertEquals(listOf("will be discarded", "scope ended"), discarded)
    }

    @Test fun returnsToTheActualItemEvenWhenTwoLabelsLookIdentical() {
        data class Label(val title: String)
        val first = Label("夜航")
        val selected = Label("夜航")
        val items = listOf(first, Label("星图"), selected)
        assertEquals(first, selected)
        assertEquals(2, fixtureFocusIndex(items, selected))
        assertSame(selected, items[fixtureFocusIndex(items, selected)])
        assertEquals(0, fixtureFocusIndex(items, Label("夜航")))
        assertEquals(-1, fixtureFocusIndex(emptyList<Label>(), first))
    }
}
