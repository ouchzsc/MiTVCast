package local.mitvcast.tv

import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.Paint
import android.graphics.Path
import android.graphics.RectF
import android.graphics.Typeface
import android.text.TextPaint
import android.text.TextUtils

/** Artwork and captions in the same 1280 × 720 safe area as the list browser. */
internal class LibraryCards {
    private val brush = TextPaint(Paint.ANTI_ALIAS_FLAG or Paint.FILTER_BITMAP_FLAG)
    private val box = RectF()
    private val shape = Path()
    private val tab = Path().apply {
        moveTo(-43f, -25f)
        quadTo(-43f, -32f, -36f, -32f)
        lineTo(-14f, -32f); lineTo(-4f, -23f); lineTo(34f, -23f)
        quadTo(40f, -23f, 40f, -17f)
        lineTo(40f, 26f); lineTo(-43f, 26f); close()
    }
    private val triangle = Path().apply {
        moveTo(-7f, -13f); lineTo(13f, 0f); lineTo(-7f, 13f); close()
    }

    fun draw(c: Canvas, slot: Int, name: String, folder: Boolean, seed: Boolean,
             format: String, bitmap: Bitmap?, focused: Boolean) {
        c.save()
        c.translate(76f + (slot % LibraryLayout.COLUMNS) * 287f, 155f + (slot / LibraryLayout.COLUMNS) * 207f)
        brush.color = if (focused) TvStyle.WHITE else TvStyle.PANEL
        if (focused) c.drawRoundRect(-4f, -4f, 271f, 192f, 13f, 13f, brush)
        else c.drawRoundRect(0f, 0f, 267f, 188f, 9f, 9f, brush)
        c.save()
        shape.rewind()
        shape.addRoundRect(0f, 0f, 267f, 188f, 9f, 9f, Path.Direction.CW)
        c.clipPath(shape)
        c.clipRect(0f, 0f, 267f, 141f)
        if (bitmap != null) {
            photo(c, bitmap, 267f, 141f)
        } else {
            brush.color = 0xff252528.toInt()
            c.drawRect(0f, 0f, 267f, 141f, brush)
            c.save()
            c.translate(133.5f, 70.5f)
            when {
                folder -> folder(c)
                seed -> download(c)
                else -> movie(c, focused)
            }
            c.restore()
        }
        if (!folder) {
            val badge = if (seed) "BT" else format
            brush.typeface = Typeface.DEFAULT_BOLD
            brush.textSize = 15f
            val label = TextUtils.ellipsize(badge, brush, 102f, TextUtils.TruncateAt.END).toString()
            brush.color = 0xb8000000.toInt()
            c.drawRoundRect(12f, 11f, 30f + brush.measureText(label), 37f, 4f, 4f, brush)
            brush.color = TvStyle.WHITE
            c.drawText(label, 21f, 29.5f, brush)
        }
        c.restore()

        val title = if (folder) name else name.substringBeforeLast('.').ifBlank { name }
        brush.typeface = if (focused) Typeface.DEFAULT_BOLD else Typeface.DEFAULT
        brush.textSize = 21f
        brush.color = if (focused) TvStyle.INK else TvStyle.WHITE
        val short = TextUtils.ellipsize(title, brush, 237f, TextUtils.TruncateAt.MIDDLE)
        c.drawText(short.toString(), 15f, 172f, brush)
        c.restore()
    }

    fun details(c: Canvas, image: Bitmap) {
        c.save()
        c.translate(885f, 190f)
        shape.rewind()
        shape.addRoundRect(0f, 0f, 299f, 149f, 7f, 7f, Path.Direction.CW)
        c.clipPath(shape)
        photo(c, image, 299f, 149f)
        c.restore()
    }

    private fun photo(c: Canvas, image: Bitmap, width: Float, height: Float) {
        brush.color = TvStyle.INK
        c.drawRect(0f, 0f, width, height, brush)
        val ratio = image.width.toFloat() / image.height
        // Keep a portrait cover intact. Landscape frames fill the card.
        val scale = if (ratio < 1.25f) height / image.height else maxOf(width / image.width, height / image.height)
        val x = (width - image.width * scale) / 2
        val y = (height - image.height * scale) / 2
        box.set(x, y, width - x, height - y)
        c.drawBitmap(image, null, box, brush)
    }

    private fun folder(c: Canvas) {
        brush.color = 0xff89898f.toInt()
        c.drawPath(tab, brush)
        brush.color = 0xffe3e3e6.toInt()
        c.drawRoundRect(-43f, -10f, 43f, 30f, 6f, 6f, brush)
    }

    private fun movie(c: Canvas, focused: Boolean) {
        brush.color = if (focused) TvStyle.ACCENT else 0xff424246.toInt()
        c.drawCircle(0f, 0f, 30f, brush)
        brush.color = TvStyle.WHITE
        c.drawPath(triangle, brush)
    }

    private fun download(c: Canvas) {
        brush.color = TvStyle.WHITE
        brush.strokeWidth = 6f
        brush.strokeCap = Paint.Cap.ROUND
        c.drawLine(0f, -24f, 0f, 9f, brush)
        c.drawLine(-14f, -3f, 0f, 11f, brush)
        c.drawLine(14f, -3f, 0f, 11f, brush)
        c.drawLine(-20f, 23f, 20f, 23f, brush)
    }
}
