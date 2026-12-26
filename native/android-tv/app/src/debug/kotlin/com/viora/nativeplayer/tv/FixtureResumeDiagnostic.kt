package com.viora.nativeplayer.tv

/** Structural evidence only. Exception messages and file paths can contain fixture credentials. */
internal fun fixtureResumeErrorTrace(error: Throwable): String =
    generateSequence(error) { it.cause }.take(4).joinToString(" <- ") { cause ->
        val frames = cause.stackTrace.asSequence()
            .filter { frame ->
                frame.className.startsWith("androidx.media3.") ||
                    frame.className.startsWith("android.media.") ||
                    frame.className.startsWith("com.viora.nativeplayer.tv.")
            }
            .take(5)
            .joinToString(",") { frame ->
                "${traceName(frame.className.substringAfterLast('.'))}." +
                    "${traceName(frame.methodName)}:${frame.lineNumber}"
            }
        "${traceName(cause.javaClass.simpleName)}[$frames]"
    }.take(900)

private fun traceName(name: String): String =
    name.take(72).map { if (it.isLetterOrDigit() || it in "_$<>") it else '_' }.joinToString("")
