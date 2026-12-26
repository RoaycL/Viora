package com.viora.nativeplayer.tv

import org.json.JSONObject
import uniffi.viora_engine.DanmakuColorMode
import uniffi.viora_engine.DanmakuConvert
import uniffi.viora_engine.SettingsSection

/** 字幕样式, as the stable app saves it. */
internal data class SubtitleLook(val color: Int, val edge: String, val outline: Double) {
    val label: String
        get() = listOfNotNull(
            COLORS.label(color).takeIf { color != -1 },
            EDGES.label(edge).takeIf { edge != "auto" },
            OUTLINES.label(outline).takeIf { outline != 1.0 && edge != "box" },
        ).joinToString(" · ").ifEmpty { "默认" }

    companion object {
        val COLORS = listOf(-1 to "白", 0xFFFFE15A.toInt() to "黄", 0xFFD9D9D9.toInt() to "浅灰")
        val EDGES = listOf("auto" to "默认", "outline" to "描边", "shadow" to "阴影", "box" to "背景框")
        val OUTLINES = listOf(0.6 to "细", 1.0 to "标准", 1.6 to "粗", 2.2 to "特粗")
    }
}

internal fun <T> List<Pair<T, String>>.label(value: T): String = firstOrNull { it.first == value }?.second ?: "$value"

/**
 * 设置 → 播放 / 弹幕 / 片头片尾 and the player's own choices, in the stable app's JSON
 * (config.playback, config.danmaku, config.segments), so an imported or synced configuration carries over.
 */
internal class PlaybackOptions(private val settings: EngineSettings) {
    private val playback get() = settings.read(P)
    private val danmakuJson get() = settings.read(D)

    private fun put(section: SettingsSection, key: String, value: Any?) = settings.edit(section) { put(key, value ?: JSONObject.NULL) }
    private fun JSONObject.pick(key: String, among: List<Int>, fallback: Int) = optInt(key, fallback).takeIf { it in among } ?: fallback
    private fun JSONObject.number(key: String, fallback: Double, min: Double, max: Double) =
        optDouble(key, fallback).let { if (it.isNaN()) fallback else it }.coerceIn(min, max)
    private fun JSONObject.word(key: String) = if (isNull(key)) "" else optString(key).trim()

    // ---- 播放 ----

    /** 播放缓存大小; what the player may keep ahead. */
    var bufferMb: Int
        get() = playback.pick("bufferMb", BUFFERS, 256)
        set(value) = put(P, "bufferMb", value)
    var seekSeconds: Int
        get() = playback.pick("seekStepSeconds", SEEKS, 10)
        set(value) = put(P, "seekStepSeconds", value)
    var order: SourceOrder
        get() = playback.word("sourceOrder").let { w -> SourceOrder.entries.firstOrNull { it.name.equals(w, true) } } ?: SourceOrder.QUALITY
        set(value) = put(P, "sourceOrder", value.name.lowercase())
    var pinnedServer: String?
        get() = playback.word("pinnedServerId").ifEmpty { null }
        set(value) = put(P, "pinnedServerId", value)
    var subtitle: SubtitleDefault
        get() = playback.word("subtitlePreference").let { w -> SubtitleDefault.entries.firstOrNull { it.id == w } } ?: SubtitleDefault.AUTO
        set(value) = put(P, "subtitlePreference", value.id)
    var askStillWatching: Boolean
        get() = playback.optBoolean("askStillWatching", true)
        set(value) = put(P, "askStillWatching", value)
    var clearCacheOnExit: Boolean
        get() = playback.optBoolean("clearCacheOnExit", true)
        set(value) = put(P, "clearCacheOnExit", value)

    /** 播放预加载: the first [warmMb] of a title are read before it is started. */
    var preload: Boolean
        get() = playback.optBoolean("preload", true)
        set(value) = put(P, "preload", value)
    var warmMb: Int
        get() = playback.pick("warmMb", WARMS, 2)
        set(value) = put(P, "warmMb", value)
    /** 自动帧率切换: the TV's refresh rate follows the film's. */
    var autoFrameRate: Boolean
        get() = playback.optBoolean("autoFrameRate", true)
        set(value) = put(P, "autoFrameRate", value)
    /** 解码方式. Off: the TV's software decoders, for files its hardware shows broken. */
    var hardwareDecoding: Boolean
        get() = playback.optBoolean("mpvHardwareDecoding", true)
        set(value) = put(P, "mpvHardwareDecoding", value)
    var tunneling: Boolean
        get() = playback.optBoolean("tunneling", false)
        set(value) = put(P, "tunneling", value)

    /** What the media servers are told this app and this TV are called; empty = the usual names. */
    var clientName: String
        get() = playback.word("clientName")
        set(value) = put(P, "clientName", value.trim())
    var deviceName: String
        get() = playback.word("deviceName")
        set(value) = put(P, "deviceName", value.trim())
    /** The 播放 UA for API and picture requests too, not only for the video. */
    var uaForApi: Boolean
        get() = playback.optBoolean("uaForApi", false)
        set(value) = put(P, "uaForApi", value)

    var subtitleScale: Double
        get() = playback.number("subtitleScale", 1.0, 0.5, 2.0)
        set(value) = put(P, "subtitleScale", value)
    /** 100 = the usual place at the bottom; lower numbers are higher up (1 = 1% of the picture). */
    var subtitlePosition: Int
        get() = playback.number("subtitlePosition", 100.0, 0.0, 150.0).toInt()
        set(value) = put(P, "subtitlePosition", value)
    /** White subtitles glare on an HDR picture: how bright they are there. */
    var hdrSubtitles: Double
        get() = playback.number("hdrSubtitleBrightness", 1.0, 0.2, 1.0)
        set(value) = put(P, "hdrSubtitleBrightness", value)
    /** 音画同步 in ms (positive = sound later). */
    var audioDelayMs: Int
        get() = playback.number("audioDelayMs", 0.0, -3000.0, 3000.0).toInt()
        set(value) = put(P, "audioDelayMs", value)
    var subtitleLook: SubtitleLook
        get() = playback.let { o ->
            SubtitleLook(o.optLong("subtitleColor", 0xFFFFFFFFL).toInt(),
                o.word("subtitleEdge").takeIf { w -> SubtitleLook.EDGES.any { it.first == w } } ?: "auto", o.number("subtitleOutline", 1.0, 0.2, 4.0))
        }
        set(value) = settings.edit(P) {
            put("subtitleColor", value.color.toLong() and 0xFFFFFFFFL).put("subtitleEdge", value.edge).put("subtitleOutline", value.outline)
        }

    // ---- 弹幕 ----

    /** Comments per episode; 0 = all. */
    var danmakuCount: Int
        get() = danmakuJson.pick("maxCount", COUNTS, 3000)
        set(value) = put(D, "maxCount", value)
    var danmakuFixed: Boolean
        get() = danmakuJson.optBoolean("showFixed", true)
        set(value) = put(D, "showFixed", value)
    var convert: DanmakuConvert
        get() = danmakuJson.word("convert").let { w -> DanmakuConvert.entries.firstOrNull { it.name.equals(w, true) } } ?: DanmakuConvert.NONE
        set(value) = put(D, "convert", value.name.lowercase())
    var colors: DanmakuColorMode
        get() = danmakuJson.word("colorMode").let { w -> DanmakuColorMode.entries.firstOrNull { it.name.equals(w, true) } } ?: DanmakuColorMode.NONE
        set(value) = put(D, "colorMode", value.name.lowercase())
    val blockWords get() = danmakuJson.word("blockWords")
    val searchBlockWords get() = danmakuJson.let { if (it.has("searchBlockWords")) it.word("searchBlockWords") else "解说,手语" }
    fun saveBlockWords(words: String, search: String) = settings.edit(D) { put("blockWords", words.trim()).put("searchBlockWords", search.trim()) }
    val blockedCount get() = (blockWords + "\n" + searchBlockWords).split(',', '，', ';', '；', '\n').count { it.isNotBlank() }

    var danmakuFont: Double
        get() = danmakuJson.number("fontSize", 34.0, 10.0, 120.0)
        set(value) = put(D, "fontSize", value)
    var danmakuOpacity: Double
        get() = danmakuJson.number("opacity", 0.85, 0.0, 1.0)
        set(value) = put(D, "opacity", value)
    var danmakuArea: Double
        get() = danmakuJson.number("area", 0.5, 0.05, 1.0)
        set(value) = put(D, "area", value)
    /** Seconds one comment takes across the picture. */
    var danmakuSpeed: Double
        get() = danmakuJson.number("speed", 9.0, 2.0, 60.0)
        set(value) = put(D, "speed", value)

    // ---- 片头片尾 ----

    var skips: SkipModes
        get() {
            val o = settings.read(S)
            // Before version 2 「显示按钮」 was only the default, not a choice (the stable app upgrades it the same way).
            val old = o.optInt("defaults_version", 1) < 2
            fun mode(key: String, fallback: SkipMode) = when (o.word(key)) {
                "auto" -> SkipMode.AUTO
                "off" -> SkipMode.OFF
                "button" -> if (old && fallback == SkipMode.AUTO) SkipMode.AUTO else SkipMode.BUTTON
                else -> fallback
            }
            return SkipModes(mode("intro", SkipMode.AUTO), mode("recap", SkipMode.BUTTON), mode("credits", SkipMode.AUTO),
                o.optBoolean("first_episode_exception", true))
        }
        set(value) = settings.edit(S) {
            put("intro", value.intro.id).put("recap", value.recap.id).put("credits", value.credits.id)
            put("first_episode_exception", value.firstEpisodeException)
            // From here on 「显示按钮」 is a choice.
            if (optInt("defaults_version", 1) < 2) put("defaults_version", 2)
        }

    companion object {
        private val P = SettingsSection.PLAYBACK
        private val D = SettingsSection.DANMAKU
        private val S = SettingsSection.SEGMENTS
        val BUFFERS = listOf(64, 256, 512, 1024, 2048)
        val WARMS = listOf(2, 8, 32, 128)
        val SEEKS = listOf(5, 10, 15, 30)
        val COUNTS = listOf(1000, 3000, 5000, 0)
        val SUBTITLE_SCALES = listOf(0.75 to "小", 1.0 to "标准", 1.25 to "大", 1.5 to "特大")
        val HDR_SUBTITLES = listOf(1.0 to "100%（原样）", 0.85 to "85%", 0.7 to "70%", 0.55 to "55%")
        val DANMAKU_FONTS = listOf(28.0 to "小", 34.0 to "中", 40.0 to "大", 48.0 to "特大")
        val DANMAKU_OPACITIES = listOf(0.4 to "40%", 0.6 to "60%", 0.85 to "85%", 1.0 to "100%")
        val DANMAKU_AREAS = listOf(0.25 to "1/4 屏", 0.5 to "半屏", 0.75 to "3/4 屏", 1.0 to "全屏")
        val DANMAKU_SPEEDS = listOf(12.0 to "慢", 9.0 to "正常", 6.0 to "快")
    }
}
