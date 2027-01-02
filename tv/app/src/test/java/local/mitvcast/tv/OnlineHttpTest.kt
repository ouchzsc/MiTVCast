package local.mitvcast.tv

import java.io.ByteArrayOutputStream
import java.io.IOException
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.Proxy
import java.net.Socket
import java.net.SocketAddress
import java.net.SocketTimeoutException
import java.util.ArrayDeque
import java.util.zip.GZIPOutputStream
import javax.net.SocketFactory
import okhttp3.Dns
import okhttp3.HttpUrl.Companion.toHttpUrl
import okhttp3.Request
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test

class OnlineHttpTest {
    private val publicIp = InetAddress.getByAddress(byteArrayOf(8, 8, 8, 8))
    private val localIp = InetAddress.getByAddress(byteArrayOf(10, 0, 0, 8))
    private val resolutions = mutableListOf<String>()
    private var resolve: (String) -> List<InetAddress> = { listOf(publicIp) }
    private val sockets = MemorySockets()
    private val http = OnlineHttp(object : Dns {
        override fun lookup(hostname: String): List<InetAddress> {
            resolutions.add(hostname)
            return resolve(hostname)
        }
    }, sockets)
    private val address = "http://media.example.com/playlist?token=secret"

    @After fun close() = http.close()

    @Test fun validatesLocallyAndKeepsSignedQueries() {
        assertEquals(address, http.validate("  HTTP://Media.Example.Com:80/playlist?token=secret  "))
        assertEquals("https://8.8.8.8/a%20b?x=a%2Bb", http.validate("https://8.8.8.8/a b?x=a%2Bb"))
        assertEquals("https://[2606:4700::1111]/", http.validate("https://[2606:4700::1111]"))
        assertTrue(resolutions.isEmpty())
        assertTrue(sockets.routes.isEmpty())
    }

    @Test fun rejectsCredentialsOtherProtocolsAndMalformedAuthoritiesWithoutEchoingTheAddress() {
        for (url in listOf(
            "file:///a", "content://a.b", "javascript:alert(1)", "ftp://a.b", "//a.b",
            "http:/example.com", "https:///example.com", "http://example.com\\bad",
            "http://user:secret@example.com/", "http://secret@example.com/", "https://@example.com",
            "http://example.com/a\r\nCookie: secret", "http://example.com:65536"
        )) {
            val failure = assertThrows(url, IllegalArgumentException::class.java) { http.validate(url) }
            assertFalse(failure.message!!.contains("secret"))
        }
        assertTrue(resolutions.isEmpty())
    }

    @Test fun rejectsNonPublicAndAmbiguousLiteralAddresses() {
        for (host in listOf(
            "localhost", "a.localhost.", "TV.local", "box.lan", "tv", "home.arpa", "pc.home.arpa",
            "0.0.0.0", "127.0.0.1", "127.1", "2130706433", "0177.0.0.1", "0x7f000001",
            "10.0.0.1", "172.31.0.1", "192.168.1.2", "169.254.169.254", "100.100.100.200",
            "192.0.2.1", "198.18.0.1", "198.51.100.2", "203.0.113.10", "224.0.0.1", "255.255.255.255",
            "[::]", "[::1]", "[::ffff:127.0.0.1]", "[fe80::1]", "[fd00::abc]", "[ff02::1]",
            "[64:ff9b::a00:1]", "[2001:db8::1]", "[2002:7f00:1::]", "[3fff::1]"
        )) {
            assertThrows(host, IllegalArgumentException::class.java) { http.validate("http://$host/path") }
        }
        assertTrue(resolutions.isEmpty())
    }

    @Test fun rejectsUnsafeMediaSubrequestsBeforeConnectingEvenWhenTheySkipValidate() {
        for (url in listOf("http://127.0.0.1/a.ts", "https://[::1]/b.key", "https://test:secret@a.b/c")) {
            assertThrows(IOException::class.java) {
                http.client.newCall(Request.Builder().url(url).build()).execute().close()
            }
        }
        assertTrue(resolutions.isEmpty())
        assertTrue(sockets.routes.isEmpty())
        assertEquals(Proxy.NO_PROXY, http.client.proxy)
    }

    @Test fun rejectsMixedDnsAndRechecksActualRoutesAfterResolutionChanges() {
        resolve = { listOf(publicIp, localIp) }
        assertThrows(IOException::class.java) { http.fetch(address) }
        assertTrue(sockets.routes.isEmpty())
        resolve = { if (resolutions.size == 2) listOf(publicIp) else listOf(localIp) }
        sockets.redirect("/next")
        val failure = assertThrows(IOException::class.java) { http.fetch(address) }
        assertFalse(failure.message!!.contains("secret"))
        assertNull(failure.cause)
        assertEquals(listOf(publicIp), sockets.routes)
        assertEquals(3, resolutions.size)
    }

    @Test fun teredoCompanionIsNeverUsedAndOnlyDirectHttpsCatalogueCanPinThePublicV4() {
        val teredo = InetAddress.getByName("2001::1234")
        val site = "https://source.example/api.php/provide/vod/?ac=detail&pg=1"
        resolve = { listOf(teredo, publicIp) }
        assertThrows(IOException::class.java) { http.fetch(site) }
        assertThrows(IOException::class.java) { http.poster(site) }
        for (bad in listOf(site.replace("https:", "http:"), site.replace("example/", "example:8443/"),
            site.replace("vod/", "vod/other"), site.replace("detail", "other"), "$site&AC=list")) {
            assertThrows(IOException::class.java) { http.fetchCatalog(bad) }
        }
        for (answers in listOf(listOf(teredo), listOf(teredo, localIp, publicIp),
            listOf(teredo, InetAddress.getByName("2606:4700::1111")))) {
            resolve = { answers }
            assertThrows(IOException::class.java) { http.fetchCatalog(site) }
        }
        assertTrue(sockets.routes.isEmpty())
        resolve = { listOf(teredo, publicIp) }
        // Stop at connect: this checks the actual socket address without opening a TLS session.
        sockets.failure = IOException()
        assertThrows(IOException::class.java) { http.fetchCatalog(site) }
        assertEquals(listOf(publicIp), sockets.attempts)
    }

    @Test fun publicVodAliasesPreserveFiltersAndSourceLabels() {
        for ((old, primary, label) in listOf(
            Triple("cj.lziapi.com", "lzzyapi.com", "量子影视"),
            Triple("app.bfzyapi.com", "apibfzy.com", "暴风影视")
        )) {
            for (query in listOf("ac=list&pg=1", "ac=detail&ids=a-123",
                "ac=detail&pg=2&t=8&year=2025&area=大陆&wd=电影%26A%2BB")) {
                val url = "https://$old/api.php/provide/vod/?$query".toHttpUrl()
                val target = url.newBuilder().host(primary).build()
                assertEquals(target, VodProvider.primaryFor(url))
                assertNull(VodProvider.primaryFor(target))
                assertEquals(label, VodCatalog.label(url.toString()))
                assertEquals(label, VodCatalog.label(target.toString()))
            }
        }
    }

    @Test fun signedAmbiguousAndUnrelatedUrlsNeverChangeHosts() {
        val site = "https://cj.lziapi.com/api.php/provide/vod/?ac=list&pg=1"
        for (other in listOf(
            "$site&token=abc", "$site&pg=2", "$site&AC=detail", "$site#private", "$site;key=abc",
            "$site&ids=1,2", "$site&wd=", "$site&t=1%26key%3Dabc", site.replace("list", "other"),
            site.replace("https:", "http:"), site.replace("com/", "com:8443/"),
            site.replace("com/", "com.other.example/"), site.replace("vod/", "vod/poster"),
            site.replace("cj.", "user:pass@cj.")
        )) assertNull(other, VodProvider.primaryFor(other.toHttpUrl()))
        resolve = { listOf(localIp) }
        assertThrows(IOException::class.java) { http.fetchCatalog("$site&token=abc") }
        assertThrows(IOException::class.java) { http.poster(site) }
        assertEquals(listOf("cj.lziapi.com", "cj.lziapi.com"), resolutions)
    }

    @Test fun bothVodRoutesCheckDnsBeforeConnecting() {
        val site = "https://app.bfzyapi.com/api.php/provide/vod/?ac=list&pg=1"
        resolve = { listOf(publicIp, localIp) }
        assertThrows(IOException::class.java) { http.fetchCatalog(site) }
        assertThrows(IOException::class.java) { http.fetch(site) }
        assertEquals(listOf("apibfzy.com", "app.bfzyapi.com", "apibfzy.com", "app.bfzyapi.com"), resolutions)
        assertTrue(sockets.attempts.isEmpty())
    }

    @Test fun posterUsesTheSameRedirectAndDecompressedByteLimits() {
        sockets.redirect("http://10.0.0.1/unsafe.jpg")
        assertThrows(IOException::class.java) { http.poster(address) }
        sockets.reply("Content-Length: 2097153")
        assertThrows(IOException::class.java) { http.poster(address) }
        sockets.ok(byteArrayOf(1, 2, 3))
        assertTrue(byteArrayOf(1, 2, 3).contentEquals(http.poster(address)))
    }

    @Test fun blocksRedirectsToPrivateLiteralsNamesCredentialsAndOtherSchemes() {
        resolve = { if (it == "other.example.com") listOf(localIp) else listOf(publicIp) }
        for (url in listOf(
            "http://192.168.1.10", "//[::1]/", "http://other.example.com", "file:///tmp/file",
            "http://secret@media.example.com"
        )) {
            sockets.redirect(url)
            val before = sockets.routes.size
            assertThrows(url, IOException::class.java) { http.fetch(address) }
            assertEquals(before + 1, sockets.routes.size)
        }
    }

    @Test fun followsPublicRedirectsAndKeepsOnlyPlaybackHeaders() {
        sockets.redirect("/relative")
        sockets.redirect("//cdn.example.com/v.ts")
        sockets.ok("segment".toByteArray())
        val request = Request.Builder().url(address)
            .header("Range", "bytes=4-10").header("Accept-Encoding", "identity")
            .header("User-Agent", "secret-agent").header("Authorization", "secret-auth")
            .header("Cookie", "secret-cookie").header("X-Custom", "secret-other")
            .build()
        http.client.newCall(request).execute().use {
            assertEquals("http://cdn.example.com/v.ts", it.request.url.toString())
            assertEquals("segment", it.body!!.string())
        }
        assertEquals(listOf("media.example.com", "media.example.com", "cdn.example.com"), resolutions)
        for (output in sockets.requests) {
            val headers = output.toString("UTF-8").substringAfter("\r\n")
            assertTrue(headers.contains("Range: bytes=4-10"))
            assertTrue(headers.contains("Accept-Encoding: identity"))
            assertFalse(headers.contains("secret"))
        }
    }

    @Test fun limitsDecodedSizeEvenWithoutContentLengthAndPreservesUnicode() {
        val limit = 2 * 1024 * 1024
        sockets.ok("中文频道".toByteArray())
        assertEquals("中文频道", http.fetch(address))
        sockets.ok(ByteArray(limit) { 65 })
        assertEquals(limit, http.fetch(address).length)
        sockets.reply("Content-Length: ${limit + 1}")
        val oversized = assertThrows(IOException::class.java) { http.fetch(address) }
        assertTrue(oversized.message!!.contains("2 MiB"))
        val gzip = ByteArrayOutputStream()
        GZIPOutputStream(gzip).use { it.write(ByteArray(limit + 1)) }
        sockets.reply("Content-Encoding: gzip", gzip.toByteArray())
        assertEquals(oversized.message, assertThrows(IOException::class.java) { http.fetch(address) }.message)
    }

    @Test fun reportsOnlyStatusForHttpErrorsAndHidesResolverErrors() {
        sockets.reply("Content-Length: 0", status = "403 secret")
        val status = assertThrows(IOException::class.java) { http.fetch(address) }
        assertTrue(status.message!!.contains("403"))
        assertFalse(status.message!!.contains("secret"))
        resolve = { throw IOException(address) }
        val error = assertThrows(IOException::class.java) { http.fetch(address) }
        assertFalse(error.message!!.contains("secret"))
        assertNull(error.cause)
    }

    @Test fun catalogReceivesSanitizedStatusAndTimeoutThroughHttpClient() {
        val catalog = OnlineCatalog(http::fetch)
        sockets.reply("Content-Length: 0", status = "403 secret")
        val denied = assertThrows(OnlineCatalog.Invalid::class.java) { catalog.load(address, false) }
        assertEquals("在线源返回 HTTP 403", denied.description)
        sockets.failure = SocketTimeoutException(address)
        val timeout = assertThrows(OnlineCatalog.Invalid::class.java) { catalog.load(address, false) }
        assertTrue(timeout.description.contains("超时"))
        assertFalse(timeout.description.contains("secret"))
        assertNull(timeout.cause)
    }

    @Test fun stopsRedirectLoopsAndRefusesNewRequestsAfterClose() {
        repeat(10) { sockets.redirect("/loop") }
        assertThrows(IOException::class.java) { http.fetch(address) }
        assertTrue(sockets.routes.size in 1..9)
        val count = sockets.routes.size
        http.close()
        assertThrows(IOException::class.java) { http.fetch(address) }
        assertEquals(count, sockets.routes.size)
    }

    /** Exercise OkHttp's real routing and response processing with no network or local server. */
    private class MemorySockets : SocketFactory() {
        var failure: IOException? = null
        val routes = mutableListOf<InetAddress>()
        val attempts = mutableListOf<InetAddress>()
        val requests = mutableListOf<ByteArrayOutputStream>()
        private val replies = ArrayDeque<ByteArray>()

        fun ok(body: ByteArray) = reply("Content-Length: ${body.size}", body)
        fun redirect(url: String) = reply("Location: $url\r\nSet-Cookie: secret=1", status = "302 Found")
        fun reply(headers: String, body: ByteArray = byteArrayOf(), status: String = "200 OK") {
            replies.add("HTTP/1.1 $status\r\nConnection: close\r\n$headers\r\n\r\n".toByteArray() + body)
        }

        override fun createSocket() = object : Socket() {
            private val output = ByteArrayOutputStream()
            override fun connect(endpoint: SocketAddress, timeout: Int) {
                attempts.add((endpoint as InetSocketAddress).address)
                failure?.let { throw it }
                routes.add(endpoint.address)
                requests.add(output)
            }
            override fun getInputStream() = replies.removeFirst().inputStream()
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
