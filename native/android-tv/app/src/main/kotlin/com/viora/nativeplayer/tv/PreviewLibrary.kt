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

    class History(val resume: ResumeFeed?, val played: List<CatalogRefresh.Row>?)
    private class Unauthorized : IllegalArgumentException()

    // A new login revokes the previous ticket. Get both windows under one login,
    // never turn a failed section into an authoritative empty list.
    fun fetchHistory(): History? {
        RustCore.checkAbi()
        return try {
            val session = section("login") { login() } ?: return null
            val resume = section("resume") {
                val seen = mutableSetOf<String>()
                val rows = historyPage(session, resume = true).mapNotNull { entry ->
                    entry.bookmark()?.takeIf { entry.identity == null || seen.add(entry.identity) }
                }
                val choice = PreviewSelection("movie", port, "second", session)
                ResumeFeed(rows, choice.takeIf { pick -> rows.any { pick.matches(it.item) } })
            }
            val played = section("played") {
                historyPage(session, resume = false).onEach { require(it.played) }
                    .distinctBy { requireNotNull(it.identity) }.map { it.item }
            }
            History(resume, played)
        } catch (_: Unauthorized) {
            Log.w("VioraTV", "preview_history_identity_rejected")
            null
        }
    }

    private inline fun <T> section(name: String, read: () -> T): T? {
        try {
            return read()
        } catch (e: Unauthorized) {
            throw e
        } catch (e: IOException) {
            Log.w("VioraTV", "preview_history_transport section=$name code=${e.javaClass.simpleName}")
        } catch (_: IllegalArgumentException) {
            Log.w("VioraTV", "preview_history_invalid section=$name")
        } catch (_: IllegalStateException) {
            Log.w("VioraTV", "preview_history_invalid section=$name")
        }
        return null
    }

    private fun historyPage(session: PreviewIdentity, resume: Boolean): List<HistoryEntry> {
        val path = if (resume) "Items/Resume?Limit=20&MediaTypes=Video" +
            "&Fields=UserData,UserDataPlayCount,UserDataLastPlayedDate"
        else "Items?Recursive=true&IncludeItemTypes=Movie,Episode&Filters=IsPlayed" +
            "&StartIndex=0&Limit=60&SortBy=DatePlayed&SortOrder=Descending" +
            "&Fields=UserData,ProviderIds,ProductionYear,SeriesName,SeriesId"
        return exchange("/Users/${session.account}/$path", session.ticket, 256 * 1024) { status, body ->
            if (status == 401 || status == 403) throw Unauthorized()
            val json = JsonReader(StringReader(requireNotNull(body)))
            val rows = mutableListOf<HistoryEntry>()
            val seen = mutableSetOf<String>()
            var total = -1
            var count = -1
            json.fields { field ->
                when (field) {
                    "UserId" -> json.checkAccount(session.account)
                    "TotalRecordCount" -> {
                        require(json.peek() == JsonToken.NUMBER)
                        total = json.nextString().toInt()
                    }
                    "Items" -> {
                        json.beginArray()
                        while (json.hasNext()) {
                            require(rows.size < (if (resume) 20 else 60))
                            val entry = json.historyRow(session.account)
                            require(seen.add(entry.item.id))
                            rows.add(entry)
                        }
                        json.endArray()
                        count = rows.size // Validate the raw page, before filtering or grouping.
                    }
                    else -> json.skipValue()
                }
            }
            require(json.peek() == JsonToken.END_DOCUMENT)
            if (resume) require(RustCore.resumeFeedShape(status, total, count) == 0)
            else require(RustCore.catalogPage(status, 0, -1, total, count) >= 0)
            rows
        }
    }

    private class HistoryEntry(
        val item: CatalogRefresh.Row,
        val identity: String?,
        val played: Boolean,
        val runtime: Long,
        val ticks: Long,
    ) {
        fun bookmark(): ResumeRow? {
            require(runtime >= 10_000L && ticks in 0L..runtime)
            if (played || ticks == 0L) return null
            val durationMs = runtime / 10_000L
            val positionMs = RustCore.providerResumeMs(ticks, durationMs, true)
            require(positionMs > 0L)
            return ResumeRow(item, positionMs, durationMs)
        }
    }

    private fun JsonReader.checkAccount(account: String) {
        if (text() != account) throw Unauthorized()
    }

    private fun JsonReader.historyRow(account: String): HistoryEntry {
        var id = ""
        var title = ""
        var type = ""
        var runtime = -1L
        var ticks = -1L
        var played: Boolean? = null
        var year: Int? = null
        var seriesName: String? = null
        var seriesId: String? = null
        val providers = mutableMapOf<String, String>()
        fields { field ->
            when (field) {
                "UserId" -> checkAccount(account)
                "Id" -> id = text()
                "Name" -> title = text()
                "Type" -> type = text()
                "RunTimeTicks" -> runtime = integerTicks()
                "ProductionYear" -> {
                    require(peek() == JsonToken.NUMBER)
                    year = nextString().toInt().also { require(it in 1..9999) }
                }
                "SeriesName" -> if (peek() == JsonToken.NULL) nextNull() else {
                    seriesName = text().also { require(it.isEmpty() || validName(it)) }
                }
                "SeriesId" -> if (peek() == JsonToken.NULL) nextNull() else {
                    seriesId = text().also { require(key.matches(it)) }
                }
                "ProviderIds" -> fields {
                    val source = it.lowercase()
                    if (source == "tmdb" || source == "imdb" || source == "tvdb") {
                        val value = text()
                        require(value.isEmpty() || key.matches(value))
                        require(providers.put(source, value) == null)
                    } else skipValue()
                }
                "UserData" -> fields {
                    when (it) {
                        "UserId" -> checkAccount(account)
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
        require(key.matches(id) && validName(title) && (type == "Movie" || type == "Episode"))
        val item = CatalogRefresh.Row(id, title, type)
        return HistoryEntry(item, historyIdentity(item, providers, year, seriesName, seriesId),
            requireNotNull(played), runtime, ticks)
    }

    private fun validName(title: String) = title.isNotBlank() && title.length <= 1024 &&
        title.none { it.isISOControl() } && Charsets.UTF_8.newEncoder().canEncode(title)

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
