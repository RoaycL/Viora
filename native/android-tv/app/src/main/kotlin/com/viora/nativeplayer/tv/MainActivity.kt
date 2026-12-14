package com.viora.nativeplayer.tv

import android.content.ActivityNotFoundException
import android.content.Intent
import android.net.Uri
import android.os.Bundle
import android.os.Environment
import android.os.SystemClock
import android.view.KeyEvent
import android.widget.Button
import android.widget.TextView
import android.widget.Toast
import androidx.activity.ComponentActivity
import androidx.activity.addCallback
import androidx.activity.result.contract.ActivityResultContracts
import java.io.File

class MainActivity : ComponentActivity() {
    private val back = TvBack()
    private var exitHint: Toast? = null
    private lateinit var status: TextView
    private val selectVideo = registerForActivityResult(
        ActivityResultContracts.StartActivityForResult(),
    ) { result ->
        if (result.resultCode == RESULT_CANCELED) return@registerForActivityResult
        val video = result.data?.data
        if (result.resultCode != RESULT_OK || video == null || !isDocument(video.scheme, video.authority)) {
            status.setText(R.string.invalid_file)
            return@registerForActivityResult
        }
        open(video)
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.home)
        onBackPressedDispatcher.addCallback(this) {
            if (back.system(SystemClock.uptimeMillis())) confirmExit()
        }
        status = findViewById(R.id.status)
        val choose = findViewById<Button>(R.id.open)
        val sample = findViewById<Button>(R.id.sample)
        choose.setOnClickListener {
            status.setText(R.string.instructions)
            try {
                selectVideo.launch(Intent(Intent.ACTION_OPEN_DOCUMENT).apply {
                    type = "video/*"
                    addCategory(Intent.CATEGORY_OPENABLE)
                    putExtra(Intent.EXTRA_LOCAL_ONLY, true)
                })
            } catch (_: ActivityNotFoundException) {
                status.setText(R.string.no_picker)
                sample.requestFocus()
            } catch (_: SecurityException) {
                status.setText(R.string.invalid_file)
            }
        }
        sample.setOnClickListener {
            val movies = getExternalFilesDir(Environment.DIRECTORY_MOVIES)
            if (movies == null) {
                status.setText(R.string.no_storage)
                return@setOnClickListener
            }
            val file = File(movies, "sample.mp4")
            if (file.isFile && file.canRead()) open(Uri.fromFile(file))
            else status.text = getString(R.string.no_sample, file.absolutePath)
        }
        if (savedInstanceState == null) choose.requestFocus()
    }

    override fun dispatchKeyEvent(event: KeyEvent): Boolean =
        back.dispatch(event, ::confirmExit) || super.dispatchKeyEvent(event)

    private fun confirmExit() {
        if (back.confirmExit(SystemClock.uptimeMillis())) {
            finish()
        } else {
            exitHint?.cancel()
            exitHint = Toast.makeText(this, R.string.confirm_exit, Toast.LENGTH_SHORT).also { it.show() }
        }
    }

    override fun onPause() {
        back.reset()
        exitHint?.cancel()
        exitHint = null
        super.onPause()
    }

    // Never pass a file:// URI outside the app. Only this screen chooses the source.
    private fun open(uri: Uri) {
        startActivity(Intent(this, PlaybackActivity::class.java).putExtra(VIDEO_URI, uri.toString()))
    }
}

internal const val VIDEO_URI = "com.viora.nativeplayer.tv.VIDEO_URI"
