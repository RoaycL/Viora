package com.viora.nativeplayer.tv

import java.util.Calendar
import java.util.Locale
import kotlin.math.abs
import kotlin.math.roundToInt
import kotlin.math.roundToLong
import uniffi.viora_engine.ItemKind
import uniffi.viora_engine.MediaItem
import uniffi.viora_engine.MediaSource
import uniffi.viora_engine.SegmentMode
import uniffi.viora_engine.SegmentSession
import uniffi.viora_engine.SegmentType
import uniffi.viora_engine.ServerItem
import uniffi.viora_engine.ServerKind
import uniffi.viora_engine.SkipSegment
import uniffi.viora_engine.StreamKind
import uniffi.viora_engine.TmdbCard
import uniffi.viora_engine.TmdbEpisode
import uniffi.viora_engine.TmdbSeason
import uniffi.viora_engine.VideoRange

/** One version of a title, on one server. */
internal data class PlayerSource(
    val serverId: String, val serverName: String, val kind: ServerKind, val item: MediaItem, val source: MediaSource,
    val accountScope: String,
) {
    data class Version(val server: String, val account: String, val item: String, val source: String)
    val version = Version(serverId, accountScope, item.id, source.id)

    fun sameItem(other: PlayerSource?) = other != null && serverId == other.serverId &&
        accountScope == other.accountScope && item.id == other.item.id

    fun sameVersion(other: PlayerSource) = version == other.version

    /** A refresh can omit the playing version, or return it with changed metadata. */
    fun panelOptions(available: List<PlayerSource>) = (listOf(this) + available).distinctBy { it.version }

    // The aggregate index holds the parent series, while playback points at one episode.
    fun libraryCopy(copies: List<ServerItem>): ServerItem? {
        val id = if (item.kind == ItemKind.EPISODE) item.seriesId else item.id
        return copies.firstOrNull { it.serverId == serverId && it.item.id == id }
            ?: copies.firstOrNull { it.serverId == serverId }
    }
}

/** 资源排序: which of a title's versions comes first. */
internal enum class SourceOrder(val label: String) {
    QUALITY("画质优先"), SPEED("速度优先"), SERVER("指定服务器优先"), BITRATE("高码率优先"),
    HDR("HDR 优先"), SUBTITLE("中文字幕优先"), BILINGUAL("双语字幕优先"),
}

internal enum class SkipMode(val id: String, val label: String) { AUTO("auto", "自动跳过"), BUTTON("button", "显示按钮"), OFF("off", "关闭") }

/** What the player does about 片头 / 前情 / 片尾 (设置 → 片头片尾). */
internal data class SkipModes(val intro: SkipMode, val recap: SkipMode, val credits: SkipMode, val firstEpisodeException: Boolean) {
    fun session(item: MediaItem?) = SegmentSession(item, SegmentMode.valueOf(intro.name), SegmentMode.valueOf(recap.name),
        SegmentMode.valueOf(credits.name), firstEpisodeException)
}

/**
 * The stable app's rules for titles, versions and playback without any UI (lib/features/player,
 * lib/data/aggregate/sources.dart), so plain JVM tests run them. The Windows app has the same
 * in EngineTrial/PlayerRules.cs.
 */
internal object PlayerRules {
    /** The day a title came out, else its year's first; what says neither goes last. */
    fun released(item: MediaItem): Long {
        item.premiereMs?.let { return it }
        val year = item.year?.takeIf { it in 1..9999 } ?: return Long.MIN_VALUE
        // Gregorian January 1 UTC. API 24/25 have no java.time, and this runs in the sort comparator.
        fun daysBefore(y: Int): Long {
            val n = y - 1L
            return 365 * n + n / 4 - n / 100 + n / 400
        }
        return (daysBefore(year) - daysBefore(1970)) * 86_400_000L
    }

    val RATES = listOf(0.5f, 0.75f, 1f, 1.25f, 1.5f, 2f, 3f)
    private val PLAIN_EPISODE = Regex("^第\\s*\\d+\\s*[集话話]$")

    private fun f(pattern: String, vararg args: Any) = String.format(Locale.ROOT, pattern, *args)
    private fun join(separator: String, vararg parts: String?) = parts.filter { !it.isNullOrEmpty() }.joinToString(separator)

    /** 「剧名 第 2 季 第 3 集 - 集名」 or 「片名 (年份)」. */
    fun title(item: MediaItem): String {
        if (item.kind != ItemKind.EPISODE) return item.year?.let { "${item.name} ($it)" } ?: item.name
        val season = item.seasonNumber?.takeIf { it > 1 }?.let { "第 $it 季" }
        val number = join(" ", season, item.episodeNumber?.let { "第 $it 集" })
        return join(" ", item.seriesName, number, item.name.takeIf { it.isNotEmpty() && '第' !in it }?.let { "- $it" })
    }

    /** An episode's card: its number, and its name unless that is just 「第 N 集」. */
    fun episodeLabel(number: Int?, name: String): String =
        join("  ", number?.let { "第 $it 集" }, name.trim().takeUnless(PLAIN_EPISODE::matches))

    fun seasonLabel(season: Int) = if (season == 0) "特别篇" else "第 $season 季"

    fun episodeShort(episode: MediaItem, current: MediaItem?): String {
        val number = episode.episodeNumber ?: return "下一集"
        val season = episode.seasonNumber ?: 1
        val changed = current != null && (current.seasonNumber ?: 1) != season
        return join(" ", if (changed) seasonLabel(season) else null, "第 $number 集")
    }

    /** In order, 特别篇 last. */
    fun seasons(episodes: List<MediaItem>): List<Int> =
        episodes.map { it.seasonNumber ?: 1 }.distinct().sortedBy { if (it == 0) Int.MAX_VALUE else it }

    /** The episode [step] places on in season order (特别篇 are only followed by 特别篇). */
    fun neighbour(episodes: List<MediaItem>, currentId: String, step: Int): MediaItem? {
        val current = episodes.firstOrNull { it.id == currentId } ?: return null
        val special = current.seasonNumber == 0
        val order = episodes.filter { (it.seasonNumber == 0) == special }
            .sortedWith(compareBy({ it.seasonNumber ?: 1 }, { it.episodeNumber ?: Int.MAX_VALUE }))
        return order.getOrNull(order.indexOfFirst { it.id == currentId } + step)
    }

    fun video(source: MediaSource) = source.streams.firstOrNull { it.kind == StreamKind.VIDEO }

    fun resolution(source: MediaSource): String {
        val video = video(source)
        val w = video?.width ?: return "未知"
        val h = video.height ?: 0
        return if (w >= 3200 || h >= 1800) "4K" else if (w >= 1800 || h >= 1000) "1080P" else if (w >= 1200 || h >= 700) "720P" else "SD"
    }

    /** The groups of the version panels. */
    fun resolutionGroup(source: MediaSource) = resolution(source).takeIf { it == "4K" || it == "1080P" } ?: "其他"

    fun range(source: MediaSource) = when (video(source)?.range) {
        VideoRange.HDR10 -> "HDR10"
        VideoRange.HDR10_PLUS -> "HDR10+"
        VideoRange.HLG -> "HLG"
        VideoRange.DOLBY_VISION -> "杜比视界"
        else -> "SDR"
    }

    fun preferredSubtitle(source: MediaSource, bilingual: Boolean) = source.streams.any { stream ->
        if (stream.kind != StreamKind.SUBTITLE) return@any false
        val name = stream.title.orEmpty().lowercase()
        val dual = listOf("双语", "雙語", "中英", "英中", "bilingual", "chs&eng", "cht&eng").any(name::contains)
        if (dual || bilingual) return@any dual
        stream.language?.lowercase()?.substringBefore('-')?.substringBefore('_') in listOf("zh", "chi", "zho", "chs", "cht", "cmn") ||
            listOf("中文", "简体", "繁體", "繁体").any(name::contains)
    }

    fun rate(rate: Float) = if (rate % 1f == 0f) "${rate.toInt()}" else "$rate"

    /** 1:02:03 or 02:03. */
    fun clock(ms: Long): String {
        val s = ms.coerceAtLeast(0) / 1000
        return if (s >= 3600) f("%d:%02d:%02d", s / 3600, s / 60 % 60, s % 60) else f("%02d:%02d", s / 60, s % 60)
    }

    /** 「1 小时 05 分」 or 「48 分钟」. */
    fun duration(ms: Long): String {
        val minutes = ms / 60_000
        return if (minutes >= 60) f("%d 小时 %02d 分", minutes / 60, minutes % 60) else "$minutes 分钟"
    }

    fun score(value: Double?) = value?.takeIf { it > 0 }?.let { "★ " + f("%.1f", it) }

    /** Under a poster: 「2020 · ★ 7.8 · 3 季」. */
    fun posterLine(item: MediaItem, showScore: Boolean = true) = join(" · ", item.year?.toString(),
        if (showScore) score(item.communityRating) else null,
        item.childCount?.takeIf { item.kind == ItemKind.SERIES }?.let { "$it 季" })

    fun posterLine(card: TmdbCard) = join(" · ", card.year?.toString(), score(card.rating))
        .ifEmpty { if (card.isTv) "剧集" else "电影" }

    /** Limit the cards, not the episodes. A single long series must not crowd out other titles. */
    fun oncePerTitle(items: List<ServerItem>, limit: Int = Int.MAX_VALUE): List<ServerItem> = items.asSequence().distinctBy { (server, i) ->
        when {
            i.kind == ItemKind.EPISODE && !i.seriesId.isNullOrBlank() -> Triple("series", server, i.seriesId)
            i.kind == ItemKind.EPISODE && !i.seriesName.isNullOrBlank() -> Triple(server, i.seriesName, i.year)
            i.kind != ItemKind.EPISODE && !i.tmdbId.isNullOrBlank() -> Triple(i.kind, "tmdb", i.tmdbId)
            i.kind != ItemKind.EPISODE && !i.imdbId.isNullOrBlank() -> Triple(i.kind, "imdb", i.imdbId)
            i.kind != ItemKind.EPISODE && !i.tvdbId.isNullOrBlank() -> Triple(i.kind, "tvdb", i.tvdbId)
            i.kind != ItemKind.EPISODE && i.name.isNotBlank() -> Triple(i.kind, i.name, i.year)
            else -> Triple(i.kind, server, i.id)
        }
    }.take(limit).toList()

    /** Where a series goes on: the last episode begun, or the one after the last one finished. Null when nothing was watched. */
    fun startEpisode(episodes: List<MediaItem>, singleServer: Boolean = false): MediaItem? {
        // The same episode may have different IDs on different servers. Advance by
        // season and episode number, never by an offset in the merged list.
        val numbered = episodes.asSequence().filter { (it.seasonNumber ?: 1) > 0 && it.episodeNumber != null }
        val sequence = compareBy<MediaItem>({ it.seasonNumber ?: 1 }, { it.episodeNumber ?: Int.MAX_VALUE })
        val last = numbered.filter { it.userData?.let { d -> d.played || d.positionMs > 0 } == true }
            .maxWithOrNull(compareBy<MediaItem> { it.userData?.lastPlayedMs ?: 0L }.then(sequence)) ?: return null
        if (last.userData?.played != true) return last
        // Only the single-server mobile picker can identify an unnumbered file by its local ID.
        val candidates = if (singleServer) episodes.asSequence() else numbered
        return candidates.filter { sequence.compare(it, last) > 0 }.minWithOrNull(sequence) ?: last
    }

    /** TMDB's episodes of a season and the server's own on top (aired ahead, or not on TMDB yet). */
    fun seasonEpisodes(listed: List<TmdbEpisode>, library: List<MediaItem>, season: Int): List<TmdbEpisode> {
        val all = java.util.TreeMap<Int, TmdbEpisode>()
        for (e in listed) if (e.season == season) all[e.number] = e
        for (item in library) {
            val number = item.episodeNumber ?: continue
            if ((item.seasonNumber ?: 1) == season && !all.containsKey(number)) {
                all[number] = TmdbEpisode(season, number, item.name, item.overview.orEmpty(), null, null, item.runtimeMs?.let { (it / 60_000).toInt() })
            }
        }
        return all.values.toList()
    }

    /** Seasons in order, 特别篇 last; one only a server has keeps its number as its name. */
    fun seasonList(listed: List<TmdbSeason>, library: List<MediaItem>): List<Pair<Int, String>> {
        val all = LinkedHashMap<Int, String>()
        for (s in listed) all.getOrPut(s.number) { s.name.ifEmpty { seasonLabel(s.number) } }
        for (item in library) (item.seasonNumber ?: 1).let { n -> all.getOrPut(n) { seasonLabel(n) } }
        return all.toList().sortedBy { if (it.first == 0) Int.MAX_VALUE else it.first }
    }

    /**
     * 资源排序: pinned server, remembered server, then [order]. 画质: resolution, line speed,
     * bitrate, with the server being browsed first; 速度: line speed first; 指定服务器: that one first.
     * Same anchored 80 ms bands and stable tie-breaks as native/core/src/sources.rs.
     */
    fun rank(
        options: List<PlayerSource>, home: String?, order: SourceOrder = SourceOrder.QUALITY, pinned: String? = null,
        remembered: String? = null, latency: (String) -> Int? = { null },
    ): List<PlayerSource> {
        val first = remembered ?: home.takeIf { order == SourceOrder.QUALITY }
        if (options.size < 2) return options
        val pin = pinned.takeIf { order == SourceOrder.SERVER }
        class Candidate(val option: PlayerSource) {
            val quality = when (resolution(option.source)) { "4K" -> 3; "1080P" -> 2; "720P" -> 1; else -> 0 }
            val preference: Long = when (order) {
                SourceOrder.BITRATE -> option.source.bitrate ?: 0L
                SourceOrder.HDR -> if (range(option.source) != "SDR") 1L else 0L
                SourceOrder.SUBTITLE, SourceOrder.BILINGUAL -> if (preferredSubtitle(option.source, order == SourceOrder.BILINGUAL)) 1L else 0L
                else -> 0L
            }
            val delay = latency(option.serverId)?.takeIf { it >= 0 }?.toLong() ?: Long.MAX_VALUE
        }
        val priority = compareBy<Candidate> { it.option.serverId != pin }
            .thenBy { it.option.serverId != first }
            .thenByDescending { it.preference }
            .thenByDescending { if (order == SourceOrder.SPEED) 0 else it.quality }
        val withinBand = compareByDescending<Candidate> { it.quality }
            .thenByDescending { it.option.source.bitrate ?: 0L }
            .thenBy { it.option.serverId }.thenBy { it.option.accountScope }
            .thenBy { it.option.item.id }.thenBy { it.option.source.id }
        val rows = options.distinctBy { it.version }.mapTo(ArrayList()) { Candidate(it) }
        rows.sortWith(priority.thenBy { it.delay })
        var start = 0
        while (start < rows.size) {
            val anchor = rows[start]
            var end = start + 1
            while (end < rows.size && priority.compare(rows[end], anchor) == 0 && rows[end].delay - anchor.delay <= 80) end++
            if (end > start + 1) rows.subList(start, end).sortWith(withinBand)
            start = end
        }
        return rows.map { it.option }
    }

    /** 「S1E3」. */
    fun episodeCode(item: MediaItem): String? =
        if (item.kind == ItemKind.EPISODE) item.episodeNumber?.let { "S${item.seasonNumber ?: 1}E$it" } else null

    fun chinese(text: String?) = text?.any { it in '\u4e00'..'\u9fff' } == true

    /** 「5 小时前」 on a card. */
    fun ago(ms: Long?, now: Long = System.currentTimeMillis()): String {
        if (ms == null || ms <= 0) return ""
        val minutes = (now - ms) / 60_000
        if (minutes < 1) return "刚刚"
        if (minutes < 60) return "$minutes 分钟前"
        if (minutes < 24 * 60) return "${minutes / 60} 小时前"
        if (minutes < 30 * 24 * 60) return "${minutes / (24 * 60)} 天前"
        val at = Calendar.getInstance().apply { timeInMillis = ms }
        val month = at.get(Calendar.MONTH) + 1
        return if (at.get(Calendar.YEAR) == Calendar.getInstance().apply { timeInMillis = now }.get(Calendar.YEAR))
            "$month 月 ${at.get(Calendar.DAY_OF_MONTH)} 日" else "${at.get(Calendar.YEAR)} 年 $month 月"
    }

    fun size(bytes: Long): String = when {
        bytes >= 1L shl 30 -> f("%.2f GB", bytes / (1L shl 30).toDouble())
        bytes >= 1L shl 20 -> f("%.1f MB", bytes / (1L shl 20).toDouble())
        else -> "${(bytes / 1024.0).roundToInt()} KB"
    }

    fun bitrate(bps: Long) = f(if (bps >= 10_000_000) "%.1f Mbps" else "%.2f Mbps", bps / 1e6)

    fun fps(value: Double) = f(if (value % 1 == 0.0) "%.0f fps" else "%.3f fps", value)

    fun channels(count: Int) = if (count >= 6) "${count - 1}.1" else "$count.0"

    fun language(code: String?): String = when (code?.lowercase(Locale.ROOT)) {
        null -> ""
        "chi", "zho", "zh" -> "中文"
        "chs" -> "简体中文"
        "cht" -> "繁体中文"
        "eng", "en" -> "英语"
        "jpn", "ja" -> "日语"
        "kor", "ko" -> "韩语"
        "fre", "fra", "fr" -> "法语"
        "ger", "deu", "de" -> "德语"
        "spa", "es" -> "西班牙语"
        "ita", "it" -> "意大利语"
        "rus", "ru" -> "俄语"
        "tha", "th" -> "泰语"
        "und" -> "未知"
        else -> code
    }

    /** 「HEVC · 10bit · 23.976 fps · TRUEHD 7.1」. */
    fun specs(source: MediaSource): String {
        val v = video(source)
        val audio = source.streams.filter { it.kind == StreamKind.AUDIO }.let { all -> all.firstOrNull { it.isDefault } ?: all.firstOrNull() }
        // Servers that could not read the file send 0 for what they don't know.
        return join(" · ", v?.codec?.uppercase(Locale.ROOT), v?.bitDepth?.takeIf { it > 0 }?.let { "${it}bit" }, v?.frameRate?.takeIf { it > 0 }?.let(::fps),
            audio?.let { join(" ", it.codec?.uppercase(Locale.ROOT), it.channels?.takeIf { c -> c > 0 }?.let(::channels)) })
    }

    fun speed(bytesPerSecond: Double) = if (bytesPerSecond >= 1 shl 20) f("%.1f MB/s", bytesPerSecond / (1 shl 20)) else "${(bytesPerSecond / 1024).roundToInt()} KB/s"

    /**
     * Players download in bursts: a full buffer stops and shows speed 0, which is not a lost
     * connection. So with 5 s or more ahead, 0 reads 「已缓冲 …」.
     */
    fun downloadStatus(bytesPerSecond: Double, aheadMs: Long): String {
        if (bytesPerSecond > 0 || aheadMs < 5_000) return speed(bytesPerSecond.coerceAtLeast(0.0))
        val m = aheadMs / 60_000
        val s = aheadMs / 1000 % 60
        return "已缓冲 " + if (m > 0) (if (s == 0L) "$m 分" else "$m 分 $s 秒") else "$s 秒"
    }

    /** 「推后 1.5 秒」 / 「提前 0.3 秒」 / 「不偏移」. */
    fun shift(ms: Long, later: String = "推后", earlier: String = "提前") =
        if (abs(ms) < 50) "不偏移" else (if (ms > 0) later else earlier) + f(" %.1f 秒", abs(ms) / 1000.0)

    fun audioDelay(ms: Long) = if (ms == 0L) "不偏移" else "声音${if (ms > 0) "推后" else "提前"} ${abs(ms)} 毫秒"

    fun subtitleLift(position: Int) = (100 - position).coerceIn(0, 60).let { if (it > 0) "上移 $it%" else "默认" }

    fun segmentName(kind: SegmentType) = when (kind) {
        SegmentType.INTRO -> "片头"
        SegmentType.RECAP -> "前情提要"
        SegmentType.CREDITS -> "片尾"
        else -> "预告"
    }

    /** Where a segment's times come from. */
    fun providerName(id: String) = when (id) {
        "server" -> "媒体服务器"
        "chapters" -> "章节名"
        "theintrodb" -> "TheIntroDB"
        "introdb" -> "IntroDB"
        "publicmetadb" -> "PublicMetaDB"
        "manual" -> "手动标记"
        else -> id
    }

    fun percent(value: Double) = "${(value * 100).roundToLong()}%"
}

/** 片头 / 片尾 marked by hand; one mark serves a whole season (times from the start, the credits from the end). */
internal data class ManualMark(val introStartMs: Long? = null, val introEndMs: Long? = null, val creditsFromEndMs: Long? = null) {
    val isEmpty get() = introStartMs == null && introEndMs == null && creditsFromEndMs == null

    fun segments(durationMs: Long): List<SkipSegment> = buildList {
        if (introEndMs != null && introEndMs in 1 until durationMs) {
            add(SkipSegment(SegmentType.INTRO, introStartMs?.takeIf { it in 0L until introEndMs } ?: 0L, introEndMs, "manual", 1.0))
        }
        if (creditsFromEndMs != null && creditsFromEndMs in 1 until durationMs && (introEndMs == null || durationMs - creditsFromEndMs > introEndMs)) {
            add(SkipSegment(SegmentType.CREDITS, durationMs - creditsFromEndMs, durationMs, "manual", 1.0))
        }
    }

    /** Marks replace what the sources found of the same kind. */
    fun over(found: List<SkipSegment>, durationMs: Long): List<SkipSegment> {
        val mine = segments(durationMs)
        return (found.filter { s -> mine.none { it.kind == s.kind } } + mine).sortedBy { it.startMs }
    }
}

/** 默认字幕, by the stable app's names. */
internal enum class SubtitleDefault(val id: String, val label: String) {
    AUTO("auto", "自动"), ZH_HANS("zhHans", "简体中文"), ZH_HANT("zhHant", "繁体中文"), EN("en", "英语"), OFF("off", "关闭"),
}

/** 默认字幕: which track fits the choice (lib/player/subtitle_pick.dart). */
internal object SubtitlePick {
    data class Track(val id: Int, val title: String?, val language: String?, val external: Boolean)

    private val HANT = Regex("繁|cht|big5|traditional|zh[-_ ]?(tw|hk|hant)", RegexOption.IGNORE_CASE)
    private val HANS = Regex("简|chs|gb|simplified|zh[-_ ]?(cn|hans)", RegexOption.IGNORE_CASE)
    private val ZH = Regex("中|chinese|国语|普通话", RegexOption.IGNORE_CASE)
    private val EN = Regex("english|英", RegexOption.IGNORE_CASE)
    private val ZH_LANGS = setOf("chi", "zho", "zh", "chs", "zhs", "cmn", "zh-cn", "zh-hans", "zh-sg")
    private val HANT_LANGS = setOf("cht", "zht", "zh-tw", "zh-hk", "zh-hant", "zh-mo", "yue")
    private val EN_LANGS = setOf("eng", "en", "en-us", "en-gb")

    /** The track to switch to; null when the file has none that fits (its own choice then stays). */
    fun pick(tracks: List<Track>, wanted: SubtitleDefault): Int? {
        // Of two equal ones the file's own goes first.
        return tracks.map { it.id to score(it.title.orEmpty(), it.language, wanted).let { s -> if (s > 0) s * 2 + (if (it.external) 0 else 1) else 0 } }
            .filter { it.second > 0 }.maxByOrNull { it.second }?.first
    }

    private fun score(title: String, language: String?, wanted: SubtitleDefault): Int {
        val lang = language.orEmpty().lowercase(Locale.ROOT).replace('_', '-')
        val hant = HANT.containsMatchIn(title) || lang in HANT_LANGS
        val hans = HANS.containsMatchIn(title) || lang in setOf("chs", "zhs", "zh-hans", "zh-cn")
        val zh = hans || hant || lang in ZH_LANGS || ZH.containsMatchIn(title)
        return when (wanted) {
            SubtitleDefault.ZH_HANS -> if (hans) (if (hant) 2 else 4) else if (zh && !hant) 3 else 0
            SubtitleDefault.ZH_HANT -> if (hant) (if (hans) 2 else 4) else 0
            SubtitleDefault.EN -> if (lang in EN_LANGS || EN.containsMatchIn(title)) (if (zh) 1 else 4) else 0
            else -> 0
        }
    }
}
