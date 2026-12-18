package com.viora.nativeplayer.tv

import android.content.Intent
import android.content.pm.ApplicationInfo
import android.os.Bundle
import android.view.View
import android.widget.Button
import android.widget.LinearLayout
import android.widget.TextView
import android.widget.Toast
import androidx.activity.ComponentActivity
import androidx.activity.addCallback
import androidx.activity.result.contract.ActivityResultContracts
import androidx.media3.common.util.UnstableApi
import java.security.cert.X509Certificate
import java.util.concurrent.Executors

@androidx.annotation.OptIn(UnstableApi::class)
internal object FixtureCatalogPlayback {
    private val pending = FixtureActionSlot("com.viora.fixture.play.", OfflinePlayback::closeScoped)

    fun offer(owner: Any, provider: HttpsProvider, receipt: HttpsProvider.PlaybackReceipt,
        caption: FixtureCatalogCaption? = null,
    ): String {
        val transport = FixtureMediaSource(provider, receipt)
        return try {
            pending.offer(owner, OfflinePlayback(FixtureMediaSource.URI, transport.mediaSource(caption)) {
                provider.finishCatalogPlayback(receipt)
                transport.close()
            })
        } catch (failure: RuntimeException) {
            transport.close()
            throw failure
        }
    }

    fun take(action: String?) = pending.take(action)
    fun cancel(owner: Any) = pending.cancel(owner)
}

/** An opt-in Debug fixture only. Uses the same TV shell layout and player. */
@androidx.annotation.OptIn(UnstableApi::class)
class FixtureCatalogActivity : ComponentActivity() {
    private class OptIn(
        val port: Int, val ca: X509Certificate, val verifiedMedia: Boolean, val resume: Boolean, val caption: Boolean,
    )
    private class Hosted(val launch: OptIn, val lease: CatalogPortal.DetailLease)

    companion object {
        private val launcher = FixtureActionSlot<OptIn>("com.viora.fixture.catalog.")
        private val hostedDetail = FixtureActionSlot<Hosted>("com.viora.fixture.catalog.detail.")

        internal fun checkFixtureAnchor(port: Int, ca: X509Certificate) {
            require(port in 1_024..65_535 && ca.basicConstraints >= 0 && ca.encoded.size <= 4_096)
            ca.checkValidity()
        }

        internal fun offerHostedDetail(
            owner: MainActivity, port: Int, ca: X509Certificate, lease: CatalogPortal.DetailLease,
        ): String = hostedDetail.offer(owner,
            Hosted(OptIn(port, ca, verifiedMedia = true, resume = false, caption = false), lease))

        internal fun cancelHostedDetail(owner: MainActivity) = hostedDetail.cancel(owner)

        @androidx.annotation.VisibleForTesting
        @JvmStatic fun prepareFixtureLaunch(port: Int, ca: X509Certificate, verifiedMedia: Boolean): String {
            return prepareLaunch(port, ca, verifiedMedia, resume = false)
        }

        @androidx.annotation.VisibleForTesting
        @JvmStatic fun prepareFixtureResumeLaunch(port: Int, ca: X509Certificate): String =
            prepareLaunch(port, ca, verifiedMedia = true, resume = true)

        @JvmStatic fun prepareFixtureCaptionLaunch(port: Int, ca: X509Certificate): String =
            prepareLaunch(port, ca, verifiedMedia = true, resume = false, caption = true)

        private fun prepareLaunch(port: Int, ca: X509Certificate, verifiedMedia: Boolean, resume: Boolean,
            caption: Boolean = false,
        ): String {
            checkFixtureAnchor(port, ca)
            return launcher.offer(launcher, OptIn(port, ca, verifiedMedia, resume, caption))
        }
    }

    private enum class Page { VERIFY, CONFIRM, VIEWS, ITEMS, VERSIONS, RESUME, CAPTION }
    private class Row(val title: String, val key: Any, val select: () -> Unit)

    private val worker = Executors.newSingleThreadExecutor { task -> Thread(task, "viora-fixture-catalog") }
    private var provider: HttpsProvider? = null
    private var hostedProbe: HttpsProvider.Discovery? = null
    private var hostedLease: CatalogPortal.DetailLease? = null
    private var verifiedMedia = false
    private var resume = false
    private var offerCaption = false
    private var captionReceipt: HttpsProvider.PlaybackReceipt? = null
    private var resumeReceipt: HttpsProvider.PlaybackReceipt? = null
    private lateinit var list: LinearLayout
    private lateinit var title: TextView
    private lateinit var status: TextView
    private var quietEpoch = 0
    private var busy = false
    private var page = Page.VIEWS
    private var views = emptyList<HttpsProvider.View>()
    private var items = emptyList<HttpsProvider.Item>()
    private var view: HttpsProvider.View? = null
    private var item: HttpsProvider.Item? = null

    private val player = registerForActivityResult(ActivityResultContracts.StartActivityForResult()) {
        busy = false
        FixtureCatalogPlayback.cancel(this)
        FixtureResumeLaunch.cancel(this)
        resumeReceipt = null
        captionReceipt = null
        if (!isFinishing && !isDestroyed && provider != null) renderItems()
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        val host = if (intent.data == null && intent.extras?.isEmpty != false)
            hostedDetail.take(intent.action) else null
        val launch = host?.launch ?: launcher.take(intent.action)
        if (launch == null || (applicationInfo.flags and ApplicationInfo.FLAG_DEBUGGABLE) == 0) {
            finish()
            return
        }
        setContentView(R.layout.home)
        findViewById<View>(R.id.home_actions).visibility = View.GONE
        findViewById<View>(R.id.local_library_scroll).visibility = View.VISIBLE
        list = findViewById(R.id.local_library_items)
        title = findViewById(R.id.home_title)
        status = findViewById(R.id.status)
        title.text = "试验片库"
        onBackPressedDispatcher.addCallback(this) {
            if (busy) {
                finish()
                return@addCallback
            }
            when (page) {
                Page.VERIFY, Page.CONFIRM, Page.VIEWS -> finish()
                Page.ITEMS -> renderViews()
                Page.VERSIONS -> renderItems()
                Page.CAPTION -> {
                    captionReceipt?.let { provider?.finishCatalogPlayback(it) }
                    captionReceipt = null
                    renderItems()
                }
                Page.RESUME -> {
                    resumeReceipt?.let { provider?.finishCatalogPlayback(it) }
                    resumeReceipt = null
                    renderItems()
                }
            }
        }
        verifiedMedia = launch.verifiedMedia
        resume = launch.resume
        offerCaption = launch.caption
        if (host != null) {
            if (!host.lease.claim {
                    retireTransport()
                    finish()
                }) {
                finish()
                return
            }
            hostedLease = host.lease
            renderHostedVerification(launch)
            return
        }
        val bound = HttpsProvider("fixture-tv-decoder",
            fixture = HttpsProvider.Loopback(launch.port, launch.ca, launch.verifiedMedia, launch.caption))
        provider = bound
        read({
            val discovered = bound.discover("https://127.0.0.1:${launch.port}/fixture", 1)
            val session = bound.login(discovered, "fixture-user-tv", "fixture-password-tv".toCharArray())
            bound.catalogViews(session)
        }) {
            views = it
            renderViews()
        }
    }

    private fun renderHostedVerification(launch: OptIn) {
        page = Page.VERIFY
        val verify = Any()
        display("模拟 HTTPS 片库", listOf(Row("验证模拟服务", verify) {
            if (page != Page.VERIFY || provider != null) return@Row
            val bound = HttpsProvider.hostedCatalog(launch.port, launch.ca)
            provider = bound
            read({ bound.discoverHostedCatalog() }) { probe ->
                hostedProbe = probe
                page = Page.CONFIRM
                val confirm = Any()
                display("模拟服务已验证", listOf(Row("确认使用合成账号登录", confirm) {
                    if (page != Page.CONFIRM || hostedProbe !== probe) return@Row
                    hostedProbe = null
                    read({ bound.confirmHostedCatalog(probe) }) {
                        views = it
                        renderViews()
                    }
                }), confirm)
            }
        }), verify)
    }

    @androidx.annotation.VisibleForTesting
    @JvmName("hostedAuthWaiting")
    internal fun hostedAuthWaiting(confirmedProbe: Boolean): Boolean =
        hostedLease != null && !busy && if (confirmedProbe) page == Page.CONFIRM && hostedProbe != null
        else page == Page.VERIFY && provider == null && hostedProbe == null

    private fun renderViews() {
        page = Page.VIEWS
        display("试验片库", views.map { selected ->
            Row(selected.title, selected) {
                val bound = provider ?: return@Row
                read({ bound.catalogItems(selected) }) {
                    view = selected
                    items = it
                    item = null
                    renderItems()
                }
            }
        }, view)
    }

    private fun renderItems() {
        page = Page.ITEMS
        display(view?.title ?: "试验片库", items.map { picked ->
            Row(picked.title, picked) {
                val bound = provider ?: return@Row
                item = picked
                if (picked.kind != "Movie") {
                    status.text = "此试验仅支持电影"
                    return@Row
                }
                read({ bound.catalogSources(picked) }, ::renderVersions)
            }
        }, item)
    }

    private fun renderVersions(choices: List<HttpsProvider.Version>) {
        page = Page.VERSIONS
        display("选择版本", choices.map { choice ->
            Row(choice.title, choice) {
                val bound = provider ?: return@Row
                if (resume) {
                    read({ bound.catalogPlayback(choice) }) { renderResume(it) }
                    return@Row
                }
                val capture = verifiedMedia
                read({
                    bound.catalogPlayback(choice).also { if (capture) bound.captureFixtureRepresentation(it) }
                }) { receipt ->
                    if (offerCaption && bound.hasFixtureCaption(receipt)) renderCaptionChoice(bound, receipt)
                    else launchCatalogPlayer(bound, receipt, null)
                }
            }
        }, null)
    }

    private fun renderCaptionChoice(bound: HttpsProvider, receipt: HttpsProvider.PlaybackReceipt) {
        captionReceipt = receipt
        page = Page.CAPTION
        val skip = Any()
        display("试验外挂字幕", listOf(
            Row("不加载外挂字幕", skip) {
                if (captionReceipt === receipt && page == Page.CAPTION) launchCatalogPlayer(bound, receipt, null)
            },
            Row("加载试验外挂字幕", Any()) {
                if (captionReceipt === receipt && page == Page.CAPTION) read({ CaptionTry(bound.readFixtureCaption(receipt)) }) {
                    if (captionReceipt !== receipt || page != Page.CAPTION) return@read
                    if (it.caption == null) Toast.makeText(this, "试验外挂字幕不可用，继续播放视频", Toast.LENGTH_SHORT).show()
                    launchCatalogPlayer(bound, receipt, it.caption)
                }
            },
        ), skip)
    }

    private class CaptionTry(val caption: FixtureCatalogCaption?)

    private fun launchCatalogPlayer(bound: HttpsProvider, receipt: HttpsProvider.PlaybackReceipt,
        caption: FixtureCatalogCaption?,
    ) {
        captionReceipt = null
        try {
            val action = FixtureCatalogPlayback.offer(this, bound, receipt, caption)
            // No duplicate activation while Android opens/returns the player.
            busy = true
            player.launch(Intent(this, PlaybackActivity::class.java).setAction(action))
        } catch (_: RuntimeException) {
            busy = false
            FixtureCatalogPlayback.cancel(this)
            bound.finishCatalogPlayback(receipt)
            renderItems()
            status.text = "无法启动试验播放器"
        }
    }

    private sealed interface ResumeDecision {
        data class Launch(val start: FixtureResumeStart) : ResumeDecision
        data class Refused(val label: String) : ResumeDecision
    }

    var resumeDispatchCount: Int = 0
        private set

    fun resumeChoiceFocused(slot: Int): Boolean {
        val control = list.getChildAt(slot)
        return page == Page.RESUME && resumeReceipt != null && !busy &&
            hasWindowFocus() && control != null && control === currentFocus &&
            control.isShown && control.isEnabled && control.isAttachedToWindow
    }

    fun smokeResumeChoiceState(): String =
        "page=$page busy=$busy window=${hasWindowFocus()} receipt=${resumeReceipt != null} " +
            "focused=${list.indexOfChild(currentFocus)} dispatches=$resumeDispatchCount"

    private fun renderResume(receipt: HttpsProvider.PlaybackReceipt) {
        resumeReceipt = receipt
        page = Page.RESUME
        val resumeKey = Any()
        display("播放方式", listOf(
            Row("继续观看", resumeKey) { chooseResume(receipt, continueWatching = true) },
            Row("从头播放", Any()) { chooseResume(receipt, continueWatching = false) },
        ), resumeKey)
    }

    private fun chooseResume(receipt: HttpsProvider.PlaybackReceipt, continueWatching: Boolean) {
        val bound = provider ?: return
        if (resumeReceipt !== receipt || page != Page.RESUME || busy || isFinishing || isDestroyed) return
        ++resumeDispatchCount
        read({
            try {
                val start = if (continueWatching) when (val progress = bound.observeFixtureProgress(receipt)) {
                    ObservedProgress.ExplicitStart -> return@read ResumeDecision.Refused("已在开头，未开始播放")
                    ObservedProgress.Unavailable -> return@read ResumeDecision.Refused("没有续播记录，未开始播放")
                    is ObservedProgress.PositiveTicks -> FixtureResumeStart.Continue(progress.ticks)
                } else FixtureResumeStart.Head
                bound.captureFixtureRepresentation(receipt)
                ResumeDecision.Launch(start)
            } catch (failure: ProviderFailure) {
                ResumeDecision.Refused(if (failure.problem == Problem.REJECTED)
                    "验证已失效，未开始播放" else "无法读取续播记录，未开始播放")
            }
        }) { decision ->
            when (decision) {
                is ResumeDecision.Refused -> {
                    bound.finishCatalogPlayback(receipt)
                    resumeReceipt = null
                    renderItems()
                    status.text = decision.label
                }
                is ResumeDecision.Launch -> {
                    try {
                        val action = FixtureResumeLaunch.offer(this, bound, receipt, decision.start)
                        busy = true
                        player.launch(Intent(this, FixtureResumeActivity::class.java).setAction(action))
                    } catch (_: RuntimeException) {
                        busy = false
                        FixtureResumeLaunch.cancel(this)
                        bound.finishCatalogPlayback(receipt)
                        resumeReceipt = null
                        renderItems()
                        status.text = "无法启动试验播放器"
                    }
                }
            }
        }
    }

    private fun display(heading: String, rows: List<Row>, anchor: Any?) {
        title.text = heading
        list.removeAllViews()
        status.text = if (rows.isEmpty()) "没有可选内容" else ""
        // Use the shell's existing TV row drawable, spacing and vertical focus behavior.
        val controls = rows.map { row ->
            Button(this).apply {
                id = View.generateViewId()
                text = row.title
                tag = row.key // opaque handle, not ID or URL
                isAllCaps = false
                isFocusableInTouchMode = true
                setTextColor(-1)
                setBackgroundResource(R.drawable.home_tab)
                setOnClickListener { if (!busy) row.select() }
                list.addView(this)
            }
        }
        controls.forEachIndexed { index, button ->
            button.nextFocusLeftId = button.id
            button.nextFocusRightId = button.id
            button.nextFocusUpId = controls.getOrNull(index - 1)?.id ?: button.id
            button.nextFocusDownId = controls.getOrNull(index + 1)?.id ?: button.id
        }
        controls.getOrNull(fixtureFocusIndex(rows.map(Row::key), anchor))?.requestFocus()
    }

    private fun <T : Any> read(action: () -> T, accept: (T) -> Unit) {
        if (busy || isFinishing || isDestroyed) return
        busy = true
        val token = ++quietEpoch
        status.text = "正在读取…"
        worker.execute {
            val result = runCatching(action)
            runOnUiThread {
                if (quietEpoch != token || isDestroyed || isFinishing) return@runOnUiThread
                busy = false
                result.onSuccess(accept).onFailure {
                    // Keep failed and empty separate; no partial rows and no
                    // fallback. Stale labels can no longer be selected.
                    list.removeAllViews()
                    status.text = "读取失败，请返回后重新启动试验"
                }
            }
        }
    }

    private fun retireTransport() {
        ++quietEpoch
        hostedProbe = null
        provider?.close()
        provider = null
        FixtureCatalogPlayback.cancel(this)
        FixtureResumeLaunch.cancel(this)
    }

    override fun onDestroy() {
        hostedLease?.disarm()
        hostedLease = null
        retireTransport()
        worker.shutdownNow()
        super.onDestroy()
    }
}
