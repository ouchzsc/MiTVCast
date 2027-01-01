package local.mitvcast.tv

import android.content.Context
import android.graphics.Canvas
import android.graphics.Paint
import android.graphics.Typeface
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
    private val switchDevice: () -> Unit,
    private val statusChanged: () -> Unit
) : View(context) {
    private companion object {
        const val BATCH = 32
    }
    private data class Directory(val id: String, val name: String, val series: Boolean = false, var index: Int = 0)
    private data class Entry(val id: String, val name: String, val folder: Boolean, val size: Long,
                             val episodes: Int?, val caption: String) {
        val series get() = episodes != null && episodes > 0
        val art get() = !folder || episodes != null
        val badge get() = when {
            series -> "$episodes 集"
            episodes != null -> "合集"
            folder -> "目录"
            else -> null
        }
        val verb get() = if (series) "选集" else if (folder) "打开" else "播放"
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

    val backdropId: String?
        get() = selected?.takeIf { grid && request == null && it.art }?.id

    fun imageIds(): List<String> {
        if (request != null || entries.isEmpty() || !source.thumbnails) return emptyList()
        val first = LibraryLayout.start(directory.index) - offset
        val visible = entries.drop(first.coerceAtLeast(0)).take(PAGE)
        return (listOfNotNull(selected) + visible).filter { it.art }.map { it.id }.distinct()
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
        val series = directory.name.takeIf { directory.series }
        val showSeason = series != null && (count > BATCH || (0 until items.length()).mapNotNull {
            LibraryCaption.season(items.getJSONObject(it).getString("name"))
        }.distinct().size > 1)
        entries = List(items.length()) { index ->
            val item = items.getJSONObject(index)
            val folder = item.getBoolean("folder")
            val name = item.getString("name")
            Entry(item.getString("id"), name, folder, item.optLong("size", 0),
                item.optInt("episodes", -1).takeIf { it >= 0 && folder },
                LibraryCaption.title(name, folder, series, showSeason))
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
            path.add(Directory(entry.id, entry.name, entry.series))
            fetch()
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

    private val text = TextPaint(Paint.ANTI_ALIAS_FLAG)
    private val cards = LibraryCards()
    private val mark = context.getDrawable(R.drawable.mark)
    override fun onDraw(canvas: Canvas) {
        val scale = minOf(width / 1280f, height / 720f)
        if (scale <= 0f) return
        canvas.save()
        canvas.translate((width - 1280 * scale) / 2, (height - 720 * scale) / 2)
        canvas.scale(scale, scale)
        val focus = selected
        val hero = grid && focus != null
        val device = if (source.supportsRequests || multiple) source.device else "共享视频"
        if (hero) {
            cards.backdrop(canvas, thumbnails.backdrop(source, focus.id))
            canvas.brand(mark, text, 67)
            canvas.label(device, 268f, 75f, 22f, TvStyle.SOFT, if (multiple) 400f else 564f)
        } else canvas.libraryHeader(mark, text, device, if (multiple) 404f else 580f)
        drawAction(canvas, if (multiple) 692f else 868f, Action.VIEW, viewLabel)
        if (multiple) drawAction(canvas, 868f, Action.SWITCH, "切换设备")
        drawAction(canvas, 1044f, Action.REFRESH, "刷新目录")

        val crumbs = path.joinToString("   ›   ") { it.name }
        val line = if (hero) 307f else 135f
        val heading = if (directory.series) "$crumbs   ›   选集" else crumbs
        canvas.label(heading, 76f, line, 22f, TvStyle.WHITE, 848f, startEllipsis = true, bold = true)
        if (total > 0) {
            val number = directory.index / PAGE + 1
            val pages = (total - 1) / PAGE + 1
            val page = if (pages > 1) "      $number / $pages 页" else ""
            canvas.label("共 $total 项$page", 1204f, line, 19f, TvStyle.SOFT, right = true)
        }
        if (focus == null) {
            val empty = when {
                request == Request.BROWSE -> "正在读取片库…"
                error.isNotEmpty() -> "无法打开片库"
                else -> "这里还没有视频"
            }
            canvas.label(empty, 640f, 367f, 34f, TvStyle.WHITE, center = true, bold = true)
            if (request == null) canvas.label("按确定键刷新，或按返回键离开", 640f, 419f, 23f,
                TvStyle.SOFT, center = true)
        } else {
            if (grid) drawHero(canvas, focus) else drawDetails(canvas, focus)
            val start = LibraryLayout.start(directory.index)
            for (row in 0 until PAGE) {
                val index = start + row
                val item = entries.getOrNull(index - offset) ?: break
                val active = action == null && index == directory.index
                if (grid) cards.tile(canvas, row, item.caption, item.folder, item.badge,
                    thumbnails.image(source, item.id), active)
                else drawRow(canvas, item, 157f + 63 * row, active)
            }
        }
        drawFooter(canvas)
        canvas.restore()
    }

    private fun drawHero(c: Canvas, item: Entry) {
        text.color = TvStyle.ACCENT
        c.drawRect(77f, 111f, 81f, 128f, text)
        c.label(info(item), 94f, 127f, 18f, TvStyle.WHITE, 630f, bold = true)
        text.typeface = Typeface.DEFAULT_BOLD
        text.textSize = 46f
        val font = if (text.measureText(item.caption) > 710f) 34f else 46f
        c.label(item.caption, 74f, 188f, font, TvStyle.WHITE, 720f, bold = true)
        cards.prompt(c, 76f, 212f, item.folder, item.verb, action == null)
    }

    private fun drawFooter(c: Canvas) {
        when {
            error.isNotEmpty() -> c.label(error, 76f, 688f, 21f, TvStyle.WARNING, 1128f)
            request == Request.PLAY -> c.label("正在准备播放…", 76f, 688f, 21f, TvStyle.WHITE)
            request == Request.BROWSE -> Unit
            else -> {
                val hint = when {
                    action != null -> "左右  选择操作      确定  执行"
                    grid && directory.index < PAGE -> "方向键  选择      确定  ${selected?.verb}      首行按上  更多操作"
                    grid -> "方向键  选择      确定  ${selected?.verb}      翻页键  换页"
                    multiple && directory.index < PAGE && total <= PAGE -> "上下  选择      左  切换设备"
                    multiple && directory.index < PAGE -> "上下  选择      左  切换设备      右  下一页"
                    else -> "上下  选择      左右  翻页      首项按上  更多操作"
                }
                c.label(hint, 76f, 689f, 19f, TvStyle.SOFT, 860f)
                c.label(if (path.size > 1) "返回  上一级" else "返回  设备列表",
                    1204f, 689f, 19f, TvStyle.SOFT, right = true)
            }
        }
    }

    private fun drawRow(c: Canvas, item: Entry, top: Float, active: Boolean) {
        if (active) {
            text.color = TvStyle.WHITE
            c.drawRoundRect(76f, top, 730f, top + 57f, 7f, 7f, text)
        }
        val color = if (active) TvStyle.INK else TvStyle.WHITE
        cards.rowImage(c, 82f, top + 5f, thumbnails.image(source, item.id), item.folder)
        c.label(item.caption, 184f, top + 36f, 21f, color, 407f, bold = active)
        c.label(item.badge ?: format(item), 711f, top + 35f, 17f,
            if (active) TvStyle.INK else TvStyle.SOFT, 110f, right = true)
    }

    private fun drawDetails(c: Canvas, item: Entry) {
        cards.poster(c, thumbnails.image(source, item.id), item.folder)
        c.label(info(item), 765f, 455f, 20f, TvStyle.SOFT, 438f)
        text.color = TvStyle.WHITE
        text.textSize = 26f
        text.typeface = Typeface.DEFAULT_BOLD
        text.textAlign = Paint.Align.LEFT
        val lines = android.text.StaticLayout.Builder.obtain(item.caption, 0, item.caption.length, text, 439)
            .setIncludePad(false).setMaxLines(3).setEllipsize(TextUtils.TruncateAt.END).build()
        c.save()
        c.translate(765f, 477f)
        lines.draw(c)
        c.restore()
        cards.prompt(c, 765f, 604f, item.folder, item.verb, action == null)
    }

    private fun format(item: Entry) = item.name.substringAfterLast('.', "视频").uppercase(Locale.ROOT)

    private fun info(item: Entry) = when {
        item.series -> "剧集   ·   ${item.episodes} 集"
        item.folder -> item.badge ?: "目录"
        else -> format(item) + "   ·   " + size(item.size)
    }

    private fun drawAction(c: Canvas, x: Float, button: Action, label: String) {
        val focused = action == button
        text.color = if (focused) TvStyle.WHITE else 0x9909090b.toInt()
        c.drawRoundRect(x, 46f, x + 160f, 92f, 8f, 8f, text)
        val color = if (focused) TvStyle.INK else TvStyle.WHITE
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
