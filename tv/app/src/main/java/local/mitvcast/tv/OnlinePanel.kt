package local.mitvcast.tv

import android.content.Context
import android.graphics.Canvas
import android.graphics.Paint
import android.graphics.Path
import android.graphics.RadialGradient
import android.graphics.Shader
import android.graphics.Typeface
import android.text.StaticLayout
import android.text.TextPaint
import android.text.TextUtils
import android.view.View

/** Display only. Navigation and playback belong to the controller. */
internal class OnlinePanel(context: Context) : View(context) {
    private companion object {
        const val PAGE = 6
        val controls = Regex("[\\p{Cc}\\p{Cf}]")
        val address = Regex("""(?i)://|//|www\.|[a-z0-9.-]+\.[a-z]{2,}[/#?]|[?&][\w.-]+=""")
        fun label(value: String): String {
            val text = value.take(180).replace(controls, " ").trim()
            return if (address.containsMatchIn(text)) "" else text
        }
    }

    private val pen = TextPaint(Paint.ANTI_ALIAS_FLAG)
    private val mark = context.getDrawable(R.drawable.mark)
    private val broadcast = context.getDrawable(R.drawable.live)
    private val cinema = context.getDrawable(R.drawable.vod)
    private val glow = RadialGradient(0f, 0f, 1f,
        intArrayOf(0xff630b19.toInt(), 0xff360812.toInt(), 0xff190a0f.toInt(), TvStyle.BASE),
        floatArrayOf(0f, .38f, .7f, 1f), Shader.TileMode.CLAMP)
    private val play = Path().apply { moveTo(0f, -10f); lineTo(16f, 0f); lineTo(0f, 10f); close() }

    private var live = false
    private var heading = ""
    private var sourceName = ""
    private var message = ""
    private var actions = emptyList<String>()
    private var focusedAction = -1
    private var selectedRow = 0
    private var first = 0
    private var count = 0
    private var names = emptyList<String>()
    private var group = ""
    private var detail = false

    fun render(live: Boolean, title: String, source: String, rows: List<OnlineEntry>, selected: Int,
               status: String, toolbar: List<String>, action: Int) {
        this.live = live
        heading = label(title).ifBlank { if (live) "电视直播" else "在线影视" }
        sourceName = label(source)
        message = label(status)
        actions = toolbar.take(5).map { label(it) }
        focusedAction = action.takeIf { it in actions.indices } ?: -1
        count = rows.size
        val index = selected.coerceIn(0, maxOf(0, count - 1))
        first = index / PAGE * PAGE
        selectedRow = index - first
        // Keep only the six visible labels. Stream addresses never reach the canvas or accessibility tree.
        names = (first until minOf(first + PAGE, count)).map { i ->
            label(rows[i].title).ifBlank { "节目 ${i + 1}" }
        }
        val entry = rows.getOrNull(index)
        group = label(entry?.group.orEmpty())
        detail = entry?.detail == true
        if (count == 0 && message.isBlank()) {
            message = if (live) "暂无频道，请检查直播订阅。" else "暂无影片，请检查影视订阅。"
        }
        val focus = actions.getOrNull(focusedAction) ?: names.getOrNull(selectedRow)
        contentDescription = listOfNotNull(heading, sourceName, message, focus)
            .filter { it.isNotBlank() }.joinToString("，")
        invalidate()
    }

    override fun onDraw(c: Canvas) {
        val scale = minOf(width / 1280f, height / 720f)
        if (scale <= 0f) return
        c.drawColor(TvStyle.BASE)
        c.save()
        c.translate((width - 1280 * scale) / 2, (height - 720 * scale) / 2)
        c.scale(scale, scale)
        val empty = count == 0
        c.save()
        c.translate(947f, if (empty) 343f else 329f)
        c.scale(if (empty) 525f else 426f, if (empty) 410f else 352f)
        pen.color = TvStyle.WHITE
        pen.shader = glow
        c.drawRect(-1f, -1f, 1f, 1f, pen)
        pen.shader = null
        c.restore()
        c.brand(mark, pen, 68)
        if (sourceName.isNotEmpty()) {
            pen.color = 0x30ffffff
            c.drawRect(246f, 56f, 248f, 80f, pen)
            c.text(sourceName, 267f, 76f, 20f, TvStyle.SOFT, 325f)
        }
        val art = if (live) broadcast else cinema
        art?.apply {
            if (empty) setBounds(657, 161, 1233, 521) else setBounds(730, 174, 1162, 444)
            draw(c)
        }
        if (empty) drawEmpty(c) else drawList(c)
        val keys = when {
            empty && actions.isEmpty() -> "返回  上一级"
            empty -> (if (actions.size > 1) "左右  选择       " else "") + "确定  打开       返回  上一级"
            focusedAction >= 0 -> "左右  选择       确定  打开       下键  回到列表       返回  上一级"
            else -> "上下  选择       " + (if (count > PAGE) "左右  翻页       " else "") +
                "确定  打开       菜单  订阅管理       返回  上一级"
        }
        c.text(keys, 640f, 664f, 19f, TvStyle.SOFT, 1128f, align = Paint.Align.CENTER)
        c.restore()
    }

    private fun drawEmpty(c: Canvas) {
        c.text(heading, 86f, 278f, 49f, TvStyle.WHITE, 541f, bold = true)
        pen.color = TvStyle.SOFT
        pen.textSize = 23f
        pen.textAlign = Paint.Align.LEFT
        pen.typeface = Typeface.DEFAULT
        val paragraph = StaticLayout.Builder.obtain(message, 0, message.length, pen, 526)
            .setMaxLines(3).setEllipsize(TextUtils.TruncateAt.END).setLineSpacing(6f, 1f)
            .setIncludePad(false).build()
        c.save()
        c.translate(88f, 308f)
        paragraph.draw(c)
        c.restore()
        drawActions(c, empty = true)
    }

    private fun drawActions(c: Canvas, empty: Boolean) {
        val h = if (empty) 58f else 48f
        val top = if (empty) 446f else 44f
        val size = if (empty) 23f else 21f
        val gap = if (empty) 16f else 10f
        pen.textSize = size
        pen.typeface = Typeface.DEFAULT_BOLD
        val widths = actions.map {
            if (empty) (pen.measureText(it) + 66f).coerceIn(142f, 202f)
            else (pen.measureText(it) + 43f).coerceIn(99f, 140f)
        }
        var x = if (empty) 88f else 1204f - widths.sum() - gap * (widths.size - 1)
        for ((i, name) in actions.withIndex()) {
            val active = focusedAction == i
            val w = widths[i]
            pen.color = if (active) TvStyle.WHITE else 0xff252528.toInt()
            c.drawRoundRect(x, top, x + w, top + h, 9f, 9f, pen)
            c.text(name, x + w / 2, top + h / 2 + size * .35f, size,
                if (active) TvStyle.INK else TvStyle.WHITE, w - 24f, active, Paint.Align.CENTER)
            x += w + gap
        }
    }

    private fun drawList(c: Canvas) {
        drawActions(c, empty = false)
        c.text(heading, 76f, 159f, 36f, TvStyle.WHITE, 440f, bold = true)
        c.text("${first / PAGE + 1} / ${(count + PAGE - 1) / PAGE}", 639f, 158f,
            20f, TvStyle.SOFT, 110f, align = Paint.Align.RIGHT)
        if (message.isNotBlank()) c.text(message, 1204f, 158f, 19f, TvStyle.SOFT, 500f, align = Paint.Align.RIGHT)
        for ((i, name) in names.withIndex()) {
            val y = 186f + 72f * i
            val current = selectedRow == i
            val active = current && focusedAction == -1
            if (current) {
                pen.color = if (active) TvStyle.WHITE else TvStyle.PANEL
                c.drawRoundRect(76f, y, 642f, y + 64f, 9f, 9f, pen)
            }
            c.text((first + i + 1).toString().padStart(2, '0'), 98f, y + 39f, 19f,
                if (current) TvStyle.ACCENT else TvStyle.SOFT, 47f, bold = current)
            c.text(name, 157f, y + 40f, 23f, if (active) TvStyle.INK else TvStyle.WHITE, 458f, active)
        }
        val subtitle = group.ifBlank { if (live) "直播频道" else if (detail) "剧集" else "在线视频" }
        c.text(subtitle, 946f, 477f, 19f, TvStyle.SOFT, 480f, align = Paint.Align.CENTER)
        c.text(names[selectedRow], 946f, 525f, 31f, TvStyle.WHITE, 504f, true, Paint.Align.CENTER)
        val prompt = if (detail) "确定选集" else "确定播放"
        c.save()
        c.translate(884f, 579f)
        pen.color = TvStyle.ACCENT
        if (detail) {
            for (i in -1..1) {
                val y = i * 7f
                c.drawRoundRect(-3f, y - 1.6f, 17f, y + 1.6f, 1.6f, 1.6f, pen)
            }
        } else c.drawPath(play, pen)
        c.text(prompt, 30f, 8f, 22f, TvStyle.WHITE, 110f)
        c.restore()
    }

    private fun Canvas.text(value: String, x: Float, y: Float, size: Float, color: Int,
                            limit: Float, bold: Boolean = false, align: Paint.Align = Paint.Align.LEFT) {
        pen.textSize = size
        pen.typeface = if (bold) Typeface.DEFAULT_BOLD else Typeface.DEFAULT
        pen.color = color
        pen.textAlign = align
        drawText(TextUtils.ellipsize(value, pen, limit, TextUtils.TruncateAt.MIDDLE).toString(), x, y, pen)
    }
}
