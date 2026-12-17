package com.viora.nativeplayer.tv

import com.google.gson.Strictness
import com.google.gson.stream.JsonReader
import com.google.gson.stream.JsonToken
import com.google.gson.stream.JsonWriter
import java.io.ByteArrayOutputStream
import java.io.StringReader
import java.nio.ByteBuffer
import java.util.Locale
import okhttp3.HttpUrl

/** No network authority here: provider planners return only origin-relative targets. */
internal object ProviderPaths {
    init { RustCore.checkAbi() }

    private external fun target(provider: Int, step: Int, prefix: ByteArray, user: ByteArray?): ByteArray?

    private external fun playbackMetadataTarget(provider: Int, prefix: ByteArray, user: ByteArray, item: ByteArray): ByteArray?
    private external fun directMp4Path(provider: Int, prefix: ByteArray, item: ByteArray): ByteArray?
    private external fun catalogItemsTarget(provider: Int, prefix: ByteArray, user: ByteArray, library: ByteArray, offset: Int): ByteArray?
    private val metadataQuery = Regex("""UserId=(?:[A-Za-z0-9_.~-]|%[0-9A-F]{2})+&IsPlayback=false&AutoOpenLiveStream=false""")

    class Route(val provider: Int, val origin: HttpUrl, val prefix: ByteArray) {
        fun publicInfo() = url(0)
        fun login() = url(1)
        fun views(user: String) = url(2, user)

        fun playbackMetadata(user: String, item: ByteArray): HttpUrl {
            val planned = playbackMetadataTarget(provider, prefix, user.toByteArray(), item)?.decodeToString()
                ?: reject(Problem.INPUT)
            val split = planned.indexOf('?')
            if (split < 0) reject(Problem.MALFORMED)
            val path = planned.substring(0, split)
            val query = planned.substring(split + 1)
            if (!path.endsWith("/PlaybackInfo") || !metadataQuery.matches(query)) reject(Problem.MALFORMED)
            val url = origin.newBuilder().encodedPath(path).encodedQuery(query).build()
            if (url.encodedPath != path || url.encodedQuery != query) reject(Problem.MALFORMED)
            return url
        }

        fun fixtureProgress(user: String, item: ByteArray): HttpUrl {
            val target = FixtureProgressNative.target(provider, prefix, user.toByteArray(), item)
                ?.decodeToString() ?: reject(Problem.INPUT)
            val split = target.indexOf('?')
            if (split < 0 || '#' in target) reject(Problem.MALFORMED)
            val path = target.substring(0, split)
            val query = target.substring(split + 1)
            val fields = if (provider == 1) "UserData,UserDataPlayCount,UserDataLastPlayedDate" else "UserData"
            if (query != "Fields=$fields") reject(Problem.MALFORMED)
            val result = origin.newBuilder().encodedPath(path).encodedQuery(query).build()
            if (result.encodedPath != path || result.encodedQuery != query) reject(Problem.MALFORMED)
            return result
        }

        fun catalogItems(user: String, library: String, offset: Int): HttpUrl {
            val written = catalogItemsTarget(provider, prefix, user.toByteArray(), library.toByteArray(), offset)
                ?: reject(Problem.MALFORMED)
            val target = written.decodeToString()
            val split = target.indexOf('?')
            if (split < 0 || target.indexOf('?', split + 1) >= 0 || '#' in target) reject(Problem.MALFORMED)
            val path = target.substring(0, split)
            val query = target.substring(split + 1)
            if (!path.endsWith("/Items")) reject(Problem.MALFORMED)
            val result = origin.newBuilder().encodedPath(path).encodedQuery(query).build()
            if (result.encodedPath != path || result.encodedQuery != query) reject(Problem.MALFORMED)
            return result
        }

        fun fixtureMedia(item: ByteArray, source: String): HttpUrl {
            val path = directMp4Path(provider, prefix, item)?.decodeToString() ?: reject(Problem.INPUT)
            if (!path.endsWith("/stream.mp4") || '?' in path || '#' in path) reject(Problem.MALFORMED)
            val result = origin.newBuilder().encodedPath(path)
                .addQueryParameter("Static", "true").addQueryParameter("MediaSourceId", source).build()
            if (result.encodedPath != path) reject(Problem.MALFORMED)
            return result
        }

        private fun url(step: Int, user: String? = null): HttpUrl {
            val path = target(provider, step, prefix, user?.toByteArray())?.decodeToString()
                ?: reject(if (user == null) Problem.ENDPOINT else Problem.MALFORMED)
            return origin.newBuilder().encodedPath(path).build()
        }
    }
}

// The existing test/Debug shim is linked separately from the Release Rust library.
private object FixtureProgressNative {
    private external fun progressTarget(provider: Int, prefix: ByteArray, user: ByteArray, item: ByteArray): ByteArray?

    fun target(provider: Int, prefix: ByteArray, user: ByteArray, item: ByteArray): ByteArray? =
        try {
            VerifiedRepresentationNative.requireBridge()
            progressTarget(provider, prefix, user, item)
        } catch (_: LinkageError) {
            reject(Problem.UNAVAILABLE)
        }
}

/** Account + item evidence only; none of these values grants seek authority. */
internal sealed interface ObservedProgress {
    data object Unavailable : ObservedProgress
    data object ExplicitStart : ObservedProgress
    data class PositiveTicks(val ticks: Long) : ObservedProgress
}

/** Stable categories only. Never include a throwable, URL, identity or server text. */
internal enum class Problem {
    ENDPOINT, INPUT, STALE, WRONG_PROVIDER, WRONG_IDENTITY, REJECTED, REDIRECT,
    MALFORMED, TOO_LARGE, TIMED_OUT, TLS, UNAVAILABLE, NO_SELECTION, NOT_DIRECT,
}

internal class ProviderFailure(val problem: Problem) : Exception(problem.name)
internal fun reject(problem: Problem): Nothing = throw ProviderFailure(problem)

internal object ProviderWire {
    private val token = Regex("[A-Za-z0-9._~+/=-]{1,2048}")

    fun loginPayload(username: String, password: CharArray): ByteArray {
        if (username.length > 256 || password.size > 1024 || username.isBlank() || username != username.trim() ||
            username.any(Char::isISOControl) || username.toByteArray().size > 256 || !validText(username) ||
            !Charsets.UTF_8.newEncoder().canEncode(java.nio.CharBuffer.wrap(password))) reject(Problem.INPUT)
        val out = ByteArrayOutputStream()
        JsonWriter(out.writer(Charsets.UTF_8)).use {
            it.beginObject().name("Username").value(username).name("Pw").value(password.concatToString()).endObject()
        }
        return out.toByteArray()
    }

    fun server(bytes: ByteArray, provider: Int): String = decode(bytes) { json ->
        var product: String? = null
        var id: String? = null
        var asserted: String? = null
        json.fields { key ->
            when (key) {
                "ProductName" -> product = json.text()
                "Id" -> id = json.id()
                "ServerId" -> asserted = json.id()
                else -> json.skipValue()
            }
        }
        require(product != null && id != null)
        match(asserted == null || asserted == id)
        val expected = if (provider == 1) "Emby Server" else "Jellyfin Server"
        if (!expected.equals(product, true)) reject(Problem.WRONG_PROVIDER)
        checkNotNull(id)
    }

    class Login(val user: String, val token: String)

    fun account(bytes: ByteArray, server: String, username: String): Login = decode(bytes) { json ->
        var user: String? = null
        var credential: String? = null
        val asserted = mutableSetOf<String>()
        json.fields { key ->
            when (key) {
                "AccessToken" -> credential = json.text().also { require(token.matches(it)) }
                "User" -> json.fields { field ->
                    when (field) {
                        "Id" -> user = json.id()
                        "Name" -> match(json.text().equals(username, true))
                        else -> json.scope(field, server, asserted)
                    }
                }
                "SessionInfo" -> json.fields { json.scope(it, server, asserted) }
                else -> json.scope(key, server, asserted)
            }
        }
        val confirmed = checkNotNull(user)
        match(asserted.all { it == confirmed })
        Login(confirmed, checkNotNull(credential))
    }

    fun views(bytes: ByteArray, server: String, user: String): Int = decode(bytes) { json ->
        val ids = mutableSetOf<String>()
        val asserted = mutableSetOf<String>()
        var hasItems = false
        var total: Int? = null
        json.fields { key ->
            when (key) {
                "Items" -> {
                    json.beginArray()
                    hasItems = true
                    while (json.hasNext()) {
                        require(ids.size < 100)
                        var id: String? = null
                        json.fields { field ->
                            if (field == "Id") id = json.id() else json.scope(field, server, asserted)
                        }
                        require(ids.add(checkNotNull(id)))
                    }
                    json.endArray()
                }
                "TotalRecordCount" -> {
                    require(json.peek() == JsonToken.NUMBER)
                    total = json.nextString().toInt()
                }
                else -> json.scope(key, server, asserted)
            }
        }
        match(asserted.all { it == user })
        require(hasItems && (total == null || total == ids.size))
        ids.size
    }



    class CatalogPage(val total: Int, val rows: List<CatalogRefresh.Row>)

    fun catalogViews(bytes: ByteArray, server: String, user: String): List<CatalogRefresh.Row> {
        val page = catalogRows(bytes, server, user, parent = null, offset = 0)
        if (page.total != page.rows.size) reject(Problem.MALFORMED)
        return page.rows
    }

    fun catalogItems(bytes: ByteArray, server: String, user: String, parent: String, offset: Int): CatalogPage =
        catalogRows(bytes, server, user, parent, offset)

    private fun catalogRows(bytes: ByteArray, server: String, user: String, parent: String?, offset: Int) =
        decode(bytes) { json ->
            val scope = Scope(server, user, null)
            var total: Int? = null
            var start: Int? = null
            var rows: List<CatalogRefresh.Row>? = null
            val ids = HashSet<String>()
            json.fields(allowErrorFields = true) { name ->
                when (val key = name.lowercase(Locale.ROOT)) {
                    "totalrecordcount" -> total = json.nonnegativeNumber()
                    "startindex" -> start = json.nonnegativeNumber()
                    "items" -> {
                        val page = ArrayList<CatalogRefresh.Row>()
                        json.beginArray()
                        while (json.hasNext()) {
                            require(page.size < 100)
                            val row = json.catalogRow(scope, parent)
                            require(ids.add(row.id))
                            page.add(row)
                        }
                        json.endArray()
                        rows = page
                    }
                    else -> json.catalogField(key, scope, parent, 2)
                }
            }
            require(start == offset && total != null && rows != null)
            CatalogPage(checkNotNull(total), checkNotNull(rows))
        }

    private fun JsonReader.catalogField(key: String, scope: Scope, parent: String?, depth: Int) {
        if (key == "parentid" && parent != null) match(id() == parent)
        else inspectField(key, scope, depth)
    }

    private fun JsonReader.catalogRow(scope: Scope, parent: String?): CatalogRefresh.Row {
        var id: String? = null
        var name: String? = null
        var rowType: String? = null
        var assertedId: String? = null
        fields(allowErrorFields = true) { nameKey ->
            when (val key = nameKey.lowercase(Locale.ROOT)) {
                "id" -> id = id()
                "name" -> name = label()
                "type" -> rowType = text()
                "itemid" -> assertedId = id()
                else -> catalogField(key, scope, parent, 4)
            }
        }
        val row = CatalogRefresh.Row(checkNotNull(id), checkNotNull(name),
            if (parent == null) "View" else checkNotNull(rowType))
        match(assertedId == null || assertedId == row.id)
        if (parent != null) {
            require(row.type == "Movie" || row.type == "Series")
            // Items must remain valid path segments when used for metadata.
            require(row.id != "." && row.id != ".." && row.id.none { it in "/\\%" })
        }
        return row
    }

    private fun JsonReader.label() = text().also {
        require(it.length in 1..1024 && it.isNotBlank() && !it.any(Char::isISOControl))
    }

    private fun JsonReader.nonnegativeNumber(): Int {
        require(peek() == JsonToken.NUMBER)
        val digits = nextString()
        require(digits.all { it in '0'..'9' })
        return digits.toInt()
    }

    fun progress(bytes: ByteArray, server: String, user: String, item: String, source: String): ObservedProgress =
        decode(bytes) { json ->
            val scope = Scope(server, user, item, source)
            var ticks: Long? = null
            var rowPlayed: Boolean? = null
            var dataPlayed: Boolean? = null
            // Error/ErrorCode are invalid response-schema keys in either
            // object, even when the provider presents an empty/null value.
            json.fields { name ->
                when (val key = name.lowercase(Locale.ROOT)) {
                    "id" -> match(json.id() == item)
                    "played" -> rowPlayed = json.bool()
                    "userdata" -> if (json.peek() == JsonToken.NULL) {
                        json.nextNull()
                    } else {
                        json.fields { dataName ->
                            when (val dataKey = dataName.lowercase(Locale.ROOT)) {
                                "playbackpositionticks" -> ticks = json.explicitProgressTicks()
                                "played" -> dataPlayed = json.bool()
                                // UserData.Id isn't the media item's ID.
                                else -> json.inspectField(dataKey, scope, 3)
                            }
                        }
                    }
                    else -> json.inspectField(key, scope, 2)
                }
            }
            require(rowPlayed == null || dataPlayed == null || rowPlayed == dataPlayed)
            val value = ticks ?: return@decode ObservedProgress.Unavailable
            require((rowPlayed != true && dataPlayed != true) || value == 0L)
            if (value == 0L) ObservedProgress.ExplicitStart else ObservedProgress.PositiveTicks(value)
        }

    private fun JsonReader.explicitProgressTicks(): Long? {
        if (peek() == JsonToken.NULL) {
            nextNull()
            return null
        }
        require(peek() == JsonToken.NUMBER)
        val raw = nextString()
        require(raw.length in 1..19 && raw.all { it in '0'..'9' })
        return checkNotNull(raw.toLongOrNull())
    }

    fun playbackPayload(user: String): ByteArray {
        val out = ByteArrayOutputStream()
        JsonWriter(out.writer(Charsets.UTF_8)).use {
            it.beginObject().name("UserId").value(user).endObject()
        }
        return out.toByteArray()
    }

    fun selection(value: String): ByteArray {
        if (value.length > 256 || !validId(value)) reject(Problem.INPUT)
        return value.toByteArray()
    }

    // Validate all sources and the complete JSON before accepting the exact
    // requested one. A safe sibling source never substitutes for the selection.
    fun playback(bytes: ByteArray, server: String, user: String, item: String, requested: String) {
        val rows = playbackSources(bytes, server, user, item)
        val exact = rows.indexOfFirst { it.id == requested }
        if (RustCore.embySelect(200, 0, rows.size, exact) != exact || exact < 0) reject(Problem.NO_SELECTION)
        if (!rows[exact].direct) reject(Problem.NOT_DIRECT)
    }

    // Decoder metadata, never transport authority. Only the owner actor may
    // bind a version ID into a version handle after publishing the complete set.
    fun playbackSources(bytes: ByteArray, server: String, user: String, item: String): List<Source> =
        decode(bytes) { json ->
            val scope = Scope(server, user, item)
            var session = false
            var sources = false
            val ids = HashSet<String>()
            val rows = ArrayList<Source>()
            json.fields(allowErrorFields = true) { name ->
                when (val key = name.lowercase(Locale.ROOT)) {
                    "playsessionid" -> { json.id(); session = true }
                    "mediasources" -> {
                        sources = true
                        json.beginArray()
                        while (json.hasNext()) {
                            require(rows.size < 32)
                            val row = json.source(scope)
                            require(ids.add(row.id))
                            rows.add(row)
                        }
                        json.endArray()
                    }
                    else -> json.inspectField(key, scope, 2)
                }
            }
            require(sources && session)
            rows
        }

    private class Scope(val server: String, val user: String, val item: String?, val source: String? = null)
    class Source(val id: String, val name: String?, val direct: Boolean)

    private val barriers = setOf(
        "isremote", "isexternal", "islivestream", "isinfinitestream", "requiresopening", "requiresclosing",
        "requireslooping", "requiresprobing",
    )
    private val credentials = setOf(
        "opentoken", "livestreamid", "token", "accesstoken", "apikey", "api_key", "authorization",
        "x-emby-token", "x-emby-authorization", "headers", "httpheaders", "requiredhttpheaders",
        "requiredheaders", "cookie", "cookies",
    )

    private fun JsonReader.source(scope: Scope): Source {
        var id: String? = null
        var sourceLabel: String? = null
        var file = false
        var mp4 = false
        var supported = false
        var blocked = false
        var hasVideo = false
        var hasAudio = false
        fields(allowErrorFields = true) { name ->
            when (val key = name.lowercase(Locale.ROOT)) {
                "id" -> id = id()
                "name" -> if (peek() == JsonToken.NULL) nextNull() else { sourceLabel = label() }
                "protocol" -> file = text().isWireTag("File")
                "container" -> mp4 = text().isWireTag("mp4")
                "supportsdirectplay" -> supported = bool()
                in barriers -> if (bool()) blocked = true
                in credentials -> if (!emptyCredential(scope, 4)) blocked = true
                "mediastreams" -> {
                    beginArray()
                    var count = 0
                    while (hasNext()) {
                        require(++count <= 64)
                        when (stream(scope)) {
                            1 -> hasVideo = true
                            2 -> hasAudio = true
                            -1 -> blocked = true
                        }
                    }
                    endArray()
                }
                else -> inspectField(key, scope, 4)
            }
        }
        return Source(checkNotNull(id), sourceLabel, file && mp4 && supported && !blocked && hasVideo && hasAudio)
    }

    // Only internal H.264 video + AAC audio are in this rehearsal subset.
    // Other video/audio versions are not known safe; inert subtitle metadata is OK.
    private fun JsonReader.stream(scope: Scope): Int {
        var type: String? = null
        var codec: String? = null
        var external = false
        fields(allowErrorFields = true) { name ->
            when (val key = name.lowercase(Locale.ROOT)) {
                "type" -> type = text()
                "codec" -> codec = text()
                "isexternal" -> external = bool()
                else -> inspectField(key, scope, 6)
            }
        }
        return when {
            type.isWireTag("Video") -> if (!external && codec.isWireTag("h264")) 1 else -1
            type.isWireTag("Audio") -> if (!external && codec.isWireTag("aac")) 2 else -1
            type.isWireTag("Subtitle") -> 0
            else -> -1
        }
    }

    private fun JsonReader.inspectField(key: String, scope: Scope, depth: Int) {
        when (key) {
            "serverid" -> match(id() == scope.server)
            "userid" -> match(id() == scope.user)
            "itemid" -> id().also { if (scope.item != null) match(it == scope.item) }
            "mediasourceid" -> if (scope.source != null) match(id() == scope.source) else inspect(scope, depth)
            "errorcode", "error" -> when (peek()) {
                JsonToken.NULL -> nextNull()
                JsonToken.STRING -> if (text().isNotEmpty()) reject(Problem.REJECTED) else Unit
                else -> reject(Problem.REJECTED)
            }
            in credentials -> if (!emptyCredential(scope, depth)) reject(Problem.NOT_DIRECT)
            in barriers -> if (bool()) reject(Problem.NOT_DIRECT)
            // An arbitrary response path, direct/transcode URL or device hint
            // cannot grant network authority. Parse it, don't dereference it.
            else -> inspect(scope, depth)
        }
    }

    private fun JsonReader.inspect(scope: Scope, depth: Int) {
        when (peek()) {
            JsonToken.BEGIN_OBJECT -> {
                require(depth <= 32)
                fields(allowErrorFields = true) { inspectField(it.lowercase(Locale.ROOT), scope, depth + 1) }
            }
            JsonToken.BEGIN_ARRAY -> {
                require(depth <= 32)
                beginArray()
                while (hasNext()) inspect(scope, depth + 1)
                endArray()
            }
            JsonToken.STRING -> text()
            // Skip a fully parsed scalar, not an object with unknown depth/duplicate keys.
            JsonToken.NUMBER, JsonToken.BOOLEAN, JsonToken.NULL -> skipValue()
            else -> reject(Problem.MALFORMED)
        }
    }

    private fun JsonReader.emptyCredential(scope: Scope, depth: Int): Boolean = when (peek()) {
        JsonToken.NULL -> { nextNull(); true }
        JsonToken.STRING -> text().isEmpty()
        JsonToken.BEGIN_ARRAY -> {
            require(depth <= 32)
            beginArray()
            val empty = !hasNext()
            while (hasNext()) inspect(scope, depth + 1)
            endArray()
            empty
        }
        JsonToken.BEGIN_OBJECT -> {
            require(depth <= 32)
            var empty = true
            fields(allowErrorFields = true) {
                empty = false
                inspectField(it.lowercase(Locale.ROOT), scope, depth + 1)
            }
            empty
        }
        else -> { inspect(scope, depth); false }
    }

    private fun String?.isWireTag(expected: String): Boolean =
        this != null && length == expected.length && all { it.code < 128 } && equals(expected, true)

    private fun JsonReader.bool(): Boolean {
        require(peek() == JsonToken.BOOLEAN)
        return nextBoolean()
    }

    private fun JsonReader.scope(key: String, server: String, asserted: MutableSet<String>) {
        when (key) {
            "ServerId" -> match(id() == server)
            "UserId" -> asserted.add(id())
            else -> skipValue()
        }
    }

    private fun match(value: Boolean) { if (!value) reject(Problem.WRONG_IDENTITY) }

    private fun validText(text: String) = Charsets.UTF_8.newEncoder().canEncode(text)

    private fun validId(id: String) = id.length <= 256 && id.isNotBlank() && id == id.trim() &&
        validText(id) && id.toByteArray().size <= 256 && !id.any(Char::isISOControl)

    private fun JsonReader.id() = text().also { require(validId(it)) }

    private fun JsonReader.text(): String {
        require(peek() == JsonToken.STRING)
        return nextString().also { require(validText(it)) }
    }

    private inline fun JsonReader.fields(allowErrorFields: Boolean = false, consume: (String) -> Unit) {
        val seen = mutableSetOf<String>()
        beginObject()
        while (hasNext()) {
            val key = nextName()
            require(key.length <= 256 && seen.add(key.lowercase(Locale.ROOT)))
            require(allowErrorFields || (!key.equals("ErrorCode", true) && !key.equals("Error", true)))
            consume(key)
        }
        endObject()
    }

    private inline fun <T> decode(bytes: ByteArray, read: (JsonReader) -> T): T {
        try {
            val text = Charsets.UTF_8.newDecoder().decode(ByteBuffer.wrap(bytes)).toString()
            return JsonReader(StringReader(text)).use {
                it.strictness = Strictness.STRICT
                read(it).also { _ -> require(it.peek() == JsonToken.END_DOCUMENT) }
            }
        } catch (failure: ProviderFailure) {
            throw failure
        } catch (_: Exception) {
            reject(Problem.MALFORMED)
        }
    }
}
