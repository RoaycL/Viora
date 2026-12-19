package com.viora.nativeplayer.tv

import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class FixtureExtractorHeadersTest {
    @Test fun permitsOnlyThePinnedMedia3IcyHintAndNoCallerHeaders() {
        assertTrue(fixtureAllowsExtractorHeaders(emptyMap()))
        assertTrue(fixtureAllowsExtractorHeaders(mapOf("Icy-MetaData" to "1")))
        for (bad in listOf(
            mapOf("Icy-MetaData" to "0"), mapOf("Icy-MetaData" to " 1"),
            mapOf("icy-metadata" to "1"), mapOf("X-Unrelated" to "1"),
            mapOf("Icy-MetaData" to "1", "If-Range" to FixtureMediaRange.ETAG),
            mapOf("Icy-MetaData" to "1", "Authorization" to "not-forwarded"),
        )) assertFalse(fixtureAllowsExtractorHeaders(bad))
    }
}
