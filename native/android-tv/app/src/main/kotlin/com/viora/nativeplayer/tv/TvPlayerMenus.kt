package com.viora.nativeplayer.tv

import android.view.View
import android.view.inputmethod.EditorInfo
import androidx.media3.common.C
import java.io.File
import kotlin.math.abs
import kotlin.math.roundToInt
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import uniffi.viora_engine.DanmakuAnime
import uniffi.viora_engine.DanmakuTarget
import uniffi.viora_engine.SegmentType
import uniffi.viora_engine.SkipSegment
import uniffi.viora_engine.SubtitleLanguage
import uniffi.viora_engine.danmakuEpisodes
import uniffi.viora_engine.danmakuTarget

/** The player's menus, with the stable app's words (player_page.dart). */
@androidx.annotation.OptIn(androidx.media3.common.util.UnstableApi::class)
internal class PlayerMenus(private val app: EnginePlayerActivity) {
    private val stage get() = app.stage
    private val options get() = app.options
    private val browser get() = app.browser
    private val menus = PlayMenus(stage)

    private fun mark(on: Boolean) = if (on) "  ✓" else ""
    private fun sub(label: String, icon: Icon, title: String = label, detail: String? = null, items: () -> List<PlayItem>) = PlayItem(label, icon, detail, title, items = items)
    /** Closes every menu before it acts: what it does shows on the picture. */
    private fun last(label: String, icon: Icon, run: () -> Unit) = PlayItem(label, icon) { stage.closeAll(); run() }

    private fun work(failed: String, block: suspend CoroutineScope.() -> Unit): Job {
        val source = app.source
        return app.scope.launch {
            try {
                block()
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                if (isActive && app.source === source) stage.toast(failed + EngineBrowser.describe(failure))
            }
        }
    }

    // ---- 更多 ----

    fun more(from: View?) = menus.open("播放设置", from) {
        val player = app.player
        val audio = player?.audio?.size ?: 0
        buildList {
            add(if (audio == 0) PlayItem("音轨 · 0 条", Icon.AUDIOTRACK) { stage.toast("没有可选的音轨") } else sub("音轨 · $audio 条", Icon.AUDIOTRACK, "音轨", items = ::audioItems))
            add(sub("字幕 · ${player?.subtitles?.size ?: 0} 条", Icon.SUBTITLES, "字幕", items = ::subtitleItems))
            if (app.source != null) {
                add(if (browser.danmakuConfig() != null || app.danmakuTrack != null || app.canLoadSavedComments) sub("弹幕 · ${app.danmakuStatus}", Icon.CHAT_OUTLINED, danmakuTitle, items = ::danmakuItems)
                    else PlayItem("弹幕 · ${app.danmakuStatus}", Icon.CHAT_OUTLINED) { danmaku(null) })
                add(last("切换资源（所有服务器）", Icon.SWAP_HORIZ, app::sources))
                if (app.isEpisode) add(last("选集", Icon.VIDEO_LIBRARY_OUTLINED, app::episodes))
            }
            add(sub("倍速 · ${PlayerRules.rate(app.rate)}x", Icon.SPEED, "倍速", items = ::rateItems))
            if (app.chapters.size >= 2) add(sub("章节 · ${app.chapters.size} 个", Icon.BOOKMARKS_OUTLINED, "章节", items = ::chapterItems))
            add(sub("睡眠定时 · ${app.sleepTimer.label}", Icon.BEDTIME_OUTLINED, "睡眠定时", items = ::sleepItems))
            add(sub("画面比例 · ${EnginePlayerActivity.FITS[app.fit]}", Icon.ASPECT_RATIO, "画面比例") {
                EnginePlayerActivity.FITS.mapIndexed { i, label -> PlayItem(label + mark(i == app.fit), Icon.ASPECT_RATIO) { app.fit(i) } }
            })
            if (app.isEpisode) add(last("上一集", Icon.SKIP_PREVIOUS) { app.goTo(-1) })
            app.source?.takeIf { app.durationMs > 0 }?.let { o ->
                add(sub("片头片尾标记" + if (app.mark.isEmpty) "" else " · 已标记", Icon.BOOKMARK_ADD_OUTLINED,
                    "片头片尾标记（${if (app.isEpisode) "第 ${o.item.seasonNumber ?: 0} 季各集通用" else "这部电影"}）", items = ::markItems))
            }
            if (app.playback != null) add(options.hardwareDecoding.let { hard ->
                PlayItem("解码方式 · ${if (hard) "硬解" else "软解"}（切换到${if (hard) "软解" else "硬解"}）", Icon.DEVELOPER_BOARD) { stage.closeAll(); app.decodeInHardware(!hard) }
            })
            add(last("媒体信息", Icon.INFO_OUTLINED, app::toggleInfo))
        }
    }

    private fun chapterItems(): List<PlayItem> {
        val now = app.chapters.indexOfLast { it.startMs <= app.positionMs + 500 }
        return app.chapters.mapIndexed { i, c ->
            PlayItem("${PlayerRules.clock(c.startMs)}  ${c.name.ifEmpty { "第 ${i + 1} 章" }}${mark(i == now)}", Icon.BOOKMARK_BORDER) { app.seekTo(c.startMs) }
        }
    }

    private fun sleepItems() = buildList {
        add(PlayItem("关闭" + mark(!app.sleepTimer.active), Icon.TIMER_OFF_OUTLINED) { app.sleepTimer.clear(); stage.toast("已关闭睡眠定时") })
        add(PlayItem((if (app.isEpisode) "本集播完" else "播完") + mark(app.sleepTimer.afterItem), Icon.STOP_CIRCLE_OUTLINED) {
            app.sleepAfterItem()
            stage.toast(if (app.isEpisode) "本集播完后停止，不自动播下一集" else "播完后停止")
        })
        for (m in SleepTimer.PRESETS) add(PlayItem("$m 分钟", Icon.TIMER_OUTLINED) { app.sleepTimer.after(m); stage.toast("$m 分钟后暂停播放") })
        if (app.sleepTimer.timed) add(PlayItem("现在：${app.sleepTimer.label}", Icon.BEDTIME_OUTLINED))
    }

    fun rate(from: View) = menus.open("倍速", from, items = ::rateItems)

    private fun rateItems() = PlayerRules.RATES.map { r -> PlayItem("${if (r % 1f == 0f) "%.1f".format(r) else "$r"}x${mark(abs(app.rate - r) < 0.001f)}", Icon.SPEED) { app.rate(r) } }

    // ---- small steps: the menu stays open, so a value is found by pressing again ----

    private fun steps(by: List<Long>, name: (Long) -> String, now: () -> Long, limit: Long, show: (Long) -> String, set: (Long) -> Unit): () -> List<PlayItem> = {
        by.map { step -> PlayItem(name(step), if (step < 0) Icon.ARROW_BACK else Icon.ARROW_FORWARD, stay = true) { set((now() + step).coerceIn(-limit, limit)) } } +
            PlayItem("恢复为 0", Icon.REFRESH, "现在：${show(now())}", stay = true) { set(0) }
    }

    private fun seconds(ms: Long) = (if (ms % 1000 == 0L) "${abs(ms) / 1000}" else "${abs(ms) / 1000.0}") + " 秒"

    // ---- 音轨 ----

    fun audio(from: View) {
        if (app.player?.audio.isNullOrEmpty()) stage.toast("没有可选的音轨") else menus.open("音轨", from, items = ::audioItems)
    }

    private fun audioItems() = app.player?.audio.orEmpty().map { t ->
        PlayItem(t.label + mark(t.selected), Icon.GRAPHIC_EQ, if (t.supported) null else "这台电视解不了") { app.player?.select(C.TRACK_TYPE_AUDIO, t) }
    } + sub("音画同步 · ${PlayerRules.audioDelay(options.audioDelayMs.toLong())}", Icon.SYNC, "音画同步", items = steps(
        listOf(-500, -250, -100, -50, 50, 100, 250, 500), { "声音${if (it < 0) "提前" else "推后"} ${abs(it)} 毫秒" }, { options.audioDelayMs.toLong() }, 3_000, PlayerRules::audioDelay,
    ) {
        options.audioDelayMs = it.toInt()
        app.player?.audioDelay(it.toInt())
    })

    fun cycleAudio() {
        val all = app.player?.audio?.filter { it.supported }.orEmpty().ifEmpty { return }
        val next = all[(all.indexOfFirst { it.selected } + 1) % all.size]
        app.player?.select(C.TRACK_TYPE_AUDIO, next)
        stage.toast("音轨：${next.label}")
    }

    // ---- 字幕 ----

    fun subtitle(from: View) = menus.open("字幕", from, items = ::subtitleItems)

    /** A few fixed values, the present one ticked. */
    private fun <T> choice(name: String, icon: Icon, among: List<Pair<T, String>>, read: () -> T, title: String = name, rowIcon: Icon = icon, write: (T) -> Unit) =
        sub("$name · ${among.label(read())}", icon, title) { among.map { (value, label) -> PlayItem(label + mark(value == read()), rowIcon) { write(value) } } }

    private fun subtitleItems(): List<PlayItem> {
        val tracks = app.player?.subtitles.orEmpty()
        return buildList {
            add(PlayItem("关闭字幕" + mark(tracks.none { it.selected }), Icon.SUBTITLES_OFF) { app.chooseSubtitle(null) })
            for (t in tracks) add(PlayItem(t.label + mark(t.selected), Icon.CLOSED_CAPTION) { app.chooseSubtitle(t) })
            val more = tracks.filter { !it.selected && isPlainText(it.format) }
            if (tracks.any { it.selected } && more.isNotEmpty()) add(sub("第二字幕 · ${app.player?.second?.label ?: "关"}", Icon.SUBTITLES, "第二字幕（双语：显示在主字幕下方；只支持文字字幕）") {
                val now = app.player?.second
                listOf(PlayItem("关闭" + mark(now == null), Icon.SUBTITLES_OFF) { app.player?.second = null }) +
                    more.map { t -> PlayItem(t.label + mark(now?.group?.mediaTrackGroup == t.group.mediaTrackGroup), Icon.SUBTITLES) { app.player?.second = t } }
            })
            if (app.source != null) add(sub("在线搜索字幕", Icon.TRAVEL_EXPLORE) {
                listOf(last("中文字幕", Icon.TRANSLATE) { search(SubtitleLanguage.CHINESE, "中文") }, last("英文字幕", Icon.TRANSLATE) { search(SubtitleLanguage.ENGLISH, "英文") })
            })
            add(choice("字幕大小", Icon.FORMAT_SIZE, PlaybackOptions.SUBTITLE_SCALES, { options.subtitleScale }) { options.subtitleScale = it; app.styleSubtitles() })
            add(sub("字幕样式 · ${options.subtitleLook.label}", Icon.TEXT_FORMAT, "字幕样式（ASS 等自带样式的字幕按字幕自己的样式）", items = ::lookItems))
            add(choice("HDR 字幕亮度", Icon.BRIGHTNESS6, PlaybackOptions.HDR_SUBTITLES, { options.hdrSubtitles }, "HDR 字幕亮度（只对 HDR / 杜比视界片源生效）") {
                options.hdrSubtitles = it
                app.styleSubtitles()
                stage.toast("HDR 字幕亮度：${PlayerRules.percent(it)}${if (app.player?.hdr != null) "" else "（播放 HDR 片源时生效）"}")
            })
            add(sub("字幕位置 · ${PlayerRules.subtitleLift(options.subtitlePosition)}", Icon.VERTICAL_ALIGN_CENTER, "字幕位置") {
                fun place(to: Int) { options.subtitlePosition = to.coerceIn(40, 100); app.styleSubtitles() }
                listOf(PlayItem("上移 5%", Icon.ARROW_UPWARD, stay = true) { place(options.subtitlePosition - 5) }, PlayItem("下移 5%", Icon.ARROW_DOWNWARD, stay = true) { place(options.subtitlePosition + 5) },
                    PlayItem("恢复默认", Icon.REFRESH, "现在：${PlayerRules.subtitleLift(options.subtitlePosition)}", stay = true) { place(100) })
            })
            app.player?.let { p ->
                add(sub("字幕延迟 · ${PlayerRules.shift(p.subtitleDelayMs)}", Icon.SCHEDULE, "字幕延迟", items = steps(
                    listOf(-2_000, -1_000, -500, -100, 100, 500, 1_000, 2_000), { "${if (it < 0) "提前" else "推后"} ${seconds(it)}" }, { p.subtitleDelayMs }, 60_000, { PlayerRules.shift(it) }) { p.subtitleDelayMs = it }))
            }
        }
    }

    private fun lookItems(): List<PlayItem> {
        val look = options.subtitleLook
        fun use(next: SubtitleLook) { options.subtitleLook = next; app.styleSubtitles() }
        return SubtitleLook.COLORS.map { (v, label) -> PlayItem("颜色 · $label${mark(v == look.color)}", Icon.FORMAT_COLOR_TEXT, stay = true) { use(options.subtitleLook.copy(color = v)) } } +
            SubtitleLook.EDGES.map { (v, label) -> PlayItem("边框 · $label${mark(v == look.edge)}", Icon.BORDER_STYLE, stay = true) { use(options.subtitleLook.copy(edge = v)) } } +
            if (look.edge == "box") emptyList() else SubtitleLook.OUTLINES.map { (v, label) ->
                PlayItem("${if (look.edge == "shadow") "阴影" else "描边"}粗细 · $label${mark(v == look.outline)}", Icon.LINE_WEIGHT, stay = true) { use(options.subtitleLook.copy(outline = v)) }
            }
    }

    fun cycleSubtitle() {
        val all = app.player?.subtitles.orEmpty()
        val next = all.getOrNull(all.indexOfFirst { it.selected } + 1)
        app.chooseSubtitle(next)
        stage.toast("字幕：${next?.label ?: "关闭"}")
    }

    /** The server's plugins, OpenSubtitles and 射手网: the results open as a menu, the one picked is shown at once. */
    private fun search(language: SubtitleLanguage, name: String) {
        val playback = app.playback ?: return
        stage.toast("正在搜索${name}字幕…")
        work("搜索字幕失败：") {
            val found = browser.findSubtitles(playback, language)
            if (app.playback !== playback) return@work
            if (found.found.isEmpty()) return@work stage.toast(when {
                found.errors.isNotEmpty() -> "搜索字幕失败：" + found.errors.joinToString("；")
                found.denied -> "当前账号没有字幕管理权限：请在服务器的用户设置里允许管理字幕"
                else -> "没有找到${name}字幕"
            })
            stage.toast(if (found.errors.isEmpty()) "找到 ${found.found.size} 条${name}字幕" else found.errors.joinToString("；"))
            app.showOsd()
            menus.open("${name}字幕 · ${found.found.size} 个结果", app.osd.subtitle) {
                found.found.map { one ->
                    PlayItem(one.name, Icon.CLOSED_CAPTION_OUTLINED, one.detail) {
                        stage.toast("正在下载字幕…")
                        work("下载字幕失败：") {
                            val file = one.fetch(File(app.cacheDir, "subtitles").apply { mkdirs() })
                            if (app.playback !== playback) return@work
                            if (file == null) return@work stage.toast("字幕已下载到服务器，重新打开播放后可在字幕菜单里选择")
                            app.addSubtitle(file)
                            stage.toast("已加载字幕：${one.name}")
                        }
                    }
                }
            }
        }
    }

    // ---- 弹幕 ----

    private val danmakuTitle get() = app.danmakuTrack?.let { "弹幕 · ${it.source} · ${app.danmakuStatus}" } ?: "弹幕 · ${app.danmakuStatus}"

    fun danmaku(from: View?) = when {
        app.source == null -> Unit
        browser.danmakuConfig() == null && app.danmakuTrack == null && !app.canLoadSavedComments -> stage.toast("还没有配置弹幕服务器：设置 → 弹幕")
        else -> menus.open(danmakuTitle, from, items = ::danmakuItems)
    }

    private fun danmakuItems(): List<PlayItem> {
        val o = app.source ?: return emptyList()
        val target = danmakuTarget(o.serverId, o.item)
        fun style(name: String, icon: Icon, among: List<Pair<Double, String>>, read: () -> Double, write: (Double) -> Unit) =
            choice(name, icon, among, read, "弹幕$name", Icon.CHAT_OUTLINED) { write(it); app.applyDanmakuStyle(); app.showDanmaku(true) }
        return buildList {
            if (app.danmakuTrack != null) add(PlayItem(if (app.danmakuOn) "隐藏弹幕" else "显示弹幕", if (app.danmakuOn) Icon.SPEAKER_NOTES_OFF_OUTLINED else Icon.SPEAKER_NOTES_OUTLINED) { app.danmakuToggle() })
            else if (app.canLoadSavedComments) add(PlayItem("显示离线弹幕", Icon.SPEAKER_NOTES_OUTLINED) { app.danmakuToggle() })
            val retry = app.danmakuRetry
            if (retry.isNotEmpty()) add(PlayItem("只重试失败的弹幕源（${retry.size}）", Icon.REFRESH) {
                if (app.source === o && app.danmakuRetry === retry) {
                    danmakuLookup?.cancel()
                    app.playback?.let { p -> app.loadDanmaku(announce = true) { browser.danmaku(p, retry = retry) } }
                }
            })
            add(style("显示区域", Icon.HEIGHT, PlaybackOptions.DANMAKU_AREAS, { options.danmakuArea }) { options.danmakuArea = it })
            add(style("字号", Icon.FORMAT_SIZE, PlaybackOptions.DANMAKU_FONTS, { options.danmakuFont }) { options.danmakuFont = it })
            add(style("不透明度", Icon.OPACITY, PlaybackOptions.DANMAKU_OPACITIES, { options.danmakuOpacity }) { options.danmakuOpacity = it })
            add(style("滚动速度", Icon.SPEED, PlaybackOptions.DANMAKU_SPEEDS, { options.danmakuSpeed }) { options.danmakuSpeed = it })
            add(last("搜索「${target.title}」并选择", Icon.SEARCH) { find(target, target.title) })
            add(last("按关键词搜索…", Icon.KEYBOARD) { ask(target) })
            add(sub("时间偏移 · ${PlayerRules.shift(app.danmaku.shiftMs, "延后")}", Icon.SCHEDULE, "弹幕时间偏移", items = steps(
                listOf(-10_000, -5_000, -1_000, -500, 500, 1_000, 5_000, 10_000), { "${if (it < 0) "提前" else "延后"} ${seconds(it)}" }, { app.danmaku.shiftMs }, 600_000, { PlayerRules.shift(it, "延后") }) {
                app.danmaku.shiftMs = it
                browser.setDanmakuShift(target, it)
            }))
            add(PlayItem("重新自动匹配", Icon.REFRESH) {
                danmakuLookup?.cancel()
                app.playback?.let { p -> app.loadDanmaku(announce = true) { browser.danmaku(p, rematch = true) } }
            })
        }
    }

    private fun ask(target: DanmakuTarget) = stage.dialog("搜索弹幕", width = 760) { close ->
        lateinit var field: Field
        fun go() {
            val words = field.value.trim()
            field.hideKeyboard()
            close()
            if (words.isNotEmpty()) find(target, words)
        }
        field = Field(context, null, target.title, "输入作品名，比如中文名或别名", action = EditorInfo.IME_ACTION_SEARCH, onDone = ::go)
        addView(field, linear(FILL, top = 24))
        with(stage) { this@dialog.addView(this@dialog.buttons(PillButton(context, "取消", onPress = close), PillButton(context, "搜索", Icon.SEARCH, onPress = ::go))) }
        field.box
    }

    private var danmakuLookup: Job? = null

    /** Works first, then the picked work's episodes; the season's other episodes follow the pick. */
    private fun find(target: DanmakuTarget, words: String) {
        val source = app.source ?: return
        danmakuLookup?.cancel()
        stage.toast("正在搜索弹幕「$words」…")
        danmakuLookup = work("搜索弹幕失败：") {
            val works = browser.danmakuFind(target, words)
            if (!isActive || app.source !== source) return@work
            if (works.isEmpty()) return@work stage.toast("没有搜到「$words」的弹幕")
            stage.toast("找到 ${works.size} 个作品")
            app.showOsd()
            menus.open("选择作品 · ${works.size} 个结果", app.osd.danmaku) {
                works.take(40).map { w -> last(w.episodeCount?.let { "${w.title} · $it 集" } ?: w.title, Icon.MOVIE_FILTER_OUTLINED) { pick(target, w) } }
            }
        }
    }

    private fun pick(target: DanmakuTarget, anime: DanmakuAnime) {
        val source = app.source ?: return
        danmakuLookup?.cancel()
        danmakuLookup = work("获取集列表失败：") {
            val episodes = danmakuEpisodes(anime)
            if (!isActive || app.source !== source) return@work
            fun load(i: Int) {
                if (app.source !== source) return
                val episode = episodes[i]
                app.loadDanmaku(announce = true, remember = { shift ->
                    browser.rememberDanmakuPick(target, anime, episode, i, shift)
                }) { uniffi.viora_engine.DanmakuReport(browser.danmakuPick(anime, episode), emptyList()) to browser.danmakuShift(target) }
            }
            when (episodes.size) {
                0 -> stage.toast("这个作品没有可用的集")
                1 -> load(0)
                else -> {
                    val now = episodes.indexOfFirst { target.episode != null && it.number == target.episode }
                    menus.open("选择集 · ${anime.title}", app.osd.danmaku, now) {
                        episodes.mapIndexed { i, e -> last(e.title + mark(i == now), Icon.PLAY_CIRCLE_OUTLINE) { load(i) } }
                    }
                }
            }
        }
    }

    // ---- 片头片尾标记 ----

    private fun markItems(): List<PlayItem> {
        val at = app.positionMs
        val length = app.durationMs
        val c = PlayerRules::clock
        fun from(s: SkipSegment) = if (s.provider == "manual") "手动标记" else "来自" + PlayerRules.providerName(s.provider)
        fun save(mark: ManualMark, what: String) {
            app.saveMark(mark, at)
            stage.toast(if (what.startsWith("已")) what else "已标记：$what${if (app.isEpisode) "，本季其他集自动沿用" else ""}")
        }
        val m = app.mark
        val intro = app.segments.firstOrNull { it.kind == SegmentType.INTRO }
        val credits = app.segments.firstOrNull { it.kind == SegmentType.CREDITS }
        return buildList {
            add(PlayItem("片头到这里结束（${c(at)}）", Icon.FIRST_PAGE, intro?.let { "现在：片头 ${c(it.startMs)}–${c(it.endMs)}（${from(it)}）" } ?: "现在：没有片头") {
                if (at <= (m.introStartMs ?: 0)) stage.toast("片头结束要在片头开始之后")
                else save(m.copy(introEndMs = at), "片头 ${c(m.introStartMs ?: 0)}–${c(at)}")
            })
            add(PlayItem("片头从这里开始（${c(at)}）", Icon.FIRST_PAGE, m.introStartMs?.let { "手动标记的片头现在从 ${c(it)} 开始" } ?: "手动标记的片头默认从 00:00 开始") {
                // Some shows open with a scene before the 片头: an end before the new start no longer holds.
                val next = m.copy(introStartMs = at, introEndMs = m.introEndMs?.takeIf { it > at })
                save(next, "片头从 ${c(at)} 开始${if (next.introEndMs == null) "，请再标记片头结束" else ""}")
            })
            add(PlayItem("片尾从这里开始（${c(at)}）", Icon.LAST_PAGE, credits?.let { "现在：片尾从 ${c(it.startMs)} 开始，结尾前 ${c(length - it.startMs)}（${from(it)}）" } ?: "现在：没有片尾") {
                if (at >= length || m.introEndMs?.let { at <= it } == true) stage.toast("片尾开始要在片头之后、结尾之前")
                else save(m.copy(creditsFromEndMs = length - at), "片尾从结尾前 ${c(length - at)} 开始")
            })
            if (m.introEndMs != null || m.introStartMs != null) add(PlayItem("清除片头标记", Icon.BACKSPACE_OUTLINED,
                "手动标记：${c(m.introStartMs ?: 0)}–${m.introEndMs?.let(c) ?: "未标结束"}") { save(m.copy(introStartMs = null, introEndMs = null), "已清除片头标记") })
            add(sub("片头固定为开头 N 秒", Icon.FIRST_PAGE, "片头固定为开头多少秒", m.introEndMs?.takeIf { (m.introStartMs ?: 0) == 0L }?.let { "现在：开头 ${it / 1000} 秒" } ?: "不用播放到那里，直接选秒数") {
                listOf(30L, 45L, 60L, 75L, 90L, 105L, 120L, 150L, 180L).map { s ->
                    PlayItem("$s 秒（跳到 ${c(s * 1000)}）${mark(app.mark.introEndMs == s * 1000 && (app.mark.introStartMs ?: 0) == 0L)}", Icon.TIMER_OUTLINED) {
                        save(app.mark.copy(introStartMs = null, introEndMs = s * 1000), "片头 00:00–${c(s * 1000)}")
                    }
                }
            })
            add(sub("片尾固定为结尾 N 秒", Icon.LAST_PAGE, "片尾固定为结尾多少秒", m.creditsFromEndMs?.let { "现在：结尾 ${it / 1000} 秒" } ?: "不用播放到那里，直接选秒数") {
                listOf(30L, 60L, 90L, 120L, 150L, 180L, 240L, 300L).map { s ->
                    PlayItem("$s 秒${mark(app.mark.creditsFromEndMs == s * 1000)}", Icon.TIMER_OUTLINED) { save(app.mark.copy(creditsFromEndMs = s * 1000), "片尾从结尾前 ${c(s * 1000)} 开始") }
                }
            })
            m.creditsFromEndMs?.let { add(PlayItem("清除片尾标记", Icon.BACKSPACE_OUTLINED, "手动标记：结尾前 ${c(it)}") { save(m.copy(creditsFromEndMs = null), "已清除片尾标记") }) }
        }
    }

    // ---- 媒体信息 ----

    fun facts(): List<Pair<String, String>> {
        val p = app.player ?: return emptyList()
        val f = p.exo.videoFormat
        val playback = app.playback
        return listOf<Pair<String, String?>>(
            "播放内核" to "Media3 ExoPlayer",
            "解码器" to p.decoder,
            "丢帧" to "${p.dropped} 帧",
            "分辨率" to f?.takeIf { it.width > 0 }?.let { "${it.width} × ${it.height}" },
            "帧率" to (f?.frameRate?.takeIf { it > 0 }?.toDouble() ?: playback?.source?.let(PlayerRules::video)?.frameRate)?.let { "%.3f fps".format(it) },
            "动态范围" to (p.hdr ?: "SDR"),
            "视频编码" to (f?.codecs ?: f?.sampleMimeType),
            "音轨" to p.audio.firstOrNull { it.selected }?.label,
            "音频输出" to p.audioOutput,
            "码率" to playback?.source?.bitrate?.let(PlayerRules::bitrate),
            "缓冲" to "${((p.bufferedMs - p.positionMs).coerceAtLeast(0) / 1000.0).roundToInt()} 秒",
            "播放方式" to if (playback?.offline == true) "本地文件" else if (playback?.transcoded == true) "服务器转码" else "直接播放",
            "播放 UA" to playback?.headers?.entries?.firstOrNull { it.key.equals("User-Agent", true) }?.value,
            "弹幕" to (app.danmakuTrack?.let { "${it.comments.size} 条 · ${it.source}" } ?: app.danmakuStatus.takeIf { app.source != null }),
        ).mapNotNull { (name, value) -> value?.takeIf { it.isNotEmpty() }?.let { name to it } } +
            app.segments.map { PlayerRules.segmentName(it.kind) to "${PlayerRules.clock(it.startMs)} – ${PlayerRules.clock(it.endMs)} · ${PlayerRules.providerName(it.provider)}" }
    }
}
