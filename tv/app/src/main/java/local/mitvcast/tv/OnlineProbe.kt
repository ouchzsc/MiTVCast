package local.mitvcast.tv

import java.io.IOException
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit.NANOSECONDS
import java.util.concurrent.TimeUnit.SECONDS
import local.mitvcast.tv.ProbeResult.*
import okhttp3.Call
import okhttp3.Callback
import okhttp3.HttpUrl
import okhttp3.HttpUrl.Companion.toHttpUrl
import okhttp3.Request
import okhttp3.Response

internal enum class ProbeResult { AVAILABLE, UNAVAILABLE, UNKNOWN }

/** Worker-thread reachability check. A failed or inconclusive check must not hide a working source. */
internal class OnlineProbe(private val http: OnlineHttp) {
    fun check(entry: OnlineEntry): ProbeResult {
        if (entry.detail || Thread.currentThread().isInterrupted) return UNKNOWN
        return try {
            Attempt().inspect(http.validate(entry.url).toHttpUrl(), entry.hls)
        } catch (_: InterruptedException) {
            Thread.currentThread().interrupt()
            UNKNOWN
        } catch (_: IOException) {
            UNKNOWN
        } catch (_: IllegalArgumentException) {
            UNKNOWN
        }
    }

    private inner class Attempt {
        private val deadline = System.nanoTime() + SECONDS.toNanos(6)
        private var requests = 0
        // Inherit OnlineHttp's actual DNS and per-hop checks. Count redirects and retries too.
        private val client = http.client.newBuilder()
            .retryOnConnectionFailure(false)
            .addNetworkInterceptor { chain ->
                val request = chain.request()
                if (++requests > 8) throw IOException()
                val response = chain.proceed(request)
                // Never follow GET to an address whose headers we have not checked.
                if (request.method == "GET" && response.isRedirect) {
                    chain.call().cancel()
                    response.close()
                    throw IOException()
                }
                response
            }.build()

        private val visited = mutableSetOf<HttpUrl>()

        // At most one master, its first variant, and a single segment HEAD. A negative
        // sample is conclusive only if it is required by every available rendition.
        fun inspect(url: HttpUrl, hls: Boolean, variant: Boolean = false): ProbeResult {
            if (url in visited) return UNKNOWN
            val head = request(url)
            head.failure?.let { return it }
            if (!hls && !url.isHls() && !head.url.isHls() && head.type !in HLS) return head.media()
            if (head.type !in TEXT || head.length > MAX_TEXT || !visited.add(head.url) ||
                head.url.extension() in MEDIA) return UNKNOWN
            visited.add(url)

            val manifest = request(head.url, readText = true)
            manifest.failure?.let { return it }
            val text = manifest.text ?: return UNKNOWN
            // Some hosts label valid playlists as HTML. For a known HLS address verify
            // a small text response before treating it as an error page.
            if (HTML_PAGE.containsMatchIn(text)) return UNAVAILABLE
            val target = selectTarget(text, manifest.url) ?: return UNKNOWN
            val result = if (target.variant) {
                if (variant) return UNKNOWN
                inspect(target.url, hls = true, variant = true)
            } else {
                request(target.url).media()
            }
            return if (result == UNAVAILABLE && target.inconclusive) UNKNOWN else result
        }

        // A blocking platform DNS lookup can outlive OkHttp's call timeout. Bound the worker's
        // wait as well, and cancel only this probe's call when its owner interrupts the worker.
        private fun request(url: HttpUrl, readText: Boolean = false): Reply {
            if (Thread.currentThread().isInterrupted || deadline - System.nanoTime() <= 0) throw IOException()
            val request = Request.Builder().url(http.validate(url.toString()))
                .header("Accept-Encoding", "identity")
            if (readText) request.header("Range", "bytes=0-${MAX_TEXT - 1}") else request.head()
            val call = client.newCall(request.build())
            val done = CountDownLatch(1)
            var reply: Reply? = null
            call.timeout().timeout(maxOf(1L, deadline - System.nanoTime()), NANOSECONDS)
            call.enqueue(object : Callback {
                override fun onFailure(call: Call, e: IOException) = done.countDown()
                override fun onResponse(call: Call, response: Response) {
                    try {
                        response.use { reply = receive(call, it, readText) }
                    } catch (_: Exception) {
                        reply = null
                    } finally {
                        done.countDown()
                    }
                }
            })
            try {
                if (!done.await(deadline - System.nanoTime(), NANOSECONDS)) throw IOException()
                return reply ?: throw IOException()
            } finally {
                if (done.count != 0L) call.cancel()
            }
        }
    }

    private data class Reply(
        val url: HttpUrl, val type: String, val length: Long,
        val failure: ProbeResult?, val text: String?
    ) {
        fun media(): ProbeResult {
            failure?.let { return it }
            return when {
                type in HTML -> UNAVAILABLE
                type in MEDIA_TYPES -> AVAILABLE
                (type.isEmpty() || type == "application/octet-stream") && url.extension() in MEDIA -> AVAILABLE
                else -> UNKNOWN
            }
        }
    }

    private fun receive(call: Call, response: Response, readText: Boolean): Reply {
        val type = response.header("Content-Type").orEmpty().substringBefore(';').trim().lowercase()
        val length = response.header("Content-Length")?.toLongOrNull() ?: -1L
        val failure = when {
            response.code == 404 || response.code == 410 -> UNAVAILABLE
            readText && (response.code == 401 || response.code == 403) -> UNAVAILABLE
            response.code != 200 && response.code != 206 -> UNKNOWN
            else -> null
        }
        var text: String? = null
        if (readText) {
            val body = response.body
            val identity = response.header("Content-Encoding", "identity").equals("identity", true)
            val complete = response.code != 206 || response.header("Content-Range") == "bytes 0-${length - 1}/$length"
            // Cancel rather than draining unexpected binary or oversized bodies on close.
            if (failure != null || type !in TEXT || !identity || !complete || length > MAX_TEXT ||
                body == null || body.source().request(MAX_TEXT + 1)) {
                call.cancel()
            } else {
                text = body.source().readUtf8().trimStart { it.isWhitespace() || it == '\uFEFF' }
            }
        }
        return Reply(response.request.url, type, length, failure, text)
    }

    private data class Target(val url: HttpUrl, val variant: Boolean, val inconclusive: Boolean)

    private fun selectTarget(text: String, base: HttpUrl): Target? {
        if ('\uFFFD' in text || '\u0000' in text) return null
        val lines = text.lineSequence().map { it.trim() }.iterator()
        if (!lines.hasNext() || lines.next() != "#EXTM3U") return null
        var master: Boolean? = null
        var pending = false
        var gap = false
        var ended = false
        var first: String? = null
        var latest: String? = null
        var alternate = false
        for (line in lines) {
            when {
                line.isBlank() -> continue
                line == "#EXT-X-ENDLIST" -> {
                    if (pending || master != false) return null
                    ended = true
                }
                line == "#EXT-X-GAP" -> gap = true
                line.startsWith("#EXT-X-STREAM-INF:") -> {
                    if (pending || master == false || gap || ended) return null
                    master = true
                    pending = true
                }
                line.startsWith("#EXTINF:") -> {
                    if (pending || master == true || ended) return null
                    val duration = line.substringAfter(':').substringBefore(',').toDoubleOrNull() ?: return null
                    if (!duration.isFinite() || duration <= 0) return null
                    master = false
                    pending = true
                }
                line.startsWith('#') -> continue
                else -> {
                    if (!pending || line.length > 4096 || line.any { it.isISOControl() || it in "\\|{}" }) return null
                    if (!gap) {
                        if (first == null) first = line else if (line != first) alternate = true
                        latest = line
                    }
                    gap = false
                    pending = false
                }
            }
        }
        if (pending || first == null) return null
        // The oldest segment in a rolling window may have expired. Even the newest
        // complete segment may still be propagating, so a single miss cannot retire a live feed.
        val variant = master == true
        val selected = if (variant || ended) first else latest ?: return null
        val url = base.resolve(selected)?.newBuilder()?.fragment(null)?.build() ?: return null
        return Target(url, variant, if (variant) alternate else !ended)
    }

    private companion object {
        fun HttpUrl.extension() = pathSegments.last().substringAfterLast('.', "").lowercase()
        fun HttpUrl.isHls() = extension() == "m3u8"
        const val MAX_TEXT = 64L * 1024
        val HLS = setOf("application/vnd.apple.mpegurl", "application/x-mpegurl", "application/mpegurl", "audio/mpegurl", "audio/x-mpegurl")
        val HTML = setOf("text/html", "application/xhtml+xml")
        val HTML_PAGE = Regex("""^(?:<html|<!doctype\s+html)(?:[\s>/]|$)""", RegexOption.IGNORE_CASE)
        val TEXT = HLS + HTML + "text/plain"
        val MEDIA_TYPES = setOf(
            "video/mp4", "application/mp4", "video/x-m4v", "video/quicktime", "video/x-matroska",
            "video/x-flv", "video/webm", "video/mp2t", "video/iso.segment", "video/mpeg",
            "audio/mp4", "audio/x-m4a", "audio/mpeg", "audio/aac", "audio/aacp", "audio/webm"
        )
        val MEDIA = setOf("mp4", "m4v", "mkv", "webm", "mov", "ts", "m4s", "mp3", "aac", "m4a", "flv")
    }
}
