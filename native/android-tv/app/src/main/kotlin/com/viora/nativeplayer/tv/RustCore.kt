package com.viora.nativeplayer.tv

internal object RustCore {
    private const val EXPECTED_ABI = 1

    fun checkAbi() {
        System.loadLibrary("viora_core")
        val actual = abiVersion()
        if (actual != EXPECTED_ABI || seekMs(0, 0, -1) != 0L || localResumeMs(0, -1, true) != 0L) {
            throw LinkageError("Viora Core ABI $actual; expected compatible ABI $EXPECTED_ABI")
        }
    }

    private external fun abiVersion(): Int
    external fun seekMs(baseMs: Long, deltaMs: Long, durationMs: Long): Long
    external fun localResumeMs(storedMs: Long, durationMs: Long, seekable: Boolean): Long
    // Keep parsed HTTP data and credentials in the host. Rust chooses or
    // rejects by status, validated source count and exact matched index.
    external fun embySelect(status: Int, providerFailure: Int, count: Int, requestedIndex: Int): Int
    external fun embyReportTicks(positionMs: Long): Long
    external fun catalogPage(status: Int, offset: Int, expectedTotal: Int, total: Int, count: Int): Int
    external fun preferredSeekMs(seconds: Int): Long
}
