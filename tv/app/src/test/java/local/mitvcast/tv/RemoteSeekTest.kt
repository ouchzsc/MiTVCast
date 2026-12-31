package local.mitvcast.tv

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Test

class RemoteSeekTest {
    private val down = 97_000L
    private val origin = 600_000L
    private val advance = RemoteSeek(22, true, down, origin, 1_800_000L)

    @Test fun tapOnlyMovesTenSecondsAndEachPressStartsFresh() {
        assertEquals(610_000L, advance.preview(down).target)
        assertEquals(610_000L, advance.preview(down + 499).target)
        val first = advance.preview(down + 6_000)
        val next = RemoteSeek(22, true, down + 6_100, first.target, 1_800_000L)
        assertEquals(first.target + 10_000, next.preview(down + 6_200).target)
        assertEquals(0, next.preview(down + 6_200).speed)
    }

    @Test fun crossesSpeedThresholdsWithoutJumping() {
        val stages = listOf(
            Triple(500L, 10, 10_000L), Triple(2_000L, 30, 25_000L),
            Triple(4_000L, 60, 85_000L), Triple(7_000L, 120, 265_000L)
        )
        for ((held, speed, distance) in stages) {
            val before = advance.preview(down + held - 1)
            val at = advance.preview(down + held)
            assertEquals(speed, at.speed)
            assertEquals(distance, at.distance)
            assertEquals(before.speed.toLong(), at.target - before.target)
            assertEquals(speed.toLong(), advance.preview(down + held + 1).target - at.target)
        }
        assertEquals(385_000L, advance.preview(down + 8_000).distance)
    }

    @Test fun releaseIsIndependentOfRefreshAndKeyRepeatRates() {
        val sparse = RemoteSeek(90, true, down, origin, 1_800_000L)
        for (elapsed in 0L..5_000L step 47) advance.preview(down + elapsed)
        assertEquals(sparse.preview(down + 5_000), advance.preview(down + 5_000))
        assertEquals(745_000L, advance.preview(down + 5_000).target)
    }

    @Test fun rewindUsesTheSameCurveAndStopsAtZero() {
        val reverse = RemoteSeek(89, false, down, origin, 1_800_000L)
        val move = reverse.preview(down + 1_200)
        assertFalse(move.forward)
        assertEquals(583_000L, move.target)
        assertEquals(advance.preview(down + 1_200).distance, move.distance)
        assertEquals(0L, reverse.preview(down + 20_000).target)
        assertEquals(origin, reverse.preview(down + 20_000).distance)
    }

    @Test fun clampReportsOnlyAvailableDistanceAndUnknownLengthStillAllowsSeeking() {
        val nearEnd = RemoteSeek(22, true, down, 57_000L, 60_000L)
        assertEquals(60_000L, nearEnd.preview(down + 8_000).target)
        assertEquals(3_000L, nearEnd.preview(down + 8_000).distance)
        val unknown = RemoteSeek(22, true, down, 57_000L, 0L)
        assertEquals(67_000L, unknown.preview(down).target)
    }
}
