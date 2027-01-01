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
        assertEquals(610_000L, advance.preview(down + 299).target)
        val first = advance.preview(down + 6_000)
        val next = RemoteSeek(22, true, down + 6_100, first.target, 1_800_000L)
        assertEquals(first.target + 10_000, next.preview(down + 6_200).target)
        assertEquals(0, next.preview(down + 6_200).speed)
    }

    @Test fun initialSpeedFollowsDurationWithLowerAndUpperLimits() {
        for ((minutes, rate) in listOf(0 to 30, 5 to 30, 45 to 54, 120 to 144, 180 to 150)) {
            val seek = RemoteSeek(22, true, down, 0L, minutes * 60_000L)
            assertEquals(0, seek.preview(down + 299).speed)
            assertEquals(rate, seek.preview(down + 300).speed)
            assertEquals(10_000L, seek.preview(down + 300).distance)
            assertEquals(10_000L + 700L * rate, seek.preview(down + 1_000).distance)
        }
        val movie = RemoteSeek(90, true, down, origin, 7_200_000L)
        assertEquals(254_800L, movie.preview(down + 2_000).distance)
        assertEquals(200, movie.preview(down + 4_000).speed)
        assertEquals(300, movie.preview(down + 7_000).speed)
        assertEquals(1_442_800L, movie.preview(down + 8_000).distance)
    }

    @Test fun roundingTheDisplayedRateDoesNotChangeTheTarget() {
        val episode = RemoteSeek(22, true, down, 0L, 2_680_000L)
        val move = episode.preview(down + 1_300)
        assertEquals(54, move.speed)
        assertEquals(63_600L, move.distance)
    }

    @Test fun fineTuningMovesFiveSecondsInEitherDirectionAndCanAccelerateAgain() {
        val ahead = RemoteSeek(22, true, down, origin, 7_200_000L, fineTune = true)
        val back = RemoteSeek(21, false, down, origin, 7_200_000L, fineTune = true)
        assertEquals(605_000L, ahead.preview(down + 299).target)
        assertEquals(595_000L, back.preview(down + 100).target)
        assertEquals(5_000L, ahead.preview(down + 300).distance)
        assertEquals(105_800L, back.preview(down + 1_000).distance)
    }

    @Test fun crossesSpeedThresholdsWithoutJumping() {
        val stages = listOf(
            Triple(300L, 36, 10_000L),
            Triple(4_000L, 72, 143_200L), Triple(7_000L, 144, 359_200L)
        )
        for ((held, speed, distance) in stages) {
            val before = advance.preview(down + held - 1)
            val at = advance.preview(down + held)
            assertEquals(speed, at.speed)
            assertEquals(distance, at.distance)
            assertEquals(before.speed.toLong(), at.target - before.target)
            assertEquals(speed.toLong(), advance.preview(down + held + 1).target - at.target)
        }
        assertEquals(503_200L, advance.preview(down + 8_000).distance)
    }

    @Test fun releaseIsIndependentOfRefreshAndKeyRepeatRates() {
        val sparse = RemoteSeek(90, true, down, origin, 1_800_000L)
        for (elapsed in 0L..5_000L step 47) advance.preview(down + elapsed)
        assertEquals(sparse.preview(down + 5_000), advance.preview(down + 5_000))
        assertEquals(815_200L, advance.preview(down + 5_000).target)
    }

    @Test fun rewindUsesTheSameCurveAndStopsAtZero() {
        val reverse = RemoteSeek(89, false, down, origin, 1_800_000L)
        val move = reverse.preview(down + 1_200)
        assertFalse(move.forward)
        assertEquals(557_600L, move.target)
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
