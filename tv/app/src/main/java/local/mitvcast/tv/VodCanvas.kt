package local.mitvcast.tv

import android.content.Context
import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Paint
import android.graphics.Path
import android.graphics.RadialGradient
import android.graphics.Rect
import android.graphics.RectF
import android.graphics.Shader
import android.graphics.Typeface
import android.text.StaticLayout
import android.text.TextPaint
import android.text.TextUtils
import local.mitvcast.tv.TvStyle.ACCENT
import local.mitvcast.tv.TvStyle.BASE
import local.mitvcast.tv.TvStyle.INK
import local.mitvcast.tv.TvStyle.SOFT
import local.mitvcast.tv.TvStyle.WHITE
import local.mitvcast.tv.VodScreen.Focus
import java.util.Locale

/** Logical 1280 x 720 canvas. Leave the outer edges clear of remote targets and important text. */
internal class VodCanvas(
    context: Context,
    private val screen: VodScreen,
    private val posters: VodPosters,
    private val sources: Map<String, String>
) {
    private val text = TextPaint(Paint.ANTI_ALIAS_FLAG)
    private val pen = Paint(Paint.ANTI_ALIAS_FLAG or Paint.FILTER_BITMAP_FLAG)
    private val mark = context.getDrawable(R.drawable.mark)
    private val art = context.getDrawable(R.drawable.vod)
    private val path = Path()
    private val bounds = RectF()
    private val crop = Rect()
    private val colors = intArrayOf(0xff573342.toInt(), 0xff263c55.toInt(), 0xff235057.toInt(),
        0xff71412e.toInt(), 0xff473456.toInt(), 0xff414443.toInt())
    private val sites = sources.values.joinToString("  ·  ")
    private val collection get() = screen.collection

    fun draw(c: Canvas, width: Int, height: Int) {
        val scale = minOf(width / 1280f, height / 720f)
        if (scale <= 0f) return
        c.drawColor(BASE)
        c.save()
        c.translate((width - 1280 * scale) / 2f, (height - 720 * scale) / 2f)
        c.scale(scale, scale)
        val detail = screen.detail
        if (detail != null) drawDetail(c, detail) else {
            navigation(c)
            when {
                screen.grid -> results(c)
                screen.item == null -> empty(c)
                else -> rail(c, requireNotNull(screen.item))
            }
        }
        c.restore()
    }

    private fun Canvas.label(value: String, x: Float, y: Float, size: Float, limit: Float,
                             color: Int = WHITE, bold: Boolean = false, align: Paint.Align = Paint.Align.LEFT) {
        if (value.isBlank() || limit <= 0) return
        text.textSize = size
        text.color = color
        text.textAlign = align
        text.typeface = if (bold) Typeface.DEFAULT_BOLD else Typeface.DEFAULT
        drawText(TextUtils.ellipsize(value, text, limit, TextUtils.TruncateAt.END).toString(), x, y, text)
    }

    private fun Canvas.paragraph(value: String, x: Float, y: Float, size: Float, width: Int, lines: Int, color: Int) {
        text.textSize = size
        text.textAlign = Paint.Align.LEFT
        text.color = color
        text.typeface = Typeface.DEFAULT
        val layout = StaticLayout.Builder.obtain(value, 0, value.length, text, width)
            .setIncludePad(false).setLineSpacing(4f, 1f).setEllipsize(TextUtils.TruncateAt.END)
            .setMaxLines(lines).build()
        save()
        translate(x, y)
        layout.draw(this)
        restore()
    }

    private fun Canvas.box(x: Float, y: Float, w: Float, h: Float, color: Int, radius: Float = 8f) {
        pen.color = color
        drawRoundRect(x, y, x + w, y + h, radius, radius, pen)
    }

    private fun navigation(c: Canvas) {
        c.brand(mark, text, 45)
        val centers = floatArrayOf(286f, 361f, 447f, 533f, 608f, 683f, 769f, 855f, 996f, 1090f, 1184f)
        screen.tabs.forEachIndexed { i, name ->
            val active = i == screen.tab
            val focused = screen.focus == Focus.NAV && screen.nav == i
            val x = centers[i]
            val width = if (i == 2 || i == VodScreen.MORE) 92f else 70f
            if (focused) c.box(x - width / 2, 23f, width, 43f, WHITE)
            if (active) c.box(x - 13f, 71f, 26f, 4f, ACCENT)
            val color = if (focused) INK else if (active || i >= VodScreen.SEARCH) WHITE else SOFT
            c.label(name, x, 53f, 22f, width - 8f, color, focused || active, Paint.Align.CENTER)
        }
    }

    private fun controls(c: Canvas, labels: List<String>, selected: Int, top: Float, primary: Boolean = true) {
        var x = 68f
        text.textSize = 20f
        text.typeface = Typeface.DEFAULT_BOLD
        labels.forEachIndexed { index, label ->
            val active = index == selected
            val play = primary && index == 0 && label.endsWith("播放")
            val icon = when (label) { "收藏" -> "＋ "; "已收藏" -> "✓ "; else -> "" }
            val caption = icon + label
            val extra = if (play) 24f else 0f
            val limit = if (!primary && screen.tab == VodScreen.SEARCH && index == 0) 620f else 200f
            val width = (text.measureText(caption) + 44f + extra).coerceIn(110f, limit)
            if (active && primary && index == 0) c.box(x - 4, top - 4, width + 8, 54f, WHITE, 11f)
            val color = when { primary && index == 0 -> ACCENT; active -> WHITE; else -> 0xff29292d.toInt() }
            c.box(x, top, width, 46f, color)
            if (play) {
                path.rewind()
                path.moveTo(x + 23, top + 15)
                path.lineTo(x + 36, top + 23)
                path.lineTo(x + 23, top + 31)
                path.close()
                pen.color = WHITE
                c.drawPath(path, pen)
            }
            c.label(caption, x + width / 2 + extra / 2, top + 31, 20f, width - 20f - extra,
                if (color == WHITE) INK else WHITE, true, Paint.Align.CENTER)
            x += width + 14f
        }
    }

    private fun sources(item: VodTitle) = item.variants.mapNotNull { sources[it.sourceID] }.distinct().joinToString(" · ")

    private fun tint(item: VodTitle, bitmap: Bitmap?): Int {
        if (bitmap == null) return colors[(item.title.hashCode() and Int.MAX_VALUE) % colors.size]
        var red = 0
        var green = 0
        var blue = 0
        for (x in 1..4) for (y in 1..4) {
            val color = bitmap.getPixel(x * bitmap.width / 5, y * bitmap.height / 5)
            red += Color.red(color)
            green += Color.green(color)
            blue += Color.blue(color)
        }
        return Color.rgb(25 + red / 22, 25 + green / 22, 25 + blue / 22)
    }

    private fun hero(c: Canvas, item: VodTitle, detail: Boolean) {
        val image = posters.image(item.poster)
        val h = if (detail) 320f else 256f
        val w = h * .7f
        c.save()
        c.translate(988f, 87f + h / 2)
        c.scale(560f, h * .63f)
        pen.color = WHITE
        pen.shader = RadialGradient(0f, 0f, 1f, tint(item, image), BASE, Shader.TileMode.CLAMP)
        c.drawRect(-1f, -1f, 1f, 1f, pen)
        pen.shader = null
        c.restore()
        poster(c, item, 988f - w / 2, 87f, w, h)
        c.label(item.title, 67f, 140f, 40f, 735f, bold = true)
        val metadata = listOfNotNull(item.year?.toString(), item.genre.ifBlank { item.section.label },
            item.area, item.remarks).filter { it.isNotBlank() }.joinToString("  ·  ")
        val score = item.rating
        if (score != null) c.label("★ " + String.format(Locale.US, "%.1f", score), 68f, 179f, 21f,
            84f, 0xffffc762.toInt(), true)
        c.label(metadata, if (score != null) 156f else 68f, 179f, 20f, if (score != null) 648f else 735f, 0xffdddddf.toInt())
        val intro = item.overview.ifBlank {
            if (item.actors.isNotBlank()) "主演  " + item.actors else "片源  " + sources(item)
        }
        c.paragraph(intro, 68f, 196f, 20f, 735, if (detail) 3 else 2, 0xffccccd0.toInt())
        if (detail) {
            val cast = listOfNotNull(item.director.takeIf { it.isNotBlank() }?.let { "导演  $it" },
                item.actors.takeIf { it.isNotBlank() && item.overview.isNotBlank() }?.let { "主演  $it" })
            c.label(cast.joinToString("     "), 68f, 313f, 18f, 736f, SOFT)
        }
    }

    private fun poster(c: Canvas, item: VodTitle, x: Float, y: Float, w: Float, h: Float) {
        val image = posters.image(item.poster)
        if (image == null) {
            c.box(x, y, w, h, tint(item, null))
            c.paragraph(item.title, x + 13, y + h * .29f, 21f, (w - 26).toInt(), 3, WHITE)
            c.label(sources(item), x + 13, y + h - 44, 15f, w - 26, 0xffe0e0e4.toInt())
            return
        }
        bounds.set(x, y, x + w, y + h)
        val ratio = minOf(image.width / w, image.height / h)
        val dx = ((image.width - ratio * w) / 2).toInt().coerceAtLeast(0)
        val dy = ((image.height - ratio * h) / 2).toInt().coerceAtLeast(0)
        crop.set(dx, dy, image.width - dx, image.height - dy)
        c.save()
        path.rewind()
        path.addRoundRect(bounds, 8f, 8f, Path.Direction.CW)
        c.clipPath(path)
        pen.color = WHITE
        c.drawBitmap(image, crop, bounds, pen)
        c.restore()
    }

    private fun cards(c: Canvas, top: Float, columns: Int) {
        val w = (1144f - (columns - 1) * 17f) / columns
        val h = w * 1.43f
        val first = screen.start
        screen.visible.forEachIndexed { i, item ->
            val x = 68f + i % columns * (w + 17f)
            val y = top + i / columns * 250f
            val focused = screen.focus == Focus.CARDS && first + i == screen.index
            if (focused) {
                c.box(x - 6, y - 6, w + 12, h + 12, WHITE, 12f)
                c.box(x - 2, y - 2, w + 4, h + 4, INK, 9f)
            }
            poster(c, item, x, y, w, h)
            val mark = collection.progress(item)
            val caption = mark?.playing?.episode ?: item.remarks
            if (caption.isNotBlank()) {
                text.typeface = Typeface.DEFAULT_BOLD
                text.textSize = 15f
                val width = minOf(w - 12f, text.measureText(caption) + 16f)
                c.box(x + w - width - 6, y + h - 34, width, 26f, 0xd4000000.toInt(), 5f)
                c.label(caption, x + w - 14, y + h - 15, 15f, width - 12, WHITE, true, Paint.Align.RIGHT)
            }
            if (mark != null && mark.duration > 0L) {
                c.box(x + 4, y + h - 5, (w - 8) * (mark.elapsed.toFloat() / mark.duration).coerceIn(0f, 1f), 4f, ACCENT)
            }
            c.label(item.title, x, y + h + 30f, 19f, w + 2, if (focused) WHITE else 0xffdedee2.toInt(), true)
            val subtitle = if (mark != null) "已看 " + playbackTime(mark.elapsed) else
                listOfNotNull(item.year?.toString(), item.genre.ifBlank { item.section.label }).joinToString(" · ")
            c.label(subtitle, x, y + h + 53f, 16f, w + 2, SOFT)
        }
    }

    private fun footer(c: Canvas, left: String, right: String = "") {
        c.label(left, 68f, 688f, 17f, if (right.isBlank()) 1144f else 744f, SOFT)
        c.label(right, 1212f, 688f, 17f, 382f, SOFT, align = Paint.Align.RIGHT)
    }

    private fun rail(c: Canvas, item: VodTitle) {
        hero(c, item, false)
        controls(c, screen.actions, if (screen.focus == Focus.ACTIONS) screen.action else -1, 275f)
        val name = screen.shelf?.name.orEmpty()
        c.label(name, 68f, 375f, 25f, 185f, bold = true)
        screen.next?.let { c.label("↓  $it", 252f, 373f, 18f, 250f, SOFT) }
        c.label(screen.status, 995f, 372f, 17f, 450f, SOFT, align = Paint.Align.RIGHT)
        c.label("‹     ${screen.index + 1} / ${screen.items.size}     ›", 1212f, 374f, 20f, 200f, SOFT,
            align = Paint.Align.RIGHT)
        cards(c, 393f, VodScreen.RAIL)
        val hint = if (screen.focus == Focus.CARDS) "左右  选片      上下  切换栏目      确定  查看详情      菜单  订阅管理"
            else "左右  选择      确定  打开      下键  浏览影片      返回  上一级"
        footer(c, hint, sources(item))
    }

    private fun empty(c: Canvas) {
        art?.apply { setBounds(707, 153, 1225, 477); draw(c) }
        c.label(if (screen.tab == VodScreen.MINE) "我的片库" else "在线影视", 68f, 238f, 45f, 600f, bold = true)
        c.label(sites, 68f, 284f, 21f, 610f, SOFT)
        c.paragraph(screen.status, 68f, 313f, 22f, 593, 3, 0xffdedee0.toInt())
        controls(c, screen.actions, if (screen.focus == Focus.ACTIONS) screen.action else -1, 435f)
        footer(c, "左右  选择      确定  打开      菜单  订阅管理      返回  上一级")
    }

    private fun results(c: Canvas) {
        controls(c, screen.actions, if (screen.focus == Focus.ACTIONS) screen.action else -1, 94f, false)
        if (screen.item == null) c.label(screen.status, 640f, 366f, 25f, 1000f, SOFT, align = Paint.Align.CENTER)
        else {
            cards(c, 164f, VodScreen.GRID)
            val counter = "${screen.index + 1} / ${screen.items.size}" + if (screen.more) " +" else ""
            c.label(counter, 1212f, 124f, 20f, 145f, SOFT, align = Paint.Align.RIGHT)
        }
        footer(c, "方向键  选择      确定  打开      返回  影视首页", screen.status.ifBlank {
            if (screen.more) "在末行按下键加载更多" else sites
        })
    }

    private fun drawDetail(c: Canvas, detail: VodDetail) {
        val item = detail.item
        c.label("‹   影片详情", 68f, 56f, 24f, 260f, bold = true)
        c.label(sources(item), 1212f, 55f, 19f, 790f, SOFT, align = Paint.Align.RIGHT)
        hero(c, item, true)
        controls(c, detail.actions(collection.favorite(item)), if (detail.selecting) -1 else detail.action, 345f)
        val line = detail.line
        if (line == null) {
            val message = if (detail.loading) "正在读取播放线路和分集…" else "未能读取可播放的分集，请重试或返回后换源。"
            c.label(message, 68f, 485f, 22f, 1100f, SOFT)
        } else {
            c.label("选集", 68f, 451f, 24f, 100f, bold = true)
            c.label(line.name, 146f, 450f, 20f, 495f, SOFT)
            val resume = detail.resume
            if (resume != null && detail.canResume) c.label("上次观看  " + resume.playing.episode + "  ·  " +
                playbackTime(resume.elapsed), 1054f, 450f, 18f, 383f, SOFT, align = Paint.Align.RIGHT)
            c.label("${detail.episode + 1} / ${detail.episodes.size}", 1212f, 450f, 19f, 145f, SOFT, align = Paint.Align.RIGHT)
            val w = (1144f - 5 * 14f) / VodDetail.COLUMNS
            detail.visible.forEachIndexed { i, episode ->
                val x = 68f + i % VodDetail.COLUMNS * (w + 14f)
                val y = 471f + i / VodDetail.COLUMNS * 61f
                val active = detail.selecting && detail.episode == i + detail.start
                val last = resume?.playing?.episode == episode.title && detail.canResume
                c.box(x, y, w, 49f, when { active -> WHITE; last -> ACCENT; else -> 0xff242428.toInt() })
                c.label(episode.title, x + w / 2, y + 32, 19f, w - 20, if (active) INK else WHITE, active,
                    Paint.Align.CENTER)
            }
        }
        footer(c, "方向键  选择      确定  打开      返回  片库", if (detail.episodes.size > VodDetail.PAGE) "翻页键  快速选集" else "")
    }
}
