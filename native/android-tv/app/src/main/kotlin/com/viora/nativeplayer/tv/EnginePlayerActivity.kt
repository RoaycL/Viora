package com.viora.nativeplayer.tv

import android.content.Context
import android.content.Intent
import android.content.res.Configuration
import android.os.Bundle
import android.os.SystemClock
import android.util.Log
import android.view.Gravity
import android.view.KeyEvent
import android.view.MotionEvent
import android.view.View
import android.view.WindowManager
import android.widget.FrameLayout
import androidx.activity.ComponentActivity
import androidx.activity.addCallback
import androidx.media3.common.C
import java.io.File
import kotlin.math.abs
import kotlin.math.roundToInt
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CompletableJob
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.Deferred
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.async
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import uniffi.viora_engine.DanmakuTrack
import uniffi.viora_engine.DanmakuOutcome
import uniffi.viora_engine.DanmakuReport
import uniffi.viora_engine.DownloadEntry
import uniffi.viora_engine.ItemKind
import uniffi.viora_engine.MediaItem
import uniffi.viora_engine.PlaybackRun
import uniffi.viora_engine.ReportKind
import uniffi.viora_engine.ServerItem
import uniffi.viora_engine.SegmentSession
import uniffi.viora_engine.SkipAction
import uniffi.viora_engine.SkipSegment
import uniffi.viora_engine.compatibleResume
import uniffi.viora_engine.bestLine

/**
 * The player page (lib/features/player/player_page.dart): what plays and what comes after it, the
 * remote's keys, 片头片尾, reports to the server, and other versions when one can't be played.
 * The picture is [TvPlayer], the controls [PlayerOsd], the menus [PlayerMenus].
 */
internal class EnginePlayerActivity : ComponentActivity(), TvPlayer.Events, PlayerOsd.Actions {
    lateinit var browser: EngineBrowser
        private set
    lateinit var stage: Stage
        private set
    lateinit var osd: PlayerOsd
        private set
    lateinit var danmaku: DanmakuView
        private set
    val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate)
    val options get() = browser.options
    private lateinit var images: PosterLoader
    private lateinit var menus: PlayerMenus
    private lateinit var screen: FrameLayout
    /** Has the focus while no control has it. */
    private lateinit var picture: View
    private var touch: TouchPlayer? = null
    private lateinit var skipHost: FrameLayout
    private lateinit var glass: View
    private lateinit var glassText: android.widget.TextView
    private lateinit var thumb: FrameThumb
    private var thumbnailAt = 0L
    private var pictures: FramePictures? = null
    /** The file [loadExtras] last asked about, on its server. */
    private var extrasOf: String? = null
    var chapters: List<uniffi.viora_engine.Chapter> = emptyList()
        private set
    private lateinit var ring: View
    private lateinit var info: InfoPanel

    // What plays.
    var source: PlayerSource? = null
        private set
    var playback: EngineBrowser.Playback? = null
        private set
    var player: TvPlayer? = null
        private set
    private var opening: Job? = null
    private var ready = false
    private var progress: PlaybackRun? = null
    private lateinit var flushes: CompletableJob
    private var reportedPaused = false
    private var startAt = 0L
    private var broken = false
    private val tried = HashSet<PlayerSource.Version>()
    var rate = 1f
        private set
    var fit = 0
        private set

    // Around it.
    private var series: Triple<String, String?, Boolean>? = null
    private var episodes: Deferred<EpisodeBatch>? = null
    private var episodeBatch: EpisodeBatch? = null
    private var next: EpisodeSlot? = null
    private var previous: EpisodeSlot? = null
    private val refreshed = HashSet<PlayerSource.Version>()
    private val attemptedRoutes = HashSet<Pair<PlayerSource.Version, String>>()
    private var route: String? = null
    private var manualVersion: PlayerSource.Version? = null
    private var rollback: Previous? = null
    private data class Previous(
        val source: PlayerSource, val at: Long, val route: String?, val manual: Boolean, val tracks: TvPlayer.SavedTracks,
    )
    private var preloaded: EpisodeSlot? = null
    private var prepared: Prepared? = null
    private var found: List<SkipSegment> = emptyList()
    var segments: List<SkipSegment> = emptyList()
        private set
    var mark = ManualMark()
        private set
    private var segmentsAsked = false
    private var segmentSession: SegmentSession? = null
    private var neighboursPending = false
    val sleepTimer = SleepTimer { now }
    private var skip: SkipAction? = null
    private var pill: View? = null
    private var countdown: Job? = null
    private var subtitleChosen = false
    private var defaultSubtitle: String? = null
    private var streak = 0
    private var goingOn = false

    var danmakuTrack: DanmakuTrack? = null
        private set
    var danmakuLoading = false
        private set
    var danmakuRetry: List<String> = emptyList()
        private set
    private var danmakuMessage: String? = null
    private var danmakuWanted = true
    private var danmakuJob: Job? = null

    // Keys and time.
    private var osdUntil = 0L
    private val preview by lazy { TvSeekPreview(options.seekSeconds * 1_000L) }
    private var commit: Job? = null
    private val downloadOwner = Any()
    private var backgrounded = false
    private lateinit var reportId: String
    private var reportedAt = 0L
    private var slowAt = 0L
    private var openingAt = 0L
    private var measuredLine: String? = null
    private var stalling = false
    private var startMode = 0

    private class Prepared(val source: PlayerSource, val playback: EngineBrowser.Playback, val at: Long,
                           val order: SourceOrder, val pinned: String?)

    val item: MediaItem? get() = source?.item
    val isEpisode get() = source?.item?.kind == ItemKind.EPISODE
    /** Only the on-screen clock may look ahead of Media3. */
    val positionMs get() = player?.takeIf { ready }?.positionMs ?: startAt
    private val displayMs get() = touch?.previewMs ?: preview.pending ?: positionMs
    val durationMs get() = player?.durationMs?.takeIf { it > 0 } ?: item?.runtimeMs ?: 0L
    private val now get() = SystemClock.elapsedRealtime()

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        // The stable app's IndexSyncGate: background index sync waits while a video plays.
        uniffi.viora_engine.holdIndexSync()
        browser = TvEngine.of(this)
        images = PosterLoader(this, scope)
        stage = Stage(this, touchPlayer = !intent.getBooleanExtra(TV_SESSION, false) && isTouchDevice()).apply { root.setBackgroundColor(0) }
        menus = PlayerMenus(this)
        screen = FrameLayout(this)
        danmaku = DanmakuView(this).apply { half = browser.local(SettingsPage.LITE, true) }
        picture = View(this).apply {
            isFocusable = true
            isFocusableInTouchMode = true
            contentDescription = "播放画面"
            if (android.os.Build.VERSION.SDK_INT >= 26) defaultFocusHighlightEnabled = false
        }
        val handheld = stage.touchPlayer
        val edge = if (handheld) TouchPlayerLayout.EDGE else Tv.SAFE
        val spinnerSize = if (handheld) 48 else 72
        osd = PlayerOsd(this, this, handheld)
        ring = spinner(spinnerSize, if (handheld) Tv.ACCENT else Tv.WHITE)
        skipHost = FrameLayout(this).apply { clipChildren = false }
        glassText = text(if (handheld) 34 else 44, face = Tv.BOLD).apply { fontFeatureSettings = "tnum" }
        thumb = FrameThumb(this, scope, if (handheld) 288 else 400)
        glass = column {
            gravity = Gravity.CENTER_HORIZONTAL
            if (handheld) {
                setPadding(20, 14, 20, 14)
                background = Tv.round(0xEB101B2D.toInt(), 32f, 1, 0x30FFFFFF)
            } else {
                setPadding(36, 20, 36, 20)
                background = Tv.round(0xCC14161E.toInt(), 24f, 1, Tv.LINE)
            }
            addView(thumb, linear(bottom = 16))
            addView(glassText, linear())
            visibility = View.GONE
        }
        info = InfoPanel(this).apply { visibility = View.GONE }
        stage.pages.apply {
            addView(picture, FILL, FILL)
            addView(osd, FILL, FILL)
            addView(skipHost, if (handheld) frame(gravity = Gravity.TOP or Gravity.END, right = edge)
                else frame(gravity = Gravity.BOTTOM or Gravity.END, right = edge, bottom = 250))
            addView(ring, frame(spinnerSize, spinnerSize, Gravity.CENTER))
            addView(glass, frame(gravity = Gravity.CENTER, bottom = if (handheld) 56 else 0))
            addView(info, frame(if (handheld) 580 else 620, WRAP, Gravity.TOP or Gravity.END, top = if (handheld) 120 else 150, right = edge))
        }
        stage.onFocusLost = { picture.requestFocus() }
        setContentView(FrameLayout(this).apply {
            setBackgroundColor(android.graphics.Color.BLACK)
            addView(screen, FILL, FILL)
            addView(danmaku, FILL, FILL)
            addView(stage.root, FILL, FILL)
        })
        if (handheld) {
            touch = TouchPlayer(this)
            osd.addOnLayoutChangeListener { _, _, _, _, bottom, _, _, _, oldBottom ->
                if (oldBottom != bottom) styleSubtitles()
            }
        }
        startMode = window.attributes.preferredDisplayModeId
        applyDanmakuStyle()
        picture.requestFocus()
        showOsd()
        onBackPressedDispatcher.addCallback(this) { goBack() }
        scope.launch { while (true) { tick(); delay(250) } }
        savedInstanceState?.getBundle(RESUME)?.let { last ->
            // A launch position (including explicit restart) only applies to the original start.
            intent.removeExtra(START)
            intent.removeExtra(DOWNLOAD)
            intent.putExtras(last)
        }
        begin()
        intent.getStringExtra(SHOT)?.takeIf { applicationInfo.flags and android.content.pm.ApplicationInfo.FLAG_DEBUGGABLE != 0 }?.let { name ->
            scope.launch { ShotsWalk.player(this@EnginePlayerActivity, File(filesDir, "shots"), name) }
        }
    }

    /** From the page that opened this one; by its ids when the system started the app anew in between. */
    private fun begin() {
        val from = if (intent.hasExtra(START)) intent.getLongExtra(START, 0L) else null
        intent.getStringExtra(DOWNLOAD)?.let { id ->
            val dir = TvEngine.downloadDir(this)
            opening = scope.launch {
                try {
                    val one = withContext(Dispatchers.IO) { browser.playableDownload(id, dir) }
                    open(browser.downloadedSource(one), if (one.played) 0L else one.positionMs, downloadId = one.id)
                } catch (cancelled: CancellationException) {
                    throw cancelled
                } catch (failure: Exception) {
                    fail(EngineBrowser.describe(failure))
                }
            }
            return
        }
        val server = intent.getStringExtra(SERVER) ?: return finish()
        val id = intent.getStringExtra(ITEM) ?: return finish()
        val owner = intent.getStringExtra(OWNER) ?: return fail("无法确认原播放账号，请重新选择影片")
        val version = intent.getStringExtra(SOURCE)
        handover?.takeIf { it.accountScope == owner && it.serverId == server && it.item.id == id && it.source.id == version }
            ?.let { return open(it, from) }
        opening = scope.launch {
            try {
                browser.localCopy(server, id, owner, version)?.let { return@launch open(browser.downloadedSource(it), from) }
                val account = browser.on(server)
                browser.requireOwner(server, owner, account)
                val all = browser.sourcesOf(server, account.item(id))
                browser.requireOwner(server, owner, account)
                val chosen = all.firstOrNull { version == null || it.source.id == version }
                    ?: throw FormException("所选版本已不可用，请重新选择版本")
                open(chosen, from)
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                fail(EngineBrowser.describe(failure))
            }
        }
    }

    // ---- opening ----

    /** Plays [o]: a new title, or another version of the same one ([same]). */
    fun open(o: PlayerSource, atMs: Long?, same: Boolean = false, downloadId: String? = null,
             resolvedEpisode: EngineBrowser.Playback? = null, lineId: String? = null, restore: TvPlayer.SavedTracks? = null) {
        val tracks = restore ?: if (same && source?.sameVersion(o) == true) player?.saveTracks(subtitleChosen) else null
        val paused = same && (tracks?.paused ?: (player?.paused == true))
        if (!same) manualVersion = o.version.takeIf { source == null && intent.getBooleanExtra(MANUAL, false) }
        route = lineId
        openingAt = now
        measuredLine = lineId ?: browser.record(o.serverId)?.let(::bestLine)?.id
        stalling = false
        stopPlayer()
        broken = false
        val changed = !o.sameItem(source)
        if (source != null && (!same || source?.sameVersion(o) != true)) sleepTimer.handoff()
        source = o
        startAt = atMs ?: 0L
        if (!same || changed) reset(o, same)
        val session = resetSegments(o.item)
        val initial = mark
        val marks = scope.async {
            val saved = withContext(Dispatchers.IO) { quietly { browser.mark(ServerItem(o.serverId, o.item)) } ?: ManualMark() }
            if (segmentSession === session && mark === initial) {
                mark = saved
                if (segmentsAsked) mergeSegments()
            }
            saved
        }
        osd.title(PlayerRules.title(o.item))
        showButtons()
        showOsd()
        opening?.cancel()
        opening = scope.launch {
            try {
                startAt = atMs ?: browser.resumePosition(o)
                val waiting = prepared?.takeIf { options.preload && it.source.sameVersion(o) && now - it.at < PREPARED_MS }
                prepared = null
                val resolved = if (lineId != null && resolvedEpisode == null) browser.playbackOnLine(o, lineId, startAt)
                    else browser.playback(o, startAt, resolvedEpisode ?: waiting?.playback, downloadId)
                val next = resolved.copy(restored = browser.restoreForPlayback(resolved))
                try {
                    val intro = startupIntro(next, marks, session)
                    browser.playbackAccount(next)
                    run(if (intro == null) next else next.copy(startMs = intro.endMs), intro, tracks, paused)
                } finally {
                    if (playback?.restored !== next.restored) next.restored?.close()
                }
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                Log.i(TAG, "open: ${failure.javaClass.simpleName}")
                if (restorePrevious()) return@launch
                if (failure is FormException) return@launch fail(EngineBrowser.describe(failure))
                another(o, startAt, EngineBrowser.describe(failure))
            }
        }
    }

    private suspend fun startupIntro(what: EngineBrowser.Playback, marks: Deferred<ManualMark>, session: SegmentSession): SkipSegment? {
        val item = what.item ?: return null
        if (what.startMs != 0L || options.skips.intro != SkipMode.AUTO ||
            (item.kind != ItemKind.EPISODE && item.kind != ItemKind.MOVIE)) return null
        val length = what.source.runtimeMs?.takeIf { it > 0 } ?: item.runtimeMs?.takeIf { it > 0 } ?: return null
        val account = browser.playbackAccount(what)
        // No network, and a slow local read must not block opening or mutate a later session.
        val cache = scope.async(Dispatchers.IO) {
            quietly { account?.cachedSegments(browser.store, item, what.source.id, length, browser.settings.segmentConfig()) }.orEmpty()
        }
        return try {
            withTimeoutOrNull(500) {
                val saved = marks.await()
                val found = cache.await()
                if (segmentSession !== session) return@withTimeoutOrNull null
                session.setSegments(saved.over(found, length))
                session.autoIntro()
            }
        } finally {
            cache.cancel()
        }
    }

    /** What belongs to one title is gone with it. */
    private fun reset(o: PlayerSource, same: Boolean) {
        dropExtras()
        // Switching servers invalidates episode IDs, but the fallback chain
        // must remember failed versions to avoid bouncing between servers.
        if (!same) {
            streak = if (goingOn) streak + 1 else 0
            goingOn = false
            tried.clear()
            refreshed.clear()
            attemptedRoutes.clear()
            rollback = null
        }
        preparing?.cancel()
        preloaded = null
        subtitleChosen = false
        next = null
        previous = null
        neighboursPending = o.item.kind == ItemKind.EPISODE
        episodeBatch = null
        danmakuJob?.cancel()
        danmakuJob = null
        danmakuLoading = false
        danmakuTrack = null
        danmakuRetry = emptyList()
        danmakuMessage = null
        danmaku.comments = emptyList()
        danmaku.shiftMs = 0
        osd.panel(null)
        stage.closeAll()
        info.visibility = View.GONE
    }

    private fun resetSegments(item: MediaItem?): SegmentSession {
        stopCountdown()
        showSkip(null)
        found = emptyList()
        segments = emptyList()
        segmentsAsked = false
        mark = ManualMark()
        osd.marks(emptyList())
        segmentSession?.close()
        return options.skips.session(item).also { segmentSession = it }
    }

    private fun run(
        what: EngineBrowser.Playback, intro: SkipSegment? = null, tracks: TvPlayer.SavedTracks? = null,
        paused: Boolean = tracks?.paused == true,
    ) {
        segmentSession?.start(what.startMs, intro)
        playback = what
        if (neighboursPending) source?.let(::findNeighbours)
        startAt = what.startMs
        ready = false
        defaultSubtitle = null
        subtitleChosen = tracks?.manual == true
        val key = source?.takeUnless { what.offline }?.let { PlayCache.key(it.accountScope, what.source) }
        val one = TvPlayer(this, options, key, this)
        player = one
        screen.removeAllViews()
        screen.addView(one.view, FILL, FILL)
        one.fit(fit)
        one.rate(rate)
        styleSubtitles()
        danmaku.clock = { player?.takeIf { ready }?.positionMs }
        // A slow server may finish opening after Home was pressed.
        checkSleep()
        one.open(what, what.startMs, paused || backgrounded || sleepTimer.stopped, tracks)
        if (danmakuTrack == null && !danmakuLoading && browser.settings.danmaku.enabled) loadDanmaku(announce = false) { browser.danmaku(what) }
        holdDownloads(!what.offline)
    }

    /** Ends what plays; the server hears where. */
    private fun stopPlayer(changingDecoder: Boolean = false) {
        opening?.cancel()
        touch?.cancel()
        cancelPreview()
        val at = positionMs
        // Commit before release. When a decoder is changing, closing the page must still stop the run.
        if (changingDecoder) tell(ReportKind.PROGRESS, at, true)
        else {
            tell(ReportKind.STOPPED, at, false)
            playback?.restored?.close()
        }
        val old = player ?: return
        player = null
        ready = false
        danmaku.running = false
        danmaku.clock = null
        screen.removeAllViews()
        old.release()
    }

    /** Persist before returning from the Media3 callback. Only network I/O outlives the page. */
    private fun tell(kind: ReportKind, at: Long, paused: Boolean, ended: Boolean = false) {
        val run = progress ?: return
        val sending = flushes
        val stop = kind == ReportKind.STOPPED
        if (stop) progress = null
        reportedAt = now
        reportedPaused = paused
        val engine = browser
        val submitted = reportedAt
        val local = playback?.offline == true
        val trace = "operation=playback_report sessionId=$reportId event=$kind engine=${if (local) "offline" else "server"}"
        fun failed(stage: String, error: Exception) {
            val line = "$trace stage=$stage outcome=failed errorCode=${error.javaClass.simpleName} elapsedMs=${SystemClock.elapsedRealtime() - submitted}"
            Log.w(TAG, line)
            AppLog.write(line)
            if (stop && (!local || stage == "record")) engine.playbackWarning(if (stage == "record") "保存播放进度失败，续播位置可能不准确"
                else "进度已保存到本机，下次连接时会重试同步")
        }
        try {
            val flush = if (stop) run.recordStop(at, ended, player?.durationMs?.takeIf { it > 0 } ?: playback?.source?.runtimeMs ?: item?.runtimeMs)
                else run.record(kind, at, paused, ended)
            if (!flush) return
            CoroutineScope(engine.work.coroutineContext + sending).launch {
                try {
                    run.flush()
                    if (kind != ReportKind.PROGRESS) AppLog.write("$trace stage=flush outcome=ok elapsedMs=${SystemClock.elapsedRealtime() - submitted}")
                } catch (cancelled: CancellationException) {
                    throw cancelled
                } catch (failure: Exception) {
                    failed("flush", failure)
                }
            }
        } catch (failure: Exception) {
            failed("record", failure)
        } finally {
            // The handle belongs to all outstanding flushes, including those still queued on IO.
            if (stop) sending.complete()
        }
    }

    private fun holdDownloads(on: Boolean) {
        val app = applicationContext
        browser.setDownloadPlayer(downloadOwner, on) { TvEngine.downloadDir(app) }
    }

    // ---- when a version can't be played ----

    private fun restorePrevious(): Boolean {
        val previous = rollback ?: return false
        rollback = null
        stage.toast("切换失败，正在恢复原播放")
        manualVersion = previous.source.version.takeIf { previous.manual }
        open(previous.source, previous.at, same = true, lineId = previous.route, restore = previous.tracks)
        return true
    }

    override fun failed(message: String, decoding: Boolean, http: Int?, transport: Boolean) {
        val what = playback ?: return
        val o = source
        val at = if (ready) positionMs else startAt
        val early = !ready
        if (early && restorePrevious()) return
        if (o == null || what.offline) return fail(message)
        AppLog.write("operation=player_error http=$http transport=$transport decoding=$decoding early=$early")
        if (http == 429) return fail("服务器正在限流，请稍后重试")
        if (http in setOf(401, 403, 404, 410) && refreshed.add(o.version)) {
            stage.toast("播放链接失效，正在重新获取…")
            browser.playbackInfoCache()?.clear(o.serverId)
            open(o, at, same = true, lineId = route)
            return
        }
        if (transport || http != null && http in 500..599) {
            val server = browser.record(o.serverId)
            val current = route ?: server?.let(::bestLine)?.id
            if (current != null) attemptedRoutes += o.version to current
            val alternate = server?.lines?.sortedBy { it.latencyMs ?: Int.MAX_VALUE }?.firstOrNull {
                o.version to it.id !in attemptedRoutes
            }
            if (alternate != null) {
                attemptedRoutes += o.version to alternate.id
                stage.toast("当前线路不可用，正在尝试 ${alternate.name}")
                open(o, at, same = true, lineId = alternate.id)
                return
            }
        }
        if (decoding && !what.transcoded) {
            val tracks = player?.saveTracks(subtitleChosen)
            stopPlayer(changingDecoder = true)
            startAt = at
            stage.toast("这个片源放不了，正在改用服务器转码…")
            opening = scope.launch {
                try {
                    run(browser.transcoded(what, at), tracks = tracks)
                } catch (cancelled: CancellationException) {
                    throw cancelled
                } catch (failure: Exception) {
                    Log.i(TAG, "transcode: ${failure.javaClass.simpleName}")
                    another(o, at, "$message，服务器也没法转码")
                }
            }
        } else if (early || transport || http != null) {
            stopForAnother()
            another(o, at, message)
        } else {
            startAt = at
            fail(message)
        }
    }

    /** The failed player goes while the title stays. */
    private fun stopForAnother() {
        val at = positionMs
        stopPlayer()
        startAt = at
    }

    /** The best version not tried yet, on whichever server. */
    private fun another(o: PlayerSource, at: Long, message: String) {
        if (restorePrevious()) return
        if (manualVersion == o.version) return fail("$message。已保留手选版本，可重试或返回详情页重新选择。")
        tried += o.version
        stage.toast("当前版本无法播放，正在尝试其他版本…")
        opening = scope.launch {
            val other = browser.fallbackSource(o, tried.toSet(), at, OTHERS_MS)
            if (other == null) return@launch fail(message)
            stage.toast("已切换到 ${PlayerRules.resolution(other.source)} · ${other.serverName}")
            open(other, at, same = true)
        }
    }

    private fun fail(message: String, title: String = "无法播放", retry: (() -> Unit)? = null) {
        val at = positionMs
        stopPlayer()
        startAt = at
        broken = true
        if (retry == null) AppLog.write("player: $message")
        hideOsd()
        stage.closeAll()
        val sheet = column {
            setPadding(44, 44, 44, 44)
            background = Tv.round(0xF014161E.toInt(), 24f, 1, Tv.LINE)
        }
        val again = PillButton(this, "重试", Icon.REFRESH) {
            stage.close(sheet)
            tried.clear()
            refreshed.clear()
            attemptedRoutes.clear()
            retry?.invoke() ?: source?.let { open(it, at, same = true, lineId = route) } ?: begin()
        }
        sheet.addView(text(36, face = Tv.BOLD, value = title))
        sheet.addView(text(22, Tv.TEXT2, lines = 5, value = message, height = 1.5f), linear(FILL, top = 16))
        sheet.addView(text(20, Tv.TEXT3, lines = 3, value = if (!intent.hasExtra(DOWNLOAD)) "可以重试，或回到详情页换一个版本或服务器。" else "可以重试，或返回下载页检查文件状态。", height = 1.5f), linear(FILL, top = 10))
        sheet.addView(row {
            addView(again)
            addView(PillButton(context, "返回") { finish() }, linear(start = 16))
        }, linear(top = 32))
        stage.open(sheet, frame(900, WRAP, Gravity.CENTER), 0, onBack = { finish(); true }) { again }
    }

    // ---- what the player says ----

    override fun ready() {
        val one = player ?: return
        val what = playback ?: return
        checkSleep()
        if (!ready && sleepTimer.stopped) one.pause()
        if (!ready && !what.offline && !what.transcoded) measuredLine?.let {
            browser.sampleLine(what.serverId, it, now - openingAt)
        }
        ready = true
        if (progress == null) {
            val run = try {
                browser.openPlayback(what)
            } catch (failure: Exception) {
                if (restorePrevious()) return
                return fail(EngineBrowser.describe(failure))
            }
            rollback = null
            progress = run
            flushes = SupervisorJob(browser.work.coroutineContext[Job])
            flushes.invokeOnCompletion { run.close() }
            reportId = newId()
            tell(ReportKind.START, one.positionMs, one.paused)
            if (tried.isEmpty() && !what.offline) source?.takeIf { it.version == manualVersion }?.let {
                browser.rememberServer(it.item, it.serverId)
            }
        }
        styleSubtitles()
        askStillWatching()
        changed()
        loadExtras(what)
    }

    /** The timeline's pictures and the chapters, once it plays: neither may hold up the start. */
    private fun loadExtras(what: EngineBrowser.Playback) {
        val file = "${what.serverId}|${what.source.itemId}|${what.source.id}"
        if (extrasOf == file) return // the same one, transcoded or opened again
        dropExtras()
        extrasOf = file
        fun ask(block: suspend () -> Unit) = scope.launch {
            try {
                block()
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                Log.i(TAG, "extras: ${failure.javaClass.simpleName}")
            }
        }
        ask {
            val found = browser.previews(what) ?: return@ask
            if (extrasOf != file) return@ask found.close()
            pictures = FramePictures(found)
            thumb.pictures = pictures
            Log.i(TAG, "previews: ready")
        }
        ask {
            val found = browser.chapters(what)
            if (extrasOf == file) chapters = found
        }
    }

    private fun dropExtras() {
        extrasOf = null
        chapters = emptyList()
        thumb.pictures = null
        pictures?.let { old -> browser.work.launch { old.close() } }
        pictures = null
    }

    override fun changed() {
        val one = player ?: return
        if (ready && !backgrounded && reportedPaused != one.paused) tell(ReportKind.PROGRESS, one.positionMs, one.paused)
        osd.playing(!one.paused)
        osd.rate(one.rate)
        val runs = one.exo.isPlaying
        danmaku.running = runs && danmakuOn
        if (runs) window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON) else window.clearFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        if (one.paused && ready) showOsd()
    }

    override fun seeked(positionMs: Long) {
        val one = player ?: return
        if (ready && positionMs >= 0) tell(ReportKind.PROGRESS, positionMs, one.paused)
    }

    override fun tracks() {
        pickSubtitle()
        styleSubtitles()
    }

    private fun checkSleep(ended: Boolean = false): Boolean {
        val afterItem = sleepTimer.afterItem
        val expired = sleepTimer.expire(ended)
        if (expired || (ended && sleepTimer.stopped)) player?.pause()
        if (expired) {
            stopCountdown()
            showOsd()
            stage.toast(if (afterItem) "睡眠定时：本集已播完，已停止播放" else "睡眠定时：时间到，已暂停播放")
        }
        return sleepTimer.stopped
    }

    override fun ended() {
        val o = source
        stopCountdown()
        tell(ReportKind.STOPPED, durationMs, false, ended = true)
        // Keep the player and last frame until autoplay is confirmed.
        if (checkSleep(ended = true)) return
        if (o == null || !isEpisode) return finish()
        opening = scope.launch {
            // The next episode may already be known from this server's own list.
            if (next?.follows(o.item) != true) quietly {
                withTimeoutOrNull(OTHERS_MS) {
                    neighbours(o)
                    if (o.sameItem(source) && next?.follows(o.item) != true) {
                        episodeBatch?.takeIf { it.failures.isNotEmpty() }?.let { neighbours(o, it, 3_000) }
                    }
                }
            }
            if (!o.sameItem(source) || progress != null || checkSleep(ended = true)) return@launch
            if (next?.follows(o.item) != true && episodeBatch?.failures?.isEmpty() != true) {
                goingOn = false
                episodes()
                stage.toast("部分分集暂不可用，请在选集中重试")
                return@launch
            }
            if (next == null) finish() else {
                goingOn = true
                goTo(1)
            }
        }
    }

    /** 自动帧率: the screen runs at the film's own rate, or a multiple of it, in the same resolution. */
    @Suppress("DEPRECATION")
    override fun frameRate(fps: Float) {
        if (!options.autoFrameRate) return
        val display = windowManager.defaultDisplay
        val mode = display.mode
        val same = display.supportedModes.filter { it.physicalWidth == mode.physicalWidth && it.physicalHeight == mode.physicalHeight }
        val best = same.firstOrNull { abs(it.refreshRate - fps) < 0.05f }
            ?: same.filter { m -> (m.refreshRate / fps).let { it > 1.5f && abs(it - it.roundToInt()) < 0.005f } }.minByOrNull { it.refreshRate } ?: return
        if (window.attributes.preferredDisplayModeId != best.modeId) window.attributes = window.attributes.apply { preferredDisplayModeId = best.modeId }
    }

    /** 设置 → 默认字幕, until the viewer picks one. */
    private fun pickSubtitle() {
        val one = player ?: return
        if (subtitleChosen) return
        if (options.subtitle != SubtitleDefault.OFF && playback?.offline == true && !playback?.subtitles.isNullOrEmpty()) {
            if (one.chooseOfflineSubtitles()) subtitleChosen = true
            return
        }
        when (val wanted = options.subtitle) {
            SubtitleDefault.AUTO -> return
            SubtitleDefault.OFF -> if (defaultSubtitle != "off") {
                defaultSubtitle = "off"
                one.select(C.TRACK_TYPE_TEXT, null)
            }
            else -> {
                val all = one.subtitles
                val at = SubtitlePick.pick(all.mapIndexed { i, t -> SubtitlePick.Track(i, t.format.label, t.format.language, t.external) }, wanted) ?: return
                val id = "${all.size}/$at"
                if (defaultSubtitle == id) return
                defaultSubtitle = id
                one.select(C.TRACK_TYPE_TEXT, all[at])
            }
        }
    }

    fun chooseSubtitle(track: PlayerTrack?) {
        subtitleChosen = true
        player?.select(C.TRACK_TYPE_TEXT, track)
    }

    fun addSubtitle(subtitle: EngineBrowser.Subtitle) {
        subtitleChosen = true
        player?.select(C.TRACK_TYPE_TEXT, player?.subtitles?.firstOrNull())
        player?.add(subtitle)
        if (!subtitle.url.startsWith("file:", ignoreCase = true)) {
            playback = playback?.let { it.copy(subtitles = it.subtitles + subtitle) }
        }
    }

    fun styleSubtitles() {
        val root = stage.root
        val amount = osd.covered
        // The video fills the display. Its controls only fill the area outside any display cutout.
        val inset = if (stage.touchPlayer && amount > 0f && root.height > 0)
            (root.paddingBottom + amount * (root.height - root.paddingTop - root.paddingBottom)) / root.height
        else amount
        player?.style(inset)
    }

    fun rate(value: Float) {
        rate = value
        player?.rate(value)
    }

    /** 解码方式: Media3 chooses its decoders when it starts, so the same stream opens again where it is. */
    fun decodeInHardware(on: Boolean) {
        options.hardwareDecoding = on
        val what = playback ?: return
        val old = player ?: return
        val at = positionMs
        val tracks = old.saveTracks(subtitleChosen)
        touch?.cancel()
        cancelPreview()
        screen.removeAllViews()
        old.release()
        run(what.copy(startMs = at), tracks = tracks)
        stage.toast(if (on) "已改为硬解" else "已改为软解（CPU 占用会变高，4K 片源可能卡顿）")
    }

    fun fit(mode: Int) {
        fit = mode
        player?.fit(mode)
        stage.toast("画面比例：" + FITS[mode])
    }

    // ---- four times a second ----

    private fun tick() {
        if (backgrounded) return
        val at = now
        val one = player
        ring.visibility = if (!broken && !stage.covered && (one == null || !ready || one.buffering)) View.VISIBLE else View.GONE
        if (osd.shown) osd.times(displayMs, durationMs, one?.bufferedMs ?: 0)
        if (at - slowAt >= 1_000) {
            slowAt = at
            if (one != null) {
                one.measure()
                val stalled = ready && one.buffering && !one.paused && preview.pending == null && playback?.offline == false
                if (stalled && !stalling) measuredLine?.let { line -> source?.let { browser.sampleLine(it.serverId, line, null) } }
                stalling = stalled
                if (osd.shown) osd.status(if (playback?.offline == true) "已下载" else PlayerRules.downloadStatus(one.speed.toDouble(), one.bufferedMs - one.positionMs))
            }
            osd.tick()
            if (info.visibility == View.VISIBLE) info.show(menus.facts())
            aheadOfNext()
        }
        checkSleep()
        if (ready && one?.exo?.isPlaying == true && at - reportedAt >= RECORD_MS) tell(ReportKind.PROGRESS, one.positionMs, one.paused)
        if (osd.shown && at >= osdUntil && ready && one?.paused == false && osd.panel == null && !stage.covered && !osd.hasFocus() && touch?.previewMs == null) hideOsd()
        if (touch?.previewMs == null) watchSegments()
    }

    fun showOsd() {
        osdUntil = now + OSD_MS
        if (osd.shown) return
        osd.show(true)
        osd.times(displayMs, durationMs, player?.bufferedMs ?: 0)
        afterOsd()
    }

    private fun hideOsd() {
        if (!osd.shown) return
        if (osd.hasFocus()) picture.requestFocus()
        osd.show(false)
        afterOsd()
    }

    private fun afterOsd() {
        styleSubtitles()
        placeSkip()
    }

    // ---- 片头 / 片尾 ----

    private fun watchSegments() {
        val session = segmentSession ?: return
        val one = player
        val what = playback
        if (one == null || what == null || !ready || one.durationMs <= 0 || progress == null) return showSkip(null)
        val length = one.durationMs
        if (!segmentsAsked && source != null) {
            segmentsAsked = true
            mergeSegments()
            scope.launch {
                val list = quietly { browser.segments(what, length) } ?: return@launch
                if (segmentSession !== session) return@launch
                found = list
                mergeSegments()
            }
        }
        // Media3 can expose the requested position while it is still buffering.
        if (one.buffering || preview.pending != null || countdown != null) return
        val confirmedNext = if (neighboursPending) null else source?.let { next?.follows(it.item) } == true
        val step = session.poll(one.positionMs, length, one.exo.isPlaying, now, confirmedNext)
        step.seekMs?.let { seekChecked(it) }
        val action = step.action
        if (action != null && action.automatic) {
            if (action.nextEpisode) {
                if (!sleepTimer.afterItem && !sleepTimer.stopped) {
                    session.activate(action, now)
                    startCountdown()
                }
            } else if (doSkip(action)) {
                stage.toast("已为您跳过${PlayerRules.segmentName(action.segment.kind)}，如需调整请到「设置 → 片头片尾」")
            }
            showSkip(null)
        } else showSkip(action)
    }

    private fun mergeSegments() {
        val length = player?.durationMs?.takeIf { it > 0 } ?: return
        segments = mark.over(found, length)
        segmentSession?.setSegments(segments)
        osd.marks(segments.flatMap { listOf(it.startMs, it.endMs) }.filter { it in 1 until length }.map { it.toFloat() / length })
    }

    /** What was just marked is not skipped in this viewing: the position is right on its edge. */
    fun saveMark(value: ManualMark, at: Long) {
        val o = source ?: return
        mark = value
        browser.saveMark(ServerItem(o.serverId, o.item), value)
        mergeSegments()
        segments.filter { it.provider == "manual" && at >= it.startMs - 1_000 && at < it.endMs }.forEach { segmentSession?.ignoreSegment(it) }
    }

    private fun doSkip(action: SkipAction): Boolean {
        if (!action.automatic) cancelPreview()
        segmentSession?.activate(action, now)
        showSkip(null)
        if (!action.nextEpisode) return seekChecked(action.segment.endMs)
        goTo(1)
        return true
    }

    private fun seekChecked(ms: Long): Boolean {
        val one = player ?: return false
        try {
            if (one.exo.isCurrentMediaItemSeekable) {
                one.seek(ms)
                danmaku.invalidate()
                return true
            }
        } catch (failure: Exception) {
            Log.i(TAG, "seek: ${failure.javaClass.simpleName}")
        }
        segmentSession?.seekFailed()
        return false
    }

    private fun showSkip(action: SkipAction?) {
        if (countdown != null) return
        if (action?.segment != skip?.segment || action?.nextEpisode != skip?.nextEpisode) {
            pill = action?.let {
                if (it.nextEpisode) SkipPill(this, "下一集", Icon.SKIP_NEXT) else SkipPill(this, "跳过" + PlayerRules.segmentName(it.segment.kind), Icon.FAST_FORWARD)
            }
            skipHost.removeAllViews()
            pill?.let { button ->
                if (touch != null) button.setOnClickListener { skip?.let(::doSkip) }
                skipHost.addView(button)
                Motion.popIn(button, rise = 24f)
            }
        }
        skip = action
        placeSkip()
    }

    private val skipShown get() = pill != null

    private fun placeSkip() {
        skipHost.visibility = if (skipShown) View.VISIBLE else View.GONE
        val at = skipHost.layoutParams as FrameLayout.LayoutParams
        if (touch != null) {
            // Keep jump actions away from subtitles even when the controls have faded.
            val top = if (osd.shown) TouchPlayerLayout.BUTTON + 24 else 12
            if (at.topMargin != top) skipHost.layoutParams = at.apply { topMargin = top }
            return
        }
        val bottom = if (!osd.shown) 110 else if (osd.panel == null) 250 else 420
        if (at.bottomMargin != bottom) skipHost.layoutParams = at.apply { bottomMargin = bottom }
    }

    /** 「下一集」 by itself after three seconds; OK goes at once, 返回 stays. */
    private fun startCountdown() {
        if (next == null || countdown != null) return
        skip = null
        val one = SkipPill(this, "下一集", Icon.SKIP_NEXT, COUNTDOWN)
        if (touch != null) one.setOnClickListener { stopCountdown(); goTo(1) }
        pill = one
        skipHost.removeAllViews()
        skipHost.addView(one)
        Motion.popIn(one, rise = 24f)
        countdown = scope.launch {
            for (left in COUNTDOWN downTo 1) {
                one.count(left)
                delay(1_000)
            }
            if (checkSleep() || sleepTimer.afterItem) return@launch stopCountdown()
            stopCountdown()
            goingOn = true
            goTo(1)
        }
        placeSkip()
    }

    private fun stopCountdown() {
        val running = countdown ?: return
        countdown = null
        running.cancel()
        pill = null
        skipHost.removeAllViews()
        placeSkip()
    }

    fun sleepAfterItem() {
        sleepTimer.afterThis()
        stopCountdown()
    }

    // ---- the series ----

    private fun seriesKey(o: PlayerSource, offline: Boolean) = Triple(o.accountScope, o.item.seriesId, offline)

    private fun episodeList(o: PlayerSource, retry: EpisodeBatch? = null, budgetMs: Long = SIDE_TIMEOUT_MS,
        manualRetry: Boolean = false): Deferred<EpisodeBatch> {
        val local = playback?.takeIf { it.offline && it.accountScope == o.accountScope && it.item?.id == o.item.id }
        val id = seriesKey(o, local != null)
        episodes?.takeIf { id == series && !it.isCancelled && (retry == null || !it.isCompleted) }?.let { return it }
        episodes?.cancel()
        series = id
        return scope.async {
            val seriesId = o.item.seriesId ?: throw FormException("服务器没有说这一集属于哪部剧")
            if (local == null) return@async browser.episodeQueue(o, retry, budgetMs, manualRetry)
            val remote = quietly { withTimeoutOrNull(3_000) { browser.playbackAccount(local)?.episodes(seriesId, null) } }
            browser.playbackAccount(local)
            val listed = remote?.takeIf { all -> all.any { it.id == o.item.id } }
                ?: withContext(Dispatchers.IO) { browser.store.downloadedEpisodes(o.serverId, o.accountScope, seriesId) }
            EpisodeBatch(episodeSlots(o, listed.map { EpisodeRef(o.serverId, o.accountScope, it) }, complete = listed === remote))
        }.also { episodes = it }
    }

    private suspend fun neighbours(o: PlayerSource, retry: EpisodeBatch? = null, budgetMs: Long = SIDE_TIMEOUT_MS) {
        val request = episodeList(o, retry, budgetMs)
        val all = request.await()
        if (!o.sameItem(source) || request !== episodes) return
        episodeBatch = all
        next = all.neighbour(o, 1)
        previous = all.neighbour(o, -1)
        showButtons()
    }

    private fun findNeighbours(o: PlayerSource) {
        scope.launch {
            try { quietly { neighbours(o) } }
            finally { if (o.sameItem(source)) neighboursPending = false }
        }
        // Like the stable app, this server's next episode is enough for credits skip and
        // autoplay; the full cross-library list may take every other server's timeout.
        if (playback?.offline != true) scope.launch {
            val own = quietly { withTimeoutOrNull(SIDE_TIMEOUT_MS) { browser.ownEpisodeSlots(o) } } ?: return@launch
            if (!o.sameItem(source) || !neighboursPending) return@launch
            val following = own.neighbour(o, 1)?.takeIf { it.follows(o.item) } ?: return@launch
            next = following
            previous = previous ?: own.neighbour(o, -1)
            neighboursPending = false
            showButtons()
        }
    }

    private fun showButtons() = osd.title(source?.let { PlayerRules.resolution(it.source).takeIf { r -> r != "未知" } ?: "资源" },
        isEpisode, next != null || episodeBatch?.failures?.isNotEmpty() == true)

    /** Selection, preloading and autoplay all use the same account-bound slot. */
    private suspend fun versionOf(o: PlayerSource, episode: EpisodeSlot): PlayerSource {
        val order = options.order
        val pinned = if (order == SourceOrder.SERVER) options.pinnedServer else null
        prepared?.takeIf { options.preload && episode.contains(it.source) && it.order == order && it.pinned == pinned &&
            !it.playback.offline && now - it.at < PREPARED_MS }?.let { return it.source }
        var error: Exception? = null
        val copies = episode.copies.sortedWith(compareBy({ it.server != pinned }, { it.server != o.serverId }))
        for (copy in copies) try {
            browser.localCopy(copy.server, copy.item.id, copy.scope)?.takeIf { copy.item.matchesEpisodeCopy(it.item) }
                ?.let { return browser.downloadedSource(it) }
            browser.requireOwner(copy.server, copy.scope, browser.on(copy.server))
            val all = browser.ranked(browser.sourcesOf(copy.server, copy.item), copy.server)
            browser.requireOwner(copy.server, copy.scope)
            PlayerRules.episodeVersion(all, o.source, order)?.let { return it }
        } catch (cancelled: CancellationException) {
            throw cancelled
        } catch (failure: Exception) {
            error = failure
        }
        throw error ?: FormException("服务器上没有这一集的文件")
    }

    fun goTo(step: Int) {
        val o = source ?: return
        val episode = if (step > 0) next else previous
        if (episode == null) {
            if (isEpisode && !neighboursPending && episodeBatch?.failures?.isEmpty() != true) {
                episodes()
                stage.toast("分集列表未加载完整，请重试")
                return
            }
            if (isEpisode) stage.toast(if (neighboursPending) "正在获取分集…" else if (step > 0) "已经是最后一集" else "已经是第一集")
            return
        }
        if (step <= 0 || episode.follows(o.item)) return play(episode)
        stopCountdown()
        goingOn = false
        val target = PlayerRules.episodeCode(episode.item) ?: episode.item.name
        val reason = if (episode.ambiguous) "分集信息不一致" else "缺少连续的集号"
        stage.dialog("确认跳集", "$reason，是否跳到 $target？", 660) { close ->
            val stay = PillButton(context, "留在本集") { close() }
            val jump = PillButton(context, "播放 $target", Icon.PLAY_ARROW) { close(); if (o.sameItem(source)) play(episode) }
            with(stage) { this@dialog.addView(this@dialog.buttons(stay, jump)) }
            stay
        }
    }

    private fun play(episode: EpisodeSlot) {
        val o = source ?: return
        stopCountdown()
        val on = goingOn
        goingOn = false
        opening?.cancel()
        val old = player
        osd.panel(null)
        opening = scope.launch {
            try {
                val version = versionOf(o, episode)
                val resolved = browser.playback(version, prepared = prepared?.takeIf {
                    options.preload && it.source.sameVersion(version) && now - it.at < PREPARED_MS
                }?.playback)
                if (player !== old || !o.sameItem(source)) return@launch
                // A1 → B2 → A3 uses one confirmed queue, even if B cannot look up A by its translated title.
                if (playback?.offline == false && !resolved.offline && episode.contains(version)) series = seriesKey(version, false)
                goingOn = on
                open(version, null, resolvedEpisode = resolved)
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                if (player !== old || !o.sameItem(source)) return@launch
                AppLog.write("operation=episode_open outcome=failed errorCode=${failure.javaClass.simpleName}")
                val message = EngineBrowser.describe(failure)
                if (on || old == null) fail(message, "${PlayerRules.episodeShort(episode.item, o.item)}打不开") { play(episode) }
                else stage.toast(message)
            }
        }
    }

    /** The next episode's beginning is read at 85 %, and its address asked for shortly before this one ends. */
    private fun aheadOfNext() {
        val o = source ?: return
        val episode = next?.takeIf { it.follows(o.item) } ?: return
        if (!options.preload) {
            preparing?.cancel()
            preparing = null
            prepared = null
            return
        }
        val length = player?.durationMs?.takeIf { it > 0 } ?: return
        val credits = segments.firstOrNull { it.kind == uniffi.viora_engine.SegmentType.CREDITS }?.startMs ?: length
        val at = positionMs
        if (preloaded !== episode && (at >= length * 0.85 || at >= credits - 60_000)) {
            preloaded = episode
            scope.launch { quietly { versionOf(o, episode).let { browser.preload(applicationContext, it, browser.resumePosition(it)) } } }
        }
        val readyNext = prepared?.let { episode.contains(it.source) && now - it.at < PREPARED_MS } == true
        if (at >= credits - 30_000 && !readyNext && preparing?.isActive != true) {
            preparing = scope.launch {
                quietly {
                    val order = options.order
                    val pinned = if (order == SourceOrder.SERVER) options.pinnedServer else null
                    val version = versionOf(o, episode)
                    if (options.preload) prepared = Prepared(version, browser.playback(version, null), now, order, pinned)
                }
                // Not again at once when the server refuses.
                delay(20_000)
            }
        }
    }

    private var preparing: Job? = null

    /** Three episodes went by themselves: stop, and ask. */
    private fun askStillWatching() {
        if (streak < STREAK || !options.askStillWatching) return
        val many = streak
        streak = 0
        player?.pause()
        stage.dialog("还在观看吗？", "已经连续自动播放了 $many 集", 640) { close ->
            val yes = PillButton(context, "继续观看", Icon.PLAY_ARROW) { close(); player?.play() }
            with(stage) { this@dialog.addView(this@dialog.buttons(PillButton(context, "退出播放") { finish() }, yes)) }
            yes
        }
    }

    // ---- 播放资源 / 选集 ----

    private fun panel(view: PlayPanel, height: Int) {
        stage.closeAll()
        showOsd()
        picture.requestFocus()
        view.wantsFocus = { picture.isFocused && osd.panel === view }
        osd.panel(view, if (touch == null) height else height + 40)
        afterOsd()
    }

    internal fun closePanel() {
        if (osd.panel == null) return
        picture.requestFocus()
        osd.panel(null)
        showOsd()
        afterOsd()
    }

    override fun sources() {
        val o = source ?: return
        val server = browser.record(o.serverId)?.takeIf { playback?.offline != true && it.lines.size > 1 }
        val current = route ?: server?.let(::bestLine)?.id
        val label = server?.lines?.firstOrNull { it.id == current }?.name
        panel(SourcesPanel(this, o, scope, browser, label, {
            if (server == null) return@SourcesPanel
            closePanel()
            stage.choose("切换播放线路", server.lines.map { line ->
                line.id to (line.name + (line.latencyMs?.let { " · ${it}ms" } ?: " · 未测速"))
            }, current, "仅切换本次播放的线路，保留当前文件和默认线路。") { id ->
                if (id != current && source === o) switchTo(o, o, id, true)
            }
        }) { other ->
            closePanel()
            if (other.sameVersion(o) || source !== o) return@SourcesPanel
            val runtime = player?.durationMs?.takeIf { it > 0 } ?: o.resumeRuntimeMs
            val at = positionMs
            val length = other.resumeRuntimeMs?.takeIf { it > 0 }
            // A version picked by hand keeps the current time even when its length differs;
            // only a time at or near its end has nowhere to go.
            val fits = at == 0L || at > 0 && (length == null || at < length - 30_000)
            if (compatibleResume(at, runtime, other.resumeRuntimeMs)) switchTo(o, other, null, true)
            else if (fits) switchTo(o, other, null, true, lengthDiffers = true)
            else stage.dialog("版本时长不同", "当前进度超出此版本时长，是否从头播放？", 660) { close ->
                val stay = PillButton(context, "取消") { close() }
                val start = PillButton(context, "从头播放", Icon.PLAY_ARROW) { close(); switchTo(o, other, null, false) }
                with(stage) { this@dialog.addView(this@dialog.buttons(stay, start)) }
                stay
            }
        }, 270)
    }

    /** Keep decoding the old stream until the selected file and route are both usable. */
    private fun switchTo(o: PlayerSource, other: PlayerSource, line: String?, resume: Boolean, lengthDiffers: Boolean = false) {
        if (source !== o) return
        val old = player ?: return
        opening?.cancel()
        stopCountdown()
        stage.toast(when {
            line != null -> "正在连接所选线路…"
            lengthDiffers -> "版本时长不同，将接着当前进度播放，可能略有偏差…"
            else -> "正在获取所选版本…"
        })
        opening = scope.launch {
            try {
                val selected = if (line != null) browser.playbackOnLine(other, line, positionMs)
                    else browser.playback(other, if (resume) positionMs else 0L)
                if (source !== o || old !== player) return@launch
                val at = positionMs
                val tracks = old.saveTracks(subtitleChosen)
                rollback = Previous(o, at, route, manualVersion == o.version, tracks)
                if (line == null) manualVersion = other.version
                tried.clear()
                refreshed.clear()
                attemptedRoutes.clear()
                open(other, if (resume) at else 0L, same = true, resolvedEpisode = selected, lineId = line,
                    restore = tracks.takeIf { other.sameVersion(o) })
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                if (source === o && old === player) stage.toast("保留原播放，${EngineBrowser.describe(failure)}")
            }
        }
    }

    override fun episodes() {
        val o = source ?: return
        panel(EpisodesPanel(this, o, scope, episodeList(o), images, { e -> still(e.server, e.item) }, { partial ->
            if (o.sameItem(source)) {
                episodeList(o, partial, manualRetry = true)
                scope.launch { quietly { neighbours(o) } }
                episodes()
            }
        }) { episode ->
            closePanel()
            if (!episode.contains(o) && o.sameItem(source)) play(episode)
        }, 310)
    }

    private fun still(server: String, e: MediaItem) = Pic("$server|${e.id}|${e.primaryImageTag}|still") { browser.picture(ServerItem(server, e), 320) }

    // ---- 弹幕 ----

    val danmakuOn get() = danmakuWanted && danmakuTrack != null
    val canLoadSavedComments get() = danmakuTrack == null && playback?.downloadedCommentsAt != null
    val danmakuStatus: String
        get() = when {
            danmakuLoading -> danmakuMessage ?: "加载中…"
            danmakuTrack != null -> "${if (danmakuOn) "开" else "关"} · ${danmakuTrack!!.comments.size} 条" +
                (danmakuMessage?.let { " · $it" } ?: "")
            canLoadSavedComments -> "离线弹幕 · 关"
            browser.danmakuConfig() == null -> "未配置服务器"
            else -> danmakuMessage ?: "未加载"
        }

    fun loadDanmaku(announce: Boolean, remember: ((Long) -> Unit)? = null, load: suspend () -> Pair<DanmakuReport, Long>?) {
        val o = source ?: return
        if (browser.danmakuConfig() == null && playback?.downloadedCommentsAt == null) return showDanmaku()
        danmakuJob?.cancel()
        danmakuLoading = true
        danmakuRetry = emptyList()
        danmakuMessage = if (remember == null) "正在匹配弹幕…" else "正在下载弹幕…"
        lateinit var mine: Job
        mine = scope.launch(start = CoroutineStart.LAZY) {
            fun current() = isActive && danmakuJob === mine && o.sameItem(source)
            try {
                val result = load()
                if (!current()) return@launch
                val sources = result?.first?.sources.orEmpty()
                danmakuRetry = sources.filter { it.retryable }.map { it.key }
                val failed = sources.count { it.outcome == DanmakuOutcome.FAILED }
                val track = result?.first?.track
                val partial = if (failed > 0) "有 $failed 个弹幕源失败" else null
                if (result == null || track == null || track.comments.isEmpty()) {
                    val message = if (failed > 0 && failed == sources.size) {
                        if (sources.any { it.errorCode == "AuthRejected" }) "弹幕源验证失败，请检查设置" else "弹幕源全部加载失败"
                    } else {
                        val why = when {
                            track == null -> "未匹配到弹幕"
                            track.rawCount == 0 -> "弹幕内容为空"
                            else -> "已过滤全部 ${track.filteredCount} 条弹幕"
                        }
                        if (partial == null) why else "$why · $partial"
                    }
                    danmakuMessage = message
                    if (announce) stage.toast(message)
                    return@launch
                }
                val shiftMs = result.second
                danmakuMessage = partial
                danmakuTrack = track
                danmaku.shiftMs = shiftMs
                danmaku.comments = track.comments
                if (announce) danmakuWanted = true
                try {
                    remember?.invoke(shiftMs)
                    if (announce) stage.toast("已加载弹幕：${track.comments.size} 条")
                } catch (failure: uniffi.viora_engine.EngineException) {
                    stage.toast("弹幕已加载，未能保存本季偏好")
                }
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                if (!current()) return@launch
                danmakuMessage = if (remember == null) "弹幕加载失败" else "弹幕下载失败"
                if (announce) stage.toast("$danmakuMessage：${EngineBrowser.describe(failure)}")
            } finally {
                if (danmakuJob === mine) {
                    danmakuJob = null
                    danmakuLoading = false
                    showDanmaku()
                }
            }
        }
        danmakuJob = mine
        mine.start()
    }

    fun showDanmaku(on: Boolean = danmakuWanted) {
        danmakuWanted = on
        danmaku.visibility = if (on) View.VISIBLE else View.GONE
        danmaku.running = danmakuOn && player?.exo?.isPlaying == true
        osd.danmaku.danmaku(danmakuOn)
    }

    fun applyDanmakuStyle() {
        val o = options
        danmaku.area = o.danmakuArea.toFloat()
        danmaku.fontSize = o.danmakuFont.toFloat()
        danmaku.alpha = o.danmakuOpacity.toFloat()
        danmaku.crossingMs = (o.danmakuSpeed * 1000).toLong()
        danmaku.showFixed = o.danmakuFixed
        danmaku.invalidate()
    }

    override fun danmakuToggle() {
        if (canLoadSavedComments && !danmakuLoading) {
            val what = playback ?: return
            return loadDanmaku(announce = true) { browser.danmaku(what, manual = true) }
        }
        if (danmakuTrack == null) return danmakuMenu(osd.danmaku)
        showDanmaku(!danmakuWanted)
        stage.toast(if (danmakuOn) "弹幕：开" else "弹幕：关")
    }

    override fun danmakuMenu(from: View) = menus.danmaku(from)
    override fun audioMenu(from: View) = menus.audio(from)
    override fun subtitleMenu(from: View) = menus.subtitle(from)
    override fun moreMenu(from: View?) = menus.more(from)
    override fun rateMenu(from: View) = menus.rate(from)
    override fun next() = goTo(1)

    fun toggleInfo() {
        val on = info.visibility != View.VISIBLE
        if (on) info.show(menus.facts())
        info.visibility = if (on) View.VISIBLE else View.GONE
    }

    // ---- keys ----

    override fun playPause() {
        val one = player ?: return
        if (one.paused) {
            one.play()
            showOsd()
        } else one.pause()
    }

    internal fun cancelPreview() {
        commit?.cancel()
        commit = null
        preview.take()
        glass.visibility = View.GONE
    }

    fun seekTo(ms: Long) {
        cancelPreview()
        segmentSession?.manualSeek()
        player?.seek(ms.coerceIn(0, durationMs.coerceAtLeast(0)))
        danmaku.invalidate()
    }

    internal fun touchTap() {
        when {
            osd.panel != null -> closePanel()
            osd.shown -> hideOsd()
            else -> showOsd()
        }
    }

    override fun backButton() {
        if (osd.panel != null) closePanel() else finish()
    }

    internal fun touchStep(side: Int) {
        if (!ready || durationMs <= 0L || player?.exo?.isCurrentMediaItemSeekable != true) {
            return stage.toast("当前片源暂不支持跳转")
        }
        preview.step(positionMs, durationMs, side, false, now)?.let(::seekTo)
        showOsd()
        touch?.jumped(side, options.seekSeconds)
    }

    /** Updating a preview never moves the player or changes its bookmark. */
    internal fun drawPreview(to: Long) {
        glassText.text = "${PlayerRules.clock(to)} / ${PlayerRules.clock(durationMs)}"
        // A finger can move at 120 Hz. Avoid restarting a sheet fetch or bitmap decode for every event.
        val time = now
        if (touch == null || glass.visibility != View.VISIBLE || time - thumbnailAt >= 120L) {
            thumb.show(to)
            thumbnailAt = time
        }
        glass.visibility = View.VISIBLE
        showOsd()
        osd.times(to, durationMs, player?.bufferedMs ?: 0)
    }

    /** Remote keys commit after a quiet period. A touch drag commits only on release. */
    private fun showPreview(to: Long) {
        drawPreview(to)
        commit?.cancel()
        commit = scope.launch {
            delay(TvSeekPreview.DEBOUNCE_MS)
            preview.take()?.let(::seekTo)
        }
    }

    private fun seekKey(event: KeyEvent, way: Int) {
        if (!ready || durationMs <= 0) return
        preview.step(positionMs, durationMs, way, event.repeatCount != 0, event.eventTime)?.let(::showPreview)
    }

    private fun goBack() {
        when {
            touch?.cancel() == true -> Unit
            stage.back() -> Unit
            countdown != null -> stopCountdown()
            preview.pending != null -> cancelPreview()
            osd.shown && (osd.panel != null || ready && (touch == null || player?.paused == false)) -> {
                picture.requestFocus()
                osd.panel(null)
                hideOsd()
            }
            info.visibility == View.VISIBLE -> info.visibility = View.GONE
            else -> finish()
        }
    }

    override fun dispatchTouchEvent(event: MotionEvent): Boolean {
        if (touch != null) {
            osdUntil = now + OSD_MS
            streak = 0
            if (event.actionMasked == MotionEvent.ACTION_POINTER_DOWN) {
                // Cancel a pressed button as well as any gesture beneath it.
                touch?.cancel()
                val cancel = MotionEvent.obtain(event).apply { action = MotionEvent.ACTION_CANCEL }
                super.dispatchTouchEvent(cancel)
                cancel.recycle()
                return true
            }
        }
        return super.dispatchTouchEvent(event)
    }

    override fun dispatchKeyEvent(event: KeyEvent): Boolean {
        streak = 0
        val down = event.action == KeyEvent.ACTION_DOWN
        val code = event.keyCode
        if (code == KeyEvent.KEYCODE_BUTTON_B || code == KeyEvent.KEYCODE_ESCAPE ||
            (code == KeyEvent.KEYCODE_DEL && currentFocus !is android.widget.EditText)) {
            if (down && event.repeatCount == 0) goBack()
            return true
        }
        if (code == KeyEvent.KEYCODE_BUTTON_A && (stage.covered || osd.hasFocus())) {
            return super.dispatchKeyEvent(KeyEvent(event.downTime, event.eventTime, event.action, KeyEvent.KEYCODE_DPAD_CENTER,
                event.repeatCount, event.metaState, event.deviceId, event.scanCode, event.flags, event.source))
        }
        if (event.action == KeyEvent.ACTION_UP) when (code) {
            KeyEvent.KEYCODE_DPAD_LEFT, KeyEvent.KEYCODE_MEDIA_REWIND, KeyEvent.KEYCODE_J -> preview.release(-1)
            KeyEvent.KEYCODE_DPAD_RIGHT, KeyEvent.KEYCODE_MEDIA_FAST_FORWARD, KeyEvent.KEYCODE_L -> preview.release(1)
        }
        // A menu, a dialog or a form has the keys; only the player's own buttons go past it.
        if (stage.covered) return (code in MEDIA && currentFocus !is android.widget.EditText && media(event, down)) || super.dispatchKeyEvent(event)
        if (media(event, down)) return true
        if (osd.hasFocus()) {
            if (down) osdUntil = now + OSD_MS
            if (code == KeyEvent.KEYCODE_MENU || code == KeyEvent.KEYCODE_BUTTON_X) {
                if (!down) moreMenu(currentFocus)
                return true
            }
            return super.dispatchKeyEvent(event)
        }
        if (picture(event, down)) return true
        return super.dispatchKeyEvent(event)
    }

    /** Buttons that mean the same wherever the focus is. */
    private fun media(event: KeyEvent, down: Boolean): Boolean {
        val first = down && event.repeatCount == 0
        when (event.keyCode) {
            KeyEvent.KEYCODE_MEDIA_PLAY_PAUSE, KeyEvent.KEYCODE_SPACE, KeyEvent.KEYCODE_K -> if (first) playPause()
            KeyEvent.KEYCODE_MEDIA_PLAY -> if (first) player?.play()
            KeyEvent.KEYCODE_MEDIA_PAUSE -> if (first) player?.pause()
            KeyEvent.KEYCODE_MEDIA_STOP -> if (first) finish()
            KeyEvent.KEYCODE_MEDIA_REWIND, KeyEvent.KEYCODE_J -> if (down) seekKey(event, -1)
            KeyEvent.KEYCODE_MEDIA_FAST_FORWARD, KeyEvent.KEYCODE_L -> if (down) seekKey(event, 1)
            KeyEvent.KEYCODE_MEDIA_NEXT, KeyEvent.KEYCODE_CHANNEL_UP, KeyEvent.KEYCODE_N -> if (first) goTo(1)
            KeyEvent.KEYCODE_MEDIA_PREVIOUS, KeyEvent.KEYCODE_CHANNEL_DOWN -> if (first) goTo(-1)
            KeyEvent.KEYCODE_INFO, KeyEvent.KEYCODE_I -> if (first) toggleInfo()
            KeyEvent.KEYCODE_MEDIA_AUDIO_TRACK, KeyEvent.KEYCODE_A -> if (first) menus.cycleAudio()
            KeyEvent.KEYCODE_CAPTIONS, KeyEvent.KEYCODE_C -> if (first) menus.cycleSubtitle()
            else -> return false
        }
        return true
    }

    /** The remote while the picture has the focus. */
    private fun picture(event: KeyEvent, down: Boolean): Boolean {
        val first = down && event.repeatCount == 0
        val panel = osd.panel as? PlayPanel
        when (event.keyCode) {
            KeyEvent.KEYCODE_DPAD_UP -> if (down) {
                showOsd()
                osd.danmaku.requestFocus()
            }
            KeyEvent.KEYCODE_DPAD_DOWN -> if (down) {
                showOsd()
                if (panel == null || !panel.focusCards()) osd.play.requestFocus()
            }
            KeyEvent.KEYCODE_DPAD_LEFT -> if (down && panel == null) seekKey(event, -1)
            KeyEvent.KEYCODE_DPAD_RIGHT -> if (down && panel == null) seekKey(event, 1)
            KeyEvent.KEYCODE_DPAD_CENTER, KeyEvent.KEYCODE_ENTER, KeyEvent.KEYCODE_NUMPAD_ENTER, KeyEvent.KEYCODE_BUTTON_A -> if (first) {
                val offered = skip
                when {
                    // The TV panel owns OK even while its cards are still loading or empty.
                    panel != null && touch == null -> panel.focusCards()
                    countdown != null -> { stopCountdown(); goTo(1) }
                    offered != null && skipShown -> doSkip(offered)
                    panel != null -> panel.focusCards()
                    else -> playPause()
                }
            }
            KeyEvent.KEYCODE_MENU, KeyEvent.KEYCODE_BUTTON_X -> if (!down) moreMenu(null)
            in KeyEvent.KEYCODE_1..KeyEvent.KEYCODE_9 -> if (first && ready) preview.tenth(event.keyCode - KeyEvent.KEYCODE_0, durationMs)?.let(::showPreview)
            in KeyEvent.KEYCODE_NUMPAD_1..KeyEvent.KEYCODE_NUMPAD_9 -> if (first && ready) preview.tenth(event.keyCode - KeyEvent.KEYCODE_NUMPAD_0, durationMs)?.let(::showPreview)
            else -> return false
        }
        return true
    }

    // ---- coming and going ----

    override fun onStart() {
        super.onStart()
        backgrounded = false
    }

    override fun onConfigurationChanged(newConfig: Configuration) {
        touch?.cancel()
        super.onConfigurationChanged(newConfig)
        if (touch != null) osd.post { styleSubtitles() }
    }

    override fun onPause() {
        touch?.cancel()
        super.onPause()
    }

    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        if (!hasFocus) touch?.cancel()
    }

    override fun onSaveInstanceState(outState: Bundle) {
        super.onSaveInstanceState(outState)
        if (progress != null) source?.let { current ->
            outState.putBundle(RESUME, Bundle().apply {
                putString(SERVER, current.serverId)
                putString(OWNER, current.accountScope)
                putString(ITEM, current.item.id)
                putString(SOURCE, current.source.id)
                putBoolean(MANUAL, manualVersion == current.version)
            })
        }
    }

    override fun onStop() {
        super.onStop()
        backgrounded = true
        if (isFinishing) return
        cancelPreview()
        stopCountdown()
        player?.pause()
        tell(ReportKind.PROGRESS, positionMs, true)
    }

    override fun finish() {
        sleepTimer.clear()
        stopCountdown()
        // The page that opened this one reads the new position when it shows again.
        stopPlayer()
        super.finish()
    }

    override fun onDestroy() {
        uniffi.viora_engine.releaseIndexSync()
        sleepTimer.clear()
        segmentSession?.close()
        segmentSession = null
        stopPlayer()
        dropExtras()
        window.attributes = window.attributes.apply { preferredDisplayModeId = startMode }
        scope.cancel()
        holdDownloads(false)
        if (isFinishing && options.clearCacheOnExit) applicationContext.let { app -> browser.work.launch { PlayCache.clear(app) } }
        super.onDestroy()
    }

    companion object {
        val FITS = listOf("适应", "填满", "拉伸")
        private const val TAG = "VioraEngine"
        private const val SERVER = "server"
        private const val OWNER = "owner"
        private const val ITEM = "item"
        private const val SOURCE = "source"
        private const val MANUAL = "manualVersion"
        private const val START = "start"
        private const val RESUME = "resume"
        private const val DOWNLOAD = "download"
        private const val TV_SESSION = "tvSession"
        /** Debug only: saves a picture of the controls under this name. */
        const val SHOT = "shot"
        private const val OSD_MS = 5_000L
        private const val RECORD_MS = 2_500L
        private const val OTHERS_MS = 15_000L
        private const val PREPARED_MS = 180_000L
        private const val COUNTDOWN = 3
        private const val STREAK = 3
        private val MEDIA = setOf(KeyEvent.KEYCODE_MEDIA_PLAY_PAUSE, KeyEvent.KEYCODE_MEDIA_PLAY, KeyEvent.KEYCODE_MEDIA_PAUSE, KeyEvent.KEYCODE_MEDIA_STOP)

        /** The version as the detail page knows it; too big for an intent. */
        private var handover: PlayerSource? = null

        // A mode change in TV settings takes effect at the next launch, including after player recreation.
        private fun playerIntent(context: Context) = Intent(context, EnginePlayerActivity::class.java)
            .putExtra(TV_SESSION, context is EngineTvActivity)

        /** Null starts at the latest confirmed local or remote position. */
        fun intent(context: Context, o: PlayerSource, startMs: Long?, manual: Boolean = false) = playerIntent(context)
            .putExtra(MANUAL, manual)
            .putExtra(SERVER, o.serverId).putExtra(OWNER, o.accountScope).putExtra(ITEM, o.item.id).putExtra(SOURCE, o.source.id)
            .apply { if (startMs != null) putExtra(START, startMs) }.also { handover = o }

        fun offline(context: Context, entry: DownloadEntry) = playerIntent(context).putExtra(DOWNLOAD, entry.id)
    }
}
