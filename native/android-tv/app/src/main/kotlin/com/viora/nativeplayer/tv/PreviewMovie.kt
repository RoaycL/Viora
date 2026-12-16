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

/** Fixed debug-only network source; never interpreted from an intent or snapshot. */
internal class PreviewLibrary(private val port: Int) {
    init { require(port in 1..65535) }

    fun fetch(): CatalogSnapshotStore.Read {
        RustCore.checkAbi()
        val refresh = CatalogRefresh()
        var request = refresh.start(PREVIEW_CATALOG_SCOPE)
        repeat(10) {
            when (val result = refresh.accept(request, page(request.offset))) {
                is CatalogRefresh.Result.More -> request = result.request
                is CatalogRefresh.Result.Published -> return CatalogSnapshotStore.Read.Ready(result.rows)
                is CatalogRefresh.Result.Rejected -> {
                    android.util.Log.w("VioraTV", "preview_catalog_rejected offset=${request.offset} code=${result.code}")
                    return CatalogSnapshotStore.Read.Unreadable
                }
                CatalogRefresh.Result.Stale -> return CatalogSnapshotStore.Read.Unreadable
            }
        }
        return CatalogSnapshotStore.Read.Unreadable
    }

    private fun page(offset: Int): CatalogRefresh.Page {
        val target = "http://127.0.0.1:$port/Users/viewer/Items?" +
            "ParentId=preview&StartIndex=$offset&Limit=100&EnableTotalRecordCount=true"
        val connection = URL(target).openConnection(Proxy.NO_PROXY) as HttpURLConnection
        return try {
            connection.instanceFollowRedirects = false
            connection.connectTimeout = 2_000
            connection.readTimeout = 2_000
            connection.setRequestProperty("X-Emby-Token", PreviewViewer.ORIGINAL.ticket)
            val status = connection.responseCode
            if (status != 200) {
                android.util.Log.w("VioraTV", "preview_catalog_http offset=$offset status=$status")
                return EmbyCatalogDecoder.decode(status, null)
            }
            val body = ByteArray(256 * 1024 + 1)
            var size = 0
            connection.inputStream.use { input ->
                while (size < body.size) {
                    val read = input.read(body, size, body.size - size)
                    if (read <= 0) break
                    size += read
                }
            }
            EmbyCatalogDecoder.decode(status, if (size < body.size) String(body, 0, size, Charsets.UTF_8) else null)
        } catch (error: IOException) {
            android.util.Log.w("VioraTV", "preview_catalog_transport offset=$offset code=${error.javaClass.simpleName}")
            EmbyCatalogDecoder.decode(503, null)
        } catch (_: LinkageError) {
            CatalogRefresh.Page(503, null, null)
        } finally {
            connection.disconnect()
        }
    }
}

/** The debug catalog binds an item/version choice, never a playback session or arbitrary URL. */
internal class PreviewSelection(
    private val itemId: String,
    private val port: Int,
    private val version: String,
    private val viewer: PreviewViewer,
) {
    private val key = Regex("[A-Za-z0-9_-]{1,128}")

    init {
        require(port in 1..65535 && key.matches(itemId) && key.matches(version))
    }

    fun matches(row: CatalogRefresh.Row): Boolean = row.type == "Movie" && row.id == itemId

    // Worker only. The call negotiates an exact version before looking up progress.
    fun resolve(): PreviewMovie? {
        val connection = URL("http://127.0.0.1:$port/Items/$itemId/PlaybackInfo")
            .openConnection(Proxy.NO_PROXY) as HttpURLConnection
        return try {
            connection.instanceFollowRedirects = false
            connection.connectTimeout = 2_000
            connection.readTimeout = 2_000
            connection.requestMethod = "POST"
            connection.setRequestProperty("X-Emby-Token", viewer.ticket)
            if (connection.responseCode != 200) return null
            val data = ByteArray(64 * 1024 + 1)
            var size = 0
            connection.inputStream.use { input ->
                while (size < data.size) {
                    val read = input.read(data, size, data.size - size)
                    if (read <= 0) break
                    size += read
                }
            }
            if (size == data.size) return null
            val source = EmbySourceDecoder.decode(200, String(data, 0, size, Charsets.UTF_8), version)
            if (source.version != version || !key.matches(source.session.orEmpty())) return null
            PreviewMovie(itemId, port, source, viewer)
        } catch (_: IOException) {
            null
        } catch (_: EmbySourceDecoder.Rejected) {
            null
        } catch (_: LinkageError) {
            android.util.Log.w("VioraTV", "preview_playback_info_core_unavailable")
            null
        } finally {
            connection.disconnect()
        }
    }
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
