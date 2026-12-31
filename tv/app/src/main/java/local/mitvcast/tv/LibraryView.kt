package local.mitvcast.tv

import android.content.Context
import android.graphics.Canvas
import android.graphics.LinearGradient
import android.graphics.Paint
import android.graphics.Path
import android.graphics.RadialGradient
import android.graphics.Shader
import android.graphics.Typeface
import android.text.Layout
import android.text.StaticLayout
import android.text.TextPaint
import android.text.TextUtils
import android.view.KeyEvent
import android.view.View
import org.json.JSONObject
import java.util.Locale

/** Remote-driven browser. Only the current batch and a breadcrumb per ancestor live on TV. */
internal class LibraryView(
    context: Context,
    private val browse: (String, Int) -> Unit,
    private val select: (String) -> Unit
) : View(context) {
    private companion object {
        const val BATCH = 32
        const val ROWS = 8
    }
    private data class Directory(val id: String, val name: String, var index: Int = 0)
    private data class Entry(val id: String, val name: String, val folder: Boolean, val size: Long)
    private enum class Request { BROWSE, PLAY }

    private val path = mutableListOf<Directory>()
    private val directory get() = path.last()
    private var entries = emptyList<Entry>()
    private var offset = 0
    private var total = 0
    private var refreshFocused = false
    private var request: Request? = null
    private var error = ""
    private val selected get() = entries.getOrNull(directory.index - offset)
    val connected get() = path.isNotEmpty()
    var opened = false
        private set

    private val timeout = Runnable {
        fail(if (request == Request.PLAY) "Mac 暂未开始播放，请检查 Mac 后重试"
            else "目录读取超时，请检查 Mac 的连接后刷新")
    }

    fun reset() {
        finishRequest()
        path.clear()
        entries = emptyList()
        total = 0
        opened = false
        contentDescription = null
    }

    fun receive(message: JSONObject) {
        when (message.optString("op")) {
            "offline" -> reset()
            "library" -> {
                reset()
                path.add(Directory("", message.optString("name").ifBlank { "共享目录" }))
                opened = true
                fetch()
            }
            "page" -> receivePage(message)
            "libraryError" -> if (request != null) {
                fail(message.optString("error").ifBlank { "Mac 暂时无法响应，请重试" })
            }
        }
    }

    fun playbackStarted() {
        if (request == Request.PLAY) finishRequest()
    }

    private fun finishRequest() {
        removeCallbacks(timeout)
        request = null
        error = ""
    }

    private fun fail(reason: String) {
        finishRequest()
        error = reason
        if (entries.isEmpty()) refreshFocused = true
        update()
    }

    private fun fetch() {
        finishRequest()
        refreshFocused = false
        entries = emptyList()
        total = 0
        offset = directory.index / BATCH * BATCH
        request = Request.BROWSE
        postDelayed(timeout, 10000)
        update()
        browse(directory.id, offset)
    }

    private fun receivePage(message: JSONObject) {
        if (request != Request.BROWSE || message.optString("id") != directory.id) return
        val count = message.optInt("total", 0).coerceAtLeast(0)
        val lastOffset = (count - 1).coerceAtLeast(0) / BATCH * BATCH
        val actual = message.optInt("offset", -1)
        if (actual != offset && (offset < count || actual != lastOffset)) return
        val items = message.optJSONArray("items") ?: return fail("目录信息不完整，请刷新")
        total = count
        offset = actual
        // A refresh or a return to the parent folder may follow a deletion on the Mac.
        directory.index = directory.index.coerceAtMost((total - 1).coerceAtLeast(0))
        if (directory.index < offset) return fetch()
        entries = List(items.length()) { index ->
            val item = items.getJSONObject(index)
            Entry(item.getString("id"), item.getString("name"), item.getBoolean("folder"),
                item.optLong("size", 0))
        }
        finishRequest()
        refreshFocused = entries.isEmpty()
        if (total > 0 && selected == null) return fail("目录已更改，请刷新")
        update()
    }

    private fun move(index: Int) {
        if (index !in 0 until total) return
        refreshFocused = false
        directory.index = index
        if (selected == null) fetch() else update()
    }

    private fun activate() {
        val entry = selected
        if (refreshFocused || entry == null) return fetch()
        if (entry.folder) {
            path.add(Directory(entry.id, entry.name))
            fetch()
        } else {
            request = Request.PLAY
            postDelayed(timeout, 20000)
            update()
            select(entry.id)
        }
    }

    fun back(): Boolean {
        if (!opened) return false
        if (path.size > 1) {
            path.removeAt(path.lastIndex)
            fetch()
        } else {
            opened = false
        }
        return true
    }

    fun keyDown(key: Int, first: Boolean): Boolean {
        if (!connected) return false
        val confirm = key == KeyEvent.KEYCODE_DPAD_CENTER || key == KeyEvent.KEYCODE_ENTER ||
            key == KeyEvent.KEYCODE_NUMPAD_ENTER || key == KeyEvent.KEYCODE_MEDIA_PLAY
        if (!opened) {
            if (confirm && first) opened = true
            return confirm
        }
        if (key == KeyEvent.KEYCODE_BACK) return false
        if (request != null) return confirm || key in KeyEvent.KEYCODE_DPAD_UP..KeyEvent.KEYCODE_DPAD_RIGHT
        error = ""
        when {
            confirm -> if (first) activate()
            key == KeyEvent.KEYCODE_MENU || key == KeyEvent.KEYCODE_REFRESH -> if (first) fetch()
            key == KeyEvent.KEYCODE_DPAD_UP || key == KeyEvent.KEYCODE_DPAD_DOWN -> {
                val step = if (key == KeyEvent.KEYCODE_DPAD_UP) -1 else 1
                val next = directory.index + step
                when {
                    refreshFocused -> move(directory.index)
                    next in 0 until total -> move(next)
                    else -> { refreshFocused = true; update() }
                }
            }
            key == KeyEvent.KEYCODE_DPAD_LEFT || key == KeyEvent.KEYCODE_PAGE_UP ||
                key == KeyEvent.KEYCODE_CHANNEL_UP -> move((directory.index / ROWS - 1) * ROWS)
            key == KeyEvent.KEYCODE_DPAD_RIGHT || key == KeyEvent.KEYCODE_PAGE_DOWN ||
                key == KeyEvent.KEYCODE_CHANNEL_DOWN -> move((directory.index / ROWS + 1) * ROWS)
            else -> return false
        }
        return true
    }

    private fun update() {
        contentDescription = when {
            error.isNotEmpty() -> error
            request == Request.BROWSE -> "正在读取目录"
            request == Request.PLAY -> "正在准备播放"
            refreshFocused -> "刷新目录"
            else -> selected?.name
        }
        invalidate()
    }

    private val mint = 0xff72f0d2.toInt()
    private val white = 0xfff5f9ff.toInt()
    private val secondary = 0xffb6c6dc.toInt()
    private val ink = 0xff0b293c.toInt()
    private val text = TextPaint(Paint.ANTI_ALIAS_FLAG)
    private val icon = context.getDrawable(R.drawable.ic_launcher)
    private val background = LinearGradient(0f, 0f, 1200f, 720f, 0xff121e35.toInt(),
        0xff060d1c.toInt(), Shader.TileMode.CLAMP)
    private val glow = RadialGradient(1030f, 320f, 470f, 0x2926ecc0, 0x0026ecc0, Shader.TileMode.CLAMP)
    private val selection = LinearGradient(76f, 0f, 841f, 0f, 0xff99ffda.toInt(),
        0xff57d9ce.toInt(), Shader.TileMode.CLAMP)
    private val play = Path().apply {
        moveTo(-3f, -5f); lineTo(5f, 0f); lineTo(-3f, 5f); close()
    }

    override fun onDraw(canvas: Canvas) {
        if (!connected) return
        val scale = minOf(width / 1280f, height / 720f)
        if (scale <= 0f) return
        canvas.save()
        canvas.translate((width - 1280 * scale) / 2, (height - 720 * scale) / 2)
        canvas.scale(scale, scale)
        text.shader = background
        canvas.drawPaint(text)
        text.shader = glow
        canvas.drawPaint(text)
        text.shader = null
        icon?.apply { setBounds(72, 45, 118, 91); draw(canvas) }
        canvas.label("MiTVCast", 132f, 79f, 30f, white, bold = true)
        canvas.label("共享目录", 300f, 78f, 26f, mint, bold = true)
        text.color = if (refreshFocused) mint else 0x18ffffff
        canvas.drawRoundRect(1039f, 46f, 1204f, 92f, 23f, 23f, text)
        canvas.label("刷新目录", 1077f, 77f, 22f, if (refreshFocused) ink else white, bold = true)
        val crumbs = path.joinToString("   ›   ") { it.name }
        canvas.label(crumbs, 76f, 145f, 25f, white, 850f, startEllipsis = true)
        if (total > 0) {
            val number = directory.index / ROWS + 1
            val pages = (total - 1) / ROWS + 1
            canvas.label("共 " + total + " 项     " + number + " / " + pages + " 页",
                1204f, 144f, 21f, secondary, right = true)
        }
        if (entries.isEmpty()) {
            val empty = when {
                request == Request.BROWSE -> "正在读取目录…"
                error.isNotEmpty() -> "无法打开目录"
                else -> "这里还没有视频"
            }
            canvas.label(empty, 640f, 367f, 34f, white, center = true, bold = true)
            if (request == null) canvas.label("按确定键刷新，或按返回键离开", 640f, 419f, 23f,
                secondary, center = true)
        } else {
            val start = directory.index / ROWS * ROWS
            for (row in 0 until ROWS) {
                val index = start + row
                val item = entries.getOrNull(index - offset) ?: break
                drawRow(canvas, item, 173f + 54 * row, !refreshFocused && index == directory.index)
            }
            selected?.let { drawDetails(canvas, it) }
        }
        text.color = 0x32b4d6ee
        canvas.drawRect(76f, 616f, 1204f, 617f, text)
        when {
            error.isNotEmpty() -> canvas.label(error, 76f, 662f, 23f, 0xffffb783.toInt(), 1100f)
            request == Request.PLAY -> canvas.label("正在等待 Mac 准备视频…", 76f, 662f, 23f, mint)
            else -> {
                canvas.label("上下  选择      左右  翻页      菜单  刷新", 76f, 662f, 21f, secondary)
                canvas.label(if (path.size > 1) "返回  上一级" else "返回  等待投屏",
                    1204f, 662f, 21f, secondary, right = true)
            }
        }
        canvas.restore()
    }

    private fun drawRow(c: Canvas, item: Entry, top: Float, active: Boolean) {
        text.color = if (active) mint else 0x0dffffff
        if (active) text.shader = selection
        c.drawRoundRect(76f, top, 841f, top + 49f, 12f, 12f, text)
        text.shader = null
        val color = if (active) ink else white
        drawIcon(c, 109f, top + 24f, 1f, item.folder, if (active) ink else mint,
            if (active) mint else ink)
        c.label(item.name, 140f, top + 33f, 23f, color, 585f, bold = active)
        c.label(if (item.folder) "›" else extension(item), 815f, top + 32f,
            if (item.folder) 30f else 17f, if (active) ink else secondary, 78f, right = true)
    }

    private fun drawDetails(c: Canvas, item: Entry) {
        text.color = 0x0fffffff
        c.drawRoundRect(865f, 173f, 1204f, 600f, 23f, 23f, text)
        text.color = 0x1272f0d2
        c.drawCircle(1035f, 271f, 65f, text)
        drawIcon(c, 1035f, 271f, 3.4f, item.folder, mint, ink)
        text.typeface = Typeface.DEFAULT_BOLD
        text.textAlign = Paint.Align.LEFT
        text.textSize = 23f
        text.color = white
        val lines = StaticLayout.Builder.obtain(item.name, 0, item.name.length, text, 290)
            .setAlignment(Layout.Alignment.ALIGN_CENTER).setIncludePad(false)
            .setMaxLines(4).setEllipsize(TextUtils.TruncateAt.END).build()
        c.save()
        c.translate(890f, 404f - lines.height / 2)
        lines.draw(c)
        c.restore()
        val info = if (item.folder) "文件夹" else extension(item) + "   ·   " + size(item.size)
        c.label(info, 1035f, 506f, 20f, secondary, 295f, center = true)
        if (!refreshFocused) c.label(if (item.folder) "确定  打开目录" else "确定  播放视频",
            1035f, 565f, 22f, mint, center = true, bold = true)
    }

    private fun drawIcon(c: Canvas, x: Float, y: Float, scale: Float, folder: Boolean,
                         color: Int, inset: Int) {
        c.save()
        c.translate(x, y)
        c.scale(scale, scale)
        text.color = color
        if (folder) {
            c.drawRoundRect(-13f, -10f, -1f, -2f, 2f, 2f, text)
            c.drawRoundRect(-13f, -7f, 13f, 10f, 3f, 3f, text)
        } else {
            c.drawRoundRect(-13f, -9f, 13f, 9f, 4f, 4f, text)
            text.color = inset
            c.drawPath(play, text)
        }
        c.restore()
    }

    private fun extension(item: Entry) = item.name.substringAfterLast('.', "视频").uppercase(Locale.ROOT)

    private fun size(bytes: Long): String = when {
        bytes >= 1_000_000_000 -> String.format(Locale.US, "%.2f GB", bytes / 1e9)
        bytes >= 1_000_000 -> String.format(Locale.US, "%.1f MB", bytes / 1e6)
        bytes >= 1000 -> String.format(Locale.US, "%.0f KB", bytes / 1e3)
        else -> bytes.toString() + " B"
    }

    private fun Canvas.label(value: String, x: Float, y: Float, size: Float, color: Int,
                             maxWidth: Float = 1280f, right: Boolean = false, center: Boolean = false,
                             bold: Boolean = false, startEllipsis: Boolean = false) {
        text.color = color
        text.textSize = size
        text.typeface = if (bold) Typeface.DEFAULT_BOLD else Typeface.DEFAULT
        text.textAlign = when {
            right -> Paint.Align.RIGHT
            center -> Paint.Align.CENTER
            else -> Paint.Align.LEFT
        }
        val mode = if (startEllipsis) TextUtils.TruncateAt.START else TextUtils.TruncateAt.END
        drawText(TextUtils.ellipsize(value, text, maxWidth, mode).toString(), x, y, text)
    }
}
