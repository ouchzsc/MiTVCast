package local.mitvcast.tv

import kotlin.math.abs

/** Main thread only. The persisted index contains opaque keys and milliseconds, never URLs or paths. */
internal class PlaybackHistory(snapshot: String?, private val persist: (String) -> Unit) {
    companion object {
        private const val LIMIT = 256
        private const val CHECKPOINT_MS = 5_000L

        fun fileKey(mediaId: String) = "file:$mediaId"
        fun torrentKey(seedId: String, index: Int) = "bt:$seedId:$index"
    }

    private val marks = linkedMapOf<String, Long>()

    init {
        snapshot?.lineSequence()?.forEach { line ->
            val position = line.substringAfter(' ', "").toLongOrNull() ?: return@forEach
            if (position > 0) put(line.substringBefore(' '), position)
        }
    }

    private fun put(key: String, position: Long) {
        marks.remove(key)
        if (position > 0) marks[key] = position
        if (marks.size > LIMIT) marks.remove(marks.keys.first())
    }

    fun position(key: String) = marks[key] ?: 0L

    fun resumeSeconds(mediaId: String): Int =
        (position(fileKey(mediaId)) / 1000).takeIf { it in 0..604800 }?.toInt() ?: 0

    private fun save(key: String, position: Long) {
        if (position == position(key)) return
        put(key, position)
        persist(marks.entries.joinToString("\n") { (id, ms) -> "$id $ms" })
    }

    /** One instance per player. A restarted TS has already been positioned by the computer. */
    inner class Session(private val key: String, private val live: Boolean, offsetSeconds: Int) {
        private val baseMs = offsetSeconds * 1000L
        private var lastKnownMs: Long? = null

        fun startPosition(durationMs: Long): Long {
            if (live || baseMs > 0) return 0
            val target = position(key)
            if (durationMs > 0 && target >= durationMs) {
                save(key, 0)
                return 0
            }
            return target
        }

        fun manualSeek(positionMs: Long) {
            lastKnownMs = positionMs
            save(key, positionMs)
        }

        // Only observe READY playback. A failed or cancelled open must preserve the old mark.
        fun observe(positionMs: Long, paused: Boolean) {
            if (positionMs < 0) return
            val absolute = baseMs + positionMs
            if (absolute == 0L && lastKnownMs == null && !live) return
            lastKnownMs = absolute
            if (paused || abs(absolute - position(key)) >= CHECKPOINT_MS) save(key, absolute)
        }

        fun finish(completed: Boolean) {
            if (completed) save(key, 0) else lastKnownMs?.let { save(key, it) }
        }
    }
}

internal fun playbackTime(ms: Long): String {
    val seconds = ms / 1000
    val minutes = seconds / 60
    val suffix = "%02d:%02d".format(java.util.Locale.US, minutes % 60, seconds % 60)
    return if (minutes >= 60) "${minutes / 60}:$suffix" else suffix
}
