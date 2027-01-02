package local.mitvcast.tv

import android.content.Context
import android.graphics.Canvas
import android.graphics.LinearGradient
import android.graphics.Paint
import android.graphics.Path
import android.graphics.Shader
import android.graphics.Typeface
import android.os.Handler
import android.os.Looper
import android.text.TextPaint
import android.text.TextUtils
import android.view.KeyEvent
import android.widget.FrameLayout
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale
import java.util.TimeZone
import java.util.concurrent.Executors

/** Built-in channels stay separate from user playlists, media URLs and the receiver protocol. */
internal class LiveGuide(
    context: Context, private val http: OnlineHttp,
    private val subscriptions: () -> Unit, private val manage: () -> Unit,
    private val menu: (String, List<String>, (Int) -> Unit) -> Unit
) : FrameLayout(context) {
    private val main = Handler(Looper.getMainLooper())
    private val workers = Executors.newFixedThreadPool(2)
    private val channels = OfficialLive.catalog(context.assets.open("official.json").bufferedReader().use { it.readText() })
    private val mark = context.getDrawable(R.drawable.mark)
    private val pen = TextPaint(Paint.ANTI_ALIAS_FLAG)
    private val time = SimpleDateFormat("M 月 d 日  HH:mm", Locale.CHINA).apply {
        timeZone = TimeZone.getTimeZone("Asia/Shanghai")
    }
    private val tabs = listOf("CCTV", "NBA", "我的订阅", "刷新")
    private var tab = 0
    private var nba = false
    private var selected = -1
    private var rows = emptyList<LivePage>()
    private var programs = emptyMap<String, LiveProgram>()
    private var previews = emptyList<LivePreview>()
    private var loading = false
    private var failed = false
    private var previewLoading = false
    private var previewFailed = false
    private var nextSchedule = 0L
    private var closed = false
    private var showing = true
    private var player: LivePlayer? = null
    private val update = Runnable { refresh() }

    init {
        setWillNotDraw(false)
        refresh()
    }

    fun display(show: Boolean) {
        if (showing == show) return
        showing = show
        if (show) refresh() else {
            main.removeCallbacks(update)
            stopPlayer()
        }
    }

    private fun refresh() {
        if (loading || closed || !showing) return
        main.removeCallbacks(update)
        val started = System.currentTimeMillis()
        if (nba && started >= nextSchedule) schedule()
        loading = true
        programs = programs.filterValues { it.endMs > started }
        render()
        workers.execute {
            val current = runCatching { OfficialLive.programs(http::fetch) }.getOrNull()
            main.post {
                if (closed) return@post
                loading = false
                if (!showing) return@post
                failed = current == null
                val now = System.currentTimeMillis()
                programs = (current ?: programs).filterValues { it.endMs > now }
                render()
                val next = programs.values.minOfOrNull { it.endMs - now } ?: 60_000L
                main.postDelayed(update, (next + 500L).coerceIn(2_000L, 60_000L))
            }
        }
    }

    private fun schedule() {
        if (previewLoading || closed) return
        previewLoading = true
        workers.execute {
            val list = runCatching { OfficialLive.previews(http::fetch) }.getOrNull()
            main.post {
                if (closed) return@post
                previewLoading = false
                previewFailed = list == null
                nextSchedule = System.currentTimeMillis() + if (previewFailed) 60_000 else 900_000
                previews = list.orEmpty()
                render()
            }
        }
    }

    private fun render() {
        val prior = rows.getOrNull(selected)?.id
        rows = channels.filter { channel ->
            val current = programs[channel.id] ?: return@filter false
            !nba || (channel.id in listOf("cctv5", "cctv5plus", "cctv16") && OfficialLive.isNBAGame(current.title))
        }
        if (prior != null) selected = rows.indexOfFirst { it.id == prior }
        if (player?.channel?.let { it !in rows } == true) stopPlayer()
        val item = rows.getOrNull(selected)
        contentDescription = if (item == null) tabs[tab] else item.title + "，" + programs[item.id]?.title
        invalidate()
    }

    fun stopPlayer(): Boolean {
        val active = player ?: return false
        player = null
        active.close()
        removeView(active)
        invalidate()
        return true
    }

    fun close() {
        closed = true
        main.removeCallbacksAndMessages(null)
        workers.shutdownNow()
        stopPlayer()
    }

    private fun play(channel: LivePage) {
        if ((programs[channel.id]?.endMs ?: 0L) <= System.currentTimeMillis()) return refresh()
        stopPlayer()
        player = LivePlayer(context, channel).also { addView(it, LayoutParams(-1, -1)) }
    }

    private fun playingKey(active: LivePlayer, key: Int, first: Boolean): Boolean {
        when (key) {
            KeyEvent.KEYCODE_MENU -> if (first) {
                menu(active.channel.title, listOf("重新加载", "在浏览器打开", "返回频道列表")) { choice ->
                    if (player !== active) return@menu
                    if ((programs[active.channel.id]?.endMs ?: 0L) <= System.currentTimeMillis()) {
                        stopPlayer()
                        refresh()
                        return@menu
                    }
                    when (choice) {
                        0 -> play(active.channel)
                        1 -> active.external()
                        2 -> stopPlayer()
                    }
                }
            }
            KeyEvent.KEYCODE_DPAD_CENTER, KeyEvent.KEYCODE_ENTER, KeyEvent.KEYCODE_NUMPAD_ENTER,
            KeyEvent.KEYCODE_MEDIA_PLAY_PAUSE -> if (first) active.setPlaying()
            KeyEvent.KEYCODE_MEDIA_PLAY -> if (first) active.setPlaying(true)
            KeyEvent.KEYCODE_MEDIA_PAUSE -> if (first) active.setPlaying(false)
            KeyEvent.KEYCODE_MEDIA_STOP -> if (first) stopPlayer()
            KeyEvent.KEYCODE_CHANNEL_UP, KeyEvent.KEYCODE_DPAD_RIGHT,
            KeyEvent.KEYCODE_CHANNEL_DOWN, KeyEvent.KEYCODE_DPAD_LEFT -> if (first && rows.size > 1) {
                val delta = if (key == KeyEvent.KEYCODE_CHANNEL_UP || key == KeyEvent.KEYCODE_DPAD_RIGHT) 1 else -1
                selected = (selected + delta + rows.size) % rows.size
                play(rows[selected])
            }
            else -> return false
        }
        return true
    }

    fun keyDown(key: Int, first: Boolean): Boolean {
        player?.let { return playingKey(it, key, first) }
        when (key) {
            KeyEvent.KEYCODE_MENU -> if (first) manage()
            KeyEvent.KEYCODE_DPAD_UP -> if (selected >= 0) selected = maxOf(-1, selected - 3)
            KeyEvent.KEYCODE_DPAD_DOWN -> if (rows.isNotEmpty()) {
                if (selected < 0) selected = 0
                else if (selected / 3 < rows.lastIndex / 3) selected = minOf(rows.lastIndex, selected + 3)
            }
            KeyEvent.KEYCODE_DPAD_LEFT, KeyEvent.KEYCODE_DPAD_RIGHT -> {
                val direction = if (key == KeyEvent.KEYCODE_DPAD_LEFT) -1 else 1
                if (selected >= 0) selected = (selected + direction).coerceIn(rows.indices)
                else {
                    tab = (tab + direction + tabs.size) % tabs.size
                    if (tab < 2) {
                        nba = tab == 1
                        if (nba && System.currentTimeMillis() >= nextSchedule) schedule()
                    }
                }
            }
            KeyEvent.KEYCODE_DPAD_CENTER, KeyEvent.KEYCODE_ENTER, KeyEvent.KEYCODE_NUMPAD_ENTER,
            KeyEvent.KEYCODE_MEDIA_PLAY -> if (first) {
                when {
                    selected >= 0 -> play(rows[selected])
                    tab == 2 -> { subscriptions(); return true }
                    tab == 3 -> { refresh(); if (nba) schedule() }
                    rows.isNotEmpty() -> selected = 0
                    else -> { refresh(); if (nba) schedule() }
                }
            }
            else -> return false
        }
        render()
        return true
    }

    override fun onDraw(c: Canvas) {
        val scale = minOf(width / 1280f, height / 720f)
        if (scale <= 0f) return
        c.save()
        c.translate((width - 1280 * scale) / 2, (height - 720 * scale) / 2)
        c.scale(scale, scale)
        c.libraryHeader(mark, pen, "电视直播", 220f)
        val widths = listOf(124f, 114f, 155f, 104f)
        var left = 1204f - widths.sum() - 36f
        for ((index, title) in tabs.withIndex()) {
            val w = widths[index]
            val focus = selected < 0 && index == tab
            pen.color = when {
                focus -> TvStyle.WHITE
                index == (if (nba) 1 else 0) -> TvStyle.ACCENT
                else -> TvStyle.PANEL
            }
            c.drawRoundRect(left, 44f, left + w, 94f, 10f, 10f, pen)
            c.label(title, left + w / 2, 77f, 22f, if (focus) TvStyle.INK else TvStyle.WHITE, w, true, true)
            left += w + 12
        }
        c.label(if (nba) "NBA 转播" else "CCTV 频道", 76f, 145f, 27f, TvStyle.WHITE, 350f, true)
        val status = when {
            loading && programs.isEmpty() -> "正在读取央视节目单…"
            failed -> "暂时无法读取节目，请检查网络后刷新"
            nba -> "央视体育  ·  北京时间"
            else -> "央视网  ·  ${rows.size} 个频道"
        }
        c.label(status, 1204f, 145f, 19f, TvStyle.SOFT, 650f, right = true)
        for ((index, channel) in rows.withIndex()) {
            val x = 76f + 380f * (index % 3)
            val y = 165f + 79f * (index / 3)
            val focus = selected == index
            pen.color = if (focus) TvStyle.WHITE else TvStyle.PANEL
            c.drawRoundRect(x, y, x + 368f, y + 70f, 10f, 10f, pen)
            c.label(channel.title, x + 18f, y + 29f, 22f, if (focus) TvStyle.INK else TvStyle.WHITE, 322f, true)
            val title = programs[channel.id]?.title.orEmpty()
            c.label(if (nba) OfficialLive.matchup(title) else title, x + 18f, y + 56f, 17f,
                if (focus) 0xff444448.toInt() else TvStyle.SOFT, 330f)
            if (focus || nba) {
                pen.color = TvStyle.ACCENT
                c.drawCircle(x + 343f, y + 21f, 5f, pen)
            }
        }
        if (nba) {
            val upcoming = previews.filter { it.startMs > System.currentTimeMillis() }
            if (upcoming.isNotEmpty()) {
                c.preview(upcoming, if (rows.isEmpty()) 170f else 252f)
            } else {
                val text = when {
                    previewLoading -> "正在读取转播预告…"
                    previewFailed -> "暂时无法读取转播预告"
                    rows.isEmpty() -> "今明两天暂无已排定的 NBA 转播"
                    else -> "今明两天暂无更多转播安排"
                }
                c.label(text, 640f, 370f, 24f, TvStyle.SOFT, 900f, center = true)
            }
        } else if (rows.isEmpty() && !loading) {
            c.label(if (failed) "请选择「刷新」重试" else "暂无标明免会员的频道，请稍后刷新",
                640f, 370f, 24f, TvStyle.SOFT, 900f, center = true)
        }
        c.label("方向键  选择       确定  打开       菜单  订阅管理       返回  上一级",
            640f, 671f, 19f, TvStyle.SOFT, 1128f, center = true)
        c.restore()
    }

    private fun Canvas.preview(upcoming: List<LivePreview>, top: Float) {
        val height = if (rows.isEmpty()) 260f else 188f
        val first = upcoming.first()
        val station = channels.firstOrNull { it.id == first.channel }?.title.orEmpty()
        save()
        translate(76f, top)
        clipPath(Path().apply { addRoundRect(0f, 0f, 1128f, height, 16f, 16f, Path.Direction.CW) })
        pen.shader = LinearGradient(350f, 0f, 1128f, height, TvStyle.PANEL, 0xff750e22.toInt(), Shader.TileMode.CLAMP)
        drawRect(0f, 0f, 1128f, height, pen)
        pen.shader = null
        val y = height / 2
        label("下一场预告   ·   $station", 36f, y - 44f, 21f, 0xffffa3aa.toInt(), 740f, true)
        label(OfficialLive.matchup(first.title), 36f, y + 17f, 38f, TvStyle.WHITE, 740f, true)
        label(time.format(Date(first.startMs)), 36f, y + 68f, 23f, TvStyle.WHITE, 740f)
        // Basketball half-court, cropped to the right edge of the preview.
        translate(1128f, y)
        pen.style = Paint.Style.STROKE
        pen.strokeWidth = 3f
        pen.color = 0x46ff9c9c
        drawCircle(-45f, 0f, 212f, pen)
        drawRect(-158f, -66f, 4f, 66f, pen)
        drawCircle(-158f, 0f, 49f, pen)
        drawLine(-32f, -23f, -32f, 23f, pen)
        drawCircle(-45f, 0f, 10f, pen)
        pen.style = Paint.Style.FILL
        restore()
        for ((i, item) in upcoming.drop(1).withIndex()) {
            val y0 = top + height + 10f + 61f * i
            pen.color = TvStyle.PANEL
            drawRoundRect(76f, y0, 1204f, y0 + 53f, 9f, 9f, pen)
            label(time.format(Date(item.startMs)), 96f, y0 + 34f, 20f, TvStyle.WHITE, 200f)
            label(OfficialLive.matchup(item.title), 312f, y0 + 34f, 20f, TvStyle.WHITE, 646f)
            label(channels.find { it.id == item.channel }?.title.orEmpty(), 1186f, y0 + 34f, 19f,
                TvStyle.SOFT, 210f, right = true)
        }
        if (rows.isEmpty() && upcoming.size == 1)
            label("比赛开播后，这里会显示央视标明免会员的场次。", 76f, top + height + 49f, 20f, TvStyle.SOFT, 1000f)
    }

    private fun Canvas.label(value: String, x: Float, y: Float, size: Float, color: Int, limit: Float,
                             bold: Boolean = false, center: Boolean = false, right: Boolean = false) {
        pen.textSize = size
        pen.typeface = if (bold) Typeface.DEFAULT_BOLD else Typeface.DEFAULT
        pen.textAlign = if (center) Paint.Align.CENTER else if (right) Paint.Align.RIGHT else Paint.Align.LEFT
        pen.color = color
        drawText(TextUtils.ellipsize(value, pen, limit, TextUtils.TruncateAt.END).toString(), x, y, pen)
    }
}
