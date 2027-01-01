package local.mitvcast.tv

import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class StartupMotionTest {
    @Test fun foldsMeetAtTheSoundHitAndHoldBeforeExit() {
        assertEquals(0f, StartupMotion.stroke(0), 0f)
        assertEquals(.5f, StartupMotion.stroke(375), .001f)
        assertEquals(1f, StartupMotion.stroke(750), 0f)
        assertEquals(1f, StartupMotion.bloom(750), 0f)
        assertEquals(0f, StartupMotion.bloom(1_200), 0f)
        assertEquals(1f, StartupMotion.scale(1_200), .001f)
        assertEquals(0f, StartupMotion.exit(1_500), 0f)
        assertEquals(.5f, StartupMotion.exit(1_850), .001f)
        assertEquals(1f, StartupMotion.exit(2_200), 0f)
    }

    @Test fun elapsedTimeStaysBoundedAcrossSkippedFrames() {
        var previous = 0f
        for (ms in listOf(-15L, 0L, 80L, 600L, 1_613L, 2_123L, 4_000L)) {
            assertTrue(StartupMotion.stroke(ms) in 0f..1f)
            assertTrue(StartupMotion.bloom(ms) in 0f..1f)
            val fade = StartupMotion.exit(ms)
            assertTrue(fade in previous..1f)
            previous = fade
        }
    }
}
