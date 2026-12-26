package com.viora.nativeplayer.tv

import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class DeviceModeTest {
    @Test fun mixedInputTelevisionsAndNonTouchBoxesKeepRemoteNavigation() {
        assertFalse(touchInterface("auto", television = false, leanback = true, touchscreen = true))
        assertFalse(touchInterface("auto", television = true, leanback = false, touchscreen = true))
        assertFalse(touchInterface("auto", television = false, leanback = false, touchscreen = false))
        assertTrue(touchInterface("auto", television = false, leanback = false, touchscreen = true))
    }

    @Test fun savedPhoneAndTvChoicesSurviveChangedHardwareAndUnknownValuesUseDetection() {
        assertTrue(touchInterface("phone", television = true, leanback = true, touchscreen = false))
        assertFalse(touchInterface("tv", television = false, leanback = false, touchscreen = true))
        assertTrue(touchInterface("old", television = false, leanback = false, touchscreen = true))
    }
}
