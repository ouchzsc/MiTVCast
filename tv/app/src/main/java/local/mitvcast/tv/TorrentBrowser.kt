package local.mitvcast.tv

import android.content.Context
import android.os.Handler
import android.os.Looper
import android.util.Base64
import android.widget.Toast
import org.json.JSONArray
import org.json.JSONObject
import java.io.DataInputStream
import java.io.DataOutputStream
import java.io.File
import java.security.MessageDigest
import java.util.concurrent.Executors

internal const val TORRENT_CHUNK_BYTES = 24 * 1024
internal const val TORRENT_MAX_BYTES = 4 * 1024 * 1024

/** The library supplies metadata only. Only the remote's video selection calls play. */
internal class TorrentBrowser(
    context: Context,
    history: PlaybackHistory,
    private val request: (LibrarySource, String) -> Unit,
    private val play: (ByteArray, TorrentVideo) -> Unit,
    private val changed: () -> Unit
) {
    private companion object {
        // Serialize reads and writes across Activity recreation.
        val io = Executors.newSingleThreadExecutor()
    }

    private class Transfer(val source: LibrarySource, val id: String, val name: String) {
        var bytes = ByteArray(0)
        var offset = 0

        fun append(message: JSONObject): Boolean {
            val total = message.getInt("total")
            require(total in 1..TORRENT_MAX_BYTES && message.getInt("offset") == offset)
            if (offset == 0) bytes = ByteArray(total)
            require(total == bytes.size)
            val data = message.getString("data")
            val chunk = Base64.decode(data, Base64.NO_WRAP)
            require(chunk.size == minOf(TORRENT_CHUNK_BYTES, total - offset))
            // Android's decoder silently skips non-alphabet characters.
            require(Base64.encodeToString(chunk, Base64.NO_WRAP) == data)
            chunk.copyInto(bytes, offset)
            offset += chunk.size
            return offset == total
        }
    }

    private val main = Handler(Looper.getMainLooper())
    private val store = SeedStore(File(context.filesDir, "torrent-favorites"))
    private var generation = 0
    private var fromShelf = false
    private var transfer: Transfer? = null
    var libraryItem: ThumbnailQueue.Key? = null
        private set
    private var current: Seed? = null
    private var saving = false
    private val timeout = Runnable { failTransfer("种子读取超时，请检查电脑连接后重试。") }
    var opened = false
        private set
    val view = TorrentView(context, history::position, { video -> current?.let { play(it.data, video) } },
        ::toggleFavorite, ::openSaved, ::delete)

    private fun clear() {
        generation++
        main.removeCallbacks(timeout)
        transfer = null
        libraryItem = null
        current = null
        saving = false
    }

    private fun loading(fromShelf: Boolean = false) {
        clear()
        this.fromShelf = fromShelf
        view.loading()
        opened = true
        changed()
    }

    fun open(source: LibrarySource, id: String, name: String) {
        loading()
        libraryItem = ThumbnailQueue.Key(source, id)
        transfer = Transfer(source, id, name)
        main.postDelayed(timeout, 15000)
        request(source, id)
    }

    fun favorites() {
        loading()
        background("无法读取电视上的收藏。", store::list, view::favorites)
    }

    private fun openSaved(id: String) {
        loading(fromShelf = true)
        inspect { store.read(id) }
    }

    fun back(): Boolean {
        if (!opened) return false
        if (fromShelf) favorites() else reset()
        return true
    }

    fun reset() {
        if (!opened) return
        clear()
        opened = false
        changed()
    }

    fun receive(source: LibrarySource, json: JSONObject): Boolean {
        val pending = transfer
        // A background library can reply while the selected library is sending chunks.
        // Only a replacement or loss of this particular connection cancels the read.
        if (pending?.source !== source) {
            if (pending?.source?.key == source.key && json.optString("op") == "library") {
                failTransfer("电脑连接已更改，请重新打开种子。")
            }
            return json.optString("op") == "torrent"
        }
        when (json.optString("op")) {
            "offline", "library" -> {
                failTransfer("电脑连接已更改，请重新打开种子。")
                return false // The library still owns its connection and directory state.
            }
            "libraryError" -> {
                failTransfer(json.optString("error").ifBlank { "电脑无法读取此种子。" })
            }
            "torrent" -> {
                // Late frames after Back or a different selection must never reopen the view.
                if (json.optString("id") != pending.id) return true
                val complete = runCatching { pending.append(json) }.getOrElse {
                    failTransfer("种子数据不完整，请重新打开。")
                    return true
                }
                if (complete) {
                    main.removeCallbacks(timeout)
                    transfer = null
                    inspect { Seed(pending.name, pending.bytes) }
                }
            }
            else -> return false
        }
        return true
    }

    private fun failTransfer(reason: String) {
        main.removeCallbacks(timeout)
        transfer = null
        view.fail(reason)
    }

    private fun inspect(load: () -> Seed) {
        background("种子文件无效或暂不支持，请选择其他种子。", {
            val seed = load()
            val json = JSONArray(checkNotNull(NativeTorrent.inspect(seed.data)).toString(Charsets.UTF_8))
            val videos = List(json.length()) { i ->
                val file = json.getJSONObject(i)
                val index = file.getInt("index")
                TorrentVideo(index, file.getString("name"), file.getLong("size"),
                    PlaybackHistory.torrentKey(seed.id, index))
            }
            Triple(seed, videos, store.contains(seed.id))
        }) { (seed, videos, saved) ->
            current = seed
            view.details(seed.name, videos, saved)
        }
    }

    private fun toggleFavorite() {
        val seed = current ?: return
        if (saving) return
        saving = true
        background("无法更改收藏，请检查电视存储空间。", { store.toggle(seed) }) { saved ->
            saving = false
            if (saved != null) view.favoriteChanged(saved)
            else toast("收藏已满（20 个或 16 MiB），请先移除其他种子。")
        }
    }

    private fun delete(id: String) {
        loading()
        background("无法移除收藏。", {
            store.remove(id)
            store.list()
        }, view::favorites)
    }

    private fun toast(message: String) = Toast.makeText(view.context, message, Toast.LENGTH_LONG).show()

    private fun <T> background(error: String, work: () -> T, done: (T) -> Unit) {
        val page = generation
        io.execute {
            val result = runCatching(work)
            main.post {
                if (generation != page) return@post
                result.onSuccess(done).onFailure {
                    saving = false
                    if (current == null) view.fail(error) else toast(error)
                }
            }
        }
    }
}

private class Seed(val name: String, val data: ByteArray) {
    val id: String = Base64.encodeToString(MessageDigest.getInstance("SHA-256").digest(data),
        Base64.URL_SAFE or Base64.NO_WRAP or Base64.NO_PADDING)
}

/** App-private metadata, independent of the download cache and the computer's transient IDs. */
private class SeedStore(private val dir: File) {
    private val key = Regex("[A-Za-z0-9_-]{43}")

    private fun file(id: String): File {
        require(key.matches(id))
        return File(dir, id)
    }

    private fun files() = dir.listFiles().orEmpty().filter { key.matches(it.name) && it.isFile }

    fun contains(id: String) = file(id).isFile

    fun list() = files().sortedByDescending { it.lastModified() }.map { item ->
        val name = runCatching { DataInputStream(item.inputStream()).use { it.readUTF() } }
            .getOrDefault("损坏的种子")
        SavedTorrent(item.name, name)
    }

    fun read(id: String) = DataInputStream(file(id).inputStream().buffered()).use { input ->
        val name = input.readUTF()
        val length = input.readInt()
        require(length in 1..TORRENT_MAX_BYTES)
        val bytes = ByteArray(length)
        input.readFully(bytes)
        Seed(name, bytes).also { require(it.id == id) }
    }

    fun remove(id: String) = check(file(id).delete())

    fun toggle(seed: Seed): Boolean? {
        if (contains(seed.id)) {
            remove(seed.id)
            return false
        }
        check(dir.isDirectory || dir.mkdirs())
        val existing = files()
        if (existing.size >= 20) return null
        // The serial executor owns this temporary path. A partial write is never listed.
        val tmp = File(dir, "pending")
        try {
            DataOutputStream(tmp.outputStream().buffered()).use {
                it.writeUTF(seed.name)
                it.writeInt(seed.data.size)
                it.write(seed.data)
            }
            if (existing.sumOf { it.length() } + tmp.length() > 16L * 1024 * 1024) return null
            check(tmp.renameTo(file(seed.id)))
            return true
        } finally {
            tmp.delete()
        }
    }
}
