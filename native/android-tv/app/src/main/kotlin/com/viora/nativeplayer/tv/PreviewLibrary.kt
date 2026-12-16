package com.viora.nativeplayer.tv

import android.util.JsonReader
import android.util.JsonToken
import android.util.Log
import java.io.IOException
import java.io.StringReader
import java.net.HttpURLConnection
import java.net.Proxy
import java.net.URL
import java.nio.ByteBuffer

/** Synthetic, loopback-only catalog. Each open starts a fresh login; tickets never reach disk or intents. */
internal class PreviewLibrary(private val port: Int) {
    init { require(port in 1..65535) }

    private class Session(val account: String, val ticket: String)
    private val key = Regex("[A-Za-z0-9_-]{1,128}")

    fun fetch(): CatalogSnapshotStore.Read {
        RustCore.checkAbi()
        var stage = "login"
        try {
            val session = login()
            stage = "views"
            val library = movieLibrary(session) ?: return CatalogSnapshotStore.Read.Ready(emptyList())
            val refresh = CatalogRefresh()
            var request = refresh.start(PREVIEW_CATALOG_SCOPE)
            repeat(10) {
                stage = "page offset=${request.offset}"
                val path = "/Users/${session.account}/Items?ParentId=$library&StartIndex=${request.offset}" +
                    "&Limit=100&EnableTotalRecordCount=true"
                val page = exchange(path, session.ticket, 256 * 1024) { status, body ->
                    EmbyCatalogDecoder.decode(status, body)
                }
                when (val result = refresh.accept(request, page)) {
                    is CatalogRefresh.Result.More -> request = result.request
                    is CatalogRefresh.Result.Published -> return CatalogSnapshotStore.Read.Ready(result.rows)
                    is CatalogRefresh.Result.Rejected -> {
                        Log.w("VioraTV", "preview_catalog_rejected $stage code=${result.code}")
                        return CatalogSnapshotStore.Read.Unreadable
                    }
                    CatalogRefresh.Result.Stale -> return CatalogSnapshotStore.Read.Unreadable
                }
            }
            Log.w("VioraTV", "preview_catalog_page_limit")
        } catch (e: IOException) {
            Log.w("VioraTV", "preview_catalog_transport stage=$stage code=${e.javaClass.simpleName}")
        } catch (_: IllegalArgumentException) {
            Log.w("VioraTV", "preview_catalog_invalid stage=$stage")
        } catch (_: IllegalStateException) {
            Log.w("VioraTV", "preview_catalog_invalid stage=$stage")
        }
        return CatalogSnapshotStore.Read.Unreadable
    }

    private fun login(): Session = exchange("/Users/AuthenticateByName", null, 32 * 1024) { _, body ->
        val json = JsonReader(StringReader(requireNotNull(body)))
        var account = ""
        var ticket = ""
        json.fields { field ->
            when (field) {
                "AccessToken" -> ticket = json.text()
                "User" -> json.fields { if (it == "Id") account = json.text() else json.skipValue() }
                else -> json.skipValue()
            }
        }
        // Only the fixed test account can own this catalog and the matching playback fixture.
        require(json.peek() == JsonToken.END_DOCUMENT && account == PreviewViewer.ORIGINAL.account && key.matches(ticket))
        Session(account, ticket)
    }

    // No implicit "first view": a missing movie library is empty, multiple choices require explicit selection.
    private fun movieLibrary(session: Session): String? =
        exchange("/Users/${session.account}/Views", session.ticket, 32 * 1024) { _, body ->
            val json = JsonReader(StringReader(requireNotNull(body)))
            val seen = mutableSetOf<String>()
            var total = -1
            var hasItems = false
            var movie: String? = null
            json.fields { field ->
                when (field) {
                    "TotalRecordCount" -> {
                        require(json.peek() == JsonToken.NUMBER)
                        total = json.nextString().toInt()
                    }
                    "Items" -> {
                        json.beginArray()
                        hasItems = true
                        while (json.hasNext()) {
                            var id = ""
                            var kind = ""
                            json.fields {
                                when (it) {
                                    "Id" -> id = json.text()
                                    "CollectionType" -> kind = json.text()
                                    else -> json.skipValue()
                                }
                            }
                            require(seen.size < 100 && key.matches(id) && seen.add(id) && kind.isNotBlank())
                            if (kind == "movies") {
                                require(movie == null)
                                movie = id
                            }
                        }
                        json.endArray()
                    }
                    else -> json.skipValue()
                }
            }
            require(json.peek() == JsonToken.END_DOCUMENT && hasItems && total == seen.size)
            movie
        }

    private fun JsonReader.text(): String {
        require(peek() == JsonToken.STRING)
        return nextString()
    }

    private inline fun JsonReader.fields(consume: (String) -> Unit) {
        val names = mutableSetOf<String>()
        beginObject()
        while (hasNext()) {
            val field = nextName()
            require(names.add(field) && field != "ErrorCode")
            consume(field)
        }
        endObject()
    }

    private fun <T> exchange(path: String, token: String?, limit: Int, decode: (Int, String?) -> T): T {
        val connection = URL("http://127.0.0.1:$port$path").openConnection(Proxy.NO_PROXY) as HttpURLConnection
        try {
            connection.instanceFollowRedirects = false
            connection.connectTimeout = 2_000
            connection.readTimeout = 2_000
            connection.setRequestProperty("X-Emby-Authorization",
                "MediaBrowser Client=\"Viora\", Device=\"TV\", DeviceId=\"fixture-tv\", Version=\"1\"")
            if (token == null) {
                require(path == "/Users/AuthenticateByName")
                val payload = """{"Username":"fixture-user","Pw":"fixture-password"}""".toByteArray()
                connection.requestMethod = "POST"
                connection.setRequestProperty("Content-Type", "application/json")
                connection.setFixedLengthStreamingMode(payload.size)
                connection.doOutput = true
                connection.outputStream.use { it.write(payload) }
            } else {
                connection.setRequestProperty("X-Emby-Token", token)
            }
            val status = connection.responseCode
            if (status != 200) {
                Log.w("VioraTV", "preview_catalog_http status=$status")
                return decode(status, null)
            }
            val bytes = ByteArray(limit + 1)
            var size = 0
            connection.inputStream.use { input ->
                while (size < bytes.size) {
                    val count = input.read(bytes, size, bytes.size - size)
                    if (count <= 0) break
                    size += count
                }
            }
            require(size <= limit)
            return decode(status, Charsets.UTF_8.newDecoder().decode(ByteBuffer.wrap(bytes, 0, size)).toString())
        } finally {
            connection.disconnect()
        }
    }
}
