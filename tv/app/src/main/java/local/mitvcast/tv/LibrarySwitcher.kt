package local.mitvcast.tv

import java.util.UUID

/** One instance per announcement. Reconnecting invalidates all file IDs from the old instance. */
internal class LibrarySource(
    val peer: String,
    val root: String,
    val device: String,
    val platform: String,
    deviceId: String?,
    val thumbnails: Boolean = false
) {
    val key = deviceId?.lowercase() ?: "ip:$peer"
    val supportsRequests = deviceId != null
    private var request: String? = null

    // Only one directory, video or seed request can be active per source.
    // Even a second attempt at the same file must ignore the first attempt's replies.
    fun beginRequest(): String? {
        request = if (supportsRequests) UUID.randomUUID().toString() else null
        return request
    }

    fun acceptsReply(id: String?) = if (supportsRequests) {
        id != null && id.equals(request, ignoreCase = true)
    } else id == null
}

/** Keeps remote focus independent of connection order and of asynchronous page deliveries. */
internal class LibrarySwitcher(private var preferred: String?) {
    private val online = linkedMapOf<String, LibrarySource>()
    val sources get() = online.values.toList()
    val count get() = online.size
    var opened = false
        private set
    var active: LibrarySource? = null
        private set
    var focused: LibrarySource? = null
        private set
    private var interacted = false
    private var pending: String? = null

    fun connect(source: LibrarySource): LibrarySource? {
        val old = online.put(source.key, source)
        if (old != null) {
            if (active === old) {
                pending = null
                active = source
            }
            if (focused === old) focused = source
        } else if (count == 1) {
            opened = true
            interacted = false
            active = source
            focused = source
        } else if (!interacted) {
            // Several computers reconnect independently at startup. Never take focus
            // away from someone who has already started navigating a folder.
            active = null
            focused = online[preferred] ?: focused
        }
        return old
    }

    fun disconnect(source: LibrarySource) {
        if (online[source.key] !== source) return
        online.remove(source.key)
        if (active === source) {
            pending = null
            active = null
        }
        if (focused === source) focused = online[preferred] ?: online.values.firstOrNull()
        if (count == 0) opened = false
    }

    fun interact() { interacted = true }

    fun move(delta: Int) {
        interacted = true
        val list = sources
        if (list.isNotEmpty()) {
            focused = list[(list.indexOf(focused) + delta).coerceIn(0, list.lastIndex)]
        }
    }

    fun open() {
        if (count == 0) return
        opened = true
        interacted = true
        active = online.values.singleOrNull()
    }

    fun choose() {
        interacted = true
        active = focused
        preferred = focused?.key
    }

    fun devices() {
        interacted = true
        pending = null
        focused = active ?: focused
        active = null
    }

    fun back() {
        val returnToDevices = active != null && count > 1
        devices()
        opened = returnToDevices
    }

    fun newSelection(source: LibrarySource): String? {
        check(opened && active === source)
        interacted = true
        pending = source.beginRequest()
        return pending
    }

    fun cancelSelection(source: LibrarySource) {
        if (active === source) pending = null
    }

    // A player socket is separate from the directory socket. The one-use ID correlates
    // the two even if a late load arrives after switching to a different source.
    fun acceptSelection(peer: String, requestId: String): Boolean {
        val source = active ?: return false
        if (!opened || source.peer != peer || !source.acceptsReply(requestId) ||
            !requestId.equals(pending, ignoreCase = true)) return false
        pending = null
        return true
    }
}
