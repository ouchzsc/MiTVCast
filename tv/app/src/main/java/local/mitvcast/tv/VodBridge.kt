package local.mitvcast.tv

import java.io.IOException
import java.net.URLDecoder
import java.util.UUID
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import okhttp3.HttpUrl.Companion.toHttpUrl

/** The TV only asks for a catalogue after choosing a computer for a matching local source. */
internal class VodBridge {
    data class Offer(val deviceId: String, val name: String, val peer: String)
    data class Row(val title: String, val group: String, val id: String?, val url: String?)

    fun interface Channel {
        fun browse(source: String, requestId: String, id: String)
    }

    private class Provider(val deviceId: String) {
        val offers = mutableMapOf<String, Offer>()
        var count = 0
    }

    private class Request(val channel: Channel) {
        val token = UUID.randomUUID().toString()
        val done = CountDownLatch(1)
        val rows = mutableListOf<Row>()
        var total = -1
        var bytes = 0
        var success = false
    }

    private val providers = linkedMapOf<Channel, Provider>()
    private var pending: Request? = null
    var onOffer: ((source: String) -> Unit)? = null

    @Synchronized fun offer(source: String, preferredId: String? = null): Offer? {
        val offers = providers.values.mapNotNull { it.offers[source] }
        return offers.firstOrNull { it.deviceId == preferredId } ?: offers.firstOrNull()
    }

    // Called by the server on the main thread. Retire an old socket even when the new
    // list starts with a different subscription. Late replies must not revive it.
    fun announce(channel: Channel, source: String, offer: Offer): Channel? {
        require(offer.name.isNotBlank() && offer.name.length <= 160)
        val previous: Channel?
        val added: Boolean
        synchronized(this) {
            val provider = providers[channel] ?: Provider(offer.deviceId)
            require(provider.deviceId == offer.deviceId && provider.count < 64)
            previous = providers.entries.firstOrNull {
                it.key !== channel && it.value.deviceId.equals(offer.deviceId, ignoreCase = true)
            }?.key
            if (previous != null) detach(previous)
            provider.count++
            added = provider.offers.put(source, offer) == null
            providers[channel] = provider
        }
        if (added) onOffer?.invoke(source)
        return previous
    }

    @Synchronized fun detach(channel: Channel? = null) {
        if (channel == null) providers.clear() else providers.remove(channel)
        if (channel == null || pending?.channel === channel) finish(false)
    }

    // Only this worker waits. Sending enqueues a frame and releases the lock before
    // any reply, disconnection, replacement or UI cancellation needs to acquire it.
    fun read(source: String, deviceId: String, id: String): List<Row> {
        if (Thread.currentThread().isInterrupted || (id.isNotEmpty() && !ID.matches(id))) failed()
        val request = synchronized(this) {
            val channel = providers.entries.firstOrNull { it.value.offers[source]?.deviceId == deviceId }
                ?.key ?: failed()
            finish(false)
            val next = Request(channel)
            pending = next
            try {
                channel.browse(source, next.token, id)
            } catch (_: Exception) {
                finish(false)
                failed()
            }
            next
        }
        try {
            if (request.done.await(18, TimeUnit.SECONDS) && request.success) return request.rows
        } catch (_: InterruptedException) {
            Thread.currentThread().interrupt()
        } finally {
            synchronized(this) { if (pending === request) pending = null }
        }
        failed()
    }

    @Synchronized fun page(
        channel: Channel, requestId: String, offset: Int, total: Int, rows: List<Row>, bytes: Int
    ): Boolean {
        val current = pending ?: return true
        if (current.channel !== channel || !current.token.equals(requestId, ignoreCase = true)) return true
        if (offset != current.rows.size || total !in 0..500 || offset + rows.size > total ||
            (current.total >= 0 && current.total != total) || rows.size > 8 ||
            (rows.isEmpty() && total != 0) || bytes !in 1..(2 * 1024 * 1024 - current.bytes)) {
            finish(false)
            return false
        }
        current.total = total
        current.bytes += bytes
        current.rows.addAll(rows)
        if (current.rows.size == total) finish(total > 0)
        return true
    }

    private fun finish(success: Boolean) {
        val request = pending ?: return
        pending = null
        request.success = success
        request.done.countDown()
    }

    private fun failed(): Nothing = throw IOException("无法从电脑读取订阅，请重试。")

    companion object {
        private val ID = Regex("[a-fA-F0-9]{8}(?:-[a-fA-F0-9]{4}){3}-[a-fA-F0-9]{12}")
        private val CREDENTIALS = setOf(
            "username", "user", "password", "passwd", "pass", "pwd", "access_token", "api_key", "apikey", "authorization"
        )

        fun mediaUrl(raw: String, validateOnline: (String) -> String): String {
            require(raw.length <= 4096 && raw.none { it.isWhitespace() || it == '#' })
            val url = validateOnline(raw).toHttpUrl()
            require(url.isHttps && url.toString().length <= 4096 &&
                (url.encodedPath.endsWith(".mp4", true) || url.encodedPath.endsWith(".m3u8", true)))
            require(url.encodedQuery.orEmpty().splitToSequence('&', ';').none {
                URLDecoder.decode(it.substringBefore('='), "UTF-8").lowercase() in CREDENTIALS
            })
            return url.toString()
        }
    }
}
