package local.mitvcast.tv

import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.LinearGradient
import android.graphics.Paint
import android.graphics.Path
import android.graphics.RectF
import android.graphics.Shader
import android.graphics.Typeface
import android.text.TextPaint
import android.text.TextUtils

/** Artwork is deliberately drawn straight from the bounded thumbnail cache.
 * The TV never creates a full-resolution bitmap just to animate a selection. */
internal class LibraryCards {
    private val pen = TextPaint(Paint.ANTI_ALIAS_FLAG or Paint.FILTER_BITMAP_FLAG)
    private val box = RectF()
    private val shape = Path()
    private val play = Path().apply { moveTo(-5f, -9f); lineTo(10f, 0f); lineTo(-5f, 9f); close() }
    private val panel = 0xff202023.toInt()
    private val black = TvStyle.BASE
    private val side = LinearGradient(275f, 0f, 990f, 0f,
        intArrayOf(black, 0xde0b0b0c.toInt(), 0x470b0b0c, 0x000b0b0c),
        floatArrayOf(0f, 0.22f, 0.66f, 1f), Shader.TileMode.CLAMP)
    private val fade = LinearGradient(0f, 0f, 0f, 384f,
        intArrayOf(0xba0b0b0c.toInt(), 0x140b0b0c, 0x000b0b0c, 0x880b0b0c.toInt(), black),
        floatArrayOf(0f, .33f, .55f, .80f, 1f), Shader.TileMode.CLAMP)
    private val cardFade = LinearGradient(0f, 68f, 0f, 149f,
        intArrayOf(0x00000000, 0x63000000, 0xe0000000.toInt()), floatArrayOf(0f, .44f, 1f),
        Shader.TileMode.CLAMP)
    private val placeholder = LinearGradient(0f, 0f, 267f, 149f,
        intArrayOf(0xff35353a.toInt(), 0xff1b1b20.toInt()), null, Shader.TileMode.CLAMP)
    private val backdrop = LinearGradient(330f, 0f, 1280f, 0f, black, 0xff3d1a22.toInt(), Shader.TileMode.CLAMP)

    private fun shade(c: Canvas, gradient: Shader, w: Float, h: Float) {
        pen.color = TvStyle.WHITE
        pen.shader = gradient
        c.drawRect(0f, 0f, w, h, pen)
        pen.shader = null
    }

    private fun photo(c: Canvas, image: Bitmap, width: Float, height: Float) {
        val ratio = image.width.toFloat() / image.height
        val scale = if (ratio < 1.25f) height / image.height else maxOf(width / image.width, height / image.height)
        val x = (width - image.width * scale) / 2
        val y = (height - image.height * scale) / 2
        box.set(x, y, width - x, height - y)
        pen.color = TvStyle.WHITE
        c.drawBitmap(image, null, box, pen)
    }

    fun backdrop(c: Canvas, image: Bitmap?) {
        c.drawColor(black)
        shade(c, backdrop, 1280f, 384f)
        if (image != null) {
            c.save()
            c.translate(284f, 0f)
            c.clipRect(0f, 0f, 996f, 384f)
            // Give the photo more room beneath the fade so the top stays in frame.
            photo(c, image, 996f, 438f)
            c.restore()
        }
        shade(c, side, 1280f, 384f)
        shade(c, fade, 1280f, 384f)
    }

    /** A stacked frame represents an episode collection even if art is missing. */
    private fun symbol(c: Canvas, group: Boolean, color: Int, scale: Float = 1f) {
        c.save()
        c.scale(scale, scale)
        pen.color = color
        if (group) {
            c.drawRoundRect(-7f, -9f, 7f, -7f, 1f, 1f, pen)
            c.drawRoundRect(-10f, -5f, 10f, -3f, 1f, 1f, pen)
            c.drawRoundRect(-12f, -1f, 12f, 11f, 2f, 2f, pen)
        } else c.drawPath(play, pen)
        c.restore()
    }

    fun prompt(c: Canvas, x: Float, y: Float, group: Boolean, action: String, active: Boolean) {
        c.save()
        c.translate(x, y)
        pen.color = if (active) TvStyle.WHITE else 0x38ffffff
        c.drawRoundRect(0f, 0f, 133f, 44f, 6f, 6f, pen)
        val color = if (active) TvStyle.INK else TvStyle.WHITE
        c.translate(35f, 22f)
        symbol(c, group, color, .9f)
        pen.textSize = 22f
        pen.typeface = Typeface.DEFAULT_BOLD
        c.drawText(action, 24f, 8f, pen)
        c.restore()
    }

    fun tile(c: Canvas, slot: Int, title: String, group: Boolean,
             badge: String?, image: Bitmap?, focused: Boolean) {
        c.save()
        c.translate(76f + slot % LibraryLayout.COLUMNS * 286f, 332f + slot / LibraryLayout.COLUMNS * 166f)
        if (focused) {
            c.scale(1.025f, 1.025f, 135f, 74.5f)
            pen.color = TvStyle.WHITE
            c.drawRoundRect(-3f, -3f, 273f, 152f, 10f, 10f, pen)
        }
        shape.rewind()
        shape.addRoundRect(0f, 0f, 270f, 149f, 7f, 7f, Path.Direction.CW)
        c.clipPath(shape)
        shade(c, placeholder, 270f, 149f)
        if (image != null) photo(c, image, 270f, 149f) else {
            c.save()
            c.translate(135f, 65f)
            symbol(c, group, 0x87ffffff.toInt(), 1.6f)
            c.restore()
        }
        shade(c, cardFade, 270f, 149f)
        if (badge != null) {
            pen.typeface = Typeface.DEFAULT_BOLD
            pen.textSize = 15f
            val left = 241f - pen.measureText(badge)
            pen.color = 0xc2000000.toInt()
            c.drawRoundRect(left, 10f, 259f, 37f, 4f, 4f, pen)
            pen.color = TvStyle.WHITE
            c.drawText(badge, left + 9f, 29f, pen)
        }
        pen.typeface = if (focused) Typeface.DEFAULT_BOLD else Typeface.DEFAULT
        pen.textSize = 20f
        pen.color = TvStyle.WHITE
        val short = TextUtils.ellipsize(title, pen, 242f, TextUtils.TruncateAt.MIDDLE)
        c.drawText(short.toString(), 14f, 132f, pen)
        c.restore()
    }

    fun rowImage(c: Canvas, x: Float, y: Float, image: Bitmap?, group: Boolean) {
        c.save()
        c.translate(x, y)
        shape.rewind()
        shape.addRoundRect(0f, 0f, 86f, 47f, 4f, 4f, Path.Direction.CW)
        c.clipPath(shape)
        c.drawColor(panel)
        if (image != null) photo(c, image, 86f, 47f) else {
            c.translate(43f, 23f)
            symbol(c, group, TvStyle.SOFT)
        }
        c.restore()
    }

    fun poster(c: Canvas, image: Bitmap?, group: Boolean) {
        c.save()
        c.translate(765f, 160f)
        shape.rewind()
        shape.addRoundRect(0f, 0f, 439f, 247f, 10f, 10f, Path.Direction.CW)
        c.clipPath(shape)
        shade(c, placeholder, 439f, 247f)
        if (image != null) photo(c, image, 439f, 247f) else {
            c.translate(220f, 123f)
            symbol(c, group, TvStyle.SOFT, 2.4f)
        }
        c.restore()
    }
}
