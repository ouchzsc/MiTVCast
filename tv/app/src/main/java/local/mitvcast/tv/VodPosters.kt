package local.mitvcast.tv

import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.os.Handler
import android.os.Looper
import android.util.LruCache
import java.io.Closeable
import java.util.concurrent.Executors

/** The canvas supplies just its visible URLs, focused item first. New focus
 * replaces the queue without cancelling shared work or touching playback. */
internal class VodPosters(private val fetch: (String) -> ByteArray) : Closeable {
    private val main = Handler(Looper.getMainLooper())
    private val workers = Executors.newFixedThreadPool(PARALLEL)
    private val loading = mutableSetOf<String>()
    private var visible = emptyList<String>()
    private var waiting = emptyList<String>()
    private var redraw: (() -> Unit)? = null
    private class Image(val bitmap: Bitmap?)
    private val cache = object : LruCache<String, Image>(12 * 1024 * 1024) {
        // A failed request also occupies a slot; holding a key cannot continuously retry it.
        override fun sizeOf(key: String, value: Image) = maxOf(64 * 1024, value.bitmap?.allocationByteCount ?: 0)
    }

    fun image(url: String?): Bitmap? = url?.let { cache.get(it)?.bitmap }

    fun show(urls: List<String?>, changed: () -> Unit) {
        if (workers.isShutdown) return
        redraw = changed
        val next = urls.filterNotNull().distinct().take(24)
        if (next == visible) return
        visible = next
        waiting = next.filter { it !in loading && cache.get(it) == null }
        pump()
    }

    private fun pump() {
        while (waiting.isNotEmpty() && loading.size < PARALLEL) {
            val url = waiting.first()
            waiting = waiting.drop(1)
            loading.add(url)
            workers.execute {
                val bitmap = try {
                    decode(fetch(url))
                } catch (_: Exception) {
                    null
                }
                main.post {
                    if (workers.isShutdown) {
                        bitmap?.recycle()
                        return@post
                    }
                    cache.put(url, Image(bitmap))
                    loading.remove(url)
                    pump()
                    if (url in visible && bitmap != null) redraw?.invoke()
                }
            }
        }
    }

    private fun decode(bytes: ByteArray): Bitmap? {
        val options = BitmapFactory.Options().apply { inJustDecodeBounds = true }
        BitmapFactory.decodeByteArray(bytes, 0, bytes.size, options)
        val sample = sampleSize(options.outMimeType, options.outWidth, options.outHeight) ?: return null
        options.inJustDecodeBounds = false
        options.inSampleSize = sample
        options.inPreferredConfig = Bitmap.Config.RGB_565
        return BitmapFactory.decodeByteArray(bytes, 0, bytes.size, options)
    }

    override fun close() {
        workers.shutdownNow()
        visible = emptyList()
        waiting = emptyList()
        redraw = null
        cache.evictAll()
    }

    companion object {
        private const val PARALLEL = 3
        fun sampleSize(mime: String?, width: Int, height: Int): Int? {
            if (mime != "image/jpeg" && mime != "image/png" && mime != "image/webp") return null
            if (width !in 1..8192 || height !in 1..8192 || width * height > 16_000_000) return null
            var sample = 1
            while (width > 320 * sample || height > 480 * sample) sample *= 2
            return sample
        }
    }
}
