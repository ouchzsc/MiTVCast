package local.mitvcast.tv

/** Both views show eight entries. A view switch never invalidates a page or its selection. */
internal object LibraryLayout {
    const val COLUMNS = 4
    const val PAGE = 8

    fun start(index: Int) = index / PAGE * PAGE

    // A null result moves focus to the toolbar. A partial last row is still reachable
    // from the rightmost column of the row above it.
    fun vertical(index: Int, total: Int, grid: Boolean, down: Boolean): Int? {
        val stride = if (grid) COLUMNS else 1
        if (!down) return (index - stride).takeIf { it >= 0 }
        if (index / stride >= (total - 1) / stride) return null
        return (index + stride).coerceAtMost(total - 1)
    }

    fun horizontal(index: Int, grid: Boolean, right: Boolean): Int {
        val step = if (right) 1 else -1
        return if (grid) index + step else start(index) + step * PAGE
    }
}
