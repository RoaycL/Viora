package com.viora.nativeplayer.tv

import android.content.res.ColorStateList
import android.text.TextUtils
import android.view.Gravity
import android.view.View
import android.view.ViewGroup
import android.widget.FrameLayout
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.ProgressBar
import androidx.recyclerview.widget.DiffUtil
import androidx.recyclerview.widget.GridLayoutManager
import androidx.recyclerview.widget.LinearLayoutManager
import androidx.recyclerview.widget.ListAdapter
import androidx.recyclerview.widget.RecyclerView
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Job
import uniffi.viora_engine.ItemKind
import uniffi.viora_engine.PlaybackRequest
import uniffi.viora_engine.ServerItem
import uniffi.viora_engine.TmdbCard

internal class MobileCard(
    val title: String, val subtitle: String, val pic: Pic?, val shape: Shape = Shape.POSTER,
    val score: String? = null, val progress: Int? = null, val source: ServerItem? = null,
    /** Search merges copies of one title: the stable app showed how many in a corner badge. */
    val resources: Int? = null, val longPress: (() -> Unit)? = null, val open: () -> Unit,
)

internal fun MobileActivity.card(o: ServerItem, resources: Int? = null): MobileCard {
    val item = o.item
    val watched = item.userData
    val subtitle = when {
        watched?.played == true -> "已看完"
        watched != null && watched.positionMs > 0 -> "看到 " + PlayerRules.clock(watched.positionMs)
        else -> PlayerRules.posterLine(item, showScore = false)
    }
    val duration = item.runtimeMs ?: 0L
    val progress = if (duration > 0 && watched != null && !watched.played && watched.positionMs > 0) {
        (watched.positionMs.toDouble() / duration * 100).toInt().coerceIn(1, 100)
    } else null
    val picture = item.primaryImageTag?.takeIf(String::isNotBlank)?.let { tag ->
        Pic("${o.serverId}/${item.id}|primary|$tag") { browser.picture(o, 342) }
    }
    return MobileCard(PlayerRules.title(item), subtitle, picture, score = PlayerRules.score(item.communityRating),
        progress = progress, source = o, resources = resources) { detail(o) }
}

/**
 * 继续观看 and 观看记录, as the stable phone app had them: a tap resumes an unfinished title at once;
 * a finished episode on 继续观看 opens its series at the next one; a long press opens the whole series.
 */
internal fun MobileActivity.watchedCard(o: ServerItem, continueWatching: Boolean = false): MobileCard {
    val base = card(o)
    val played = o.item.userData?.played == true
    return MobileCard(base.title, base.subtitle, base.pic, base.shape, base.score, base.progress, o,
        longPress = { openSeries(o) }) { if (played && continueWatching) openSeries(o) else playNow(o) }
}

/** Plays the best version at the resume point; the detail page is where one chooses another. */
internal fun MobileActivity.playNow(o: ServerItem) {
    if (o.item.kind != ItemKind.MOVIE && o.item.kind != ItemKind.EPISODE) return detail(o)
    work {
        val ranked = try {
            browser.ranked(browser.sourcesOf(o.serverId, o.item), o.serverId)
        } catch (cancelled: CancellationException) {
            throw cancelled
        } catch (failure: Exception) {
            return@work toast("播放失败：" + EngineBrowser.describe(failure))
        }
        val best = ranked.firstOrNull() ?: return@work detail(o)
        try {
            browser.requireOwner(best.serverId, best.accountScope)
            val start = browser.resumeAcross(ranked, best)
            browser.rememberServer(best.item, best.serverId)
            play(EnginePlayerActivity.intent(this, best, start))
        } catch (cancelled: CancellationException) {
            throw cancelled
        } catch (failure: Exception) {
            toast("播放失败：" + EngineBrowser.describe(failure))
        }
    }
}

/** The series an episode belongs to; a movie's own page. */
internal fun MobileActivity.openSeries(o: ServerItem) {
    val series = o.item.seriesId?.takeIf { o.item.kind == ItemKind.EPISODE } ?: return detail(o)
    work {
        try {
            detail(ServerItem(o.serverId, browser.item(o.serverId, series)))
        } catch (cancelled: CancellationException) {
            throw cancelled
        } catch (failure: Exception) {
            toast(EngineBrowser.describe(failure))
        }
    }
}

internal fun MobileActivity.card(o: TmdbCard): MobileCard {
    val picture = o.posterPath?.takeIf(String::isNotBlank)?.let { path ->
        Pic("tmdb|$path|w342") { PlaybackRequest(browser.tmdbImage(path, "w342"), emptyList()) }
    }
    val info = listOfNotNull(o.year, if (o.isTv) "剧集" else "电影").joinToString(" · ")
    return MobileCard(o.title, info, picture, score = PlayerRules.score(o.rating)) { detail(o) }
}

internal fun MobileActivity.artwork(target: ImageView, source: suspend () -> PlaybackRequest?): Job {
    val marker = Any()
    target.tag = marker
    target.setImageDrawable(null)
    return work {
        val request = source() ?: return@work
        val bitmap = images.get(Pic(request.url) { request }, 960, 540, full = true)
        if (target.tag === marker) target.setImageBitmap(bitmap)
    }
}

/** Keep the same row and its scroll position as more servers respond. */
internal fun MobileActivity.shelf(body: LinearLayout, title: String, cards: List<MobileCard>) {
    if (cards.isNotEmpty()) updatingShelf(body, title)(cards)
}

internal fun MobileActivity.updatingShelf(
    body: LinearLayout, title: String, openAll: ((LinearLayout) -> Unit)? = null,
): (List<MobileCard>) -> Unit {
    var shown = emptyList<MobileCard>()
    val more = row {
        addView(label("全部", 13, Tv.TEXT2))
        addView(icon(Icon.CHEVRON_RIGHT, dp(17), Tv.TEXT2))
    }
    val heading = row {
        addView(label(title, 19, bold = true), linear(0, weight = 1f))
        addView(more)
        touch { page(title, openAll ?: { showGrid(it, shown) }) }
        minimumHeight = dp(48)
    }
    val list = posters(emptyList(), horizontal = true)
    heading.visibility = View.GONE
    list.visibility = View.GONE
    body.addView(heading, linear(FILL, top = dp(6)))
    body.addView(list, linear(FILL, start = -dp(16), end = -dp(16)))
    return { cards ->
        shown = cards
        heading.visibility = if (cards.isEmpty()) View.GONE else View.VISIBLE
        list.visibility = heading.visibility
        heading.isClickable = cards.size > 3
        heading.isFocusable = heading.isClickable
        more.visibility = if (heading.isClickable) View.VISIBLE else View.GONE
        list.submitPosters(cards)
    }
}

internal fun mobileColumns(widthDp: Int) = (widthDp / 116).coerceIn(2, 10)

internal fun MobileActivity.posterWidth() = dp((resources.configuration.screenWidthDp * 32 / 100).coerceIn(102, 135))

private object SamePoster : DiffUtil.ItemCallback<MobileCard>() {
    override fun areItemsTheSame(a: MobileCard, b: MobileCard) = a === b ||
        (a.source != null && b.source != null && a.source.serverId == b.source.serverId && a.source.item.id == b.source.item.id)

    override fun areContentsTheSame(a: MobileCard, b: MobileCard) = a === b ||
        (a.source != null && a.source == b.source && a.resources == b.resources && a.subtitle == b.subtitle)
}

private abstract class PosterAdapter<H : RecyclerView.ViewHolder> : ListAdapter<MobileCard, H>(SamePoster)

internal fun RecyclerView.submitPosters(cards: List<MobileCard>, committed: Runnable? = null) =
    (adapter as PosterAdapter<*>).submitList(cards, committed)

// A late server can insert rows before the visible title. Keep its identity and the partially
// scrolled row offset, with the old index as a fallback for a removed title or a static shelf.
internal class PosterAnchor(val index: Int, val top: Int, val server: String?, val id: String?) {
    fun position(cards: List<MobileCard>): Int {
        if (id != null) {
            val found = cards.indexOfFirst { it.source?.serverId == server && it.source?.item?.id == id }
            if (found >= 0) return found
        }
        return index.coerceAtMost(cards.lastIndex)
    }
}

internal fun RecyclerView.posterAnchor(): PosterAnchor? {
    val layout = layoutManager as GridLayoutManager
    val index = layout.findFirstVisibleItemPosition()
    val first = layout.findViewByPosition(index) ?: return null
    val source = (adapter as PosterAdapter<*>).currentList.getOrNull(index)?.source
    return PosterAnchor(index, layout.getDecoratedTop(first) - paddingTop, source?.serverId, source?.item?.id)
}

internal fun RecyclerView.restorePosters(anchor: PosterAnchor) {
    val index = anchor.position((adapter as PosterAdapter<*>).currentList)
    if (index >= 0) (layoutManager as GridLayoutManager).scrollToPositionWithOffset(index, anchor.top)
}

internal fun MobileActivity.posters(cards: List<MobileCard>, horizontal: Boolean): RecyclerView {
    val list = RecyclerView(this)
    list.itemAnimator = null
    list.setPadding(dp(10), 0, dp(10), if (horizontal) 0 else dp(20))
    list.clipToPadding = false
    if (horizontal) {
        list.layoutManager = LinearLayoutManager(this, LinearLayoutManager.HORIZONTAL, false)
    } else {
        val grid = GridLayoutManager(this, mobileColumns(resources.configuration.screenWidthDp))
        list.layoutManager = grid
        list.addOnLayoutChangeListener { _, l, _, r, _, _, _, _, _ ->
            val columns = mobileColumns(((r - l) / resources.displayMetrics.density).toInt())
            if (grid.spanCount != columns) grid.spanCount = columns
        }
    }
    class Holder(val box: LinearLayout, shape: Shape) : RecyclerView.ViewHolder(box) {
        var loading: Job? = null
        val image = ImageView(this@posters).apply {
            scaleType = if (shape == Shape.BRAND) ImageView.ScaleType.FIT_CENTER else ImageView.ScaleType.CENTER_CROP
            if (shape == Shape.BRAND) setPadding(dp(14), dp(10), dp(14), dp(10))
        }
        val art = object : FrameLayout(this@posters) {
            override fun onMeasure(widthMeasureSpec: Int, heightMeasureSpec: Int) {
                val side = MeasureSpec.getSize(widthMeasureSpec)
                super.onMeasure(widthMeasureSpec, MeasureSpec.makeMeasureSpec(side * shape.h / shape.w, MeasureSpec.EXACTLY))
            }
        }
        val score = label("", 11, Tv.RATING, true).apply {
            setPadding(dp(6), dp(3), dp(6), dp(3))
            background = Tv.round(0xD4090C14.toInt(), dp(7).toFloat())
        }
        val resources = label("", 10, bold = true).apply { setPadding(dp(6), dp(2), dp(6), dp(2)) }
        val progress = ProgressBar(this@posters, null, android.R.attr.progressBarStyleHorizontal).apply {
            progressTintList = ColorStateList.valueOf(Tv.ACCENT)
            progressBackgroundTintList = ColorStateList.valueOf(0xB0101320.toInt())
        }
        val title = label("", 14, bold = true)
        val info = label("", 12, 0xFFA4AABE.toInt())
        init {
            box.layoutParams = RecyclerView.LayoutParams(if (horizontal) WRAP else FILL, WRAP)
            box.setPadding(dp(6), 0, dp(6), dp(8))
            art.clipRound(dp(if (shape == Shape.PERSON) 200 else 12).toFloat())
            art.addView(icon(if (shape == Shape.PERSON) Icon.PERSON else Icon.MOVIE_FILTER_OUTLINED,
                dp(30), Tv.GLASS_STRONG), frame(dp(30), dp(30), Gravity.CENTER))
            art.addView(image, frame(FILL, FILL))
            art.addView(score, frame(gravity = Gravity.TOP or Gravity.END, top = dp(6), right = dp(6)))
            art.addView(resources, frame(gravity = Gravity.TOP or Gravity.START, top = dp(6), left = dp(6)))
            art.addView(progress, frame(FILL, dp(4), Gravity.BOTTOM, left = dp(6), right = dp(6), bottom = dp(6)))
            box.addView(art, linear(FILL))
            for (name in listOf(title, info)) {
                name.maxLines = 1
                name.ellipsize = TextUtils.TruncateAt.END
                if (shape != Shape.POSTER) name.gravity = Gravity.CENTER
                box.addView(name, linear(FILL, top = dp(if (name === title) 7 else 3)))
            }
            if (shape == Shape.BRAND) info.visibility = View.GONE
        }
    }
    list.adapter = object : PosterAdapter<Holder>() {
        override fun getItemViewType(position: Int) = getItem(position).shape.ordinal
        override fun onCreateViewHolder(parent: ViewGroup, type: Int): Holder {
            val shape = Shape.entries[type]
            val box = if (!horizontal) column() else object : LinearLayout(this@posters) {
                init { orientation = VERTICAL }
                override fun onMeasure(widthMeasureSpec: Int, heightMeasureSpec: Int) {
                    val width = when (shape) {
                        Shape.PERSON -> dp(94)
                        Shape.BRAND -> dp(140)
                        else -> posterWidth()
                    }
                    super.onMeasure(MeasureSpec.makeMeasureSpec(width + dp(12), MeasureSpec.EXACTLY), heightMeasureSpec)
                }
            }
            return Holder(box, shape)
        }
        override fun onBindViewHolder(holder: Holder, position: Int) {
            val card = getItem(position)
            holder.title.text = card.title
            holder.info.text = card.subtitle
            holder.score.text = card.score
            holder.score.visibility = if (card.score == null) View.GONE else View.VISIBLE
            val count = card.resources
            holder.resources.visibility = if (count == null) View.GONE else View.VISIBLE
            if (count != null) {
                holder.resources.text = if (count > 0) "$count 个资源" else "无资源"
                holder.resources.setTextColor(if (count > 0) 0xFFB4F7CB.toInt() else 0xBFFFFFFF.toInt())
                holder.resources.background = if (count > 0) {
                    Tv.round(0xCC0E3A22.toInt(), dp(5).toFloat(), 1, 0x665BE38A)
                } else {
                    Tv.round(0xA6000000.toInt(), dp(5).toFloat())
                }
            }
            holder.progress.visibility = if (card.progress == null) View.GONE else View.VISIBLE
            holder.progress.progress = card.progress ?: 0
            holder.art.background = Tv.placeholder(card.title)
            holder.box.touch { if (holder.bindingAdapterPosition != RecyclerView.NO_POSITION) card.open() }
            val longPress = card.longPress
            holder.box.setOnLongClickListener(if (longPress == null) null else View.OnLongClickListener {
                if (holder.bindingAdapterPosition != RecyclerView.NO_POSITION) longPress()
                true
            })
            holder.box.isLongClickable = longPress != null
            holder.loading?.cancel()
            holder.image.setImageDrawable(null)
            holder.loading = card.pic?.let { pic -> work {
                holder.image.setImageBitmap(images.get(pic, 342, 513, full = card.shape == Shape.BRAND))
            } }
        }
        override fun onViewRecycled(holder: Holder) {
            holder.loading?.cancel()
            holder.image.setImageDrawable(null)
        }
    }
    if (cards.isNotEmpty()) list.submitPosters(cards)
    return list
}
