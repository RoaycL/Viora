package com.viora.nativeplayer.tv

import android.app.Activity
import android.app.ActivityManager
import android.content.Context
import android.content.res.Configuration
import android.graphics.Color
import android.graphics.ColorMatrix
import android.graphics.ColorMatrixColorFilter
import android.graphics.Paint
import android.net.Uri
import android.view.View
import android.view.ViewGroup
import android.widget.FrameLayout
import androidx.annotation.OptIn
import androidx.media3.common.C
import androidx.media3.common.Format
import androidx.media3.common.MediaItem
import androidx.media3.common.MimeTypes
import androidx.media3.common.PlaybackException
import androidx.media3.common.PlaybackParameters
import androidx.media3.common.Player
import androidx.media3.common.TrackSelectionOverride
import androidx.media3.common.Tracks
import androidx.media3.common.text.Cue
import androidx.media3.common.text.CueGroup
import androidx.media3.common.util.UnstableApi
import androidx.media3.datasource.DataSource
import androidx.media3.datasource.DataSpec
import androidx.media3.datasource.DefaultDataSource
import androidx.media3.datasource.HttpDataSource
import androidx.media3.datasource.TransferListener
import androidx.media3.exoplayer.DecoderReuseEvaluation
import androidx.media3.exoplayer.DefaultLoadControl
import androidx.media3.exoplayer.LoadControl
import androidx.media3.exoplayer.ExoPlayer
import androidx.media3.exoplayer.analytics.AnalyticsListener
import androidx.media3.exoplayer.audio.AudioSink
import androidx.media3.exoplayer.mediacodec.MediaCodecSelector
import androidx.media3.exoplayer.source.DefaultMediaSourceFactory
import androidx.media3.exoplayer.text.TextOutput
import androidx.media3.exoplayer.upstream.DefaultAllocator
import androidx.media3.exoplayer.trackselection.DefaultTrackSelector
import androidx.media3.extractor.DefaultExtractorsFactory
import androidx.media3.ui.AspectRatioFrameLayout
import androidx.media3.ui.CaptionStyleCompat
import androidx.media3.ui.PlayerView
import androidx.media3.ui.SubtitleView
import io.github.peerless2012.ass.media.AssHandler
import io.github.peerless2012.ass.media.AssHandlerConfig
import io.github.peerless2012.ass.media.kt.withAssMkvSupport
import io.github.peerless2012.ass.media.kt.withAssSupport
import io.github.peerless2012.ass.media.parser.AssSubtitleParserFactory
import io.github.peerless2012.ass.media.type.AssRenderType
import io.github.peerless2012.ass.media.widget.AssSubtitleView
import java.util.concurrent.atomic.AtomicLong
import kotlin.math.abs
import kotlin.math.roundToInt

/** One sound or subtitle track of what plays. */
internal class PlayerTrack(val group: Tracks.Group, val index: Int, val label: String, val external: Boolean) {
    val format: Format get() = group.getTrackFormat(index)
    val selected get() = group.isTrackSelected(index)
    val supported get() = group.isTrackSupported(index)
}

/**
 * One title on Media3, the way the stable app drives it (android/.../exo/ExoController.kt), with
 * libass for ASS / SSA subtitles. A new instance plays the next title. It knows no servers.
 */
@OptIn(UnstableApi::class)
internal class TvPlayer(private val activity: Activity, private val options: PlaybackOptions, private val key: String?, private val events: Events) {
    interface Events {
        fun ready()
        fun changed()
        fun seeked(positionMs: Long)
        fun tracks()
        fun ended()
        fun frameRate(fps: Float)
        /** [decoding]: the file arrives, but this TV can't play it. */
        fun failed(message: String, decoding: Boolean, http: Int? = null, transport: Boolean = false)
    }

    /** The picture with its subtitles; fills its parent. */
    val view = PlayerView(activity).apply {
        useController = false
        isFocusable = false
        descendantFocusability = ViewGroup.FOCUS_BLOCK_DESCENDANTS
        setShutterBackgroundColor(Color.BLACK)
        setKeepContentOnPlayerReset(true)
    }
    /** Holds the subtitles and has the picture's own size. */
    private val picture = view.subtitleView!!.parent as ViewGroup
    private val touch = (activity as? EnginePlayerActivity)?.stage?.touchPlayer == true
    private var words: SubtitleView? = null
    private var cues: List<Cue> = emptyList()
    private val ass = AssHandler(AssRenderType.OVERLAY_OPEN_GL, AssHandlerConfig())
    private val assView = AssSubtitleView(activity, ass)
    private var styled = false
    /** 第二字幕: under the first one and smaller. */
    private var lowWords: SubtitleView? = null
    private var lowCues: List<Cue> = emptyList()
    private val renderers = TvRenderers(activity, object : TextOutput {
        override fun onCues(cueGroup: CueGroup) {
            lowCues = cueGroup.cues
            stack()
        }
    }) { view.post { baseLayer = true } }
    private val selector = DefaultTrackSelector(activity)
    private val both = TwoSubtitles(selector)
    private val received = AtomicLong()
    private var speedAt = System.nanoTime()
    private var speedFrom = 0L
    private var item: MediaItem? = null
    private var wanted: String? = null
    private var sidecars = emptyList<EngineBrowser.Subtitle>()
    private var reported = false
    private var over = false
    private var isReady = false
    private lateinit var source: DataSource.Factory
    private val listener = Listener()
    private val watch = Watch()
    val exo: ExoPlayer

    var speed = 0L
        private set
    var dropped = 0
        private set
    var decoder: String? = null
        private set
    private var audioDecoder: String? = null
    var audioOutput: String? = null
        private set
    private var baseLayer = false

    val positionMs get() = exo.currentPosition.coerceAtLeast(0)
    val durationMs get() = exo.duration.takeIf { it != C.TIME_UNSET && it > 0 } ?: 0L
    val bufferedMs get() = exo.bufferedPosition
    val buffering get() = exo.playbackState == Player.STATE_BUFFERING || exo.playbackState == Player.STATE_IDLE && !reported
    val paused get() = !exo.playWhenReady
    val rate get() = exo.playbackParameters.speed

    init {
        view.subtitleView?.visibility = View.GONE
        picture.addView(assView, FILL, FILL)
        if (touch) picture.addOnLayoutChangeListener { _, _, _, _, _, _, _, _, _ -> dodge() }
        selector.parameters = selector.buildUponParameters()
            .setPreferredAudioLanguages("zh", "chi", "zho", "cmn", "yue")
            .setPreferredTextLanguages("zh", "chi", "zho", "chs", "cht")
            .setSelectUndeterminedTextLanguage(true)
            .setTunnelingEnabled(options.tunneling)
            .build()
        val parser = AssSubtitleParserFactory(ass)
        val sources = DefaultMediaSourceFactory(DataSource.Factory { source.createDataSource() }, DefaultExtractorsFactory().withAssMkvSupport(parser, ass))
            .setSubtitleParserFactory(parser)
        if (!options.hardwareDecoding) renderers.setMediaCodecSelector(MediaCodecSelector.PREFER_SOFTWARE)
        exo = ExoPlayer.Builder(activity)
            .setMediaSourceFactory(sources)
            .setRenderersFactory(renderers.withAssSupport(ass))
            .setTrackSelector(both)
            .setLoadControl(buffer())
            .build()
        ass.init(exo)
        // 自动帧率 switches the display itself; Media3's own request would fight it.
        exo.videoChangeFrameRateStrategy = if (options.autoFrameRate) C.VIDEO_CHANGE_FRAME_RATE_STRATEGY_OFF else C.VIDEO_CHANGE_FRAME_RATE_STRATEGY_ONLY_IF_SEAMLESS
        exo.addListener(listener)
        exo.addAnalyticsListener(watch)
        view.player = exo
        renderers.audioDelayUs = options.audioDelayMs * 1000L
    }

    /** What may be read ahead lives in the Java heap: at most a quarter of it, and less on a small box. */
    private fun buffer(): LoadControl {
        val manager = activity.getSystemService(Context.ACTIVITY_SERVICE) as ActivityManager
        val memory = ActivityManager.MemoryInfo().also(manager::getMemoryInfo)
        val small = manager.isLowRamDevice || memory.totalMem in 1..(2560L shl 20)
        val bytes = (options.bufferMb.toLong() shl 20).coerceAtMost(Runtime.getRuntime().maxMemory() / 4)
            .let { if (small) it.coerceAtMost(96L shl 20) else it }.coerceIn(32L shl 20, Int.MAX_VALUE.toLong())
        return Buffer(bytes.toInt())
    }

    /**
     * 15 s to 10 min ahead within [bytes]. A subtitle turned on while playing has nothing buffered yet; with the
     * memory full of film it would wait for seconds until some is used up, so a second ahead is always allowed.
     */
    private class Buffer(bytes: Int) : DefaultLoadControl(
        DefaultAllocator(true, C.DEFAULT_BUFFER_SEGMENT_SIZE), 15_000, 15_000, 600_000, 600_000, 1_000, 1_000, 2_500, 2_500,
        bytes, false, false, 0, false,
    ) {
        override fun shouldContinueLoading(parameters: LoadControl.Parameters) = super.shouldContinueLoading(parameters) || parameters.bufferedDurationUs < 1_000_000
    }

    /** Values only. Reopening a route must not retain the old player, URI or its data source. */
    class SavedTracks(
        val selector: DefaultTrackSelector.Parameters, val second: TwoSubtitles.Second?,
        val sidecars: List<EngineBrowser.Subtitle>, val wanted: String?, val delayMs: Long,
        val manual: Boolean, val paused: Boolean,
    )

    fun saveTracks(manual: Boolean) = SavedTracks(selector.parameters, both.second, sidecars.map {
        if (it.url.startsWith("file:", ignoreCase = true)) it else it.copy(url = "")
    }, wanted, subtitleDelayMs, manual, paused)

    fun open(playback: EngineBrowser.Playback, startMs: Long, paused: Boolean, saved: SavedTracks?) {
        val http = PlayCache.http(playback.headers).setTransferListener(object : TransferListener {
            override fun onTransferInitializing(source: DataSource, dataSpec: DataSpec, isNetwork: Boolean) = Unit
            override fun onTransferStart(source: DataSource, dataSpec: DataSpec, isNetwork: Boolean) = Unit
            override fun onTransferEnd(source: DataSource, dataSpec: DataSpec, isNetwork: Boolean) = Unit
            override fun onBytesTransferred(source: DataSource, dataSpec: DataSpec, isNetwork: Boolean, bytesTransferred: Int) {
                received.addAndGet(bytesTransferred.toLong())
            }
        })
        // DefaultDataSource: the stream over HTTP, downloads and online subtitles from local files.
        val direct = DefaultDataSource.Factory(activity, http)
        source = if (key != null && !playback.transcoded && !playback.offline) PlayCache.reading(activity, playback.url, key, direct) else direct
        sidecars = if (saved == null) playback.subtitles else {
            selector.parameters = saved.selector
            both.second = saved.second
            subtitleDelayMs = saved.delayMs
            wanted = saved.wanted
            reopenSubtitles(saved.sidecars, playback.subtitles)
        }
        item = MediaItem.Builder().setUri(playback.url).setSubtitleConfigurations(sidecars.mapIndexed(::side)).build()
        exo.setMediaItem(item!!, startMs.coerceAtLeast(0))
        exo.playWhenReady = !paused
        exo.prepare()
    }

    // libass knows side-loaded tracks by id; keep them clear of the file's own track ids.
    private fun side(index: Int, s: EngineBrowser.Subtitle) = MediaItem.SubtitleConfiguration.Builder(Uri.parse(s.url)).setId("${SIDE + index}")
        .setMimeType(s.mimeType).setLanguage(s.language).setLabel(s.label).setSelectionFlags(if (s.isDefault) C.SELECTION_FLAG_DEFAULT else 0).build()

    /** Adds one more subtitle and shows it; the picture goes on from where it is. */
    fun add(subtitle: EngineBrowser.Subtitle) {
        val now = item ?: return
        val before = now.localConfiguration?.subtitleConfigurations.orEmpty()
        val next = side(before.size, subtitle)
        sidecars = sidecars + subtitle
        wanted = next.id
        item = now.buildUpon().setSubtitleConfigurations(before + next).build().also { exo.setMediaItem(it, positionMs) }
        exo.prepare()
    }

    fun seek(ms: Long) {
        if (over) isReady = false // Replay from a sleep stop starts a fresh reporting run.
        over = false
        exo.seekTo(ms.coerceAtLeast(0))
    }

    fun play() {
        if (over) seek(0)
        exo.play()
    }
    fun pause() { exo.pause() }
    fun rate(value: Float) { exo.playbackParameters = PlaybackParameters(value) }
    fun audioDelay(ms: Int) { renderers.audioDelayUs = ms * 1000L }

    fun release() {
        over = true
        // Release can itself emit events. They no longer belong to the active source.
        exo.removeListener(listener)
        exo.removeAnalyticsListener(watch)
        view.player = null
        exo.release()
    }

    /** Bytes a second, measured over the last second or more. */
    fun measure() {
        val now = System.nanoTime()
        val passed = now - speedAt
        if (passed < 900_000_000) return
        val all = received.get()
        speed = (all - speedFrom) * 1_000_000_000 / passed
        speedFrom = all
        speedAt = now
    }

    // ---- tracks ----

    val audio get() = tracks(C.TRACK_TYPE_AUDIO)
    val subtitles get() = tracks(C.TRACK_TYPE_TEXT)

    private fun tracks(type: Int): List<PlayerTrack> = exo.currentTracks.groups.filter { it.type == type }.flatMap { group ->
        (0 until group.length).map { i ->
            val f = group.getTrackFormat(i)
            val external = sideId(f) != null
            PlayerTrack(group, i, describe(f, external), external)
        }
    }

    private fun sideId(f: Format) = f.id?.substringAfterLast(':')?.toIntOrNull()?.takeIf { it >= SIDE }

    private fun describe(f: Format, external: Boolean): String {
        val language = PlayerRules.language(f.language)
        val codec = CODECS[f.sampleMimeType] ?: CODECS[f.codecs] ?: f.sampleMimeType?.substringAfter('/')?.uppercase()
        val channels = f.channelCount.takeIf { it > 0 }?.let(PlayerRules::channels)
        return listOfNotNull(if (external) "外挂" else null, language.ifEmpty { null }, f.label?.takeIf { it.isNotBlank() && it != language },
            listOfNotNull(codec, channels).joinToString(" ").ifEmpty { null }).joinToString(" · ").ifEmpty { "未命名" }
    }

    /** Keep the saved lane even when only the secondary subtitle survived. */
    fun chooseOfflineSubtitles(): Boolean {
        if (sidecars.isEmpty()) return false
        val tracks = subtitles.associateBy { sideId(it.format) }
        val mainIndex = sidecars.indexOfFirst { it.isDefault }
        val secondIndex = sidecars.indexOfFirst { !it.isDefault }
        val main = if (mainIndex >= 0) tracks[SIDE + mainIndex] ?: return false else null
        val secondTrack = if (secondIndex >= 0) tracks[SIDE + secondIndex] ?: return false else null
        select(C.TRACK_TYPE_TEXT, main)
        second = secondTrack
        return true
    }

    /** null turns the kind off. */
    fun select(type: Int, track: PlayerTrack?) {
        if (type == C.TRACK_TYPE_TEXT && track == null) {
            second = null
            wanted = null
        }
        val next = selector.buildUponParameters().setTrackTypeDisabled(type, track == null)
        if (track != null) next.setOverrideForType(TrackSelectionOverride(track.group.mediaTrackGroup, track.index))
        selector.parameters = next.build()
    }

    /** A subtitle shown together with the selected one; null: only that one. Goes with the file. */
    var second: PlayerTrack?
        get() = both.second?.let { now -> subtitles.firstOrNull { it.group.mediaTrackGroup == now.group && it.index == now.index && !it.selected } }
        set(track) {
            both.second = track?.let { TwoSubtitles.Second(it.group.mediaTrackGroup, it.index) }
            if (track == null) {
                lowCues = emptyList()
                stack()
            }
        }

    // ---- subtitles: Media3 draws plain ones, libass the styled ones ----

    var subtitleDelayMs = 0L
        set(value) {
            field = value
            renderers.subtitleDelayUs = value * 1000
            delayAss()
        }
    private var assTime: ((Long) -> Unit)? = null

    /** libass is told the time of each frame: a later subtitle gets an earlier time. */
    private fun delayAss() {
        val own = assTime ?: ass.videoTimeCallback?.also { assTime = it } ?: return
        val late = subtitleDelayMs * 1000
        ass.videoTimeCallback = if (late == 0L) own else { time -> own((time - late).coerceAtLeast(0)) }
    }

    val hdr: String?
        get() {
            val f = exo.videoFormat ?: return null
            return when {
                f.sampleMimeType == MimeTypes.VIDEO_DOLBY_VISION -> if (baseLayer) "HDR10（杜比视界 P7 基础层）" else "Dolby Vision"
                f.colorInfo?.colorTransfer == C.COLOR_TRANSFER_ST2084 -> "HDR10"
                f.colorInfo?.colorTransfer == C.COLOR_TRANSFER_HLG -> "HLG"
                else -> null
            }
        }

    /** Size, colours, place and brightness of the subtitles. [covered] is the part of the picture's height the controls take at the bottom. */
    fun style(covered: Float) {
        val look = options.subtitleLook
        val edged = look.edge == "outline" || look.edge == "shadow" || look.edge == "auto"
        // Media3 draws an outline of a fixed number of dp: another density makes it thicker or thinner.
        val density = if (edged && abs(look.outline - 1) > 0.01) (activity.resources.displayMetrics.densityDpi * look.outline).roundToInt() else activity.resources.displayMetrics.densityDpi
        val now = words?.takeIf { it.tag == density } ?: SubtitleView(activity.createConfigurationContext(Configuration(activity.resources.configuration).apply { densityDpi = density })).also { v ->
            words?.let(picture::removeView)
            v.tag = density
            words = v
            picture.addView(v, FILL, FILL)
            v.setCues(cues)
        }
        val low = lowWords?.takeIf { it.tag == density } ?: SubtitleView(now.context).also { v ->
            lowWords?.let(picture::removeView)
            v.tag = density
            lowWords = v
            picture.addView(v, FILL, FILL)
        }
        val size = SubtitleView.DEFAULT_TEXT_SIZE_FRACTION * options.subtitleScale.toFloat()
        now.setFractionalTextSize(size)
        low.setFractionalTextSize(size * SECOND_SIZE)
        val black = 0xE6000000.toInt()
        for (v in listOf(now, low)) when {
            look == SubtitleLook(-1, "auto", 1.0) -> v.setUserDefaultStyle()
            look.edge == "box" -> v.setStyle(CaptionStyleCompat(look.color, 0x99000000.toInt(), 0, CaptionStyleCompat.EDGE_TYPE_NONE, black, null))
            else -> v.setStyle(CaptionStyleCompat(look.color, 0, 0,
                if (look.edge == "shadow") CaptionStyleCompat.EDGE_TYPE_DROP_SHADOW else CaptionStyleCompat.EDGE_TYPE_OUTLINE, black, null))
        }
        val light = if (hdr != null) options.hdrSubtitles.toFloat() else 1f
        for (i in 0 until picture.childCount) picture.getChildAt(i).takeIf { it === now || it === low || it is AssSubtitleView }?.let { v ->
            if (light > 0.99f) v.setLayerType(View.LAYER_TYPE_NONE, null)
            else v.setLayerType(View.LAYER_TYPE_HARDWARE, Paint().apply { colorFilter = ColorMatrixColorFilter(ColorMatrix().apply { setScale(light, light, light, 1f) }) })
        }
        this.covered = covered
        stack()
    }

    private var covered = 0f
    private val lift get() = (100 - options.subtitlePosition).coerceIn(0, 60) / 100f

    /** Plain lines at the bottom (not a sign placed somewhere in the picture). */
    private fun atBottom(all: List<Cue>) = all.isNotEmpty() && all.all { it.line == Cue.DIMEN_UNSET || it.lineType == Cue.LINE_TYPE_FRACTION && it.line > 0.6f || it.lineType == Cue.LINE_TYPE_NUMBER && it.line < 0 }

    /** The second subtitle at the bottom and the first right above it; under an ASS one, which has its own places, at the top. */
    private fun stack() {
        val high = words ?: return
        val low = lowWords ?: return
        val base = SubtitleView.DEFAULT_BOTTOM_PADDING_FRACTION + lift
        val lines = lowCues.sumOf { cue -> cue.text?.trim()?.lineSequence()?.count() ?: 0 }
        val tall = lines * SubtitleView.DEFAULT_TEXT_SIZE_FRACTION * options.subtitleScale.toFloat() * SECOND_SIZE * LINE
        styled = subtitles.firstOrNull { it.selected }?.let { !isPlainText(it.format) } == true
        low.setBottomPaddingFraction(if (styled) (1f - SubtitleView.DEFAULT_BOTTOM_PADDING_FRACTION - tall).coerceAtLeast(0f) else base)
        high.setBottomPaddingFraction(base + if (styled) 0f else tall)
        // Its place is ours to choose, whatever the file says.
        low.setCues(lowCues.map { it.buildUpon().setLine(Cue.DIMEN_UNSET, Cue.TYPE_UNSET).setLineAnchor(Cue.TYPE_UNSET).setPosition(Cue.DIMEN_UNSET).setPositionAnchor(Cue.TYPE_UNSET).build() })
        dodge()
    }

    /** Lines at the bottom move above the controls while those are shown; signs placed elsewhere stay. */
    private fun dodge() {
        val v = words ?: return
        val high = view.height.toFloat()
        if (high <= 0 || v.height <= 0) return
        val below = atBottom(cues) || cues.isEmpty() && lowCues.isNotEmpty()
        val bottom = picture.top + v.height * (1 - SubtitleView.DEFAULT_BOTTOM_PADDING_FRACTION - lift)
        if (touch) {
            // A letterboxed movie may already clear the controls. Reserve only their overlap
            // with the ASS surface, leaving the video and a second track at the top untouched.
            val limit = high * (1 - covered)
            val overlap = if (styled && covered > 0) (picture.bottom - limit).roundToInt().coerceIn(0, v.height - 1) else 0
            if (assView.paddingBottom != overlap) assView.setPadding(0, 0, 0, overlap)
            val edge = if (cues.any { it.line != Cue.DIMEN_UNSET }) picture.bottom.toFloat() else bottom
            v.translationY = if (covered > 0 && below) minOf(0f, limit - edge) else 0f
            lowWords?.translationY = if (covered > 0 && !styled) minOf(0f, limit - bottom) else 0f
            return
        }
        val to = if (covered > 0 && below) minOf(0f, high * (1 - covered) - bottom) else 0f
        for (one in listOfNotNull(v, lowWords)) if (one.translationY != to) one.animate().translationY(to).setDuration(if (cues.isEmpty() && lowCues.isEmpty()) 0 else Tv.SCROLL_MS).start()
    }

    fun fit(mode: Int) {
        view.resizeMode = when (mode) { 1 -> AspectRatioFrameLayout.RESIZE_MODE_ZOOM; 2 -> AspectRatioFrameLayout.RESIZE_MODE_FILL; else -> AspectRatioFrameLayout.RESIZE_MODE_FIT }
    }

    // ---- what Media3 says ----

    private inner class Listener : Player.Listener {
        override fun onPlaybackStateChanged(state: Int) {
            if (state == Player.STATE_READY && !isReady) {
                isReady = true
                events.ready()
            }
            if (state == Player.STATE_ENDED && !over) {
                over = true
                events.ended()
            }
            events.changed()
        }

        override fun onIsPlayingChanged(isPlaying: Boolean) = events.changed()
        override fun onPositionDiscontinuity(oldPosition: Player.PositionInfo, newPosition: Player.PositionInfo, reason: Int) {
            if (!over && (reason == Player.DISCONTINUITY_REASON_SEEK || reason == Player.DISCONTINUITY_REASON_SEEK_ADJUSTMENT)) {
                events.seeked(newPosition.positionMs)
            }
        }
        override fun onPlayWhenReadyChanged(playWhenReady: Boolean, reason: Int) = events.changed()
        override fun onPlaybackParametersChanged(playbackParameters: PlaybackParameters) = events.changed()

        override fun onCues(cueGroup: CueGroup) {
            cues = cueGroup.cues
            words?.setCues(cues)
            if (covered > 0) dodge()
        }

        override fun onTracksChanged(tracks: Tracks) {
            if (tracks.isEmpty) return
            wanted?.let { id ->
                subtitles.firstOrNull { sideId(it.format)?.toString() == id }?.let { wanted = null; select(C.TRACK_TYPE_TEXT, it) }
            }
            stack()
            events.tracks()
            fun missing(type: Int) = tracks.groups.filter { it.type == type }.let { all -> all.isNotEmpty() && all.none { it.isSupported } }
            val picture = missing(C.TRACK_TYPE_VIDEO)
            // Media3 would go on without a picture or without sound.
            if (!reported && (picture || missing(C.TRACK_TYPE_AUDIO))) {
                reported = true
                events.failed(if (picture) "这台电视不支持该视频编码" else "这台电视不支持该音频格式", true)
            }
        }

        override fun onPlayerError(error: PlaybackException) {
            val http = generateSequence(error as Throwable?) { it.cause }.filterIsInstance<HttpDataSource.InvalidResponseCodeException>().firstOrNull()
            android.util.Log.w("VioraEngine", "playback: ${error.errorCodeName}${http?.let { " HTTP ${it.responseCode}" }.orEmpty()}")
            if (reported) return
            reported = true
            val decoding = error.errorCode in 3000..3999 || error.errorCode in 4000..4999 || error.errorCode in 5000..5999
            events.failed(when {
                http != null -> "服务器返回 HTTP ${http.responseCode}"
                error.errorCode == PlaybackException.ERROR_CODE_IO_NETWORK_CONNECTION_TIMEOUT -> "连接服务器超时"
                error.errorCode == PlaybackException.ERROR_CODE_IO_NETWORK_CONNECTION_FAILED -> "连不上服务器"
                error.errorCode == PlaybackException.ERROR_CODE_IO_FILE_NOT_FOUND -> "找不到文件"
                decoding -> "这台电视放不了这个文件（${error.errorCodeName}）"
                else -> error.errorCodeName
            }, decoding, http?.responseCode, error.errorCode == PlaybackException.ERROR_CODE_IO_NETWORK_CONNECTION_TIMEOUT ||
                error.errorCode == PlaybackException.ERROR_CODE_IO_NETWORK_CONNECTION_FAILED)
        }
    }

    private inner class Watch : AnalyticsListener {
        override fun onDroppedVideoFrames(eventTime: AnalyticsListener.EventTime, droppedFrames: Int, elapsedMs: Long) { dropped += droppedFrames }
        override fun onVideoDecoderInitialized(eventTime: AnalyticsListener.EventTime, decoderName: String, initializedTimestampMs: Long, initializationDurationMs: Long) { decoder = decoderName }
        override fun onAudioDecoderInitialized(eventTime: AnalyticsListener.EventTime, decoderName: String, initializedTimestampMs: Long, initializationDurationMs: Long) { audioDecoder = decoderName }

        override fun onAudioTrackInitialized(eventTime: AnalyticsListener.EventTime, audioTrackConfig: AudioSink.AudioTrackConfig) {
            val through = PASSED[audioTrackConfig.encoding]
            val channels = Integer.bitCount(audioTrackConfig.channelConfig).takeIf { it > 0 }?.let { " · ${PlayerRules.channels(it)} 声道" }.orEmpty()
            val by = audioDecoder
            audioOutput = when {
                through != null -> "直通 · $through"
                by == null -> "PCM$channels"
                by.startsWith("ffmpeg", true) -> "FFmpeg 软解 → PCM$channels"
                else -> "系统解码（$by）→ PCM$channels"
            }
        }

        override fun onVideoInputFormatChanged(eventTime: AnalyticsListener.EventTime, format: Format, decoderReuseEvaluation: DecoderReuseEvaluation?) {
            if (format.frameRate > 0) events.frameRate(format.frameRate)
            events.changed()
        }
    }

    private companion object {
        const val SIDE = 128
        /** The second subtitle against the first (lib/player/mpv_engine.dart), and a line's height against its text. */
        const val SECOND_SIZE = 0.8f
        const val LINE = 1.25f
        val PASSED = mapOf(C.ENCODING_AC3 to "Dolby Digital", C.ENCODING_E_AC3 to "Dolby Digital Plus", C.ENCODING_E_AC3_JOC to "Dolby Digital Plus（Atmos）",
            C.ENCODING_AC4 to "Dolby AC-4", C.ENCODING_DOLBY_TRUEHD to "Dolby TrueHD", C.ENCODING_DTS to "DTS", C.ENCODING_DTS_HD to "DTS-HD", C.ENCODING_DTS_UHD_P2 to "DTS:X")
        val CODECS = mapOf(MimeTypes.AUDIO_AC3 to "AC3", MimeTypes.AUDIO_E_AC3 to "E-AC3", MimeTypes.AUDIO_E_AC3_JOC to "E-AC3 Atmos", MimeTypes.AUDIO_TRUEHD to "TrueHD",
            MimeTypes.AUDIO_DTS to "DTS", MimeTypes.AUDIO_DTS_HD to "DTS-HD", MimeTypes.AUDIO_AAC to "AAC", MimeTypes.AUDIO_MPEG to "MP3", MimeTypes.AUDIO_FLAC to "FLAC",
            MimeTypes.AUDIO_OPUS to "Opus", MimeTypes.APPLICATION_SUBRIP to "SRT", MimeTypes.TEXT_SSA to "ASS", MimeTypes.TEXT_VTT to "VTT",
            MimeTypes.APPLICATION_PGS to "PGS", MimeTypes.APPLICATION_VOBSUB to "VobSub")
    }
}
