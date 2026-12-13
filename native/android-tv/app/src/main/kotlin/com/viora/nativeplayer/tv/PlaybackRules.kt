package com.viora.nativeplayer.tv

/** A picker must supply its grant through a content provider, not a path or network URL. */
internal fun isDocument(scheme: String?, authority: String?): Boolean =
    scheme == "content" && !authority.isNullOrBlank()

/** Shared seekAndReport policy, in milliseconds. A negative duration is Media3's unknown length. */
internal fun seekTarget(position: Long, delta: Long, duration: Long): Long {
    val start = position.coerceAtLeast(0)
    val target = if (delta > 0 && start > Long.MAX_VALUE - delta) Long.MAX_VALUE
        else (start + delta).coerceAtLeast(0)
    return if (duration >= 0 && target > duration) (duration - 1_000L).coerceAtLeast(0) else target
}
