package com.viora.nativeplayer.tv

import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Test

class FavoriteTitleTest {
    @Test fun yearAndSeasonDecorationsAreNotPartOfAlias() {
        assertEquals("film1", normalizeFavoriteTitle(" Ｆｉｌｍ－１　（２０２４）"))
        assertEquals("影集", normalizeFavoriteTitle("影集【2024】第 二 季"))
        assertEquals("show", normalizeFavoriteTitle("Show · Season 12"))
        assertEquals("seasonal2024", normalizeFavoriteTitle("Seasonal: 2024"))
    }

    @Test fun oversizedSnapshotRejectedBeforeCrossingTheBridge() {
        val rows = List(100) {
            FavoriteTitle(CatalogRefresh.Row("item-$it", "影".repeat(1024), "Series"), emptyMap(), 1999)
        }
        assertThrows(IllegalArgumentException::class.java) { groupFavorites(rows) }
    }
}
