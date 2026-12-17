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

/** No network authority here: public/login/Views are paths, never absolute URLs. */
internal object ProviderPaths {
    init { RustCore.checkAbi() }

    private external fun target(provider: Int, step: Int, prefix: ByteArray, user: ByteArray?): ByteArray?

    class Route(val provider: Int, val origin: HttpUrl, val prefix: ByteArray) {
        fun publicInfo() = url(0)
        fun login() = url(1)
        fun views(user: String) = url(2, user)

        private fun url(step: Int, user: String? = null): HttpUrl {
            val path = target(provider, step, prefix, user?.toByteArray())?.decodeToString()
                ?: reject(if (user == null) Problem.ENDPOINT else Problem.MALFORMED)
            return origin.newBuilder().encodedPath(path).build()
        }
    }
}

/** Stable categories only. Never include a throwable, URL, identity or server text. */
internal enum class Problem {
    ENDPOINT, INPUT, STALE, WRONG_PROVIDER, WRONG_IDENTITY, REJECTED, REDIRECT,
    MALFORMED, TOO_LARGE, TIMED_OUT, TLS, UNAVAILABLE,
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

    private fun JsonReader.scope(key: String, server: String, asserted: MutableSet<String>) {
        when (key) {
            "ServerId" -> match(id() == server)
            "UserId" -> asserted.add(id())
            else -> skipValue()
        }
    }

    private fun match(value: Boolean) { if (!value) reject(Problem.WRONG_IDENTITY) }

    private fun validText(text: String) = Charsets.UTF_8.newEncoder().canEncode(text)

    private fun JsonReader.id() = text().also {
        require(it.isNotBlank() && it == it.trim() && it.toByteArray().size <= 256 && !it.any(Char::isISOControl))
    }

    private fun JsonReader.text(): String {
        require(peek() == JsonToken.STRING)
        return nextString().also { require(validText(it)) }
    }

    private inline fun JsonReader.fields(consume: (String) -> Unit) {
        val seen = mutableSetOf<String>()
        beginObject()
        while (hasNext()) {
            val key = nextName()
            require(key.length <= 256 && seen.add(key.lowercase(Locale.ROOT)))
            require(!key.equals("ErrorCode", true) && !key.equals("Error", true))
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
