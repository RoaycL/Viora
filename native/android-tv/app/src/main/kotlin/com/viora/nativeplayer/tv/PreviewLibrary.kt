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

    class Loaded(val snapshot: CatalogSnapshotStore.Read, val choice: PreviewSelection? = null)
    private val key = Regex("[A-Za-z0-9_-]{1,128}")

    fun fetch(): Loaded {
        RustCore.checkAbi()
        var stage = "login"
        try {
            val session = login()
            stage = "views"
            val library = movieLibrary(session) ?: return Loaded(CatalogSnapshotStore.Read.Ready(emptyList()))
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
                    is CatalogRefresh.Result.Published -> {
                        // This fixture has one known playable sample. Neither a snapshot nor an
                        // arbitrary catalog row can choose the media URL or substitute a version.
                        val choice = PreviewSelection("movie", port, "second", session)
                        return Loaded(CatalogSnapshotStore.Read.Ready(result.rows), choice.takeIf { pick ->
                            result.rows.any(pick::matches)
                        })
                    }
                    is CatalogRefresh.Result.Rejected -> {
                        Log.w("VioraTV", "preview_catalog_rejected $stage code=${result.code}")
                        return Loaded(CatalogSnapshotStore.Read.Unreadable)
                    }
                    CatalogRefresh.Result.Stale -> return Loaded(CatalogSnapshotStore.Read.Unreadable)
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
        return Loaded(CatalogSnapshotStore.Read.Unreadable)
    }

    data class ResumeRow(val item: CatalogRefresh.Row, val positionMs: Long, val durationMs: Long)
    class ResumeFeed(val rows: List<ResumeRow>, val choice: PreviewSelection?)

    // Worker only. Null means the whole read failed, never an authoritative empty feed.
    // No per-row progress requests or playback negotiation until an explicit selection.
    fun fetchResume(): ResumeFeed? {
        RustCore.checkAbi()
        var stage = "login"
        try {
            val session = login()
            stage = "items"
            val path = "/Users/${session.account}/Items/Resume?Limit=20&MediaTypes=Video" +
                "&Fields=UserData,UserDataPlayCount,UserDataLastPlayedDate"
            val rows = exchange(path, session.ticket, 256 * 1024) { status, body ->
                resumeRows(session.account, status, body)
            } ?: return null
            val choice = PreviewSelection("movie", port, "second", session)
            return ResumeFeed(rows, choice.takeIf { pick -> rows.any { pick.matches(it.item) } })
        } catch (e: IOException) {
            Log.w("VioraTV", "preview_resume_transport stage=$stage code=${e.javaClass.simpleName}")
        } catch (_: IllegalArgumentException) {
            Log.w("VioraTV", "preview_resume_invalid stage=$stage")
        } catch (_: IllegalStateException) {
            Log.w("VioraTV", "preview_resume_invalid stage=$stage")
        }
        return null
    }

    private fun resumeRows(account: String, status: Int, body: String?): List<ResumeRow>? {
        val rows = mutableListOf<ResumeRow>()
        var total = -1
        var count = -1
        if (body != null) {
            val json = JsonReader(StringReader(body))
            json.fields { field ->
                when (field) {
                    "UserId" -> require(json.text() == account)
                    "TotalRecordCount" -> {
                        require(json.peek() == JsonToken.NUMBER)
                        total = json.nextString().toInt()
                    }
                    "Items" -> {
                        val seen = mutableSetOf<String>()
                        json.beginArray()
                        while (json.hasNext()) {
                            require(seen.size < 20)
                            json.resumeRow(account, seen)?.let(rows::add)
                        }
                        json.endArray()
                        count = seen.size // Validate the unfiltered page, including finished items.
                    }
                    else -> json.skipValue()
                }
            }
            require(json.peek() == JsonToken.END_DOCUMENT)
        }
        val code = RustCore.resumeFeedShape(status, total, count)
        if (code != 0) {
            Log.w("VioraTV", "preview_resume_rejected status=$status code=$code")
            return null
        }
        return java.util.Collections.unmodifiableList(rows)
    }

    private fun JsonReader.resumeRow(account: String, seen: MutableSet<String>): ResumeRow? {
        var id = ""
        var title = ""
        var type = ""
        var runtime = -1L
        var ticks = -1L
        var played: Boolean? = null
        fields { field ->
            when (field) {
                "UserId" -> require(text() == account)
                "Id" -> id = text()
                "Name" -> title = text()
                "Type" -> type = text()
                "RunTimeTicks" -> runtime = integerTicks()
                "UserData" -> fields {
                    when (it) {
                        "UserId" -> require(text() == account)
                        "PlaybackPositionTicks" -> ticks = integerTicks()
                        "Played" -> {
                            require(peek() == JsonToken.BOOLEAN)
                            played = nextBoolean()
                        }
                        else -> skipValue()
                    }
                }
                else -> skipValue()
            }
        }
        require(key.matches(id) && seen.add(id) && (type == "Movie" || type == "Episode"))
        require(title.isNotBlank() && title.length <= 1024 && title.none { it.isISOControl() } &&
            Charsets.UTF_8.newEncoder().canEncode(title))
        require(runtime >= 10_000L && ticks in 0L..runtime)
        if (requireNotNull(played) || ticks == 0L) return null
        val durationMs = runtime / 10_000L
        val positionMs = RustCore.providerResumeMs(ticks, durationMs, true)
        require(positionMs > 0L)
        return ResumeRow(CatalogRefresh.Row(id, title, type), positionMs, durationMs)
    }

    private fun JsonReader.integerTicks(): Long {
        require(peek() == JsonToken.NUMBER)
        return nextString().toLong()
    }

    private fun login(): PreviewIdentity = exchange("/Users/AuthenticateByName", null, 32 * 1024) { _, body ->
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
        require(json.peek() == JsonToken.END_DOCUMENT && account == "viewer" && key.matches(ticket))
        PreviewIdentity(account, ticket)
    }

    // No implicit "first view": a missing movie library is empty, multiple choices require explicit selection.
    private fun movieLibrary(session: PreviewIdentity): String? =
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
