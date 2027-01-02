package local.mitvcast.tv

import java.io.IOException
import java.io.InterruptedIOException
import java.net.InetAddress
import java.net.NetworkInterface
import java.net.Proxy
import java.net.SocketTimeoutException
import java.net.UnknownHostException
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit.SECONDS
import java.util.concurrent.TimeoutException
import javax.net.SocketFactory
import okhttp3.Dns
import okhttp3.HttpUrl
import okhttp3.HttpUrl.Companion.toHttpUrlOrNull
import okhttp3.Interceptor
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.Response
import okhttp3.ResponseBody

/** Separate from LAN playback. Catalogue requests and every Media3 request use the same policy. */
internal class OnlineHttp(
    private val dns: Dns = Dns.SYSTEM,
    sockets: SocketFactory = SocketFactory.getDefault()
) {
    private val resolver = Executors.newFixedThreadPool(2)
    @Volatile private var closed = false

    private inner class Routes(val catalog: Boolean) : Dns {
        override fun lookup(hostname: String): List<InetAddress> {
            // A call timeout alone cannot interrupt a stalled system resolver.
            val lookup = resolver.submit<List<InetAddress>> { dns.lookup(hostname) }
            val addresses = try {
                lookup.get(5, SECONDS)
            } catch (e: Exception) {
                lookup.cancel(true)
                if (e is TimeoutException) throw SocketTimeoutException("在线地址解析超时")
                if (e is InterruptedException) Thread.currentThread().interrupt()
                throw UnknownHostException("无法解析在线地址")
            }
            // Some resolvers accompany a valid IPv4 route with a Teredo answer.
            // For a direct HTTPS catalogue only, pin the checked IPv4 addresses
            // from this very lookup. Never pass a transition address to OkHttp.
            val candidates = if (catalog) addresses.filterNot { it.isTeredo() } else addresses
            if (candidates.any { !isPublic(it, connecting = true) }) throw UnknownHostException(PUBLIC_ONLY)
            val routes = if (candidates.size == addresses.size) candidates else candidates.filter { it.address.size == 4 }
            if (routes.isEmpty()) throw UnknownHostException(PUBLIC_ONLY)
            return routes
        }
    }

    val client: OkHttpClient = OkHttpClient.Builder()
        .proxy(Proxy.NO_PROXY)
        .socketFactory(sockets)
        .dns(Routes(catalog = false))
        .connectTimeout(8, SECONDS)
        .readTimeout(12, SECONDS)
        .followRedirects(false)
        .addInterceptor { chain ->
            try {
                follow(chain)
            } catch (_: InterruptedIOException) {
                throw SocketTimeoutException("连接在线资源超时")
            } catch (_: Exception) {
                // Upstream transport errors may include signed URLs or subscription tokens.
                throw IOException("无法连接在线资源，请检查地址或网络")
            }
        }
        .build()

    private val catalogClient by lazy { client.newBuilder().dns(Routes(catalog = true)).build() }

    fun validate(address: String): String = requireNotNull(publicUrl(address)) { PUBLIC_ONLY }.toString()

    fun fetch(address: String): String = document(address, catalog = false)

    fun fetchCatalog(address: String): String = document(address, catalog = true)

    private fun document(address: String, catalog: Boolean): String {
        val url = publicUrl(address) ?: throw SourceError(PUBLIC_ONLY)
        val primary = VodProvider.primaryFor(url)
        if (primary != null) {
            // Leave six seconds of the catalogue budget for the original host.
            try {
                return read(primary, PRIMARY_SECONDS, catalog = true) { it.string() }
            } catch (e: IOException) {
                if (e is SourceError || closed || Thread.currentThread().isInterrupted) throw e
                return read(url, DOCUMENT_SECONDS - PRIMARY_SECONDS, catalog = true) { it.string() }
            }
        }
        val operations = url.queryParameterNames.filter { it.equals("ac", true) }.flatMap(url::queryParameterValues)
        val strict = catalog && url.isHttps && url.port == 443 && url.encodedPath == "/api.php/provide/vod/" &&
            operations.singleOrNull() in listOf("list", "detail")
        return read(url, DOCUMENT_SECONDS, strict) { it.string() }
    }

    fun poster(address: String): ByteArray = read(requireNotNull(publicUrl(address)) { PUBLIC_ONLY }, 8) { it.bytes() }

    private fun <T> read(url: HttpUrl, timeout: Long, catalog: Boolean = false, consume: (ResponseBody) -> T): T {
        val transport = if (catalog) catalogClient else client
        val request = Request.Builder().url(url)
        if (catalog) request.tag(CATALOG)
        val call = transport.newCall(request.build())
        call.timeout().timeout(timeout, SECONDS) // No whole-call limit on long-running media streams.
        try {
            return call.execute().use { response ->
                if (!response.isSuccessful) throw SourceError("在线源返回 HTTP ${response.code}")
                val body = response.body ?: throw SourceError("在线源没有返回内容")
                // Enforce the limit after decompression, including unknown-length/chunked responses.
                if (body.contentLength() > MAX_BYTES || body.source().request(MAX_BYTES + 1)) {
                    throw SourceError("在线源内容超过 2 MiB")
                }
                consume(body)
            }
        } catch (e: SourceError) {
            throw e
        } catch (_: InterruptedIOException) {
            throw SocketTimeoutException("读取在线源超时")
        } catch (_: Exception) {
            throw IOException("无法读取在线源，请检查地址或网络")
        }
    }

    private fun follow(chain: Interceptor.Chain): Response {
        val input = chain.request()
        require(input.method == "GET" || input.method == "HEAD")
        // Keep only transport headers needed for seeking and byte-range segments.
        val request = Request.Builder().method(input.method, null)
        input.header("Range")?.takeIf(RANGE::matches)?.let { request.header("Range", it) }
        if (input.header("Accept-Encoding") == "identity") request.header("Accept-Encoding", "identity")

        var url = input.url
        repeat(MAX_REDIRECTS + 1) {
            // OkHttp bypasses Dns for literal IPs. Check each redirect before opening any socket.
            require(!closed && allowed(url, connecting = true))
            val response = chain.proceed(request.url(url).build())
            if (!response.isRedirect) return response
            val location = response.use { it.header("Location") }
            if (input.tag() === CATALOG) throw IOException()
            url = location?.let(url::resolve) ?: throw IOException()
        }
        throw IOException()
    }

    fun close() {
        closed = true
        client.dispatcher.cancelAll()
        resolver.shutdownNow()
        client.connectionPool.evictAll()
        client.dispatcher.executorService.shutdown()
    }

    // Only locally generated descriptions may be shown, never a server's reason phrase or URL.
    class SourceError(val description: String) : IOException(description)

    companion object {
        private val CATALOG = Any()
        private const val DOCUMENT_SECONDS = 15L
        private const val PRIMARY_SECONDS = 9L
        private const val MAX_REDIRECTS = 8
        private const val MAX_BYTES = 2L * 1024 * 1024
        private const val PUBLIC_ONLY = "仅支持不含账号和密码的公网 HTTP 或 HTTPS 地址"
        private val AUTHORITY = Regex("""^https?://[^/?#@]+(?:[/?#]|$)""", RegexOption.IGNORE_CASE)
        private val RANGE = Regex("""bytes=\d+-\d*""")
        private val LABEL = Regex("""[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?""")
        private val PRIVATE_SUFFIXES = listOf(
            ".localhost", ".local", ".localdomain", ".lan", ".home", ".internal", ".arpa", ".onion"
        )

        private fun InetAddress.isTeredo(): Boolean {
            val b = address
            return b.size == 16 && b[0].toInt() == 0x20 && b[1].toInt() == 1 &&
                b[2].toInt() == 0 && b[3].toInt() == 0
        }

        /** Syntax and literal-IP check only. DNS and redirects are checked on every connection. */
        fun publicUrl(address: String): HttpUrl? {
            val text = address.trim()
            if (!AUTHORITY.containsMatchIn(text) || text.any { it == '\\' || it.isISOControl() }) return null
            return text.toHttpUrlOrNull()?.takeIf { allowed(it, connecting = false) }
        }

        private fun allowed(url: HttpUrl, connecting: Boolean): Boolean {
            if (url.username.isNotEmpty() || url.password.isNotEmpty()) return false
            val host = url.host
            // HttpUrl already parsed and canonicalized IPv6, so this cannot trigger DNS.
            if (':' in host) return isPublic(InetAddress.getByName(host), connecting)
            if (host.all { it.isDigit() || it == '.' }) {
                val parts = host.split('.')
                if (parts.size != 4) return false
                val bytes = ByteArray(4)
                for ((i, part) in parts.withIndex()) {
                    val value = part.toIntOrNull() ?: return false
                    if (value !in 0..255 || value.toString() != part) return false
                    bytes[i] = value.toByte()
                }
                return isPublic(InetAddress.getByAddress(bytes), connecting)
            }
            val name = host.removeSuffix(".")
            return name.length <= 253 && '.' in name && name.substringAfterLast('.').firstOrNull() in 'a'..'z' &&
                name.split('.').all(LABEL::matches) && PRIVATE_SUFFIXES.none(name::endsWith)
        }

        private fun isPublic(address: InetAddress, connecting: Boolean): Boolean {
            val bytes = address.address
            val a = bytes[0].toInt() and 255
            val b = bytes[1].toInt() and 255
            val c = bytes[2].toInt() and 255
            val global = if (bytes.size == 4) {
                when (a) {
                    0, 10, 127 -> false
                    100 -> b !in 64..127
                    169 -> b != 254
                    172 -> b !in 16..31
                    192 -> b != 168 && !(b == 0 && (c == 0 || c == 2)) && !(b == 88 && c == 99)
                    198 -> b !in 18..19 && !(b == 51 && c == 100)
                    203 -> b != 0 || c != 113
                    else -> a < 224
                }
            } else {
                // Global unicast only. Exclude transition, special-purpose and documentation space.
                when ((a shl 8) or b) {
                    0x2001 -> c >= 2 && !(c == 0x0d && bytes[3] == 0xb8.toByte())
                    0x2002, 0x3ffe -> false
                    0x3fff -> c >= 0x10
                    else -> a in 0x20..0x3f
                }
            }
            return global && (!connecting || NetworkInterface.getByInetAddress(address) == null)
        }
    }
}
