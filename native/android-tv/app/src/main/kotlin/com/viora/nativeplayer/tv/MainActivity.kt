package com.viora.nativeplayer.tv

import android.content.ActivityNotFoundException
import android.content.Intent
import android.net.Uri
import android.os.Bundle
import android.os.Environment
import android.os.Handler
import android.os.Looper
import android.os.SystemClock
import android.provider.OpenableColumns
import android.view.KeyEvent
import android.view.View
import android.util.TypedValue
import android.widget.Button
import android.widget.LinearLayout
import android.widget.TextView
import android.widget.Toast
import androidx.activity.ComponentActivity
import androidx.activity.addCallback
import androidx.activity.result.ActivityResultLauncher
import androidx.activity.result.contract.ActivityResultContracts
import androidx.core.view.ViewCompat
import androidx.core.view.WindowInsetsCompat
import java.io.File
import java.text.DateFormat
import java.util.Date
import java.util.concurrent.Executors
import kotlin.math.roundToInt

class MainActivity : ComponentActivity() {
    @get:JvmName("offlineDownloads")
    internal val offlineDownloads = OfflineDownloads(this)

    internal fun refreshOfflineDownloads() {
        if (selection == TvShellPage.DOWNLOADS) {
            tabs[selection]?.requestFocus()
            showPage(selection)
        }
    }

    // In-process test binding only. Never take an endpoint from the exported launcher or snapshot.
    private var previewLibrary: PreviewLibrary? = null

    @androidx.annotation.VisibleForTesting
    @JvmName("bindPreviewLibrary")
    internal fun bindPreviewLibrary(library: PreviewLibrary?) {
        // A rebind is a new scope even when a fixture reuses its object or port.
        if (selection == TvShellPage.SEARCH) tabs[selection]?.requestFocus()
        catalogSearch.replace(null)
        previewLibrary = library
        previewPlaying = null
        previewLaunch = null
        if (previewCatalogOpen) closePreviewCatalog(restoreEntryFocus = previewItems.hasFocus())
        if (selection == TvShellPage.HISTORY || selection == TvShellPage.FAVORITES || selection == TvShellPage.SEARCH) {
            if (previewItems.hasFocus() || favoriteShelf?.hasFocus() == true) tabs[selection]?.requestFocus()
            showPage(selection)
        }
    }

    // A fixture login replaces its previous ticket. Never let a later page login
    // overtake a pending stop or let a cancelled page invalidate the new ticket.
    private val previewWorker = Executors.newSingleThreadExecutor { Thread(it, "viora-preview") }
    private val catalogSearch = CatalogSearch(this, previewWorker)
    private var previewReading = false

    @Volatile private var previewLaunch: Any? = null
    private var previewPlaying: PreviewMovie? = null
    private var previewStopBusy = false
    private val previewPlayer = registerForActivityResult(ActivityResultContracts.StartActivityForResult()) { result ->
        val movie = previewPlaying
        previewPlaying = null
        val position = result.data?.getLongExtra(PREVIEW_STOP_POSITION_MS, -1L) ?: -1L
        if (movie != null && previewCatalogEnabled && result.resultCode == RESULT_OK && position > 0L) {
            previewStopBusy = true
            previewWorker.execute {
                try {
                    movie.reportStopped(position)
                } finally {
                    runOnUiThread { previewStopBusy = false }
                }
            }
            if (selection == TvShellPage.HISTORY) previewLibrary?.let(::refreshHistory)
        } else if (movie != null) {
            android.util.Log.w("VioraTV", "preview_stop_result_skipped result=${result.resultCode}")
        }
    }
    @Volatile private var previewEpoch = 0
    private var previewCatalogOpen = false
    private val previewCatalogEnabled: Boolean
        get() = (applicationInfo.flags and android.content.pm.ApplicationInfo.FLAG_DEBUGGABLE) != 0 &&
            intent.getBooleanExtra(PREVIEW_CATALOG_EXTRA, false)

    private val back = TvBack()
    private var exitHint: Toast? = null
    private lateinit var status: TextView
    private val tabs = linkedMapOf<TvShellPage, Button>()
    private val main = Handler(Looper.getMainLooper())
    private var selection = TvShellPage.HOME
    private var focusPreview: Runnable? = null
    private val clockTick = object : Runnable {
        override fun run() {
            findViewById<TextView>(R.id.home_clock).text = DateFormat.getTimeInstance(DateFormat.SHORT).format(Date())
            main.postDelayed(this, 10_000)
        }
    }
    private var rememberedContent = R.id.open
    private var settingsStatus = R.string.playback_setting_loading
    private var settingsFocus: Button? = null
    private var paintImportedSeek: ((Int) -> Unit)? = null
    private val seekImport = SeekStepImport(this, { selection == TvShellPage.SETTINGS }, { message ->
        settingsStatus = message
        if (selection == TvShellPage.SETTINGS) status.setText(message)
    }, { seconds -> paintImportedSeek?.invoke(seconds) })
    private val library = LocalVideoLibrary<Uri>()
    private lateinit var providerDraftEntry: Button
    /** Opens the media-server page (Rust engine) for the current tab. */
    private lateinit var serverEntry: Button
    private val providerDrafts = ProviderDraftsPanel(this) {
        selection == TvShellPage.LIBRARY && !previewCatalogOpen && readOnlyOpener == null
    }
    private var readOnlyCatalog: ReadOnlyLibraryPage? = null
    private var readOnlyEntries: List<View> = emptyList()
    private var readOnlyOpener: View? = null
    private var readOnlyFocus: View? = null
    private var libraryPickerBusy = false
    private var libraryMessage = R.string.local_library_scope
    private var libraryFocus: View? = null
    private var previewFocus: View? = null
    private var favoriteShelf: FavoriteShelf? = null
    private val libraryItems: LinearLayout get() = findViewById(R.id.local_library_items)
    private val previewItems: LinearLayout get() = findViewById(R.id.preview_catalog_items)
    private var catalogPortal: CatalogPortal? = null
    private var catalogOpener: View? = null
    private var catalogReturning = false
    private var catalogDetail: ActivityResultLauncher<Intent>? = null
    private val selectLibraryVideo = registerForActivityResult(
        ActivityResultContracts.StartActivityForResult(),
    ) { result ->
        if (result.resultCode == RESULT_CANCELED) {
            finishLibraryPick()
            return@registerForActivityResult
        }
        val video = result.data?.data
        if (result.resultCode != RESULT_OK || video == null || !isDocument(video.scheme, video.authority)) {
            finishLibraryPick(R.string.invalid_file)
            return@registerForActivityResult
        }
        // A restored ActivityResult callback may arrive in a newly created activity.
        libraryPickerBusy = true
        val context = applicationContext
        Thread({
            val name = try {
                context.contentResolver.query(video, arrayOf(OpenableColumns.DISPLAY_NAME), null, null, null)
                    ?.use { if (it.moveToFirst()) it.getString(0) else null }
            } catch (_: RuntimeException) {
                null // Some document providers allow access but omit display metadata.
            }
            runOnUiThread {
                if (!isFinishing && !isDestroyed) {
                    val fallback = getString(R.string.local_library_untitled)
                    val title = name?.trim()?.take(256)?.ifEmpty { fallback } ?: fallback
                    finishLibraryPick(when (library.add(video, title)) {
                        LibraryResult.ADDED -> {
                            appendLibraryVideo(video, title)
                            R.string.local_library_scope
                        }
                        LibraryResult.DUPLICATE -> R.string.local_library_duplicate
                        LibraryResult.FULL -> R.string.local_library_full
                    })
                }
            }
        }, "viora-local-document-label").start()
    }
    private val selectVideo = registerForActivityResult(
        ActivityResultContracts.StartActivityForResult(),
    ) { result ->
        if (result.resultCode == RESULT_CANCELED) return@registerForActivityResult
        val video = result.data?.data
        if (result.resultCode != RESULT_OK || video == null || !isDocument(video.scheme, video.authority)) {
            status.setText(R.string.invalid_file)
            return@registerForActivityResult
        }
        open(video)
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        if (packageName == STABLE_PACKAGE) {
            // The package that replaces the stable app opens straight on the media-server pages
            // (the stable app's TV look); back from there leaves the app.
            startActivity(Intent(this, EngineTvActivity::class.java))
            finish()
            return
        }
        setContentView(R.layout.home)
        onBackPressedDispatcher.addCallback(this) {
            val accepted = back.system(SystemClock.uptimeMillis(), KeyEvent.KEYCODE_BACK)
            traceTvBack { "shell system callback accepted=$accepted" }
            if (accepted) navigateBack()
        }
        status = findViewById(R.id.status)
        val choose = findViewById<Button>(R.id.open)
        val sample = findViewById<Button>(R.id.sample)
        bindNavigation(choose, sample)
        if (savedInstanceState == null && !previewCatalogEnabled &&
            (applicationInfo.flags and android.content.pm.ApplicationInfo.FLAG_DEBUGGABLE) != 0) {
            catalogPortal = CatalogPortal.take(intent)
            catalogDetail = catalogPortal?.register(this) {
                if (catalogOpener != null) {
                    catalogPortal?.close(this)
                    catalogReturning = true
                    restoreCatalogOpener()
                }
            }
        }
        bindLibrary()
        PlaybackSetting.load(filesDir) { choices ->
            runOnUiThread {
                if (!isFinishing && !isDestroyed) bindSettings(choices)
            }
        }
        savedInstanceState?.getString("shellPage")?.let { name ->
            TvShellPage.entries.firstOrNull { it.name == name }?.let(::showPage)
        }
        rememberedContent = if (savedInstanceState?.getInt("contentFocus") == R.id.sample) {
            R.id.sample
        } else R.id.open
        choose.setOnClickListener {
            if (catalogPortal != null) return@setOnClickListener
            status.setText(R.string.instructions)
            try {
                selectVideo.launch(Intent(Intent.ACTION_OPEN_DOCUMENT).apply {
                    type = "video/*"
                    addCategory(Intent.CATEGORY_OPENABLE)
                    putExtra(Intent.EXTRA_LOCAL_ONLY, true)
                })
            } catch (_: ActivityNotFoundException) {
                status.setText(R.string.no_picker)
                sample.requestFocus()
            } catch (_: SecurityException) {
                status.setText(R.string.invalid_file)
            }
        }
        sample.setOnClickListener { openSample() }
        if (selection == TvShellPage.HOME) {
            (if (rememberedContent == R.id.sample) sample else choose).requestFocus()
        } else tabs[selection]?.requestFocus()
    }

    override fun dispatchKeyEvent(event: KeyEvent): Boolean {
        if (back.dispatch(event, ::navigateBack)) return true
        if (openSearchShortcut(event)) return true
        val page = tabs.entries.firstOrNull { it.value === currentFocus }?.key
        if (page != null && event.keyCode == KeyEvent.KEYCODE_DPAD_DOWN) {
            if (event.action == KeyEvent.ACTION_DOWN && event.repeatCount == 0 &&
                (page == TvShellPage.HOME || page == TvShellPage.SETTINGS || page == TvShellPage.LIBRARY ||
                    page == TvShellPage.DOWNLOADS ||
                    (page == TvShellPage.SEARCH && page == selection && previewCatalogEnabled && previewLibrary != null) ||
                    ((page == TvShellPage.HISTORY || page == TvShellPage.FAVORITES) &&
                        previewCatalogEnabled && previewLibrary != null) ||
                    ((page == TvShellPage.HISTORY || page == TvShellPage.FAVORITES || page == TvShellPage.SEARCH) &&
                        page == selection && engineMode(page) != null))) {
                selectTabContent(page)
            }
            return true // no empty page steals focus from the tabs
        }
        return super.dispatchKeyEvent(event)
    }

    private fun openSearchShortcut(event: KeyEvent): Boolean {
        // Match the pinned Flutter Android gameButtonY mapping, not Android's browser-search key.
        if (event.keyCode != KeyEvent.KEYCODE_BUTTON_Y || event.action != KeyEvent.ACTION_DOWN ||
            event.repeatCount != 0 || event.isCanceled || !event.hasNoModifiers() ||
            event.flags and KeyEvent.FLAG_SOFT_KEYBOARD != 0 ||
            !previewCatalogEnabled || previewLibrary == null || !catalogSearch.hasSnapshot ||
            isFinishing || isDestroyed || previewLaunch != null || previewPlaying != null || seekImport.busy ||
            !hasWindowFocus()) return false

        val focus = currentFocus ?: return false
        if (focus.onCheckIsTextEditor() ||
            ViewCompat.getRootWindowInsets(focus)?.isVisible(WindowInsetsCompat.Type.ime()) != false) return false
        selectTabContent(TvShellPage.SEARCH)
        return true
    }

    private fun bindNavigation(choose: Button, sample: Button) {
        val strip = findViewById<LinearLayout>(R.id.home_tabs)
        val right = findViewById<LinearLayout>(R.id.home_right)
        (TvShellLayout.tabs + TvShellPage.SEARCH).forEach { page ->
            val button = Button(this).apply {
                id = View.generateViewId()
                setText(label(page))
                isAllCaps = false
                isFocusable = true
                setBackgroundResource(R.drawable.home_tab)
                setMinWidth(0)
                minimumWidth = 0
                setOnClickListener { selectTabContent(page) }
                setOnFocusChangeListener { _, focused ->
                    if (!focused) return@setOnFocusChangeListener
                    cancelTabPreview()
                    // A remote move to another tab retires the reply immediately,
                    // not after the normal tab-render debounce.
                    if (page != TvShellPage.LIBRARY) closeReadOnlyLibrary(restore = false)
                    if (page != selection && TvShellLayout.preview(page)) {
                        val action = Runnable { if (hasFocus()) showPage(page) }
                        focusPreview = action
                        main.postDelayed(action, TvShellLayout.focusDelayMs)
                    }
                }
            }
            tabs[page] = button
            (if (page == TvShellPage.SEARCH) right else strip).addView(button)
        }
        val sequence = tabs.values.toList()
        sequence.forEachIndexed { i, button ->
            button.nextFocusLeftId = sequence.getOrNull(i - 1)?.id ?: button.id
            button.nextFocusRightId = sequence.getOrNull(i + 1)?.id ?: button.id
            button.nextFocusUpId = button.id
            button.nextFocusDownId = button.id
        }
        choose.nextFocusUpId = tabs.getValue(TvShellPage.HOME).id
        listOf(choose, sample).forEach { button ->
            button.setOnFocusChangeListener { _, focus ->
                if (focus) { rememberedContent = button.id; cancelTabPreview() }
            }
        }
        val shell = findViewById<View>(R.id.home_shell)
        shell.addOnLayoutChangeListener { _, left, _, rightEdge, _, oldLeft, _, oldRight, _ ->
            if (rightEdge - left != oldRight - oldLeft) layoutShell(rightEdge - left)
        }
        showPage(TvShellPage.HOME)
    }

    private fun layoutShell(width: Int) {
        if (width <= 0) return
        fun px(value: Int) = (width * (value / TvShellLayout.width.toFloat())).roundToInt()
        val bar = findViewById<View>(R.id.top_bar)
        bar.layoutParams = bar.layoutParams.apply { height = px(TvShellLayout.topBar) }
        bar.setPadding(px(TvShellLayout.safeH), 0, px(TvShellLayout.safeH), 0)
        val content = findViewById<View>(R.id.home_content)
        content.setPadding(px(TvShellLayout.safeH), px(TvShellLayout.pageGap), px(TvShellLayout.safeH), 0)
        findViewById<View>(R.id.home_logo).layoutParams =
            findViewById<View>(R.id.home_logo).layoutParams.apply { this.width = px(44); height = px(44) }
        findViewById<TextView>(R.id.home_clock).setTextSize(TypedValue.COMPLEX_UNIT_PX, px(24).toFloat())
        tabs.values.forEach { button ->
            button.setPadding(px(18), 0, px(18), 0)
            button.setTextSize(TypedValue.COMPLEX_UNIT_PX, px(30).toFloat())
            button.layoutParams = button.layoutParams.apply { height = px(56) }
        }
    }

    private fun label(page: TvShellPage): Int = when (page) {
        TvShellPage.HOME -> R.string.nav_home
        TvShellPage.LIBRARY -> R.string.nav_library
        TvShellPage.FAVORITES -> R.string.nav_favorites
        TvShellPage.HISTORY -> R.string.nav_history
        TvShellPage.DOWNLOADS -> R.string.nav_downloads
        TvShellPage.SETTINGS -> R.string.nav_settings
        TvShellPage.SEARCH -> R.string.nav_search
    }

    private fun showPage(page: TvShellPage) {
        if (page != TvShellPage.LIBRARY) {
            closeReadOnlyLibrary(restore = false)
            providerDrafts.hide()
        }
        if (page != TvShellPage.SETTINGS) seekImport.leaveSettings()
        offlineDownloads.hide()
        catalogSearch.hide()
        if (page != TvShellPage.HOME) {
            back.disarmExit()
            exitHint?.cancel()
            exitHint = null
        }
        if ((page != TvShellPage.LIBRARY && previewCatalogOpen) || selection == TvShellPage.HISTORY || favoriteShelf != null) {
            clearPreviewPanel()
        }
        selection = page
        tabs.forEach { (key, view) ->
            view.isSelected = key == page
            view.setTextColor(if (key == page) -1 else 0xC7FFFFFF.toInt())
        }
        findViewById<TextView>(R.id.home_title).setText(if (page == TvShellPage.HOME) R.string.title else label(page))
        findViewById<View>(R.id.home_actions).visibility = if (page == TvShellPage.HOME) View.VISIBLE else View.GONE
        val panel = findViewById<LinearLayout>(R.id.home_settings)
        panel.visibility = if (page == TvShellPage.SETTINGS) View.VISIBLE else View.GONE
        val shelf = findViewById<View>(R.id.local_library_scroll)
        val history = previewLibrary?.takeIf { page == TvShellPage.HISTORY && previewCatalogEnabled }
        shelf.visibility = if (page == TvShellPage.LIBRARY || history != null) View.VISIBLE else View.GONE
        syncProviderDraftEntry()
        syncServerEntry(page)
        when (page) {
            TvShellPage.SETTINGS -> status.setText(settingsStatus)
            TvShellPage.LIBRARY -> status.setText(libraryMessage)
            TvShellPage.FAVORITES -> previewLibrary?.takeIf { previewCatalogEnabled }?.let(::openFavorites)
                ?: status.setText(R.string.engine_entry_hint)
            TvShellPage.HISTORY -> if (history != null) openHistory(history) else status.setText(R.string.engine_entry_hint)
            TvShellPage.DOWNLOADS -> if (!offlineDownloads.show(tabs.getValue(page), status)) {
                status.setText(R.string.engine_entry_hint)
            }
            TvShellPage.HOME -> status.setText(R.string.instructions)
            TvShellPage.SEARCH -> if (!previewCatalogEnabled || previewLibrary == null ||
                !catalogSearch.show(tabs.getValue(page), status)) {
                status.setText(R.string.engine_entry_hint)
            }
        }
    }

    private fun selectTabContent(page: TvShellPage) {
        cancelTabPreview()
        // The preview may have already rendered this page. Rebuilding recreates its focus targets.
        if (page != selection) showPage(page)
        focusPage(page)
    }

    private fun focusPage(page: TvShellPage) {
        when (page) {
            TvShellPage.HOME -> findViewById<View>(rememberedContent).requestFocus()
            TvShellPage.SETTINGS -> settingsFocus?.requestFocus()
            TvShellPage.LIBRARY -> when {
                previewCatalogOpen -> previewFocus
                readOnlyOpener != null -> readOnlyFocus
                else -> libraryFocus
            }?.requestFocus()
            TvShellPage.HISTORY -> (previewFocus ?: serverEntry.takeIf { it.isShown })?.requestFocus()
            TvShellPage.FAVORITES -> favoriteShelf?.focusContent() ?: serverEntry.takeIf { it.isShown }?.requestFocus()
            TvShellPage.DOWNLOADS -> if (offlineDownloads.available) offlineDownloads.focus() else serverEntry.requestFocus()
            TvShellPage.SEARCH -> if (engineMode(page) != null) serverEntry.requestFocus() else catalogSearch.focus()
        }
    }

    private fun openSample() {
        if (catalogPortal != null) return
        val movies = getExternalFilesDir(Environment.DIRECTORY_MOVIES)
        if (movies == null) {
            status.setText(R.string.no_storage)
            return
        }
        val file = File(movies, "sample.mp4")
        if (file.isFile && file.canRead()) open(Uri.fromFile(file))
        else status.text = getString(R.string.no_sample, file.absolutePath)
    }

    private fun finishLibraryPick(message: Int? = null) {
        libraryPickerBusy = false
        if (message != null) libraryMessage = message
        // The result belongs to the library model, not to the user's current focus or subpage.
        if (selection == TvShellPage.LIBRARY && !previewCatalogOpen && readOnlyOpener == null &&
            !isFinishing && !isDestroyed) {
            status.setText(libraryMessage)
        }
    }

    private fun bindLibrary() {
        val add = catalogButton(R.id.local_library_add, getString(R.string.local_library_add)).apply {
            setOnClickListener {
                // Keep the button focusable while the system picker/result is pending.
                if (libraryPickerBusy || catalogPortal != null) return@setOnClickListener
                libraryPickerBusy = true
                try {
                    selectLibraryVideo.launch(Intent(Intent.ACTION_OPEN_DOCUMENT).apply {
                        type = "video/*"
                        addCategory(Intent.CATEGORY_OPENABLE)
                        putExtra(Intent.EXTRA_LOCAL_ONLY, true)
                    })
                } catch (_: ActivityNotFoundException) {
                    finishLibraryPick(R.string.no_picker)
                } catch (_: SecurityException) {
                    finishLibraryPick(R.string.invalid_file)
                }
            }
        }
        libraryFocus = add
        addLibraryRow(add)
        addLibraryRow(catalogButton(R.id.local_library_sample, getString(R.string.play_sample)).apply {
            setOnClickListener { openSample() }
        })
        if (previewCatalogEnabled) {
            addLibraryRow(catalogButton(R.id.preview_catalog_card, getString(R.string.preview_catalog_card)).apply {
                minHeight = (96 * resources.displayMetrics.density).toInt()
                setOnClickListener { openPreviewCatalog() }
            })
        }
        catalogPortal?.let { portal ->
            val card = catalogButton(View.generateViewId(), portal.label)
            card.setOnClickListener {
                if (selection != TvShellPage.LIBRARY || card.parent !== libraryItems || !card.isShown ||
                    !hasWindowFocus() || currentFocus !== card || isFinishing || isDestroyed ||
                    catalogPortal !== portal || catalogOpener != null) return@setOnClickListener
                val launcher = catalogDetail ?: return@setOnClickListener
                try {
                    val detail = portal.detail(this) ?: return@setOnClickListener
                    catalogOpener = card
                    launcher.launch(detail)
                } catch (_: RuntimeException) {
                    catalogOpener = null
                    portal.close(this)
                    status.setText(R.string.native_unavailable)
                }
            }
            addLibraryRow(card)
        }
        val content = findViewById<LinearLayout>(R.id.home_content)
        providerDraftEntry = catalogButton(R.id.provider_drafts_entry, getString(R.string.provider_drafts_title)).apply {
            visibility = View.GONE
            setOnFocusChangeListener { _, focused -> if (focused) libraryFocus = this }
            setOnClickListener { providerDrafts.open(this) }
        }
        content.addView(providerDraftEntry, content.indexOfChild(status), LinearLayout.LayoutParams(
            LinearLayout.LayoutParams.WRAP_CONTENT, LinearLayout.LayoutParams.WRAP_CONTENT,
        ))
        syncProviderDraftEntry()
        serverEntry = catalogButton(R.id.engine_entry, getString(R.string.engine_entry_servers)).apply {
            visibility = View.GONE
            setOnClickListener { engineMode(selection)?.let(::openServers) }
        }
        content.addView(serverEntry, content.indexOfChild(findViewById(R.id.home_actions)) + 1, LinearLayout.LayoutParams(
            LinearLayout.LayoutParams.WRAP_CONTENT, LinearLayout.LayoutParams.WRAP_CONTENT,
        ))
        syncServerEntry(selection)
    }

    /** What the media-server page does for a tab; null where the tab has no server side (or a fixture owns it). */
    private fun engineMode(page: TvShellPage): EngineTvActivity.Tab? {
        if (catalogPortal != null) return null
        val fixture = previewCatalogEnabled && previewLibrary != null
        return when (page) {
            TvShellPage.HOME -> EngineTvActivity.Tab.HOME
            TvShellPage.LIBRARY -> EngineTvActivity.Tab.LIBRARY
            TvShellPage.HISTORY -> EngineTvActivity.Tab.HISTORY.takeUnless { fixture }
            TvShellPage.FAVORITES -> EngineTvActivity.Tab.FAVORITES.takeUnless { fixture }
            TvShellPage.SEARCH -> EngineTvActivity.Tab.SEARCH.takeUnless { fixture }
            TvShellPage.SETTINGS -> EngineTvActivity.Tab.SETTINGS
            // The Debug fixture owns the page when it is there.
            TvShellPage.DOWNLOADS -> EngineTvActivity.Tab.DOWNLOADS.takeUnless { offlineDownloads.available }
        }
    }

    private fun syncServerEntry(page: TvShellPage) {
        if (!::serverEntry.isInitialized) return // the first page shows before the entry is there
        val mode = engineMode(page)
        serverEntry.visibility = if (mode == null || (page == TvShellPage.LIBRARY && previewCatalogOpen)) View.GONE else View.VISIBLE
        serverEntry.setText(when (mode) {
            EngineTvActivity.Tab.HISTORY -> R.string.engine_entry_history
            EngineTvActivity.Tab.FAVORITES -> R.string.engine_entry_favorites
            EngineTvActivity.Tab.SEARCH -> R.string.engine_entry_search
            EngineTvActivity.Tab.SETTINGS -> R.string.engine_entry_settings
            EngineTvActivity.Tab.HOME -> R.string.engine_entry_home
            EngineTvActivity.Tab.DOWNLOADS -> R.string.engine_entry_downloads
            else -> R.string.engine_entry_servers
        })
    }

    private fun openServers(mode: EngineTvActivity.Tab) {
        try {
            // The media-server pages in the stable TV look; sign-in, forms and playback open from there.
            startActivity(Intent(this, EngineTvActivity::class.java).putExtra(EngineTvActivity.PAGE, mode.name))
        } catch (_: RuntimeException) {
            status.setText(R.string.native_unavailable)
        }
    }

    private fun restoreCatalogOpener() {
        if (!catalogReturning) return
        val opener = catalogOpener
        if (opener == null || isFinishing || isDestroyed || selection != TvShellPage.LIBRARY ||
            opener.parent !== libraryItems || !opener.isShown) {
            catalogOpener = null
            catalogReturning = false
        } else if (hasWindowFocus()) {
            catalogOpener = null
            catalogReturning = false
            opener.requestFocus()
        }
    }

    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        if (hasFocus) restoreCatalogOpener()
    }

    private fun syncProviderDraftEntry() {
        if (!::providerDraftEntry.isInitialized) return
        providerDraftEntry.visibility = if (selection == TvShellPage.LIBRARY && !previewCatalogOpen && readOnlyOpener == null)
            View.VISIBLE else View.GONE
        linkLibraryFocus(libraryItems)
    }

    // The sealed source has no ordinary Release subtype or caller. Do not wire this to
    // preferences, an Intent, a URI or another externally supplied argument.
    @androidx.annotation.VisibleForTesting
    @JvmName("bindReadOnlyCatalog")
    internal fun bindReadOnlyCatalog(source: ReadOnlyCatalogSource?) {
        check(Looper.myLooper() === Looper.getMainLooper())
        check(!previewCatalogEnabled && !isDestroyed && !isFinishing)
        closeReadOnlyLibrary(restore = false)
        if (libraryFocus in readOnlyEntries) libraryFocus = libraryItems.getChildAt(0)
        val wasFocused = currentFocus in readOnlyEntries
        readOnlyEntries.forEach(libraryItems::removeView)
        val catalog = source?.let(::ReadOnlyLibraryPage)
        readOnlyCatalog = catalog
        readOnlyEntries = catalog?.source?.views?.map { view ->
            catalogButton(View.generateViewId(), view.title).apply {
                maxLines = 1
                ellipsize = android.text.TextUtils.TruncateAt.END
                setOnClickListener { openReadOnlyLibrary(catalog, view, this) }
                addLibraryRow(this)
            }
        }.orEmpty()
        linkLibraryFocus(libraryItems)
        if (wasFocused && selection == TvShellPage.LIBRARY) libraryFocus?.requestFocus()
    }

    private fun openReadOnlyLibrary(catalog: ReadOnlyLibraryPage, view: ReadOnlyCatalogSource.View, opener: View) {
        if (selection != TvShellPage.LIBRARY || readOnlyOpener != null ||
            readOnlyCatalog !== catalog || opener.parent !== libraryItems || isFinishing || isDestroyed) return
        val request = catalog.open(view) ?: return
        readOnlyOpener = opener
        providerDrafts.hide()
        syncProviderDraftEntry()
        findViewById<TextView>(R.id.home_title).text = view.title
        status.setText(R.string.readonly_library_loading)
        val close = catalogButton(R.id.preview_catalog_close, getString(R.string.preview_catalog_close))
        close.setOnClickListener { closeReadOnlyLibrary(restore = true) }
        close.setOnFocusChangeListener { _, focused -> if (focused) readOnlyFocus = close }
        readOnlyFocus = close
        previewItems.addView(close)
        linkLibraryFocus(previewItems)
        previewItems.visibility = View.VISIBLE
        fun ownsPanel() = readOnlyCatalog === catalog && readOnlyOpener === opener &&
            selection == TvShellPage.LIBRARY && close.parent === previewItems && close.isShown &&
            currentFocus === close && !isFinishing && !isDestroyed
        fun abandonOpen() {
            if (readOnlyCatalog === catalog && readOnlyOpener === opener) {
                closeReadOnlyLibrary(restore = true)
            }
        }
        // Hiding a focused subtree can synchronously move Android TV focus to
        // another tab, which retires this panel. Transfer to Close first.
        if (!close.requestFocus() || !ownsPanel()) {
            abandonOpen()
            return
        }
        libraryItems.visibility = View.GONE
        if (!ownsPanel()) {
            abandonOpen()
            return
        }

        val publish: (ReadOnlyCatalogSource.Reply) -> Unit = { reply ->
            // Always serialize callbacks, including an inline completion, after opening the panel.
            main.post {
                if (readOnlyCatalog !== catalog || readOnlyOpener !== opener || selection != TvShellPage.LIBRARY ||
                    isFinishing || isDestroyed) return@post
                when (val result = catalog.accept(request, reply)) {
                    null -> Unit
                    ReadOnlyLibraryPage.Result.Empty -> status.setText(R.string.readonly_library_empty)
                    ReadOnlyLibraryPage.Result.Error -> status.setText(R.string.readonly_library_error)
                    is ReadOnlyLibraryPage.Result.Rows -> {
                        status.text = if (result.partial) {
                            getString(R.string.readonly_library_partial, result.labels.size, result.total)
                        } else {
                            getString(R.string.readonly_library_complete, result.labels.size)
                        }
                        for (label in result.labels) {
                            previewItems.addView(TextView(this).apply {
                                id = View.generateViewId()
                                text = label
                                setTextColor(-1)
                                setBackgroundResource(R.drawable.home_tab)
                                setPadding(24, 12, 24, 12)
                                textSize = 20f
                                maxLines = 1
                                ellipsize = android.text.TextUtils.TruncateAt.END
                                isFocusable = true
                                setOnFocusChangeListener { _, focused -> if (focused) readOnlyFocus = this }
                                // Deliberately no click handler, playback authority or item ID.
                            })
                        }
                        linkLibraryFocus(previewItems)
                    }
                }
            }
        }
        try {
            catalog.source.firstPage(view, publish)
        } catch (_: RuntimeException) {
            publish(ReadOnlyCatalogSource.Reply(catalog.source, view, 0, null))
        }
    }

    private fun closeReadOnlyLibrary(restore: Boolean) {
        val opener = readOnlyOpener ?: return
        readOnlyCatalog?.close()
        readOnlyOpener = null
        readOnlyFocus = null
        libraryItems.visibility = View.VISIBLE
        // Standalone Back restores the exact opener before clearing the old
        // focused subtree. A different tab or lifecycle close never asks for focus.
        if (restore && selection == TvShellPage.LIBRARY && opener.parent === libraryItems && opener.isShown) {
            opener.requestFocus()
        }
        previewItems.visibility = View.GONE
        previewItems.removeAllViews()
        if (selection == TvShellPage.LIBRARY) {
            findViewById<TextView>(R.id.home_title).setText(R.string.nav_library)
            status.setText(libraryMessage)
            syncProviderDraftEntry()
        }
    }

    private fun addLibraryRow(row: View) {
        row.setOnFocusChangeListener { _, focused -> if (focused) libraryFocus = row }
        libraryItems.addView(row)
    }

    private fun appendLibraryVideo(uri: Uri, title: String) {
        // This row stays attached to its URI for the session. A new document or tab switch does
        // not recreate existing views and lose the user's previous content focus.
        addLibraryRow(catalogButton(View.generateViewId(), title).apply {
            maxLines = 1
            ellipsize = android.text.TextUtils.TruncateAt.END
            setOnClickListener { open(uri) }
        })
        linkLibraryFocus(libraryItems)
    }

    private fun catalogButton(viewId: Int, caption: String) = Button(this).apply {
        id = viewId
        text = caption
        isAllCaps = false
        setTextColor(-1)
        setBackgroundResource(R.drawable.home_tab)
    }

    private fun openFavorites(library: PreviewLibrary) {
        val content = findViewById<LinearLayout>(R.id.home_content)
        val shelf = FavoriteShelf(this, tabs.getValue(TvShellPage.FAVORITES).id)
        favoriteShelf = shelf
        content.addView(shelf, content.indexOfChild(status), LinearLayout.LayoutParams(
            LinearLayout.LayoutParams.MATCH_PARENT, 0, 1f,
        ))
        fun reload() {
            status.setText(R.string.favorites_loading)
            readPreview(library, { epoch -> library.fetchFavorites { epoch != previewEpoch } }) { result, _ ->
                status.text = shelf.render(result)
            }
        }
        shelf.refresh.setOnClickListener { if (favoriteShelf === shelf && !previewReading) reload() }
        reload()
    }

    private fun openHistory(library: PreviewLibrary) {
        val refresh = catalogButton(R.id.history_refresh, getString(R.string.history_refresh)).apply {
            setOnFocusChangeListener { _, focused -> if (focused) previewFocus = this }
            setOnClickListener {
                if (parent === previewItems && previewLibrary === library && !previewReading) {
                    refreshHistory(library)
                }
            }
        }
        previewFocus = refresh
        previewItems.addView(refresh)
        linkLibraryFocus(previewItems, TvShellPage.HISTORY)
        previewItems.visibility = View.VISIBLE
        libraryItems.visibility = View.GONE
        refreshHistory(library)
    }

    // Only display data is retained during a same-binding refresh. A stale
    // resume section never retains its old playback capability.
    private var resumeRows = emptyList<PreviewLibrary.ResumeRow>()
    private var playedRows = emptyList<CatalogRefresh.Row>()

    private fun refreshHistory(library: PreviewLibrary) {
        status.setText(R.string.history_loading)
        readPreview(library, { library.fetchHistory() }) { history, epoch ->
            if (history == null) {
                // Unverified identity (including rejected login): clear both sections.
                resumeRows = emptyList()
                playedRows = emptyList()
            } else {
                history.resume?.let { resumeRows = it.rows }
                history.played?.let { playedRows = it }
            }
            renderHistory(history, library, epoch)
        }
    }

    private fun renderHistory(history: PreviewLibrary.History?, library: PreviewLibrary, epoch: Int) {
        val panel = previewItems
        val refresh = panel.getChildAt(0)
        val previousId = previewFocus?.tag
        val restore = panel.hasFocus()
        if (restore) refresh.requestFocus()
        panel.removeViews(1, panel.childCount - 1)
        val summary = when {
            history == null || history.resume == null && history.played == null -> getString(R.string.history_failed)
            history.resume == null -> getString(R.string.history_resume_failed, playedRows.size)
            history.played == null -> getString(R.string.history_played_failed, resumeRows.size)
            resumeRows.isEmpty() && playedRows.isEmpty() -> getString(R.string.history_empty)
            else -> getString(R.string.history_count, resumeRows.size, playedRows.size)
        }
        status.text = summary
        resumeRows.forEachIndexed { index, row ->
            val id = if (index == 0) R.id.history_first else View.generateViewId()
            val caption = getString(R.string.history_position, row.item.title, row.positionMs * 100 / row.durationMs)
            panel.addView(catalogButton(id, caption).apply {
                tag = "resume:${row.item.id}"
                maxLines = 1
                ellipsize = android.text.TextUtils.TruncateAt.END
                setOnFocusChangeListener { _, focused ->
                    if (focused) {
                        previewFocus = this
                        if (epoch == previewEpoch) status.text = summary
                    }
                }
                setOnClickListener {
                    if (parent !== panel || previewLibrary !== library || previewReading) return@setOnClickListener
                    val choice = history?.resume?.choice
                    when {
                        epoch != previewEpoch || history?.resume == null -> refreshHistory(library)
                        choice == null || !choice.matches(row.item) -> status.setText(R.string.preview_catalog_unavailable)
                        else -> openPreviewMovie(library, row.item) { choice }
                    }
                }
            })
        }
        playedRows.forEachIndexed { index, row ->
            // Focusable so the remote can scroll the entire list, never a playback button.
            panel.addView(TextView(this).apply {
                id = if (index == 0) R.id.history_played_first else View.generateViewId()
                tag = "played:${row.id}"
                text = getString(R.string.history_played, row.title)
                setTextColor(-1)
                setBackgroundResource(R.drawable.home_tab)
                isFocusable = true
                gravity = android.view.Gravity.CENTER
                minimumHeight = (48 * resources.displayMetrics.density).toInt()
                maxLines = 1
                ellipsize = android.text.TextUtils.TruncateAt.END
                setOnFocusChangeListener { _, focused ->
                    if (focused) {
                        previewFocus = this
                        if (epoch == previewEpoch) status.text = summary
                    }
                }
            })
        }
        linkLibraryFocus(panel, TvShellPage.HISTORY)
        // Follow the entry within its section. The same ID can occur in both windows.
        val target = previousId?.let { panel.findViewWithTag<View>(it) } ?: panel.getChildAt(1) ?: refresh
        previewFocus = target
        if (restore) target.requestFocus()
    }

    private fun currentPreview(page: TvShellPage, library: PreviewLibrary?, epoch: Int): Boolean =
        !isFinishing && !isDestroyed && previewCatalogEnabled && selection == page &&
            epoch == previewEpoch && previewLibrary === library &&
            when (page) {
                TvShellPage.LIBRARY -> previewCatalogOpen
                TvShellPage.HISTORY, TvShellPage.SEARCH -> library != null
                TvShellPage.FAVORITES -> favoriteShelf != null && library != null
                else -> false
            }

    private fun <T> readPreview(library: PreviewLibrary?, read: (Int) -> T?, show: (T?, Int) -> Unit) {
        val page = selection
        val epoch = ++previewEpoch
        previewLaunch = null
        previewReading = true
        previewWorker.execute {
            if (epoch != previewEpoch) return@execute
            val result = try {
                read(epoch)
            } catch (_: LinkageError) {
                android.util.Log.w("VioraTV", "preview_read_core_unavailable page=$page")
                null
            }
            runOnUiThread {
                if (!currentPreview(page, library, epoch)) return@runOnUiThread
                previewReading = false
                show(result, epoch)
            }
        }
    }

    private fun openPreviewCatalog() {
        if (!previewCatalogEnabled || previewCatalogOpen || selection != TvShellPage.LIBRARY) return
        // Failed, canceled or partial loads must never expose the previous titles.
        catalogSearch.replace(null)
        previewCatalogOpen = true
        providerDrafts.hide()
        syncProviderDraftEntry()
        findViewById<TextView>(R.id.home_title).setText(R.string.preview_catalog_card)
        status.setText(R.string.preview_catalog_loading)
        val close = catalogButton(R.id.preview_catalog_close, getString(R.string.preview_catalog_close))
        close.setOnClickListener { closePreviewCatalog(restoreEntryFocus = true) }
        var followFirstRow = true
        close.setOnFocusChangeListener { _, focused ->
            if (focused) previewFocus = close else followFirstRow = false
        }
        previewFocus = close
        previewItems.addView(close)
        linkLibraryFocus(previewItems)
        previewItems.visibility = View.VISIBLE
        libraryItems.visibility = View.GONE
        close.requestFocus()

        val root = File(filesDir, PREVIEW_CATALOG_DIRECTORY)
        val library = previewLibrary
        readPreview(library, {
            library?.fetch() ?: PreviewLibrary.Loaded(CatalogSnapshotStore(root).read(PREVIEW_CATALOG_SCOPE))
        }) { result, _ ->
            // readPreview checked both the exact binding and epoch. Never index a
            // disk snapshot (its fixed scope key is not proof of account identity).
            val ready = result?.snapshot as? CatalogSnapshotStore.Read.Ready
            if (library != null && ready != null) {
                // The search projection receives an inert label + ID, never the session-bearing choice.
                val movie = result.choice?.let { choice -> ready.rows.singleOrNull(choice::matches) }
                catalogSearch.replace(ready.rows, movie)
            }
            renderPreviewCatalog(result ?: PreviewLibrary.Loaded(CatalogSnapshotStore.Read.Unreadable), library)
            // Auto-enter the first row only if still on the original loading control.
            // The user may have navigated up to the tabs, or away and back, during the read.
            if (followFirstRow && close.isFocused) {
                previewItems.findViewById<View>(R.id.preview_catalog_first)?.requestFocus()
            }
        }
    }

    private fun renderPreviewCatalog(loaded: PreviewLibrary.Loaded, library: PreviewLibrary?, offset: Int = 0) {
        when (val result = loaded.snapshot) {
            CatalogSnapshotStore.Read.Missing -> status.setText(R.string.preview_catalog_missing)
            CatalogSnapshotStore.Read.Unreadable -> status.setText(R.string.preview_catalog_unreadable)
            is CatalogSnapshotStore.Read.Ready -> {
                val rows = result.rows
                val end = minOf(offset + PREVIEW_PAGE_ROWS, rows.size)
                val summary = when {
                    rows.isEmpty() -> getString(R.string.preview_catalog_empty)
                    rows.size <= PREVIEW_PAGE_ROWS -> getString(R.string.preview_catalog_rows)
                    else -> getString(R.string.preview_catalog_window, offset + 1, end, rows.size)
                }
                status.text = summary
                val panel = previewItems
                val pageKeys = if (rows.size <= PREVIEW_PAGE_ROWS) null else View.OnKeyListener { view, key, event ->
                    val next = when (key) {
                        KeyEvent.KEYCODE_DPAD_LEFT -> offset - PREVIEW_PAGE_ROWS
                        KeyEvent.KEYCODE_DPAD_RIGHT -> end
                        else -> return@OnKeyListener false
                    }
                    if (event.action == KeyEvent.ACTION_DOWN && event.repeatCount == 0 &&
                        next in rows.indices && previewCatalogEnabled && previewCatalogOpen &&
                        previewLibrary === library && view.parent === panel) {
                        // Keep focus inside the panel while replacing rows; a pending
                        // playback resolution must not launch a now-hidden selection.
                        previewLaunch = null
                        panel.getChildAt(0).requestFocus()
                        panel.removeViews(1, panel.childCount - 1)
                        renderPreviewCatalog(loaded, library, next)
                        panel.getChildAt(1).requestFocus()
                    }
                    true
                }
                // Page the complete, validated snapshot locally, never the in-flight network prefix.
                rows.subList(offset, end).forEachIndexed { index, row ->
                    val entry = TextView(this).apply {
                        id = if (index == 0) R.id.preview_catalog_first else View.generateViewId()
                        text = row.title
                        setTextColor(-1)
                        setBackgroundResource(R.drawable.home_tab)
                        setPadding(24, 12, 24, 12)
                        textSize = 20f
                        maxLines = 1
                        ellipsize = android.text.TextUtils.TruncateAt.END
                        isFocusable = true
                        setOnFocusChangeListener { _, focused ->
                            if (focused) {
                                previewFocus = this
                                status.text = summary
                            }
                        }
                        if (pageKeys != null) setOnKeyListener(pageKeys)
                        setOnClickListener {
                            if (!previewCatalogEnabled || !previewCatalogOpen || parent !== previewItems) {
                                return@setOnClickListener
                            }
                            val choice = loaded.choice
                            if (library == null || choice == null || !choice.matches(row)) {
                                status.setText(R.string.preview_catalog_unavailable)
                            } else {
                                openPreviewMovie(library, row) { choice }
                            }
                        }
                    }
                    panel.addView(entry)
                }
            }
        }
        linkLibraryFocus(previewItems)
    }

    internal fun cancelSearchMovie() {
        if (selection == TvShellPage.SEARCH) previewLaunch = null
    }

    internal fun openSearchMovie(
        entry: View, row: CatalogRefresh.Row, unambiguous: (List<CatalogRefresh.Row>) -> Boolean,
    ) {
        val library = previewLibrary ?: return
        if (!currentPreview(TvShellPage.SEARCH, library, previewEpoch) ||
            currentFocus !== entry || !entry.isShown || !entry.hasWindowFocus()) return
        openPreviewMovie(library, row) {
            // The old ticket may have been replaced by another page. Fetch all pages
            // under a fresh fixture login, then use *only* that binding's exact choice.
            val fresh = library.fetch()
            val ready = fresh.snapshot as? CatalogSnapshotStore.Read.Ready
            fresh.choice?.takeIf { ready != null && unambiguous(ready.rows) }
        }
    }

    private fun openPreviewMovie(library: PreviewLibrary, row: CatalogRefresh.Row, select: () -> PreviewSelection?) {
        if (previewLibrary !== library || previewLaunch != null || previewPlaying != null || previewStopBusy) return
        val ticket = Any()
        previewLaunch = ticket
        val epoch = previewEpoch
        val page = selection
        val entry = currentFocus
        previewWorker.execute {
            if (previewLaunch !== ticket) return@execute
            val choice = try {
                select()
            } catch (_: LinkageError) {
                android.util.Log.w("VioraTV", "preview_select_core_unavailable page=$page")
                null
            }
            if (previewLaunch !== ticket) return@execute
            val movie = choice?.takeIf { it.matches(row) }?.resolve()
            if (previewLaunch !== ticket) return@execute
            val url = movie?.urlFor(row)
            val ticks = movie?.readResumeTicks() ?: -1L
            runOnUiThread {
                if (previewLaunch !== ticket) return@runOnUiThread
                previewLaunch = null
                if (!currentPreview(page, library, epoch) || currentFocus !== entry) return@runOnUiThread
                if (page == TvShellPage.SEARCH && (entry?.isShown != true || !entry.hasWindowFocus())) return@runOnUiThread
                if (movie == null || url == null) {
                    status.setText(R.string.preview_catalog_unavailable)
                    return@runOnUiThread
                }
                previewPlaying = movie
                previewPlayer.launch(Intent(this, PlaybackActivity::class.java)
                    .putExtra(VIDEO_URI, url)
                    .putExtra(PREVIEW_RESUME_TICKS, ticks))
            }
        }
    }

    private fun clearPreviewPanel() {
        favoriteShelf?.let { findViewById<LinearLayout>(R.id.home_content).removeView(it) }
        favoriteShelf = null
        resumeRows = emptyList()
        playedRows = emptyList()
        previewReading = false
        previewLaunch = null
        previewCatalogOpen = false
        previewEpoch++
        previewFocus = null
        previewItems.visibility = View.GONE
        previewItems.removeAllViews()
        libraryItems.visibility = View.VISIBLE
        syncProviderDraftEntry()
    }

    private fun closePreviewCatalog(restoreEntryFocus: Boolean) {
        clearPreviewPanel()
        findViewById<TextView>(R.id.home_title).setText(R.string.nav_library)
        status.setText(libraryMessage)
        if (restoreEntryFocus) libraryItems.findViewById<View>(R.id.preview_catalog_card)?.requestFocus()
    }

    private fun linkLibraryFocus(panel: LinearLayout, page: TvShellPage = TvShellPage.LIBRARY) {
        val drafts = if (panel === libraryItems && ::providerDraftEntry.isInitialized &&
            providerDraftEntry.visibility == View.VISIBLE) providerDraftEntry else null
        for (i in 0 until panel.childCount) {
            val row = panel.getChildAt(i)
            row.nextFocusUpId = if (i == 0) tabs.getValue(page).id
                else panel.getChildAt(i - 1).id
            row.nextFocusDownId = if (i + 1 == panel.childCount) drafts?.id ?: row.id else panel.getChildAt(i + 1).id
            row.nextFocusLeftId = row.id
            row.nextFocusRightId = row.id
        }
        drafts?.let {
            it.nextFocusUpId = panel.getChildAt(panel.childCount - 1)?.id ?: tabs.getValue(page).id
            it.nextFocusDownId = it.id
            it.nextFocusLeftId = it.id
            it.nextFocusRightId = it.id
        }
    }

    private fun bindSettings(choices: Map<PlaybackSetting, PlaybackSetting.Choice>) {
        val panel = findViewById<LinearLayout>(R.id.home_settings)
        val unreadable = choices.filterValues { !it.readable }.keys.toMutableSet()
        fun updateStatus(failed: Boolean = false) {
            settingsStatus = when {
                failed -> R.string.playback_setting_save_failed
                unreadable.isNotEmpty() -> R.string.playback_setting_read_failed
                else -> R.string.playback_setting_scope
            }
            if (selection == TvShellPage.SETTINGS) status.setText(settingsStatus)
        }
        updateStatus()
        // Stable VChoice TV chips use the 1920-wide canvas, not a desktop dropdown.
        val scale = resources.displayMetrics.widthPixels / TvShellLayout.width.toFloat()
        fun px(size: Int) = (size * scale).roundToInt()
        val subtitles = resources.getStringArray(R.array.subtitle_choices)
        val rows = PlaybackSetting.entries.map { setting ->
            val (title, optionsId) = when (setting) {
                PlaybackSetting.BUFFER_MIB -> R.string.buffer_title to R.id.buffer_options
                PlaybackSetting.SUBTITLE -> R.string.subtitle_title to R.id.subtitle_options
                PlaybackSetting.SEEK_SECONDS -> R.string.seek_step_title to R.id.seek_options
            }
            panel.addView(TextView(this).apply {
                setText(title)
                setTextColor(0xC7FFFFFF.toInt())
                setTextSize(TypedValue.COMPLEX_UNIT_PX, 20 * scale)
                setPadding(0, if (setting == PlaybackSetting.BUFFER_MIB) 0 else px(20), 0, px(10))
            })
            val row = LinearLayout(this).apply {
                id = optionsId
                orientation = LinearLayout.HORIZONTAL
                clipChildren = false
            }
            panel.addView(row)
            val buttons = mutableListOf<Button>()
            var lastRequested = choices.getValue(setting).takeIf { it.readable }?.value
            var seekWrites = 0
            for (value in setting.options) {
                val chip = Button(this).apply {
                    id = View.generateViewId()
                    text = when {
                        setting == PlaybackSetting.SUBTITLE -> subtitles[value]
                        setting == PlaybackSetting.SEEK_SECONDS -> getString(R.string.seek_step_seconds, value)
                        value >= 1024 -> getString(R.string.buffer_gb, value / 1024)
                        else -> getString(R.string.buffer_mb, value)
                    }
                    isAllCaps = false
                    isSelected = value == choices.getValue(setting).value
                    setTextColor(getColorStateList(R.color.setting_choice))
                    setBackgroundResource(R.drawable.setting_choice)
                    setTextSize(TypedValue.COMPLEX_UNIT_PX, 22 * scale)
                    setPadding(px(30), 0, px(30), 0)
                    minWidth = 0
                    minimumWidth = 0
                    setOnClickListener {
                        val seek = setting == PlaybackSetting.SEEK_SECONDS
                        if ((seek && seekImport.busy) || value == lastRequested) return@setOnClickListener
                        lastRequested = value
                        if (seek) seekWrites++
                        setting.save(filesDir, value) { ok ->
                            runOnUiThread {
                                if (isDestroyed || isFinishing) return@runOnUiThread
                                if (seek) {
                                    seekWrites--
                                    if (ok && seekWrites == 0) lastRequested = value
                                }
                                // Keep current focus even if Back or another arrow won the race with fsync.
                                if (ok) {
                                    unreadable.remove(setting)
                                    buttons.forEach { it.isSelected = it === this }
                                } else if (lastRequested == value) lastRequested = null
                                updateStatus(failed = !ok)
                            }
                        }
                    }
                }
                buttons.add(chip)
                row.addView(chip, LinearLayout.LayoutParams(LinearLayout.LayoutParams.WRAP_CONTENT, px(60)).apply {
                    marginEnd = px(14)
                })
            }
            if (setting == PlaybackSetting.SEEK_SECONDS) paintImportedSeek = { seconds ->
                if (seekWrites == 0) lastRequested = seconds
                unreadable.remove(setting)
                buttons.forEachIndexed { i, button -> button.isSelected = setting.options[i] == seconds }
                updateStatus()
            }
            buttons
        } + listOf(listOf(Button(this).apply {
            id = View.generateViewId()
            setText(R.string.seek_import_open)
            isAllCaps = false
            setTextColor(getColorStateList(R.color.setting_choice))
            setBackgroundResource(R.drawable.setting_choice)
            setTextSize(TypedValue.COMPLEX_UNIT_PX, 20 * scale)
            setPadding(px(30), 0, px(30), 0)
            setOnClickListener { seekImport.choose() }
            panel.addView(this, LinearLayout.LayoutParams(LinearLayout.LayoutParams.WRAP_CONTENT, px(54)).apply {
                topMargin = px(16)
            })
        }))
        // Enter the selected chip. Remember the actual focus separately from the saved choice.
        settingsFocus = rows.first().first { it.isSelected }
        rows.forEachIndexed { i, row ->
            val above = rows.getOrNull(i - 1)
            val below = rows.getOrNull(i + 1)
            row.forEachIndexed { j, chip ->
                chip.nextFocusLeftId = row.getOrNull(j - 1)?.id ?: chip.id
                chip.nextFocusRightId = row.getOrNull(j + 1)?.id ?: chip.id
                chip.nextFocusUpId = (above?.firstOrNull { it.isSelected } ?: above?.firstOrNull())?.id
                    ?: tabs.getValue(TvShellPage.SETTINGS).id
                chip.nextFocusDownId = (below?.firstOrNull { it.isSelected } ?: below?.firstOrNull())?.id ?: chip.id
                chip.setOnFocusChangeListener { _, focus ->
                    val zoom = if (focus) 1.05f else 1f
                    chip.animate().scaleX(zoom).scaleY(zoom).setDuration(120).start()
                    if (focus) {
                        settingsFocus = chip
                        above?.forEach { it.nextFocusDownId = chip.id }
                        below?.forEach { it.nextFocusUpId = chip.id }
                    }
                }
            }
        }
    }

    private fun cancelTabPreview() {
        focusPreview?.let(main::removeCallbacks)
        focusPreview = null
    }

    private fun navigateBack() {
        cancelTabPreview()
        val focus = currentFocus
        val inContent = focus != null && tabs.values.none { it === focus }
        when (TvShellLayout.back(selection, inContent, previewCatalogOpen || readOnlyOpener != null)) {
            TvShellBack.CLOSE_CATALOG -> if (readOnlyOpener != null) {
                closeReadOnlyLibrary(restore = inContent)
            } else {
                closePreviewCatalog(restoreEntryFocus = inContent)
            }
            TvShellBack.FOCUS_TAB -> tabs[selection]?.requestFocus()
            TvShellBack.HOME_CONTENT -> {
                showPage(TvShellPage.HOME)
                focusPage(TvShellPage.HOME)
            }
            TvShellBack.CONFIRM_EXIT -> confirmExit()
        }
    }

    override fun onResume() {
        super.onResume()
        main.removeCallbacks(clockTick)
        clockTick.run()
        offlineDownloads.resume()
    }

    override fun onSaveInstanceState(outState: Bundle) {
        outState.putString("shellPage", selection.name)
        outState.putInt("contentFocus", rememberedContent)
        super.onSaveInstanceState(outState)
    }

    private fun confirmExit() {
        if (back.confirmExit(SystemClock.uptimeMillis())) {
            finish()
        } else {
            exitHint?.cancel()
            exitHint = Toast.makeText(this, R.string.confirm_exit, Toast.LENGTH_SHORT).also { it.show() }
        }
    }

    override fun onDestroy() {
        catalogPortal?.close(this)
        catalogPortal = null
        catalogDetail = null
        catalogOpener = null
        catalogReturning = false
        readOnlyCatalog?.close()
        readOnlyCatalog = null
        providerDrafts.hide()
        seekImport.destroy()
        offlineDownloads.destroy()
        catalogSearch.replace(null)
        previewEpoch++
        previewWorker.shutdown() // Allow an already accepted stop to finish.
        super.onDestroy()
    }

    override fun onPause() {
        closeReadOnlyLibrary(restore = false)
        providerDrafts.hide()
        seekImport.leaveSettings()
        offlineDownloads.pause()
        previewLaunch = null
        back.reset()
        cancelTabPreview()
        main.removeCallbacks(clockTick)
        exitHint?.cancel()
        exitHint = null
        super.onPause()
    }

    // Never pass a file:// URI outside the app. Only this screen chooses the source.
    private fun open(uri: Uri) {
        if (catalogPortal != null) return
        startActivity(Intent(this, PlaybackActivity::class.java).putExtra(VIDEO_URI, uri.toString()))
    }
}

internal const val VIDEO_URI = "com.viora.nativeplayer.tv.VIDEO_URI"

/** The stable Flutter app's application ID, which the takeover build (-Pviora.stableIdentity) carries. */
internal const val STABLE_PACKAGE = "com.viora.viora"

internal const val PREVIEW_STOP_POSITION_MS = "viora.debug.preview_stop_position_ms"

internal const val PREVIEW_RESUME_TICKS = "viora.debug.preview_resume_ticks"

private const val PREVIEW_PAGE_ROWS = 20
internal const val PREVIEW_CATALOG_EXTRA = "viora.debug.preview_catalog"
internal const val PREVIEW_CATALOG_DIRECTORY = "debug_catalog_fixture"
internal const val PREVIEW_CATALOG_SCOPE = "synthetic:isolated-tv-library"
