package local.mitvcast.tv

import android.content.Context
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.LinearGradient
import android.graphics.Paint
import android.graphics.Path
import android.graphics.RadialGradient
import android.graphics.Shader
import android.graphics.Typeface
import android.os.Build
import android.os.SystemClock
import android.text.TextPaint
import android.text.TextUtils
import android.view.View
import java.util.Locale
import kotlin.math.sin

/** One 1280 × 720 design space keeps the TV's safe margins independent of device DPI. */
internal class ReceiverOverlay(context: Context) : View(context) {
    private val brush = TextPaint(Paint.ANTI_ALIAS_FLAG)
    private val mint = 0xff72f0d2.toInt()
    private val white = 0xfff5f9ff.toInt()
    private val secondary = 0xffbbc9de.toInt()
    private val accent = 0xffffb783.toInt()
    private val icon = context.getDrawable(R.drawable.ic_launcher)
    private val background = LinearGradient(0f, 0f, 1200f, 720f, 0xff121e35.toInt(),
        0xff060d1c.toInt(), Shader.TileMode.CLAMP)
    private val glow = RadialGradient(920f, 340f, 430f, 0x3826ecc0, 0x0026ecc0, Shader.TileMode.CLAMP)
    private val card = LinearGradient(800f, 250f, 1070f, 430f, 0xff99ffda.toInt(),
        0xff37bed0.toInt(), Shader.TileMode.CLAMP)
    private val shade = LinearGradient(0f, 390f, 0f, 720f, Color.TRANSPARENT, 0xf500050e.toInt(),
        Shader.TileMode.CLAMP)
    private val triangle = Path().apply {
        moveTo(910f, 303f)
        quadTo(910f, 294f, 918f, 299f)
        lineTo(977f, 334f)
        quadTo(987f, 340f, 977f, 346f)
        lineTo(918f, 381f)
        quadTo(910f, 386f, 910f, 377f)
        close()
    }
    private var state = "STOPPED"
    private var title = ""
    private var elapsed = 0
    private var duration = 0
    private var error = ""
    private var seekable = false
    var canBrowse = false
        set(value) {
            if (field == value) return
            field = value
            invalidate()
        }

    var endpoint: String? = null
        set(value) {
            field = value
            invalidate()
        }

    fun render(state: String, title: String, elapsed: Int, duration: Int, error: String, seekable: Boolean) {
        if (this.state == state && this.title == title && this.elapsed == elapsed &&
            this.duration == duration && this.error == error && this.seekable == seekable) return
        this.state = state
        this.title = title
        this.elapsed = elapsed
        this.duration = duration
        this.error = error
        this.seekable = seekable
        contentDescription = when (state) {
            "STOPPED" -> "等待投屏"
            "ERROR" -> error
            else -> playbackLabel() + " " + title
        }
        invalidate()
    }

    override fun onDraw(canvas: Canvas) {
        val scale = minOf(width / 1280f, height / 720f)
        if (scale <= 0f) return
        val left = (1280f - width / scale) / 2
        val top = (720f - height / scale) / 2
        canvas.save()
        canvas.scale(scale, scale)
        canvas.translate(-left, -top)
        if (state == "STOPPED" || state == "ERROR") {
            brush.shader = background
            canvas.drawPaint(brush)
            brush.shader = glow
            canvas.drawPaint(brush)
            brush.shader = null
            drawHome(canvas)
        } else {
            canvas.translate(0f, -top)
            brush.shader = shade
            canvas.drawRect(left, 390f, 1280f - left, 720f, brush)
            brush.shader = null
            drawControls(canvas)
        }
        canvas.restore()
    }

    private fun drawHome(c: Canvas) {
        icon?.apply { setBounds(74, 52, 122, 100); draw(c) }
        c.label("MiTVCast", 135f, 87f, 30f, white, bold = true)
        val online = !endpoint.isNullOrEmpty()
        val status = when {
            endpoint == null -> "正在连接"
            online -> "接收端在线"
            else -> "连接失败"
        }
        val light = if (online) mint else accent
        brush.color = 0x14ffffff
        c.drawRoundRect(1031f, 54f, 1204f, 100f, 23f, 23f, brush)
        val pulse = sin(SystemClock.uptimeMillis() / 500.0).toFloat()
        brush.color = light
        brush.alpha = (45 + 23 * pulse).toInt()
        c.drawCircle(1060f, 77f, 11f + 2f * pulse, brush)
        brush.color = light
        c.drawCircle(1060f, 77f, 5f, brush)
        c.label(status, 1080f, 85f, 21f, white)
        if (isShown) postInvalidateDelayed(120L)

        val failed = error.isNotEmpty()
        val offline = endpoint == ""
        val heading = when {
            failed -> "播放失败"
            offline -> "连接未就绪"
            endpoint == null -> "正在准备"
            else -> "等待投屏"
        }
        c.label(heading, 76f, 316f, 66f, white, bold = true)
        if (failed) {
            c.label(error, 80f, 382f, 23f, accent, 620f)
            val target = if (canBrowse) "共享目录" else "等待界面"
            c.label("按返回键回到" + target + "，或从 Mac 重新投屏。", 80f, 427f, 23f, secondary)
        } else if (offline) {
            c.label("请检查电视的网络连接。", 80f, 382f, 25f, secondary)
            c.label("连接后重新打开 MiTVCast。", 80f, 427f, 25f, secondary)
        } else {
            c.label("在同一局域网的 Mac 上打开 MiTVCast。", 80f, 382f, 25f, secondary)
            c.label("选择这台电视，点击「共享目录」或「开始投屏」。", 80f, 427f, 25f, secondary)
            if (canBrowse) {
                brush.color = mint
                c.drawRoundRect(80f, 465f, 349f, 522f, 16f, 16f, brush)
                c.label("按确定键浏览共享目录", 104f, 501f, 22f, 0xff0b293c.toInt(), bold = true)
            }
        }
        drawArtwork(c)

        brush.color = 0x32b4d6ee
        c.drawRect(78f, 566f, 1202f, 567f, brush)
        c.label("本机名称", 80f, 606f, 17f, secondary)
        c.label(Build.MODEL, 80f, 644f, 25f, white, 370f, bold = true)
        c.label("接收地址", 484f, 606f, 17f, secondary)
        c.label(endpoint?.ifBlank { "不可用" } ?: "正在连接…", 484f, 644f, 25f, white, 425f)
        val back = when {
            !failed -> "返回  退出接收"
            canBrowse -> "返回  回到共享目录"
            else -> "返回  回到等待界面"
        }
        c.label(back, 1200f, 638f, 21f, secondary, right = true)
    }

    private fun drawArtwork(c: Canvas) {
        c.save()
        c.rotate(-18f, 930f, 340f)
        brush.style = Paint.Style.STROKE
        brush.strokeWidth = 1.5f
        brush.color = 0x305dfade
        c.drawOval(677f, 177f, 1183f, 503f, brush)
        c.drawOval(713f, 207f, 1147f, 473f, brush)
        brush.style = Paint.Style.FILL
        brush.color = mint
        c.drawCircle(1183f, 340f, 5f, brush)
        c.drawCircle(730f, 392f, 3f, brush)
        c.restore()

        c.save()
        c.rotate(-10f, 928f, 330f)
        brush.color = 0xff294e72.toInt()
        c.drawRoundRect(773f, 221f, 1065f, 407f, 31f, 31f, brush)
        brush.color = 0xff193652.toInt()
        c.drawRoundRect(775f, 223f, 1063f, 405f, 29f, 29f, brush)
        c.restore()

        c.save()
        c.rotate(6f, 930f, 340f)
        brush.shader = card
        c.drawRoundRect(778f, 245f, 1082f, 435f, 32f, 32f, brush)
        brush.shader = null
        brush.color = 0xff0b293c.toInt()
        c.drawPath(triangle, brush)
        c.restore()
    }

    private fun playbackLabel() = when (state) {
        "PLAYING" -> "正在播放"
        "PAUSED_PLAYBACK" -> "已暂停"
        else -> "正在缓冲…"
    }

    private fun drawControls(c: Canvas) {
        c.label(playbackLabel(), 76f, 499f, 21f, mint, bold = true)
        c.label(title, 74f, 550f, 34f, white, 820f, bold = true)
        val times = time(elapsed) + if (duration > 0) "  /  " + time(duration) else ""
        c.label(times, 1204f, 550f, 23f, white, right = true)
        brush.color = 0x55ffffff
        c.drawRoundRect(76f, 578f, 1204f, 585f, 4f, 4f, brush)
        brush.color = mint
        if (duration > 0) {
            val end = 76f + 1128f * (elapsed.toFloat() / duration).coerceIn(0f, 1f)
            c.drawRoundRect(76f, 578f, end, 585f, 4f, 4f, brush)
            c.drawCircle(end, 581.5f, 7f, brush)
        }
        val center = if (state == "PAUSED_PLAYBACK") "确定  继续播放" else "确定  暂停"
        c.label(center, 76f, 635f, 21f, white)
        val arrows = if (seekable) "左右键  快退 / 快进 10 秒" else "可在 Mac 上调整进度"
        c.label(arrows, 325f, 635f, 21f, secondary)
        c.label("返回  结束投屏", 1204f, 635f, 21f, secondary, right = true)
    }

    private fun time(seconds: Int): String {
        return if (seconds >= 3600) String.format(Locale.US, "%d:%02d:%02d", seconds / 3600,
            seconds / 60 % 60, seconds % 60)
        else String.format(Locale.US, "%02d:%02d", seconds / 60, seconds % 60)
    }

    private fun Canvas.label(text: String, x: Float, y: Float, size: Float, color: Int,
                             maxWidth: Float = 1280f, bold: Boolean = false, right: Boolean = false) {
        brush.color = color
        brush.textSize = size
        brush.typeface = if (bold) Typeface.DEFAULT_BOLD else Typeface.DEFAULT
        brush.textAlign = if (right) Paint.Align.RIGHT else Paint.Align.LEFT
        val fitted = TextUtils.ellipsize(text, brush, maxWidth, TextUtils.TruncateAt.END).toString()
        drawText(fitted, x, y, brush)
    }
}
