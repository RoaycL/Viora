package com.viora.nativeplayer.tv

import android.app.Instrumentation
import android.content.Intent
import android.os.SystemClock
import android.view.KeyEvent
import android.view.View
import android.widget.LinearLayout
import android.widget.TextView
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicReference

/** In-process typed replies only; the launcher, D-pad, views and Android focus are real. */
internal object ReadOnlyLibraryUiSmoke {
    private class Pending(
        val view: ReadOnlyCatalogSource.View,
        val finish: (ReadOnlyCatalogSource.Reply) -> Unit,
    )

    @JvmStatic fun run(ins: Instrumentation) {
        val app = ins.targetContext
        val host = ins.startActivitySync(Intent(app, MainActivity::class.java)
            .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_CLEAR_TASK)) as MainActivity
        fun library() = host.findViewById<LinearLayout>(R.id.local_library_items)
        fun panel() = host.findViewById<LinearLayout>(R.id.preview_catalog_items)
        fun status() = host.findViewById<TextView>(R.id.status).text.toString()
        fun title() = host.findViewById<TextView>(R.id.home_title).text.toString()
        fun focus() = host.currentFocus
        fun key(code: Int) = ins.sendKeyDownUpSync(code)
        fun await(message: String, diagnostic: (() -> String)? = null, condition: () -> Boolean) {
            val end = SystemClock.uptimeMillis() + 4_000
            val allowed = AtomicBoolean()
            do {
                ins.runOnMainSync { allowed.set(condition()) }
                if (allowed.get()) return
                SystemClock.sleep(30)
            } while (SystemClock.uptimeMillis() < end)
            val details = AtomicReference("")
            if (diagnostic != null) ins.runOnMainSync { details.set(" [${diagnostic()}]") }
            error(message + details.get())
        }

        val waiting = AtomicReference<Pending>()
        val dispatchOwnedFocus = AtomicBoolean()
        val a = ReadOnlyCatalogSource.View("Fixture library twin")
        val b = ReadOnlyCatalogSource.View("Fixture library twin")
        val source = FixtureReadOnlyCatalogSource(listOf(a, b)) { view, done ->
            val close = panel().getChildAt(0)
            dispatchOwnedFocus.set(close != null && close === focus() &&
                close.id == R.id.preview_catalog_close && close.isShown && !library().isShown)
            check(waiting.compareAndSet(null, Pending(view, done))) { "duplicate first page request" }
        }
        fun pending(stage: String, expected: ReadOnlyCatalogSource.View): Pending {
            await("$stage: wrong view read or native panel not open", {
                val read = when (waiting.get()?.view) {
                    a -> "first"
                    b -> "second"
                    null -> "none"
                    else -> "foreign"
                }
                val focused = focus()
                val where = when {
                    focused == null -> "none"
                    focused.parent === panel() && focused.id == R.id.preview_catalog_close -> "close"
                    focused.parent === library() -> "library"
                    else -> "other"
                }
                "read=$read dispatchOwnedFocus=${dispatchOwnedFocus.get()} focus=$where " +
                    "panelShown=${panel().isShown} libraryShown=${library().isShown} window=${host.hasWindowFocus()}"
            }) {
                waiting.get()?.view === expected && focus()?.id == R.id.preview_catalog_close &&
                    dispatchOwnedFocus.get()
            }
            return checkNotNull(waiting.getAndSet(null))
        }
        fun reply(request: Pending, total: Int, caption: String) {
            request.finish(ReadOnlyCatalogSource.Reply(
                source, request.view, 0,
                CatalogRefresh.Page(200, total, listOf(CatalogRefresh.Row("owned-item", caption, "Movie"))),
            ))
            ins.waitForIdleSync()
        }
        val libTitle = app.getString(R.string.nav_library)
        try {
            await("ordinary launch not focused") { focus()?.id == R.id.open }
            key(KeyEvent.KEYCODE_DPAD_UP)
            key(KeyEvent.KEYCODE_DPAD_RIGHT)
            await("Library tab not reached") { title() == libTitle }
            key(KeyEvent.KEYCODE_DPAD_DOWN)
            await("ordinary Library was modified by default") {
                library().childCount == 2 && focus()?.id == R.id.local_library_add &&
                    panel().visibility == View.GONE && waiting.get() == null
            }
            val local = arrayOfNulls<View>(2)
            ins.runOnMainSync {
                local[0] = library().getChildAt(0)
                local[1] = library().getChildAt(1)
                host.bindReadOnlyCatalog(source)
            }
            await("binding changed local buttons or read before selection") {
                library().childCount == 4 && focus() === local[0] && library().getChildAt(0) === local[0] &&
                    library().getChildAt(1) === local[1] &&
                    (library().getChildAt(2) as TextView).text == (library().getChildAt(3) as TextView).text &&
                    waiting.get() == null
            }
            for (index in 1..3) {
                key(KeyEvent.KEYCODE_DPAD_DOWN)
                await("D-pad did not reach Library row $index") { focus() === library().getChildAt(index) }
            }
            key(KeyEvent.KEYCODE_DPAD_CENTER)
            val old = pending("select second view", b)
            key(KeyEvent.KEYCODE_BACK)
            await("Back did not restore the second same-name view") {
                title() == libTitle && focus() === library().getChildAt(3) && panel().childCount == 0
            }
            reply(old, 1, "Fixture stale row")
            await("late Back callback modified the Library") {
                title() == libTitle && focus() === library().getChildAt(3) && panel().childCount == 0
            }

            key(KeyEvent.KEYCODE_DPAD_UP)
            await("first view is not independently focusable") { focus() === library().getChildAt(2) }
            key(KeyEvent.KEYCODE_DPAD_CENTER)
            val first = pending("select first view", a)
            reply(old, 1, "Fixture stale row")
            await("old reply painted a newer selection") { panel().childCount == 1 }
            reply(first, 5, "Fixture read-only row")
            await("first page did not report honest partial results or moved focus") {
                panel().childCount == 2 && focus()?.id == R.id.preview_catalog_close &&
                    (panel().getChildAt(1) as TextView).text == "Fixture read-only row" &&
                    status() == app.getString(R.string.readonly_library_partial, 1, 5)
            }
            key(KeyEvent.KEYCODE_DPAD_DOWN)
            await("read-only row not reachable by D-pad") {
                focus() === panel().getChildAt(1) && focus()?.isClickable == false
            }
            key(KeyEvent.KEYCODE_DPAD_CENTER)
            await("a read-only row performed an action") { focus() === panel().getChildAt(1) && waiting.get() == null }
            key(KeyEvent.KEYCODE_BACK)
            await("Back did not restore the first view") { focus() === library().getChildAt(2) }

            key(KeyEvent.KEYCODE_DPAD_CENTER)
            val switched = pending("reopen first view", a)
            key(KeyEvent.KEYCODE_DPAD_UP)
            key(KeyEvent.KEYCODE_DPAD_RIGHT)
            val favorites = app.getString(R.string.nav_favorites)
            await("tab switch did not retire the open Library") { title() == favorites && panel().childCount == 0 }
            reply(switched, 1, "Fixture stale after switch")
            await("late response painted or refocused the previous tab") {
                title() == favorites && (focus() as? TextView)?.text == favorites && panel().childCount == 0
            }
            ins.runOnMainSync { host.bindReadOnlyCatalog(null) }
            await("unbind did not restore only original local rows") {
                library().childCount == 2 && library().getChildAt(0) === local[0] &&
                    library().getChildAt(1) === local[1] && waiting.get() == null
            }
        } finally {
            ins.runOnMainSync { host.finish() }
        }
    }
}
