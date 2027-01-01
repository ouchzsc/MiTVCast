package local.mitvcast.tv

import android.content.Context
import android.graphics.Canvas
import android.graphics.LinearGradient
import android.graphics.Paint
import android.graphics.Path
import android.graphics.RadialGradient
import android.graphics.Shader
import android.graphics.Typeface
import android.os.SystemClock
import android.text.Layout
import android.text.StaticLayout
import android.text.TextPaint
import android.text.TextUtils
import android.view.KeyEvent
import android.view.View
import java.util.Locale

internal data class TorrentVideo(val index: Int, val name: String, val size: Long, val progressKey: String)
internal data class SavedTorrent(val id: String, val name: String)

/** Reading a seed and opening a favorite never start the download. Only a video row can do that. */
internal class TorrentView(
    context: Context,
    private val progress: (String) -> Long,
    private val onPlay: (TorrentVideo) -> Unit,
    private val onFavorite: () -> Unit,
    private val onOpen: (String) -> Unit,
    private val onDelete: (String) -> Unit
) : View(context) {
    private companion object {
        const val ROWS = 6
        const val NOTICE = "按确定播放后，BT 节点可见公网 IP。公开种子的 HTTP 源可见 IP 和种子内文件路径。仅播放有权访问的内容。"
        const val MINT = 0xff72f0d2.toInt()
        const val WHITE = 0xfff5f9ff.toInt()
        const val SOFT = 0xffb6c6dc.toInt()
        const val INK = 0xff0b293c.toInt()
        const val AMBER = 0xffffc18a.toInt()
    }
    private enum class Mode { LOADING, FAILED, DETAILS, FAVORITES }

    private var mode = Mode.LOADING
    private var title = ""
    private var files: List<TorrentVideo> = emptyList()
    private var shelf: List<SavedTorrent> = emptyList()
    private var saved = false
    private var shelfIndex = 0
    private var index = 0
    private var actionFocused = false
    private var confirming = false
    private val inShelf get() = mode == Mode.FAVORITES
    private val count get() = if (inShelf) shelf.size else files.size
    private val action get() = if (confirming) "确认移除" else if (inShelf || saved) "移出收藏" else "收藏种子"

    fun details(name: String, videos: List<TorrentVideo>, saved: Boolean) {
        files = videos
        this.saved = saved
        show(Mode.DETAILS, clean(name))
    }

    fun favoriteChanged(saved: Boolean) {
        this.saved = saved
        update()
    }

    fun favorites(items: List<SavedTorrent>) {
        val last = shelf.getOrNull(shelfIndex)?.id
        shelf = items
        val found = items.indexOfFirst { it.id == last }
        shelfIndex = if (found >= 0) found else shelfIndex.coerceAtMost((items.size - 1).coerceAtLeast(0))
        show(Mode.FAVORITES, "这台电视上的种子", shelfIndex)
    }

    fun loading() = show(Mode.LOADING, "正在读取种子…")
    fun fail(message: String) = show(Mode.FAILED, clean(message))

    private fun show(next: Mode, heading: String, selection: Int = 0) {
        mode = next
        title = heading
        index = selection
        if (next != Mode.DETAILS) files = emptyList()
        actionFocused = false
        confirming = false
        update()
    }

    private fun rowName(i: Int) = clean(if (inShelf) shelf[i].name else files[i].name)

    private fun resumeAt(i: Int): String? = if (inShelf) null else
        progress(files[i].progressKey).takeIf { it > 0 }?.let { playbackTime(it) }

    private fun update() {
        contentDescription = when {
            mode == Mode.LOADING || mode == Mode.FAILED -> title
            count == 0 -> if (inShelf) "还没有收藏种子" else "种子里没有可播放的视频"
            actionFocused -> action + "  " + if (inShelf) rowName(index) else title
            inShelf -> "打开 " + rowName(index)
            else -> (resumeAt(index)?.let { "从 $it 继续播放 " } ?: "播放 ") + rowName(index) + "。 " + NOTICE
        }
        invalidate()
    }

    fun keyDown(key: Int, first: Boolean): Boolean {
        if (key == KeyEvent.KEYCODE_BACK) return false
        val ok = key == KeyEvent.KEYCODE_DPAD_CENTER || key == KeyEvent.KEYCODE_ENTER ||
            key == KeyEvent.KEYCODE_NUMPAD_ENTER
        if (count == 0) return ok
        if (ok) {
            if (!first) return true
            when {
                !actionFocused && inShelf -> onOpen(shelf[index].id)
                !actionFocused -> onPlay(files[index])
                !inShelf -> onFavorite()
                !confirming -> { confirming = true; update() }
                else -> {
                    confirming = false
                    onDelete(shelf[index].id)
                    update()
                }
            }
            return true
        }
        when (key) {
            KeyEvent.KEYCODE_MENU -> if (first) actionFocused = !actionFocused
            KeyEvent.KEYCODE_DPAD_UP, KeyEvent.KEYCODE_DPAD_DOWN -> {
                val step = if (key == KeyEvent.KEYCODE_DPAD_UP) -1 else 1
                if (!actionFocused && index + step in 0 until count) index += step
                else actionFocused = !actionFocused
            }
            KeyEvent.KEYCODE_DPAD_LEFT, KeyEvent.KEYCODE_PAGE_UP,
            KeyEvent.KEYCODE_DPAD_RIGHT, KeyEvent.KEYCODE_PAGE_DOWN -> {
                val previous = key == KeyEvent.KEYCODE_DPAD_LEFT || key == KeyEvent.KEYCODE_PAGE_UP
                val target = (index / ROWS + if (previous) -1 else 1) * ROWS
                if (!actionFocused && target in 0 until count) index = target
                actionFocused = false
            }
            else -> return false
        }
        if (inShelf) shelfIndex = index
        confirming = false
        update()
        return true
    }

    private val text = TextPaint(Paint.ANTI_ALIAS_FLAG)
    private val icon = context.getDrawable(R.drawable.ic_launcher)
    private val background = LinearGradient(0f, 0f, 1200f, 720f, 0xff121e35.toInt(),
        0xff060d1c.toInt(), Shader.TileMode.CLAMP)
    private val glow = RadialGradient(1030f, 320f, 470f, 0x2926ecc0, 0x0026ecc0, Shader.TileMode.CLAMP)
    private val selection = LinearGradient(76f, 0f, 830f, 0f, 0xff99ffda.toInt(),
        0xff57d9ce.toInt(), Shader.TileMode.CLAMP)
    private val play = Path().apply {
        moveTo(-4f, -7f); lineTo(7f, 0f); lineTo(-4f, 7f); close()
    }
    private val bookmark = Path().apply {
        moveTo(-7f, -9f); lineTo(7f, -9f); lineTo(7f, 9f); lineTo(0f, 4f); lineTo(-7f, 9f); close()
    }

    override fun onDraw(c: Canvas) {
        val scale = minOf(width / 1280f, height / 720f)
        if (scale <= 0f) return
        c.save()
        c.translate((width - 1280 * scale) / 2, (height - 720 * scale) / 2)
        c.scale(scale, scale)
        text.color = WHITE
        text.shader = background
        c.drawPaint(text)
        text.shader = glow
        c.drawPaint(text)
        text.shader = null
        icon?.apply { setBounds(72, 45, 118, 91); draw(c) }
        c.label("MiTVCast", 132f, 79f, 30f, WHITE, bold = true)
        c.label(if (inShelf) "种子收藏" else "BT 点播", 300f, 78f, 26f, MINT, bold = true)
        if (count == 0) {
            drawStatus(c)
        } else {
            drawList(c)
            drawDetails(c)
            val hint = when {
                confirming -> "再按一次确定键移出收藏，方向键取消。电脑上的种子文件会保留。"
                inShelf -> "电视只收藏种子文件。打开后选择视频，即可联网播放。"
                else -> NOTICE
            }
            c.label(hint, 76f, 571f, 22f, if (inShelf && !confirming) SOFT else AMBER, 1128f)
            c.label("上下  选择      左右  翻页      菜单  " + if (inShelf) "管理收藏" else "收藏选项",
                76f, 662f, 21f, SOFT)
        }
        text.color = 0x32b4d6ee
        c.drawRect(76f, 616f, 1204f, 617f, text)
        c.label("返回  上一级", 1204f, 662f, 21f, SOFT, align = Paint.Align.RIGHT)
        c.restore()
    }

    private fun drawStatus(c: Canvas) {
        val heading = when (mode) {
            Mode.LOADING -> title
            Mode.FAILED -> "无法打开种子"
            Mode.DETAILS -> "种子里没有可播放的视频"
            Mode.FAVORITES -> "还没有收藏种子"
        }
        c.label(heading, 640f, 360f, 36f, WHITE, 1080f, Paint.Align.CENTER, true)
        if (mode == Mode.LOADING) {
            text.color = MINT
            text.style = Paint.Style.STROKE
            text.strokeWidth = 5f
            c.drawArc(617f, 247f, 663f, 293f, (SystemClock.uptimeMillis() % 1200) * .3f, 245f, false, text)
            text.style = Paint.Style.FILL
            if (isShown) postInvalidateDelayed(50)
        } else {
            val hint = when (mode) {
                Mode.FAILED -> title
                Mode.FAVORITES -> "从共享目录打开 .torrent 文件，按菜单键选择「收藏种子」。"
                else -> "按返回键选择其他种子。"
            }
            c.label(hint, 640f, 418f, 23f, if (mode == Mode.FAILED) AMBER else SOFT, 1080f, Paint.Align.CENTER)
        }
    }

    private fun drawList(c: Canvas) {
        text.color = if (confirming) AMBER else if (actionFocused) MINT else 0x18ffffff
        c.drawRoundRect(1039f, 46f, 1204f, 92f, 23f, 23f, text)
        c.label(action, 1121f, 77f, 22f, if (actionFocused) INK else WHITE, 154f, Paint.Align.CENTER, true)
        c.label(title, 76f, 145f, 25f, WHITE, 845f)
        val page = index / ROWS
        c.label("共 $count 项     ${page + 1} / ${(count - 1) / ROWS + 1} 页", 1204f, 144f,
            21f, SOFT, 275f, Paint.Align.RIGHT)
        val start = page * ROWS
        for (i in start until minOf(count, start + ROWS)) {
            val top = 173f + (i - start) * 58f
            val focused = i == index && !actionFocused
            text.color = if (focused) MINT else if (i == index) 0x306bfad9 else 0x0dffffff
            if (focused) text.shader = selection
            c.drawRoundRect(76f, top, 832f, top + 51f, 12f, 12f, text)
            text.shader = null
            drawSymbol(c, 110f, top + 26f, 1f, if (focused) INK else MINT)
            c.label(rowName(i), 138f, top + 34f, 23f, if (focused) INK else WHITE, 547f, bold = focused)
            val resume = resumeAt(i)
            val trailing = if (inShelf) "›" else resume?.let { "▶  $it" } ?: size(files[i].size)
            c.label(trailing, 806f, top + 33f, if (inShelf) 27f else 18f,
                if (focused) INK else if (resume != null) MINT else SOFT, 116f, Paint.Align.RIGHT)
        }
    }

    private fun drawDetails(c: Canvas) {
        text.color = 0x0fffffff
        c.drawRoundRect(855f, 173f, 1204f, 514f, 23f, 23f, text)
        text.color = 0x1772f0d2
        c.drawCircle(1030f, 244f, 43f, text)
        drawSymbol(c, 1030f, 244f, 2.3f, MINT)
        text.color = WHITE
        text.typeface = Typeface.DEFAULT_BOLD
        text.textAlign = Paint.Align.LEFT
        text.textSize = 22f
        val lines = StaticLayout.Builder.obtain(rowName(index), 0, rowName(index).length, text, 296)
            .setAlignment(Layout.Alignment.ALIGN_CENTER).setIncludePad(false)
            .setMaxLines(4).setEllipsize(TextUtils.TruncateAt.END).build()
        c.save()
        c.translate(882f, 352f - lines.height / 2)
        lines.draw(c)
        c.restore()
        val info = if (inShelf) "已收藏的种子" else {
            val format = rowName(index).substringAfterLast('.', "视频").uppercase(Locale.ROOT)
            format + "   ·   " + size(files[index].size)
        }
        c.label(info, 1030f, 432f, 19f, SOFT, 300f, Paint.Align.CENTER)
        val verb = when {
            actionFocused -> action
            inShelf -> "查看视频"
            else -> resumeAt(index)?.let { "从 $it 继续" } ?: "边下边播"
        }
        c.label("确定  $verb", 1030f, 479f, 22f, if (confirming) AMBER else MINT, 300f, Paint.Align.CENTER, true)
    }

    private fun drawSymbol(c: Canvas, x: Float, y: Float, scale: Float, color: Int) {
        c.save()
        c.translate(x, y)
        c.scale(scale, scale)
        text.color = color
        c.drawPath(if (inShelf) bookmark else play, text)
        c.restore()
    }

    private fun Canvas.label(value: String, x: Float, y: Float, size: Float, color: Int,
                             maxWidth: Float = 1280f, align: Paint.Align = Paint.Align.LEFT,
                             bold: Boolean = false) {
        text.color = color
        text.textSize = size
        text.typeface = if (bold) Typeface.DEFAULT_BOLD else Typeface.DEFAULT
        text.textAlign = align
        drawText(TextUtils.ellipsize(value, text, maxWidth, TextUtils.TruncateAt.MIDDLE).toString(), x, y, text)
    }

    private fun clean(value: String): String = value.take(512).map {
        if (it.isISOControl() || it in '\u202a'..'\u202e' || it in '\u2066'..'\u2069') ' ' else it
    }.joinToString("").trim().ifEmpty { "未命名" }

    private fun size(bytes: Long): String = when {
        bytes >= 1_000_000_000 -> String.format(Locale.US, "%.2f GB", bytes / 1e9)
        bytes >= 1_000_000 -> String.format(Locale.US, "%.1f MB", bytes / 1e6)
        bytes >= 1000 -> String.format(Locale.US, "%.0f KB", bytes / 1e3)
        else -> "$bytes B"
    }
}
