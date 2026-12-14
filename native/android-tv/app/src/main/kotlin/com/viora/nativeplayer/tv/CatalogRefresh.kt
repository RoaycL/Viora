package com.viora.nativeplayer.tv

/**
 * Stages only the current source's rows. The caller owns HTTP/JSON and account
 * lifecycle; a failed page never modifies the visible snapshot.
 */
internal class CatalogRefresh {
    data class Row(val id: String, val title: String, val type: String)
    data class Page(val status: Int, val total: Int?, val rows: List<Row>?)
    data class Request(val generation: Long, val offset: Int)
    sealed interface Result {
        data class More(val request: Request) : Result
        data class Published(val scope: String, val rows: List<Row>) : Result
        data class Rejected(val code: Int) : Result
        data object Stale : Result
    }

    // All calls for a given instance are serialized by its owning controller.
    private var generation = 0L
    private var active: Request? = null
    private var sourceScope: String? = null
    private var total = -1
    private var pages = 0
    private val staged = mutableListOf<Row>()
    private val seen = mutableSetOf<String>()
    var snapshot: List<Row> = emptyList()
        private set

    fun start(scope: String): Request {
        // The host supplies an opaque non-secret key for account + server + folder + filters.
        require(scope.isNotBlank() && scope.length <= 256) { "Invalid catalog scope" }
        if (scope != sourceScope) {
            snapshot = emptyList()
            sourceScope = scope
        }
        discard()
        generation = Math.incrementExact(generation)
        return Request(generation, 0).also { active = it }
    }

    fun accept(request: Request, page: Page): Result {
        if (request != active) return Result.Stale
        val rows = page.rows
        val next = RustCore.catalogPage(page.status, request.offset, total, page.total ?: -1, rows?.size ?: -1)
        if (next < 0) return reject(next)
        if (rows == null || ++pages > 1000) return reject(-9)
        for (row in rows) {
            if (row.id.isBlank() || row.id.length > 256 || row.title.isBlank() || row.title.length > 4096 ||
                (row.type != "Movie" && row.type != "Series") || !seen.add(row.id)) {
                return reject(-9)
            }
            staged.add(row)
        }
        if (next > 0) {
            total = page.total ?: return reject(-9)
            return Result.More(Request(request.generation, next).also { active = it })
        }
        snapshot = java.util.Collections.unmodifiableList(ArrayList(staged))
        discard()
        return Result.Published(checkNotNull(sourceScope), snapshot)
    }

    private fun reject(code: Int): Result.Rejected = Result.Rejected(code).also { discard() }

    private fun discard() {
        active = null
        total = -1
        pages = 0
        staged.clear()
        seen.clear()
    }
}
