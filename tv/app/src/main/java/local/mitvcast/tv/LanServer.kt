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
class LanServer(
    context: Context,
    private val onCommand: (JSONObject) -> Unit,
    private val onEndpoint: (String) -> Unit,
    private val onLibrary: (JSONObject) -> Unit
) {
    private companion object {
        const val PORT = 18765
        const val MAX_BYTES = 64 * 1024
        const val PAGE_SIZE = 32
        const val UUID_PATTERN = "[a-fA-F0-9]{8}(?:-[a-fA-F0-9]{4}){3}-[a-fA-F0-9]{12}"
        val ID = Regex(UUID_PATTERN)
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
    private var library: WebSocket? = null
    private var started = false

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
        registration?.let { runCatching { nsd?.unregisterService(it) } }
        registration = null
        lifecycle.execute { old.stop(500) }
        libraryOffline()
        onEndpoint("")
    }

    fun broadcast(state: JSONObject) {
        server?.publish(state)
    }

    fun browse(id: String, offset: Int) {
        require((id.isEmpty() || ID.matches(id)) && offset >= 0)
        sendLibrary(JSONObject().put("op", "browse").put("id", id).put("offset", offset))
    }

    fun select(id: String) {
        require(ID.matches(id))
        sendLibrary(JSONObject().put("op", "select").put("id", id))
    }

    private fun sendLibrary(message: JSONObject) {
        val socket = library ?: return
        try {
            socket.send(message.toString())
        } catch (_: WebsocketNotConnectedException) {
            libraryOffline()
        }
    }

    private fun libraryOffline() {
        if (library == null) return
        library = null
        onLibrary(JSONObject().put("op", "offline"))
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

    private enum class Role { NEW, PLAYER }

    private inner class PlayerSocket(val lan: Lan) : WebSocketServer(
        InetSocketAddress(lan.address, PORT), 1, listOf(Draft_6455(emptyList(), MAX_BYTES))
    ) {
        // Main thread only. Library connections leave this set before the TV requests a page.
        private val clients = mutableMapOf<WebSocket, Role>()
        var listening = false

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
                .put("receiverID", receiverID).put("library", 1).toString())
            main.post { if (server === this && conn.isOpen) clients[conn] = Role.NEW }
        }

        override fun onMessage(conn: WebSocket, message: String) {
            val peer = conn.remoteSocketAddress?.address?.hostAddress ?: return
            val command = runCatching { parseCommand(message, peer) }.getOrNull()
            if (command == null) {
                conn.close(1008, "Invalid player command")
                return
            }
            main.post { if (server === this) dispatch(conn, peer, command) }
        }

        private fun dispatch(conn: WebSocket, peer: String, command: JSONObject) {
            val role = clients[conn]
            if (role == null && conn !== library) return // Superseded or already disconnected.
            when (command.getString("op")) {
                "library" -> {
                    val old = library
                    if (role == Role.PLAYER || !conn.isOpen) return reject(conn)
                    // A reconnect may arrive before the old socket times out.
                    if (old !== conn && old?.isOpen == true) {
                        if (old.remoteSocketAddress?.address?.hostAddress != peer) return reject(conn)
                        old.close(1000, "Library reconnected")
                    }
                    clients.remove(conn)
                    library = conn
                    onLibrary(command)
                }
                "page", "libraryError" -> {
                    if (conn !== library) return reject(conn)
                    onLibrary(command)
                }
                else -> {
                    if (conn === library) return reject(conn)
                    clients[conn] = Role.PLAYER
                    onCommand(command)
                }
            }
        }

        private fun reject(conn: WebSocket) {
            clients.remove(conn)
            if (conn === library) libraryOffline()
            conn.close(1008, "Dedicated library connection required or library busy")
        }

        override fun onMessage(conn: WebSocket, message: ByteBuffer) {
            conn.close(1003, "JSON text only")
        }

        override fun onClose(conn: WebSocket, code: Int, reason: String, remote: Boolean) {
            main.post {
                clients.remove(conn)
                if (conn === library) libraryOffline()
            }
        }

        override fun onError(conn: WebSocket?, ex: Exception) {
            if (conn == null) main.post { if (server === this) release() }
        }
    }

    private fun JSONObject.requireFields(vararg fields: String) {
        require(length() == fields.size && fields.all { has(it) })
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
                "url" -> fields.put(key, text(160))
                "title" -> fields.put(key, text(512, allowEmpty = true))
                "name", "error" -> fields.put(key, text(512))
                "id" -> {
                    val id = text(36, allowEmpty = !item)
                    require(id.isEmpty() || ID.matches(id))
                    fields.put(key, id)
                }
                "live", "folder" -> fields.put(key, nextBoolean())
                "duration", "seconds" -> fields.put(key, number(604800).toInt())
                "offset", "total" -> fields.put(key, number(Int.MAX_VALUE.toLong()).toInt())
                "size" -> fields.put(key, number(Long.MAX_VALUE))
                "items" -> {
                    require(!item)
                    val items = JSONArray()
                    beginArray()
                    while (hasNext()) {
                        require(items.length() < PAGE_SIZE)
                        val entry = readFields(item = true)
                        entry.requireFields("id", "name", "folder", "size")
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
        require(text.length <= MAX_BYTES && text.toByteArray().size <= MAX_BYTES)
        val command = JsonReader(StringReader(text)).use { input ->
            input.readFields().also { require(input.peek() == JsonToken.END_DOCUMENT) }
        }
        when (command.getString("op")) {
            "play", "pause", "stop" -> command.requireFields("op")
            "seek" -> command.requireFields("op", "seconds")
            "load" -> {
                command.requireFields("op", "url", "title", "live", "offset", "duration")
                require(command.getInt("offset") <= 604800)
                val uri = URI(command.getString("url"))
                require(uri.scheme == "http" && uri.port in 1..65535)
                require(uri.host == peer && uri.rawAuthority == "$peer:${uri.port}")
                require(uri.rawQuery == null && uri.rawFragment == null && VIDEO_PATH.matches(uri.rawPath))
            }
            "library" -> command.requireFields("op", "name")
            "libraryError" -> command.requireFields("op", "error")
            "page" -> {
                command.requireFields("op", "id", "offset", "total", "items")
                val remaining = command.getInt("total") - command.getInt("offset")
                val count = command.getJSONArray("items").length()
                require(count <= remaining && (count > 0 || remaining == 0))
            }
            else -> error("Unknown operation")
        }
        return command
    }
}
