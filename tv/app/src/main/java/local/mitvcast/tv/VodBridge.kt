package local.mitvcast.tv

import java.io.IOException
import java.net.URLDecoder
import java.util.UUID
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import okhttp3.HttpUrl.Companion.toHttpUrl
import okio.ByteString.Companion.decodeBase64

/** The TV only asks for a catalogue after choosing a computer for a matching local source. */
internal class VodBridge {
    data class Offer(
        val deviceId: String, val name: String, val peer: String, val computer: String = "电脑 · $peer",
        val cinema: Boolean = false
    )
    data class Row(val title: String, val group: String, val id: String?, val url: String?)

    fun interface Channel {
        fun browse(source: String, requestId: String, id: String)
        fun cinema(source: String, requestId: String, query: String) { throw IOException() }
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

    private class Transfer(val channel: Channel) {
        val token = UUID.randomUUID().toString()
        val done = CountDownLatch(1)
        val parts = mutableListOf<String>()
        var received = 0
        var total = -1
        var success = false
    }

    private val providers = linkedMapOf<Channel, Provider>()
    private var computers = emptyMap<Pair<String, String>, String>()
    private var pending: Request? = null
    private val transfers = mutableMapOf<String, Transfer>()
    var onOffer: ((source: String) -> Unit)? = null
    var onChange: (() -> Unit)? = null

    // Library and catalogue sockets can arrive in either order. Only borrow the
    // library's display name while both the installation and LAN address match.
    fun updateLibraries(libraries: Collection<LibrarySource>) {
        val next = libraries.filter { it.supportsRequests }.associate {
            val platform = when (it.platform.lowercase()) {
                "mac", "macos" -> "Mac"
                "windows" -> "Windows"
                else -> "电脑"
            }
            (it.key to it.peer) to "$platform · ${it.device}"
        }
        synchronized(this) {
            if (next == computers) return
            computers = next
            if (providers.isEmpty()) return
        }
        onChange?.invoke()
    }

    @Synchronized fun offers(source: String): List<Offer> = providers.values.mapNotNull {
        val offer = it.offers[source] ?: return@mapNotNull null
        val label = computers[offer.deviceId.lowercase() to offer.peer]
        if (label == null) offer else offer.copy(computer = label)
    }

    // Called by the server on the main thread. Retire an old socket even when the new
    // list starts with a different subscription. Late replies must not revive it.
    fun announce(channel: Channel, source: String, offer: Offer): Channel? {
        require(offer.name.isNotBlank() && offer.name.length <= 160)
        val previous: Channel?
        val old: Offer?
        synchronized(this) {
            val provider = providers[channel] ?: Provider(offer.deviceId)
            require(provider.deviceId.equals(offer.deviceId, ignoreCase = true) && provider.count < 64)
            previous = providers.entries.firstOrNull {
                it.key !== channel && it.value.deviceId.equals(offer.deviceId, ignoreCase = true)
            }?.key
            if (previous != null) remove(previous)
            provider.count++
            old = provider.offers.put(source, offer)
            providers[channel] = provider
        }
        if (old == null || !old.cinema && offer.cinema) onOffer?.invoke(source)
        if (old != offer) onChange?.invoke()
        return previous
    }

    fun detach(channel: Channel? = null) {
        synchronized(this) {
            if (channel == null) {
                if (providers.isEmpty()) return
                providers.clear()
                finish(false)
                transfers.values.toList().forEach { complete(it, false) }
            } else if (!remove(channel)) return
        }
        onChange?.invoke()
    }

    private fun remove(channel: Channel): Boolean {
        if (providers.remove(channel) == null) return false
        if (pending?.channel === channel) finish(false)
        transfers.values.filter { it.channel === channel }.forEach { complete(it, false) }
        return true
    }

    /** Independent request IDs let posters and catalogue pages arrive in any order.
     * Decode on the waiting worker, outside the socket and main threads. */
    fun cinema(source: String, deviceId: String, query: String): ByteArray {
        if (Thread.currentThread().isInterrupted || query.toByteArray().size !in 1..2048) failed()
        val transfer = synchronized(this) {
            val channel = providers.entries.firstOrNull { (_, provider) ->
                provider.deviceId.equals(deviceId, true) && provider.offers[source]?.cinema == true
            }?.key ?: failed()
            if (transfers.size >= 7) failed()
            Transfer(channel).also { transfers[it.token] = it }
        }
        try {
            transfer.channel.cinema(source, transfer.token, query)
            if (!transfer.done.await(18, TimeUnit.SECONDS) || !transfer.success) failed()
            val encoded = transfer.parts.joinToString("")
            val bytes = encoded.decodeBase64() ?: failed()
            if (bytes.size !in 1..MAX_DATA || bytes.base64() != encoded) failed()
            return bytes.toByteArray()
        } catch (_: InterruptedException) {
            Thread.currentThread().interrupt()
            failed()
        } catch (_: Exception) {
            failed()
        } finally {
            synchronized(this) { transfers.remove(transfer.token) }
        }
    }

    @Synchronized fun cinemaPage(channel: Channel, requestId: String, offset: Int, total: Int, data: String): Boolean {
        val transfer = transfers[requestId.lowercase()] ?: return true
        if (channel !== transfer.channel) return true
        if (offset != transfer.received || total !in 0..MAX_ENCODED || total % 4 != 0 ||
            transfer.total >= 0 && transfer.total != total || data.length > 32_768 ||
            data.isEmpty() && total > 0 || offset + data.length > total || transfer.parts.size >= 1024) {
            complete(transfer, false)
            return false
        }
        transfer.total = total
        transfer.parts.add(data)
        transfer.received += data.length
        if (transfer.received == total) complete(transfer, total > 0)
        return true
    }

    private fun complete(transfer: Transfer, success: Boolean) {
        transfers.remove(transfer.token)
        transfer.success = success
        transfer.done.countDown()
    }

    // Only this worker waits. Sending enqueues a frame and releases the lock before
    // any reply, disconnection, replacement or UI cancellation needs to acquire it.
    fun read(source: String, deviceId: String, id: String): List<Row> {
        if (Thread.currentThread().isInterrupted || (id.isNotEmpty() && !ID.matches(id))) failed()
        val request = synchronized(this) {
            val channel = providers.entries.firstOrNull {
                it.value.offers[source]?.deviceId.equals(deviceId, ignoreCase = true)
            }?.key ?: failed()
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
        const val MAX_DATA = 2 * 1024 * 1024
        private const val MAX_ENCODED = ((MAX_DATA + 2) / 3) * 4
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
