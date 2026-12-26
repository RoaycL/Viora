package com.viora.nativeplayer.tv

import android.content.ContentProvider
import android.content.ContentValues
import android.content.Context
import android.database.Cursor
import android.database.MatrixCursor
import android.net.Uri
import android.os.ParcelFileDescriptor
import android.provider.OpenableColumns
import java.io.File
import java.io.FileNotFoundException

/**
 * Hands the downloaded, checksum-verified update package to the system installer.
 * Read-only, not exported, and only the package itself (a fixed name in the app's
 * cache) can be opened, so no other file is reachable through it.
 */
class UpdateFileProvider : ContentProvider() {
    override fun onCreate() = true

    private fun file(uri: Uri): File {
        val name = uri.lastPathSegment
        if (uri.pathSegments.size != 1 || name != PACKAGE) throw FileNotFoundException("not an update package")
        val dir = File(checkNotNull(context).cacheDir, DIR)
        return File(dir, name).takeIf { it.isFile } ?: throw FileNotFoundException("no update package")
    }

    override fun openFile(uri: Uri, mode: String): ParcelFileDescriptor {
        if (mode != "r") throw SecurityException("read-only")
        return ParcelFileDescriptor.open(file(uri), ParcelFileDescriptor.MODE_READ_ONLY)
    }

    override fun getType(uri: Uri) = APK_TYPE

    override fun query(uri: Uri, projection: Array<out String>?, selection: String?, args: Array<out String>?, sort: String?): Cursor {
        val file = file(uri)
        return MatrixCursor(arrayOf(OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE)).apply { addRow(arrayOf(file.name, file.length())) }
    }

    override fun insert(uri: Uri, values: ContentValues?): Uri? = null
    override fun delete(uri: Uri, selection: String?, args: Array<out String>?) = 0
    override fun update(uri: Uri, values: ContentValues?, selection: String?, args: Array<out String>?) = 0

    companion object {
        const val DIR = "update"
        const val PACKAGE = "viora-update.apk"
        const val APK_TYPE = "application/vnd.android.package-archive"

        fun uri(context: Context, name: String): Uri = Uri.Builder().scheme("content")
            .authority("${context.packageName}.update").appendPath(name).build()
    }
}
