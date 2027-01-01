package local.mitvcast.tv

import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.os.Handler
import android.os.Looper
import android.util.Base64
import android.util.LruCache
import org.json.JSONObject
import java.util.concurrent.Executors

/** Only visible items, prioritizing the selection. No disk cache. */
internal class LibraryThumbnails(
    private val request: (LibrarySource, String, String, Boolean) -> Unit,
    private val changed: (LibrarySource) -> Unit
) {
    private companion object {
        val decoder = Executors.newSingleThreadExecutor()
    }
    private val main = Handler(Looper.getMainLooper())
    private val queue = ThumbnailQueue()
    private class Image(val bitmap: Bitmap?)
    // Bound both decoded memory and negative lookups (old files, unsupported codecs).
    private val cache = LruCache<ThumbnailQueue.Key, Image>(16)
    private var decoding = false
    private val timeout = Runnable { queue.pending?.let { complete(it, null) } }
    private val fetch = Runnable {
        val next = queue.next { cache.get(it) != null } ?: return@Runnable
        main.postDelayed(timeout, 6_000L)
        request(next.key.source, next.key.id, next.token, false)
    }

    private val selection = BackdropSelection()
    private var fullImage: Bitmap? = null
    private val expireBackdrop = Runnable { selection.pending?.let { selection.finish(it) } }
    private val fetchBackdrop = Runnable {
        val transfer = selection.pending ?: return@Runnable
        // A stalled sender cannot keep partial artwork alive by trickling out more chunks.
        main.postDelayed(expireBackdrop, 6_000L)
        request(transfer.key.source, transfer.key.id, transfer.token, true)
    }

    fun image(source: LibrarySource, id: String) = cache.get(ThumbnailQueue.Key(source, id))?.bitmap

    fun backdrop(source: LibrarySource, id: String): Bitmap? {
        val key = selection.key
        if (key?.source === source && key.id == id) fullImage?.let { return it }
        return image(source, id)
    }

    fun show(source: LibrarySource?, ids: List<String>, backdropId: String?) {
        if (selection.show(source, backdropId)) {
            main.removeCallbacks(fetchBackdrop)
            main.removeCallbacks(expireBackdrop)
            fullImage = null
            // Avoid an HD request on every step while the viewer scrolls through the grid.
            if (selection.pending != null) main.postDelayed(fetchBackdrop, 350L)
        }
        queue.show(source, ids)
        if (queue.pending != null) return
        main.removeCallbacks(timeout)
        main.removeCallbacks(fetch)
        decoding = false
        // Don't extract a row of stills while the viewer is holding a navigation key.
        if (source?.thumbnails == true && ids.isNotEmpty()) main.postDelayed(fetch, 160L)
    }

    fun clear(source: LibrarySource) {
        if (queue.pending?.key?.source === source || selection.key?.source === source) {
            show(null, emptyList(), null)
        }
        for (key in cache.snapshot().keys) if (key.source === source) cache.remove(key)
    }

    fun receive(source: LibrarySource, message: JSONObject) {
        val id = message.getString("id")
        val token = message.getString("requestId")
        if (message.getString("op") == "backdrop") {
            val transfer = selection.match(source, id, token) ?: return
            return receiveBackdrop(transfer, message)
        }
        val pending = queue.match(source, id, token) ?: return
        if (decoding) return
        val data = message.getString("data")
        if (data.isEmpty()) return complete(pending, null)
        decoding = true
        decoder.execute {
            val image = runCatching { decode(Base64.decode(data, Base64.NO_WRAP), false) }.getOrNull()
            main.post { complete(pending, image) }
        }
    }

    private fun receiveBackdrop(transfer: BackdropTransfer, message: JSONObject) {
        if (transfer.complete) return // A decode is already queued.
        try {
            transfer.append(message.getInt("offset"), message.getInt("total"), message.getString("data"))
        } catch (_: IllegalArgumentException) {
            selection.finish(transfer)
            main.removeCallbacks(expireBackdrop)
            return
        }
        if (!transfer.complete) return
        decoder.execute {
            if (selection.pending !== transfer) return@execute
            val image = runCatching {
                val jpeg = transfer.assemble { data ->
                    val bytes = Base64.decode(data, Base64.NO_WRAP)
                    require(Base64.encodeToString(bytes, Base64.NO_WRAP) == data)
                    bytes
                }
                if (jpeg != null && selection.pending === transfer) decode(jpeg, true) else null
            }.getOrNull()
            main.post {
                if (!selection.finish(transfer)) {
                    image?.recycle() // A stale decode was never handed to a Canvas.
                    return@post
                }
                main.removeCallbacks(expireBackdrop)
                if (image != null) {
                    fullImage = image
                    changed(transfer.key.source)
                }
            }
        }
    }

    private fun complete(pending: ThumbnailQueue.Request, bitmap: Bitmap?) {
        if (!queue.finish(pending)) return
        main.removeCallbacks(timeout)
        decoding = false
        cache.put(pending.key, Image(bitmap))
        changed(pending.key.source)
        main.post(fetch)
    }

    private fun decode(bytes: ByteArray, full: Boolean): Bitmap? {
        val limit = if (full) BackdropTransfer.MAX_BYTES else 24 * 1024
        if (bytes.size !in 1..limit) return null
        val options = BitmapFactory.Options().apply { inJustDecodeBounds = true }
        BitmapFactory.decodeByteArray(bytes, 0, bytes.size, options)
        val width = if (full) 1920 else 768
        val height = if (full) 1080 else 432
        if (options.outMimeType != "image/jpeg" ||
            options.outWidth !in 1..width || options.outHeight !in 1..height) return null
        options.inJustDecodeBounds = false
        options.inPreferredConfig = if (full) Bitmap.Config.ARGB_8888 else Bitmap.Config.RGB_565
        return BitmapFactory.decodeByteArray(bytes, 0, bytes.size, options)
    }
}
