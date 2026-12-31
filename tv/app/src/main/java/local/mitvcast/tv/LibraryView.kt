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
import local.mitvcast.tv.LibraryLayout.PAGE
import org.json.JSONObject
import java.util.Locale

/** Remote-driven browser. Only the current batch and a breadcrumb per ancestor live on TV. */
internal class LibraryView(
    context: Context,
    private val source: LibrarySource,
    initialGrid: Boolean,
    private val thumbnails: LibraryThumbnails,
    private val changeLayout: () -> Unit,
    private val browse: (String, Int) -> Unit,
    private val select: (String) -> Unit,
    private val cancelSelect: () -> Unit,
    private val openTorrent: (String, String) -> Unit,
    private val switchDevice: () -> Unit,
    private val statusChanged: () -> Unit
) : View(context) {
    private companion object {
        const val BATCH = 32
    }
    private data class Directory(val id: String, val name: String, var index: Int = 0)
    private data class Entry(val id: String, val name: String, val folder: Boolean, val size: Long) {
        val torrent get() = !folder && name.endsWith(".torrent", ignoreCase = true)
    }
    private enum class Request { BROWSE, PLAY }
    private enum class Action { VIEW, SWITCH, REFRESH }

    private val path = mutableListOf(Directory("", source.root.ifBlank { "共享目录" }))
    private val directory get() = path.last()
    private var entries = emptyList<Entry>()
    private var offset = 0
    private var total = 0
    private var action: Action? = null
    var grid = initialGrid
        set(value) {
            field = value
            action = if (entries.isEmpty()) Action.REFRESH else null
            update()
        }
    private val viewLabel get() = if (grid) "切换列表" else "切换网格"
    var multiple = false
        set(value) {
            if (field == value) return
            field = value
            if (!value && action == Action.SWITCH) action = Action.VIEW
            update()
        }
    private var request: Request? = null
    private var error = ""
    private val selected get() = entries.getOrNull(directory.index - offset)
    val status: String get() = when {
        error.isNotEmpty() -> "请进入目录刷新"
        request == Request.BROWSE -> "正在读取…"
        path.size > 1 -> "继续浏览 · " + directory.name
        else -> "共 $total 项"
    }

    private val timeout = Runnable {
        fail(if (request == Request.PLAY) "电脑暂未开始播放，请检查电脑后重试"
            else "目录读取超时，请检查电脑的连接后刷新")
    }

    fun start() = fetch()

    fun imageIds(): List<String> {
        if (request != null || entries.isEmpty() || !source.thumbnails) return emptyList()
        val first = LibraryLayout.start(directory.index) - offset
        val visible = if (grid) entries.drop(first.coerceAtLeast(0)).take(PAGE) else emptyList()
        return (listOfNotNull(selected) + visible).filterNot { it.folder }.map { it.id }.distinct()
    }

    fun dispose() = finishRequest()

    fun receive(message: JSONObject) {
        when (message.optString("op")) {
            "page" -> receivePage(message)
            "libraryError" -> if (request != null) {
                fail(message.optString("error").ifBlank { "电脑暂时无法响应，请重试" })
            }
        }
    }

    fun cancelPlaybackRequest() {
        if (request == Request.PLAY) {
            finishRequest()
            update()
        }
    }

    private fun finishRequest() {
        removeCallbacks(timeout)
        if (request == Request.PLAY) cancelSelect()
        request = null
        error = ""
    }

    private fun fail(reason: String) {
        finishRequest()
        error = reason
        if (entries.isEmpty()) action = Action.REFRESH
        update()
    }

    private fun fetch() {
        finishRequest()
        action = null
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
        action = if (entries.isEmpty()) Action.REFRESH else null
        if (total > 0 && selected == null) return fail("目录已更改，请刷新")
        update()
    }

    private fun move(index: Int) {
        if (index !in 0 until total) return
        action = null
        directory.index = index
        if (selected == null) fetch() else update()
    }

    private fun activate() {
        when (action) {
            Action.VIEW -> return changeLayout()
            Action.SWITCH -> {
                action = if (entries.isEmpty()) Action.REFRESH else null
                update()
                return switchDevice()
            }
            Action.REFRESH -> return refresh()
            null -> Unit
        }
        val entry = selected ?: return fetch()
        if (entry.folder) {
            path.add(Directory(entry.id, entry.name))
            fetch()
        } else if (entry.torrent) {
            openTorrent(entry.id, entry.name)
        } else {
            request = Request.PLAY
            postDelayed(timeout, 20000)
            update()
            select(entry.id)
        }
    }

    private fun refresh() {
        thumbnails.clear(source)
        fetch()
    }

    fun back(): Boolean {
        cancelPlaybackRequest()
        if (path.size == 1) return false
        path.removeAt(path.lastIndex)
        fetch()
        return true
    }

    fun keyDown(key: Int, first: Boolean): Boolean {
        val confirm = key == KeyEvent.KEYCODE_DPAD_CENTER || key == KeyEvent.KEYCODE_ENTER ||
            key == KeyEvent.KEYCODE_NUMPAD_ENTER || key == KeyEvent.KEYCODE_MEDIA_PLAY
        if (key == KeyEvent.KEYCODE_BACK) return false
        if (request != null) return confirm || key in KeyEvent.KEYCODE_DPAD_UP..KeyEvent.KEYCODE_DPAD_RIGHT
        error = ""
        when {
            confirm -> if (first) activate()
            key == KeyEvent.KEYCODE_REFRESH -> if (first) refresh()
            key == KeyEvent.KEYCODE_INFO -> if (first) changeLayout()
            action != null && (key == KeyEvent.KEYCODE_DPAD_LEFT || key == KeyEvent.KEYCODE_DPAD_RIGHT) -> {
                val actions = Action.entries.filter { it != Action.SWITCH || multiple }
                val step = if (key == KeyEvent.KEYCODE_DPAD_LEFT) -1 else 1
                action = actions[(actions.indexOf(action) + step + actions.size) % actions.size]
                update()
            }
            key == KeyEvent.KEYCODE_DPAD_UP || key == KeyEvent.KEYCODE_DPAD_DOWN -> {
                val down = key == KeyEvent.KEYCODE_DPAD_DOWN
                val next = LibraryLayout.vertical(directory.index, total, grid, down)
                when {
                    action != null -> if (first) move(directory.index)
                    next != null -> move(next)
                    else -> {
                        action = if (down) Action.REFRESH else Action.VIEW
                        update()
                    }
                }
            }
            // On the first page there is no previous page. Let the viewer switch
            // sources without having to move the selection to the first row.
            multiple && key == KeyEvent.KEYCODE_DPAD_LEFT && directory.index < PAGE &&
                (!grid || directory.index % LibraryLayout.COLUMNS == 0) ->
                if (first) switchDevice()
            key == KeyEvent.KEYCODE_DPAD_LEFT || key == KeyEvent.KEYCODE_DPAD_RIGHT ->
                move(LibraryLayout.horizontal(directory.index, grid, key == KeyEvent.KEYCODE_DPAD_RIGHT))
            key == KeyEvent.KEYCODE_PAGE_UP || key == KeyEvent.KEYCODE_CHANNEL_UP ->
                move(LibraryLayout.start(directory.index) - PAGE)
            key == KeyEvent.KEYCODE_PAGE_DOWN || key == KeyEvent.KEYCODE_CHANNEL_DOWN ->
                move(LibraryLayout.start(directory.index) + PAGE)
            else -> return false
        }
        return true
    }

    private fun update() {
        contentDescription = when {
            error.isNotEmpty() -> error
            request == Request.BROWSE -> "正在读取目录"
            request == Request.PLAY -> "正在准备播放"
            action == Action.VIEW -> viewLabel
            action == Action.SWITCH -> "切换设备"
            action == Action.REFRESH -> "刷新目录"
            else -> selected?.name
        }
        invalidate()
        statusChanged()
    }

    private val mint = 0xff72f0d2.toInt()
    private val white = 0xfff5f9ff.toInt()
    private val secondary = 0xffb6c6dc.toInt()
    private val ink = 0xff0b293c.toInt()
    private val text = TextPaint(Paint.ANTI_ALIAS_FLAG)
    private val cards = LibraryCards()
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
        canvas.label(if (source.supportsRequests || multiple) source.device else "共享目录",
            300f, 78f, 26f, mint, if (multiple) 356f else 520f, bold = true)
        drawAction(canvas, if (multiple) 692f else 868f, Action.VIEW, viewLabel)
        if (multiple) drawAction(canvas, 868f, Action.SWITCH, "切换设备")
        drawAction(canvas, 1044f, Action.REFRESH, "刷新目录")
        val crumbs = path.joinToString("   ›   ") { it.name }
        canvas.label(crumbs, 76f, 132f, 24f, white, 835f, startEllipsis = true)
        if (total > 0) {
            val number = directory.index / PAGE + 1
            val pages = (total - 1) / PAGE + 1
            canvas.label("共 " + total + " 项     " + number + " / " + pages + " 页",
                1204f, 132f, 20f, secondary, right = true)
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
            val start = LibraryLayout.start(directory.index)
            for (row in 0 until PAGE) {
                val index = start + row
                val item = entries.getOrNull(index - offset) ?: break
                val active = action == null && index == directory.index
                if (grid) cards.draw(canvas, row, item.name, item.folder, item.torrent, extension(item),
                    thumbnails.image(source, item.id), active)
                else drawRow(canvas, item, 173f + 54 * row, active)
            }
            selected?.let {
                if (grid) {
                    canvas.label(it.name, 76f, 595f, 23f, white, 842f, bold = true)
                    canvas.label(info(it), 1204f, 594f, 20f, secondary, 264f, right = true)
                } else drawDetails(canvas, it)
            }
        }
        text.color = 0x32b4d6ee
        canvas.drawRect(76f, 616f, 1204f, 617f, text)
        when {
            error.isNotEmpty() -> canvas.label(error, 76f, 662f, 23f, 0xffffb783.toInt(), 1100f)
            request == Request.PLAY -> canvas.label("正在等待电脑准备视频…", 76f, 662f, 23f, mint)
            else -> {
                val hint = when {
                    action != null -> "左右  选择操作      确定  执行"
                    grid && directory.index < PAGE -> "方向键  选择      确定  打开      首行按上  切换视图"
                    grid -> "方向键  选择      确定  打开      翻页键  换页"
                    multiple && directory.index < PAGE && total <= PAGE -> "上下  选择      左  切换设备"
                    multiple && directory.index < PAGE -> "上下  选择      左  切换设备      右  下一页"
                    else -> "上下  选择      左右  翻页      首项按上  切换视图"
                }
                canvas.label("$hint      菜单  种子收藏", 76f, 662f, 21f, secondary)
                canvas.label(if (path.size > 1) "返回  上一级" else if (multiple) "返回  设备列表" else "返回  等待投屏",
                    1204f, 662f, 21f, secondary, right = true)
            }
        }
        canvas.restore()
    }

    private fun drawAction(c: Canvas, x: Float, button: Action, label: String) {
        val focused = action == button
        text.color = if (focused) mint else 0x18ffffff
        c.drawRoundRect(x, 46f, x + 160f, 92f, 23f, 23f, text)
        val color = if (focused) ink else white
        if (button == Action.VIEW) {
            text.color = color
            if (grid) {
                for (i in 0..2) {
                    val top = 60f + i * 7f
                    c.drawRoundRect(x + 23f, top, x + 44f, top + 3f, 1f, 1f, text)
                }
            } else {
                for (i in 0..3) {
                    val left = x + 23f + (i % 2) * 11f
                    val top = 59f + (i / 2) * 11f
                    c.drawRoundRect(left, top, left + 8f, top + 8f, 1.5f, 1.5f, text)
                }
            }
        }
        c.label(label, x + if (button == Action.VIEW) 97f else 80f, 76f, 21f, color, center = true, bold = true)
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
        val image = thumbnails.image(source, item.id)
        if (image != null) cards.details(c, image) else {
            text.color = 0x1272f0d2
            c.drawCircle(1035f, 271f, 65f, text)
            drawIcon(c, 1035f, 271f, 3.4f, item.folder, mint, ink)
        }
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
        c.label(info(item), 1035f, 506f, 20f, secondary, 295f, center = true)
        val prompt = when {
            item.folder -> "确定  打开目录"
            item.torrent -> "确定  查看种子"
            else -> "确定  播放视频"
        }
        if (action == null) c.label(prompt, 1035f, 565f, 22f, mint, center = true, bold = true)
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

    private fun extension(item: Entry) =
        if (item.torrent) "BT 种子" else item.name.substringAfterLast('.', "视频").uppercase(Locale.ROOT)

    private fun info(item: Entry) =
        if (item.folder) "文件夹" else extension(item) + "   ·   " + size(item.size)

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
