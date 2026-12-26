package com.viora.nativeplayer.tv

import android.graphics.drawable.GradientDrawable
import android.text.SpannableString
import android.text.Spanned
import android.text.TextUtils
import android.text.style.ImageSpan
import android.view.Gravity
import android.view.View
import android.widget.FrameLayout
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.TextView
import kotlinx.coroutines.CancellationException
import uniffi.viora_engine.PlaybackRequest
import uniffi.viora_engine.TmdbPerson

/** Reflow the same views when the window changes. Never restart discovery on rotation. */
internal fun MobileActivity.detailLayout(hero: View, playback: View): View =
    object : LinearLayout(this) {
        private val art = linear(FILL)
        private val panel = linear(FILL, top = dp(14))
        init {
            orientation = VERTICAL
            gravity = Gravity.CENTER_VERTICAL
            addView(hero, art)
            addView(playback, panel)
        }

        override fun onMeasure(widthMeasureSpec: Int, heightMeasureSpec: Int) {
            val wide = MeasureSpec.getSize(widthMeasureSpec) >= dp(560)
            orientation = if (wide) HORIZONTAL else VERTICAL
            art.width = if (wide) 0 else FILL
            panel.width = art.width
            art.weight = if (wide) 1.15f else 0f
            panel.weight = if (wide) 1f else 0f
            panel.topMargin = if (wide) 0 else dp(14)
            panel.leftMargin = if (wide) dp(18) else 0
            super.onMeasure(widthMeasureSpec, heightMeasureSpec)
        }
    }

/** Text determines the minimum height too, so long titles and enlarged fonts do not clip. */
internal class MobileHero(private val app: MobileActivity, kind: String) : FrameLayout(app) {
    // The bitmap's intrinsic height must not resize the surrounding ScrollView after loading.
    val picture = object : ImageView(app) {
        override fun onMeasure(widthMeasureSpec: Int, heightMeasureSpec: Int) {
            setMeasuredDimension(MeasureSpec.getSize(widthMeasureSpec),
                if (MeasureSpec.getMode(heightMeasureSpec) == MeasureSpec.EXACTLY) MeasureSpec.getSize(heightMeasureSpec) else 0)
        }
    }.apply { scaleType = ImageView.ScaleType.CENTER_CROP }
    val heading = app.label("", 27, Tv.WHITE, true)
    val original = app.label("", 13, Tv.TEXT2)
    val facts = app.label("", 14, Tv.TEXT2)
    val score = app.label("", 13, Tv.RATING, true)

    init {
        with(app) {
            clipRound(dp(22).toFloat())
            background = GradientDrawable(GradientDrawable.Orientation.TL_BR,
                intArrayOf(0xFF38476A.toInt(), 0xFF1A233A.toInt(), 0xFF101521.toInt()))
            addView(icon(Icon.MOVIE_FILTER_OUTLINED, dp(58), Tv.GLASS_STRONG),
                frame(dp(58), dp(58), Gravity.TOP or Gravity.END, right = dp(24), top = dp(24)))
            addView(picture, frame(FILL, FILL))
            addView(View(app).apply {
                background = GradientDrawable(GradientDrawable.Orientation.TOP_BOTTOM,
                    intArrayOf(0x0B0A1020, 0x200A1020, 0xB0080C16.toInt(), 0xF8090D18.toInt()))
            }, frame(FILL, FILL))
            val badges = row {
                addView(label(kind, 12, Tv.WHITE, true).apply {
                    setPadding(dp(9), dp(4), dp(9), dp(4))
                    background = Tv.round(0xA61C2437.toInt(), dp(8).toFloat(), dp(1), Tv.GLASS_STRONG)
                })
                addView(score, linear(start = dp(10)))
            }
            heading.setShadowLayer(dp(8).toFloat(), 0f, 1f, 0xAA000000.toInt())
            original.maxLines = 2
            original.ellipsize = TextUtils.TruncateAt.END
            addView(column {
                setPadding(dp(18), dp(80), dp(18), dp(18))
                addView(badges, linear(FILL))
                addView(heading, linear(FILL, top = dp(7)))
                addView(original, linear(FILL, top = dp(2)))
                addView(facts, linear(FILL, top = dp(8)))
            }, frame(FILL, WRAP, Gravity.BOTTOM))
        }
    }

    override fun onMeasure(widthMeasureSpec: Int, heightMeasureSpec: Int) {
        val limit = (app.viewportHeight - app.dp(14)).coerceIn(app.dp(210), app.dp(350))
        val height = (MeasureSpec.getSize(widthMeasureSpec) * 4 / 5).coerceIn(app.dp(210), limit)
        if (minimumHeight != height) minimumHeight = height
        super.onMeasure(widthMeasureSpec, heightMeasureSpec)
    }
}

/** Keep the icon and title centred together even in a full-width button. */
internal fun MobileActivity.leadingIcon(button: TextView, symbol: Icon, size: Int = 20): TextView {
    val icon = IconDrawable(symbol, button.currentTextColor).apply { setBounds(0, 0, dp(size), dp(size)) }
    button.contentDescription = button.text
    button.text = SpannableString("\uFFFC ${button.text}").apply {
        setSpan(ImageSpan(icon, ImageSpan.ALIGN_BOTTOM), 0, 1, Spanned.SPAN_EXCLUSIVE_EXCLUSIVE)
    }
    return button
}

internal fun MobileActivity.detailAction(symbol: Icon, caption: String, color: Int, action: () -> Unit) =
    label(caption, 12, color, true).apply {
        gravity = Gravity.CENTER
        setCompoundDrawablesWithIntrinsicBounds(null, IconDrawable(symbol, color, dp(21)), null, null)
        compoundDrawablePadding = dp(5)
        minHeight = dp(62)
        setPadding(dp(2), dp(8), dp(2), dp(8))
        touch(action)
    }

/** Hide the disclosure when the whole text already fits. */
internal fun MobileActivity.description(title: String, text: String): View = column {
    val summary = label(text, 15, Tv.TEXT2).apply {
        setLineSpacing(dp(5).toFloat(), 1f)
        maxLines = 4
        ellipsize = TextUtils.TruncateAt.END
    }
    val more = label("展开", 13, Tv.ACCENT, true).apply {
        gravity = Gravity.CENTER
        minimumWidth = dp(48)
        minHeight = dp(48)
        visibility = View.INVISIBLE
        touch {
            val expand = summary.maxLines == 4
            summary.maxLines = if (expand) Int.MAX_VALUE else 4
            this.text = if (expand) "收起" else "展开"
        }
    }
    summary.addOnLayoutChangeListener { _, _, _, _, _, _, _, _, _ ->
        val layout = summary.layout ?: return@addOnLayoutChangeListener
        val long = layout.lineCount > 4 || layout.lineCount > 0 && layout.getEllipsisCount(layout.lineCount - 1) > 0
        more.visibility = if (long) View.VISIBLE else View.INVISIBLE
    }
    addView(row {
        addView(label(title, 19, bold = true), linear(0, weight = 1f))
        addView(more)
    }, linear(FILL, top = dp(8)))
    addView(summary, linear(FILL))
}

internal fun MobileActivity.card(person: TmdbPerson): MobileCard {
    val pic = person.profilePath?.let { path ->
        Pic("tmdb|$path|w185") { PlaybackRequest(browser.tmdbImage(path, "w185"), emptyList()) }
    }
    return MobileCard(person.name, person.role.orEmpty(), pic, Shape.PERSON) {
        page("演职员") { body ->
            val portrait = ImageView(this).apply {
                scaleType = ImageView.ScaleType.CENTER_CROP
                background = Tv.round(Tv.GLASS_STRONG, dp(14).toFloat())
                clipToOutline = true
            }
            val credit = label("正在加载作品…", 13, Tv.ACCENT, true)
            val name = label(person.name, 23, Tv.WHITE, true)
            body.addView(row {
                background = surface(22)
                setPadding(dp(16), dp(16), dp(16), dp(16))
                addView(FrameLayout(this@card).apply {
                    addView(icon(Icon.PERSON, dp(36), Tv.MUTED), frame(dp(36), dp(36), Gravity.CENTER))
                    addView(portrait, frame(FILL, FILL))
                }, linear(dp(86), dp(129)))
                addView(column {
                    addView(name)
                    person.role?.takeIf { it.isNotBlank() }?.let {
                        addView(label(it, 14, Tv.TEXT2), linear(FILL, top = dp(5)))
                    }
                    addView(credit, linear(FILL, top = dp(10)))
                }, linear(0, start = dp(16), weight = 1f))
            }, linear(FILL))
            fun photo(path: String?) {
                if (path != null) artwork(portrait) { PlaybackRequest(browser.tmdbImage(path, "w342"), emptyList()) }
            }
            photo(person.profilePath)
            work {
                try {
                    val result = browser.person(person.id)
                    if (person.profilePath == null) photo(result.person?.profilePath)
                    val bio = result.person?.biography ?: person.biography
                    if (!bio.isNullOrBlank()) body.addView(description("人物简介", bio), linear(FILL))
                    credit.text = if (result.credits.isEmpty()) "暂无作品" else "${result.credits.size} 部作品"
                    shelf(body, "参与作品", result.credits.map(::card))
                } catch (cancelled: CancellationException) {
                    throw cancelled
                } catch (failure: Exception) {
                    credit.text = "作品加载失败"
                    body.addView(row("重新加载", EngineBrowser.describe(failure).lineSequence().first(), Icon.REFRESH, Tv.WARN, ::refresh),
                        linear(FILL, top = dp(14)))
                }
            }
        }
    }
}
