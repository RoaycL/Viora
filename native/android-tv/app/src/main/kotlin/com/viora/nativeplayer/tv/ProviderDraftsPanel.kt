package com.viora.nativeplayer.tv

import android.app.AlertDialog
import android.content.Context
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.text.InputFilter
import android.text.InputType
import android.view.KeyEvent
import android.view.View
import android.view.ViewTreeObserver
import android.view.WindowInsets
import android.view.inputmethod.EditorInfo
import android.view.inputmethod.InputMethodManager
import android.widget.EditText
import android.widget.LinearLayout
import androidx.activity.ComponentActivity
import java.util.UUID
import java.util.concurrent.Executors

/** A small Library subdialog. The selected rows do not have connection or play actions. */
internal class ProviderDraftsPanel(
    private val host: ComponentActivity,
    private val visibleInLibrary: () -> Boolean,
) {
    private val store by lazy { ProviderDraftStore(host.filesDir) }
    private val main = Handler(Looper.getMainLooper())
    private var dialog: AlertDialog? = null
    private var launcher: View? = null
    private var epoch = 0L
    private var running = false

    fun open(anchor: View) {
        if (!visibleInLibrary() || launcher != null || host.isFinishing || host.isDestroyed) return
        launcher = anchor
        ++epoch
        load(null)
    }

    fun hide() {
        ++epoch
        running = false
        launcher = null
        closeDialog()
    }

    private fun restoreLauncher() {
        val anchor = launcher
        hide()
        if (visibleInLibrary() && !host.isFinishing && !host.isDestroyed) anchor?.requestFocus()
    }

    private fun closeDialog() {
        dialog?.setOnDismissListener(null)
        dialog?.dismiss()
        dialog = null
    }

    private fun show(next: AlertDialog, closed: () -> Unit) {
        closeDialog()
        dialog = next
        next.setOnDismissListener {
            if (dialog === next) {
                dialog = null
                closed()
            }
        }
        next.show()
    }

    private fun <T : Any> run(work: () -> T, done: (T) -> Unit) {
        if (running) return
        running = true
        val ticket = epoch
        // The app-private store is serialized across Activity recreations.
        worker.execute {
            val answer = work()
            main.post {
                if (epoch != ticket || launcher == null || host.isFinishing || host.isDestroyed ||
                    !visibleInLibrary()) return@post
                running = false
                done(answer)
            }
        }
    }

    private fun load(focus: UUID?) = run({ store.read() }) { state ->
        when (state) {
            is ProviderDraftStore.Read.Snapshot -> showList(state, focus)
            ProviderDraftStore.Read.Corrupt -> problem(R.string.provider_drafts_corrupt)
            ProviderDraftStore.Read.Unavailable -> problem(R.string.provider_drafts_unreadable)
        }
    }

    private fun showList(snapshot: ProviderDraftStore.Read.Snapshot, focus: UUID?) {
        val includeAdd = snapshot.rows.size < ProviderDraftStore.CAPACITY
        val offset = if (includeAdd) 1 else 0
        val labels = ArrayList<String>(snapshot.rows.size + offset)
        if (includeAdd) labels.add(host.getString(R.string.provider_draft_add))
        snapshot.rows.forEach { labels.add(row(it)) }
        val selected = snapshot.rows.indexOfFirst { it.key == focus }.let { if (it < 0) 0 else it + offset }
        val next = AlertDialog.Builder(host)
            .setTitle(R.string.provider_drafts_title)
            .setItems(labels.toTypedArray()) { _, index ->
                if (includeAdd && index == 0) chooseProvider(snapshot)
                else actions(snapshot, snapshot.rows[index - offset])
            }
            .setNegativeButton(android.R.string.cancel, null).create()
        show(next, ::restoreLauncher)
        next.listView.requestFocus()
        // Titles may repeat, so restore the row selected by UUID, not title.
        next.listView.setSelection(selected)
    }

    private fun chooseProvider(snapshot: ProviderDraftStore.Read.Snapshot) {
        val kinds = DraftProvider.entries
        val next = AlertDialog.Builder(host)
            .setTitle(R.string.provider_draft_choose_type)
            .setItems(kinds.map { it.title }.toTypedArray()) { _, index ->
                editor(snapshot, kinds[index], null)
            }
            .setNegativeButton(android.R.string.cancel, null).create()
        show(next) { showList(snapshot, null) }
    }

    private fun actions(snapshot: ProviderDraftStore.Read.Snapshot, selected: ProviderDraft) {
        val index = snapshot.rows.indexOfFirst { it.key == selected.key }
        if (index < 0) return
        val entries = buildList {
            add(R.string.provider_draft_rename)
            if (index > 0) add(R.string.provider_draft_move_earlier)
            if (index < snapshot.rows.lastIndex) add(R.string.provider_draft_move_later)
            add(R.string.provider_draft_remove)
        }
        val next = AlertDialog.Builder(host)
            .setTitle(row(selected))
            .setItems(entries.map { host.getString(it) }.toTypedArray()) { source, action ->
                if (dialog !== source || running || launcher == null || !visibleInLibrary() ||
                    host.isFinishing || host.isDestroyed) return@setItems
                when (entries.getOrNull(action)) {
                    R.string.provider_draft_rename -> editor(snapshot, selected.provider, selected)
                    R.string.provider_draft_move_earlier -> move(snapshot, selected.key, ProviderDraftStore.Move.EARLIER)
                    R.string.provider_draft_move_later -> move(snapshot, selected.key, ProviderDraftStore.Move.LATER)
                    R.string.provider_draft_remove -> confirmRemoval(snapshot, selected)
                    else -> Unit
                }
            }
            .setNegativeButton(android.R.string.cancel, null).create()
        show(next) { showList(snapshot, selected.key) }
    }

    private fun move(snapshot: ProviderDraftStore.Read.Snapshot, key: UUID, direction: ProviderDraftStore.Move) {
        // Suppress the action menu's cancel callback while its explicit move is committed.
        closeDialog()
        run({ store.move(snapshot, key, direction) }) { changed(it, key) }
    }

    private fun editor(snapshot: ProviderDraftStore.Read.Snapshot, provider: DraftProvider, prior: ProviderDraft?) {
        val spacing = (24 * host.resources.displayMetrics.density).toInt()
        val label = DraftNameField(host).apply {
            hint = host.getString(R.string.provider_draft_label_hint)
            id = View.generateViewId()
            inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS
            setSingleLine(true)
            imeOptions = EditorInfo.IME_ACTION_DONE or EditorInfo.IME_FLAG_NO_EXTRACT_UI
            filters = arrayOf(InputFilter.LengthFilter(256))
            setText(prior?.label.orEmpty())
            setSelection(text.length)
        }
        val form = LinearLayout(host).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(spacing, 0, spacing, 0)
            addView(label, LinearLayout.LayoutParams(-1, -2))
        }
        val next = AlertDialog.Builder(host)
            .setTitle(host.getString(R.string.provider_draft_editor_title, provider.title))
            .setView(form).setNegativeButton(android.R.string.cancel, null)
            .setPositiveButton(R.string.provider_draft_save, null).create()
        show(next) { showList(snapshot, prior?.key) }
        val cancel = next.getButton(AlertDialog.BUTTON_NEGATIVE)
        val positive = next.getButton(AlertDialog.BUTTON_POSITIVE)
        cancel.nextFocusUpId = label.id
        positive.nextFocusUpId = label.id
        label.nextFocusDownId = cancel.id
        label.nextFocusForwardId = cancel.id
        fun editing() = dialog === next && next.isShowing && !running && launcher != null &&
            visibleInLibrary() && label.hasFocus()
        fun leaveEditor(): Boolean {
            if (!editing()) return false
            // Done only exits text entry. Only a separate, explicit Save can write.
            cancel.isFocusableInTouchMode = true
            if (!cancel.requestFocus() || !cancel.hasFocus()) return false
            host.getSystemService(InputMethodManager::class.java)?.hideSoftInputFromWindow(label.windowToken, 0)
            return true
        }
        label.setOnEditorActionListener { _, action, _ ->
            action == EditorInfo.IME_ACTION_DONE && leaveEditor()
        }
        label.leaveOnDown = ::leaveEditor
        label.setOnKeyListener { _, key, event ->
            if (key != KeyEvent.KEYCODE_DPAD_DOWN || !editing() || !label.hasWindowFocus()) false
            else if (label.ownsHiddenImeInput()) event.isDraftEditorDown() && leaveEditor()
            else when (event.action) {
                // Leave the original post-IME behavior intact if the keyboard is visible
                // or its state isn't available on this platform.
                KeyEvent.ACTION_DOWN -> true
                KeyEvent.ACTION_UP -> {
                    if (!event.isCanceled) leaveEditor()
                    true
                }
                else -> false
            }
        }
        positive.setOnClickListener {
            if (running) return@setOnClickListener
            val text = label.text.toString()
            positive.isEnabled = false
            next.getButton(AlertDialog.BUTTON_NEGATIVE).isEnabled = false
            next.setCancelable(false)
            run({
                if (prior == null) store.add(snapshot, provider, text) else store.edit(snapshot, prior.key, text)
            }) { result ->
                if (result == ProviderDraftStore.Mutation.InvalidLabel && dialog === next) {
                    positive.isEnabled = true
                    next.getButton(AlertDialog.BUTTON_NEGATIVE).isEnabled = true
                    next.setCancelable(true)
                    label.error = host.getString(R.string.provider_draft_bad_label)
                    label.requestFocus()
                } else changed(result, prior?.key)
            }
        }
    }

    private class DraftNameField(context: Context) : EditText(context) {
        var leaveOnDown: (() -> Boolean)? = null

        fun ownsHiddenImeInput() = Build.VERSION.SDK_INT >= Build.VERSION_CODES.R &&
            isAttachedToWindow && isShown && hasFocus() && hasWindowFocus() &&
            rootWindowInsets?.isVisible(WindowInsets.Type.ime()) == false

        override fun onKeyPreIme(keyCode: Int, event: KeyEvent): Boolean {
            // A just-hidden IME can still receive keys before an ordinary View listener.
            // Once this window owns input and the IME is hidden, leave on the press;
            // never steal navigation from a visible (or unknown) keyboard.
            if (event.isDraftEditorDown() && ownsHiddenImeInput() && leaveOnDown?.invoke() == true) {
                return true
            }
            return super.onKeyPreIme(keyCode, event)
        }
    }

    private fun confirmRemoval(snapshot: ProviderDraftStore.Read.Snapshot, selected: ProviderDraft) {
        val next = AlertDialog.Builder(host)
            .setTitle(R.string.provider_draft_remove_title)
            .setMessage(host.getString(R.string.provider_draft_remove_message, selected.label))
            .setNegativeButton(android.R.string.cancel, null)
            .setPositiveButton(R.string.provider_draft_remove, null).create()
        show(next) { showList(snapshot, selected.key) }
        val decor = next.window?.decorView ?: run { showList(snapshot, selected.key); return }
        val cancel = next.getButton(AlertDialog.BUTTON_NEGATIVE)
        val remove = next.getButton(AlertDialog.BUTTON_POSITIVE)
        // Android can assign default input focus after OnShow. No destructive
        // action before the current dialog owns its window with Cancel focused.
        remove.isEnabled = false
        cancel.isFocusableInTouchMode = true
        cancel.requestFocus()
        val initialFocus = object : ViewTreeObserver.OnWindowFocusChangeListener {
            override fun onWindowFocusChanged(hasFocus: Boolean) {
                if (!hasFocus || dialog !== next || launcher == null || !visibleInLibrary() ||
                    !next.isShowing || host.isFinishing || host.isDestroyed) return
                if (!cancel.hasFocus()) cancel.requestFocus()
                if (!cancel.hasFocus()) return
                decor.viewTreeObserver.removeOnWindowFocusChangeListener(this)
                remove.isEnabled = true
            }
        }
        decor.viewTreeObserver.addOnWindowFocusChangeListener(initialFocus)
        initialFocus.onWindowFocusChanged(decor.hasWindowFocus())
        remove.setOnClickListener {
            if (running) return@setOnClickListener
            next.getButton(AlertDialog.BUTTON_POSITIVE).isEnabled = false
            next.getButton(AlertDialog.BUTTON_NEGATIVE).isEnabled = false
            next.setCancelable(false)
            run({ store.remove(snapshot, selected.key) }) { changed(it, selected.key) }
        }
    }

    private fun changed(result: ProviderDraftStore.Mutation, focus: UUID?) {
        when (result) {
            is ProviderDraftStore.Mutation.Saved -> showList(result.snapshot, result.focus)
            ProviderDraftStore.Mutation.Full -> retry(R.string.provider_drafts_full, focus)
            ProviderDraftStore.Mutation.Stale -> retry(R.string.provider_drafts_stale, focus)
            ProviderDraftStore.Mutation.Corrupt -> problem(R.string.provider_drafts_corrupt)
            ProviderDraftStore.Mutation.InvalidLabel -> retry(R.string.provider_draft_bad_label, focus)
            ProviderDraftStore.Mutation.Unavailable -> retry(R.string.provider_drafts_save_failed, focus)
        }
    }

    private fun retry(message: Int, focus: UUID?) {
        val next = AlertDialog.Builder(host).setTitle(R.string.provider_drafts_title).setMessage(message)
            .setPositiveButton(R.string.provider_drafts_reload) { _, _ -> load(focus) }
            .setNegativeButton(android.R.string.cancel, null).create()
        // Keep the in-process anchor only when the user explicitly rereads.
        next.setOnShowListener { next.getButton(AlertDialog.BUTTON_NEGATIVE).requestFocus() }
        show(next) { if (!running) restoreLauncher() }
    }

    private fun problem(message: Int) {
        val next = AlertDialog.Builder(host).setTitle(R.string.provider_drafts_title).setMessage(message)
            .setPositiveButton(android.R.string.ok, null).create()
        show(next, ::restoreLauncher)
    }

    private fun row(draft: ProviderDraft) = host.getString(R.string.provider_draft_row, draft.provider.title, draft.label)

    companion object {
        private val worker = Executors.newSingleThreadExecutor { job ->
            Thread(job, "viora-provider-drafts").apply { isDaemon = true }
        }
    }
}

private fun KeyEvent.isDraftEditorDown() = keyCode == KeyEvent.KEYCODE_DPAD_DOWN &&
    action == KeyEvent.ACTION_DOWN && repeatCount == 0 && !isCanceled && hasNoModifiers() &&
    flags and KeyEvent.FLAG_SOFT_KEYBOARD == 0
