package com.viora.nativeplayer.tv

/**
 * Media3 1.10.1's progressive extractor adds exactly this ICY header to its
 * DataSpec, even on an inert URI. It is accepted locally and not forwarded.
 */
internal fun fixtureAllowsExtractorHeaders(headers: Map<String, String>): Boolean =
    headers.isEmpty() || (headers.size == 1 && headers["Icy-MetaData"] == "1")
