package local.mitvcast.tv

import android.content.Context
import android.graphics.Canvas
import android.graphics.LinearGradient
import android.graphics.Paint
import android.graphics.Shader
import android.graphics.Typeface
import android.text.TextPaint
import android.text.TextUtils
import android.view.View

internal class DevicePicker(
    context: Context,
    private val devices: LibrarySwitcher,
    private val status: (LibrarySource) -> String
) : View(context) {
    companion object { const val PAGE = 2 }

    private val pen = TextPaint(Paint.ANTI_ALIAS_FLAG)
    private val icon = context.getDrawable(R.drawable.ic_launcher)
    private val white = 0xfff5f9ff.toInt()
    private val mint = 0xff72f0d2.toInt()
    private val muted = 0xffb6c6dc.toInt()
    private val ink = 0xff0b293c.toInt()
    private val background = LinearGradient(0f, 0f, 1200f, 720f,
        0xff121e35.toInt(), 0xff060d1c.toInt(), Shader.TileMode.CLAMP)
    private val highlight = LinearGradient(0f, 0f, 548f, 352f,
        0xff99ffda.toInt(), 0xff57d9ce.toInt(), Shader.TileMode.CLAMP)

    fun refresh() {
        contentDescription = devices.focused?.let { "选择电脑，${it.device}，${it.platform}，${it.peer}，共享目录 ${it.root}" }
        invalidate()
    }

    override fun onDraw(c: Canvas) {
        val scale = minOf(width / 1280f, height / 720f)
        if (scale <= 0f) return
        c.save()
        c.translate((width - 1280 * scale) / 2, (height - 720 * scale) / 2)
        c.scale(scale, scale)
        pen.color = white
        pen.shader = background
        c.drawPaint(pen)
        pen.shader = null
        icon?.apply { setBounds(72, 45, 118, 91); draw(c) }
        c.label("MiTVCast", 132f, 79f, 30f, white, bold = true)
        c.label("媒体库", 300f, 78f, 26f, mint, bold = true)
        val list = devices.sources
        val page = list.indexOf(devices.focused).coerceAtLeast(0) / PAGE
        c.label("${list.size} 台电脑在线", 1204f, 77f, 22f, mint, right = true)
        c.label("选择电脑", 75f, 177f, 40f, white, bold = true)
        if (list.size > PAGE) {
            c.label("${page + 1} / ${(list.size + PAGE - 1) / PAGE} 页", 1204f, 175f, 22f, muted, right = true)
        }
        for (i in 0 until PAGE) {
            val source = list.getOrNull(page * PAGE + i) ?: break
            c.save()
            c.translate(76f + i * 580f, 218f)
            card(c, source, devices.focused === source)
            c.restore()
        }
        pen.color = 0x32b4d6ee
        c.drawRect(76f, 616f, 1204f, 617f, pen)
        c.label("方向键  选择      确定  打开目录      菜单  种子收藏", 76f, 662f, 21f, muted)
        c.label("返回  等待投屏", 1204f, 662f, 21f, muted, right = true)
        c.restore()
    }

    private fun card(c: Canvas, source: LibrarySource, focused: Boolean) {
        val main = if (focused) ink else white
        val secondary = if (focused) 0xff215361.toInt() else muted
        val accent = if (focused) ink else mint
        pen.color = if (focused) white else 0xff1b293f.toInt()
        if (focused) pen.shader = highlight
        c.drawRoundRect(0f, 0f, 548f, 352f, 26f, 26f, pen)
        pen.shader = null
        pen.color = accent
        pen.style = Paint.Style.STROKE
        pen.strokeWidth = 4f
        c.drawRoundRect(38f, 45f, 103f, 88f, 5f, 5f, pen)
        pen.style = Paint.Style.FILL
        c.drawRect(67f, 89f, 74f, 99f, pen)
        c.drawRoundRect(50f, 98f, 91f, 102f, 2f, 2f, pen)
        c.label(source.device, 134f, 70f, 30f, main, 380f, bold = true)
        val info = if (source.supportsRequests) "${source.platform}    ·    ${source.peer}" else "旧版电脑客户端"
        c.label(info, 135f, 106f, 20f, secondary, 380f)
        pen.color = if (focused) 0x30215361 else 0x30b4d6ee
        c.drawRect(36f, 143f, 512f, 144f, pen)
        c.label("共享目录", 36f, 194f, 20f, secondary)
        c.label(source.root, 35f, 245f, 34f, main, 474f, bold = true)
        c.label(status(source), 37f, 307f, 21f, secondary, 397f)
        pen.color = accent
        c.drawCircle(486f, 298f, 22f, pen)
        pen.color = if (focused) mint else ink
        pen.strokeWidth = 3f
        c.drawLine(482f, 290f, 490f, 298f, pen)
        c.drawLine(490f, 298f, 482f, 306f, pen)
    }

    private fun Canvas.label(value: String, x: Float, y: Float, size: Float, color: Int,
                             maxWidth: Float = 1128f, bold: Boolean = false, right: Boolean = false) {
        pen.color = color
        pen.textSize = size
        pen.typeface = if (bold) Typeface.DEFAULT_BOLD else Typeface.DEFAULT
        pen.textAlign = if (right) Paint.Align.RIGHT else Paint.Align.LEFT
        drawText(TextUtils.ellipsize(value, pen, maxWidth, TextUtils.TruncateAt.END).toString(), x, y, pen)
    }
}
