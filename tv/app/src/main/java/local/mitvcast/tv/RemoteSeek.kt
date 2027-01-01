package local.mitvcast.tv

import kotlin.math.abs
import kotlin.math.roundToInt
import kotlin.math.roundToLong

/** A single key press. Compute from its origin so key repeat rate and dropped UI frames
 * cannot change the destination or accumulate rounding errors. Times are in milliseconds. */
internal class RemoteSeek(
    val keyCode: Int,
    private val forward: Boolean,
    private val downAt: Long,
    private val origin: Long,
    private val duration: Long,
    val fineTune: Boolean = false
) {
    data class Preview(val target: Long, val distance: Long, val forward: Boolean, val speed: Int)

    // Two percent of the running time per second. Unknown lengths use the minimum.
    private val initialRate = (duration / 50_000.0).coerceIn(30.0, 150.0)
    private val stages = listOf(
        300L to initialRate,
        4_000L to minOf(200.0, initialRate * 2),
        7_000L to minOf(300.0, initialRate * 4)
    )

    fun preview(now: Long): Preview {
        val held = (now - downAt).coerceAtLeast(0L)
        var distance = if (fineTune) 5_000.0 else 10_000.0
        var speed = 0.0
        for ((start, rate) in stages) {
            if (held < start) break
            // Each new rate only applies to time spent beyond its threshold.
            distance += (held - start) * (rate - speed)
            speed = rate
        }
        val limit = if (duration > 0) duration else Long.MAX_VALUE
        val delta = distance.roundToLong()
        val target = (if (forward) origin + delta else origin - delta).coerceIn(0, limit)
        return Preview(target, abs(target - origin), forward, speed.roundToInt())
    }
}
