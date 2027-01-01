package local.mitvcast.tv

/**
 * A live AAC conversion has no byte index. The computer starts a new URL for
 * each jump. Only the remote and the seek request use the original timeline.
 * Player events and state messages keep the stream-relative clock.
 */
internal class LiveSeek(val offset: Int, remaining: Int) {
    val lengthMs = if (remaining > 0) (offset + remaining) * 1000L else 0L
    private val last = if (lengthMs > 0) minOf(offset + remaining - 1, MAX_SECONDS) else MAX_SECONDS
    private var requested: Int? = null
    private var queued: Int? = null
    val pending get() = requested != null
    val target get() = queued ?: requested

    fun originMs(positionMs: Long): Long =
        target?.let { it * 1000L } ?: (offset * 1000L + positionMs.coerceAtLeast(0))

    // Coalesce repeat taps while a new stream is being prepared. Never ask
    // the sender to seek an obsolete URL or open more than one stream at once.
    fun request(positionMs: Long, send: (Int) -> Boolean): Boolean {
        val seconds = (positionMs / 1000).coerceIn(0, last.toLong()).toInt()
        if (pending) {
            queued = seconds.takeIf { it != requested }
            return true
        }
        if (!send(seconds)) return false
        requested = seconds
        return true
    }

    fun followUp(nextOffset: Int): Int? = if (nextOffset == requested) queued else null

    fun clear() {
        requested = null
        queued = null
    }

    companion object { private const val MAX_SECONDS = 604800 }
}
