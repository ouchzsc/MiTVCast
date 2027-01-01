package local.mitvcast.tv

import org.junit.Assert.*
import org.junit.Test

class LiveSeekTest {
    @Test fun afterResumeBothDirectionsUseOriginalMovieClock() {
        val stream = LiveSeek(180, 1673)
        assertEquals(1_853_000L, stream.lengthMs)
        assertEquals(182_490L, stream.originMs(2_490))
        for ((forward, expected) in listOf(true to 192, false to 172)) {
            val action = RemoteSeek(0, forward, 100L, stream.originMs(2_490), stream.lengthMs)
            assertTrue(stream.request(action.preview(110).target) { it == expected })
            assertTrue(stream.pending)
            stream.clear()
        }
    }

    @Test fun clampToPlayableSecondsIncludingUnknownDurationAndBeginning() {
        for ((offset, duration, last) in listOf(Triple(0, 1, 0), Triple(250, 4, 253),
            Triple(5, 0, 604800), Triple(600000, 5000, 604800))) {
            val stream = LiveSeek(offset, duration)
            assertTrue(stream.request(Long.MAX_VALUE) { it == last })
            stream.clear()
            assertTrue(stream.request(-8_000) { it == 0 })
        }
    }

    @Test fun onlyMostRecentTapFollowsAcknowledgedStream() {
        val stream = LiveSeek(100, 200)
        val sent = mutableListOf<Int>()
        for (target in listOf(110, 120, 130)) {
            stream.request(target * 1000L, sent::add)
            assertEquals(target * 1000L, stream.originMs(500))
        }
        assertEquals(listOf(110), sent)
        assertNull(stream.followUp(45))
        assertEquals(130, stream.followUp(110))
        stream.request(110_000, sent::add)
        assertNull(stream.followUp(110))
        stream.clear()
        assertEquals(100_900L, stream.originMs(900))
        assertFalse(stream.pending)
    }

    @Test fun disconnectedSenderDoesNotChangeClock() {
        val stream = LiveSeek(80, 30)
        assertFalse(stream.request(102_000) { false })
        assertFalse(stream.pending)
        assertEquals(83_000L, stream.originMs(3000))
    }
}
