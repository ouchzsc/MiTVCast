package local.mitvcast.tv

import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.os.Handler
import android.os.Looper
import android.util.Base64
import android.util.LruCache
import org.json.JSONObject
import java.util.concurrent.Executors

/** Visible grid page only, or just the selected item in list mode. No disk cache. */
internal class LibraryThumbnails(
    private val request: (LibrarySource, String, String) -> Unit,
    private val changed: (LibrarySource) -> Unit
) {
    private companion object {
        val decoder = Executors.newSingleThreadExecutor()
    }
    private val main = Handler(Looper.getMainLooper())
    private val queue = ThumbnailQueue()
    private class Image(val bitmap: Bitmap?, val checkedCover: Boolean = true)
    // Bound both decoded memory and negative lookups (old files, unsupported codecs).
    private val cache = LruCache<ThumbnailQueue.Key, Image>(24)
    private var decoding = false
    private val timeout = Runnable { queue.pending?.let { complete(it, null) } }
    private val fetch = Runnable {
        val next = queue.next { cache.get(it)?.checkedCover == true } ?: return@Runnable
        main.postDelayed(timeout, 6_000L)
        request(next.key.source, next.key.id, next.token)
    }

    fun image(source: LibrarySource, id: String) = cache.get(ThumbnailQueue.Key(source, id))?.bitmap

    fun rememberFrame(key: ThumbnailQueue.Key, frame: Bitmap) {
        val existing = cache.get(key)
        if (existing?.bitmap != null) return
        // If playback beat the initial image request, still check for a supplied
        // cover when the viewer returns to the directory.
        cache.put(key, Image(frame, checkedCover = existing != null || !key.source.thumbnails))
        changed(key.source)
    }

    fun show(source: LibrarySource?, ids: List<String>) {
        queue.show(source, ids)
        if (queue.pending != null) return
        main.removeCallbacks(timeout)
        main.removeCallbacks(fetch)
        decoding = false
        // Don't extract a row of stills while the viewer is holding a navigation key.
        if (source?.thumbnails == true && ids.isNotEmpty()) main.postDelayed(fetch, 160L)
    }

    fun clear(source: LibrarySource) {
        if (queue.pending?.key?.source === source) show(null, emptyList())
        for (key in cache.snapshot().keys) if (key.source === source) cache.remove(key)
    }

    fun receive(source: LibrarySource, message: JSONObject) {
        val pending = queue.match(source, message.getString("id"), message.getString("requestId")) ?: return
        if (decoding) return
        val data = message.getString("data")
        if (data.isEmpty()) return complete(pending, null)
        decoding = true
        decoder.execute {
            val image = runCatching { decode(data) }.getOrNull()
            main.post { complete(pending, image) }
        }
    }

    private fun complete(pending: ThumbnailQueue.Request, bitmap: Bitmap?) {
        if (!queue.finish(pending)) return
        main.removeCallbacks(timeout)
        decoding = false
        cache.put(pending.key, Image(bitmap ?: cache.get(pending.key)?.bitmap))
        changed(pending.key.source)
        main.post(fetch)
    }

    private fun decode(data: String): Bitmap? {
        if (data.length > 32_768) return null
        val bytes = Base64.decode(data, Base64.NO_WRAP)
        if (bytes.size > 24 * 1024) return null
        val options = BitmapFactory.Options().apply { inJustDecodeBounds = true }
        BitmapFactory.decodeByteArray(bytes, 0, bytes.size, options)
        if (options.outMimeType != "image/jpeg" || options.outWidth !in 1..400 || options.outHeight !in 1..240) {
            return null
        }
        options.inJustDecodeBounds = false
        options.inPreferredConfig = Bitmap.Config.RGB_565
        return BitmapFactory.decodeByteArray(bytes, 0, bytes.size, options)
    }
}
