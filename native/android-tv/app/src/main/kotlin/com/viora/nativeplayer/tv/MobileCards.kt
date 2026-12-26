package com.viora.nativeplayer.tv

import android.text.TextUtils
import android.view.ViewGroup
import android.widget.ImageView
import android.widget.LinearLayout
import androidx.recyclerview.widget.GridLayoutManager
import androidx.recyclerview.widget.LinearLayoutManager
import androidx.recyclerview.widget.RecyclerView
import kotlinx.coroutines.Job
import uniffi.viora_engine.PlaybackRequest
import uniffi.viora_engine.ServerItem
import uniffi.viora_engine.TmdbCard

internal class MobileCard(val title: String, val subtitle: String, val pic: Pic?, val open: () -> Unit)

internal fun MobileActivity.card(o: ServerItem): MobileCard {
    val item = o.item
    val watched = item.userData
    val subtitle = when {
        watched?.played == true -> "已看完"
        watched != null && watched.positionMs > 0 -> "看到 " + PlayerRules.clock(watched.positionMs)
        else -> PlayerRules.posterLine(item)
    }
    val picture = item.primaryImageTag?.takeIf(String::isNotBlank)?.let { tag ->
        Pic("${o.serverId}/${item.id}|primary|$tag") { browser.picture(o, 342) }
    }
    return MobileCard(PlayerRules.title(item), subtitle, picture) { detail(o) }
}

internal fun MobileActivity.card(o: TmdbCard): MobileCard {
    val picture = o.posterPath?.takeIf(String::isNotBlank)?.let { path ->
        Pic("tmdb|$path|w342") { PlaybackRequest(browser.tmdbImage(path, "w342"), emptyList()) }
    }
    return MobileCard(o.title, PlayerRules.posterLine(o), picture) { detail(o) }
}

internal fun MobileActivity.artwork(target: ImageView, source: suspend () -> PlaybackRequest?) {
    val marker = Any()
    target.tag = marker
    target.setImageDrawable(null)
    work {
        val request = source() ?: return@work
        val bitmap = images.get(Pic(request.url) { request }, 960, 540, full = true)
        if (target.tag === marker) target.setImageBitmap(bitmap)
    }
}

internal fun MobileActivity.shelf(body: LinearLayout, title: String, cards: List<MobileCard>) {
    if (cards.isEmpty()) return
    if (title.isNotEmpty()) body.addView(label(title, 19, bold = true), linear(FILL, top = dp(20), bottom = dp(8)))
    body.addView(posters(cards, horizontal = true), linear(FILL, dp(248)))
}

internal fun mobileColumns(widthDp: Int) = (widthDp / 116).coerceIn(2, 10)

internal fun MobileActivity.posters(cards: List<MobileCard>, horizontal: Boolean): RecyclerView {
    val list = RecyclerView(this)
    if (horizontal) {
        list.layoutManager = LinearLayoutManager(this, LinearLayoutManager.HORIZONTAL, false)
    } else {
        val grid = GridLayoutManager(this, mobileColumns(resources.configuration.screenWidthDp))
        list.layoutManager = grid
        list.setPadding(dp(8), 0, dp(8), dp(20))
        list.clipToPadding = false
        list.addOnLayoutChangeListener { _, l, _, r, _, _, _, _, _ ->
            val columns = mobileColumns(((r - l) / resources.displayMetrics.density).toInt())
            if (grid.spanCount != columns) grid.spanCount = columns
        }
    }
    class Holder(val box: LinearLayout) : RecyclerView.ViewHolder(box) {
        var loading: Job? = null
        val image = object : ImageView(this@posters) {
            override fun onMeasure(widthMeasureSpec: Int, heightMeasureSpec: Int) {
                val side = MeasureSpec.getSize(widthMeasureSpec)
                setMeasuredDimension(side, side * 3 / 2)
            }
        }.apply {
            scaleType = ImageView.ScaleType.CENTER_CROP
            background = Tv.round(Tv.PANEL, dp(10).toFloat())
            clipToOutline = true
        }
        val title = label("", 14, bold = true)
        val info = label("", 12, Tv.TEXT2)
        init {
            box.layoutParams = RecyclerView.LayoutParams(if (horizontal) dp(132) else FILL, WRAP)
            box.setPadding(dp(5), dp(4), dp(5), dp(10))
            box.addView(image, linear(FILL))
            for (name in listOf(title, info)) {
                name.maxLines = 1
                name.ellipsize = TextUtils.TruncateAt.END
                box.addView(name, linear(FILL, top = dp(if (name === title) 6 else 2)))
            }
        }
    }
    list.adapter = object : RecyclerView.Adapter<Holder>() {
        override fun onCreateViewHolder(parent: ViewGroup, type: Int) = Holder(column())
        override fun getItemCount() = cards.size
        override fun onBindViewHolder(holder: Holder, position: Int) {
            val card = cards[position]
            holder.title.text = card.title
            holder.info.text = card.subtitle
            holder.box.touch(card.open)
            holder.loading?.cancel()
            holder.image.setImageDrawable(null)
            holder.loading = card.pic?.let { pic -> work { holder.image.setImageBitmap(images.get(pic, 342, 513)) } }
        }
        override fun onViewRecycled(holder: Holder) {
            holder.loading?.cancel()
            holder.image.setImageDrawable(null)
        }
    }
    return list
}
