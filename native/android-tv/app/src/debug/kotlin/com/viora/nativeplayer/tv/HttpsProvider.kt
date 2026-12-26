package com.viora.nativeplayer.tv

import java.io.IOException
import java.io.InterruptedIOException
import java.net.ProtocolException
import java.net.Proxy
import java.net.URI
import java.security.KeyStore
import java.security.cert.X509Certificate
import java.util.concurrent.CompletableFuture
import java.util.concurrent.ExecutionException
import java.util.concurrent.TimeUnit
import java.util.concurrent.TimeoutException
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicReference
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLException
import javax.net.ssl.TrustManagerFactory
import javax.net.ssl.X509TrustManager
import okhttp3.Authenticator
import okhttp3.Call
import okhttp3.CacheControl
import okhttp3.Callback
import okhttp3.ConnectionPool
import okhttp3.CookieJar
import okhttp3.HttpUrl
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Protocol
import okhttp3.Request
import okhttp3.RequestBody
import okhttp3.Response
import okio.BufferedSink

/**
 * Debug only. No Intent/UI, persistence or playback entry. Blocking API for worker
 * threads. A probe supersedes all previous selections, even at the same URL.
 * Opaque handles carry no token; one Views read or one metadata POST consumes the session.
 */
internal class HttpsProvider(
    deviceId: String,
    private val timeoutMs: Long = 5_000,
    private val fixture: Loopback? = null,
) : AutoCloseable {
    class Loopback @JvmOverloads constructor(
        val port: Int, val anchor: X509Certificate, val verifiedMedia: Boolean = false,
        val catalogCaption: Boolean = false,
    )
    private object HostedCatalogStart

    companion object {
        fun hostedCatalog(port: Int, anchor: X509Certificate): HttpsProvider =
            HttpsProvider("fixture-tv-decoder", fixture = Loopback(port, anchor, verifiedMedia = true))
                .also { it.state.set(HostedCatalogStart) }
    }

    class Discovery
    class Session
    class View internal constructor(val title: String)
    class Item internal constructor(val title: String, val kind: String)
    class Version internal constructor(val title: String)
    class PlaybackReceipt {
        internal val lease = FixtureReceiptLease()
        internal val captionAttempted = AtomicBoolean()
    }
    class FixtureRead {
        internal val cancelled = AtomicBoolean()
    }

    private class Flight(val call: Call, val expected: Any, val read: FixtureRead?)

    private class Verified(val route: ProviderPaths.Route, val server: String, val key: Discovery = Discovery())
    private class Active(val verified: Verified, val login: ProviderWire.Login, val key: Session = Session()) {
        val views = verified.route.views(login.user) // validate the scoped target before issuing the handle
    }

    private class CatalogViewsState(val active: Active, val entries: Map<View, String>)
    private class CatalogQuery(val owner: CatalogViewsState, val items: CatalogItemsState?)
    private class CatalogItemsState(val owner: CatalogViewsState, val entries: Map<Item, String>)
    private class CatalogSourcesState(val items: CatalogItemsState, val item: String, val entries: Map<Version, String>)

    private class ReadyReceipt(
        val route: ProviderPaths.Route,
        val item: ByteArray,
        val source: String,
        val token: String?,
        val returnTo: CatalogItemsState? = null,
        val key: PlaybackReceipt = PlaybackReceipt(),
        val representation: FixtureVerifiedMediaRange.Representation? = null,
        val progressObserved: Boolean = false,
    ) {
        fun afterProgress() = ReadyReceipt(route, item, source, token, returnTo, key, representation, true)
        fun withRepresentation(media: FixtureVerifiedMediaRange.Representation) =
            ReadyReceipt(route, item, source, token, returnTo, key, media, progressObserved)
    }

    // States: a new attempt, its in-flight call, a verified selection or an
    // active account. A late response may never replace a newer selection.
    private val state = AtomicReference<Any?>()
    private val identity: String
    private val rangeClient: OkHttpClient?
    private val client: OkHttpClient

    init {
        if (!Regex("[A-Za-z0-9_-]{1,128}").matches(deviceId) || timeoutMs !in 100L..15_000L) reject(Problem.INPUT)
        identity = "MediaBrowser Client=\"Viora\", Device=\"TV\", DeviceId=\"$deviceId\", Version=\"1\""
        val builder = OkHttpClient.Builder()
            .proxy(Proxy.NO_PROXY).cookieJar(CookieJar.NO_COOKIES)
            .authenticator(Authenticator.NONE).proxyAuthenticator(Authenticator.NONE)
            .followRedirects(false).followSslRedirects(false).retryOnConnectionFailure(false)
            .callTimeout(timeoutMs, TimeUnit.MILLISECONDS)
            .addNetworkInterceptor { chain ->
                val request = chain.request()
                if (request.tag(AtomicBoolean::class.java)?.compareAndSet(false, true) != true)
                    throw ProtocolException("Unexpected repeat exchange")
                val reply = chain.proceed(request)
                // OkHttp may otherwise replay even a GET when a 503 carries Retry-After: 0.
                if (reply.code == 503) reply.newBuilder().removeHeader("Retry-After").build() else reply
            }
        if (fixture != null) {
            val store = KeyStore.getInstance(KeyStore.getDefaultType()).apply {
                load(null, null)
                setCertificateEntry("loopback", fixture.anchor)
            }
            val managers = TrustManagerFactory.getInstance(TrustManagerFactory.getDefaultAlgorithm())
            managers.init(store)
            val manager = managers.trustManagers.single() as X509TrustManager
            val tls = SSLContext.getInstance("TLS")
            tls.init(null, arrayOf(manager), null)
            builder.sslSocketFactory(tls.socketFactory, manager) // retain default hostname checks
        }
        client = builder.build()
        rangeClient = if (fixture == null) null else client.newBuilder()
            .protocols(listOf(Protocol.HTTP_1_1))
            .connectionPool(ConnectionPool(0, 1, TimeUnit.SECONDS))
            .build()
    }

    fun discover(base: String, provider: Int): Discovery {
        val attempt = Any()
        (replaceAndRetire(attempt) as? Flight)?.call?.cancel()
        return discoverAttempt(attempt, base, provider)
    }

    private fun discoverAttempt(attempt: Any, base: String, provider: Int): Discovery {
        val route = route(base, provider)
        val verified = exchange(attempt, request(route, route.publicInfo()).build(), 32_768) {
            Verified(route, ProviderWire.server(it, provider))
        }
        return verified.key
    }

    fun login(key: Discovery, username: String, password: CharArray): Session {
        var payload: ByteArray? = null
        try {
            val verified = state.get() as? Verified ?: reject(Problem.STALE)
            val attempt = Any()
            if (verified.key !== key || !state.compareAndSet(verified, attempt)) reject(Problem.STALE)
            val route = verified.route
            val bytes = ProviderWire.loginPayload(username, password)
            payload = bytes
            val post = jsonPost(bytes)
            return exchange(attempt, request(route, route.login()).post(post).build(), 65_536) {
                Active(verified, ProviderWire.account(it, verified.server, username))
            }.key
        } finally {
            password.fill('\u0000')
            payload?.fill(0)
        }
    }

    // These fixed test handoffs never reveal the underlying server or user to the UI.
    fun discoverHostedCatalog(): Discovery {
        val loopback = fixture ?: reject(Problem.ENDPOINT)
        val attempt = Any()
        // Close removes this prearmed marker. Queued work cannot start on a retired owner.
        if (!state.compareAndSet(HostedCatalogStart, attempt)) reject(Problem.STALE)
        val key = discoverAttempt(attempt, "https://127.0.0.1:${loopback.port}/fixture", 1)
        val current = state.get() as? Verified ?: reject(Problem.STALE)
        if (current.key !== key) reject(Problem.STALE)
        if (current.server != "fixture-server-tv") reject(Problem.MALFORMED)
        return key
    }

    fun confirmHostedCatalog(key: Discovery): List<View> {
        if (fixture == null) reject(Problem.ENDPOINT)
        val current = state.get() as? Verified ?: reject(Problem.STALE)
        if (current.key !== key) reject(Problem.STALE)
        if (current.server != "fixture-server-tv") reject(Problem.MALFORMED)
        val account = login(key, "fixture-user-tv", "fixture-password-tv".toCharArray())
        val active = state.get() as? Active ?: reject(Problem.STALE)
        if (active.key !== account || active.verified !== current) reject(Problem.STALE)
        if (active.login.user != "fixture-user-tv") reject(Problem.MALFORMED)
        return catalogViews(account)
    }

    fun viewCount(key: Session): Int {
        val active = state.get() as? Active ?: reject(Problem.STALE)
        if (active.key !== key) reject(Problem.STALE)
        val route = active.verified.route
        val user = active.login.user
        val request = request(route, active.views, active.login.token)
        return exchange(active, request.build(), 262_144) {
            ProviderWire.views(it, active.verified.server, user)
        }
    }


    /** A successful empty list is distinct from a rejected/stale request. */
    fun catalogViews(key: Session): List<View> {
        if (fixture == null) reject(Problem.ENDPOINT)
        val active = state.get() as? Active ?: reject(Problem.STALE)
        if (active.key !== key) reject(Problem.STALE)
        val verified = active.verified
        val root = exchange(active, request(verified.route, active.views, active.login.token).build(), 262_144, retain = true) {
            val rows = ProviderWire.catalogViews(it, verified.server, active.login.user)
            CatalogViewsState(active, rows.associate { row -> View(row.title) to row.id })
        }
        return immutable(root.entries.keys)
    }

    fun catalogItems(view: View): List<Item> {
        val current = state.get()
        val owner = catalogOwner(current) ?: reject(Problem.STALE)
        val parent = owner.entries[view] ?: reject(Problem.STALE)
        val query = CatalogQuery(owner, null)
        claimCatalog(current, query)
        val active = owner.active
        val verified = active.verified
        val worker = CatalogRefresh()
        var next = worker.start("in-memory-verified-catalog")
        val deadline = System.nanoTime() + TimeUnit.MILLISECONDS.toNanos(timeoutMs)
        var pages = 0
        var stagedBytes = 0
        var wireBytes = 0
        try {
            while (true) {
                val remaining = deadline - System.nanoTime()
                if (remaining <= 0) reject(Problem.TIMED_OUT)
                val wireBudget = minOf(262_144, 2_097_152 - wireBytes)
                if (++pages > 20 || wireBudget == 0) reject(Problem.TOO_LARGE)
                val offset = next.offset
                val target = verified.route.catalogItems(active.login.user, parent, offset)
                val req = request(verified.route, target, active.login.token).build()
                val (page, received) = perform(query, client.newCall(req), { reply ->
                    val data = read(reply, wireBudget)
                    try { ProviderWire.catalogItems(data, verified.server, active.login.user, parent, offset) to data.size }
                    finally { data.fill(0) }
                }, { query }, waitMs = TimeUnit.NANOSECONDS.toMillis(remaining).coerceAtLeast(1))
                wireBytes += received
                if (page.total > 1000) reject(Problem.TOO_LARGE)
                for (row in page.rows) {
                    val size = CatalogSnapshotStore.encodedRowBytes(row)
                    if (size < 0) reject(Problem.MALFORMED)
                    stagedBytes += size
                    if (stagedBytes > 262_144) reject(Problem.TOO_LARGE)
                }
                when (val result = worker.accept(next, CatalogRefresh.Page(200, page.total, page.rows))) {
                    is CatalogRefresh.Result.More -> next = result.request
                    is CatalogRefresh.Result.Published -> {
                        val items = CatalogItemsState(owner, result.rows.associate { row ->
                            Item(row.title, row.type) to row.id
                        })
                        if (!state.compareAndSet(query, items)) reject(Problem.STALE)
                        return immutable(items.entries.keys)
                    }
                    is CatalogRefresh.Result.Rejected -> reject(Problem.MALFORMED)
                    CatalogRefresh.Result.Stale -> reject(Problem.STALE)
                }
            }
        } finally {
            state.compareAndSet(query, null)
        }
    }

    /** Metadata-only: one exact, current item, and no automatic opening. */
    fun catalogSources(item: Item): List<Version> {
        val current = state.get()
        val loaded = when (val stage = (current as? Flight)?.expected ?: current) {
            is CatalogItemsState -> stage
            is CatalogSourcesState -> stage.items
            is CatalogQuery -> stage.items
            else -> null
        } ?: reject(Problem.STALE)
        val itemId = loaded.entries[item] ?: reject(Problem.STALE)
        if (item.kind != "Movie") reject(Problem.NO_SELECTION)
        val query = CatalogQuery(loaded.owner, loaded)
        claimCatalog(current, query)
        val active = loaded.owner.active
        val verified = active.verified
        try {
            val target = verified.route.playbackMetadata(active.login.user, ProviderWire.selection(itemId))
            val req = request(verified.route, target, active.login.token)
                .post(jsonPost(ProviderWire.playbackPayload(active.login.user))).build()
            val result = exchange(query, req, 262_144, retain = true) {
                val choices = ProviderWire.playbackSources(it, verified.server, active.login.user, itemId)
                val versions = LinkedHashMap<Version, String>()
                choices.forEachIndexed { index, picked ->
                    if (picked.direct && RustCore.embySelect(200, 0, choices.size, index) == index) {
                        versions[Version(picked.name ?: "版本 ${index + 1}")] = picked.id
                    }
                }
                CatalogSourcesState(loaded, itemId, versions)
            }
            return immutable(result.entries.keys)
        } finally {
            state.compareAndSet(query, null)
        }
    }

    /** User explicitly picks one opaque version from the current offered list. */
    fun catalogPlayback(version: Version): PlaybackReceipt {
        val current = state.get() as? CatalogSourcesState ?: reject(Problem.STALE)
        val source = current.entries[version] ?: reject(Problem.STALE)
        val active = current.items.owner.active
        val receipt = ReadyReceipt(active.verified.route, ProviderWire.selection(current.item), source,
            active.login.token.takeIf { rangeClient != null }, returnTo = current.items)
        if (!state.compareAndSet(current, receipt)) reject(Problem.STALE)
        return receipt.key
    }

    private fun catalogOwner(state: Any?): CatalogViewsState? =
        when (val stage = (state as? Flight)?.expected ?: state) {
            is CatalogViewsState -> stage
            is CatalogItemsState -> stage.owner
            is CatalogSourcesState -> stage.items.owner
            is CatalogQuery -> stage.owner
            else -> null
        }

    private fun claimCatalog(current: Any?, query: CatalogQuery) {
        if (!state.compareAndSet(current, query)) reject(Problem.STALE)
        (current as? Flight)?.call?.cancel()
    }

    private fun <T> immutable(values: Collection<T>): List<T> =
        java.util.Collections.unmodifiableList(ArrayList(values))

    fun playbackInfo(key: Session, item: String, version: String): PlaybackReceipt {
        val active = state.get() as? Active ?: reject(Problem.STALE)
        if (active.key !== key) reject(Problem.STALE)
        val route = active.verified.route
        val user = active.login.user
        val selectedItem = ProviderWire.selection(item)
        ProviderWire.selection(version)
        val target = route.playbackMetadata(user, selectedItem)
        val post = jsonPost(ProviderWire.playbackPayload(user))
        return exchange(active, request(route, target, active.login.token).post(post).build(), 262_144, retain = true) {
            ProviderWire.playback(it, active.verified.server, user, item, version)
            ReadyReceipt(route, selectedItem, version, active.login.token.takeIf { rangeClient != null })
        }.key
    }

    /**
     * One read-only observation of the exact catalog selection; numeric evidence
     * never enters a player or a cache. The ReadyReceipt's owner is private and
     * success consumes only the observation, not the selected media lease.
     */
    fun observeFixtureProgress(key: PlaybackReceipt): ObservedProgress {
        if (fixture == null) reject(Problem.ENDPOINT)
        val ready = checkedReceipt(key)
        val owner = ready.returnTo?.owner?.active ?: reject(Problem.STALE)
        if (ready.progressObserved) reject(Problem.STALE)
        val route = owner.verified.route
        val user = owner.login.user
        val req = request(route, route.fixtureProgress(user, ready.item), ready.token ?: reject(Problem.STALE))
            .cacheControl(CacheControl.Builder().noCache().noStore().build()).get().build()
        return perform(ready, client.newCall(req), { reply ->
            val bytes = read(reply, 65_536)
            try {
                if (reply.headers("Content-Encoding").size > 1) reject(Problem.MALFORMED)
                ProviderWire.progress(bytes, owner.verified.server, user, ready.item.decodeToString(), ready.source)
            } finally {
                bytes.fill(0)
            }
        }, { ready.afterProgress() })
    }

    // The one-byte probe is not a DataSource read. Do not return its payload,
    // tag, or a second authority handle. Only the current receipt is upgraded.
    fun captureFixtureRepresentation(key: PlaybackReceipt) {
        val client = rangeClient ?: reject(Problem.ENDPOINT)
        if (fixture?.verifiedMedia != true) reject(Problem.ENDPOINT)
        val ready = checkedReceipt(key)
        if (ready.representation != null) reject(Problem.STALE)
        try {
            VerifiedRepresentationNative.requireBridge()
        } catch (_: LinkageError) {
            reject(Problem.UNAVAILABLE)
        }
        val probe = fixtureRangeRequest(ready, 0, 0, null)
        perform(ready, client.newCall(probe), { response ->
            val accepted = readVerified(response, null, 0, 0)
            accepted.bytes.fill(0)
            accepted.media
        }, ready::withRepresentation)
    }

    // Only the captured owned fixture version may offer this fixed caption.
    fun hasFixtureCaption(key: PlaybackReceipt): Boolean =
        (state.get() as? ReadyReceipt)?.let { it.key === key && !key.captionAttempted.get() && captionAllowed(it) } ?: false

    private fun captionAllowed(ready: ReadyReceipt): Boolean =
        fixture?.catalogCaption == true && fixture.verifiedMedia && ready.representation != null &&
            ready.returnTo?.owner?.active?.let { it.login.user == "fixture-user-tv" &&
                it.verified.server == "fixture-server-tv" } == true &&
            ready.route.provider == 1 && ready.route.prefix.contentEquals("/fixture".encodeToByteArray()) &&
            ready.item.contentEquals("film-tv".encodeToByteArray()) && ready.source == "clip-tv" && ready.token != null

    fun readFixtureCaption(key: PlaybackReceipt): FixtureCatalogCaption? {
        val ready = (state.get() as? ReadyReceipt)?.takeIf { it.key === key && captionAllowed(it) } ?: return null
        val client = rangeClient ?: return null
        if (!key.captionAttempted.compareAndSet(false, true)) return null
        val target = ready.route.origin.newBuilder().encodedPath(FixtureCatalogCaption.PATH).build()
        val call = client.newCall(request(ready.route, target, checkNotNull(ready.token))
            .header("Accept", "text/vtt").header("Connection", "close").get().build())
        val flight = Flight(call, ready, null)
        if (!state.compareAndSet(ready, flight)) return null
        // A failed optional caption must not retire intact MP4. Only the still-
        // current Flight may restore its exact receipt; revoke/new owner always wins.
        val bytes = try {
            awaitResponse(call, timeoutMs) { reply ->
                if (reply.headers("Content-Type") != listOf("text/vtt; charset=utf-8") ||
                    reply.headers("Content-Encoding").size > 1 || reply.header("Transfer-Encoding") != null)
                    reject(Problem.MALFORMED)
                read(reply, FixtureCatalogCaption.MAX_BYTES)
            }
        } catch (_: InterruptedException) {
            call.cancel()
            Thread.currentThread().interrupt()
            null
        } catch (_: Exception) {
            call.cancel()
            null
        }
        if (!state.compareAndSet(flight, ready)) {
            bytes?.fill(0)
            return null
        }
        bytes ?: return null
        return try {
            FixtureCatalogCaption.validate(key, bytes)?.takeIf { state.get() === ready && !Thread.currentThread().isInterrupted }
        } finally {
            bytes.fill(0)
        }
    }

    // The generation's opaque receipt must still be current, never an old
    // account or a released version. Length is public to the inert source;
    // only this transport can see the representation's actual strong tag.
    fun hasPlaybackReceipt(key: PlaybackReceipt): Boolean = (state.get() as? ReadyReceipt)?.key === key

    fun withFixtureReceipt(key: PlaybackReceipt, action: () -> Unit): Boolean = key.lease.whileActive {
        // A decoder's setup callback may overlap one current Range read.
        if (boundReceipt(state.get())?.key !== key) false
        else { action(); true }
    }

    fun fixtureMediaLength(key: PlaybackReceipt): Long {
        if (rangeClient == null) reject(Problem.ENDPOINT)
        val ready = checkedReceipt(key)
        return if (fixture?.verifiedMedia == true)
            ready.representation?.length ?: reject(Problem.STALE)
        else FixtureMediaRange.TOTAL
    }

    fun readFixtureRange(key: PlaybackReceipt, first: Long, last: Long, read: FixtureRead? = null): ByteArray {
        val client = rangeClient ?: reject(Problem.ENDPOINT)
        val ready = checkedReceipt(key)
        val media = ready.representation
        val fixed = fixture?.verifiedMedia != true
        val tag = if (fixed) {
            FixtureMediaRange.validate(first, last)
            FixtureMediaRange.ETAG
        } else {
            val pinned = media ?: reject(Problem.STALE)
            FixtureVerifiedMediaRange.validate(pinned, first, last)
            pinned.tag
        }
        return perform(ready, client.newCall(fixtureRangeRequest(ready, first, last, tag)), {
            if (fixed) FixtureMediaRange.read(it, first, last)
            else readVerified(it, media, first, last).bytes
        }, { ready }, read)
    }

    private fun checkedReceipt(key: PlaybackReceipt): ReadyReceipt =
        (state.get() as? ReadyReceipt)?.takeIf { it.key === key } ?: reject(Problem.STALE)

    private fun fixtureRangeRequest(ready: ReadyReceipt, first: Long, last: Long, tag: String?): Request {
        val target = ready.route.fixtureMedia(ready.item, ready.source)
        return request(ready.route, target, ready.token ?: reject(Problem.STALE))
            .header("Accept", "video/mp4")
            .header("Connection", "close")
            .header("Range", "bytes=$first-$last")
            .apply { if (tag != null) header("If-Range", tag) }
            .build()
    }

    private fun readVerified(
        response: Response, media: FixtureVerifiedMediaRange.Representation?, first: Long, last: Long,
    ): FixtureVerifiedMediaRange.Accepted =
        try {
            FixtureVerifiedMediaRange.read(response, media, first, last)
        } catch (failure: FixtureVerifiedMediaRange.Denied) {
            when (response.code) {
                401, 403 -> reject(Problem.REJECTED)
                in 300..399 -> reject(Problem.REDIRECT)
                in 500..599, 429 -> reject(Problem.UNAVAILABLE)
                else -> reject(Problem.MALFORMED)
            }
        }

    // The DataSource closes individual opens on seek. Cancellation retires
    // only their read, not the receipt which authorizes a later open.
    fun cancelFixtureRead(key: FixtureRead) {
        key.cancelled.set(true)
        val running = state.get() as? Flight ?: return
        if (running.read === key) running.call.cancel()
    }

    fun revokeFixtureReceipt(key: PlaybackReceipt) = finishReceipt(key, returnToCatalog = false)

    fun finishCatalogPlayback(key: PlaybackReceipt) = finishReceipt(key, returnToCatalog = true)

    private fun finishReceipt(key: PlaybackReceipt, returnToCatalog: Boolean) {
        while (true) {
            val current = state.get()
            val bound = boundReceipt(current) ?: return
            if (bound.key !== key) return
            // Only the still-current receipt may return to its item rows.
            // Never restore a previous version choice or one-use Session.
            if (retireAndSet(current, bound.returnTo.takeIf { returnToCatalog })) {
                (current as? Flight)?.call?.cancel()
                return
            }
        }
    }

    override fun close() {
        (replaceAndRetire(null) as? Flight)?.call?.cancel()
    }

    private fun boundReceipt(current: Any?): ReadyReceipt? =
        ((current as? Flight)?.expected ?: current) as? ReadyReceipt

    private fun retireAndSet(prior: Any?, next: Any?): Boolean {
        val lease = boundReceipt(prior)?.key?.lease ?: return state.compareAndSet(prior, next)
        // The CAS and revocation share the publication lock with every
        // buffered-byte transfer, even if the window was partly consumed.
        return lease.retireIf { state.compareAndSet(prior, next) }
    }

    private fun replaceAndRetire(next: Any?): Any? {
        while (true) {
            val prior = state.get()
            if (retireAndSet(prior, next)) return prior
        }
    }

    private fun route(base: String, provider: Int): ProviderPaths.Route {
        try {
            require(provider in 1..2 && base.length <= 8192 && Charsets.UTF_8.newEncoder().canEncode(base))
            val uri = URI(base)
            require(uri.scheme.equals("https", true) && uri.host != null && uri.rawUserInfo == null &&
                uri.rawQuery == null && uri.rawFragment == null && !uri.rawAuthority.endsWith(':') &&
                '%' !in uri.rawAuthority && !Regex("(?i)%2f|%5c").containsMatchIn(uri.rawPath) &&
                '\uFFFD' !in uri.path && "//" !in uri.path)
            val port = if (uri.port == -1) 443 else uri.port
            if (fixture != null) require(uri.host == "127.0.0.1" && port == fixture.port)
            val origin = HttpUrl.Builder().scheme("https").host(uri.host).port(port).build()
            return ProviderPaths.Route(provider, origin, uri.path.toByteArray())
        } catch (_: Exception) {
            reject(Problem.ENDPOINT)
        }
    }

    private fun jsonPost(bytes: ByteArray) = object : RequestBody() {
        override fun contentType() = "application/json; charset=utf-8".toMediaType()
        override fun contentLength() = bytes.size.toLong()
        override fun isOneShot() = true
        override fun writeTo(sink: BufferedSink) { sink.write(bytes) }
    }

    private fun request(route: ProviderPaths.Route, url: HttpUrl, token: String? = null): Request.Builder {
        val builder = Request.Builder().url(url).tag(AtomicBoolean::class.java, AtomicBoolean())
            .header("Accept", "application/json").header("Accept-Encoding", "identity")
        val auth = if (token == null) identity else "$identity, Token=\"$token\""
        if (route.provider == 1) {
            builder.header("X-Emby-Authorization", auth)
            if (token != null) builder.header("X-Emby-Token", token)
        } else builder.header("Authorization", auth)
        return builder
    }

    private fun <T : Any> exchange(expected: Any, request: Request, limit: Int, retain: Boolean = expected !is Active, decode: (ByteArray) -> T): T {
        return perform(expected, client.newCall(request), { reply ->
            val bytes = read(reply, limit)
            try { decode(bytes) } finally { bytes.fill(0) }
        }, { if (retain) it else null })
    }

    private fun <T : Any> perform(
        expected: Any, call: Call, receive: (Response) -> T, publish: (T) -> Any?, read: FixtureRead? = null,
        waitMs: Long = timeoutMs,
    ): T {
        if (read?.cancelled?.get() == true) reject(Problem.STALE)
        val flight = Flight(call, expected, read)
        if (!state.compareAndSet(expected, flight)) reject(Problem.STALE)
        try {
            if (read?.cancelled?.get() == true) reject(Problem.STALE)
            // Bound the caller even if the platform resolver blocks past callTimeout.
            val result = awaitResponse(call, waitMs, receive)
            if (read?.cancelled?.get() == true) reject(Problem.STALE)
            if (!state.compareAndSet(flight, publish(result))) reject(Problem.STALE)
            if (read?.cancelled?.get() == true) reject(Problem.STALE)
            return result
        } catch (error: Exception) {
            // Media3 cancels an old load by interrupting its loader thread;
            // its DataSource.close() runs only after read() unwinds. An
            // interrupted wait on this exact read is therefore cancellation
            // of the open, not evidence that the receipt itself is invalid.
            if (read != null && error is InterruptedException) {
                read.cancelled.set(true)
                Thread.currentThread().interrupt()
            }
            val reopening = read?.cancelled?.get() == true
            // Only this still-current Flight can restore its original state.
            // A racing account change or explicit revoke always wins.
            val cleared = if (reopening) state.compareAndSet(flight, expected) else retireAndSet(flight, null)
            if (!cleared) reject(Problem.STALE)
            call.cancel()
            if (reopening) reject(Problem.STALE)
            when (val cause = if (error is ExecutionException) error.cause else error) {
                is ProviderFailure -> throw cause
                is SSLException -> reject(Problem.TLS)
                is ProtocolException -> reject(Problem.MALFORMED)
                is InterruptedIOException, is TimeoutException -> reject(Problem.TIMED_OUT)
                is InterruptedException -> { Thread.currentThread().interrupt(); reject(Problem.STALE) }
                else -> reject(Problem.UNAVAILABLE)
            }
        }
    }

    private fun <T : Any> awaitResponse(call: Call, waitMs: Long, receive: (Response) -> T): T {
        val pending = CompletableFuture<T>()
        call.enqueue(object : Callback {
            override fun onFailure(call: Call, e: IOException) { pending.completeExceptionally(e) }
            override fun onResponse(call: Call, response: Response) {
                try {
                    pending.complete(response.use(receive))
                } catch (error: Exception) {
                    pending.completeExceptionally(error)
                }
            }
        })
        return pending.get(waitMs, TimeUnit.MILLISECONDS)
    }

    private fun read(response: Response, limit: Int): ByteArray {
        when (response.code) {
            200 -> Unit
            401, 403 -> reject(Problem.REJECTED)
            in 300..399 -> reject(Problem.REDIRECT)
            else -> reject(Problem.UNAVAILABLE)
        }
        val body = response.body ?: reject(Problem.MALFORMED)
        if (!response.header("Content-Encoding", "identity").equals("identity", true) ||
            response.headers("Content-Length").size > 1 ||
            (response.header("Transfer-Encoding") != null && response.header("Content-Length") != null))
            reject(Problem.MALFORMED)
        if (body.contentLength() > limit || body.source().request(limit + 1L)) reject(Problem.TOO_LARGE)
        return body.bytes()
    }
}
