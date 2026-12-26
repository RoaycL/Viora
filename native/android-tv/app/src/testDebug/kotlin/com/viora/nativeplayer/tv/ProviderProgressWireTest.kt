package com.viora.nativeplayer.tv

import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Test

/** Lossless tokens and scope checks independent of the HTTP client and media seek math. */
class ProviderProgressWireTest {
    private fun decode(json: String) =
        ProviderWire.progress(json.toByteArray(), "server-1", "viewer-1", "movie-1", "copy-1")

    @Test fun rejectsAnythingButAnUnsignedRawDecimalI64TokenOrMissingValue() {
        for (token in listOf("0.0", "2500000.0", "25e5", "true", "-1", "-0", "01",
                "\"2500000\"", "9223372036854775808", "1".repeat(80), "[]", "{}")) {
            assertEquals(token, Problem.MALFORMED, assertThrows(ProviderFailure::class.java) {
                decode("""{"UserData":{"PlaybackPositionTicks":$token}}""")
            }.problem)
        }
        assertEquals(ObservedProgress.Unavailable, decode("""{"UserData":{}}"""))
        assertEquals(ObservedProgress.ExplicitStart, decode("""{"UserData":{"PlaybackPositionTicks":0}}"""))
        assertEquals(ObservedProgress.PositiveTicks(1), decode("""{"UserData":{"PlaybackPositionTicks":1}}"""))
        assertEquals(ObservedProgress.PositiveTicks(Long.MAX_VALUE),
            decode("""{"UserData":{"PlaybackPositionTicks":9223372036854775807}}"""))
    }

    @Test fun rejectsContradictoryRootAndNestedIdentitiesWithoutLastOneWins() {
        for (json in listOf(
                """{"Id":"not-movie"}""",
                """{"Id":"movie-1","ItemId":"not-movie"}""",
                """{"ServerId":"foreign"}""",
                """{"UserId":"foreign"}""",
                """{"MediaSourceId":"foreign"}""",
                """{"UserData":{"UserId":"foreign"}}""",
                """{"UserData":{"ItemId":"foreign"}}""",
                """{"UserData":{"Meta":{"MediaSourceId":"foreign"}}}""",
        )) {
            assertEquals(Problem.WRONG_IDENTITY, assertThrows(ProviderFailure::class.java) { decode(json) }.problem)
        }
        for (json in listOf(
                """{"Id":"movie-1","Id":"movie-1"}""",
                """{"UserId":"viewer-1","userid":"viewer-1"}""",
                """{"ServerId":null}""",
                """{"UserData":true}""",
                """{"UserData":{"Played":null}}""",
                """{"UserData":{"Played":"false"}}""",
                """{"UserData":{"Played":true,"PlaybackPositionTicks":1}}""",
                """{"UserData":{"Played":false,"Played":true}}""",
                """{"UserData":{"PlaybackPositionTicks":0,"PlaybackPosition\u0054icks":1}}""",
                """{"UserData":null,"UserData":{}}""",
                """{"UserData":{}} {}""",
        )) {
            assertEquals(Problem.MALFORMED, assertThrows(ProviderFailure::class.java) { decode(json) }.problem)
        }
        assertEquals(ObservedProgress.ExplicitStart, decode("""{"Id":"movie-1","UserData":{"Id":"watch-row","ServerId":"server-1","ItemId":"movie-1","UserId":"viewer-1","MediaSourceId":"copy-1","Played":true,"PlaybackPositionTicks":0}}"""))
    }

    @Test fun errorKeysAndContradictoryCompletionCannotBecomeZeroOrUnavailable() {
        for (json in listOf(
                """{"ErrorCode":"failed","UserData":{"PlaybackPositionTicks":0}}""",
                """{"errorCODE":null,"UserData":{"PlaybackPositionTicks":0}}""",
                """{"Error":"","UserData":null}""",
                """{"UserData":{"ERROR":null,"PlaybackPositionTicks":0}}""",
                """{"UserData":{"errorCode":"","PlaybackPositionTicks":0}}""",
                """{"Played":true,"UserData":{"PlaybackPositionTicks":1}}""",
                """{"Played":true,"UserData":{"Played":false,"PlaybackPositionTicks":0}}""",
                """{"Played":false,"UserData":{"Played":true}}""",
                """{"Played":false,"played":false,"UserData":{"PlaybackPositionTicks":0}}""",
                """{"Played":"false","UserData":{"PlaybackPositionTicks":0}}""",
                """{"Played":null,"UserData":null}""",
        )) {
            assertEquals(Problem.MALFORMED, assertThrows(ProviderFailure::class.java) { decode(json) }.problem)
        }
        assertEquals(ObservedProgress.ExplicitStart,
            decode("""{"Played":true,"UserData":{"PlaybackPositionTicks":0}}"""))
        assertEquals(ObservedProgress.ExplicitStart,
            decode("""{"Played":true,"UserData":{"Played":true,"PlaybackPositionTicks":0}}"""))
        assertEquals(ObservedProgress.PositiveTicks(2_500_000L),
            decode("""{"Played":false,"UserData":{"Played":false,"PlaybackPositionTicks":2500000}}"""))
    }
}
