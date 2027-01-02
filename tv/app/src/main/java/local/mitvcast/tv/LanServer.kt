package local.mitvcast.tv

import android.content.Context
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import android.net.nsd.NsdManager
import android.net.nsd.NsdServiceInfo
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.util.JsonReader
import android.util.JsonToken
import org.java_websocket.WebSocket
import org.java_websocket.drafts.Draft
import org.java_websocket.drafts.Draft_6455
import org.java_websocket.exceptions.InvalidDataException
import org.java_websocket.exceptions.WebsocketNotConnectedException
import org.java_websocket.handshake.ClientHandshake
import org.java_websocket.handshake.ServerHandshakeBuilder
import org.java_websocket.server.WebSocketServer
import org.json.JSONArray
import org.json.JSONObject
import java.io.StringReader
import java.net.Inet4Address
import java.net.InetSocketAddress
import java.net.URI
import java.nio.ByteBuffer
import java.util.UUID
import java.util.concurrent.Executors

/** Foreground only. Lifecycle calls and player callbacks run on the main thread. */
internal class LanServer(
    context: Context,
    private val onCommand: (JSONObject) -> Unit,
    private val onEndpoint: (String) -> Unit,
    private val resumeSeconds: (String) -> Int,
    private val acceptSelection: (String, String) -> Boolean,
    private val validateOnline: (String) -> String,
    private val vod: VodBridge,
    private val onLibrary: (LibrarySource, JSONObject) -> Unit
) {
    private companion object {
        const val PORT = 18765
        const val MAX_BYTES = 64 * 1024
        const val PAGE_SIZE = 32
        const val UUID_PATTERN = "[a-fA-F0-9]{8}(?:-[a-fA-F0-9]{4}){3}-[a-fA-F0-9]{12}"
        val ID = Regex(UUID_PATTERN)
        val MEDIA_ID = Regex("[0-9a-f]{64}")
        val NAME = "MiTVCast TV · " + Build.MODEL.replace('.', '-').take(16)
        val VIDEO_PATH = Regex(
            "/$UUID_PATTERN/" +
                "video[.](?:mp4|m4v|mov|mkv|webm|avi|mpeg|mpg|vob|ts|mts|m2ts|wmv|flv|3gp|ogv|rmvb|bin)"
        )
        // A prior Activity may still be releasing the port when its replacement starts.
        val lifecycle = Executors.newSingleThreadExecutor()
    }

    private val connectivity = context.applicationContext.getSystemService(ConnectivityManager::class.java)
    private val nsd = context.applicationContext.getSystemService(NsdManager::class.java)
    // Identifies this installation across DHCP changes. This value is public, not a credential.
    private val receiverID = context.getSharedPreferences("receiver", Context.MODE_PRIVATE).let { prefs ->
        prefs.getString("receiverID", null) ?: UUID.randomUUID().toString().also {
            prefs.edit().putString("receiverID", it).apply()
        }
    }
    private val main = Handler(Looper.getMainLooper())
    private var registration: NsdManager.RegistrationListener? = null
    @Volatile private var server: PlayerSocket? = null
    private val libraries = mutableMapOf<WebSocket, LibrarySource>()
    private var started = false
    // The TV can keep playing after disconnects. Never assign the controller
    // to a new socket, even when it connects from the same IP.
    private val online = OnlineCast<WebSocket> { client, update ->
        val frame = JSONObject().put("op", "onlineState").put("id", update.id)
            .put("state", update.state).put("elapsed", update.elapsed)
            .put("duration", update.duration).put("error", update.error)
        try {
            client.send(frame.toString())
        } catch (_: WebsocketNotConnectedException) {
            // onClose detaches the controller. Playback belongs to the TV.
        }
    }

    private data class Lan(val address: Inet4Address, val prefix: Int) {
        fun accepts(peer: Inet4Address): Boolean {
            if (!peer.isSiteLocalAddress || peer == address) return false
            val diff = ByteBuffer.wrap(peer.address).int xor ByteBuffer.wrap(address.address).int
            return (diff ushr (32 - prefix)) == 0
        }
    }

    private fun currentLan(): Lan? {
        val cm = connectivity ?: return null
        val network = cm.activeNetwork ?: return null
        val caps = cm.getNetworkCapabilities(network) ?: return null
        if (!caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) &&
            !caps.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET)) return null
        val links = cm.getLinkProperties(network)?.linkAddresses ?: return null
        for (link in links) {
            val ip = link.address as? Inet4Address ?: continue
            if (ip.isSiteLocalAddress && link.prefixLength in 1..32) {
                return Lan(ip, link.prefixLength)
            }
        }
        return null
    }

    // Recheck while visible to recover after Wi-Fi changes or a temporary bind failure.
    private val refresh = object : Runnable {
        override fun run() {
            if (!started) return
            val lan = runCatching { currentLan() }.getOrNull()
            if (server?.lan != lan) {
                release()
                if (lan != null) {
                    val next = PlayerSocket(lan)
                    server = next
                    lifecycle.execute { if (server === next) next.start() }
                }
            } else if (server?.listening == true && registration == null) {
                advertise()
            }
            main.postDelayed(this, 5000)
        }
    }

    fun start() {
        if (started) return
        started = true
        onEndpoint("")
        refresh.run()
    }

    fun stop() {
        started = false
        main.removeCallbacks(refresh)
        release()
    }

    private fun release() {
        val old = server ?: return
        server = null
        online.detach()
        vod.detach()
        registration?.let { runCatching { nsd?.unregisterService(it) } }
        registration = null
        lifecycle.execute { old.stop(500) }
        libraries.keys.toList().forEach(::libraryOffline)
        onEndpoint("")
    }

    fun broadcast(state: JSONObject) {
        server?.publish(state)
    }

    fun publishOnline(state: String, elapsed: Int, duration: Int, error: String) {
        online.publish(state, elapsed, duration, error)
    }

    fun canSeek(url: String): Boolean = server?.owner(url) != null
    fun requestSeek(url: String, seconds: Int): Boolean = server?.requestSeek(url, seconds) == true
    fun cancelSeek(url: String) { server?.cancelSeek(url) }

    fun browse(source: LibrarySource, id: String, offset: Int) {
        require((id.isEmpty() || ID.matches(id)) && offset >= 0)
        sendLibrary(source, JSONObject().put("op", "browse").put("id", id).put("offset", offset)
            .put("requestId", source.beginRequest()))
    }

    fun select(source: LibrarySource, id: String, requestId: String?) {
        require(ID.matches(id))
        val message = JSONObject().put("op", "select").put("id", id)
        if (requestId != null) message.put("requestId", requestId)
        sendLibrary(source, message)
    }

    fun artwork(source: LibrarySource, id: String, requestId: String, backdrop: Boolean) {
        require(source.thumbnails && (!backdrop || source.backdrops) && ID.matches(id) && ID.matches(requestId))
        // Neither image request supersedes a directory or playback request.
        val operation = if (backdrop) "backdrop" else "thumbnail"
        sendLibrary(source, JSONObject().put("op", operation).put("id", id).put("requestId", requestId))
    }

    private fun sendLibrary(source: LibrarySource, message: JSONObject) {
        val socket = libraries.entries.firstOrNull { it.value === source }?.key ?: return
        try {
            socket.send(message.toString())
        } catch (_: WebsocketNotConnectedException) {
            libraryOffline(socket)
        }
    }

    private fun libraryOffline(socket: WebSocket) {
        val source = libraries.remove(socket) ?: return
        vod.updateLibraries(libraries.values)
        onLibrary(source, JSONObject().put("op", "offline"))
    }

    private fun advertise() {
        val manager = nsd ?: return
        val service = NsdServiceInfo().apply {
            serviceName = NAME
            serviceType = "_mitvcast._tcp."
            port = PORT
            runCatching { setAttribute("receiverID", receiverID) }
        }
        val listener = object : NsdManager.RegistrationListener {
            override fun onServiceRegistered(info: NsdServiceInfo) = Unit
            override fun onServiceUnregistered(info: NsdServiceInfo) = Unit
            override fun onUnregistrationFailed(info: NsdServiceInfo, code: Int) = Unit
            override fun onRegistrationFailed(info: NsdServiceInfo, code: Int) {
                main.post { if (registration === this) registration = null }
            }
        }
        // Manual IP entry still works on TVs that do not implement NSD.
        runCatching {
            manager.registerService(service, NsdManager.PROTOCOL_DNS_SD, listener)
            registration = listener
        }
    }

    private enum class Role { NEW, PLAYER, ONLINE }

    private inner class PlayerSocket(val lan: Lan) : WebSocketServer(
        InetSocketAddress(lan.address, PORT), 1, listOf(Draft_6455(emptyList(), MAX_BYTES))
    ) {
        // Main thread only. Library and VOD connections leave this set before any browsing.
        private val clients = mutableMapOf<WebSocket, Role>()
        private val catalogs = mutableMapOf<WebSocket, VodBridge.Channel>()
        // The player that provided the live URL owns its conversion. A status
        // observer or a separate library socket cannot restart it.
        private var sender: WebSocket? = null
        private var activeUrl = ""
        private var mediaId = ""
        private var requested = false
        private val cancelled = mutableMapOf<WebSocket, String>()
        var listening = false

        fun owner(url: String) = sender?.takeIf {
            activeUrl == url && it.isOpen && clients[it] == Role.PLAYER
        }

        fun requestSeek(url: String, seconds: Int): Boolean {
            val conn = owner(url) ?: return false
            return try {
                conn.send(JSONObject().put("op", "liveSeek").put("url", url)
                    .put("seconds", seconds).toString())
                requested = true
                true
            } catch (_: WebsocketNotConnectedException) {
                false
            }
        }

        fun cancelSeek(url: String) {
            if (requested) owner(url)?.let {
                cancelled[it] = mediaId
                requested = false
            }
        }

        fun publish(state: JSONObject) {
            broadcast(state.toString(), clients.keys)
        }

        init {
            setReuseAddr(true)
            setConnectionLostTimeout(30)
        }

        override fun onStart() {
            main.post {
                if (server === this) {
                    listening = true
                    advertise()
                    onEndpoint("${lan.address.hostAddress}:$PORT")
                }
            }
        }

        override fun onWebsocketHandshakeReceivedAsServer(
            conn: WebSocket, draft: Draft, request: ClientHandshake
        ): ServerHandshakeBuilder {
            val peer = conn.remoteSocketAddress?.address as? Inet4Address
            if (server !== this || peer == null || !lan.accepts(peer) ||
                request.resourceDescriptor != "/player" || request.hasFieldValue("Origin")) {
                throw InvalidDataException(1008, "Local player connections only")
            }
            return super.onWebsocketHandshakeReceivedAsServer(conn, draft, request)
        }

        override fun onOpen(conn: WebSocket, handshake: ClientHandshake) {
            conn.send(JSONObject().put("op", "hello").put("version", 1).put("name", NAME)
                .put("receiverID", receiverID).put("library", 1).put("libraries", 1)
                .put("episodes", 1).put("resume", 1).put("thumbnail", 1).put("backdrop", 1)
                .put("subtitleMkv", 1).put("liveSeek", 1).put("onlineCast", 1).put("vodCatalog", 1)
                .put("cinema", 1).toString())
            main.post { if (server === this && conn.isOpen) clients[conn] = Role.NEW }
        }

        override fun onMessage(conn: WebSocket, message: String) {
            val peer = conn.remoteSocketAddress?.address?.hostAddress ?: return
            val bytes = if (message.length <= MAX_BYTES) message.toByteArray().size else MAX_BYTES + 1
            val command = if (bytes > MAX_BYTES) null else runCatching { parseCommand(message, peer) }.getOrNull()
            if (command == null) {
                conn.close(1008, "Invalid player command")
                return
            }
            main.post { if (server === this) dispatch(conn, peer, command, bytes) }
        }

        private fun dispatch(conn: WebSocket, peer: String, command: JSONObject, bytes: Int) {
            val role = clients[conn]
            val source = libraries[conn]
            val catalog = catalogs[conn]
            if (role == null && source == null && catalog == null) return // Superseded or disconnected.
            val op = command.getString("op")
            if (catalog != null && op != "vodOffer" && op != "vodPage" && op != "cinemaPage") return reject(conn)
            when (op) {
                "vodOffer" -> {
                    if ((role != Role.NEW && catalog == null) || !conn.isOpen) return reject(conn)
                    clients.remove(conn)
                    val channel = catalogs.getOrPut(conn) {
                        object : VodBridge.Channel {
                            override fun browse(source: String, requestId: String, id: String) {
                                conn.send(JSONObject().put("op", "vodBrowse").put("source", source)
                                    .put("requestId", requestId).put("id", id).toString())
                            }
                            override fun cinema(source: String, requestId: String, query: String) {
                                conn.send(JSONObject().put("op", "cinema").put("source", source)
                                    .put("requestId", requestId).put("query", query).toString())
                            }
                        }
                    }
                    val offer = VodBridge.Offer(command.getString("deviceId"), command.getString("name"), peer,
                        cinema = command.optInt("cinema") == 1)
                    val replaced = try {
                        vod.announce(channel, command.getString("source"), offer)
                    } catch (_: IllegalArgumentException) {
                        return reject(conn)
                    }
                    if (replaced != null) catalogs.entries.firstOrNull { it.value === replaced }?.key?.let {
                        catalogs.remove(it)
                        it.close(1000, "Catalogue reconnected")
                    }
                }
                "vodPage" -> {
                    if (catalog == null) return reject(conn)
                    val items = command.getJSONArray("rows")
                    val rows = List(items.length()) { i ->
                        val row = items.getJSONObject(i)
                        VodBridge.Row(row.getString("title"), row.getString("group"),
                            row.optString("id").ifEmpty { null }, row.optString("url").ifEmpty { null })
                    }
                    if (!vod.page(catalog, command.getString("requestId"), command.getInt("offset"),
                            command.getInt("total"), rows, bytes)) return reject(conn)
                }
                "cinemaPage" -> {
                    if (catalog == null || !vod.cinemaPage(catalog, command.getString("requestId"),
                            command.getInt("offset"), command.getInt("total"), command.getString("data"))) {
                        return reject(conn)
                    }
                }
                "library" -> {
                    if (role == Role.PLAYER || role == Role.ONLINE || !conn.isOpen) return reject(conn)
                    val next = LibrarySource(peer, command.getString("name"),
                        command.optString("device").trim().ifBlank { "电脑 · $peer" },
                        command.optString("platform"), command.optString("deviceId").ifEmpty { null },
                        command.optInt("thumbnail") == 1, command.optInt("backdrop") == 1)
                    if (source != null && source.key != next.key) return reject(conn)
                    // Retire only the exact installation being replaced. Its close callback
                    // and already queued replies must not remove or update the new library.
                    val old = libraries.entries.firstOrNull { it.value.key == next.key }?.key
                    if (old != null && old !== conn) {
                        libraries.remove(old)
                        old.close(1000, "Library reconnected")
                    }
                    clients.remove(conn)
                    libraries[conn] = next
                    vod.updateLibraries(libraries.values)
                    onLibrary(next, command)
                }
                "thumbnail", "backdrop" -> {
                    if (source == null || !source.thumbnails) return reject(conn)
                    if (command.getString("op") == "backdrop" && !source.backdrops) return reject(conn)
                    onLibrary(source, command)
                }
                "page", "libraryError" -> {
                    if (source == null) return reject(conn)
                    if (!source.acceptsReply(command.optString("requestId").ifEmpty { null })) return
                    onLibrary(source, command)
                }
                "resume" -> {
                    // Only the requesting player needs an offset to start its live audio conversion.
                    if (source != null) return reject(conn)
                    if (role != Role.ONLINE) clients[conn] = Role.PLAYER
                    val id = command.getString("mediaId")
                    val reply = JSONObject().put("op", "resume").put("mediaId", id)
                        .put("seconds", resumeSeconds(id))
                    try {
                        conn.send(reply.toString())
                    } catch (_: WebsocketNotConnectedException) {
                        clients.remove(conn)
                    }
                }
                "loadOnline" -> {
                    if (source != null) return reject(conn)
                    // Cancel before changing roles, including when the same connection
                    // switched from a converted local file to an online stream.
                    cancelSeek(activeUrl)
                    sender = null
                    requested = false
                    activeUrl = ""
                    mediaId = ""
                    clients[conn] = Role.ONLINE
                    online.begin(conn, command.getString("id"))
                    onCommand(command)
                }
                "load" -> {
                    if (source != null) return reject(conn)
                    if (command.has("requestId") && !acceptSelection(peer, command.getString("requestId"))) {
                        clients.remove(conn)
                        conn.close(1000, "Selection no longer active")
                        return
                    }
                    val id = command.optString("mediaId")
                    val enabled = command.has("liveSeek")
                    // A late reply after Back or replacement must not reopen the movie.
                    if (cancelled.remove(conn) == id && enabled && !command.has("requestId")) return
                    if (sender !== conn) cancelSeek(activeUrl)
                    online.end()
                    clients[conn] = Role.PLAYER
                    requested = false
                    sender = if (enabled) conn else null
                    mediaId = id
                    activeUrl = command.getString("url")
                    onCommand(command)
                }
                else -> {
                    if (source != null) return reject(conn)
                    if (!online.acceptsControls(conn, role == Role.ONLINE)) return
                    if (role == Role.NEW) clients[conn] = Role.PLAYER
                    onCommand(command)
                }
            }
        }

        private fun reject(conn: WebSocket) {
            clients.remove(conn)
            catalogs.remove(conn)?.let(vod::detach)
            libraryOffline(conn)
            conn.close(1008, "Invalid connection role or reply")
        }

        override fun onMessage(conn: WebSocket, message: ByteBuffer) {
            conn.close(1003, "JSON text only")
        }

        override fun onClose(conn: WebSocket, code: Int, reason: String, remote: Boolean) {
            main.post {
                clients.remove(conn)
                catalogs.remove(conn)?.let(vod::detach)
                cancelled.remove(conn)
                if (sender === conn) sender = null
                online.detach(conn)
                libraryOffline(conn)
            }
        }

        override fun onError(conn: WebSocket?, ex: Exception) {
            if (conn == null) main.post { if (server === this) release() }
        }
    }

    private fun JSONObject.requireFields(vararg fields: String) {
        require(length() == fields.size && fields.all { has(it) })
    }

    private fun JSONObject.requireReplyFields(vararg fields: String) {
        if (has("requestId")) requireFields(*fields, "requestId") else requireFields(*fields)
    }

    private fun JsonReader.text(limit: Int, allowEmpty: Boolean = false): String {
        require(peek() == JsonToken.STRING)
        val value = nextString()
        require((allowEmpty || value.isNotEmpty()) && value.length <= limit && value.none { it.isISOControl() })
        return value
    }

    private fun JsonReader.number(max: Long): Long {
        require(peek() == JsonToken.NUMBER)
        return nextString().toLong().also { require(it in 0..max) }
    }

    // Only page entries may nest. Parse fields once without accepting duplicate keys or coercions.
    private fun JsonReader.readFields(item: Boolean = false): JSONObject {
        val fields = JSONObject()
        beginObject()
        while (hasNext()) {
            val key = nextName()
            require(!fields.has(key))
            when (key) {
                "op" -> fields.put(key, text(16))
                "url" -> fields.put(key, text(4096))
                "mediaId", "source" -> fields.put(key, text(64).also { require(MEDIA_ID.matches(it)) })
                "deviceId", "requestId" -> fields.put(key, text(36).also { require(ID.matches(it)) })
                "device" -> fields.put(key, text(96))
                "platform" -> fields.put(key, text(24))
                "title" -> fields.put(key, text(512, allowEmpty = true))
                "group" -> fields.put(key, text(320, allowEmpty = true))
                "name", "error" -> fields.put(key, text(512))
                "thumbnail", "backdrop", "liveSeek", "cinema" ->
                    fields.put(key, number(1).toInt().also { require(it == 1) })
                "data" -> fields.put(key, text(32_768, allowEmpty = true))
                "id" -> {
                    val id = text(36, allowEmpty = !item)
                    require(id.isEmpty() || ID.matches(id))
                    fields.put(key, id)
                }
                "live", "folder", "hls" -> {
                    require(peek() == JsonToken.BOOLEAN)
                    fields.put(key, nextBoolean())
                }
                "duration", "seconds" -> fields.put(key, number(604800).toInt())
                "offset", "total" -> fields.put(key, number(Int.MAX_VALUE.toLong()).toInt())
                "size" -> fields.put(key, number(Long.MAX_VALUE))
                "episodes" -> {
                    require(item)
                    fields.put(key, number(Int.MAX_VALUE.toLong()).toInt())
                }
                "rows" -> {
                    require(!item)
                    val rows = JSONArray()
                    beginArray()
                    while (hasNext()) {
                        require(rows.length() < 8)
                        val row = readFields(item = true)
                        row.requireFields("title", "group", if (row.has("id")) "id" else "url")
                        val title = row.getString("title")
                        require(title.isNotBlank() && title.length <= 320)
                        if (row.has("url")) row.put("url", VodBridge.mediaUrl(row.getString("url"), validateOnline))
                        rows.put(row)
                    }
                    endArray()
                    fields.put(key, rows)
                }
                "items" -> {
                    require(!item)
                    val items = JSONArray()
                    beginArray()
                    while (hasNext()) {
                        require(items.length() < PAGE_SIZE)
                        val entry = readFields(item = true)
                        if (entry.has("episodes")) {
                            entry.requireFields("id", "name", "folder", "size", "episodes")
                            require(entry.getBoolean("folder") && entry.getLong("size") == 0L)
                        } else entry.requireFields("id", "name", "folder", "size")
                        // Old senders only include torrent files after capability negotiation.
                        require(entry.getBoolean("folder") ||
                            !entry.getString("name").endsWith(".torrent", ignoreCase = true))
                        items.put(entry)
                    }
                    endArray()
                    fields.put(key, items)
                }
                else -> error("Unknown field")
            }
        }
        endObject()
        return fields
    }

    private fun parseCommand(text: String, peer: String): JSONObject {
        val command = JsonReader(StringReader(text)).use { input ->
            input.readFields().also { require(input.peek() == JsonToken.END_DOCUMENT) }
        }
        when (command.getString("op")) {
            "play", "pause", "stop" -> command.requireFields("op")
            "seek" -> command.requireFields("op", "seconds")
            "resume" -> command.requireFields("op", "mediaId")
            "vodOffer" -> if (command.has("cinema")) command.requireFields("op", "deviceId", "source", "name", "cinema")
                          else command.requireFields("op", "deviceId", "source", "name")
            "vodPage" -> command.requireFields("op", "requestId", "offset", "total", "rows")
            "cinemaPage" -> command.requireFields("op", "requestId", "offset", "total", "data")
            "loadOnline" -> {
                command.requireFields("op", "id", "url", "title", "live", "hls")
                require(command.getString("id").isNotEmpty())
                val raw = command.getString("url")
                require(raw.none { it == '#' || it.isWhitespace() })
                command.put("url", validateOnline(raw))
            }
            "load" -> {
                val allowed = mutableListOf("op", "url", "title", "live", "offset", "duration")
                if (command.has("mediaId")) allowed.add("mediaId")
                if (command.has("liveSeek")) {
                    require(command.getBoolean("live") && command.has("mediaId"))
                    allowed.add("liveSeek")
                }
                if (command.has("requestId")) allowed.add("requestId")
                command.requireFields(*allowed.toTypedArray())
                require(command.getInt("offset") <= 604800)
                val uri = URI(command.getString("url").also { require(it.length <= 160) })
                require(uri.scheme == "http" && uri.port in 1..65535)
                require(uri.host == peer && uri.rawAuthority == "$peer:${uri.port}")
                require(uri.rawQuery == null && uri.rawFragment == null && VIDEO_PATH.matches(uri.rawPath))
            }
            "library" -> if (command.has("deviceId")) {
                val fields = arrayOf("op", "name", "deviceId", "device", "platform")
                when {
                    command.has("backdrop") -> command.requireFields(*fields, "thumbnail", "backdrop")
                    command.has("thumbnail") -> command.requireFields(*fields, "thumbnail")
                    else -> command.requireFields(*fields)
                }
            } else command.requireFields("op", "name")
            "thumbnail" -> {
                command.requireFields("op", "id", "requestId", "data")
                require(command.getString("id").isNotEmpty())
            }
            "backdrop" -> {
                command.requireFields("op", "id", "requestId", "data", "offset", "total")
                require(command.getString("id").isNotEmpty())
            }
            "libraryError" -> command.requireReplyFields("op", "error")
            "page" -> {
                command.requireReplyFields("op", "id", "offset", "total", "items")
                val remaining = command.getInt("total") - command.getInt("offset")
                val count = command.getJSONArray("items").length()
                require(count <= remaining && (count > 0 || remaining == 0))
            }
            else -> error("Unknown operation")
        }
        return command
    }
}
