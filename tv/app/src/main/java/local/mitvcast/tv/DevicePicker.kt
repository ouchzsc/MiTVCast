package local.mitvcast.tv

import android.content.Context
import android.graphics.Canvas
import android.graphics.Paint
import android.graphics.Typeface
import android.os.Build
import android.provider.Settings
import android.text.TextPaint
import android.text.TextUtils
import android.view.View

/** Hardware and labels share a baseline in a 1280 × 720 safe area. */
internal class DevicePicker(
    context: Context,
    private val devices: LibrarySwitcher,
    private val status: (LibrarySource) -> String
) : View(context) {
    companion object { const val PAGE = 3 }

    private val pen = TextPaint(Paint.ANTI_ALIAS_FLAG)
    private val mark = context.getDrawable(R.drawable.mark)
    private val pc = context.getDrawable(R.drawable.win)
    private val laptop = context.getDrawable(R.drawable.mac)
    private val television = context.getDrawable(R.drawable.tv)
    // Use the TV's friendly name locally. Keep the discovery name and identity unchanged.
    private val model = if (Build.VERSION.SDK_INT >= 25) {
        runCatching { Settings.Global.getString(context.contentResolver, Settings.Global.DEVICE_NAME) }
            .getOrNull()?.trim()?.takeIf { it.isNotEmpty() } ?: Build.MODEL
    } else Build.MODEL

    fun refresh() {
        contentDescription = devices.focused?.let {
            "选择设备，${it.device}，${it.platform}，共享目录 ${it.root}，确定打开"
        } ?: "选择设备，$model，本机，确定查看接收地址"
        invalidate()
    }

    override fun onDraw(c: Canvas) {
        val scale = minOf(width / 1280f, height / 720f)
        if (scale <= 0f) return
        c.drawColor(TvStyle.BASE)
        c.save()
        c.translate((width - 1280 * scale) / 2, (height - 720 * scale) / 2)
        c.scale(scale, scale)
        c.brand(mark, pen)
        c.label(model, 1204f, 61f, 20f, TvStyle.SOFT, 585f, align = Paint.Align.RIGHT)
        c.label("选择设备", 640f, 183f, 43f, TvStyle.WHITE, bold = true)

        val list = devices.sources
        val page = devices.focusedIndex / PAGE
        val start = page * PAGE
        val size = minOf(PAGE, devices.itemCount - start)
        for (i in 0 until size) {
            val source = list.getOrNull(start + i)
            val duplicate = source != null && list.any {
                it !== source && it.device == source.device && it.platform == source.platform
            }
            c.save()
            c.translate(640f + (i - (size - 1) * 0.5f) * 384f, 0f)
            device(c, source, start + i == devices.focusedIndex, duplicate)
            c.restore()
        }
        if (devices.itemCount > PAGE) {
            val pages = (devices.itemCount + PAGE - 1) / PAGE
            c.label("${page + 1} / $pages", 1204f, 179f, 20f, TvStyle.SOFT, align = Paint.Align.RIGHT)
        }
        val hint = devices.focused?.let { "${it.root}    ·    ${status(it)}" } ?: "查看本机型号和接收地址"
        c.label(hint, 640f, 613f, 20f, TvStyle.SOFT, 840f)
        c.label("左右  选择       确定  打开       菜单  种子收藏       返回  本机信息", 640f, 664f, 20f, TvStyle.SOFT)
        c.restore()
    }

    private fun device(c: Canvas, source: LibrarySource?, focused: Boolean, duplicate: Boolean) {
        val isMac = source?.platform?.startsWith("mac", ignoreCase = true) == true
        val artwork = when {
            source == null -> television
            isMac -> laptop
            else -> pc
        }
        if (focused) {
            pen.color = TvStyle.WHITE
            pen.style = Paint.Style.STROKE
            pen.strokeWidth = 3f
            c.drawRoundRect(-182f, 219f, 182f, 565f, 15f, 15f, pen)
            pen.style = Paint.Style.FILL
        }
        val w = if (focused) 180 else 168
        val h = w * 5 / 8
        artwork?.apply {
            alpha = if (focused) 255 else 185
            setBounds(-w, 449 - 2 * h, w, 449)
            draw(c)
        }
        val subtitle = when {
            source == null -> "Android TV   ·   本机"
            duplicate -> "${source.platform}   ·   ${source.peer}"
            isMac -> "macOS"
            else -> source.platform.ifBlank { "电脑" }
        }
        c.label(source?.device ?: model, 0f, 494f, 26f, TvStyle.WHITE, 324f, bold = true)
        c.label(subtitle, 0f, 532f, 19f, TvStyle.SOFT, 330f)
    }

    private fun Canvas.label(value: String, x: Float, y: Float, size: Float, color: Int,
                             maxWidth: Float = 1128f, bold: Boolean = false,
                             align: Paint.Align = Paint.Align.CENTER) {
        pen.color = color
        pen.textSize = size
        pen.typeface = if (bold) Typeface.DEFAULT_BOLD else Typeface.DEFAULT
        pen.textAlign = align
        drawText(TextUtils.ellipsize(value, pen, maxWidth, TextUtils.TruncateAt.MIDDLE).toString(), x, y, pen)
    }
}
