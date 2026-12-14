package com.viora.nativeplayer.tv

import org.json.JSONArray
import org.json.JSONException
import org.json.JSONObject
import org.json.JSONTokener

/** Decode a bounded provider response without letting JSON coercions turn errors into empty libraries. */
internal object EmbyCatalogDecoder {
    private const val MAX_CHARACTERS = 256 * 1024
    private const val MAX_PAGE_ROWS = 100

    fun decode(status: Int, raw: String?): CatalogRefresh.Page {
        if (status != 200 || raw == null || raw.length > MAX_CHARACTERS) {
            return CatalogRefresh.Page(status, null, null)
        }
        val invalid = CatalogRefresh.Page(200, null, null)
        val body = try {
            val parser = JSONTokener(raw)
            val value = parser.nextValue() as? JSONObject ?: return invalid
            while (parser.more()) when (parser.next()) {
                ' ', '\r', '\n', '\t' -> Unit
                else -> return invalid
            }
            value
        } catch (_: JSONException) {
            return invalid
        }
        val error = body.opt("ErrorCode")
        if (error != null && error != JSONObject.NULL && error != "") {
            return CatalogRefresh.Page(500, null, null)
        }
        // org.json optInt would silently accept strings and truncate floating point.
        val total = body.opt("TotalRecordCount") as? Int ?: return invalid
        val items = body.opt("Items") as? JSONArray ?: return invalid
        if (items.length() > MAX_PAGE_ROWS) return invalid
        val rows = ArrayList<CatalogRefresh.Row>(items.length())
        for (index in 0 until items.length()) {
            val item = items.opt(index) as? JSONObject ?: return invalid
            val id = item.opt("Id") as? String ?: return invalid
            val title = item.opt("Name") as? String ?: return invalid
            val kind = item.opt("Type") as? String ?: return invalid
            rows.add(CatalogRefresh.Row(id, title, kind))
        }
        return CatalogRefresh.Page(200, total, rows)
    }
}
