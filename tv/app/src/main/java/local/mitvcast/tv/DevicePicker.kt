package local.mitvcast.tv

import android.content.Context
import android.graphics.Canvas
import android.graphics.Paint
import android.graphics.Typeface
import android.os.Build
import android.os.SystemClock
import android.provider.Settings
import android.text.TextPaint
import android.text.TextUtils
import android.view.View

/** Hardware and labels share a baseline in a 1280 × 720 safe area. */
internal class DevicePicker(
    context: Context,
    private val devices: LibrarySwitcher,
    private val focus: PickerFocus,
    private val status: (LibrarySource) -> String
) : View(context) {
    companion object { const val PAGE = 5 }

    private val pen = TextPaint(Paint.ANTI_ALIAS_FLAG)
    private val mark = context.getDrawable(R.drawable.mark)
    private val pc = context.getDrawable(R.drawable.win)
    private val laptop = context.getDrawable(R.drawable.mac)
    private val live = context.getDrawable(R.drawable.live)
    private val vod = context.getDrawable(R.drawable.vod)
    private val television = context.getDrawable(R.drawable.tv)
    // Use the TV's friendly name locally. Keep the discovery name and identity unchanged.
    private val model = if (Build.VERSION.SDK_INT >= 25) {
        runCatching { Settings.Global.getString(context.contentResolver, Settings.Global.DEVICE_NAME) }
            .getOrNull()?.trim()?.takeIf { it.isNotEmpty() } ?: Build.MODEL
    } else Build.MODEL

    private data class Slot(var x: Float = 0f, var alpha: Float = 0f)
    private val slots = mutableMapOf<String?, Slot>()
    private var before = emptyMap<String?, Slot>()
    private var arrival = 0L
    private var lastCount = -1
    // Keep the picker usable while waiting for the first LAN announcement.
    private val initialDeadline = SystemClock.uptimeMillis() + 4200L
    private var discovering = true

    fun finishDiscovery() {
        if (!discovering) return
        discovering = false
        refresh()
    }

    fun refresh() {
        if (devices.count > 0 || SystemClock.uptimeMillis() >= initialDeadline) discovering = false
        if (lastCount != devices.count) {
            // Keep the TV tile in motion if two announcements arrive a frame apart.
            before = if (isShown && motionEnabled(context)) slots.toMap() else emptyMap()
            arrival = SystemClock.uptimeMillis()
            lastCount = devices.count
            slots.clear()
            slots[null] = Slot()
            for (kind in OnlineKind.entries) slots[kind.name] = Slot()
            for (source in devices.sources) slots[source.key] = Slot()
        }
        contentDescription = focus.kind?.let { "选择设备，${it.title}，确定打开" } ?: devices.focused?.let {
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

        if (discovering) postInvalidateDelayed((initialDeadline - SystemClock.uptimeMillis()).coerceAtLeast(1))
        if (SystemClock.uptimeMillis() >= initialDeadline) finishDiscovery()
        val list = devices.sources
        val page = focus.index / PAGE
        val start = page * PAGE
        val size = minOf(PAGE, focus.size - start)
        val step = minOf(384f, 1152f / size)
        val progress = if (before.isEmpty()) 1f
            else StartupMotion.ease((SystemClock.uptimeMillis() - arrival) / 285f)
        for (i in 0 until size) {
            val source = list.getOrNull(start + i)
            val kind = OnlineKind.entries.getOrNull(start + i - devices.itemCount)
            val key = kind?.name ?: source?.key
            val duplicate = source != null && list.any {
                it !== source && it.device == source.device && it.platform == source.platform
            }
            val target = 640f + (i - (size - 1) * 0.5f) * step
            val old = before[key]?.takeIf { it.alpha > 0f }
            val x = target + ((old?.x ?: target) - target) * (1f - progress)
            val opacity = (progress + (old?.alpha ?: 0f) * (1f - progress)).coerceIn(0f, 1f)
            slots[key]?.let { it.x = x; it.alpha = opacity }
            c.save()
            c.translate(x, (1f - opacity) * 12f)
            if (opacity < 1f) c.saveLayerAlpha(-190f, 210f, 190f, 575f, (255 * opacity).toInt())
            device(c, source, kind, start + i == focus.index, duplicate, step)
            if (opacity < 1f) c.restore()
            c.restore()
        }
        if (progress < 1f) postInvalidateOnAnimation() else before = emptyMap()
        if (focus.size > PAGE) {
            val pages = (focus.size + PAGE - 1) / PAGE
            c.label("${page + 1} / $pages", 1204f, 179f, 20f, TvStyle.SOFT, align = Paint.Align.RIGHT)
        }
        val hint = focus.kind?.hint ?: devices.focused?.let { "${it.root}    ·    ${status(it)}" } ?:
            if (discovering) "正在查找共享视频的电脑…" else if (list.isEmpty()) "在同一网络的电脑上共享视频后，电脑会出现在这里" else "查看本机型号和接收地址"
        c.label(hint, 640f, 613f, 20f, TvStyle.SOFT, 840f)
        val controls = "左右  选择       确定  打开       返回  本机信息"
        c.label(controls, 640f, 664f, 20f, TvStyle.SOFT)
        c.restore()
    }

    private fun device(c: Canvas, source: LibrarySource?, kind: OnlineKind?, focused: Boolean,
                       duplicate: Boolean, step: Float) {
        val isMac = source?.platform?.startsWith("mac", ignoreCase = true) == true
        val artwork = when {
            kind == OnlineKind.LIVE -> live
            kind == OnlineKind.VOD -> vod
            source == null -> television
            isMac -> laptop
            else -> pc
        }
        val factor = (step / 384f).coerceAtMost(1f)
        val half = step / 2f - 5f
        val bottom = 398f + factor * 51f
        if (focused) {
            pen.color = TvStyle.WHITE
            pen.style = Paint.Style.STROKE
            pen.strokeWidth = 3f
            c.drawRoundRect(-half, bottom - 225f * factor - 22f, half, bottom + 106f, 15f, 15f, pen)
            pen.style = Paint.Style.FILL
        }
        val w = ((if (focused) 180 else 171) * factor).toInt()
        artwork?.apply {
            alpha = if (focused) 255 else 218
            setBounds(-w, bottom.toInt() - w * 5 / 4, w, bottom.toInt())
            draw(c)
        }
        val subtitle = kind?.subtitle ?: when {
            source == null -> "Android TV   ·   本机"
            duplicate -> "${source.platform}   ·   ${source.peer}"
            isMac -> "macOS"
            else -> source.platform.ifBlank { "电脑" }
        }
        c.label(kind?.title ?: source?.device ?: model, 0f, bottom + 42f, 19f + 7f * factor,
            TvStyle.WHITE, step - 25f, bold = true)
        c.label(subtitle, 0f, bottom + 78f, 18f, TvStyle.SOFT, step - 24f)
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
