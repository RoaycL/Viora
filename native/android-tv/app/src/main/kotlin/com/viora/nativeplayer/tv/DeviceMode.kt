package com.viora.nativeplayer.tv

import android.app.AlertDialog
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.content.res.Configuration

internal fun Context.savedUiMode(): String = getSharedPreferences("interface", Context.MODE_PRIVATE)
    .getString("mode", null) ?: (getSharedPreferences("FlutterSharedPreferences", Context.MODE_PRIVATE)
    .all["flutter.viora.android.uiMode"] as? String ?: "auto")

internal fun Context.saveUiMode(value: String) {
    getSharedPreferences("interface", Context.MODE_PRIVATE).edit().putString("mode", value).apply()
}

internal fun touchInterface(mode: String, television: Boolean, leanback: Boolean, touchscreen: Boolean): Boolean =
    when (mode) {
        "tv" -> false
        "phone" -> true
        else -> touchscreen && !television && !leanback
    }

internal fun Context.usesTouchInterface(mode: String) = touchInterface(
    mode, resources.configuration.uiMode and Configuration.UI_MODE_TYPE_MASK == Configuration.UI_MODE_TYPE_TELEVISION,
    packageManager.hasSystemFeature(PackageManager.FEATURE_LEANBACK),
    packageManager.hasSystemFeature(PackageManager.FEATURE_TOUCHSCREEN),
)

internal fun Context.isTouchDevice() = usesTouchInterface(savedUiMode())

internal fun Context.chooseUiMode() {
    val values = listOf("auto", "tv", "phone")
    AlertDialog.Builder(this).setTitle("界面模式")
        .setSingleChoiceItems(arrayOf("自动识别", "电视", "手机 / 平板"), values.indexOf(savedUiMode()).coerceAtLeast(0)) { dialog, index ->
            dialog.dismiss()
            val previous = isTouchDevice()
            saveUiMode(values[index])
            if (previous != isTouchDevice()) {
                startActivity(Intent(this, if (previous) EngineTvActivity::class.java else MobileActivity::class.java)
                    .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_CLEAR_TASK))
            }
        }.setNegativeButton("取消", null).show()
}
