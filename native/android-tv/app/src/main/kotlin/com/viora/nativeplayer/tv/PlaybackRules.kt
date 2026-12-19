package com.viora.nativeplayer.tv

/** A picker must supply its grant through a content provider, not a path or network URL. */
internal fun isDocument(scheme: String?, authority: String?): Boolean =
    scheme == "content" && !authority.isNullOrBlank()
