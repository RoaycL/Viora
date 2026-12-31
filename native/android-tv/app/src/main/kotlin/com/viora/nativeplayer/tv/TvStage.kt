package com.viora.nativeplayer.tv

import android.app.Activity
import android.content.Context
import android.graphics.Rect
import android.text.InputType
import android.text.method.PasswordTransformationMethod
import android.util.TypedValue
import android.view.Gravity
import android.view.KeyEvent
import android.view.View
import android.view.ViewGroup
import android.view.inputmethod.EditorInfo
import android.view.inputmethod.InputMethodManager
import android.widget.EditText
import android.widget.FrameLayout
import android.widget.LinearLayout

/** One line of a menu. [submenu] opens another panel beside it; [stay] leaves the menu open after the action. */
internal class MenuItem(
    val label: String, val icon: Icon? = null, val detail: String? = null, val value: String? = null, val checked: Boolean = false,
    val danger: Boolean = false, val stay: Boolean = false, val enabled: Boolean = true, val submenu: (() -> List<MenuItem>)? = null, val action: () -> Unit = {},
)

/**
 * The 1920 × 1080 canvas a screen is drawn on, scaled to the TV, with what lies over the pages:
 * menus from the right edge, dialogs in the middle and the short notes at the bottom
 * (lib/ui/panels). While something lies on top, the page under it can't take the focus.
 */
internal class Stage(val activity: Activity, val touchPlayer: Boolean = false) {
    private class Layer(val view: View, val back: View?, val onBack: (() -> Boolean)?, val onClosed: (() -> Unit)?,
        val barrier: View, val leave: (View) -> Unit, val preferredWidth: Int)

    val root = FrameLayout(activity).apply { setBackgroundColor(Tv.BG) }
    val canvas = FrameLayout(activity).apply { clipChildren = false }
    /** The pages. */
    val pages = FrameLayout(activity).apply { clipChildren = false }
    private val over = FrameLayout(activity).apply { clipChildren = false }
    /** 提示 over everything. */
    private val note = ToastView(activity, if (touchPlayer) 28 else 20, if (touchPlayer) 560 else 1340)
    private val layers = ArrayList<Layer>()
    val covered get() = layers.isNotEmpty()

    init {
        root.addView(canvas, frame(Tv.W, Tv.H))
        root.addOnLayoutChangeListener { v, _, _, _, _, _, _, _, _ ->
            val w = v.width - v.paddingLeft - v.paddingRight
            val h = v.height - v.paddingTop - v.paddingBottom
            if (w <= 0 || h <= 0) return@addOnLayoutChangeListener
            // Touch controls fill the whole window, including wide phones and portrait tablets.
            val k = if (touchPlayer) TouchPlayerLayout.scale(w, h, v.resources.displayMetrics.density)
                else minOf(w / Tv.W.toFloat(), h / Tv.H.toFloat())
            if (touchPlayer) {
                val width = (w / k).toInt()
                val height = (h / k).toInt()
                if (canvas.layoutParams.width != width || canvas.layoutParams.height != height) canvas.layoutParams = frame(width, height)
                for (layer in layers) fitTouchSheet(layer, width)
            }
            canvas.pivotX = 0f
            canvas.pivotY = 0f
            canvas.scaleX = k
            canvas.scaleY = k
            canvas.translationX = (w - canvas.layoutParams.width * k) / 2
            canvas.translationY = (h - canvas.layoutParams.height * k) / 2
        }
        canvas.addView(pages, frame(FILL, FILL))
        canvas.addView(over, frame(FILL, FILL))
        canvas.addView(note, if (touchPlayer) frame(gravity = Gravity.CENTER)
            else frame(gravity = Gravity.BOTTOM or Gravity.CENTER_HORIZONTAL, bottom = 72))
    }

    fun toast(message: String) = note.show(message)

    /** Puts [view] over everything; [focus] is asked for the first focus. Back closes it unless [onBack] did something. */
    fun open(view: View, params: FrameLayout.LayoutParams, barrier: Int, enter: (View) -> Unit = ::fadeIn, leave: (View) -> Unit = {},
        onBack: (() -> Boolean)? = null, onClosed: (() -> Unit)? = null, focus: () -> View? = { firstFocusable(view) }) {
        val before = activity.currentFocus
        // Opened again while it was still shrinking away.
        (view.parent as? ViewGroup)?.let { view.animate().cancel(); it.removeView(view) }
        view.isEnabled = true
        val shade = View(activity).apply {
            setBackgroundColor(barrier)
            if (touchPlayer) setOnClickListener { back() }
        }
        over.addView(shade, FILL, FILL)
        over.addView(view, params)
        val layer = Layer(view, before, onBack, onClosed, shade, leave, params.width)
        layers += layer
        if (touchPlayer) fitTouchSheet(layer, canvas.width)
        block()
        Motion.fadeIn(shade, Motion.ENTER)
        enter(view)
        // The new layer has the focus before the next key arrives.
        if (focus()?.requestFocus() != true) view.post { focus()?.requestFocus() }
    }

    private fun fitTouchSheet(layer: Layer, width: Int) {
        if (width <= 0 || layer.preferredWidth <= 0) return
        val params = layer.view.layoutParams as FrameLayout.LayoutParams
        val available = width - maxOf(16, params.leftMargin) - maxOf(16, params.rightMargin)
        val target = minOf(layer.preferredWidth, available.coerceAtLeast(1))
        if (params.width != target) {
            params.width = target
            layer.view.requestLayout()
        }
    }

    private fun fadeIn(view: View) = Motion.popIn(view)

    /** Only the top layer can take the focus. */
    private fun block() {
        pages.descendantFocusability = if (layers.isEmpty()) ViewGroup.FOCUS_AFTER_DESCENDANTS else ViewGroup.FOCUS_BLOCK_DESCENDANTS
        layers.forEachIndexed { i, layer ->
            (layer.view as? ViewGroup)?.descendantFocusability = if (i == layers.lastIndex) ViewGroup.FOCUS_AFTER_DESCENDANTS else ViewGroup.FOCUS_BLOCK_DESCENDANTS
        }
    }

    /** Back: false when nothing lies over the page. */
    fun back(): Boolean {
        val top = layers.lastOrNull() ?: return false
        if (top.onBack?.invoke() == true) return true
        close(top.view)
        return true
    }

    /** Takes [view] away with all that was opened from it. */
    fun close(view: View) {
        val at = layers.indexOfFirst { it.view === view }
        if (at < 0) return
        val gone = layers.subList(at, layers.size).toList()
        layers.subList(at, layers.size).clear()
        block()
        val back = gone.first().back
        layers.lastOrNull()?.let { uncovered[it.view]?.invoke() }
        uncovered.keys.removeAll(gone.map { it.view }.toSet())
        if (back == null || !back.isAttachedToWindow || !back.requestFocus()) onFocusLost?.invoke()
        for (layer in gone.asReversed()) {
            layer.leave(layer.view)
            // It shrinks away while the page under it already has the focus back.
            (layer.view as? ViewGroup)?.descendantFocusability = ViewGroup.FOCUS_BLOCK_DESCENDANTS
            layer.view.isEnabled = false
            Motion.popOut(layer.view) { over.removeView(layer.view) }
            layer.barrier.animate().cancel()
            if (Motion.on && layer.barrier.isAttachedToWindow) layer.barrier.animate().alpha(0f).setDuration(Motion.EXIT).withEndAction { over.removeView(layer.barrier) }.start()
            else over.removeView(layer.barrier)
            layer.onClosed?.invoke()
        }
    }

    fun closeAll() { layers.firstOrNull()?.let { close(it.view) } }

    private val uncovered = HashMap<View, () -> Unit>()

    /** [run] when what was opened from [view] is closed again, before the focus comes back. */
    fun onUncovered(view: View, run: () -> Unit) { uncovered[view] = run }

    /** What had the focus is gone: the page finds something else. */
    var onFocusLost: (() -> Unit)? = null

    // ---- menus ----

    /** A panel at the right edge; a submenu opens another one to its left. */
    fun menu(title: String?, items: List<MenuItem>, subtitle: String? = null, start: Int = items.indexOfFirst { it.checked }, onClosed: (() -> Unit)? = null) {
        val depth = layers.count { it.view is Panel }
        val panel = Panel(activity, title, subtitle)
        fun fill(list: List<MenuItem>, focus: Int) {
            panel.list.removeAllViews()
            for (item in list) panel.list.addView(MenuRow(activity, item) {
                when {
                    !item.enabled -> Unit
                    item.submenu != null -> menu(item.label, item.submenu.invoke())
                    item.stay -> item.action()
                    else -> {
                        // The action comes after everything is closed: it may open a page or a dialog.
                        layers.firstOrNull { it.view is Panel }?.let { close(it.view) }
                        item.action()
                    }
                }
            }, linear(FILL, top = 4))
            panel.list.getChildAt(focus.coerceIn(0, (panel.list.childCount - 1).coerceAtLeast(0)))?.requestFocus()
        }
        fill(items, 0)
        open(panel, frame(560, WRAP, Gravity.END or Gravity.CENTER_VERTICAL, right = 32 + depth * 584), if (depth == 0) 0x6607080B else 0,
            enter = {
                if (FocusBox.animations) {
                    it.translationX = 120f
                    it.alpha = 0f
                    it.animate().translationX(0f).alpha(1f).setDuration(Motion.ENTER).setInterpolator(Motion.EASE).start()
                }
            }, onClosed = onClosed) { panel.list.getChildAt(start.coerceAtLeast(0)) ?: firstFocusable(panel) }
    }

    /** A choice among [options]; the present one is ticked. */
    fun <T> choose(title: String, options: List<Pair<T, String>>, now: T?, subtitle: String? = null, pick: (T) -> Unit) =
        menu(title, options.map { (value, label) -> MenuItem(label, checked = value == now) { pick(value) } }, subtitle)

    private class Panel(context: Context, title: String?, subtitle: String?) : LinearLayout(context) {
        val list = context.column()
        init {
            orientation = VERTICAL
            setPadding(36, 32, 32, 28)
            background = Tv.round(Tv.PANEL_DARK, 24f, 1, Tv.LINE)
            isClickable = true
            if (title != null) addView(context.text(32, face = Tv.BOLD, lines = 2, value = title), linear(FILL, bottom = 12))
            if (subtitle != null) addView(context.text(20, Tv.TEXT3, lines = 3, value = subtitle), linear(FILL, bottom = 12))
            addView(LimitedScroll(context, 860).apply { addView(list) }, linear(FILL))
        }
    }

    private class MenuRow(context: Context, item: MenuItem, open: () -> Unit) : FocusBox(context, 14f, zoom = 1.02f, ring = false, fromLeft = true) {
        init {
            glows = false
            onOpen = open
            contentDescription = listOfNotNull(item.label, item.value, item.detail).joinToString("，")
            val glyph = item.icon?.let { context.icon(it, 26) }
            val name = context.text(22, value = item.label)
            val detail = item.detail?.let { context.text(17, Tv.TEXT3, lines = 2, value = it) }
            val value = item.value?.let { context.text(20, Tv.TEXT3, value = it) }
            val end = when { item.checked -> Icon.CHECK; item.submenu != null -> Icon.CHEVRON_RIGHT; else -> null }?.let { context.icon(it, 24) }
            addView(context.row {
                minimumHeight = if (detail == null) 68 else 88
                setPadding(20, 8, 20, 8)
                glyph?.let { addView(it, linear(26, 26, end = 18)) }
                addView(context.column {
                    addView(name)
                    detail?.let { addView(it, linear(top = 6)) }
                }, linear(0, WRAP, weight = 1f))
                value?.let { it.maxWidth = 240; addView(it, linear(start = 12)) }
                end?.let { addView(it, linear(24, 24, start = 12)) }
            }, frame(FILL))
            // The white bar fades in under the row and the words darken with it.
            fill = Tv.WHITE
            shade = { k ->
                val ink = Motion.mix(if (!item.enabled) Tv.MUTED else if (item.danger) Tv.BAD else Tv.WHITE, Tv.INK, k)
                name.setTextColor(ink)
                glyph?.tint(ink)
                end?.tint(ink)
                detail?.setTextColor(Motion.mix(Tv.TEXT3, 0x990B0C10.toInt(), k))
                value?.setTextColor(Motion.mix(Tv.TEXT3, 0x990B0C10.toInt(), k))
            }
        }
    }

    // ---- dialogs ----

    /** A panel in the middle of a darkened page. */
    fun dialog(title: String, description: String? = null, width: Int = 920, onClosed: (() -> Unit)? = null, build: LinearLayout.(close: () -> Unit) -> View?) {
        val sheet = activity.column {
            setPadding(40, 36, 40, 32)
            background = Tv.round(0xF7171920.toInt(), 24f, 1, 0x14FFFFFF)
        }
        sheet.addView(activity.text(32, face = Tv.BOLD, lines = 2, value = title))
        if (description != null) sheet.addView(activity.text(20, Tv.TEXT2, lines = 0, value = description, height = 1.5f), linear(FILL, top = 12))
        val focus = sheet.build { close(sheet) }
        open(sheet, frame(width, WRAP, Gravity.CENTER), 0xB307080B.toInt(), onClosed = onClosed) { focus ?: firstFocusable(sheet) }
    }

    fun confirm(title: String, message: String? = null, yes: String = "确认", icon: Icon = Icon.CHECK, danger: Boolean = false, no: String = "取消", run: () -> Unit) =
        dialog(title, width = 640) { close ->
            val cancel = PillButton(context, no, onPress = close)
            val accept = if (danger) DangerButton(context, yes, icon) { close(); run() } else PillButton(context, yes, icon) { close(); run() }
            // Release notes and server-provided titles may span many lines. Keep
            // the actions visible and let either button scroll the text with ↑↓.
            if (message != null) {
                val body = LimitedScroll(context, 640).apply {
                    setPadding(0, 0, 0, 0)
                    addView(context.text(20, Tv.TEXT2, lines = 0, value = message, height = 1.5f), frame(FILL))
                }
                addView(body, linear(FILL, top = 12))
                cancel.scrollWithKeys(body)
                accept.scrollWithKeys(body)
            }
            addView(buttons(cancel, accept))
            cancel
        }

    private fun View.scrollWithKeys(scroll: LimitedScroll) {
        setOnKeyListener { _, code, event ->
            val by = when (code) { KeyEvent.KEYCODE_DPAD_UP -> -400; KeyEvent.KEYCODE_DPAD_DOWN -> 400; else -> return@setOnKeyListener false }
            if (event.action == KeyEvent.ACTION_DOWN) scroll.smoothScrollBy(0, by)
            true
        }
    }

    /** Something to read. */
    fun read(title: String, words: String) = dialog(title, width = 1000) { close ->
        val scroll = LimitedScroll(context, 640).apply { addView(context.text(24, lines = 0, value = words, height = 1.65f)) }
        addView(scroll, linear(FILL, top = 24))
        val ok = PillButton(context, "关闭", onPress = close)
        ok.scrollWithKeys(scroll)
        addView(buttons(ok))
        ok
    }

    /** Details have a fixed header and a scrollable body. The page can rebuild the opener while covered. */
    fun detailPanel(title: String, opener: () -> View?, content: (close: View, dismiss: () -> Unit) -> View) {
        val sheet = activity.column {
            isClickable = true
            setPadding(28, 28, 28, 28)
            background = Tv.round(Tv.PANEL_DARK, 24f, 1, Tv.LINE)
        }
        val dismiss = { close(sheet) }
        val closeButton = CircleButton(activity, Icon.CLOSE, "关闭", dismiss)
        val body = content(closeButton, dismiss)
        closeButton.setOnKeyListener { _, code, event ->
            if (code !in KeyEvent.KEYCODE_DPAD_UP..KeyEvent.KEYCODE_DPAD_RIGHT) return@setOnKeyListener false
            if (event.action == KeyEvent.ACTION_DOWN && event.repeatCount == 0) body.requestFocus()
            true
        }
        sheet.addView(activity.row {
            addView(context.text(36, face = Tv.BOLD, lines = 2, value = title), linear(0, end = 24, weight = 1f))
            addView(closeButton)
        }, linear(FILL))
        sheet.addView(body, linear(FILL, top = 24))
        val inset = maxOf(40, (Tv.H - 900) / 2)
        open(sheet, frame(1000, WRAP, Gravity.CENTER, top = inset, bottom = inset), 0x6607080B, onClosed = {
            if (!covered) opener()?.takeIf { it.isShown && !it.hasFocus() }?.requestFocus()
        }) { body }
        layers.last().barrier.setOnClickListener { dismiss() }
    }

    fun detailOverview(title: String, words: String, opener: () -> View?) = detailPanel(title, opener) { close, _ ->
        LimitedScroll(activity, 752).apply {
            isFocusable = true
            isVerticalScrollBarEnabled = true
            contentDescription = "完整简介"
            setPadding(0, 0, 0, 0)
            val text = context.text(24, lines = 0, value = words, height = 1.65f).apply { setPadding(16, 16, 16, 16) }
            addView(text, frame(FILL))
            setOnKeyListener { _, code, event ->
                if (code !in KeyEvent.KEYCODE_DPAD_UP..KeyEvent.KEYCODE_DPAD_RIGHT) return@setOnKeyListener false
                if (event.action == KeyEvent.ACTION_DOWN) {
                    val step = (height * .65f).toInt()
                    val by = when (code) { KeyEvent.KEYCODE_DPAD_UP -> -step; KeyEvent.KEYCODE_DPAD_DOWN -> step; else -> 0 }
                    val to = (scrollY + by).coerceIn(0, (text.height - height).coerceAtLeast(0))
                    if (to == scrollY) close.requestFocus()
                    else if (FocusBox.animations) smoothScrollTo(0, to) else scrollTo(0, to)
                }
                true
            }
        }
    }

    fun LinearLayout.buttons(vararg list: View) = context.row {
        gravity = Gravity.END
        layoutParams = linear(FILL, top = 32)
        list.forEachIndexed { i, view -> addView(view, linear(start = if (i == 0) 0 else 16)) }
    }
}

/** 删除、退出: red words, a red button while focused. */
internal class DangerButton(context: Context, label: String, icon: Icon, run: () -> Unit) : FocusBox(context, 34f, zoom = 1.04f, ring = false) {
    init {
        onOpen = run
        contentDescription = label
        val glyph = context.icon(icon, 28)
        val words = context.text(24, face = Tv.MEDIUM, value = label)
        addView(context.row {
            setPadding(28, 0, 32, 0)
            addView(glyph, linear(28, 28, end = 12))
            addView(words)
        }, frame(h = 68))
        paint = { focused ->
            background = Tv.round(if (focused) Tv.BAD else 0x33FF6B6B, 34f)
            val ink = if (focused) Tv.WHITE else Tv.BAD
            words.setTextColor(ink)
            glyph.tint(ink)
        }
    }
}

/** Scrolls when its content is higher than [limit]; follows the focus with some room. */
internal class LimitedScroll(context: Context, private val limit: Int) : android.widget.ScrollView(context) {
    init {
        isVerticalScrollBarEnabled = false
        isFocusable = false
        overScrollMode = OVER_SCROLL_NEVER
        descendantFocusability = FOCUS_AFTER_DESCENDANTS
        clipToPadding = false
        // Room for the focused line's growth.
        setPadding(8, 8, 8, 8)
    }

    override fun onMeasure(widthMeasureSpec: Int, heightMeasureSpec: Int) =
        super.onMeasure(widthMeasureSpec, MeasureSpec.makeMeasureSpec(minOf(limit, MeasureSpec.getSize(heightMeasureSpec).takeIf { it > 0 } ?: limit), MeasureSpec.AT_MOST))

    override fun computeScrollDeltaToGetChildRectOnScreen(rect: Rect): Int {
        rect.top -= 80
        rect.bottom += 80
        return super.computeScrollDeltaToGetChildRectOnScreen(rect)
    }
}

// ---- form fields (lib/ui/widgets/form.dart) ----

/** 输入框: OK opens the keyboard, up and down leave it. */
internal class Field(
    context: Context, label: String?, value: String = "", hint: String = "", private val secret: Boolean = false, private val plain: Boolean = secret,
    helper: String? = null, number: Boolean = false, action: Int = EditorInfo.IME_ACTION_NEXT, private val onDone: (() -> Unit)? = null,
) : LinearLayout(context) {
    val box = object : EditText(context) {
        override fun onKeyDown(keyCode: Int, event: KeyEvent): Boolean {
            val to = when (keyCode) { KeyEvent.KEYCODE_DPAD_UP -> FOCUS_UP; KeyEvent.KEYCODE_DPAD_DOWN -> FOCUS_DOWN; else -> return super.onKeyDown(keyCode, event) }
            focusSearch(to)?.takeIf { it !== this }?.requestFocus()
            return true
        }
    }
    private var eye: FocusBox? = null
    private var shown = false
    var value: String
        get() = box.text.toString()
        set(v) { box.setText(v); box.setSelection(box.text.length) }

    init {
        orientation = VERTICAL
        clipChildren = false
        if (label != null) addView(context.text(20, Tv.TEXT3, value = label), linear(bottom = 10))
        box.apply {
            setTextSize(TypedValue.COMPLEX_UNIT_PX, 22f)
            setTextColor(Tv.WHITE)
            setHintTextColor(Tv.MUTED)
            this.hint = hint
            isSingleLine = true
            includeFontPadding = false
            setPadding(22, 0, 22, 0)
            gravity = Gravity.CENTER_VERTICAL
            contentDescription = label ?: hint
            // Names, addresses and passwords as typed: no corrections, no capitals.
            inputType = when {
                number && secret -> InputType.TYPE_CLASS_NUMBER or InputType.TYPE_NUMBER_VARIATION_PASSWORD
                number -> InputType.TYPE_CLASS_NUMBER
                secret -> InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_PASSWORD
                plain -> InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_URI
                else -> InputType.TYPE_CLASS_TEXT
            }
            typeface = Tv.REGULAR
            imeOptions = action or EditorInfo.IME_FLAG_NO_EXTRACT_UI or EditorInfo.IME_FLAG_NO_FULLSCREEN
            if (android.os.Build.VERSION.SDK_INT >= 26) importantForAutofill = View.IMPORTANT_FOR_AUTOFILL_NO
            setOnFocusChangeListener { _, _ -> outline() }
            setOnEditorActionListener { _, _, event ->
                if (event != null && event.action != KeyEvent.ACTION_DOWN) return@setOnEditorActionListener true
                hideKeyboard()
                onDone?.invoke()
                if (action == EditorInfo.IME_ACTION_NEXT) focusSearch(FOCUS_DOWN)?.requestFocus()
                true
            }
        }
        this.value = value
        outline()
        addView(context.row {
            addView(box, linear(0, 68, weight = 1f))
            if (secret) addView(SmallIcon(context, Icon.VISIBILITY, "显示密码", 68) { reveal() }.also { eye = it }, linear(68, 68, start = 12))
        }, linear(FILL))
        if (helper != null) addView(context.text(18, Tv.MUTED, lines = 3, value = helper), linear(FILL, top = 8))
    }

    private fun outline() {
        box.background = if (box.isFocused) Tv.round(0x24FFFFFF, 14f, 3, Tv.WHITE) else Tv.round(0x12FFFFFF, 14f, 1, 0x1FFFFFFF)
    }

    private fun reveal() {
        shown = !shown
        box.transformationMethod = if (shown) null else PasswordTransformationMethod.getInstance()
        box.setSelection(box.text.length)
        (eye as? SmallIcon)?.set(if (shown) Icon.VISIBILITY_OFF else Icon.VISIBILITY, if (shown) "隐藏密码" else "显示密码")
    }

    fun hideKeyboard() {
        (context.getSystemService(Context.INPUT_METHOD_SERVICE) as InputMethodManager).hideSoftInputFromWindow(windowToken, 0)
    }
}

/** A square or labelled small button for settings lines. */
internal class SmallIcon(context: Context, icon: Icon, name: String, high: Int = 48, label: String? = null, run: () -> Unit) :
    FocusBox(context, if (high > 48) 14f else 10f, zoom = 1.04f, ring = false) {
    private val glyph = context.icon(icon, if (high > 48) 28 else 22)
    private val words = label?.let { context.text(20, value = it) }

    init {
        contentDescription = name
        onOpen = run
        minimumHeight = high
        minimumWidth = high
        addView(context.row {
            gravity = Gravity.CENTER
            if (label != null) setPadding(16, 0, 16, 0)
            addView(glyph)
            words?.let { addView(it, linear(start = 8)) }
        }, frame(FILL, high))
        paint = { focused ->
            background = Tv.round(if (focused) Tv.WHITE else 0x14FFFFFF, radius)
            glyph.tint(if (focused) Tv.INK else Tv.WHITE)
            words?.setTextColor(if (focused) Tv.INK else Tv.WHITE)
        }
    }

    fun set(icon: Icon, name: String) {
        contentDescription = name
        glyph.setImageDrawable(IconDrawable(icon, if (isFocused) Tv.INK else Tv.WHITE, 28))
    }
}

/** A line of a form or of 设置: words at the left, something at the right, all of it one button. */
internal open class SettingLine(context: Context, title: String, note: String? = null) : FocusBox(context, 14f, zoom = 1.02f, fromLeft = true) {
    protected val line = context.row()
    private val noteView = context.text(18, Tv.TEXT3, lines = 3)

    init {
        glows = false
        line.minimumHeight = 72
        line.setPadding(24, 12, 24, 12)
        line.addView(context.column {
            addView(context.text(22, lines = 2, value = title))
            addView(noteView, linear(FILL, top = 4))
        }, linear(0, WRAP, weight = 1f, end = 16))
        addView(line, frame(FILL))
        contentDescription = title
        note(note)
        background = Tv.round(0x0DFFFFFF, 14f)
        fill = 0x1CFFFFFF
    }

    fun note(value: String?) {
        noteView.text = value.orEmpty()
        noteView.visibility = if (value.isNullOrEmpty()) View.GONE else View.VISIBLE
    }
}

/** One of several in a list; the present one is ticked. */
internal class PickLine(context: Context, private val title: String, run: () -> Unit) : SettingLine(context, title) {
    private val tick = context.icon(Icon.CHECK, 26)
    var picked = false
        set(value) {
            field = value
            tick.visibility = if (value) View.VISIBLE else View.INVISIBLE
            contentDescription = if (value) "$title，已选" else title
        }

    init {
        line.addView(tick, linear(26, 26))
        onOpen = run
        picked = false
    }
}

/** 开关行 */
internal class SwitchLine(context: Context, private val title: String, on: Boolean, note: String? = null, private val changed: (Boolean) -> Unit) : SettingLine(context, title, note) {
    private val knob = View(context).apply { background = Tv.round(Tv.WHITE, 14f) }
    private val track = FrameLayout(context).apply { setPadding(4, 4, 4, 4) }
    var on = on
        set(value) { field = value; show() }
    /** What the switch shows now; null until first drawn, so that only changes slide. */
    private var drawn: Boolean? = null

    init {
        track.addView(knob, frame(28, 28))
        line.addView(track, linear(64, 36))
        onOpen = { this.on = !this.on; changed(this.on) }
        show()
    }

    private fun show() {
        val off = 0x33FFFFFF
        val lit = 0xFF5B8CFF.toInt()
        val to = if (on) 28f else 0f
        val animate = drawn != null && drawn != on && Motion.on && isAttachedToWindow
        drawn = on
        knob.animate().cancel()
        if (animate) {
            // The knob slides over with a small overshoot while the track changes colour.
            val from = if (on) off else lit
            val target = if (on) lit else off
            val paint = Tv.round(from, 18f)
            track.background = paint
            android.animation.ValueAnimator.ofFloat(0f, 1f).apply {
                duration = Motion.STANDARD
                interpolator = Motion.EASE
                addUpdateListener { paint.setColor(Motion.mix(from, target, it.animatedValue as Float)) }
                start()
            }
            knob.animate().translationX(to).setDuration(Motion.SPRING).setInterpolator(Motion.SPRINGY).start()
        } else {
            track.background = Tv.round(if (on) lit else off, 18f)
            knob.translationX = to
        }
        contentDescription = "$title，${if (on) "开" else "关"}"
    }
}

/** 「标题 | 当前值」: opens something. */
internal class ValueLine(context: Context, private val title: String, value: String, note: String? = null, icon: Icon = Icon.CHEVRON_RIGHT, run: () -> Unit) : SettingLine(context, title, note) {
    private val words = context.text(21, Tv.TEXT2, lines = 2).apply { maxWidth = 480; gravity = Gravity.END }
    var value: String = value
        set(v) { field = v; words.text = v; contentDescription = "$title，$v" }

    init {
        line.addView(words)
        line.addView(context.icon(icon, 28, Tv.TEXT3), linear(28, 28, start = 12))
        onOpen = run
        this.value = value
    }
}

/** 单选胶囊组 with its label. */
internal class ChoiceRow<T>(context: Context, label: String?, private val options: List<Pair<T, String>>, now: T, private val picked: (T) -> Unit) : LinearLayout(context), Line {
    private val chips = ArrayList<Chip>()
    private val inner = LineBox(context)
    var now: T = now
        set(value) { field = value; options.forEachIndexed { i, o -> chips[i].chosen = o.first == value } }

    init {
        orientation = VERTICAL
        clipChildren = false
        if (label != null) addView(context.text(20, Tv.TEXT3, value = label), linear(bottom = 10))
        for ((value, name) in options) {
            val chip = Chip(context, name, value == now, high = 60) { this.now = value; picked(value) }
            chips += chip
            inner.addView(chip, linear(end = 12))
        }
        addView(inner)
    }

    /** The chosen one, so passing by does not change where it stands. */
    override fun focusTarget(): View? = chips.firstOrNull { it.chosen } ?: chips.firstOrNull()
}

// ---- empty pages and headings ----

/** 空状态: a round icon, a title and one line that says what to do. */
internal fun Context.hint(icon: Icon, title: String, subtitle: String, vararg actions: View) = LineBox(this, block = true) {
    gravity = Gravity.CENTER_HORIZONTAL
    addView(FrameLayout(context).apply {
        background = Tv.round(0x0FFFFFFF, 60f, 1, 0x14FFFFFF)
        addView(context.icon(icon, 56, Tv.TEXT3), frame(56, 56, Gravity.CENTER))
    }, linear(120, 120))
    addView(context.text(32, face = Tv.BOLD, lines = 2, value = title).apply { gravity = Gravity.CENTER }, linear(top = 28))
    addView(context.text(22, Tv.TEXT3, lines = 4, value = subtitle, height = 1.6f).apply { gravity = Gravity.CENTER; maxWidth = 720 }, linear(top = 12))
    if (actions.isNotEmpty()) addView(context.row { actions.forEachIndexed { i, v -> addView(v, linear(start = if (i == 0) 0 else 24)) } }, linear(top = 36))
}

/** 页头: the page's name and a line about it. */
internal fun Context.pageTitle(title: String, note: String? = null) = column {
    addView(text(48, face = Tv.BLACK, value = title).apply { letterSpacing = 2f / 48 })
    addView(text(20, Tv.TEXT3, lines = 2, value = note.orEmpty()).apply { tag = "note"; visibility = if (note == null) View.GONE else View.VISIBLE }, linear(top = 10))
}

internal fun View.noteText(value: String) = findViewWithTag<android.widget.TextView>("note")?.let { it.text = value; it.visibility = View.VISIBLE }

