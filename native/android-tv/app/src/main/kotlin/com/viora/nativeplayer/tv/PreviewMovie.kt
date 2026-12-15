package com.viora.nativeplayer.tv

import java.io.IOException
import java.net.HttpURLConnection
import java.net.Proxy
import java.net.URL
import org.json.JSONException
import org.json.JSONObject
import org.json.JSONTokener

/** An already selected synthetic source. Snapshot text is never interpreted as a URI. */
internal class PreviewMovie(
    private val itemId: String,
    private val port: Int,
    source: EmbySourceDecoder.Source,
) {
    private val url: String

    init {
        require(port in 1..65535) { "Invalid fixture port" }
        val key = Regex("[A-Za-z0-9_-]{1,128}")
        require(key.matches(itemId) && key.matches(source.version) && key.matches(source.session.orEmpty())) {
            "Invalid fixture item, version or session"
        }
        url = "http://127.0.0.1:$port/stream.mp4?MediaSourceId=${source.version}&PlaySessionId=${source.session}"
    }

    fun urlFor(row: CatalogRefresh.Row): String? =
        url.takeIf { row.type == "Movie" && row.id == itemId }

    // Worker only. The host, account and token are fixtures, never user input.
    // A failed read is not a known zero and must never replace saved progress.
    fun readResumeTicks(): Long {
        val connection = URL("http://127.0.0.1:$port/Users/viewer/Items/$itemId")
            .openConnection(Proxy.NO_PROXY) as HttpURLConnection
        return try {
            connection.instanceFollowRedirects = false
            connection.connectTimeout = 2_000
            connection.readTimeout = 2_000
            connection.setRequestProperty("X-Emby-Token", "fixture-only")
            if (connection.responseCode != 200) return -1L
            val body = ByteArray(1025)
            var size = 0
            connection.inputStream.use { input ->
                while (size < body.size) {
                    val count = input.read(body, size, body.size - size)
                    if (count <= 0) break
                    size += count
                }
            }
            if (size == body.size) return -1L
            val json = JSONTokener(String(body, 0, size, Charsets.UTF_8))
            val row = json.nextValue() as? JSONObject ?: return -1L
            if (json.nextClean() != '\u0000' || row.opt("Id") != itemId) return -1L
            when (val ticks = row.optJSONObject("UserData")?.opt("PlaybackPositionTicks")) {
                is Int -> ticks.toLong()
                is Long -> ticks
                else -> -1L
            }
        } catch (_: IOException) {
            -1L
        } catch (_: JSONException) {
            -1L
        } finally {
            connection.disconnect()
        }
    }
}
