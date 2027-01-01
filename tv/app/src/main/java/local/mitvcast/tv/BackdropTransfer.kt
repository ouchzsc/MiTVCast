package local.mitvcast.tv

import java.util.UUID

/** One backdrop per TV. Reconnecting the same computer creates a new source and invalidates its IDs. */
internal class BackdropSelection {
    var key: ThumbnailQueue.Key? = null
        private set
    @Volatile var pending: BackdropTransfer? = null
        private set

    fun show(source: LibrarySource?, id: String?): Boolean {
        val next = if (source?.thumbnails == true && source.backdrops && id != null) {
            ThumbnailQueue.Key(source, id)
        } else null
        if (next == key) return false
        key = next
        pending = next?.let { BackdropTransfer(it) }
        return true
    }

    fun match(source: LibrarySource, id: String, token: String) = pending?.takeIf {
        it.key.source === source && it.key.id == id && it.token.equals(token, ignoreCase = true)
    }

    fun finish(transfer: BackdropTransfer): Boolean {
        if (pending !== transfer) return false
        pending = null
        return true
    }
}

/** Keep at most 14 encoded chunks. Offsets refer to JPEG bytes, never to Base64 characters. */
internal class BackdropTransfer(val key: ThumbnailQueue.Key) {
    companion object {
        const val CHUNK = 24 * 1024
        const val MAX_BYTES = 320 * 1024
    }

    val token: String = UUID.randomUUID().toString()
    private val parts = mutableListOf<String>()
    private var next = 0
    private var size = -1
    val complete get() = next == size

    fun append(offset: Int, total: Int, data: String) {
        require(!complete && offset == next && total in 0..MAX_BYTES)
        require(size < 0 || total == size)
        val bytes = minOf(CHUNK, total - offset)
        require(data.length == (bytes + 2) / 3 * 4)
        size = total
        next += bytes
        if (bytes > 0) parts.add(data)
    }

    // Called once, off the UI thread, after the final chunk has sealed this transfer.
    fun assemble(decode: (String) -> ByteArray): ByteArray? {
        check(complete)
        if (size == 0) return null
        val jpeg = ByteArray(size)
        var offset = 0
        for (part in parts) {
            val bytes = decode(part)
            require(bytes.size == minOf(CHUNK, size - offset))
            bytes.copyInto(jpeg, offset)
            offset += bytes.size
        }
        return jpeg
    }
}
