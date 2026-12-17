package com.viora.nativeplayer.tv

import android.text.Editable
import android.text.TextUtils
import android.text.TextWatcher
import android.util.Log
import android.view.Gravity
import android.view.KeyEvent
import android.view.View
import android.view.inputmethod.EditorInfo
import android.view.inputmethod.InputMethodManager
import android.widget.Button
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.TextView
import java.util.concurrent.Executor

/** One activity, one fully verified in-process fixture binding, no saved query or ticket. */
internal class CatalogSearch(private val activity: MainActivity, private val worker: Executor) {
    private var titles: List<String>? = null
    val hasSnapshot: Boolean get() = titles != null
    private class Candidate(val index: Int, val item: CatalogRefresh.Row)
    private var candidate: Candidate? = null
    private var panel: View? = null
    @Volatile private var request: Any? = null

    fun replace(rows: List<CatalogRefresh.Row>?, playable: CatalogRefresh.Row? = null) {
        hide()
        titles = rows?.map { it.title }
        candidate = if (rows == null || playable == null) null else
            searchMovieIndex(rows, playable)?.let { Candidate(it, playable) }
    }

    fun hide() {
        request = null
        panel?.let {
            activity.cancelSearchMovie()
            (it.parent as LinearLayout).removeView(it)
        }
        panel = null
    }

    fun focus() {
        panel?.findViewById<EditText>(R.id.search_query)?.requestFocus()
    }

    fun show(tab: Button, status: TextView): Boolean {
        val parent = activity.findViewById<LinearLayout>(R.id.home_content)
        val view = activity.layoutInflater.inflate(R.layout.catalog_search, parent, false)
        view.isSaveFromParentEnabled = false
        parent.addView(view, parent.indexOfChild(status))
        panel = view
        val query = view.findViewById<EditText>(R.id.search_query)
        val submit = view.findViewById<Button>(R.id.search_submit)
        val clear = view.findViewById<Button>(R.id.search_clear)
        val results = view.findViewById<LinearLayout>(R.id.search_results)
        val scroll = view.findViewById<ScrollView>(R.id.search_scroll)
        val ime = activity.getSystemService(InputMethodManager::class.java)
        val source = titles
        val prompt = when {
            source == null -> R.string.search_missing
            source.isEmpty() -> R.string.preview_catalog_empty
            else -> R.string.search_prompt
        }

        fun reset() {
            activity.cancelSearchMovie()
            request = null
            if (results.hasFocus()) submit.requestFocus()
            results.removeAllViews()
            scroll.scrollTo(0, 0)
            submit.nextFocusDownId = submit.id
            clear.nextFocusDownId = clear.id
            status.setText(prompt)
        }

        fun search() {
            if (view !== panel || request != null) return
            ime?.hideSoftInputFromWindow(query.windowToken, 0)
            submit.requestFocus()
            reset()
            if (source.isNullOrEmpty()) return
            val text = query.text.toString()
            val bytes = queryBytes(text)
            if (bytes == null) {
                status.setText(R.string.search_query_invalid)
                return
            }
            if (text.isBlank()) return
            val ticket = Any()
            request = ticket
            status.setText(R.string.search_busy)
            worker.execute {
                if (request !== ticket) return@execute
                val hits = try {
                    searchTitles(bytes, source)
                } catch (_: LinkageError) {
                    Log.w("VioraTV", "preview_search_core_unavailable")
                    null
                }
                activity.runOnUiThread {
                    if (request !== ticket || activity.isFinishing || activity.isDestroyed) return@runOnUiThread
                    request = null
                    when {
                        hits == null -> status.setText(R.string.search_unavailable)
                        hits.isEmpty() -> status.setText(R.string.search_no_matches)
                        else -> {
                            render(results, hits, source, submit, status)
                            submit.nextFocusDownId = R.id.search_first
                            clear.nextFocusDownId = R.id.search_first
                            status.text = activity.getString(R.string.search_count, hits.size)
                        }
                    }
                }
            }
        }

        query.nextFocusUpId = tab.id
        // D-pad focus alone must not launch the IME. OK in the editor opens it.
        query.showSoftInputOnFocus = false
        query.setOnClickListener { ime?.showSoftInput(query, 0) }
        query.setOnFocusChangeListener { _, focused ->
            if (!focused) ime?.hideSoftInputFromWindow(query.windowToken, 0)
        }
        query.setOnKeyListener { _, key, event ->
            val target = when (key) {
                KeyEvent.KEYCODE_DPAD_UP -> tab
                KeyEvent.KEYCODE_DPAD_DOWN -> submit
                else -> return@setOnKeyListener false // Preserve the editor's left/right caret.
            }
            if (event.action == KeyEvent.ACTION_DOWN && event.repeatCount == 0) target.requestFocus()
            true
        }
        query.setOnEditorActionListener { _, action, event ->
            when {
                event != null && (event.keyCode == KeyEvent.KEYCODE_ENTER ||
                    event.keyCode == KeyEvent.KEYCODE_NUMPAD_ENTER) -> {
                    if (event.action == KeyEvent.ACTION_DOWN && event.repeatCount == 0) search()
                    true
                }
                action == EditorInfo.IME_ACTION_SEARCH || action == EditorInfo.IME_ACTION_DONE -> {
                    search()
                    true
                }
                else -> false
            }
        }
        query.addTextChangedListener(object : TextWatcher {
            override fun beforeTextChanged(s: CharSequence?, start: Int, count: Int, after: Int) = Unit
            override fun onTextChanged(s: CharSequence?, start: Int, before: Int, count: Int) = Unit
            override fun afterTextChanged(s: Editable?) { if (panel === view) reset() }
        })
        submit.setOnClickListener { search() }
        clear.setOnClickListener {
            query.text.clear()
            query.requestFocus()
        }
        reset()
        return true
    }

    private fun render(
        results: LinearLayout, hits: List<Int>, source: List<String>, submit: Button, status: TextView,
    ) {
        var previous: View = submit
        hits.forEachIndexed { index, sourceIndex ->
            val title = source[sourceIndex]
            val row = TextView(activity).apply {
                id = if (index == 0) R.id.search_first else View.generateViewId()
                text = title
                isFocusable = true
                gravity = Gravity.CENTER_VERTICAL
                setPadding(24, 12, 24, 12)
                textSize = 20f
                setTextColor(-1)
                setBackgroundResource(R.drawable.home_tab)
                maxLines = 1
                ellipsize = TextUtils.TruncateAt.END
                nextFocusUpId = previous.id
                nextFocusDownId = id
                nextFocusLeftId = submit.id
                nextFocusRightId = id
                val movie = candidate?.takeIf { it.index == sourceIndex }
                if (movie != null) {
                    // An editor submit, synthetic click, stray UP or held OK cannot play.
                    var armed = false
                    setOnFocusChangeListener { _, focused ->
                        if (focused) status.setText(R.string.search_play)
                        else {
                            armed = false
                            activity.cancelSearchMovie()
                            status.text = activity.getString(R.string.search_count, hits.size)
                        }
                    }
                    setOnKeyListener { _, key, event ->
                        if (key == KeyEvent.KEYCODE_ENTER || key == KeyEvent.KEYCODE_NUMPAD_ENTER) {
                            armed = false
                            return@setOnKeyListener true // Do not let a fallback key turn Enter into OK.
                        }
                        if (key != KeyEvent.KEYCODE_DPAD_CENTER) return@setOnKeyListener false
                        val play = armed && event.action == KeyEvent.ACTION_UP && !event.isCanceled
                        armed = event.action == KeyEvent.ACTION_DOWN && event.repeatCount == 0 && !event.isCanceled
                        if (play && candidate === movie && parent === results && title.contentEquals(text)) {
                            status.setText(R.string.search_play) // Clear any previous rejection before a retry.
                            activity.openSearchMovie(this, movie.item) { searchMovieIndex(it, movie.item) != null }
                        }
                        true
                    }
                }
            }
            results.addView(row)
            previous.nextFocusDownId = row.id
            previous = row
        }
    }
}
