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
    private val shade = LinearGradient(0f, 365f, 0f, 720f,
        intArrayOf(Color.TRANSPARENT, 0xc000050e.toInt(), 0xf500050e.toInt()),
        floatArrayOf(0f, 0.34f, 1f), Shader.TileMode.CLAMP)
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
    var fineSeek = false
        set(value) {
            if (field == value) return
            field = value
            invalidate()
        }
    var preview: RemoteSeek.Preview? = null
        set(value) {
            if (field == value) return
            field = value
            updateDescription()
            invalidate()
        }
    var torrentError = false
    var resumedAt: String? = null
        set(value) {
            if (field == value) return
            field = value
            invalidate()
        }
    var torrentStatus = ""
        set(value) {
            if (field == value) return
            field = value
            invalidate()
        }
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
        updateDescription()
        invalidate()
    }

    private fun updateDescription() {
        val move = preview
        contentDescription = when (state) {
            "STOPPED" -> "等待投屏"
            "ERROR" -> error
            else -> if (move == null) playbackLabel() + " " + title
                else playbackLabel() + " " + playbackTime(move.target)
        }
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
            canvas.drawRect(left, 365f, 1280f - left, 720f, brush)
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
            c.label(if (torrentError) "按返回键回到种子选片页。" else "按返回键回到" + target + "，或从电脑重新投屏。",
                80f, 427f, 23f, secondary)
        } else if (offline) {
            c.label("请检查电视的网络连接。", 80f, 382f, 25f, secondary)
            c.label("连接后重新打开 MiTVCast。", 80f, 427f, 25f, secondary)
        } else {
            c.label("在同一局域网的电脑上打开 MiTVCast。", 80f, 382f, 25f, secondary)
            c.label("选择这台电视，点击「共享目录」或「开始投屏」。", 80f, 427f, 25f, secondary)
            if (canBrowse) {
                brush.color = mint
                c.drawRoundRect(80f, 465f, 349f, 522f, 16f, 16f, brush)
                c.label("按确定键浏览共享目录", 104f, 501f, 22f, 0xff0b293c.toInt(), bold = true)
            }
        }
        if (!failed) c.label("↑  种子收藏", if (canBrowse && !offline) 386f else 80f, 501f, 22f, mint, bold = true)
        drawArtwork(c)

        brush.color = 0x32b4d6ee
        c.drawRect(78f, 566f, 1202f, 567f, brush)
        c.label("本机名称", 80f, 606f, 17f, secondary)
        c.label(Build.MODEL, 80f, 644f, 25f, white, 370f, bold = true)
        c.label("接收地址", 484f, 606f, 17f, secondary)
        c.label(endpoint?.ifBlank { "不可用" } ?: "正在连接…", 484f, 644f, 25f, white, 425f)
        val back = when {
            !failed -> "返回  退出接收"
            torrentError -> "返回  回到种子选片页"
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

    private fun playbackLabel(): String {
        preview?.let {
            val action = if (it.forward) "快进" else "快退"
            return if (it.speed > 0) "$action  ${it.speed}×" else action
        }
        return when (state) {
            "PLAYING" -> "正在播放"
            "PAUSED_PLAYBACK" -> "已暂停"
            else -> "正在缓冲…"
        }
    }

    private fun drawControls(c: Canvas) {
        val move = preview
        c.label(playbackLabel(), 76f, 499f, 21f, mint, bold = true)
        if (move != null) {
            val sign = if (move.forward) "+" else "−"
            c.label("$sign " + playbackTime(move.distance), 224f, 499f, 21f, white, bold = true)
        } else {
            resumedAt?.let { c.label("从 $it 继续播放", 232f, 499f, 21f, white, 335f) }
        }
        if (torrentStatus.isNotEmpty()) {
            val room = if (move != null) 815f else if (resumedAt != null) 660f else 900f
            c.label(torrentStatus, 1204f, 499f, 21f, mint, room, right = true)
        }
        c.label(title, 74f, 550f, 34f, white, 820f, bold = true)
        val position = move?.target ?: (elapsed * 1000L)
        val times = playbackTime(position) + if (duration > 0) "  /  " + playbackTime(duration * 1000L) else ""
        c.label(times, 1204f, 550f, 23f, if (move == null) white else mint, bold = move != null, right = true)
        brush.color = 0x55ffffff
        c.drawRoundRect(76f, 578f, 1204f, 585f, 4f, 4f, brush)
        brush.color = mint
        if (duration > 0) {
            val end = 76f + 1128f * (position / (1000f * duration)).coerceIn(0f, 1f)
            c.drawRoundRect(76f, 578f, end, 585f, 4f, 4f, brush)
            if (move != null) {
                val origin = 76f + 1128f * (elapsed.toFloat() / duration).coerceIn(0f, 1f)
                brush.color = white
                c.drawRoundRect(origin - 2f, 573f, origin + 2f, 590f, 2f, 2f, brush)
                brush.color = mint
            }
            c.drawCircle(end, 581.5f, if (move == null) 7f else 10f, brush)
        }
        if (move != null) {
            c.label("松开定位", 76f, 635f, 21f, white, bold = true)
            c.label(if (move.speed > 0) "松开后可用左右键微调 5 秒" else "按住越久，移动越快",
                255f, 635f, 21f, secondary)
            return
        }
        val center = if (state == "PAUSED_PLAYBACK") "确定  继续播放" else "确定  暂停"
        c.label(center, 76f, 635f, 21f, white)
        val arrows = when {
            fineSeek -> "左右键  微调 5 秒"
            seekable -> "左右键  跳 10 秒，长按加速"
            torrentStatus.isNotEmpty() -> "等待可定位的视频数据"
            else -> "可在电脑上调整进度"
        }
        c.label(arrows, 325f, 635f, 21f, if (fineSeek) mint else secondary)
        if (seekable) c.label("菜单  从头播放", 664f, 635f, 21f, secondary)
        c.label(if (torrentStatus.isEmpty()) "返回  结束投屏" else "返回  停止下载并清理缓存",
            1204f, 635f, 21f, secondary, right = true)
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
