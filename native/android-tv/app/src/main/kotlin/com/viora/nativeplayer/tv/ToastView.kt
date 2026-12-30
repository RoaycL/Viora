package com.viora.nativeplayer.tv

import android.content.Context
import android.view.Gravity
import android.view.View
import android.widget.ImageView
import android.widget.LinearLayout

/**
 * 提示: a glass pill with a mark for how it went (a tick, a warning or a plain note). It rises in,
 * nudges when a new message replaces the one showing, and sinks away; the same on TV and phone.
 * [size] and [maxWidth] are in the units of the layout it sits in.
 */
internal class ToastView(context: Context, size: Int, maxWidth: Int, pad: Int = 0) : LinearLayout(context) {
    private val words = context.text(size, lines = 3).apply {
        this.maxWidth = maxWidth
        isSingleLine = false
        gravity = Gravity.CENTER_VERTICAL
    }
    private val mark = ImageView(context)
    private var shown = false
    private var since = 0L
    /** One message waiting while a fresh one is still being read; a later one takes its place. */
    private var waiting: String? = null
    private val hide = Runnable {
        waiting?.let { waiting = null; present(it); return@Runnable }
        shown = false
        animate().cancel()
        if (!Motion.on) { alpha = 0f; visibility = View.INVISIBLE; return@Runnable }
        animate().alpha(0f).translationY(lift / 2).scaleX(0.98f).scaleY(0.98f).setDuration(Motion.EXIT).setInterpolator(Motion.EXIT_EASE)
            .withEndAction { visibility = View.INVISIBLE }.start()
    }
    private val lift = size * 1.4f

    init {
        orientation = HORIZONTAL
        gravity = Gravity.CENTER_VERTICAL
        val p = if (pad > 0) pad else size
        setPadding(p, (p * 0.7f).toInt(), (p * 1.4f).toInt(), (p * 0.7f).toInt())
        background = Tv.round(0xF51C1E25.toInt(), size * 2f, 1, 0x26FFFFFF)
        elevation = size * 0.8f
        alpha = 0f
        visibility = View.INVISIBLE
        isClickable = false
        isFocusable = false
        addView(mark, linear(size + 4, size + 4, end = (size * 0.6f).toInt()))
        addView(words)
    }

    fun show(message: String) {
        // Two notices at once (an import report, then its follow-up): the second waits its turn
        // rather than replacing words that have only just appeared.
        if (shown && message != words.text.toString() && android.os.SystemClock.uptimeMillis() - since < READ) {
            waiting = message
            return
        }
        waiting = null
        present(message)
    }

    private fun present(message: String) {
        since = android.os.SystemClock.uptimeMillis()
        val (icon, tone) = markFor(message)
        words.text = message
        mark.setImageDrawable(IconDrawable(icon, tone))
        contentDescription = message
        removeCallbacks(hide)
        animate().cancel()
        visibility = View.VISIBLE
        if (!Motion.on) {
            alpha = 1f; translationY = 0f; scaleX = 1f; scaleY = 1f
        } else if (shown) {
            // A new message while one shows: a small nudge instead of blinking out and in.
            alpha = 1f; translationY = 0f
            scaleX = 1.04f; scaleY = 1.04f
            animate().scaleX(1f).scaleY(1f).setDuration(Motion.SPRING).setInterpolator(Motion.SPRINGY).start()
        } else {
            alpha = 0f; translationY = lift; scaleX = 0.96f; scaleY = 0.96f
            animate().alpha(1f).translationY(0f).scaleX(1f).scaleY(1f).setDuration(Motion.ENTER).setInterpolator(Motion.EASE).start()
        }
        shown = true
        announceForAccessibility(message)
        postDelayed(hide, if (message.length > 16) 4_000 else 2_000)
    }

    override fun onDetachedFromWindow() {
        removeCallbacks(hide)
        waiting = null
        super.onDetachedFromWindow()
    }

    companion object {
        private const val READ = 1_500L
        private val FAILED = Regex("失败|错误|无法|不能|不可用|没有|未能|出错|超时|不支持|断开|拒绝|请先|请检查")
        private val DONE = Regex("^已|成功|完成")

        /** Failures get a warning, done things a tick, the rest a plain note. */
        fun markFor(message: String): Pair<Icon, Int> = when {
            FAILED.containsMatchIn(message) -> Icon.WARNING_CIRCLE to Tv.WARN
            DONE.containsMatchIn(message) -> Icon.CHECK_CIRCLE to Tv.OK
            else -> Icon.INFO_OUTLINED to Tv.TEXT2
        }
    }
}
