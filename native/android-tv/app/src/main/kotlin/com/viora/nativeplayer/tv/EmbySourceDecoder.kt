package com.viora.nativeplayer.tv

import org.json.JSONArray
import org.json.JSONException
import org.json.JSONObject

/**
 * Decode provider data on the Android host; never send auth, URLs, arbitrary
 * strings or JSON through JNI. The native core owns selection/error policy.
 */
internal object EmbySourceDecoder {
    data class Source(val version: String, val session: String?, val durationMs: Long?)
    class Rejected(val code: Int) : IllegalArgumentException("Emby playback rejected (core code $code)")

    fun decode(status: Int, response: String?, requested: String?): Source {
        if (status != 200) throw Rejected(RustCore.embySelect(status, 0, -1, -2))
        fun invalid(): Nothing = throw Rejected(RustCore.embySelect(200, 0, -1, -2))
        if (requested != null && requested.isBlank()) throw Rejected(-1)
        if (response == null || response.length > 256 * 1024) invalid()
        val body = try { JSONObject(response) } catch (_: JSONException) { invalid() }
        val failure = body.opt("ErrorCode")
        if (failure != null && failure != JSONObject.NULL && failure != "") {
            throw Rejected(RustCore.embySelect(200, 1, -1, -2))
        }
        val rows = body.opt("MediaSources") as? JSONArray ?: invalid()
        val session = body.opt("PlaySessionId").let {
            when {
                it == null || it == JSONObject.NULL -> null
                it is String && it.isNotBlank() -> it
                else -> invalid()
            }
        }
        val versions = ArrayList<Source>(rows.length())
        val seen = HashSet<String>()
        var requestedIndex = if (requested == null) -2 else -1
        for (index in 0 until rows.length()) {
            val row = rows.opt(index) as? JSONObject ?: invalid()
            val version = row.opt("Id") as? String ?: invalid()
            if (version.isBlank() || !seen.add(version)) invalid()
            val duration = row.opt("RunTimeTicks").let {
                // Android JSON integers may be either Int or Long. optLong also
                // accepts lossy doubles and numeric strings, which we reject.
                when {
                    it == null || it == JSONObject.NULL -> null
                    it is Int && it >= 0 -> it.toLong() / 10_000L
                    it is Long && it >= 0 -> it / 10_000L
                    else -> invalid()
                }
            }
            if (version == requested) requestedIndex = index
            versions.add(Source(version, session, duration))
        }
        val selected = RustCore.embySelect(200, 0, versions.size, requestedIndex)
        if (selected < 0) throw Rejected(selected)
        return versions[selected]
    }
}
