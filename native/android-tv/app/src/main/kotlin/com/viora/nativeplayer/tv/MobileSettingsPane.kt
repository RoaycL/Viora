package com.viora.nativeplayer.tv

import android.view.View
import android.widget.LinearLayout
import android.widget.ScrollView

// Flutter uses 1,100 design units after scaling the shorter side to 720. Native
// controls also need room for a readable label, value and touch target at large font sizes.
internal fun wideSettings(width: Int, height: Int, fontScale: Float): Boolean {
    val short = minOf(width, height).coerceIn(324, 648)
    return width * 720 >= 1100 * short && width >= 600 + 240 * (fontScale - 1f).coerceAtLeast(0f)
}

internal val MobileActivity.hasSettingsRail get() = with(resources.configuration) {
    // Rotating during a search must keep its results and the Back route to them.
    settingsQuery.isBlank() && wideSettings(screenWidthDp, screenHeightDp, fontScale)
}

/** The activity owns navigation and the right-hand ScrollView, including nested forms. */
internal class MobileSettingsPane(private val app: MobileActivity) {
    val wide get() = app.hasSettingsRail
    private var offset = 0
    private var focusSelection = false

    fun wrap(content: ScrollView, category: String?, depth: Int): View {
        if (category == null) return content
        val menu = app.column()
        val rail = ScrollView(app).apply {
            isVerticalScrollBarEnabled = false
            addView(menu, FILL, WRAP)
            setOnScrollChangeListener { _, _, y, _, _ -> offset = y }
        }
        var selected: View? = null
        app.settingsCategories { title, _, icon, color, build ->
            val active = title == category
            val item = app.row {
                minimumHeight = app.dp(50)
                setPadding(app.dp(14), app.dp(10), app.dp(12), app.dp(10))
                isSelected = active
                if (active) background = Tv.round(0x33A9B6FF, app.dp(14).toFloat())
                addView(app.icon(icon, app.dp(21), color))
                addView(app.label(title, 15, if (active) Tv.ACCENT else Tv.WHITE, active),
                    linear(0, start = app.dp(12), weight = 1f))
                with(app) {
                    touch {
                        if (active && depth == 2) return@touch
                        focusSelection = isFocused && !isInTouchMode
                        selectSettingsCategory(title) { MobileForm(app, it).build() }
                    }
                }
            }
            if (active) selected = item
            menu.addView(item, linear(FILL, bottom = app.dp(4)))
        }
        if (focusSelection) {
            focusSelection = false
            rail.post { if (rail.isShown) selected?.requestFocus() }
        }
        rail.addOnLayoutChangeListener { _, _, _, _, _, _, _, _, _ ->
            val row = selected ?: return@addOnLayoutChangeListener
            if (rail.height > 0) rail.scrollTo(0, offset.coerceIn(minOf(row.bottom - rail.height, row.top), row.top))
        }
        // Changing the width only hides the rail. Never replace an active EditText or restart a sync.
        return object : LinearLayout(app) {
            init {
                orientation = HORIZONTAL
                addView(rail, linear(0, FILL, top = app.dp(6), start = app.dp(16), bottom = app.dp(8)))
                addView(content, linear(0, FILL, weight = 1f))
            }

            override fun onMeasure(widthMeasureSpec: Int, heightMeasureSpec: Int) {
                rail.visibility = if (wide) VISIBLE else GONE
                rail.layoutParams.width = (MeasureSpec.getSize(widthMeasureSpec) * 28 / 100)
                    .coerceIn(app.dp(184), app.dp(306))
                super.onMeasure(widthMeasureSpec, heightMeasureSpec)
            }
        }
    }
}
