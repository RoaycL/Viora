package com.viora.nativeplayer.tv

import org.json.JSONArray
import org.json.JSONObject
import uniffi.viora_engine.ParentalConfig
import uniffi.viora_engine.RatingProviderId
import uniffi.viora_engine.SettingsSection
import uniffi.viora_engine.Store
import uniffi.viora_engine.parentalCheckPin
import uniffi.viora_engine.parentalHashPin
import uniffi.viora_engine.setParental
import uniffi.viora_engine.settingsGet
import uniffi.viora_engine.settingsSet
import uniffi.viora_engine.segmentConfigFromSettings

/**
 * The stable app's settings sections, kept in the engine (`config.<section>`, same JSON
 * as the stable app, so WebDAV sync carries them) with every key and password in
 * [secrets] under the engine's sync names (`tmdb.apiKey`, `ratings.omdb`...).
 */
internal class EngineSettings(private val store: Store, private val secrets: SecretVault, private val deviceId: String) {
    fun read(section: SettingsSection): JSONObject =
        settingsGet(store, section)?.let { runCatching { JSONObject(it) }.getOrNull() } ?: JSONObject()

    fun edit(section: SettingsSection, change: JSONObject.() -> Unit) {
        settingsSet(store, section, read(section).apply(change).toString())
        touch()
    }

    /** Called when something that syncs was changed here (自动同步). */
    @Volatile var changed: (() -> Unit)? = null
    fun touch() { changed?.invoke() }

    /** 反向代理的完整地址；空 = 不用。 */
    var proxyBase: String
        get() = read(SettingsSection.PROXY).optString("baseUrl").trim()
        set(value) = edit(SettingsSection.PROXY) { put("baseUrl", value.trim()) }

    /** 播放请求的 User-Agent；空 = 用 Viora 自己的。 */
    var userAgent: String
        get() = read(SettingsSection.PLAYBACK).optString("userAgent").trim()
        set(value) = edit(SettingsSection.PLAYBACK) { put("userAgent", value.trim()) }

    /** One 片头片尾 database: switch, address and personal key (the key lives in the vault). */
    data class SegmentSource(val id: String, val enabled: Boolean, val baseUrl: String, val apiKey: String) {
        val label: String get() = SEGMENT_LABELS[id] ?: id
    }
    data class Segments(val sources: List<SegmentSource>, val serverMarkers: Boolean, val chapterNames: Boolean, val useProxy: Boolean)

    private fun segmentKeys(): Map<String, String> =
        SEGMENT_LABELS.keys.associateWith { secrets.get("segments.$it").orEmpty() }.filterValues { it.isNotEmpty() }

    /** 片头片尾 data sources, in priority order, as the stable app saves them (synced as is). */
    fun segments(): Segments {
        val saved = settingsGet(store, SettingsSection.SEGMENTS)
        val config = segmentConfigFromSettings(saved, segmentKeys(), "")
        return Segments(
            config.providers.map { SegmentSource(it.id, it.enabled, it.baseUrl, it.apiKey) },
            config.serverMarkers, config.chapterNames, read(SettingsSection.SEGMENTS).optBoolean("use_proxy", false),
        )
    }

    /** Keeps the stable app's other fields (skip modes and friends) as they are. */
    fun saveSegments(segments: Segments) {
        edit(SettingsSection.SEGMENTS) {
            put("providers", JSONArray().apply {
                for (source in segments.sources) put(JSONObject().put("id", source.id).put("base_url", source.baseUrl.trim()).put("enabled", source.enabled))
            })
            put("server_markers", segments.serverMarkers)
            put("chapter_names", segments.chapterNames)
            put("use_proxy", segments.useProxy)
        }
        for (source in segments.sources) secrets.put("segments.${source.id}", source.apiKey.trim().ifEmpty { null })
    }

    /** What playback looks up: saved order and switches, keys from the vault, the proxy when chosen. */
    fun segmentConfig(): uniffi.viora_engine.SegmentConfig =
        segmentConfigFromSettings(settingsGet(store, SettingsSection.SEGMENTS), segmentKeys(), proxyBase)

    data class Tmdb(val apiKey: String, val useProxy: Boolean, val baseUrl: String = "")

    var tmdb: Tmdb
        get() = read(SettingsSection.TMDB).let { Tmdb(secrets.get(TMDB_KEY).orEmpty(), it.optBoolean("useProxy", false), it.optString("baseUrl").trim()) }
        set(value) {
            edit(SettingsSection.TMDB) { put("useProxy", value.useProxy).put("baseUrl", value.baseUrl.trim()) }
            secrets.put(TMDB_KEY, value.apiKey.trim())
        }

    data class Subtitles(val osUsername: String, val osPassword: String, val assrtToken: String)

    var subtitles: Subtitles
        get() = Subtitles(
            read(SettingsSection.SUBTITLES).optString("osUsername"),
            secrets.get(OS_PASSWORD).orEmpty(),
            secrets.get(ASSRT_TOKEN).orEmpty(),
        )
        set(value) {
            edit(SettingsSection.SUBTITLES) { put("osUsername", value.osUsername.trim()) }
            secrets.put(OS_PASSWORD, value.osPassword)
            secrets.put(ASSRT_TOKEN, value.assrtToken.trim())
        }

    /** One 评分 service: its place in the order, switch, address and key. */
    data class RatingService(val id: String, val provider: RatingProviderId, val enabled: Boolean, val baseUrl: String, val apiKey: String) {
        val builtIn get() = uniffi.viora_engine.ratingBuiltinKeyAvailable(provider)
        val configured get() = apiKey.isNotEmpty() || builtIn
    }

    /** The services in the saved order; one never saved is on when it has a key, own or built in. */
    fun ratings(): List<RatingService> {
        val saved = read(SettingsSection.RATINGS).optJSONArray("providers")?.let { a -> (0 until a.length()).mapNotNull(a::optJSONObject) }.orEmpty()
        fun at(id: String) = saved.indexOfFirst { it.optString("id") == id }
        return RATING_IDS.sortedBy { (id, _) -> at(id).takeIf { it >= 0 } ?: saved.size }.map { (id, provider) ->
            val before = saved.getOrNull(at(id))
            RatingService(id, provider, before?.optBoolean("enabled", true) ?: true, before?.optString("baseUrl").orEmpty().trim(), secrets.get("ratings.$id").orEmpty())
        }
    }

    fun saveRatings(services: List<RatingService>) {
        edit(SettingsSection.RATINGS) {
            put("providers", JSONArray().apply {
                for (r in services) put(JSONObject().put("id", r.id).put("enabled", r.enabled).put("baseUrl", r.baseUrl.trim()))
            })
        }
        for (r in services) secrets.put("ratings.${r.id}", r.apiKey)
    }

    var ratingsProxied: Boolean
        get() = read(SettingsSection.RATINGS).optBoolean("useProxy", false)
        set(value) = edit(SettingsSection.RATINGS) { put("useProxy", value) }

    /** The saved order, switches and addresses; a service without any key stays off. */
    fun ratingsConfig() = uniffi.viora_engine.RatingsConfig(
        ratings().map { uniffi.viora_engine.RatingProviderConfig(it.provider, it.enabled && it.configured, it.baseUrl, it.apiKey) },
        if (ratingsProxied) proxyBase else "",
    )

    fun ratingsSyncKeys(): Boolean = read(SettingsSection.RATINGS).optBoolean("syncKeys", false)

    fun setRatingsSyncKeys(on: Boolean) = edit(SettingsSection.RATINGS) { put("syncKeys", on) }

    /** Danmaku switches; danmu_api addresses carry a token, so they live in [secrets] (a JSON array, as the sync has it). */
    data class Danmaku(val enabled: Boolean, val servers: List<String>, val useBuiltin: Boolean)

    var danmaku: Danmaku
        get() {
            val saved = read(SettingsSection.DANMAKU)
            // Older trial builds saved one address per line.
            val raw = secrets.get(DANMAKU_SERVERS).orEmpty()
            val list = runCatching { JSONArray(raw).let { a -> (0 until a.length()).map(a::optString) } }.getOrElse { raw.lines() }
            return Danmaku(saved.optBoolean("enabled", true), list.map(String::trim).filter(String::isNotEmpty), saved.optBoolean("useBuiltin", true))
        }
        set(value) {
            val servers = value.servers.map { uniffi.viora_engine.danmakuNormalizeServer(it) }.filter(String::isNotEmpty).distinct().take(3)
            secrets.put(DANMAKU_SERVERS, JSONArray(servers).toString().takeIf { servers.isNotEmpty() })
            edit(SettingsSection.DANMAKU) { put("enabled", value.enabled).put("useBuiltin", value.useBuiltin) }
        }

    fun parental(): ParentalConfig {
        val json = read(SettingsSection.PARENTAL)
        return ParentalConfig(
            enabled = json.optBoolean("enabled", false),
            maxAge = json.optInt("maxAge", 12).takeIf { it in setOf(7, 12, 16) } ?: 12,
            pinHash = json.optString("pinHash"),
            blockUnrated = json.optBoolean("blockUnrated", false),
        )
    }

    /** Turns kids mode on with a new 4-digit PIN. Every engine list is filtered from now on. */
    fun enableParental(maxAge: Int, pin: String, blockUnrated: Boolean) {
        require(pin.trim().length == 4 && pin.trim().all(Char::isDigit)) { "PIN 要 4 位数字" }
        writeParental(ParentalConfig(true, maxAge, parentalHashPin(pin, deviceId), blockUnrated))
    }

    /** The age and the unrated switch, chosen before kids mode is on. */
    fun saveParentalChoices(maxAge: Int, blockUnrated: Boolean) = writeParental(parental().copy(maxAge = maxAge, blockUnrated = blockUnrated))

    /** Leaves kids mode; false when the PIN is wrong. */
    fun disableParental(pin: String): Boolean {
        val current = parental()
        if (current.enabled && !parentalCheckPin(current, pin, deviceId)) return false
        writeParental(current.copy(enabled = false))
        return true
    }

    private fun writeParental(config: ParentalConfig) {
        edit(SettingsSection.PARENTAL) {
            put("enabled", config.enabled)
            put("maxAge", config.maxAge)
            put("pinHash", config.pinHash)
            put("blockUnrated", config.blockUnrated)
        }
        setParental(config)
    }

    /** Applies the saved kids mode to the engine; call once at start. */
    fun applyParental() = setParental(parental())

    companion object {
        val SEGMENT_LABELS = linkedMapOf("theintrodb" to "TheIntroDB", "introdb" to "IntroDB", "publicmetadb" to "PublicMetaDB（需要个人 Key）")
        const val DANMAKU_SERVERS = "danmaku.servers"
        const val TMDB_KEY = "tmdb.apiKey"
        const val OS_PASSWORD = "subtitles.osPassword"
        const val ASSRT_TOKEN = "subtitles.assrtToken"
        val RATING_IDS = listOf("omdb" to RatingProviderId.OMDB, "trakt" to RatingProviderId.TRAKT, "mdblist" to RatingProviderId.MDBLIST)
    }
}
