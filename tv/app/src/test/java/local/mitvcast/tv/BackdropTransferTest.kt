package local.mitvcast.tv

import java.util.Base64
import local.mitvcast.tv.BackdropTransfer.Companion.CHUNK
import local.mitvcast.tv.BackdropTransfer.Companion.MAX_BYTES
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertSame
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test

class BackdropTransferTest {
    private val selection = BackdropSelection()
    private fun source(thumbnails: Boolean = true, backdrops: Boolean = true) =
        LibrarySource("192.168.1.20", "影片", "书房", "Windows", "pc", thumbnails, backdrops)
    private val pc = source()
    private fun transfer() = BackdropTransfer(ThumbnailQueue.Key(pc, "photo"))
    private val encoder = Base64.getEncoder()
    private val decoder = Base64.getDecoder()
    private val chunk = encoder.encodeToString(ByteArray(CHUNK))

    @Test fun requiresBothCapabilitiesAndAnActiveGridSelection() {
        assertFalse(selection.show(source(backdrops = false), "photo"))
        assertFalse(selection.show(source(thumbnails = false), "photo"))
        assertFalse(selection.show(null, "photo"))
        assertFalse(selection.show(pc, null))
        assertNull(selection.pending)
        assertTrue(selection.show(pc, "photo"))
        val request = selection.pending!!
        assertFalse(selection.show(pc, "photo"))
        assertSame(request, selection.pending)
        assertTrue(selection.show(pc, null))
        assertNull(selection.pending)
        assertNull(selection.key)
        assertFalse(selection.finish(request))
    }

    @Test fun ignoresStaleSourcesItemsAndTokensWithoutInvalidatingBrowseOrPlay() {
        val playback = pc.beginRequest()
        selection.show(pc, "a")
        val first = selection.pending!!
        first.append(0, CHUNK + 1, chunk)
        assertNull(selection.match(source(), "a", first.token))
        assertNull(selection.match(pc, "b", first.token))
        assertNull(selection.match(pc, "a", "old"))
        assertSame(first, selection.match(pc, "a", first.token.uppercase()))
        selection.show(pc, "b")
        selection.show(pc, "a")
        val current = selection.pending!!
        assertNotEquals(first.token, current.token)
        assertNull(selection.match(pc, "a", first.token))
        assertFalse(selection.finish(first))
        assertTrue(selection.show(source(), "a"))
        assertFalse(selection.finish(current))
        assertTrue(pc.acceptsReply(playback))
    }

    @Test fun timeoutOrMissRetainsTheThumbnailUntilFocusChanges() {
        selection.show(pc, "a")
        val timedOut = selection.pending!!
        assertTrue(selection.finish(timedOut))
        assertFalse(selection.finish(timedOut))
        assertNull(selection.match(pc, "a", timedOut.token))
        assertFalse(selection.show(pc, "a"))
        assertNull(selection.pending)
        assertEquals("a", selection.key?.id)
        selection.show(null, null)
        assertTrue(selection.show(pc, "a"))
        assertNotEquals(timedOut.token, selection.pending!!.token)
    }

    @Test fun exactChunkSizesAndFinalPaddingIncludingLargestPicture() {
        for (size in listOf(1, 2, 3, CHUNK - 1, CHUNK, CHUNK * 2, CHUNK * 2 + 1, MAX_BYTES)) {
            val photo = ByteArray(size) { (it * 17 + it / CHUNK).toByte() }
            val image = transfer()
            for (offset in photo.indices step CHUNK) {
                assertFalse(image.complete)
                val chunk = photo.copyOfRange(offset, minOf(offset + CHUNK, size))
                image.append(offset, size, encoder.encodeToString(chunk))
            }
            assertTrue(image.complete)
            assertArrayEquals(photo, image.assemble { decoder.decode(it) })
            assertThrows(IllegalArgumentException::class.java) { image.append(0, 0, "") }
        }
    }

    @Test fun explicitMissingImageIsCompleteWithoutDecoding() {
        val empty = transfer()
        empty.append(0, 0, "")
        assertTrue(empty.complete)
        assertNull(empty.assemble { error("must not decode an empty response") })
    }

    @Test fun rejectsOversizedGappedRepeatedReorderedOrTruncatedChunks() {
        val parts = transfer()
        assertThrows(IllegalArgumentException::class.java) { parts.append(0, MAX_BYTES + 1, chunk) }
        assertThrows(IllegalArgumentException::class.java) { parts.append(0, -1, "") }
        assertThrows(IllegalArgumentException::class.java) { parts.append(0, 0, "AAAA") }
        assertThrows(IllegalArgumentException::class.java) { parts.append(1, 10, "") }
        assertThrows(IllegalArgumentException::class.java) { parts.append(0, CHUNK, chunk.dropLast(4)) }
        parts.append(0, CHUNK + 2, chunk)
        assertThrows(IllegalStateException::class.java) { parts.assemble { decoder.decode(it) } }
        assertThrows(IllegalArgumentException::class.java) { parts.append(0, CHUNK + 2, chunk) }
        assertThrows(IllegalArgumentException::class.java) { parts.append(CHUNK + 1, CHUNK + 2, "AA==") }
        assertThrows(IllegalArgumentException::class.java) { parts.append(CHUNK, CHUNK + 1, "AA==") }
        assertThrows(IllegalArgumentException::class.java) { parts.append(CHUNK, CHUNK + 2, "") }
        assertThrows(IllegalArgumentException::class.java) { parts.append(CHUNK, CHUNK + 2, "AAAAAAAA") }
    }

    @Test fun invalidBase64OrIncorrectDecodedLengthCannotReachTheBitmapDecoder() {
        for (text in listOf("!!!!", "AAAA", "AA==")) {
            val response = transfer()
            response.append(0, 2, text)
            assertThrows(IllegalArgumentException::class.java) { response.assemble { decoder.decode(it) } }
        }
    }
}
