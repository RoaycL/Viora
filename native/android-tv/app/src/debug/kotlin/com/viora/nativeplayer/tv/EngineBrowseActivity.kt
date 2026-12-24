package com.viora.nativeplayer.tv

import android.graphics.Color
import android.os.Build
import android.os.Bundle
import android.text.InputType
import android.util.Log
import android.util.TypedValue
import android.view.Gravity
import android.view.View
import android.view.ViewGroup
import android.view.inputmethod.EditorInfo
import android.widget.ArrayAdapter
import android.widget.Button
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.ListView
import android.widget.TextView
import androidx.activity.ComponentActivity
import androidx.activity.addCallback
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Job
import kotlinx.coroutines.MainScope
import kotlinx.coroutines.cancel
import kotlinx.coroutines.launch
import uniffi.viora_engine.EngineLogger
import uniffi.viora_engine.Level
import uniffi.viora_engine.MediaLibrary
import uniffi.viora_engine.MediaItem
import uniffi.viora_engine.ServerKind
import uniffi.viora_engine.setLogger
import java.io.File

/**
 * Debug-only page (its own launcher tile) that runs on the Rust engine: server form, then libraries on the
 * left and the chosen library's titles on the right. Playback is not wired yet.
 */
class EngineBrowseActivity : ComponentActivity() {
    private val scope = MainScope()
    private var job: Job? = null
    private lateinit var browser: EngineBrowser

    private lateinit var form: LinearLayout
    private lateinit var kinds: List<Pair<ServerKind, Button>>
    private lateinit var address: EditText
    private lateinit var username: EditText
    private lateinit var password: EditText
    private lateinit var signIn: Button
    private lateinit var status: TextView
    private lateinit var libraryList: ListView
    private lateinit var heading: TextView
    private lateinit var itemList: ListView
    private var kind = ServerKind.EMBY
    private var libraries: List<MediaLibrary> = emptyList()

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        installLogger()
        browser = EngineBrowser(
            File(filesDir, "engine-trial.sqlite").absolutePath,
            packageManager.getPackageInfo(packageName, 0).versionName ?: "0",
            Build.MODEL ?: "Android TV",
        )
        setContentView(layout())
        browser.lastServer()?.let { saved ->
            chooseKind(saved.kind)
            address.setText(saved.address)
            username.setText(saved.username)
            password.requestFocus()
        } ?: address.requestFocus()
        onBackPressedDispatcher.addCallback(this) {
            if (libraryList.visibility == View.VISIBLE) showForm() else finish()
        }
    }

    override fun onDestroy() {
        scope.cancel()
        browser.close()
        super.onDestroy()
    }

    private fun submit() {
        if (job?.isActive == true) return
        val chosen = kind
        val url = address.text.toString()
        val user = username.text.toString()
        val secret = password.text.toString()
        signIn.isEnabled = false
        status.text = "正在登录…"
        job = scope.launch {
            try {
                val found = browser.signIn(chosen, url, user, secret)
                password.text.clear()
                showLibraries(found)
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                status.text = EngineBrowser.describe(failure)
            } finally {
                signIn.isEnabled = true
            }
        }
    }

    private fun open(library: MediaLibrary) {
        job?.cancel()
        heading.text = "${library.name} · 正在读取…"
        itemList.adapter = null
        job = scope.launch {
            try {
                val items = browser.items(library.id)
                heading.text = "${library.name} · ${items.size} 部"
                itemList.adapter = rows(items.map(EngineBrowser::caption))
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                heading.text = "${library.name}\n${EngineBrowser.describe(failure)}"
            }
        }
    }

    private fun showLibraries(found: List<MediaLibrary>) {
        libraries = found
        form.visibility = View.GONE
        libraryList.visibility = View.VISIBLE
        libraryList.adapter = rows(found.map { it.name })
        heading.text = if (found.isEmpty()) "这个账号没有可见的媒体库" else "选择左侧的媒体库"
        libraryList.requestFocus()
    }

    private fun showForm() {
        job?.cancel()
        browser.signOut()
        libraries = emptyList()
        libraryList.visibility = View.GONE
        libraryList.adapter = null
        itemList.adapter = null
        heading.text = ""
        status.text = ""
        form.visibility = View.VISIBLE
        password.requestFocus()
    }

    private fun chooseKind(next: ServerKind) {
        kind = next
        for ((value, button) in kinds) button.isSelected = value == next
    }

    private fun layout(): View {
        fun dp(value: Int) = TypedValue.applyDimension(TypedValue.COMPLEX_UNIT_DIP, value.toFloat(), resources.displayMetrics).toInt()
        fun field(hint: String, type: Int) = EditText(this).apply {
            this.hint = hint
            inputType = type
            isSingleLine = true
            setTextColor(Color.WHITE)
            setHintTextColor(0x99FFFFFF.toInt())
            imeOptions = EditorInfo.IME_ACTION_NEXT or EditorInfo.IME_FLAG_NO_EXTRACT_UI
        }
        fun button(caption: String) = Button(this).apply {
            text = caption
            isAllCaps = false
            setTextColor(Color.WHITE)
            setBackgroundResource(R.drawable.home_tab)
        }

        kinds = listOf(ServerKind.EMBY to "Emby", ServerKind.JELLYFIN to "Jellyfin", ServerKind.FNOS to "飞牛影视")
            .map { (value, caption) -> value to button(caption).apply { setOnClickListener { chooseKind(value) } } }
        address = field("服务器地址", InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_URI)
        username = field("用户名", InputType.TYPE_CLASS_TEXT)
        password = field("密码", InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_PASSWORD).apply {
            imeOptions = EditorInfo.IME_ACTION_DONE or EditorInfo.IME_FLAG_NO_EXTRACT_UI
            setOnEditorActionListener { _, action, _ -> (action == EditorInfo.IME_ACTION_DONE).also { if (it) submit() } }
        }
        signIn = button("登录").apply { setOnClickListener { submit() } }
        status = TextView(this).apply { setTextColor(0xFFFFB4A9.toInt()); textSize = 15f }
        chooseKind(kind)

        val title = TextView(this).apply {
            text = "连接服务器（新引擎试验）"
            textSize = 24f
            setTextColor(Color.WHITE)
        }
        val note = TextView(this).apply {
            text = "地址示例：http://192.168.1.10:8096\n由 Rust 引擎联网。密码只用于这次登录，不会保存。暂不支持播放和 Plex。"
            textSize = 14f
            setTextColor(0xB3FFFFFF.toInt())
        }
        val kindRow = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            for ((_, button) in kinds) addView(button, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f).apply { marginEnd = dp(8) })
        }
        form = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            for (view in listOf(note, kindRow, address, username, password, signIn, status)) {
                addView(view, LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT).apply { topMargin = dp(10) })
            }
        }
        libraryList = ListView(this).apply {
            visibility = View.GONE
            itemsCanFocus = false
            setOnItemClickListener { _, _, position, _ -> libraries.getOrNull(position)?.let(::open) }
        }
        val left = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            addView(title)
            addView(form)
            addView(libraryList, LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, 0, 1f).apply { topMargin = dp(12) })
        }
        heading = TextView(this).apply { textSize = 18f; setTextColor(Color.WHITE) }
        itemList = ListView(this)
        val right = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            addView(heading)
            addView(itemList, LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, 0, 1f).apply { topMargin = dp(12) })
        }
        return LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            setBackgroundColor(0xFF10131C.toInt())
            setPadding(dp(48), dp(32), dp(48), dp(32))
            gravity = Gravity.TOP
            addView(left, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.MATCH_PARENT, 2f).apply { marginEnd = dp(40) })
            addView(right, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.MATCH_PARENT, 3f))
        }
    }

    private fun rows(captions: List<String>) = object : ArrayAdapter<String>(this, android.R.layout.simple_list_item_1, captions) {
        override fun getView(position: Int, convertView: View?, parent: ViewGroup): View =
            (super.getView(position, convertView, parent) as TextView).apply { setTextColor(Color.WHITE) }
    }

    private fun installLogger() {
        if (loggerInstalled) return
        loggerInstalled = true
        // Engine lines carry the method, path and status, never a token.
        setLogger(object : EngineLogger {
            override fun log(level: Level, message: String) {
                when (level) {
                    Level.ERROR -> Log.e(TAG, message)
                    Level.WARN -> Log.w(TAG, message)
                    Level.INFO -> Log.i(TAG, message)
                    Level.DEBUG -> Log.d(TAG, message)
                }
            }
        })
    }

    private companion object {
        const val TAG = "VioraEngine"
        @Volatile var loggerInstalled = false
    }
}
