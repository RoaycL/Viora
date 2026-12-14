package com.viora.nativeplayer.tv

import org.junit.Assert.assertEquals
import org.junit.Before
import org.junit.Test

class EmbyBridgeTest {
    @Before fun loadCore() = RustCore.checkAbi()

    @Test fun exactVersionNeverFallsBackAndEmptyIsNotMalformed() {
        assertEquals(1, RustCore.embySelect(200, 0, 2, 1))
        assertEquals(0, RustCore.embySelect(200, 0, 2, -2))
        assertEquals(-11, RustCore.embySelect(200, 0, 2, -1))
        assertEquals(-9, RustCore.embySelect(200, 0, -1, -2))
        assertEquals(-9, RustCore.embySelect(200, 0, 2, 2))
        assertEquals(-10, RustCore.embySelect(200, 0, 0, -2))
    }

    @Test fun transportAndProviderErrorsAreNotSuccessfulEmptyData() {
        assertEquals(-5, RustCore.embySelect(401, 0, -1, -2))
        assertEquals(-2, RustCore.embySelect(-1, 0, -1, -2))
        assertEquals(-3, RustCore.embySelect(-2, 0, -1, -2))
        assertEquals(-8, RustCore.embySelect(200, 1, 0, -2))
        assertEquals(-9, RustCore.embySelect(200, 2, 0, -2))
    }

    @Test fun conversionKeepsWholeMillisecondsAndRejectsOverflow() {
        assertEquals(4_560_000L, RustCore.embyReportTicks(456L))
        assertEquals(0L, RustCore.embyReportTicks(0L))
        assertEquals(-1L, RustCore.embyReportTicks(-1L))
        assertEquals(-1L, RustCore.embyReportTicks(Long.MAX_VALUE))
    }
}
