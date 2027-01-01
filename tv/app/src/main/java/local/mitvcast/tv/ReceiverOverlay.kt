package local.mitvcast.tv

import android.content.Context
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.LinearGradient
import android.graphics.Paint
import android.graphics.Shader
import android.graphics.Typeface
import android.os.Build
import android.text.TextPaint
import android.text.TextUtils
import android.view.View

/** One 1280 × 720 design space keeps the TV's safe margins independent of device DPI. */
internal class ReceiverOverlay(context: Context) : View(context) {
    private val brush = TextPaint(Paint.ANTI_ALIAS_FLAG)
    private val white = TvStyle.WHITE
    private val secondary = TvStyle.SOFT
    private val accent = TvStyle.WARNING
    private val mark = context.getDrawable(R.drawable.mark)
    private val television = context.getDrawable(R.drawable.tv)
    private val shade = LinearGradient(0f, 365f, 0f, 720f,
        intArrayOf(Color.TRANSPARENT, 0xc000050e.toInt(), 0xf500050e.toInt()),
        floatArrayOf(0f, 0.34f, 1f), Shader.TileMode.CLAMP)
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
            updateDescription()
            invalidate()
        }

    var endpoint: String? = null
        set(value) {
            field = value
            updateDescription()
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
            "STOPPED" -> homeTitle() + "，" + Build.MODEL + "，" + endpoint.orEmpty() +
                if (canBrowse) "，按确定选择设备" else "，请在电脑上选择这台电视"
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
            canvas.drawColor(TvStyle.BASE)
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

    private fun homeTitle() = when {
        error.isNotEmpty() -> "播放失败"
        endpoint == "" -> "连接未就绪"
        endpoint == null -> "正在连接"
        canBrowse -> "本机信息"
        else -> "等待投屏"
    }

    private fun drawHome(c: Canvas) {
        c.brand(mark, brush)
        c.label("Android TV   ·   本机", 1204f, 61f, 20f, secondary, right = true)
        television?.apply { setBounds(728, 185, 1216, 490); draw(c) }
        val failed = error.isNotEmpty()
        c.label(homeTitle(), 76f, 249f, 48f, white, bold = true)
        when {
            failed -> {
                c.label(error, 78f, 318f, 22f, accent, 605f)
                c.label("按返回键退出播放，或从电脑重新投屏。", 78f, 361f, 22f, secondary)
            }
            endpoint == "" -> {
                c.label("请检查电视的网络连接。", 78f, 318f, 24f, secondary)
                c.label("连上网络后重新打开 MiTVCast。", 78f, 361f, 24f, secondary)
            }
            else -> {
                c.label("在同一网络的电脑上打开 MiTVCast，选择这台电视。", 78f, 318f, 23f, secondary, 610f)
                c.label("点「共享目录」用遥控器选片，或直接投屏。", 78f, 361f, 23f, secondary, 610f)
                if (canBrowse) {
                    brush.color = white
                    c.drawRoundRect(78f, 407f, 319f, 465f, 8f, 8f, brush)
                    c.label("确定   选择设备", 115f, 444f, 23f, TvStyle.INK, bold = true)
                }
            }
        }
        brush.color = 0x30ffffff
        c.drawRect(76f, 566f, 1204f, 567f, brush)
        c.label("本机型号", 76f, 606f, 18f, secondary)
        c.label(Build.MODEL, 76f, 648f, 24f, white, 370f, bold = true)
        c.label("接收地址", 484f, 606f, 18f, secondary)
        c.label(endpoint?.ifBlank { "不可用" } ?: "正在连接…", 484f, 648f, 24f, white, 390f)
        if (!failed) c.label("↑  种子收藏", 1204f, 607f, 20f, secondary, right = true)
        val back = when {
            !failed -> "返回  退出接收"
            torrentError -> "返回  回到种子选片页"
            canBrowse -> "返回  回到媒体库"
            else -> "返回  回到等待界面"
        }
        c.label(back, 1204f, 648f, 20f, secondary, right = true)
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
        c.label(playbackLabel(), 76f, 499f, 21f, white, bold = true)
        if (move != null) {
            val sign = if (move.forward) "+" else "−"
            c.label("$sign " + playbackTime(move.distance), 224f, 499f, 21f, white, bold = true)
        } else {
            resumedAt?.let { c.label("从 $it 继续播放", 232f, 499f, 21f, white, 335f) }
        }
        if (torrentStatus.isNotEmpty()) {
            val room = if (move != null) 815f else if (resumedAt != null) 660f else 900f
            c.label(torrentStatus, 1204f, 499f, 21f, white, room, right = true)
        }
        c.label(title, 74f, 550f, 34f, white, 820f, bold = true)
        val position = move?.target ?: (elapsed * 1000L)
        val times = playbackTime(position) + if (duration > 0) "  /  " + playbackTime(duration * 1000L) else ""
        c.label(times, 1204f, 550f, 23f, white, bold = move != null, right = true)
        brush.color = 0x55ffffff
        c.drawRoundRect(76f, 578f, 1204f, 585f, 4f, 4f, brush)
        brush.color = TvStyle.ACCENT
        if (duration > 0) {
            val end = 76f + 1128f * (position / (1000f * duration)).coerceIn(0f, 1f)
            c.drawRoundRect(76f, 578f, end, 585f, 4f, 4f, brush)
            if (move != null) {
                val origin = 76f + 1128f * (elapsed.toFloat() / duration).coerceIn(0f, 1f)
                brush.color = white
                c.drawRoundRect(origin - 2f, 573f, origin + 2f, 590f, 2f, 2f, brush)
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
        c.label(arrows, 325f, 635f, 21f, if (fineSeek) white else secondary)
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
