package com.viora.nativeplayer.tv

import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class FixtureResumeDiagnosticTest {
    @Test fun preservesTheFailingCallSiteWithoutProviderContent() {
        val token = "private-provider-token"
        val underlying = IllegalStateException(token).apply {
            stackTrace = arrayOf(
                StackTraceElement("androidx.media3.common.util.Assertions", "checkState", "/private/video", 85),
                StackTraceElement("androidx.media3.exoplayer.Renderer", "read", "/private/video", 92),
                StackTraceElement("untrusted.$token", "dispatch", "/private/video", 4),
            )
        }
        val trace = fixtureResumeErrorTrace(RuntimeException(token, underlying))
        assertTrue(trace.contains("IllegalStateException[Assertions.checkState:85,Renderer.read:92]"))
        assertFalse(trace.contains(token))
        assertFalse(trace.contains("/private/video"))
    }

    @Test fun boundsStackDepthFrameCountAndOutputSize() {
        val root = IllegalArgumentException("deep")
        var cause: Throwable = root
        repeat(9) {
            cause = IllegalStateException("outer", cause)
        }
        val longClass = "android.media." + "C".repeat(120)
        val longMethod = "check".repeat(100)
        cause.stackTrace = Array(20) { StackTraceElement(longClass, longMethod, "/hidden", 77) }
        val trace = fixtureResumeErrorTrace(cause)
        assertTrue(trace.length <= 900)
        assertTrue(trace.split(":77").size - 1 <= 5)
        assertFalse(trace.contains("IllegalArgumentException"))
        assertFalse(trace.contains("/hidden"))
    }
}
