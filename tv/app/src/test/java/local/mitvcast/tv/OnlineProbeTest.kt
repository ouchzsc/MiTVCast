package local.mitvcast.tv

import java.io.ByteArrayOutputStream
import java.net.InetAddress
import java.net.Socket
import java.net.SocketAddress
import java.net.SocketTimeoutException
import java.util.ArrayDeque
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit.SECONDS
import javax.net.SocketFactory
import local.mitvcast.tv.ProbeResult.*
import okhttp3.Dns
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class OnlineProbeTest {
    private val fake = Responses()
    private var beforeDns: () -> Unit = {}
    private val http = OnlineHttp(object : Dns {
        override fun lookup(hostname: String): List<InetAddress> {
            beforeDns()
            return listOf(InetAddress.getByAddress(byteArrayOf(8, 8, 8, 8)))
        }
    }, fake)
    private val probe = OnlineProbe(http)
    private val movie = OnlineEntry("movie", "http://media.example.com/movie.mp4")
    private val live = OnlineEntry("live", "http://media.example.com/live.M3U8?key=x")
    private val master = "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=500\nfirst/index.m3u8\n" +
        "#EXT-X-STREAM-INF:BANDWIDTH=900\nsecond/index.m3u8\n"
    private val playlist = "#EXTM3U\n#EXT-X-TARGETDURATION:4\n#EXTINF:4,\nclip.ts?key=1\n"

    @After fun close() = http.close()

    @Test fun directMediaUsesOnlyHeadAndSkipsDetailsAndPrivateAddresses() {
        assertEquals(UNKNOWN, probe.check(movie.copy(detail = true)))
        assertEquals(UNKNOWN, probe.check(movie.copy(url = "http://localhost/file.mp4")))
        assertEquals(UNKNOWN, probe.check(movie.copy(url = "file:///file.mp4")))
        fake.reply(type = "video/mp4", length = 9999999)
        assertEquals(AVAILABLE, probe.check(movie))
        assertEquals(listOf("HEAD /movie.mp4"), fake.sent)
    }

    @Test fun hidesConfirmedErrorsOnly() {
        for (code in listOf(401, 403, 405, 429, 500, 501, 503)) {
            fake.reply(code, "text/html")
            assertEquals("HEAD $code", UNKNOWN, probe.check(movie))
        }
        for (code in listOf(404, 410, 200)) {
            fake.reply(code, "text/html; charset=utf-8")
            assertEquals("HEAD $code", UNAVAILABLE, probe.check(movie))
        }
        fake.reply(type = "application/json")
        assertEquals(UNKNOWN, probe.check(movie))
        fake.reply(type = "video/unknown")
        assertEquals(UNKNOWN, probe.check(movie))
        beforeDns = { throw SocketTimeoutException() }
        assertEquals(UNKNOWN, probe.check(movie))
        assertTrue(fake.sent.all { it.startsWith("HEAD ") })
    }

    @Test fun followsTheFirstVariantRelativeToTheFinalHeadUrlAndOnlyHeadsTheSegment() {
        fake.redirect("/cdn/main.m3u8")
        fake.playlist(master)
        fake.playlist(playlist)
        fake.reply(type = "video/mp2t", length = 1000000)
        assertEquals(AVAILABLE, probe.check(live))
        assertEquals(listOf(
            "HEAD /live.M3U8?key=x", "HEAD /cdn/main.m3u8", "GET /cdn/main.m3u8",
            "HEAD /cdn/first/index.m3u8", "GET /cdn/first/index.m3u8", "HEAD /cdn/first/clip.ts?key=1"
        ), fake.sent)
        assertTrue(fake.written.filter { it.startsWith("GET ") }.all { it.contains("Range: bytes=0-65535") })
    }

    @Test fun honorsExplicitManifestFlagAndDoesNotDownloadSegments() {
        val explicit = live.copy(url = "http://media.example.com/live", hls = true)
        for ((code, expected) in listOf(404 to UNAVAILABLE, 405 to UNKNOWN, 429 to UNKNOWN, 200 to AVAILABLE)) {
            fake.playlist(playlist + "#EXT-X-ENDLIST\n", "text/plain")
            fake.reply(code, "video/mp2t")
            assertEquals(expected, probe.check(explicit))
        }
        assertTrue(fake.sent.filter { it.startsWith("GET ") }.all { it == "GET /live" })
    }

    @Test fun distinguishesHeadDenialFromConfirmedManifestDenialAndErrorPages() {
        for (status in listOf(401, 403)) {
            fake.reply(status, "text/html")
            assertEquals(UNKNOWN, probe.check(live))
            fake.reply()
            fake.reply(status, "text/html")
            assertEquals(UNAVAILABLE, probe.check(live))
        }
        fake.reply()
        fake.reply(503, "text/html")
        assertEquals(UNKNOWN, probe.check(live))
        fake.playlist("\uFEFF <!DOCTYPE HTML><html>Gone</html>")
        assertEquals(UNAVAILABLE, probe.check(live))
        fake.playlist("#EXTM3U\n#EXT-X-TARGETDURATION:6\n")
        assertEquals(UNKNOWN, probe.check(live))
    }

    @Test fun samplesLatestCompleteLiveSegmentAndKeepsTheFeedOnAMiss() {
        val rolling = playlist + "#EXTINF:4,\nrecent.ts\n#EXTINF:4,\n#EXT-X-GAP\ngap.ts\n" +
            "#EXT-X-PART:DURATION=0.5,URI=\"partial.ts\"\n"
        for (code in listOf(404, 410, 200)) {
            fake.playlist(rolling)
            fake.reply(code, "video/mp2t")
            assertEquals(if (code == 200) AVAILABLE else UNKNOWN, probe.check(live))
            assertEquals("HEAD /recent.ts", fake.sent.last())
        }
        fake.playlist(playlist)
        fake.reply(404)
        assertEquals(UNKNOWN, probe.check(live))
        assertEquals(12, fake.sent.size)
        assertTrue(fake.sent.none { it.contains("gap.ts") || it.contains("partial.ts") })
    }

    @Test fun missingFirstVariantDoesNotHideAMasterWithOtherRenditions() {
        for (status in listOf(404, 410)) {
            fake.playlist(master)
            fake.reply(status, "text/html")
            assertEquals(UNKNOWN, probe.check(live))
        }
        fake.playlist(master)
        fake.reply()
        fake.reply(403)
        assertEquals(UNKNOWN, probe.check(live))
        fake.playlist(master)
        fake.playlist(playlist + "#EXT-X-ENDLIST\n")
        fake.reply(410)
        assertEquals(UNKNOWN, probe.check(live))
        assertTrue(fake.sent.none { it.contains("/second/") })

        fake.playlist(master.substringBefore("#EXT-X-STREAM-INF:BANDWIDTH=900"))
        fake.reply(404)
        assertEquals(UNAVAILABLE, probe.check(live))
    }

    @Test fun verifiesTheBodyOfATextHtmlPlaylistAndNeverGetsDirectMedia() {
        fake.playlist(playlist, "text/html; charset=UTF-8")
        fake.reply(type = "video/mp2t")
        assertEquals(AVAILABLE, probe.check(live))
        fake.playlist("<HTML lang=\"en\"><body>Missing</body></html>", "text/html")
        assertEquals(UNAVAILABLE, probe.check(live))
        fake.playlist("<htmlish>", "text/html")
        assertEquals(UNKNOWN, probe.check(live))
        fake.reply(type = "text/html")
        fake.reply(429, "text/html")
        assertEquals(UNKNOWN, probe.check(live))
        fake.reply(403, "text/html")
        assertEquals(UNKNOWN, probe.check(movie))
        assertFalse(fake.sent.any { it.startsWith("GET /movie.mp4") })
    }

    @Test fun neverFollowsKeysOrRequestsCredentialsOrPrivateVariants() {
        val prefixed = playlist.replace("#EXTINF:", "#EXT-X-KEY:METHOD=AES-128,URI=\"key.bin\"\n#EXTINF:")
        fake.playlist(prefixed)
        fake.reply(type = "video/mp2t")
        assertEquals(AVAILABLE, probe.check(live))
        fake.playlist(playlist.replace("clip.ts", "http://secret@example.com/clip.ts"))
        assertEquals(UNKNOWN, probe.check(live))
        fake.playlist(master.replace("first/index.m3u8", "http://192.168.2.3/private.m3u8"))
        assertEquals(UNKNOWN, probe.check(live))
        assertEquals(7, fake.sent.size)
        assertFalse(fake.sent.any { it.contains("key.bin") || it.contains("private") })
    }

    @Test fun boundsManifestBytesAndDisallowsNonTextOrRedirectedGets() {
        fake.reply(type = "video/mp4")
        assertEquals(UNKNOWN, probe.check(live))
        fake.reply(length = 65537)
        assertEquals(UNKNOWN, probe.check(live))
        assertTrue(fake.sent.none { it.startsWith("GET ") })
        fake.reply()
        fake.reply(body = playlist + " ".repeat(65537), length = null)
        assertEquals(UNKNOWN, probe.check(live))
        fake.reply()
        fake.redirect("/movie.mp4")
        assertEquals(UNKNOWN, probe.check(live))
        assertFalse(fake.sent.any { it.startsWith("GET /movie.mp4") })
        assertFalse(fake.sent.any { it.contains("clip.ts") })
    }

    @Test fun acceptsOnlyCompleteRangeManifestsAndNeverGetsAnExplicitMediaVariant() {
        val length = playlist.toByteArray().size
        fake.reply()
        fake.reply(206, body = playlist, extra = "Content-Range: bytes 0-${length - 1}/$length\r\n")
        fake.reply(type = "application/octet-stream")
        assertEquals(AVAILABLE, probe.check(live))
        fake.reply()
        fake.reply(206, body = playlist, extra = "Content-Range: bytes 0-${length - 1}/999999\r\n")
        assertEquals(UNKNOWN, probe.check(live))
        fake.playlist(master.replace("first/index.m3u8", "movie.mp4"))
        fake.reply(type = "text/plain")
        assertEquals(UNKNOWN, probe.check(live))
        assertFalse(fake.sent.any { it.startsWith("GET /movie.mp4") })
    }

    @Test fun refusesPrivateTargetsAndStopsLoopsAndNestedMasters() {
        fake.playlist(playlist.replace("clip.ts", "http://127.0.0.1/clip.ts"))
        assertEquals(UNKNOWN, probe.check(live))
        fake.playlist(master.replace("first/index.m3u8", live.url))
        assertEquals(UNKNOWN, probe.check(live))
        fake.playlist(master)
        fake.playlist(master)
        assertEquals(UNKNOWN, probe.check(live))
        assertEquals(8, fake.sent.size)
        assertFalse(fake.sent.any { it.contains("clip.ts") })
    }

    @Test fun capsAllRequestsIncludingRedirects() {
        repeat(9) { fake.redirect("/redirect$it") }
        assertEquals(UNKNOWN, probe.check(movie))
        assertEquals(8, fake.sent.size)
    }

    @Test fun interruptCancelsOnlyThePendingCheckWithoutWaitingForDns() {
        val started = CountDownLatch(1)
        val release = CountDownLatch(1)
        beforeDns = { started.countDown(); release.await() }
        var outcome: ProbeResult? = null
        var interrupted = false
        val worker = Thread {
            outcome = probe.check(movie)
            interrupted = Thread.currentThread().isInterrupted
        }
        try {
            worker.start()
            assertTrue(started.await(2, SECONDS))
            worker.interrupt()
            worker.join(1000)
            assertFalse(worker.isAlive)
            assertEquals(UNKNOWN, outcome)
            assertTrue(interrupted)
        } finally {
            release.countDown()
        }
    }

    // In-memory sockets exercise the production URL filtering and redirect path without a server.
    private class Responses : SocketFactory() {
        private val responses = ArrayDeque<ByteArray>()
        private val outputs = mutableListOf<ByteArrayOutputStream>()
        val written get() = outputs.map { it.toString("UTF-8") }.filter { it.isNotEmpty() }
        val sent get() = written.map { it.substringBefore(" HTTP/") }

        fun playlist(text: String, type: String = "application/vnd.apple.mpegurl") {
            reply(type = type, length = text.toByteArray().size)
            reply(type = type, body = text)
        }

        fun redirect(url: String) = reply(302, extra = "Location: $url\r\n")

        fun reply(
            status: Int = 200, type: String = "application/vnd.apple.mpegurl", body: String = "",
            length: Int? = body.toByteArray().size, extra: String = ""
        ) {
            val size = if (length == null) "" else "Content-Length: $length\r\n"
            responses.add(("HTTP/1.1 $status Test\r\nConnection: close\r\nContent-Type: $type\r\n" +
                size + extra + "\r\n" + body).toByteArray())
        }

        override fun createSocket() = object : Socket() {
            private val output = ByteArrayOutputStream()
            override fun connect(endpoint: SocketAddress, timeout: Int) { outputs.add(output) }
            override fun getInputStream() = responses.removeFirst().inputStream()
            override fun getOutputStream() = output
            override fun setSoTimeout(timeout: Int) = Unit
            override fun getSoTimeout() = 0
        }
        override fun createSocket(h: String, p: Int) = error("unexpected socket")
        override fun createSocket(h: InetAddress, p: Int) = error("unexpected socket")
        override fun createSocket(h: String, p: Int, l: InetAddress, lp: Int) = error("unexpected socket")
        override fun createSocket(h: InetAddress, p: Int, l: InetAddress, lp: Int) = error("unexpected socket")
    }
}
