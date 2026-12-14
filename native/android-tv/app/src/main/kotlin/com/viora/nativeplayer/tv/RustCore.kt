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
}
