package com.viora.nativeplayer.tv

import android.content.Intent
import android.content.pm.ApplicationInfo
import android.os.Bundle
import android.view.View
import android.widget.Button
import android.widget.LinearLayout
import android.widget.TextView
import androidx.activity.ComponentActivity
import androidx.activity.addCallback
import androidx.activity.result.contract.ActivityResultContracts
import androidx.media3.common.util.UnstableApi
import java.security.cert.X509Certificate
import java.util.concurrent.Executors

@androidx.annotation.OptIn(UnstableApi::class)
internal object FixtureCatalogPlayback {
    private val pending = FixtureActionSlot("com.viora.fixture.play.", OfflinePlayback::closeScoped)

    fun offer(owner: Any, provider: HttpsProvider, receipt: HttpsProvider.PlaybackReceipt): String {
        val transport = FixtureMediaSource(provider, receipt)
        return try {
            pending.offer(owner, OfflinePlayback(FixtureMediaSource.URI, transport.mediaSource()) {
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
    private class OptIn(val port: Int, val ca: X509Certificate, val verifiedMedia: Boolean)
    companion object {
        private val launcher = FixtureActionSlot<OptIn>("com.viora.fixture.catalog.")

        @androidx.annotation.VisibleForTesting
        @JvmStatic fun prepareFixtureLaunch(port: Int, ca: X509Certificate, verifiedMedia: Boolean): String {
            require(port in 1_024..65_535 && ca.basicConstraints >= 0 && ca.encoded.size <= 4_096)
            ca.checkValidity()
            return launcher.offer(launcher, OptIn(port, ca, verifiedMedia))
        }
    }

    private enum class Page { VIEWS, ITEMS, VERSIONS }
    private class Row(val title: String, val key: Any, val select: () -> Unit)

    private val worker = Executors.newSingleThreadExecutor { task -> Thread(task, "viora-fixture-catalog") }
    private var provider: HttpsProvider? = null
    private var verifiedMedia = false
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
        if (!isFinishing && !isDestroyed && provider != null) renderItems()
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        val launch = launcher.take(intent.action)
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
                Page.VIEWS -> finish()
                Page.ITEMS -> renderViews()
                Page.VERSIONS -> renderItems()
            }
        }
        verifiedMedia = launch.verifiedMedia
        val bound = HttpsProvider("fixture-tv-decoder",
            fixture = HttpsProvider.Loopback(launch.port, launch.ca, launch.verifiedMedia))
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
                val capture = verifiedMedia
                read({
                    bound.catalogPlayback(choice).also { if (capture) bound.captureFixtureRepresentation(it) }
                }) { receipt ->
                    try {
                        val action = FixtureCatalogPlayback.offer(this, bound, receipt)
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
            }
        }, null)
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

    override fun onDestroy() {
        ++quietEpoch
        provider?.close()
        provider = null
        FixtureCatalogPlayback.cancel(this)
        worker.shutdownNow()
        super.onDestroy()
    }
}
