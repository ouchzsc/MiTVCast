package local.mitvcast.tv

import java.io.IOException
import java.util.UUID
import java.util.concurrent.ExecutionException
import java.util.concurrent.Executors
import java.util.concurrent.Future
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.TimeUnit.SECONDS
import org.junit.After
import org.junit.Assert.*
import org.junit.Test

class VodBridgeTest {
    private val bridge = VodBridge()
    private val workers = Executors.newCachedThreadPool()
    private val source = "a".repeat(64)
    private val second = "b".repeat(64)
    private val mac = VodBridge.Offer(UUID.randomUUID().toString(), "书房", "192.168.0.5")
    private val series = VodBridge.Row("剧集", "", UUID.randomUUID().toString(), null)
    private val episode = VodBridge.Row("第 1 集", "线路 1", null, "https://media.example.com/a.mp4")
    private data class Browse(val source: String, val requestId: String, val id: String)
    private class Socket : VodBridge.Channel {
        private val sent = LinkedBlockingQueue<Browse>()
        override fun browse(source: String, requestId: String, id: String) {
            sent.add(Browse(source, requestId, id))
        }
        override fun cinema(source: String, requestId: String, query: String) {
            sent.add(Browse(source, requestId, query))
        }
        fun next() = requireNotNull(sent.poll(2, SECONDS))
        fun idle() = sent.isEmpty()
    }
    private val socket = Socket()

    @After fun close() {
        bridge.detach()
        workers.shutdownNow()
    }

    private fun read(id: String = "") =
        workers.submit<List<VodBridge.Row>> { bridge.read(source, mac.deviceId, id) }

    private fun cinema() = workers.submit<ByteArray> { bridge.cinema(source, mac.deviceId, "{}") }

    @Test fun cinemaNegotiatesCapabilitiesAndInterleavesIndependentTransfers() {
        val offered = mutableListOf<String>()
        bridge.onOffer = { offered.add(it) }
        bridge.announce(socket, source, mac)
        failed(cinema())
        bridge.announce(socket, source, mac.copy(cinema = true))
        assertEquals(listOf(source, source), offered)
        assertThrows(IOException::class.java) { bridge.cinema(second, mac.deviceId, "{}") }
        assertThrows(IOException::class.java) { bridge.cinema(source, mac.deviceId, "影".repeat(700)) }
        val a = cinema()
        val first = socket.next()
        val b = cinema()
        val second = socket.next()
        assertNotEquals(first.requestId, second.requestId)
        assertTrue(bridge.cinemaPage(Socket(), first.requestId, 0, 4, "YmFk"))
        assertTrue(bridge.cinemaPage(socket, first.requestId.uppercase(), 0, 8, "YWJj"))
        assertTrue(bridge.cinemaPage(socket, second.requestId, 0, 4, "YQ=="))
        assertFalse(a.isDone)
        assertArrayEquals("a".toByteArray(), b.get(2, SECONDS))
        assertTrue(bridge.cinemaPage(socket, first.requestId, 4, 8, "ZA=="))
        assertArrayEquals("abcd".toByteArray(), a.get(2, SECONDS))
        assertTrue(bridge.cinemaPage(socket, first.requestId, 4, 8, "ZA=="))
    }

    @Test fun cinemaBoundsBytesOffsetsAndActiveTransfersAndCancelsOnDetach() {
        bridge.announce(socket, source, mac.copy(cinema = true))
        for ((offset, total, data) in listOf(
            Triple(1, 4, "abc"), Triple(0, 4, ""), Triple(0, 2_796_208, "a"),
            Triple(0, 65_536, "a".repeat(32_769)), Triple(0, 4, "a".repeat(8))
        )) {
            val request = cinema()
            assertFalse(bridge.cinemaPage(socket, socket.next().requestId, offset, total, data))
            failed(request)
        }
        for (data in listOf("", "!!!!", "YQ =")) {
            val request = cinema()
            assertTrue(bridge.cinemaPage(socket, socket.next().requestId, 0, data.length, data))
            failed(request)
        }
        val pending = List(7) { cinema().also { socket.next() } }
        failed(cinema())
        assertTrue(socket.idle())
        bridge.detach(socket)
        pending.forEach(::failed)
    }

    private fun failed(future: Future<*>) {
        val error = assertThrows(ExecutionException::class.java) { future.get(2, SECONDS) }.cause
        assertTrue(error is IOException)
        assertNull(error!!.cause)
        assertFalse(error.message.orEmpty().contains(source))
    }

    @Test fun offersAreBoundToOneComputerAndOnlyAdvertisedSourcesMayBeRead() {
        val offered = mutableListOf<String>()
        bridge.onOffer = { offered.add(it) }
        repeat(2) { assertNull(bridge.announce(socket, source, mac)) }
        assertEquals(listOf(source), offered)
        assertEquals(listOf(mac), bridge.offers(source))
        assertTrue(bridge.offers(second).isEmpty())
        assertThrows(IOException::class.java) { bridge.read(second, mac.deviceId, "") }
        assertThrows(IOException::class.java) { bridge.read(source, UUID.randomUUID().toString(), "") }
        assertThrows(IOException::class.java) { bridge.read(source, mac.deviceId, episode.url!!) }
        assertTrue(socket.idle())
        assertThrows(IllegalArgumentException::class.java) {
            bridge.announce(socket, second, mac.copy(deviceId = UUID.randomUUID().toString()))
        }
        for (name in listOf(" ", "片".repeat(161))) assertThrows(IllegalArgumentException::class.java) {
            bridge.announce(socket, second, mac.copy(name = name))
        }
        repeat(62) { bridge.announce(socket, second, mac) }
        assertEquals(listOf(source, second), offered)
        assertThrows(IllegalArgumentException::class.java) { bridge.announce(socket, source, mac) }
    }

    @Test fun displaysBothComputersForOneSiteAndMatchesOnlyCurrentLibraryIdentityAndPeer() {
        val pc = VodBridge.Offer(UUID.randomUUID().toString(), mac.name, "192.168.0.6")
        val other = Socket()
        val macLibrary = LibrarySource(mac.peer, "共享", "客厅", "macOS", mac.deviceId.uppercase())
        val pcLibrary = LibrarySource(pc.peer, "共享", "书房", "Windows", pc.deviceId)
        val macLabel = mac.copy(computer = "Mac · 客厅")
        val pcLabel = pc.copy(computer = "Windows · 书房")
        bridge.updateLibraries(listOf(macLibrary))
        bridge.announce(socket, source, mac)
        bridge.announce(other, source, pc)
        bridge.announce(other, second, pc)
        assertEquals(listOf(macLabel, pc), bridge.offers(source))
        assertEquals("电脑 · ${pc.peer}", bridge.offers(second).single().computer)
        // Neither sharing the same IP nor knowing another machine's ID is enough.
        bridge.updateLibraries(listOf(
            LibrarySource(pc.peer, "共享", "错误地址", "Windows", mac.deviceId),
            LibrarySource(mac.peer, "共享", "错误设备", "macOS", pc.deviceId)
        ))
        assertEquals(listOf(mac, pc), bridge.offers(source))
        bridge.updateLibraries(listOf(macLibrary, pcLibrary))
        assertEquals(listOf(macLabel, pcLabel), bridge.offers(source))
        assertEquals(listOf(pcLabel), bridge.offers(second))
        bridge.updateLibraries(listOf(macLibrary))
        assertEquals(listOf(macLabel, pc), bridge.offers(source))
        bridge.detach(other)
        assertEquals(listOf(macLabel), bridge.offers(source))
        assertTrue(bridge.offers(second).isEmpty())
    }

    @Test fun selectedWindowsProviderIsCaseInsensitiveAndCannotFallBackToMac() {
        val pc = mac.copy(deviceId = UUID.randomUUID().toString().uppercase())
        val other = Socket()
        bridge.announce(socket, source, mac)
        bridge.announce(other, source, pc)
        bridge.announce(other, second, pc.copy(deviceId = pc.deviceId.lowercase()))
        val id = pc.deviceId.lowercase()
        val list = workers.submit<List<VodBridge.Row>> { bridge.read(source, id, "") }
        val request = other.next()
        assertTrue(socket.idle())
        assertTrue(bridge.page(other, request.requestId, 0, 1, listOf(series), 100))
        assertEquals(listOf(series), list.get(2, SECONDS))
        bridge.detach(other)
        assertThrows(IOException::class.java) { bridge.read(source, id, series.id!!) }
        assertTrue(socket.idle())
    }

    @Test fun notificationsSeeOnlyCompleteSnapshotsOutsideTheBridgeLock() {
        val snapshots = mutableListOf<List<VodBridge.Offer>>()
        bridge.onChange = {
            assertFalse(Thread.holdsLock(bridge))
            snapshots.add(bridge.offers(source))
        }
        val library = LibrarySource(mac.peer, "共享", "书房", "Mac", mac.deviceId)
        val named = mac.copy(computer = "Mac · 书房")
        val replacement = Socket()
        repeat(2) { bridge.announce(socket, source, mac) }
        repeat(2) { bridge.updateLibraries(listOf(library)) }
        bridge.announce(replacement, source, mac)
        bridge.detach(socket)
        bridge.updateLibraries(emptyList())
        bridge.detach(replacement)
        assertEquals(listOf(listOf(mac), listOf(named), listOf(named), listOf(mac), emptyList()), snapshots)
    }

    @Test fun readsOrderedRowsOnlyFromTheSelectedSocketAndRequest() {
        bridge.announce(socket, source, mac)
        val other = Socket()
        val secondMac = mac.copy(deviceId = UUID.randomUUID().toString())
        bridge.announce(other, source, secondMac)
        assertEquals(listOf(mac, secondMac), bridge.offers(source))
        val list = read()
        val browse = socket.next()
        assertEquals(source, browse.source)
        assertEquals("", browse.id)
        assertEquals(browse.requestId, UUID.fromString(browse.requestId).toString())
        assertTrue(other.idle())
        assertTrue(bridge.page(other, browse.requestId, 0, 1, listOf(episode), 120))
        assertTrue(bridge.page(socket, browse.requestId, 0, 2, listOf(series), 120))
        assertFalse(list.isDone)
        assertTrue(bridge.page(socket, browse.requestId, 1, 2, listOf(episode), 120))
        assertEquals(listOf(series, episode), list.get(2, SECONDS))
        val details = read(series.id!!)
        val request = socket.next()
        assertEquals(series.id, request.id)
        assertNotEquals(browse.requestId, request.requestId)
        assertTrue(bridge.page(socket, browse.requestId, 0, 1, listOf(series), 120))
        assertTrue(bridge.page(socket, request.requestId, 0, 1, listOf(episode), 120))
        assertEquals(listOf(episode), details.get(2, SECONDS))
    }

    @Test fun interruptionReplacementAndNetworkChangeCancelPendingReads() {
        bridge.announce(socket, source, mac)
        val interrupted = read()
        val stale = socket.next()
        assertTrue(interrupted.cancel(true))
        val first = read()
        socket.next()
        assertTrue(bridge.page(socket, stale.requestId, 0, 1, listOf(episode), 120))
        val newer = read()
        socket.next()
        failed(first)
        val replacement = Socket()
        assertSame(socket, bridge.announce(replacement, second, mac))
        failed(newer)
        assertTrue(bridge.offers(source).isEmpty())
        bridge.announce(replacement, source, mac)
        val disconnected = read()
        replacement.next()
        bridge.detach(socket)
        assertEquals(listOf(mac), bridge.offers(source))
        bridge.detach(replacement)
        failed(disconnected)
        bridge.announce(socket, source, mac)
        val offline = read()
        socket.next()
        bridge.detach()
        failed(offline)
        assertTrue(bridge.offers(source).isEmpty())
    }

    @Test fun emptyFailureAndInvalidBatchesNeverReturnPartialRows() {
        bridge.announce(socket, source, mac)
        val empty = read()
        assertTrue(bridge.page(socket, socket.next().requestId, 0, 0, emptyList(), 70))
        failed(empty)
        for ((offset, total, count) in listOf(
            Triple(0, 2, 1), Triple(2, 2, 1), Triple(1, 3, 1), Triple(1, 2, 0), Triple(1, 2, 2)
        )) {
            val list = read()
            val token = socket.next().requestId
            assertTrue(bridge.page(socket, token, 0, 2, listOf(series), 120))
            assertFalse(bridge.page(socket, token, offset, total, List(count) { episode }, 120))
            failed(list)
        }
        for ((total, count) in listOf(501 to 1, 9 to 9)) {
            val list = read()
            assertFalse(bridge.page(socket, socket.next().requestId, 0, total, List(count) { episode }, 120))
            failed(list)
        }
    }

    @Test fun wireBudgetCountsEveryBatchAcrossTheWholeRequest() {
        bridge.announce(socket, source, mac)
        for (extra in 0..1) {
            val list = read()
            val token = socket.next().requestId
            repeat(32) {
                assertTrue(bridge.page(socket, token, it * 8, 256 + extra, List(8) { episode }, 65536))
            }
            if (extra == 0) assertEquals(256, list.get(2, SECONDS).size)
            else {
                assertFalse(bridge.page(socket, token, 256, 257, listOf(episode), 1))
                failed(list)
            }
        }
    }

    @Test fun mediaMustPassTelevisionAddressChecksAndBeDirectHttpsWithoutCredentials() {
        val http = OnlineHttp()
        try {
            val signed = "https://media.example.com/a.M3U8?token=a%2Bb"
            assertEquals(signed, VodBridge.mediaUrl(signed, http::validate))
            for (url in listOf(
                "https://127.0.0.1/file.mp4", "https://box.local/a.mp4", "http://example.com/a.mp4",
                "https://example.com/api?x=.mp4", "https://example.com/a.mp4#id",
                "https://user:pwd@example.com/a.mp4", "https://example.com/a.mp4?u%73ername=a",
                "https://example.com/a.m3u8?route=1;PASSword=xyz", signed + "x".repeat(4096),
                "$signed&api_key=a", "$signed&APIKEY=a", "$signed&access_token=a", "$signed&Authorization=a"
            )) assertThrows(IllegalArgumentException::class.java) { VodBridge.mediaUrl(url, http::validate) }
        } finally {
            http.close()
        }
    }
}
