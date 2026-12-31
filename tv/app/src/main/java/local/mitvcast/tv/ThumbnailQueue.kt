package local.mitvcast.tv

import java.util.UUID

/** One visible page and one independent request at a time, across all computers. */
internal class ThumbnailQueue {
    data class Key(val source: LibrarySource, val id: String)
    data class Request(val key: Key, val token: String = UUID.randomUUID().toString())

    private var visible = emptyList<Key>()
    var pending: Request? = null
        private set

    fun show(source: LibrarySource?, ids: List<String>) {
        visible = if (source?.thumbnails == true) ids.distinct().map { Key(source, it) } else emptyList()
        if (pending?.key !in visible) pending = null
    }

    fun next(cached: (Key) -> Boolean): Request? {
        if (pending != null) return null
        val key = visible.firstOrNull { !cached(it) } ?: return null
        return Request(key).also { pending = it }
    }

    fun match(source: LibrarySource, id: String, token: String) = pending?.takeIf {
        it.key.source === source && it.key.id == id && it.token.equals(token, ignoreCase = true)
    }

    fun finish(request: Request): Boolean {
        if (pending !== request) return false
        pending = null
        return true
    }
}
