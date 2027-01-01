package local.mitvcast.tv

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class PlaybackHistoryTest {
    private var saved: String? = null
    private fun open() = PlaybackHistory(saved) { saved = it }
    private val movie = PlaybackHistory.fileKey("a".repeat(64))
    private val episode = PlaybackHistory.fileKey("b".repeat(64))

    @Test fun checkpointPauseAndExitSurviveRestart() {
        val session = open().Session(movie, false, 0)
        session.observe(4500, false)
        assertNull(saved)
        session.observe(5010, false)
        assertEquals(5010L, open().position(movie))
        session.observe(5775, true)
        assertEquals(5775L, open().position(movie))
        session.observe(6732, false)
        session.finish(false)
        val resumed = open().Session(movie, false, 0)
        assertEquals(6732L, resumed.startPosition(0))
        assertEquals(6732L, resumed.startPosition(60_000))
    }

    @Test fun episodesAndMoviesDoNotShareProgress() {
        val nextEpisode = PlaybackHistory.fileKey("c".repeat(64))
        val history = open()
        history.Session(episode, false, 0).manualSeek(450_000)
        history.Session(nextEpisode, false, 0).manualSeek(20_000)
        assertEquals(450_000L, open().position(episode))
        assertEquals(0L, open().position(movie))
        history.Session(episode, false, 0).finish(true)
        assertEquals(0L, open().position(episode))
        assertEquals(20_000L, open().position(nextEpisode))
    }

    @Test fun savingNewPositionKeepsOlderOpaqueMarks() {
        val oldMark = "legacy:saved:3"
        saved = "$oldMark 41500\n$movie 7500"
        val history = open()
        assertEquals(7500L, history.Session(movie, false, 0).startPosition(60_000))
        history.Session(movie, false, 0).manualSeek(12_000)
        assertEquals(41_500L, open().position(oldMark))
        assertEquals(12_000L, open().position(movie))
    }

    @Test fun interruptedOpenDoesNotOverwritePosition() {
        open().Session(movie, false, 0).manualSeek(51_000)
        val cancelled = open().Session(movie, false, 0)
        cancelled.observe(0, true)
        cancelled.finish(false)
        val failed = open().Session(movie, false, 0)
        assertEquals(51_000L, failed.startPosition(100_000))
        failed.finish(false)
        assertEquals(51_000L, open().position(movie))
    }

    @Test fun userCanRestartOrSeekBeforeReady() {
        open().Session(movie, false, 0).manualSeek(5_000)
        val next = open().Session(movie, false, 0)
        next.manualSeek(0)
        assertEquals(0L, next.startPosition(20_000))
        assertEquals(0L, open().position(movie))
        next.manualSeek(3000)
        next.finish(false)
        assertEquals(3000L, open().position(movie))
    }

    @Test fun stalePositionAtOrPastEndIsDiscarded() {
        open().Session(movie, false, 0).manualSeek(90_000)
        assertEquals(0L, open().Session(movie, false, 0).startPosition(90_000))
        assertEquals(0L, open().position(movie))
    }

    @Test fun compatibilityModeAddsTheStreamOffsetExactlyOnce() {
        val id = "a".repeat(64)
        val history = open()
        history.Session(movie, false, 0).manualSeek(257_350)
        assertEquals(257, history.resumeSeconds(id))
        val stream = history.Session(movie, true, 257)
        assertEquals(0L, stream.startPosition(600_000))
        stream.observe(11_400, false)
        stream.finish(false)
        assertEquals(268, open().resumeSeconds(id))
        assertEquals(268_400L, open().Session(movie, false, 0).startPosition(500_000))
        open().Session(movie, true, 0).observe(0, true)
        assertEquals(0, open().resumeSeconds(id))
    }

    @Test fun recentlyWatchedItemsSurvivePruning() {
        val h = open()
        fun item(index: Int) = PlaybackHistory.fileKey(index.toString(16).padStart(64, '0'))
        repeat(256) { h.Session(item(it), false, 0).manualSeek(5000) }
        h.Session(item(0), false, 0).manualSeek(9999)
        h.Session(movie, false, 0).manualSeek(2000)
        assertEquals(9999L, open().position(item(0)))
        assertEquals(0L, open().position(item(1)))
        assertTrue(saved!!.lines().size <= 256)
    }
}
