package com.viora.nativeplayer.tv

import java.io.IOException
import java.net.HttpURLConnection
import java.net.Proxy
import java.net.URL
import org.json.JSONException
import org.json.JSONObject
import org.json.JSONTokener

/** Fixed test identities only. A ticket is never accepted for a different account path. */
internal enum class PreviewViewer(val account: String, val ticket: String) {
    ORIGINAL("viewer", "fixture-only"),
    REOPENED("viewer", "fixture-viewer-reopened"),
    OTHER("guest", "fixture-guest"),
    MISMATCHED("guest", "fixture-viewer-reopened"),
}

/** An already selected synthetic source. Snapshot text is never interpreted as a URI. */
internal class PreviewMovie @JvmOverloads constructor(
    private val itemId: String,
    private val port: Int,
    private val source: EmbySourceDecoder.Source,
    private val viewer: PreviewViewer = PreviewViewer.ORIGINAL,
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

    enum class StopResult { ACKNOWLEDGED, POSITION_OBSERVED, REJECTED, UNKNOWN }

    // Never repeat a POST. A readback can observe the desired state, not attribute the write.
    fun reportStopped(positionMs: Long): StopResult {
        if (positionMs <= 0L || positionMs > Long.MAX_VALUE / 10_000L) return StopResult.REJECTED
        val body = JSONObject().put("ItemId", itemId).put("MediaSourceId", source.version)
            .put("PlaySessionId", source.session).put("PositionTicks", positionMs * 10_000L)
            .toString().toByteArray(Charsets.UTF_8)
        val connection = URL("http://127.0.0.1:$port/Sessions/Playing/Stopped")
            .openConnection(Proxy.NO_PROXY) as HttpURLConnection
        try {
            connection.instanceFollowRedirects = false
            connection.connectTimeout = 2_000
            connection.readTimeout = 2_000
            connection.requestMethod = "POST"
            connection.setRequestProperty("X-Emby-Token", viewer.ticket)
            connection.setRequestProperty("Content-Type", "application/json")
            connection.setFixedLengthStreamingMode(body.size)
            connection.doOutput = true
            connection.outputStream.use { it.write(body) }
            val status = connection.responseCode
            if (status == 204) return StopResult.ACKNOWLEDGED
            if (status in 400..499) {
                android.util.Log.w("VioraTV", "preview_stop_rejected status=$status")
                return StopResult.REJECTED
            }
        } catch (_: IOException) {
            // The peer may have committed the write before disconnecting.
        } finally {
            connection.disconnect()
        }
        if (readResumeTicks() == positionMs * 10_000L) return StopResult.POSITION_OBSERVED
        android.util.Log.w("VioraTV", "preview_stop_unconfirmed")
        return StopResult.UNKNOWN
    }

    // Worker only. The host, account and token are fixtures, never user input.
    // A failed read is not a known zero and must never replace saved progress.
    fun readResumeTicks(): Long {
        val connection = URL("http://127.0.0.1:$port/Users/${viewer.account}/Items/$itemId")
            .openConnection(Proxy.NO_PROXY) as HttpURLConnection
        return try {
            connection.instanceFollowRedirects = false
            connection.connectTimeout = 2_000
            connection.readTimeout = 2_000
            connection.setRequestProperty("X-Emby-Token", viewer.ticket)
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
