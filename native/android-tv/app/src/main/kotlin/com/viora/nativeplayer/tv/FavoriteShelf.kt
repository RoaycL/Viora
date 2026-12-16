package com.viora.nativeplayer.tv

import android.content.Context
import android.graphics.drawable.GradientDrawable
import android.text.TextUtils
import android.util.TypedValue
import android.view.Gravity
import android.view.KeyEvent
import android.view.View
import android.view.ViewGroup
import android.widget.BaseAdapter
import android.widget.Button
import android.widget.GridView
import android.widget.LinearLayout
import android.widget.TextView
import kotlin.math.roundToInt

/** Debug-only shelf. Like SliverFillGrid, recycle cards rather than inflating the whole library. */
internal class FavoriteShelf(context: Context, tabId: Int) : LinearLayout(context) {
    private val scale = resources.displayMetrics.widthPixels / TvShellLayout.width.toFloat()
    private fun px(value: Int) = (value * scale).roundToInt()
    private var rows = emptyList<CatalogRefresh.Row>()

    val refresh = Button(context).apply {
        id = R.id.favorites_refresh
        setText(R.string.favorites_refresh)
        setBackgroundResource(R.drawable.home_tab)
        setTextColor(-1)
        nextFocusUpId = tabId
    }

    private val cards = object : BaseAdapter() {
        override fun getCount() = rows.size
        override fun getItem(position: Int) = rows[position]
        override fun getItemId(position: Int) = position.toLong()
        override fun getView(position: Int, recycled: View?, parent: ViewGroup): View {
            val item = getItem(position)
            return (recycled as? Poster ?: Poster(context)).apply {
                tag = item.id
                title.text = item.title
                caption.setText(if (item.type == "Movie") R.string.favorites_movie else R.string.favorites_series)
            }
        }
    }

    private val grid = GridView(context).apply {
        id = R.id.favorites_grid
        nextFocusUpId = refresh.id
        // Same 1920-wide canvas, 220-wide poster, 24 gap and 96 safe areas as the stable grid.
        numColumns = (TvShellLayout.width - 2 * TvShellLayout.safeH + 24) / (220 + 24)
        horizontalSpacing = px(24)
        verticalSpacing = px(32)
        stretchMode = GridView.STRETCH_COLUMN_WIDTH
        adapter = cards
        visibility = GONE
        // A read-only card is not an invitation to launch an unrelated movie or toggle a favorite.
        setOnKeyListener { _, code, _ ->
            code == KeyEvent.KEYCODE_DPAD_CENTER || code == KeyEvent.KEYCODE_ENTER || code == KeyEvent.KEYCODE_NUMPAD_ENTER
        }
    }

    init {
        orientation = VERTICAL
        isSaveEnabled = false
        addView(refresh, LayoutParams(LayoutParams.MATCH_PARENT, LayoutParams.WRAP_CONTENT))
        addView(grid, LayoutParams(LayoutParams.MATCH_PARENT, 0, 1f))
        refresh.nextFocusDownId = grid.id
    }

    fun focusContent() {
        if (rows.isEmpty()) {
            refresh.requestFocus()
        } else {
            val position = grid.selectedItemPosition.coerceAtLeast(0)
            grid.requestFocus()
            grid.setSelection(position)
        }
    }

    fun render(result: PreviewLibrary.Favorites?): String {
        // A transient failure may keep only this already-authenticated binding's last complete set.
        if (result != null && result.rows == null && rows.isNotEmpty()) {
            return context.getString(R.string.favorites_stale)
        }
        val restore = hasFocus()
        val oldId = rows.getOrNull(grid.selectedItemPosition)?.id
        rows = result?.rows.orEmpty()
        cards.notifyDataSetChanged()
        grid.visibility = if (rows.isEmpty()) GONE else VISIBLE
        if (rows.isNotEmpty()) grid.setSelection(rows.indexOfFirst { it.id == oldId }.coerceAtLeast(0))
        if (restore) focusContent()
        return when {
            result?.rows == null -> context.getString(R.string.favorites_failed)
            rows.isEmpty() -> context.getString(R.string.favorites_empty)
            else -> context.getString(R.string.favorites_count, rows.size)
        }
    }

    // Local placeholder art, never an image request. Selection follows the grid's D-pad cursor.
    private inner class Poster(context: Context) : LinearLayout(context) {
        val title = TextView(context).apply {
            gravity = Gravity.BOTTOM
            setPadding(px(14), px(14), px(14), px(14))
            setTextSize(TypedValue.COMPLEX_UNIT_PX, px(24).toFloat())
            setTextColor(-1)
            maxLines = 2
            ellipsize = TextUtils.TruncateAt.END
            background = GradientDrawable(GradientDrawable.Orientation.TL_BR, intArrayOf(
                0xFF395B88.toInt(), 0xFF18202E.toInt(),
            )).apply { cornerRadius = px(12).toFloat() }
        }
        val caption = TextView(context).apply {
            setTextSize(TypedValue.COMPLEX_UNIT_PX, px(20).toFloat())
            setTextColor(0xC7FFFFFF.toInt())
            gravity = Gravity.CENTER_VERTICAL
        }

        init {
            orientation = VERTICAL
            setBackgroundResource(R.drawable.home_tab)
            setPadding(px(6), px(6), px(6), px(6))
            addView(title, LayoutParams(LayoutParams.MATCH_PARENT, px(330)))
            addView(caption, LayoutParams(LayoutParams.MATCH_PARENT, px(64)))
        }
    }
}
