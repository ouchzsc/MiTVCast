package local.mitvcast.tv

import android.net.Uri
import android.os.Handler
import android.os.Looper
import android.os.SystemClock
import androidx.media3.common.C
import androidx.media3.common.util.UnstableApi
import androidx.media3.datasource.BaseDataSource
import androidx.media3.datasource.DataSpec
import java.io.File
import java.io.IOException
import java.io.InterruptedIOException
import java.util.Locale
import java.util.concurrent.CountDownLatch
import java.util.concurrent.Executors

internal object NativeTorrent {
    init { System.loadLibrary("mitorrent") }
    external fun inspect(data: ByteArray): ByteArray?
    external fun start(data: ByteArray, index: Int, root: ByteArray, limit: Long): Long
    external fun read(handle: Long, pos: Long, out: ByteArray, offset: Int, count: Int): Int
    external fun stats(handle: Long): LongArray?
    external fun close(handle: Long)
}

/** One session survives all the player's range requests, including tail probes and seeks. */
internal class TorrentSession(cache: File, data: ByteArray, val video: TorrentVideo) {
    companion object {
        private const val MIB = 1024L * 1024
        private val worker = Executors.newSingleThreadExecutor()
        private fun root(cache: File) = File(cache, "bt-stream")
        fun cleanStale(cache: File) {
            // Also handles process death without Activity.onStop.
            worker.execute { root(cache).deleteRecursively() }
        }
    }

    private val main = Handler(Looper.getMainLooper())
    private val ready = CountDownLatch(1)
    private var handle = 0L
    private var lastTime = SystemClock.elapsedRealtime()
    private var lastBytes = 0L
    @Volatile private var progressAt = 0L
    private var polling = false
    @Volatile private var stopped = false
    @Volatile var failure = ""
        private set

    init {
        worker.execute {
            try {
                if (stopped) return@execute
                val dir = root(cache)
                check(dir.isDirectory || dir.mkdirs())
                val limit = minOf(512 * MIB, dir.usableSpace - 256 * MIB)
                handle = if (limit < 64 * MIB) -1 else NativeTorrent.start(
                    data, video.index, dir.absolutePath.toByteArray(), limit)
                if (handle <= 0) failure = if (handle < 0) "电视存储空间不足，请先释放一些空间"
                    else "无法启动 BT 下载，请检查网络和种子文件"
            } catch (_: Exception) {
                failure = "无法创建缓存，请检查电视存储空间"
            } finally {
                ready.countDown()
            }
        }
    }

    fun read(pos: Long, dest: ByteArray, offset: Int, length: Int): Int {
        try {
            ready.await()
        } catch (_: InterruptedException) {
            throw InterruptedIOException()
        }
        if (handle <= 0) throw IOException(failure)
        val start = SystemClock.elapsedRealtime()
        while (!stopped && !Thread.currentThread().isInterrupted) {
            when (val n = NativeTorrent.read(handle, pos, dest, offset, length)) {
                -2 -> if (SystemClock.elapsedRealtime() - maxOf(start, progressAt) >= 90_000) {
                    failure = "等待分片超时，请检查网络或换一个有下载源的种子"
                    throw IOException(failure)
                }
                -3 -> throw IOException("Torrent read failed")
                else -> return n
            }
        }
        throw InterruptedIOException()
    }

    fun poll(bufferedMs: Long, update: (String) -> Unit) {
        if (polling || stopped) return
        polling = true
        worker.execute {
            val metrics = if (!stopped && handle > 0) NativeTorrent.stats(handle) else null
            main.post {
                polling = false
                if (stopped || metrics == null) return@post
                val now = SystemClock.elapsedRealtime()
                val rate = (metrics[1] - lastBytes) * 1000f / (now - lastTime).coerceAtLeast(1)
                if (metrics[1] > lastBytes) progressAt = now
                lastBytes = metrics[1]
                lastTime = now
                val speed = if (rate >= MIB) String.format(Locale.US, "%.1f MiB/s", rate / MIB)
                    else "${(rate / 1024).toInt()} KiB/s"
                update(String.format(Locale.US, "BT    %d 个连接    %s    已缓冲 %.1f 秒    缓存 %.1f MiB",
                    metrics[0], speed, bufferedMs.coerceAtLeast(0) / 1000.0, metrics[3].toDouble() / MIB))
            }
        }
    }

    fun stop() {
        if (stopped) return
        stopped = true
        worker.execute { if (handle > 0) NativeTorrent.close(handle) }
    }
}

@UnstableApi
internal class TorrentDataSource(private val session: TorrentSession) : BaseDataSource(true) {
    private var uri: Uri? = null
    private var pos = 0L
    private var remaining = 0L

    override fun open(dataSpec: DataSpec): Long {
        transferInitializing(dataSpec)
        pos = dataSpec.position
        if (pos !in 0..session.video.size) throw IOException("Position outside selected file")
        remaining = session.video.size - pos
        if (dataSpec.length != C.LENGTH_UNSET.toLong()) remaining = minOf(remaining, dataSpec.length)
        uri = dataSpec.uri
        transferStarted(dataSpec)
        return remaining
    }

    override fun read(buffer: ByteArray, offset: Int, length: Int): Int {
        if (length == 0) return 0
        if (remaining == 0L) return C.RESULT_END_OF_INPUT
        val n = session.read(pos, buffer, offset, minOf(remaining, length.toLong()).toInt())
        if (n <= 0) throw IOException("Unexpected end of torrent file")
        pos += n
        remaining -= n
        bytesTransferred(n)
        return n
    }

    override fun getUri() = uri

    override fun close() {
        if (uri != null) {
            uri = null
            transferEnded()
        }
    }
}
