package local.mitvcast.tv

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertSame
import org.junit.Assert.assertTrue
import org.junit.Test

class ThumbnailQueueTest {
    private val queue = ThumbnailQueue()
    private fun source(id: String) = LibrarySource("192.168.0.1", "电影", "客厅", "macOS", id, true)
    private val mac = source("a")
    private val pc = source("b")
    private fun next() = queue.next { false }!!

    @Test fun visibleItemsOnlyOneAtATimeSkippingCachedImagesAndMisses() {
        queue.show(mac, listOf("video", "video", "episode", "other"))
        val first = next()
        assertEquals("video", first.key.id)
        assertNull(queue.next { false })
        assertTrue(queue.finish(first))
        val second = queue.next { it.id in setOf("video", "episode") }!!
        assertEquals("other", second.key.id)
        assertTrue(queue.finish(second))
        assertNull(queue.next { true })
    }

    @Test fun wrongSourceOrTokenCannotSupplyArtwork() {
        queue.show(mac, listOf("movie"))
        val request = next()
        assertNull(queue.match(pc, "movie", request.token))
        assertNull(queue.match(source("a"), "movie", request.token))
        assertNull(queue.match(mac, "other", request.token))
        assertNull(queue.match(mac, "movie", "stale"))
        assertSame(request, queue.match(mac, "movie", request.token.uppercase()))
    }

    @Test fun pageChangesAndReopeningSameEntryIgnoreDelayedResults() {
        queue.show(mac, listOf("movie"))
        val old = next()
        queue.show(mac, listOf("video"))
        queue.show(mac, listOf("movie"))
        val current = next()
        assertFalse(queue.finish(old))
        assertNull(queue.match(mac, "movie", old.token))
        assertSame(current, queue.pending)
        queue.show(pc, listOf("movie"))
        assertFalse(queue.finish(current))
        assertSame(pc, next().key.source)
    }

    @Test fun movingWithinPageKeepsPendingButHidingOrUsingOlderDesktopStopsFetches() {
        queue.show(mac, listOf("1", "2"))
        val request = next()
        queue.show(mac, listOf("2", "1"))
        assertSame(request, queue.pending)
        queue.show(null, emptyList())
        assertFalse(queue.finish(request))
        assertNull(queue.next { false })
        queue.show(LibrarySource("host", "root", "computer", "Windows", "old"), listOf("1"))
        assertNull(queue.next { false })
    }

    @Test fun requestingAnImageDoesNotConsumeOrReplaceAPlaybackOrSeedRequest() {
        val selection = mac.beginRequest()!!
        queue.show(mac, listOf("movie"))
        assertTrue(queue.finish(next()))
        assertTrue(mac.acceptsReply(selection))
    }
}
