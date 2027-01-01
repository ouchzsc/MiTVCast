package local.mitvcast.tv

import android.content.Context
import android.net.Uri
import android.os.CancellationSignal
import android.provider.OpenableColumns
import java.io.ByteArrayOutputStream
import java.io.File
import java.io.IOException
import java.io.InputStream
import java.net.URI
import java.util.UUID
import java.util.concurrent.CancellationException
import java.util.concurrent.SynchronousQueue
import java.util.concurrent.ThreadPoolExecutor
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicReference

internal class LocalPlaylist(context: Context) {
    private val resolver = context.contentResolver
    private val files = PlaylistFiles(context.filesDir)

    fun exists(id: String) = files.exists(id)
    fun label(id: String) = files.label(id)
    fun load(id: String) = files.load(id)
    fun remove(id: String) = files.remove(id)

    /** Call off the UI thread. An unresponsive provider must never publish a late import. */
    fun importFile(uri: Uri): String {
        PlaylistFiles.validateUri(uri.toString())
        val signal = CancellationSignal()
        val active = AtomicReference<InputStream?>()
        val read = readers.submit<Pair<String?, ByteArray>> {
            val columns = arrayOf(OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE)
            val meta = resolver.query(uri, columns, null, null, null, signal)?.use { cursor ->
                if (!cursor.moveToFirst()) return@use null
                val name = cursor.getColumnIndex(columns[0])
                val size = cursor.getColumnIndex(columns[1])
                if (size >= 0 && !cursor.isNull(size)) require(cursor.getLong(size) <= PlaylistFiles.LIMIT)
                if (name >= 0) cursor.getString(name) else null
            }
            signal.throwIfCanceled()
            val descriptor = requireNotNull(resolver.openAssetFileDescriptor(uri, "r", signal))
            descriptor.use {
                require(it.length <= PlaylistFiles.LIMIT)
                it.createInputStream().use { stream ->
                    active.set(stream)
                    signal.throwIfCanceled()
                    meta to PlaylistFiles.readBounded(stream)
                }
            }
        }
        val (name, data) = try {
            read.get(12, TimeUnit.SECONDS)
        } finally {
            if (!read.isDone) {
                read.cancel(true)
                signal.cancel()
                active.getAndSet(null)?.close()
            }
        }
        return files.save(name, data)
    }

    private companion object {
        // Bound stuck provider calls even if the provider ignores cancellation.
        val readers = ThreadPoolExecutor(0, 2, 20, TimeUnit.SECONDS, SynchronousQueue())
    }
}

/** One private file per import. A UTF-8 display name and LF precede the original bytes. */
internal class PlaylistFiles(filesDir: File) {
    private val dir = File(filesDir.canonicalFile, "local-m3u")

    private fun file(id: String): File? {
        if (!identifier.matches(id)) return null
        val target = File(dir, id.substringAfter(':') + ".m3u")
        return target.takeIf { it.canonicalFile == it }
    }

    fun exists(id: String) = file(id)?.isFile == true

    fun label(id: String): String = try {
        file(id)?.inputStream()?.buffered()?.use { it.readName() } ?: fallback
    } catch (_: IOException) {
        fallback
    }

    fun load(id: String): List<OnlineEntry> {
        val bytes = requireNotNull(file(id)).inputStream().buffered().use {
            it.readName()
            readBounded(it)
        }
        return parse(bytes)
    }

    fun save(name: String?, data: ByteArray): String {
        parse(data)
        val id = "local-m3u:" + UUID.randomUUID()
        val destination = requireNotNull(file(id))
        check(dir.mkdirs() || dir.isDirectory)
        val temp = File.createTempFile("import-", ".tmp", dir)
        try {
            temp.outputStream().use {
                it.write((safeName(name) + "\n").toByteArray())
                it.write(data)
            }
            if (Thread.currentThread().isInterrupted) throw CancellationException()
            check(temp.renameTo(destination))
            return id
        } finally {
            temp.delete()
        }
    }

    fun remove(id: String) {
        file(id)?.takeIf { it.isFile }?.delete()
    }

    private fun InputStream.readName(): String {
        val line = ByteArrayOutputStream()
        while (line.size() <= 192) {
            val b = read()
            if (b < 0) break
            if (b == 10) return safeName(line.toString("UTF-8"))
            line.write(b)
        }
        throw IOException("本地列表缺少标题")
    }

    companion object {
        const val LIMIT = 2 * 1024 * 1024
        private const val fallback = "本地播放列表"
        private val identifier = Regex("local-m3u:[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}")
        private val filename = Regex("""[\p{L}\p{M}\p{N} _().（）·-]{1,64}""")
        private val provider = Regex("""(?:[0-9]+@)?[A-Za-z0-9_][A-Za-z0-9_.-]*""")

        fun validateUri(raw: String) {
            require(raw.length <= 8192)
            val uri = URI.create(raw)
            require(uri.scheme == "content" && provider.matches(uri.rawAuthority.orEmpty()))
            val path = uri.path.orEmpty()
            require(uri.rawFragment == null && path.length > 1 && path.startsWith('/'))
            require(path.none { it.isISOControl() || it == '\\' } && path.split('/').none { it == ".." || it == "." })
        }

        private fun safeName(value: String?) = value?.takeIf { it.length <= 64 }?.trim()
            ?.takeIf { filename.matches(it) && !it.startsWith('.') && ".." !in it } ?: fallback

        fun readBounded(input: InputStream): ByteArray {
            val out = ByteArrayOutputStream()
            val buf = ByteArray(8192)
            while (true) {
                if (Thread.currentThread().isInterrupted) throw CancellationException()
                val count = input.read(buf, 0, minOf(buf.size, LIMIT - out.size() + 1))
                if (count < 0) return out.toByteArray()
                require(count > 0 && out.size() + count <= LIMIT)
                out.write(buf, 0, count)
            }
        }

        private fun parse(data: ByteArray): List<OnlineEntry> {
            require(data.size in 1..LIMIT)
            val text = data.decodeToString(throwOnInvalidSequence = true).removePrefix("\uFEFF")
            require('\u0000' !in text)
            val entries = OnlineCatalog { error("本地列表不应访问网络") }.localPlaylist(text)
            require(entries.isNotEmpty())
            return entries
        }
    }
}
