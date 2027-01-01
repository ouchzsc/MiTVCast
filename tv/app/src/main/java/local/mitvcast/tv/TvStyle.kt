package local.mitvcast.tv

import android.graphics.Canvas
import android.graphics.Paint
import android.graphics.Typeface
import android.graphics.drawable.Drawable
import android.text.TextPaint
import android.text.TextUtils

internal object TvStyle {
    const val BASE = 0xff0b0b0c.toInt()
    const val WHITE = 0xffffffff.toInt()
    const val SOFT = 0xffb6b6bd.toInt()
    const val INK = 0xff101011.toInt()
    const val ACCENT = 0xffe50914.toInt()
    const val PANEL = 0xff1a1a1d.toInt()
    const val WARNING = 0xffffc18a.toInt()
}

internal fun Canvas.libraryHeader(mark: Drawable?, text: TextPaint, title: String, maxWidth: Float) {
    drawColor(TvStyle.BASE)
    brand(mark, text, 69)
    text.color = 0x30ffffff
    drawRect(246f, 57f, 248f, 81f, text)
    text.typeface = Typeface.DEFAULT
    text.textSize = 22f
    text.color = TvStyle.SOFT
    val fitted = TextUtils.ellipsize(title, text, maxWidth, TextUtils.TruncateAt.MIDDLE)
    drawText(fitted.toString(), 270f, 77f, text)
}

internal fun Canvas.brand(mark: Drawable?, text: TextPaint, centerY: Int = 53) {
    mark?.apply { setBounds(76, centerY - 14, 110, centerY + 14); draw(this@brand) }
    text.textAlign = Paint.Align.LEFT
    text.typeface = Typeface.DEFAULT_BOLD
    text.textSize = 24f
    text.color = TvStyle.WHITE
    drawText("MiTVCast", 119f, centerY + 9f, text)
}
