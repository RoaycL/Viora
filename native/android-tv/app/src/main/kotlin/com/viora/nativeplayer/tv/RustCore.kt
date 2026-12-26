package com.viora.nativeplayer.tv

internal object RustCore {
    private const val EXPECTED_ABI = 1

    fun checkAbi() {
        System.loadLibrary("viora_core")
        val actual = abiVersion()
        if (actual != EXPECTED_ABI || seekMs(0, 0, -1) != 0L || localResumeMs(0, -1, true) != 0L ||
            bookmarkStep(0, 0, 0) != 1 || preferredSeekMs(15) != 15_000L ||
            playbackBufferBytes(256, 512L shl 20, 2048L shl 20, false, true) != (96 shl 20)) {
            throw LinkageError("Viora Core ABI $actual; expected compatible ABI $EXPECTED_ABI")
        }
    }

    private external fun abiVersion(): Int
    external fun seekMs(baseMs: Long, deltaMs: Long, durationMs: Long): Long
    external fun localResumeMs(storedMs: Long, durationMs: Long, seekable: Boolean): Long
    external fun bookmarkStep(phase: Int, event: Int, ms: Long): Int
    // Keep parsed HTTP data and credentials in the host. Rust chooses or
    // rejects by status, validated source count and exact matched index.
    external fun embySelect(status: Int, providerFailure: Int, count: Int, requestedIndex: Int): Int
    external fun embyReportTicks(positionMs: Long): Long
    // Host verifies account/item and freshness before submitting provider ticks.
    external fun providerResumeMs(ticks: Long, durationMs: Long, seekable: Boolean): Long
    external fun resumeFeedShape(status: Int, total: Int, count: Int): Int
    external fun catalogPage(status: Int, offset: Int, expectedTotal: Int, total: Int, count: Int): Int
    // One already authenticated snapshot; only bounded title metadata reaches Rust.
    external fun favoritePrimary(rows: ByteArray, primary: ByteArray): Int
    external fun searchSnapshot(input: ByteArray, matches: ByteArray): Int
    // 0 leaves Media3 unchanged, 1 disables, 2 + index picks a supported text track.
    external fun pickSubtitle(preference: Int, rows: ByteArray): Int
    external fun offlineStatus(
        identity: Int, saved: Int, received: Long, total: Long, observed: Int, bytes: Long, verified: Int,
    ): Int
    // Scalar policy for the Debug Downloads transfer; not playback authority.
    external fun rangeStatus(
        status: Int, partial: Long, expectedTotal: Long, start: Long, end: Long, rangeTotal: Long,
        contentLength: Long, strongMatch: Int, received: Long, complete: Int,
    ): Int
    external fun providerDraft(provider: Int, labelUtf8Bytes: Int): Int
    external fun preferredSeekMs(seconds: Int): Long
    external fun playbackBufferBytes(
        requestedMiB: Int, heapBytes: Long, totalRamBytes: Long, lowRamDevice: Boolean, leanback: Boolean,
    ): Int
}
