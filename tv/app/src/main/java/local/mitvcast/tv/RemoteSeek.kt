package local.mitvcast.tv

/** A single key press. Compute from its origin so key repeat rate and dropped UI frames
 * cannot change the destination or accumulate rounding errors. Times are in milliseconds. */
internal class RemoteSeek(
    val keyCode: Int,
    private val forward: Boolean,
    private val downAt: Long,
    private val origin: Long,
    private val duration: Long
) {
    data class Preview(val target: Long, val distance: Long, val forward: Boolean, val speed: Int)

    fun preview(now: Long): Preview {
        val held = (now - downAt).coerceAtLeast(0L)
        var distance = 10_000L
        var speed = 0
        for ((start, rate) in stages) {
            if (held < start) break
            // Each new rate only applies to time spent beyond its threshold.
            distance += (held - start) * (rate - speed)
            speed = rate
        }
        val limit = if (duration > 0) duration else Long.MAX_VALUE
        val target = (if (forward) origin + distance else origin - distance).coerceIn(0, limit)
        return Preview(target, kotlin.math.abs(target - origin), forward, speed)
    }

    private companion object {
        val stages = listOf(500L to 10, 2_000L to 30, 4_000L to 60, 7_000L to 120)
    }
}
