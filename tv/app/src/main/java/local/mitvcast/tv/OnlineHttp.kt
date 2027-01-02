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

/** Separate from LAN playback. Catalogue requests and every Media3 request use the same policy. */
internal class OnlineHttp(
    dns: Dns = Dns.SYSTEM,
    sockets: SocketFactory = SocketFactory.getDefault()
) {
    private val resolver = Executors.newFixedThreadPool(2)
    @Volatile private var closed = false

    val client: OkHttpClient = OkHttpClient.Builder()
        .proxy(Proxy.NO_PROXY)
        .socketFactory(sockets)
        .dns(object : Dns {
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
                // Check the actual routes OkHttp will connect to, without a second DNS lookup.
                if (addresses.isEmpty() || addresses.any { !isPublic(it, connecting = true) }) {
                    throw UnknownHostException(PUBLIC_ONLY)
                }
                return addresses
            }
        })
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

    fun validate(address: String): String {
        val text = address.trim()
        val url = text.toHttpUrlOrNull()
        require(url != null && AUTHORITY.containsMatchIn(text) &&
            text.none { it == '\\' || it.isISOControl() } && allowed(url, connecting = false)) {
            PUBLIC_ONLY
        }
        return url.toString()
    }

    fun fetch(address: String): String {
        val call = client.newCall(Request.Builder().url(validate(address)).build())
        call.timeout().timeout(15, SECONDS) // No whole-call limit on long-running media streams.
        try {
            return call.execute().use { response ->
                if (!response.isSuccessful) throw SourceError("在线源返回 HTTP ${response.code}")
                val body = response.body ?: throw SourceError("在线源没有返回内容")
                // Enforce the limit after decompression, including unknown-length/chunked responses.
                if (body.contentLength() > MAX_BYTES || body.source().request(MAX_BYTES + 1)) {
                    throw SourceError("在线源内容超过 2 MiB")
                }
                body.string()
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

    private companion object {
        const val MAX_REDIRECTS = 8
        const val MAX_BYTES = 2L * 1024 * 1024
        const val PUBLIC_ONLY = "仅支持不含账号和密码的公网 HTTP 或 HTTPS 地址"
        val AUTHORITY = Regex("""^https?://[^/?#@]+(?:[/?#]|$)""", RegexOption.IGNORE_CASE)
        val RANGE = Regex("""bytes=\d+-\d*""")
        val LABEL = Regex("""[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?""")
        val PRIVATE_SUFFIXES = listOf(
            ".localhost", ".local", ".localdomain", ".lan", ".home", ".internal", ".arpa", ".onion"
        )

        fun allowed(url: HttpUrl, connecting: Boolean): Boolean {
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

        fun isPublic(address: InetAddress, connecting: Boolean): Boolean {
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
