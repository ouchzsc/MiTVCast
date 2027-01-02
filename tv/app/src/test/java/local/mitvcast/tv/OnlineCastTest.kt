package local.mitvcast.tv

import org.junit.Assert.*
import org.junit.Test

class OnlineCastTest {
    private val sender = Any()
    private val second = Any()
    private val events = mutableListOf<Pair<Any, OnlineCast.Update>>()
    private val session = OnlineCast<Any> { socket, update -> events.add(socket to update) }

    @Test fun onlineStateOnlyGoesToItsOriginatingSocket() {
        assertTrue(session.acceptsControls(second, previouslyOnline = false))
        session.begin(sender, "a")
        assertTrue(session.acceptsControls(sender, previouslyOnline = true))
        assertFalse(session.acceptsControls(second, previouslyOnline = false))
        session.publish("PLAYING", 42, 100, "")
        session.publish("PAUSED_PLAYBACK", 43, 100, "")
        session.end()
        session.end()
        assertEquals(listOf(
            sender to OnlineCast.Update("a", "TRANSITIONING", 0, 0, ""),
            sender to OnlineCast.Update("a", "PLAYING", 42, 100, ""),
            sender to OnlineCast.Update("a", "PAUSED_PLAYBACK", 43, 100, ""),
            sender to OnlineCast.Update("a", "STOPPED", 0, 0, "")
        ), events)
        assertFalse(session.acceptsControls(sender, previouslyOnline = true))
        assertTrue(session.acceptsControls(second, previouslyOnline = false))
    }

    @Test fun replacementNotifiesOldSessionBeforeNewAndIgnoresLateClose() {
        session.begin(sender, "a")
        session.begin(sender, "b")
        session.begin(second, "c")
        session.detach(sender)
        session.publish("PLAYING", 0, 0, "")
        assertEquals(listOf("a", "a", "b", "b", "c", "c"), events.map { it.second.id })
        assertEquals(listOf("TRANSITIONING", "STOPPED", "TRANSITIONING", "STOPPED", "TRANSITIONING", "PLAYING"),
            events.map { it.second.state })
        assertEquals(listOf(sender, sender, sender, sender, second, second), events.map { it.first })
        assertFalse(session.acceptsControls(sender, previouslyOnline = true))
        assertTrue(session.acceptsControls(second, previouslyOnline = true))
    }

    @Test fun disconnectAndNetworkChangesKeepPlaybackPrivate() {
        for (networkChange in listOf(false, true)) {
            events.clear()
            session.begin(sender, "a")
            if (networkChange) session.detach() else session.detach(sender)
            session.publish("PLAYING", 42, 100, "")
            assertFalse(session.acceptsControls(sender, previouslyOnline = true))
            assertFalse(session.acceptsControls(second, previouslyOnline = false))
            session.end()
            assertEquals(1, events.size)
            assertTrue(session.acceptsControls(second, previouslyOnline = false))
        }
    }

    @Test fun aTerminalFailureIsSentOnceAndRetiresTheController() {
        session.begin(sender, "a")
        session.publish("ERROR", 7, 42, "在线播放失败")
        session.publish("ERROR", 7, 42, "在线播放失败")
        session.end()
        assertEquals(2, events.size)
        assertEquals(sender to OnlineCast.Update("a", "ERROR", 7, 42, "在线播放失败"), events.last())
        assertFalse(session.acceptsControls(sender, previouslyOnline = true))
    }
}
