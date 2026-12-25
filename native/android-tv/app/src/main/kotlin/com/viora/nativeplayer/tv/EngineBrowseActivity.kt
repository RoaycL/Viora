package com.viora.nativeplayer.tv

import android.app.AlertDialog
import android.graphics.Color
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.text.InputType
import android.util.Log
import android.util.TypedValue
import android.view.Gravity
import android.view.View
import android.view.ViewGroup
import android.view.inputmethod.EditorInfo
import android.widget.ArrayAdapter
import android.widget.FrameLayout
import android.widget.Button
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.ListView
import android.widget.TextView
import android.content.Intent
import androidx.activity.ComponentActivity
import androidx.activity.addCallback
import androidx.media3.common.C
import androidx.media3.common.PlaybackException
import androidx.media3.common.Player
import androidx.media3.common.Tracks
import androidx.media3.common.util.UnstableApi
import androidx.media3.datasource.DefaultDataSource
import androidx.media3.datasource.DefaultHttpDataSource
import androidx.media3.exoplayer.ExoPlayer
import io.github.peerless2012.ass.media.kt.buildWithAssSupport
import io.github.peerless2012.ass.media.type.AssRenderType
import androidx.media3.ui.PlayerView
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Job
import kotlinx.coroutines.MainScope
import kotlinx.coroutines.cancel
import kotlinx.coroutines.launch
import uniffi.viora_engine.EngineLogger
import uniffi.viora_engine.ItemKind
import uniffi.viora_engine.Level
import uniffi.viora_engine.MediaLibrary
import uniffi.viora_engine.MediaItem
import uniffi.viora_engine.MediaSource
import uniffi.viora_engine.PlaybackInfo
import uniffi.viora_engine.ReportKind
import uniffi.viora_engine.ServerKind
import uniffi.viora_engine.SkipSegment
import uniffi.viora_engine.WebDavConfig
import uniffi.viora_engine.EngineException
import uniffi.viora_engine.danmakuBuiltinAvailable
import uniffi.viora_engine.danmakuTest
import android.widget.CheckBox
import android.widget.Toast
import uniffi.viora_engine.setLogger
import java.io.File

/**
 * The media-server page, on the Rust engine: server form, then libraries on the left
 * and the chosen library's titles on the right. The main shell opens it for 资源库,
 * 观看记录, 收藏 and 搜索 ([MODE]). A movie or episode plays in Media3 from the stream
 * address the engine returns; the engine reports progress.
 */
@androidx.annotation.OptIn(UnstableApi::class)
class EngineBrowseActivity : ComponentActivity() {
    private val scope = MainScope()
    private var job: Job? = null
    private lateinit var browser: EngineBrowser

    private lateinit var form: LinearLayout
    private lateinit var kinds: List<Pair<ServerKind, Button>>
    private lateinit var address: EditText
    private lateinit var username: EditText
    private lateinit var password: EditText
    private lateinit var signIn: Button
    private lateinit var plexLink: Button
    private lateinit var status: TextView
    private lateinit var libraryList: ListView
    private lateinit var heading: TextView
    private lateinit var itemList: ListView
    /** Titles as a poster wall; text lists (home, downloads) stay in [itemList]. */
    private lateinit var posterGrid: PosterGrid
    private var kind = ServerKind.EMBY
    private var libraries: List<MediaLibrary> = emptyList()
    /** What the right list shows: a library's titles, or one series' episodes. */
    private var shown: List<MediaItem> = emptyList()
    private var library: MediaLibrary? = null
    private var libraryItems: List<MediaItem> = emptyList()
    private var series: MediaItem? = null
    private var mode = Mode.LIBRARY
    /** The history / favorites / search list, to come back to from a series. */
    private var modeItems: List<MediaItem>? = null
    private lateinit var searchBox: EditText

    private lateinit var video: PlayerView
    /** The stable player controls over the picture (Media3's own controller stays off). */
    private lateinit var osd: TvPlayerOsd
    private var player: ExoPlayer? = null
    private var playing: EngineBrowser.Playback? = null
    private var reporter: Job? = null
    private lateinit var skip: Button
    private var segments: List<SkipSegment> = emptyList()
    private var current: SkipSegment? = null
    /** Segments the viewer skipped or let play; the button does not come back for them. */
    private val dismissed = mutableSetOf<SkipSegment>()
    private var watcher: Job? = null
    private lateinit var danmaku: DanmakuView
    private var danmakuJob: Job? = null

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        installLogger()
        mode = Mode.entries.firstOrNull { it.name == intent.getStringExtra(MODE) } ?: Mode.LIBRARY
        browser = EngineBrowser(
            File(filesDir, "engine.sqlite").absolutePath,
            packageManager.getPackageInfo(packageName, 0).versionName ?: "0",
            Build.MODEL ?: "Android TV",
            KeystoreVault(this),
        )
        setContentView(layout())
        chooseKind(kind)
        onBackPressedDispatcher.addCallback(this) {
            when {
                player != null -> if (!osd.hideIfShown()) closePlayer()
                handoff -> finish()
                series != null -> homeEntries?.let(::showHome) ?: modeItems?.let { showMode(it) } ?: library?.let { showItems(it, libraryItems) }
                libraryList.visibility == View.VISIBLE -> showForm()
                else -> finish()
            }
        }
        if (mode == Mode.PLAY) {
            handOff()
            return
        }
        if (mode == Mode.SETTINGS) {
            directSetting = intent.getIntExtra(SETTING, -1)
            if (directSetting >= 0) {
                handoff = true
                browse.visibility = View.INVISIBLE
            }
            openSettings()
            return
        }
        if (mode == Mode.DOWNLOADS) showDownloads()
        browser.lastServer()?.let { saved ->
            chooseKind(saved.kind)
            address.setText(saved.address)
            username.setText(saved.username)
            password.requestFocus()
            resume()
        } ?: address.requestFocus()
    }

    /** Opened by the TV pages for one job (play a title or a download, one settings form): no list behind it. */
    private var handoff = false
    private var directSetting = -1
    private lateinit var browse: View

    private fun handOff() {
        handoff = true
        browse.visibility = View.INVISIBLE
        window.decorView.setBackgroundColor(Color.BLACK)
        Log.i(TAG, "hand-over: play")
        val downloadId = intent.getStringExtra(DOWNLOAD_ID)
        job = scope.launch {
            try {
                if (downloadId != null) {
                    val entry = browser.downloads(downloadDir).entries().firstOrNull { it.id == downloadId }
                        ?: throw IllegalStateException("这个下载已经不在了")
                    job = null
                    startPlayer(browser.offline(entry))
                    return@launch
                }
                val id = checkNotNull(intent.getStringExtra(ITEM_ID)) { "没有要播放的片子" }
                browser.resume() ?: throw IllegalStateException("先登录媒体服务器")
                intent.getStringExtra(SERVER_ID)?.takeIf { it != browser.serverId }?.let { server ->
                    browser.openServer(server) ?: throw IllegalStateException("这个服务器需要重新登录")
                }
                val item = browser.item(id)
                Log.i(TAG, "hand-over: opening ${item.kind}")
                job = null
                play(item)
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                fail(null, failure)
            }
        }
    }

    /** Says what failed; a hand-over has no page to show it on, so it says it in a toast and closes. */
    private fun fail(item: MediaItem?, failure: Throwable) {
        val message = EngineBrowser.describe(failure)
        heading.text = item?.let { "${it.name}\n$message" } ?: message
        if (handoff) {
            Toast.makeText(this, item?.let { "${it.name}：$message" } ?: message, Toast.LENGTH_LONG).show()
            finish()
        }
    }

    override fun onStop() {
        // Leaving the page (Home, screen off) ends playback and sends the stop report.
        if (player != null) closePlayer()
        super.onStop()
    }

    override fun onDestroy() {
        scope.cancel()
        browser.close()
        super.onDestroy()
    }

    /** Signs in to the last server with what the Keystore kept, so a restart needs no password. */
    private fun resume() {
        status.text = "正在用保存的登录信息登录…"
        signIn.isEnabled = false
        job = scope.launch {
            try {
                val found = browser.resume()
                if (found == null) status.text = "" else showLibraries(found)
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                status.text = EngineBrowser.describe(failure)
            } finally {
                signIn.isEnabled = true
            }
        }
    }

    private fun submit(token: String? = null) {
        if (job?.isActive == true && token == null) return
        val chosen = kind
        val url = address.text.toString()
        // Plex signs in with an account token in place of a username and password.
        val user = if (token != null) "" else username.text.toString()
        val secret = token ?: password.text.toString()
        signIn.isEnabled = false
        status.text = "正在登录…"
        job = scope.launch {
            try {
                val found = browser.signIn(chosen, url, user, secret)
                password.text.clear()
                showLibraries(found)
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                status.text = EngineBrowser.describe(failure)
            } finally {
                signIn.isEnabled = true
            }
        }
    }

    /** Pick a server from the store (e.g. synced from another device) to fill the form. */
    private fun chooseSaved() {
        val servers = browser.savedServers()
        if (servers.isEmpty()) {
            status.text = "还没有保存的服务器。登录一次，或用 WebDAV 同步从别的设备拿过来。"
            return
        }
        val labels = servers.map { (saved, password) ->
            "${kindLabel(saved.kind)} · ${saved.address}" + (if (saved.username.isNotEmpty()) " · ${saved.username}" else "") +
                (if (password.isNullOrEmpty()) "" else " · 已带密码")
        }
        AlertDialog.Builder(this)
            .setTitle("已保存的服务器")
            .setItems(labels.toTypedArray()) { _, which ->
                val (saved, password) = servers[which]
                chooseKind(saved.kind)
                address.setText(saved.address)
                username.setText(saved.username)
                password?.let { this.password.setText(it) }
                (if (password.isNullOrEmpty()) this.password else signIn).requestFocus()
            }
            .show()
    }

    /** WebDAV address and account, then one sync of the server list. */
    private fun openWebDav() {
        if (job?.isActive == true) return
        val current = browser.webDav()
        fun dp(value: Int) = TypedValue.applyDimension(TypedValue.COMPLEX_UNIT_DIP, value.toFloat(), resources.displayMetrics).toInt()
        fun field(hint: String, value: String, type: Int) = EditText(this).apply {
            this.hint = hint
            setText(value)
            inputType = type
            isSingleLine = true
            imeOptions = EditorInfo.IME_ACTION_NEXT or EditorInfo.IME_FLAG_NO_EXTRACT_UI
        }
        val secret = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_PASSWORD
        val url = field("WebDAV 地址，例如 https://dav.jianguoyun.com/dav/", current.url, InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_URI)
        val path = field("文件路径", current.path, InputType.TYPE_CLASS_TEXT)
        val user = field("WebDAV 用户名", current.username, InputType.TYPE_CLASS_TEXT)
        val pass = field("WebDAV 密码（应用密码）", current.password, secret)
        val phrase = field("加密口令（和其他设备一致；不加密就留空）", current.passphrase, secret)
        val fields = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(dp(24), dp(8), dp(24), 0)
            for (view in listOf(url, path, user, pass, phrase)) addView(view)
        }
        AlertDialog.Builder(this)
            .setTitle("WebDAV 同步（服务器和设置）")
            .setView(fields)
            .setPositiveButton("同步") { _, _ ->
                runSync(WebDavConfig(url.text.toString(), path.text.toString(), user.text.toString(),
                    pass.text.toString(), phrase.text.toString()))
            }
            .setNegativeButton("取消", null)
            .show()
        url.requestFocus()
    }

    private fun runSync(config: WebDavConfig) {
        status.text = "正在同步…"
        job = scope.launch {
            try {
                status.text = EngineBrowser.describe(browser.sync(config))
                browser.lastServer() ?: browser.savedServers().firstOrNull()?.let { chooseSaved() }
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                status.text = EngineBrowser.describe(failure)
            }
        }
    }

    private fun kindLabel(kind: ServerKind) = kinds.firstOrNull { it.first == kind }?.second?.text ?: kind.name

    /** Shows a plex.tv/link code and signs in once the person has entered it there. */
    private fun linkPlex() {
        if (job?.isActive == true) return
        if (address.text.isBlank()) {
            status.text = "先填 Plex 服务器地址，例如 http://192.168.1.10:32400"
            return
        }
        plexLink.isEnabled = false
        status.text = "正在向 plex.tv 申请登录码…"
        job = scope.launch {
            try {
                val pin = browser.plexPin()
                status.text = "在手机或电脑上打开 plex.tv/link，输入：${pin.code}\n（5 分钟内有效，输入后这里会自动登录）"
                val deadline = System.currentTimeMillis() + PIN_WAIT_MS
                var token: String? = null
                while (token == null && System.currentTimeMillis() < deadline) {
                    delay(PIN_POLL_MS)
                    token = browser.plexToken(pin)
                }
                if (token == null) {
                    status.text = "登录码已过期，请重新获取"
                    return@launch
                }
                status.text = "已关联，正在登录…"
                plexLink.isEnabled = true
                job = null
                submit(token)
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                status.text = EngineBrowser.describe(failure)
            } finally {
                plexLink.isEnabled = true
            }
        }
    }

    private fun open(library: MediaLibrary) {
        job?.cancel()
        heading.text = "${library.name} · 正在读取…"
        clearItems()
        job = scope.launch {
            try {
                showItems(library, browser.items(library.id))
                focusItems()
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                heading.text = "${library.name}\n${EngineBrowser.describe(failure)}"
            }
        }
    }

    private fun showItems(of: MediaLibrary, items: List<MediaItem>) {
        library = of
        modeItems = null
        homeEntries = null
        downloadEntries = null
        libraryItems = items
        series = null
        show(items, "${of.name} · ${items.size} 部")
    }

    private fun show(items: List<MediaItem>, title: String) {
        shown = items
        heading.text = title
        itemList.visibility = View.GONE
        posterGrid.visibility = View.VISIBLE
        posterGrid.show(items)
    }

    /** Loading, or a text list next: the poster wall steps aside. */
    private fun clearItems() {
        itemList.adapter = null
        itemList.visibility = View.VISIBLE
        posterGrid.visibility = View.GONE
    }

    private fun focusItems() {
        if (posterGrid.visibility == View.VISIBLE) posterGrid.focusAt(0) else itemList.requestFocus()
    }

    private fun choose(item: MediaItem) {
        val elsewhere = browser.serverOf(item)
        if (elsewhere != null) return switchThenChoose(elsewhere, item)
        if (item.kind == ItemKind.SERIES) openSeries(item) else play(item)
    }

    /** A search result from another server: that server becomes the current one, then the title opens. */
    private fun switchThenChoose(serverId: String, item: MediaItem) {
        if (job?.isActive == true) return
        val before = heading.text
        heading.text = "切换到「${browser.serverName(serverId)}」…"
        job = scope.launch {
            try {
                val found = browser.switchTo(serverId)
                libraries = found
                libraryList.adapter = rows(found.map { it.name })
                heading.text = before
                posterGrid.adapter?.notifyDataSetChanged() // captions: which results now need a hop
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                fail(item, failure)
                return@launch
            }
            job = null
            choose(item)
        }
    }

    private fun openSeries(item: MediaItem) {
        job?.cancel()
        heading.text = "${item.name} · 正在读取…"
        job = scope.launch {
            try {
                val episodes = browser.episodes(item)
                series = item
                show(episodes, "${item.name} · ${episodes.size} 集（返回键回到列表）")
                focusItems()
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                fail(item, failure)
            }
        }
    }

    private fun play(item: MediaItem) {
        if (job?.isActive == true || player != null) return
        val before = heading.text
        heading.text = "${item.name} · 正在打开…"
        job = scope.launch {
            try {
                val info = browser.versions(item)
                heading.text = before
                // This lookup is done: open() starts its own job, and would refuse while this one counts as running.
                job = null
                if (info.sources.size == 1) open(item, info, info.sources[0]) else chooseVersion(item, info)
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                fail(item, failure)
            }
        }
    }

    private fun chooseVersion(item: MediaItem, info: PlaybackInfo) {
        AlertDialog.Builder(this)
            .setTitle("${item.name} · 选择版本")
            .setItems(info.sources.map(EngineBrowser::versionCaption).toTypedArray()) { _, which ->
                info.sources.getOrNull(which)?.let { open(item, info, it) }
            }
            .setOnCancelListener { if (handoff) finish() else focusItems() }
            .show()
    }

    private fun open(item: MediaItem, info: PlaybackInfo, source: MediaSource) {
        if (job?.isActive == true || player != null) return
        val before = heading.text
        heading.text = "${item.name} · 正在打开…"
        job = scope.launch {
            try {
                val playback = browser.playback(item, info, source)
                heading.text = before
                startPlayer(playback)
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                fail(item, failure)
            }
        }
    }

    private fun startPlayer(playback: EngineBrowser.Playback) {
        // The stream address and its headers come from the engine; Media3 only fetches bytes.
        val http = DefaultHttpDataSource.Factory()
            .setUserAgent(browser.userAgent)
            .setDefaultRequestProperties(playback.headers)
            .setAllowCrossProtocolRedirects(true)
        // DefaultDataSource: the stream over HTTP, downloaded online subtitles from local files.
        // libass draws ASS/SSA subtitles (embedded or side-loaded) with their own styling, on its own GL thread.
        val next = ExoPlayer.Builder(this).buildWithAssSupport(
            this,
            AssRenderType.OVERLAY_OPEN_GL,
            subtitleView = video.subtitleView,
            dataSourceFactory = DefaultDataSource.Factory(this, http),
        )
        player = next
        playing = playback
        video.player = next
        video.visibility = View.VISIBLE
        video.requestFocus()
        next.addListener(object : Player.Listener {
            override fun onPlayerError(error: PlaybackException) {
                Log.w(TAG, "playback failed: ${error.errorCodeName} (transcoded=${playback.transcoded})")
                if (!playback.transcoded && needsTranscode(error)) {
                    video.post { transcode(playback) }
                    return
                }
                if (handoff) Toast.makeText(this@EngineBrowseActivity, "${playback.title}：播放失败（${error.errorCodeName}）", Toast.LENGTH_LONG).show()
                closePlayer()
                heading.text = "${playback.title}\n播放失败：${error.errorCodeName}"
            }

            override fun onTracksChanged(tracks: Tracks) {
                if (!playback.transcoded && cannotDecode(tracks)) video.post { transcode(playback) }
            }

            override fun onIsPlayingChanged(isPlaying: Boolean) {
                danmaku.running = isPlaying
            }

            override fun onPlaybackStateChanged(state: Int) {
                if (state == Player.STATE_READY && watcher == null) watchSegments(playback, next)
                if (state == Player.STATE_ENDED) closePlayer()
            }
        })
        val media = mediaItem(playback)
        osd.attach(next, playback.title) { segments }
        if (intent.getBooleanExtra(SHOTS, false) && applicationInfo.flags and android.content.pm.ApplicationInfo.FLAG_DEBUGGABLE != 0) {
            // CI: the player with its controls (adb screencap only sees black over the video surface).
            scope.launch {
                delay(15_000)
                osd.handleKey(android.view.KeyEvent(android.view.KeyEvent.ACTION_DOWN, android.view.KeyEvent.KEYCODE_DPAD_DOWN))
                delay(1_500)
                val root = window.decorView
                val bitmap = android.graphics.Bitmap.createBitmap(root.width, root.height, android.graphics.Bitmap.Config.ARGB_8888)
                root.draw(android.graphics.Canvas(bitmap))
                File(File(filesDir, "shots").apply { mkdirs() }, "13-player.png").outputStream().use {
                    bitmap.compress(android.graphics.Bitmap.CompressFormat.PNG, 100, it)
                }
                Log.i(TAG, "player shot: playing=${player?.isPlaying} at ${player?.currentPosition}")
            }
        }
        danmaku.clock = { player?.takeIf { it === next }?.currentPosition }
        loadDanmaku(playback)
        next.setMediaItem(media, playback.startMs)
        next.playWhenReady = true
        next.prepare()
        reporter = scope.launch {
            report(ReportKind.START, playback, playback.startMs, false)
            while (isActive) {
                delay(REPORT_EVERY_MS)
                val p = player ?: break
                report(ReportKind.PROGRESS, playback, p.currentPosition, !p.isPlaying)
            }
        }
    }

    /** External subtitles ride along; the controller's subtitle button lists them with embedded ones. */
    private fun mediaItem(playback: EngineBrowser.Playback): androidx.media3.common.MediaItem {
        val subtitles = playback.subtitles.mapIndexed { index, it ->
            androidx.media3.common.MediaItem.SubtitleConfiguration.Builder(Uri.parse(it.url))
                // libass keys side-loaded tracks by id; keep them clear of the file's own track ids.
                .setId((128 + index).toString())
                .setMimeType(it.mimeType)
                .setLanguage(it.language)
                .setLabel(it.label)
                .setSelectionFlags(if (it.isDefault) C.SELECTION_FLAG_DEFAULT else 0)
                .build()
        }
        return androidx.media3.common.MediaItem.Builder()
            .setUri(playback.url)
            .setSubtitleConfigurations(subtitles)
            .build()
    }

    override fun dispatchKeyEvent(event: android.view.KeyEvent): Boolean {
        // While a title plays the stable controls take the remote (skip button aside).
        if (player != null && !skip.hasFocus() && osd.handleKey(event)) return true
        // 菜单键 / 字幕键 during playback: search online subtitles.
        if (player != null && event.action == android.view.KeyEvent.ACTION_DOWN && event.repeatCount == 0 &&
            (event.keyCode == android.view.KeyEvent.KEYCODE_MENU || event.keyCode == android.view.KeyEvent.KEYCODE_CAPTIONS)) {
            openOnlineSubtitles()
            return true
        }
        return super.dispatchKeyEvent(event)
    }

    private fun openOnlineSubtitles() {
        val playback = playing ?: return
        if (onlineJob?.isActive == true) return
        Toast.makeText(this, "正在搜索在线字幕…", Toast.LENGTH_SHORT).show()
        onlineJob = scope.launch {
            try {
                val result = browser.onlineSubtitles(playback)
                if (playing !== playback) return@launch
                if (result.subtitles.isEmpty()) {
                    val why = result.errors.joinToString("\n").ifEmpty { "没有找到中文字幕" }
                    Toast.makeText(this@EngineBrowseActivity, why, Toast.LENGTH_LONG).show()
                    return@launch
                }
                val labels = result.subtitles.map { sub ->
                    listOfNotNull(sub.provider, sub.language, sub.format, sub.downloads?.let { "下载 $it" }).joinToString(" · ") + "\n" + sub.name
                }
                AlertDialog.Builder(this@EngineBrowseActivity)
                    .setTitle("在线字幕（${result.subtitles.size}）")
                    .setItems(labels.toTypedArray()) { _, which -> useOnlineSubtitle(playback, result.subtitles[which]) }
                    .show()
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                Toast.makeText(this@EngineBrowseActivity, EngineBrowser.describe(failure), Toast.LENGTH_LONG).show()
            }
        }
    }

    private fun useOnlineSubtitle(playback: EngineBrowser.Playback, online: uniffi.viora_engine.OnlineSubtitle) {
        onlineJob = scope.launch {
            try {
                val subtitle = browser.downloadSubtitle(online, File(cacheDir, "subtitles"))
                val p = player ?: return@launch
                if (playing !== playback) return@launch
                val next = playback.copy(subtitles = playback.subtitles.map { it.copy(isDefault = false) } + subtitle)
                playing = next
                p.setMediaItem(mediaItem(next), p.currentPosition)
                p.prepare()
                Toast.makeText(this@EngineBrowseActivity, "已加载：${subtitle.label}", Toast.LENGTH_SHORT).show()
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                Toast.makeText(this@EngineBrowseActivity, EngineBrowser.describe(failure), Toast.LENGTH_LONG).show()
            }
        }
    }

    private var onlineJob: Job? = null

    /**
     * Looks the segments up once the length is known (playback never waits for it), then
     * offers a skip button while the position is inside one. OK on the button jumps past it.
     */
    private fun watchSegments(playback: EngineBrowser.Playback, p: ExoPlayer) {
        watcher = scope.launch {
            val duration = p.duration.takeIf { it != C.TIME_UNSET && it > 0 } ?: return@launch
            segments = try {
                browser.segments(playback, duration)
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                Log.w(TAG, "segments: ${failure.message}")
                emptyList()
            }
            Log.i(TAG, "segments: ${segments.joinToString { "${it.kind} ${it.startMs}-${it.endMs} ${it.provider}" }}")
            while (isActive && player === p) {
                val at = p.currentPosition
                val inside = segments.firstOrNull { at >= it.startMs && at < it.endMs && it !in dismissed }
                if (inside != current) {
                    current?.let { dismissed += it }
                    current = inside
                    showSkip(inside)
                }
                delay(SEGMENT_CHECK_MS)
            }
        }
    }

    /** Finds this episode's danmaku in the background; playback never waits for it. */
    private fun loadDanmaku(playback: EngineBrowser.Playback) {
        danmakuJob?.cancel()
        danmakuJob = scope.launch {
            val found = try {
                browser.danmaku(playback)
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                Log.w(TAG, "danmaku: ${failure.message}")
                Toast.makeText(this@EngineBrowseActivity, "弹幕加载失败：${EngineBrowser.describe(failure)}", Toast.LENGTH_SHORT).show()
                null
            } ?: return@launch
            if (playing?.source != playback.source) return@launch
            val (track, shift) = found
            danmaku.shiftMs = shift
            danmaku.comments = track.comments
            Toast.makeText(this@EngineBrowseActivity, "弹幕：${track.source}（${track.comments.size} 条）", Toast.LENGTH_SHORT).show()
        }
    }

    /** Danmaku servers (your danmu_api, address with its token) and the on/off switch. */
    private fun openDanmaku() {
        val current = browser.danmakuSettings()
        fun dp(value: Int) = TypedValue.applyDimension(TypedValue.COMPLEX_UNIT_DIP, value.toFloat(), resources.displayMetrics).toInt()
        val servers = EditText(this).apply {
            hint = "弹幕服务器，一行一个，最多 3 个\n例如 https://域名/token"
            setText(current.servers.joinToString("\n"))
            inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_FLAG_MULTI_LINE or InputType.TYPE_TEXT_VARIATION_URI
            minLines = 2
            imeOptions = EditorInfo.IME_FLAG_NO_EXTRACT_UI
        }
        val enabled = CheckBox(this).apply { text = "播放时显示弹幕"; isChecked = current.enabled }
        val builtin = CheckBox(this).apply {
            val available = danmakuBuiltinAvailable()
            text = if (available) "同时使用内置弹弹play" else "内置弹弹play（这个版本没有内置，需正式构建）"
            isChecked = current.useBuiltin
            isEnabled = available
        }
        val fields = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(dp(24), dp(8), dp(24), 0)
            for (view in listOf(enabled, servers, builtin)) addView(view)
        }
        fun read() = EngineBrowser.DanmakuSettings(enabled.isChecked, servers.text.lines(), builtin.isChecked)
        val dialog = AlertDialog.Builder(this)
            .setTitle("弹幕")
            .setView(fields)
            .setPositiveButton("保存") { _, _ ->
                browser.saveDanmakuSettings(read())
                status.text = "弹幕设置已保存"
            }
            .setNeutralButton("测试", null)
            .setNegativeButton("取消", null)
            .show()
        // Test without closing the dialog.
        dialog.getButton(AlertDialog.BUTTON_NEUTRAL).setOnClickListener {
            val first = read().servers.map(String::trim).firstOrNull(String::isNotEmpty)
            if (first == null) {
                Toast.makeText(this, "先填一个弹幕服务器", Toast.LENGTH_SHORT).show()
                return@setOnClickListener
            }
            scope.launch {
                val message = try {
                    danmakuTest(first)
                    "连接成功"
                } catch (cancelled: CancellationException) {
                    throw cancelled
                } catch (refused: EngineException.AuthRejected) {
                    "token 不对（地址格式：https://域名/token）"
                } catch (missing: EngineException.ItemUnavailable) {
                    "地址不对，找不到弹幕接口（地址格式：https://域名/token）"
                } catch (failure: Exception) {
                    EngineBrowser.describe(failure)
                }
                Toast.makeText(this@EngineBrowseActivity, message, Toast.LENGTH_LONG).show()
            }
        }
        enabled.requestFocus()
    }

    private fun showSkip(segment: SkipSegment?) {
        if (segment == null) {
            val hadFocus = skip.hasFocus()
            skip.visibility = View.GONE
            if (hadFocus) video.requestFocus()
            return
        }
        skip.text = EngineBrowser.skipLabel(segment.kind)
        skip.visibility = View.VISIBLE
        skip.requestFocus()
    }

    private fun skipCurrent() {
        val segment = current ?: return
        val p = player ?: return
        dismissed += segment
        current = null
        showSkip(null)
        // Credits that run to the end: leave the player at the end, as the stable app's "next" would.
        p.seekTo((segment.endMs).coerceAtMost(p.duration.takeIf { it > 0 } ?: segment.endMs))
    }

    /** The file reached the device but its video or every audio track cannot be decoded here. */
    private fun cannotDecode(tracks: Tracks): Boolean {
        val video = tracks.groups.filter { it.type == C.TRACK_TYPE_VIDEO }
        val audio = tracks.groups.filter { it.type == C.TRACK_TYPE_AUDIO }
        return (video.isNotEmpty() && video.none { it.isSupported }) ||
            (audio.isNotEmpty() && audio.none { it.isSupported })
    }

    private fun needsTranscode(error: PlaybackException) = error.errorCode in setOf(
        PlaybackException.ERROR_CODE_DECODER_INIT_FAILED,
        PlaybackException.ERROR_CODE_DECODER_QUERY_FAILED,
        PlaybackException.ERROR_CODE_DECODING_FAILED,
        PlaybackException.ERROR_CODE_DECODING_FORMAT_EXCEEDS_CAPABILITIES,
        PlaybackException.ERROR_CODE_DECODING_FORMAT_UNSUPPORTED,
        PlaybackException.ERROR_CODE_PARSING_CONTAINER_UNSUPPORTED,
    )

    /** Swap the direct stream for a server transcode at the same position, once. */
    private fun transcode(playback: EngineBrowser.Playback) {
        if (playing !== playback) return
        val at = player?.currentPosition?.takeIf { it > 0 } ?: playback.startMs
        closePlayer(sendStop = false)
        heading.text = "${playback.title} · 这台电视解不了原文件，正在让服务器转码…"
        job = scope.launch {
            try {
                startPlayer(browser.transcoded(playback, at))
                heading.text = "${playback.title} · 服务器转码播放"
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                report(ReportKind.STOPPED, playback, at, false)
                heading.text = "${playback.title}\n${EngineBrowser.describe(failure)}"
                if (handoff) fail(playback.item, failure)
            }
        }
    }

    private fun closePlayer(sendStop: Boolean = true) {
        val p = player ?: return
        val playback = playing
        val position = p.currentPosition.takeIf { it != C.TIME_UNSET } ?: 0L
        reporter?.cancel()
        reporter = null
        watcher?.cancel()
        watcher = null
        danmakuJob?.cancel()
        danmakuJob = null
        danmaku.running = false
        danmaku.clock = null
        danmaku.comments = emptyList()
        segments = emptyList()
        current = null
        dismissed.clear()
        skip.visibility = View.GONE
        player = null
        playing = null
        video.player = null
        video.visibility = View.GONE
        osd.detach()
        p.release()
        if (sendStop && playback != null) scope.launch { report(ReportKind.STOPPED, playback, position, false) }
        if (handoff && sendStop) finish() else focusItems()
    }

    private suspend fun report(kind: ReportKind, playback: EngineBrowser.Playback, positionMs: Long, paused: Boolean) {
        try {
            browser.report(kind, playback, positionMs, paused)
        } catch (cancelled: CancellationException) {
            throw cancelled
        } catch (failure: Exception) {
            // Progress is best effort; the engine already logged the step.
            Log.w(TAG, "report $kind failed: ${failure.message}")
        }
    }

    private fun showLibraries(found: List<MediaLibrary>) {
        libraries = found
        form.visibility = View.GONE
        libraryList.visibility = View.VISIBLE
        libraryList.adapter = rows(found.map { it.name })
        heading.text = if (found.isEmpty()) "这个账号没有可见的媒体库" else "选择左侧的媒体库"
        libraryList.requestFocus()
        when (mode) {
            Mode.LIBRARY, Mode.SETTINGS, Mode.DOWNLOADS, Mode.PLAY -> Unit
            Mode.HOME -> loadHome()
            Mode.HISTORY -> loadMode("观看记录") { browser.history() }
            Mode.FAVORITES -> loadMode("收藏") { browser.favorites() }
            Mode.SEARCH -> {
                searchBox.visibility = View.VISIBLE
                heading.text = "输入片名、拼音或首字母，按确定搜索"
                searchBox.requestFocus()
            }
        }
    }

    /** Home lines (headers, server items, TMDB cards); null when another list is shown. */
    private var homeEntries: List<EngineBrowser.HomeEntry>? = null

    private fun loadHome() {
        job?.cancel()
        heading.text = "首页 · 正在读取…"
        clearItems()
        job = scope.launch {
            try {
                showHome(browser.home())
                focusItems()
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                heading.text = "首页\n${EngineBrowser.describe(failure)}"
            }
        }
    }

    private fun showHome(entries: List<EngineBrowser.HomeEntry>) {
        homeEntries = entries
        modeItems = null
        downloadEntries = null
        library = null
        series = null
        shown = emptyList()
        heading.text = if (entries.isEmpty()) "首页 · 还没有内容" else "首页"
        itemList.adapter = rows(entries.map { entry ->
            when (entry) {
                is EngineBrowser.HomeEntry.Header -> "—— ${entry.text} ——"
                is EngineBrowser.HomeEntry.Item -> EngineBrowser.caption(entry.item)
                is EngineBrowser.HomeEntry.Card -> buildString {
                    append(entry.card.title)
                    entry.card.year?.let { append(" · ").append(it) }
                    entry.card.rating?.takeIf { it > 0 }?.let { append(" · ★").append("%.1f".format(it)) }
                    append(if (entry.onServer != null) " · 服务器上有" else " · 服务器上没有")
                }
            }
        })
    }

    private fun chooseHome(position: Int) {
        when (val entry = homeEntries?.getOrNull(position)) {
            is EngineBrowser.HomeEntry.Item -> choose(entry.item)
            is EngineBrowser.HomeEntry.Card -> entry.onServer?.let(::choose)
                ?: Toast.makeText(this, "这个服务器上没有《${entry.card.title}》", Toast.LENGTH_SHORT).show()
            else -> Unit
        }
    }

    private fun loadMode(title: String, read: suspend () -> List<MediaItem>) {
        job?.cancel()
        heading.text = "$title · 正在读取…"
        clearItems()
        job = scope.launch {
            try {
                val items = read()
                modeItems = items
                homeEntries = null
                downloadEntries = null
                library = null
                showMode(items, title)
                if (items.isNotEmpty()) focusItems()
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                heading.text = "$title\n${EngineBrowser.describe(failure)}"
            }
        }
    }

    private fun showMode(items: List<MediaItem>, title: String = modeTitle) {
        modeTitle = title
        series = null
        show(items, if (items.isEmpty()) "$title · 没有内容" else "$title · ${items.size} 部")
    }
    private var modeTitle = ""

    private fun search() {
        val query = searchBox.text.toString().trim()
        if (query.isEmpty()) return
        loadMode("搜索「$query」") {
            browser.search(query).also {
                val missed = browser.searchMissed
                if (missed.isNotEmpty()) {
                    android.widget.Toast.makeText(this, "没连上：${missed.joinToString("、")}，结果里没有它们", android.widget.Toast.LENGTH_LONG).show()
                }
            }
        }
    }

    private fun showForm() {
        job?.cancel()
        closePlayer()
        series = null
        library = null
        modeItems = null
        homeEntries = null
        shown = emptyList()
        searchBox.visibility = View.GONE
        browser.signOut()
        libraries = emptyList()
        libraryList.visibility = View.GONE
        libraryList.adapter = null
        clearItems()
        heading.text = ""
        status.text = ""
        form.visibility = View.VISIBLE
        password.requestFocus()
    }

    private fun chooseKind(next: ServerKind) {
        kind = next
        for ((value, button) in kinds) button.isSelected = value == next
        // Plex: a plex.tv/link code, or a plex.tv username and password.
        plexLink.visibility = if (next == ServerKind.PLEX) View.VISIBLE else View.GONE
        username.hint = if (next == ServerKind.PLEX) "plex.tv 用户名（用登录码可不填）" else "用户名"
    }

    private fun layout(): View {
        fun dp(value: Int) = TypedValue.applyDimension(TypedValue.COMPLEX_UNIT_DIP, value.toFloat(), resources.displayMetrics).toInt()
        fun field(hint: String, type: Int) = EditText(this).apply {
            this.hint = hint
            inputType = type
            isSingleLine = true
            setTextColor(Color.WHITE)
            setHintTextColor(0x99FFFFFF.toInt())
            imeOptions = EditorInfo.IME_ACTION_NEXT or EditorInfo.IME_FLAG_NO_EXTRACT_UI
        }
        fun button(caption: String) = Button(this).apply {
            text = caption
            isAllCaps = false
            setTextColor(Color.WHITE)
            setBackgroundResource(R.drawable.home_tab)
        }

        kinds = listOf(ServerKind.EMBY to "Emby", ServerKind.JELLYFIN to "Jellyfin", ServerKind.FNOS to "飞牛影视", ServerKind.PLEX to "Plex")
            .map { (value, caption) -> value to button(caption).apply { setOnClickListener { chooseKind(value) } } }
        address = field("服务器地址", InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_URI)
        username = field("用户名", InputType.TYPE_CLASS_TEXT)
        password = field("密码", InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_PASSWORD).apply {
            imeOptions = EditorInfo.IME_ACTION_DONE or EditorInfo.IME_FLAG_NO_EXTRACT_UI
            setOnEditorActionListener { _, action, _ -> (action == EditorInfo.IME_ACTION_DONE).also { if (it) submit() } }
        }
        signIn = button("登录").apply { setOnClickListener { submit() } }
        plexLink = button("用 plex.tv/link 登录码登录").apply { setOnClickListener { linkPlex() } }
        val savedButton = button("已保存的服务器").apply { setOnClickListener { chooseSaved() } }
        val webDavButton = button("WebDAV 同步").apply { setOnClickListener { openWebDav() } }
        val extras = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            addView(savedButton, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f).apply { marginEnd = dp(8) })
            addView(webDavButton, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
        }
        val danmakuButton = button("弹幕").apply { setOnClickListener { openDanmaku() } }
        val linesButton = button("线路测速").apply { setOnClickListener { openLines() } }
        val forgetButton = button("忘记保存的密码").apply {
            setOnClickListener {
                browser.forgetCurrent()
                password.text.clear()
                status.text = "已删除这台服务器保存的密码和登录状态"
            }
        }
        val extras2 = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            addView(danmakuButton, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f).apply { marginEnd = dp(8) })
            addView(linesButton, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f).apply { marginEnd = dp(8) })
            addView(forgetButton, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
        }
        status = TextView(this).apply { setTextColor(0xFFFFB4A9.toInt()); textSize = 15f }

        val title = TextView(this).apply {
            text = when (mode) {
                Mode.HOME -> "首页"
                Mode.DOWNLOADS -> "下载"
                Mode.LIBRARY -> "媒体服务器"
                Mode.HISTORY -> "观看记录"
                Mode.FAVORITES -> "收藏"
                Mode.SEARCH -> "搜索"
                Mode.SETTINGS -> "设置"
                Mode.PLAY -> "播放"
            }
            textSize = 24f
            setTextColor(Color.WHITE)
        }
        val note = TextView(this).apply {
            text = "地址示例：http://192.168.1.10:8096\n密码加密保存在这台电视的系统密钥库里，下次自动登录。Plex 可以用 plex.tv/link 登录码登录。"
            textSize = 14f
            setTextColor(0xB3FFFFFF.toInt())
        }
        plexLink.visibility = View.GONE
        val kindRow = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            for ((_, button) in kinds) addView(button, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f).apply { marginEnd = dp(8) })
        }
        form = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            for (view in listOf(note, kindRow, address, username, password, signIn, plexLink, extras, extras2, status)) {
                addView(view, LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT).apply { topMargin = dp(10) })
            }
        }
        libraryList = ListView(this).apply {
            visibility = View.GONE
            itemsCanFocus = false
            setOnItemClickListener { _, _, position, _ -> libraries.getOrNull(position)?.let(::open) }
        }
        searchBox = field("片名、拼音或首字母", InputType.TYPE_CLASS_TEXT).apply {
            visibility = View.GONE
            imeOptions = EditorInfo.IME_ACTION_SEARCH or EditorInfo.IME_FLAG_NO_EXTRACT_UI
            setOnEditorActionListener { _, action, _ ->
                (action == EditorInfo.IME_ACTION_SEARCH || action == EditorInfo.IME_ACTION_DONE).also { if (it) search() }
            }
        }
        val left = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            addView(title)
            addView(searchBox, LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT).apply { topMargin = dp(12) })
            addView(form)
            addView(libraryList, LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, 0, 1f).apply { topMargin = dp(12) })
        }
        heading = TextView(this).apply { textSize = 18f; setTextColor(Color.WHITE) }
        itemList = ListView(this).apply {
            setOnItemClickListener { _, _, position, _ ->
                when {
                    downloadEntries != null -> chooseDownload(position)
                    homeEntries != null && series == null -> chooseHome(position)
                    else -> shown.getOrNull(position)?.let(::choose)
                }
            }
            setOnItemLongClickListener { _, _, position, _ ->
                when {
                    downloadEntries != null -> removeDownload(position)
                    homeEntries != null && series == null ->
                        (homeEntries?.getOrNull(position) as? EngineBrowser.HomeEntry.Item)?.item?.let(::offerDownload)
                    else -> shown.getOrNull(position)?.let(::offerDownload)
                }
                true
            }
        }
        posterGrid = PosterGrid(this, PosterLoader(this, scope, browser::posterRequest), browser::captionOf,
            onClick = { position -> shown.getOrNull(position)?.let(::choose) },
            onLongClick = { position -> shown.getOrNull(position)?.let(::offerDownload) },
        ).apply { visibility = View.GONE }
        val right = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            addView(heading)
            addView(itemList, LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, 0, 1f).apply { topMargin = dp(12) })
            addView(posterGrid, LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, 0, 1f).apply { topMargin = dp(12) })
        }
        browse = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            setBackgroundColor(0xFF10131C.toInt())
            setPadding(dp(48), dp(32), dp(48), dp(32))
            gravity = Gravity.TOP
            addView(left, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.MATCH_PARENT, 2f).apply { marginEnd = dp(40) })
            addView(right, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.MATCH_PARENT, 3f))
        }
        video = PlayerView(this).apply {
            visibility = View.GONE
            setBackgroundColor(Color.BLACK)
            isFocusable = true
            useController = false
            setShowBuffering(PlayerView.SHOW_BUFFERING_ALWAYS)
        }
        osd = TvPlayerOsd(this, onClose = { closePlayer() }, onOnlineSubtitles = { openOnlineSubtitles() }) { on ->
            danmaku.visibility = if (on) View.VISIBLE else View.INVISIBLE
        }
        // Under the controller, over the picture.
        danmaku = DanmakuView(this)
        video.overlayFrameLayout?.addView(danmaku, FrameLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT))
        skip = button("跳过片头").apply {
            visibility = View.GONE
            setOnClickListener { skipCurrent() }
            // The stable skip button: a white pill at the bottom right.
            setTextColor(Color.BLACK)
            textSize = 18f
            setPadding(dp(28), 0, dp(28), 0)
            background = android.graphics.drawable.GradientDrawable().apply { setColor(Color.WHITE); cornerRadius = dp(28).toFloat() }
        }
        return FrameLayout(this).apply {
            addView(browse, FrameLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT))
            addView(video, FrameLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT))
            addView(osd, FrameLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT))
            addView(skip, FrameLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT, Gravity.BOTTOM or Gravity.END).apply {
                setMargins(0, 0, dp(48), dp(120))
            })
        }
    }

    private fun rows(captions: List<String>): ArrayAdapter<String> {
        itemList.visibility = View.VISIBLE
        posterGrid.visibility = View.GONE
        return textRows(captions)
    }

    private fun textRows(captions: List<String>) = object : ArrayAdapter<String>(this, android.R.layout.simple_list_item_1, captions) {
        override fun getView(position: Int, convertView: View?, parent: ViewGroup): View =
            (super.getView(position, convertView, parent) as TextView).apply { setTextColor(Color.WHITE) }
    }

    private fun installLogger() {
        if (loggerInstalled) return
        loggerInstalled = true
        // Engine lines carry the method, path and status, never a token.
        setLogger(object : EngineLogger {
            override fun log(level: Level, message: String) {
                when (level) {
                    Level.ERROR -> Log.e(TAG, message)
                    Level.WARN -> Log.w(TAG, message)
                    Level.INFO -> Log.i(TAG, message)
                    Level.DEBUG -> Log.d(TAG, message)
                }
            }
        })
    }

    enum class Mode { HOME, LIBRARY, HISTORY, FAVORITES, SEARCH, SETTINGS, DOWNLOADS, PLAY }

    // ---- 下载（Mode.DOWNLOADS）: the engine's downloader, which keeps going after the page closes. ----

    private val downloadDir: File get() = File(getExternalFilesDir(android.os.Environment.DIRECTORY_MOVIES) ?: filesDir, "Viora")
    private var downloadEntries: List<uniffi.viora_engine.DownloadEntry>? = null

    private fun showDownloads() {
        val downloads = browser.downloads(downloadDir)
        downloads.setListener(object : uniffi.viora_engine.DownloadListener {
            override fun changed() {
                runOnUiThread { if (downloadEntries != null && !isDestroyed) renderDownloads() }
            }
        })
        renderDownloads()
        focusItems()
    }

    private fun renderDownloads() {
        val entries = try { browser.downloads(downloadDir).entries() } catch (failure: Exception) {
            heading.text = "下载\n${EngineBrowser.describe(failure)}"
            return
        }
        downloadEntries = entries
        homeEntries = null
        modeItems = null
        series = null
        heading.text = if (entries.isEmpty()) "下载 · 还没有。在片子上长按确定键可以下载。" else "下载 · ${entries.size} 个（确定：播放 / 暂停 / 继续；长按：删除）"
        val selected = itemList.selectedItemPosition
        itemList.adapter = rows(entries.map(browser::downloadCaption))
        if (selected in entries.indices) itemList.setSelection(selected)
    }

    private fun chooseDownload(position: Int) {
        val entry = downloadEntries?.getOrNull(position) ?: return
        val downloads = browser.downloads(downloadDir)
        when (entry.state) {
            uniffi.viora_engine.DownloadState.DONE -> if (player == null) startPlayer(browser.offline(entry))
            uniffi.viora_engine.DownloadState.QUEUED, uniffi.viora_engine.DownloadState.DOWNLOADING -> downloads.pause(entry.id)
            else -> scope.launch {
                try {
                    browser.resumeDownload(entry, downloadDir)
                } catch (cancelled: CancellationException) {
                    throw cancelled
                } catch (failure: Exception) {
                    Toast.makeText(this@EngineBrowseActivity, EngineBrowser.describe(failure), Toast.LENGTH_LONG).show()
                }
            }
        }
        renderDownloads()
    }

    private fun removeDownload(position: Int) {
        val entry = downloadEntries?.getOrNull(position) ?: return
        AlertDialog.Builder(this)
            .setTitle("删除下载？")
            .setMessage(browser.downloadCaption(entry))
            .setPositiveButton("删除") { _, _ ->
                try { browser.downloads(downloadDir).remove(entry.id) } catch (_: Exception) { }
                renderDownloads()
            }
            .setNegativeButton("取消", null)
            .show()
    }

    /** Measures every line of the current (or last) server and lets the person pick one, or automatic. */
    private fun openLines() {
        if (job?.isActive == true) return
        status.text = "正在测每条线路…"
        job = scope.launch {
            try {
                val (record, lines) = browser.probeServerLines() ?: run {
                    status.text = "先登录一个服务器"
                    return@launch
                }
                status.text = ""
                val labels = listOf("自动（用最快的）" + if (record.activeLineId == null) " · 当前" else "") + lines.map { line ->
                    val speed = line.latencyMs?.let { "$it ms" } ?: "连不上"
                    "${line.name.ifEmpty { line.url }} · $speed" + (if (line.proxied) " · 走反代" else "") +
                        (if (line.id == record.activeLineId) " · 当前" else "")
                }
                AlertDialog.Builder(this@EngineBrowseActivity)
                    .setTitle("线路（${record.name.ifEmpty { record.username }}）")
                    .setItems(labels.toTypedArray()) { _, which ->
                        browser.chooseLine(if (which == 0) null else lines[which - 1].id)
                        browser.lastServer()?.let { saved -> address.setText(saved.address) }
                        resume()
                    }
                    .show()
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                status.text = EngineBrowser.describe(failure)
            }
        }
    }

    /** Long press: play, download (movies and episodes), favorite, watched. */
    private fun offerDownload(item: MediaItem) {
        val playable = item.kind == ItemKind.MOVIE || item.kind == ItemKind.EPISODE
        if (!playable && item.kind != ItemKind.SERIES) return
        val favorite = item.userData?.favorite == true
        val played = item.userData?.played == true
        val actions = buildList<Pair<String, () -> Unit>> {
            add("详情" to { showDetail(item) })
            if (playable) {
                add("播放" to { play(item) })
                add("下载到这台电视" to { startDownload(item) })
            }
            val data = item.userData ?: uniffi.viora_engine.UserData(0L, false, false)
            add((if (favorite) "取消收藏" else "加入收藏") to {
                changeItem(item, item.copy(userData = data.copy(favorite = !favorite)), if (favorite) "已取消收藏" else "已加入收藏") {
                    browser.setFavorite(item, !favorite)
                }
            })
            add((if (played) "标记为未看" else "标记为已看") to {
                changeItem(item, item.copy(userData = data.copy(played = !played, positionMs = 0L)), if (played) "已标记为未看" else "已标记为已看") {
                    browser.setPlayed(item, !played)
                }
            })
        }
        AlertDialog.Builder(this)
            .setTitle(EngineBrowser.caption(item))
            .setItems(actions.map { it.first }.toTypedArray()) { _, which -> actions[which].second() }
            .show()
    }

    private fun showDetail(item: MediaItem) {
        status.text = "正在读取详情…"
        scope.launch {
            try {
                val detail = browser.detail(item)
                status.text = ""
                AlertDialog.Builder(this@EngineBrowseActivity)
                    .setTitle(detail.title)
                    .setMessage(detail.lines.joinToString("\n\n").ifEmpty { "没有更多信息" })
                    .setPositiveButton(if (item.kind == ItemKind.SERIES) "看分集" else "播放") { _, _ -> choose(item) }
                    .setNegativeButton("关闭", null)
                    .show()
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                status.text = EngineBrowser.describe(failure)
            }
        }
    }

    /** One change on the server; the lists then show [updated] (an unfavorited title leaves 收藏). */
    private fun changeItem(item: MediaItem, updated: MediaItem, done: String, change: suspend () -> Unit) {
        scope.launch {
            try {
                change()
                Toast.makeText(this@EngineBrowseActivity, "${EngineBrowser.caption(item)}：$done", Toast.LENGTH_SHORT).show()
                val gone = mode == Mode.FAVORITES && updated.userData?.favorite == false
                fun swap(list: List<MediaItem>) = list.mapNotNull { if (it.id != item.id) it else updated.takeUnless { gone } }
                libraryItems = swap(libraryItems)
                modeItems = modeItems?.let(::swap)
                if (homeEntries == null && downloadEntries == null) {
                    val focused = posterGrid.focusedChild?.let(posterGrid::getChildAdapterPosition) ?: -1
                    show(swap(shown), heading.text.toString())
                    if (focused >= 0) posterGrid.focusAt(focused.coerceAtMost(shown.size - 1))
                }
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                status.text = EngineBrowser.describe(failure)
            }
        }
    }

    private fun startDownload(item: MediaItem) {
        scope.launch {
            try {
                val info = browser.versions(item)
                val source = if (info.sources.size == 1) info.sources[0] else {
                    val choice = kotlinx.coroutines.CompletableDeferred<MediaSource?>()
                    AlertDialog.Builder(this@EngineBrowseActivity)
                        .setTitle("下载哪个版本")
                        .setItems(info.sources.map(EngineBrowser::versionCaption).toTypedArray()) { _, which -> choice.complete(info.sources[which]) }
                        .setOnCancelListener { choice.complete(null) }
                        .show()
                    choice.await() ?: return@launch
                }
                val entry = browser.download(item, info, source, downloadDir)
                Toast.makeText(this@EngineBrowseActivity, "已加入下载：${browser.downloadCaption(entry)}", Toast.LENGTH_SHORT).show()
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                Toast.makeText(this@EngineBrowseActivity, EngineBrowser.describe(failure), Toast.LENGTH_LONG).show()
            }
        }
    }

    // ---- 设置（Mode.SETTINGS）: one dialog per section; leaving the list closes the page. ----

    private fun dp(value: Int) = TypedValue.applyDimension(TypedValue.COMPLEX_UNIT_DIP, value.toFloat(), resources.displayMetrics).toInt()

    private fun input(hint: String, value: String, secret: Boolean = false) = EditText(this).apply {
        this.hint = hint
        setText(value)
        isSingleLine = true
        inputType = if (secret) InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_PASSWORD else InputType.TYPE_CLASS_TEXT
        imeOptions = EditorInfo.IME_ACTION_NEXT or EditorInfo.IME_FLAG_NO_EXTRACT_UI
    }

    private fun column(vararg views: View) = LinearLayout(this).apply {
        orientation = LinearLayout.VERTICAL
        setPadding(dp(24), dp(8), dp(24), 0)
        for (view in views) addView(view)
    }

    private fun form(title: String, body: View, save: () -> String?) {
        AlertDialog.Builder(this)
            .setTitle(title)
            .setView(body)
            .setPositiveButton("保存") { _, _ ->
                val message = try {
                    save() ?: "已保存"
                } catch (failure: Exception) {
                    EngineBrowser.describe(failure)
                }
                Toast.makeText(this, message, Toast.LENGTH_LONG).show()
                openSettings()
            }
            .setNegativeButton("取消") { _, _ -> openSettings() }
            .setOnCancelListener { openSettings() }
            .show()
    }

    private fun openSettings() {
        // One form from the TV settings page: run it, and close when it is done.
        if (handoff && directSetting < 0) return finish()
        val settings = browser.settings
        val kids = settings.parental()
        val sections = listOf(
            "反向代理" to ::editProxy,
            "播放 User-Agent" to ::editUserAgent,
            "TMDB" to ::editTmdb,
            "在线字幕（OpenSubtitles / 射手网）" to ::editSubtitles,
            "外部评分（OMDb / Trakt / MDBList）" to ::editRatings,
            (if (kids.enabled) "儿童模式（已开启，${kids.maxAge} 岁以下）" else "儿童模式") to ::editParental,
            "弹幕" to ::openDanmaku,
            "片头片尾数据源" to ::editSegments,
            "WebDAV 同步" to ::openWebDav,
            "局域网接收配置（手机扫码 / 别的设备发来）" to ::openLanReceive,
            "发送配置到局域网里的设备" to ::openLanSend,
            "检查更新" to ::openUpdate,
        )
        if (handoff) {
            val index = directSetting
            directSetting = -1
            sections.getOrNull(index)?.second?.invoke() ?: finish()
            return
        }
        AlertDialog.Builder(this)
            .setTitle("设置（和稳定版相同的设置，WebDAV 同步会带上）")
            .setItems(sections.map { it.first }.toTypedArray()) { _, which -> sections[which].second() }
            .setOnCancelListener { finish() }
            .setNegativeButton("关闭") { _, _ -> finish() }
            .show()
    }

    /** 检查更新: a latest.json address (none yet for this app), then download, check SHA-256 and install. */
    private fun openUpdate() {
        val version = packageManager.getPackageInfo(packageName, 0).versionName ?: "?"
        val manifest = input("更新地址（latest.json）", browser.updateManifest)
        val beta = CheckBox(this).apply { text = "也接收测试版"; isChecked = browser.updateBeta }
        val note = TextView(this).apply {
            text = "当前版本 $version。新版电视应用还没有正式的发布渠道：GitHub 上的安装包是稳定版（Flutter）应用，" +
                "版本号和包名都不一样，不能拿来更新这个应用。有 latest.json 地址时填在这里。"
            setPadding(0, 0, 0, dp(8))
        }
        AlertDialog.Builder(this)
            .setTitle("检查更新")
            .setView(column(note, manifest, beta))
            .setPositiveButton("检查") { _, _ ->
                browser.updateManifest = manifest.text.toString()
                browser.updateBeta = beta.isChecked
                if (browser.updateManifest.isEmpty()) {
                    status.text = "没有更新地址，没检查"
                    openSettings()
                } else checkUpdate()
            }
            .setNegativeButton("取消") { _, _ -> openSettings() }
            .setOnCancelListener { openSettings() }
            .show()
    }

    private fun checkUpdate() {
        status.text = "正在检查更新…"
        job = scope.launch {
            try {
                val info = browser.checkUpdate(android.os.Build.SUPPORTED_ABIS.firstOrNull())
                if (info == null) {
                    status.text = "已经是最新版"
                    openSettings()
                    return@launch
                }
                status.text = ""
                AlertDialog.Builder(this@EngineBrowseActivity)
                    .setTitle("新版本 ${info.label}")
                    .setMessage(info.notes.ifBlank { "（没有更新说明）" })
                    .setPositiveButton("下载并安装") { _, _ -> installUpdate(info) }
                    .setNegativeButton("以后再说") { _, _ -> openSettings() }
                    .show()
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                status.text = "检查更新失败：" + EngineBrowser.describe(failure)
                openSettings()
            }
        }
    }

    private fun installUpdate(info: uniffi.viora_engine.UpdateInfo) {
        status.text = "正在下载新版本…"
        job = scope.launch {
            try {
                val file = browser.downloadUpdate(info, java.io.File(cacheDir, UpdateFileProvider.DIR)) { received, total ->
                    val text = if (total != null && total > 0) "正在下载新版本… ${received * 100 / total}%" else "正在下载新版本… ${received / 1_048_576} MB"
                    runOnUiThread { status.text = text }
                }
                status.text = "下载完成，校验通过"
                if (android.os.Build.VERSION.SDK_INT >= 26 && !packageManager.canRequestPackageInstalls()) {
                    status.text = "先在系统设置里允许 Viora 安装应用，再点一次检查更新"
                    startActivity(Intent(android.provider.Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES,
                        android.net.Uri.parse("package:$packageName")))
                    return@launch
                }
                startActivity(Intent(Intent.ACTION_VIEW)
                    .setDataAndType(UpdateFileProvider.uri(this@EngineBrowseActivity, file.name), UpdateFileProvider.APK_TYPE)
                    .addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_ACTIVITY_NEW_TASK))
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                status.text = "更新失败：" + EngineBrowser.describe(failure)
            }
        }
    }

    private fun editProxy() {
        val base = input("完整地址，例如 https://proxy.example.com/proxy/（留空不用）", browser.settings.proxyBase)
        form("反向代理", column(base)) { browser.settings.proxyBase = base.text.toString(); null }
    }

    private fun editUserAgent() {
        val ua = input("留空用 Viora 自己的", browser.settings.userAgent)
        form("播放 User-Agent", column(ua)) { browser.settings.userAgent = ua.text.toString(); null }
    }

    private fun editTmdb() {
        val current = browser.settings.tmdb
        val key = input("TMDB API Key（v3 或 v4 读访问令牌；留空用内置的）", current.apiKey, secret = true)
        val proxy = CheckBox(this).apply { text = "通过反向代理访问 TMDB"; isChecked = current.useProxy }
        form("TMDB", column(key, proxy)) {
            browser.settings.tmdb = EngineSettings.Tmdb(key.text.toString(), proxy.isChecked)
            null
        }
    }

    private fun editSubtitles() {
        val current = browser.settings.subtitles
        val user = input("OpenSubtitles 用户名", current.osUsername)
        val pass = input("OpenSubtitles 密码", current.osPassword, secret = true)
        val assrt = input("射手网 token", current.assrtToken, secret = true)
        form("在线字幕", column(user, pass, assrt)) {
            browser.settings.subtitles = EngineSettings.Subtitles(user.text.toString(), pass.text.toString(), assrt.text.toString())
            null
        }
    }

    private fun editRatings() {
        val keys = browser.settings.ratingKeys()
        val fields = EngineSettings.RATING_IDS.map { (id, _) ->
            id to input("${id.uppercase()} Key（留空用内置的）", keys[id].orEmpty(), secret = true)
        }
        val sync = CheckBox(this).apply { text = "同步时带上这些 Key"; isChecked = browser.settings.ratingsSyncKeys() }
        form("外部评分", column(*fields.map { it.second }.toTypedArray(), sync)) {
            browser.settings.saveRatings(fields.associate { (id, field) -> id to field.text.toString() }, sync.isChecked)
            null
        }
    }

    /** Open while the dialog is: a phone page and an entry other Viora apps send to. */
    private fun openLanReceive() {
        val text = TextView(this).apply { textSize = 18f; setPadding(dp(24), dp(12), dp(24), dp(12)) }
        var receiver: uniffi.viora_engine.LanReceiver? = null
        fun render() {
            val r = receiver ?: return
            text.text = if (!r.isRunning()) {
                if (r.closedByTimeout()) "5 分钟没有操作，已自动关闭" else "已关闭"
            } else buildString {
                append("配对码  ").append(r.code()).append("\n\n")
                val url = r.url()
                if (url != null) append("手机和电视连同一个网络，用手机浏览器打开：\n").append(url).append("\n\n")
                else append("没找到这台设备的局域网地址，确认已连上 Wi‑Fi 或网线。\n\n")
                append("也可以在电脑或另一台电视的 Viora 里选「发送配置」，找到这台后输入配对码。")
            }
        }
        val dialog = AlertDialog.Builder(this)
            .setTitle("接收配置")
            .setView(text)
            .setNegativeButton("关闭", null)
            .setOnDismissListener { receiver?.stop() }
            .show()
        text.text = "正在打开…"
        scope.launch {
            try {
                receiver = browser.lanReceive(
                    changed = { runOnUiThread { render() } },
                    imported = { summary -> runOnUiThread { Toast.makeText(this@EngineBrowseActivity, summary, Toast.LENGTH_LONG).show() } },
                )
                if (!dialog.isShowing) receiver?.stop() else render()
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                text.text = EngineBrowser.lanMessage(failure)
            }
        }
    }

    /** Finds devices with 接收配置 open (or takes an address), then sends with their code. */
    private fun openLanSend() {
        val busy = AlertDialog.Builder(this).setTitle("发送配置").setMessage("正在找局域网里开着「接收配置」的设备…")
            .setNegativeButton("取消", null).show()
        scope.launch {
            val found = runCatching { browser.lanDiscover() }.getOrDefault(emptyList())
            if (!busy.isShowing) return@launch
            busy.dismiss()
            val labels = found.map { "${it.name} · ${it.host}" } + "手动输入地址…"
            AlertDialog.Builder(this@EngineBrowseActivity)
                .setTitle(if (found.isEmpty()) "没找到设备（对方要先打开「接收配置」）" else "发送到")
                .setItems(labels.toTypedArray()) { _, which ->
                    val target = found.getOrNull(which)
                    val address = input("对方的地址，例如 192.168.1.20", "")
                    val code = input("对方屏幕上的 4 位配对码", "").apply { inputType = InputType.TYPE_CLASS_NUMBER }
                    val fields = if (target == null) column(address, code) else column(code)
                    form("发送到${target?.name ?: "这台设备"}", fields) {
                        val where = target?.let { "${it.host}:${it.port}" } ?: address.text.toString()
                        scope.launch {
                            val message = try {
                                "已发送：" + browser.lanSend(where, code.text.toString())
                            } catch (cancelled: CancellationException) {
                                throw cancelled
                            } catch (failure: Exception) {
                                EngineBrowser.lanMessage(failure)
                            }
                            Toast.makeText(this@EngineBrowseActivity, message, Toast.LENGTH_LONG).show()
                        }
                        "正在发送…"
                    }
                }
                .setNegativeButton("取消", null)
                .show()
        }
    }

    /** 片头片尾: which databases, in which order, their keys; server markers and chapter names. */
    private fun editSegments() {
        val settings = browser.settings
        val current = settings.segments()
        val order = current.sources.toMutableList()
        val boxes = order.associate { it.id to CheckBox(this).apply { isChecked = it.enabled } }.toMutableMap()
        val keys = order.associate { it.id to input("${it.label} 个人 Key（可不填）", it.apiKey, secret = true) }
        val list = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL }
        fun render() {
            list.removeAllViews()
            order.forEachIndexed { index, source ->
                val box = boxes.getValue(source.id).apply { text = "${index + 1}. ${source.label}" }
                (box.parent as? ViewGroup)?.removeView(box)
                val up = android.widget.Button(this).apply {
                    text = "上移"
                    isEnabled = index > 0
                    setOnClickListener {
                        java.util.Collections.swap(order, index, index - 1)
                        render()
                        boxes.getValue(source.id).requestFocus()
                    }
                }
                list.addView(LinearLayout(this).apply {
                    orientation = LinearLayout.HORIZONTAL
                    addView(box, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
                    addView(up)
                })
            }
        }
        render()
        val markers = CheckBox(this).apply { text = "先用媒体服务器自带的标记（优先级最高）"; isChecked = current.serverMarkers }
        val chapters = CheckBox(this).apply { text = "都没有时按章节名识别（OP / ED / 片头 / 片尾）"; isChecked = current.chapterNames }
        val proxy = CheckBox(this).apply {
            text = if (settings.proxyBase.isEmpty()) "经反向代理访问（先在「反向代理」里填地址）" else "经反向代理访问"
            isChecked = current.useProxy
        }
        val note = TextView(this).apply { text = "从上到下依次查询，查到就停。"; textSize = 13f }
        val scroll = android.widget.ScrollView(this).apply {
            addView(column(note, markers, list, *keys.values.toTypedArray(), chapters, proxy))
        }
        form("片头片尾数据源", scroll) {
            settings.saveSegments(EngineSettings.Segments(
                order.map { it.copy(enabled = boxes.getValue(it.id).isChecked, apiKey = keys.getValue(it.id).text.toString()) },
                markers.isChecked, chapters.isChecked, proxy.isChecked,
            ))
            "片头片尾设置已保存"
        }
    }

    private fun editParental() {
        val settings = browser.settings
        val current = settings.parental()
        if (current.enabled) {
            val pin = input("输入 4 位 PIN 退出儿童模式", "", secret = true)
            form("退出儿童模式", column(pin)) {
                if (settings.disableParental(pin.text.toString())) "已退出儿童模式" else "PIN 不对，儿童模式仍然开启"
            }
            return
        }
        val ages = listOf(7, 12, 16)
        val age = android.widget.Spinner(this).apply {
            adapter = ArrayAdapter(this@EngineBrowseActivity, android.R.layout.simple_spinner_dropdown_item, ages.map { "$it 岁以下" })
            setSelection(ages.indexOf(current.maxAge).coerceAtLeast(0))
        }
        val unrated = CheckBox(this).apply { text = "没有分级的片子也隐藏"; isChecked = current.blockUnrated }
        val pin = input("设一个 4 位 PIN（退出时要输入）", "", secret = true)
        form("开启儿童模式", column(age, unrated, pin)) {
            settings.enableParental(ages[age.selectedItemPosition], pin.text.toString(), unrated.isChecked)
            "儿童模式已开启"
        }
    }

    companion object {
        /** Intent extra: a [Mode] name; 资源库 when missing. */
        const val MODE = "com.viora.nativeplayer.tv.engine.MODE"
        /** Mode.PLAY: the title to play, and the saved server it is on. */
        const val ITEM_ID = "com.viora.nativeplayer.tv.engine.ITEM_ID"
        const val SERVER_ID = "com.viora.nativeplayer.tv.engine.SERVER_ID"
        /** Mode.PLAY: a finished download to play instead. */
        const val DOWNLOAD_ID = "com.viora.nativeplayer.tv.engine.DOWNLOAD_ID"
        /** Mode.SETTINGS: open this one form (index in the settings list) and close after it. */
        const val SETTING = "com.viora.nativeplayer.tv.engine.SETTING"
        /** Debug: save a picture of the player for CI. */
        const val SHOTS = "com.viora.nativeplayer.tv.engine.SHOTS"
        private const val TAG = "VioraEngine"
        private const val REPORT_EVERY_MS = 10_000L
        private const val SEGMENT_CHECK_MS = 500L
        private const val PIN_POLL_MS = 2_000L
        private const val PIN_WAIT_MS = 5 * 60_000L
        @Volatile private var loggerInstalled = false
    }
}
