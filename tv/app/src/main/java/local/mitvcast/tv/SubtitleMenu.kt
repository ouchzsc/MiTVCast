package local.mitvcast.tv

import android.content.Context
import android.graphics.Canvas
import android.graphics.Paint
import android.graphics.Typeface
import android.text.TextPaint
import android.text.TextUtils
import android.view.KeyEvent
import android.view.View

/** Directional remote menu. Row zero is always the explicit off option. */
internal class SubtitleMenu(context: Context) : View(context) {
    private val paint = TextPaint(Paint.ANTI_ALIAS_FLAG)
    private var rows = emptyList<String>()
    private var focus = 0
    private var selected = 0
    private val pageSize = 8
    val opened get() = visibility == VISIBLE

    init { visibility = GONE }

    fun reset(names: List<String>) {
        close()
        rows = listOf("关闭字幕") + names
    }

    fun open(index: Int) {
        if (rows.size <= 1) return
        selected = index + 1
        focus = selected
        visibility = VISIBLE
        refresh()
    }

    private fun refresh() {
        contentDescription = "字幕，" + rows[focus] + if (focus == selected) "，已选中" else "，确定选择"
        invalidate()
    }

    fun close() {
        visibility = GONE
        contentDescription = null
    }

    fun key(key: Int, first: Boolean, choose: (Int) -> Unit): Boolean {
        if (!opened) return false
        val delta = when (key) {
            KeyEvent.KEYCODE_DPAD_UP -> -1
            KeyEvent.KEYCODE_DPAD_DOWN -> 1
            KeyEvent.KEYCODE_DPAD_LEFT, KeyEvent.KEYCODE_PAGE_UP -> -pageSize
            KeyEvent.KEYCODE_DPAD_RIGHT, KeyEvent.KEYCODE_PAGE_DOWN -> pageSize
            KeyEvent.KEYCODE_DPAD_CENTER, KeyEvent.KEYCODE_ENTER, KeyEvent.KEYCODE_NUMPAD_ENTER -> {
                if (first) { choose(focus - 1); close() }
                return true
            }
            KeyEvent.KEYCODE_CAPTIONS, KeyEvent.KEYCODE_MENU, KeyEvent.KEYCODE_MEDIA_PREVIOUS -> { if (first) close(); return true }
            else -> return false
        }
        focus = (focus + delta).coerceIn(rows.indices)
        refresh()
        return true
    }

    override fun onDraw(c: Canvas) {
        val scale = minOf(width / 1280f, height / 720f)
        if (scale <= 0f) return
        c.save()
        c.translate((width - 1280 * scale) / 2, (height - 720 * scale) / 2)
        c.scale(scale, scale)
        paint.color = 0xf5111114.toInt()
        c.drawRoundRect(792f, 58f, 1216f, 662f, 18f, 18f, paint)
        c.label("字幕", 828f, 121f, 32f, TvStyle.WHITE, true)
        val first = (focus - 3).coerceIn(0, (rows.size - pageSize).coerceAtLeast(0))
        c.label("${focus + 1} / ${rows.size}", 1076f, 119f, 20f, TvStyle.SOFT)
        for (i in first until minOf(rows.size, first + pageSize)) {
            val y = 151f + (i - first) * 55f
            if (i == focus) {
                paint.color = TvStyle.WHITE
                c.drawRoundRect(811f, y, 1197f, y + 51, 8f, 8f, paint)
            }
            if (i == selected) {
                paint.color = TvStyle.ACCENT
                c.drawCircle(836f, y + 25, 6f, paint)
            }
            c.label(rows[i], 858f, y + 34, 22f, if (i == focus) TvStyle.INK else TvStyle.WHITE, i == focus)
        }
        val help = if (rows.size > pageSize) "上下选择    左右翻页    确定切换" else "上下选择    确定切换    返回取消"
        c.label(help, 827f, 627f, 20f, TvStyle.SOFT)
        c.restore()
    }

    private fun Canvas.label(text: String, x: Float, y: Float, size: Float, color: Int, bold: Boolean = false) {
        paint.color = color
        paint.textSize = size
        paint.typeface = if (bold) Typeface.DEFAULT_BOLD else Typeface.DEFAULT
        drawText(TextUtils.ellipsize(text, paint, 1185f - x, TextUtils.TruncateAt.END).toString(), x, y, paint)
    }
}
