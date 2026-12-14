package com.viora.nativeplayer.tv

/**
 * Stages only the current source's rows. The caller owns HTTP/JSON and account
 * lifecycle; a failed page never modifies the visible snapshot.
 */
internal class CatalogRefresh(private val store: CatalogSnapshotStore? = null) {
    data class Row(val id: String, val title: String, val type: String)
    data class Page(val status: Int, val total: Int?, val rows: List<Row>?)
    class Request internal constructor(val offset: Int)
    sealed interface Result {
        data class More(val request: Request) : Result
        data class Published(val scope: String, val rows: List<Row>) : Result
        data class Rejected(val code: Int) : Result
        data object Stale : Result
    }

    // All calls for a given instance are serialized by its owning controller.
    private var active: Request? = null
    private var sourceScope: String? = null
    private var total = -1
    private var pages = 0
    private var bytes = CatalogSnapshotStore.KEY_AND_COUNT_BYTES
    private val staged = mutableListOf<Row>()
    private val seen = mutableSetOf<String>()
    var snapshot: List<Row> = emptyList()
        private set

    fun start(scope: String): Request {
        // The host supplies an opaque non-secret key for account + server + folder + filters.
        require(CatalogSnapshotStore.validScope(scope)) { "Invalid catalog scope" }
        if (scope != sourceScope) {
            snapshot = emptyList()
            sourceScope = scope
        }
        discard()
        return Request(0).also { active = it }
    }

    fun accept(request: Request, page: Page): Result {
        if (request !== active) return Result.Stale
        val rows = page.rows
        val next = RustCore.catalogPage(page.status, request.offset, total, page.total ?: -1, rows?.size ?: -1)
        if (next < 0) return reject(next)
        if (rows == null || ++pages > 1000) return reject(-9)
        for (row in rows) {
            val rowBytes = CatalogSnapshotStore.encodedRowBytes(row)
            if (rowBytes < 0 || !seen.add(row.id)) return reject(-9)
            if (bytes + rowBytes > CatalogSnapshotStore.MAX_BYTES) return reject(SNAPSHOT_TOO_LARGE)
            bytes += rowBytes
            staged.add(row)
        }
        if (next > 0) {
            total = page.total ?: return reject(-9)
            return Result.More(Request(next).also { active = it })
        }
        val rowsToPublish = java.util.Collections.unmodifiableList(ArrayList(staged))
        val result = Result.Published(checkNotNull(sourceScope), rowsToPublish)
        // A single worker owns start/accept and persistence. Do not queue a completed
        // result for later IO: a newer request could already have replaced it.
        try {
            store?.write(result)
        } catch (_: java.io.IOException) {
            return reject(SNAPSHOT_WRITE_FAILED)
        } catch (_: SecurityException) {
            return reject(SNAPSHOT_WRITE_FAILED)
        }
        snapshot = rowsToPublish
        discard()
        return result
    }

    private fun reject(code: Int): Result.Rejected = Result.Rejected(code).also { discard() }

    private fun discard() {
        active = null
        total = -1
        pages = 0
        bytes = CatalogSnapshotStore.KEY_AND_COUNT_BYTES
        staged.clear()
        seen.clear()
    }
    companion object {
        const val SNAPSHOT_TOO_LARGE = -10
        const val SNAPSHOT_WRITE_FAILED = -11
    }
}
