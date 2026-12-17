package com.viora.nativeplayer.tv

/** Already verified in-process catalog. The sole subtype lives in the Debug source set.
 * This is a presentation boundary, not proof of provider authentication or a sandbox. */
internal sealed class ReadOnlyCatalogSource(views: List<View>) {
    class View(val title: String) {
        init {
            require(title.length <= 256 && title.none(Char::isISOControl) &&
                CatalogSnapshotStore.encodedRowBytes(CatalogRefresh.Row("view", title, "Movie")) >= 0)
        }
    }

    val views: List<View>
    init {
        require(views.size <= 16 && views.toSet().size == views.size)
        this.views = java.util.Collections.unmodifiableList(ArrayList(views))
    }

    class Reply(val owner: ReadOnlyCatalogSource, val view: View, val startIndex: Int, page: CatalogRefresh.Page?) {
        // Capture bounded immutable evidence before the callback can cross threads.
        val page = page?.copy(rows = page.rows?.takeIf { it.size <= 100 }?.let {
            java.util.Collections.unmodifiableList(ArrayList(it))
        })
    }

    abstract fun firstPage(view: View, done: (Reply) -> Unit)
}

/** Main-thread selection generation. Never feeds the persistent complete-snapshot reducer. */
internal class ReadOnlyLibraryPage(val source: ReadOnlyCatalogSource) {
    class Request internal constructor(val view: ReadOnlyCatalogSource.View)

    sealed interface Result {
        data object Empty : Result
        data object Error : Result
        data class Rows(val labels: List<String>, val total: Int, val partial: Boolean) : Result
    }

    private var active: Request? = null

    fun open(view: ReadOnlyCatalogSource.View): Request? =
        source.views.firstOrNull { it === view }?.let { Request(it).also { active = it } }

    fun close() { active = null }

    /** Null is stale; Error is a current reply that didn't prove a useful first page. */
    fun accept(request: Request, reply: ReadOnlyCatalogSource.Reply): Result? {
        if (request !== active) return null
        close()
        if (reply.owner !== source || reply.view !== request.view || reply.startIndex != 0) {
            return Result.Error
        }
        val page = reply.page ?: return Result.Error
        val rows = page.rows ?: return Result.Error
        val total = page.total ?: return Result.Error
        val next = try {
            RustCore.checkAbi()
            RustCore.catalogPage(page.status, 0, -1, total, rows.size)
        } catch (_: LinkageError) {
            return Result.Error
        }
        if (next < 0) return Result.Error
        if (rows.isEmpty()) return Result.Empty

        val seen = HashSet<String>()
        var bytes = 0
        for (row in rows) {
            val size = CatalogSnapshotStore.encodedRowBytes(row)
            if (size < 0 || !seen.add(row.id)) return Result.Error
            bytes += size
            if (bytes > 262_144) return Result.Error
        }
        return Result.Rows(rows.map { it.title }, total, partial = next > 0)
    }
}
