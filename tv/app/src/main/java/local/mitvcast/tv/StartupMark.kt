package local.mitvcast.tv

import android.animation.ValueAnimator
import android.app.KeyguardManager
import android.content.Context
import android.graphics.Canvas
import android.graphics.LinearGradient
import android.graphics.Matrix
import android.graphics.Paint
import android.graphics.Path
import android.graphics.RadialGradient
import android.graphics.Shader
import android.media.AudioAttributes
import android.media.AudioManager
import android.media.MediaPlayer
import android.os.Build
import android.os.PowerManager
import android.os.SystemClock
import android.provider.Settings
import android.view.View

internal fun motionEnabled(context: Context) = runCatching {
    if (Build.VERSION.SDK_INT >= 26) ValueAnimator.areAnimatorsEnabled()
    else Settings.Global.getFloat(context.contentResolver, Settings.Global.ANIMATOR_DURATION_SCALE, 1f) > 0f
}.getOrDefault(false)

/** A single foreground launch. Discovery, page loading and incoming casts run independently. */
internal class StartupMark(context: Context, private val remove: (StartupMark) -> Unit) : View(context) {
    private val paint = Paint(Paint.ANTI_ALIAS_FLAG)
    private val mask = Path()
    private val shape = Path().apply {
        moveTo(1f, 26f); lineTo(1f, 2f); lineTo(6f, 2f); lineTo(17f, 13f)
        lineTo(28f, 2f); lineTo(33f, 2f); lineTo(33f, 26f); lineTo(26f, 26f)
        lineTo(26f, 13f); lineTo(17f, 22f); lineTo(8f, 13f); lineTo(8f, 26f); close()
    }
    private val left = Path().apply {
        moveTo(1f, 2f); lineTo(6f, 2f); lineTo(17f, 13f); lineTo(17f, 22f); close()
    }
    private val right = Path().apply {
        moveTo(28f, 2f); lineTo(33f, 2f); lineTo(17f, 22f); lineTo(17f, 13f); close()
    }
    private val glow = RadialGradient(17f, 14f, 32f,
        intArrayOf(0xaff10a23.toInt(), 0x53de0018, 0x00c90016), floatArrayOf(0f, .38f, 1f), Shader.TileMode.CLAMP)
    private val sweep = LinearGradient(-8f, 0f, 8f, 0f,
        intArrayOf(0x00ffffff, 0x66ff8590, 0xfffef7eb.toInt(), 0x47ff6872, 0x00ffffff),
        floatArrayOf(0f, .42f, .5f, .58f, 1f), Shader.TileMode.CLAMP)
    private val transform = Matrix()
    private var chime: MediaPlayer? = null
    private var ready = false
    private var requested = false
    private var closed = false
    private var startMs = -1L
    private val finish = Runnable { dismiss() }
    private val begin = Runnable {
        if (!closed && startMs < 0) {
            if (!hasWindowFocus() || !motionEnabled(context)) {
                dismiss()
            } else {
                startMs = SystemClock.uptimeMillis()
                if (ready && audible()) runCatching { chime?.start() }.onFailure { releaseSound() }
                else releaseSound()
                postDelayed(finish, StartupMotion.END)
                invalidate()
            }
        }
    }

    init {
        importantForAccessibility = View.IMPORTANT_FOR_ACCESSIBILITY_NO
        if (audible()) runCatching {
            val player = MediaPlayer()
            chime = player
            player.setAudioAttributes(AudioAttributes.Builder()
                .setUsage(AudioAttributes.USAGE_MEDIA)
                .setContentType(AudioAttributes.CONTENT_TYPE_SONIFICATION).build())
            requireNotNull(resources.openRawResourceFd(R.raw.mitv_start)).use { file ->
                player.setDataSource(file.fileDescriptor, file.startOffset, file.length)
            }
            player.setOnErrorListener { failed, _, _ ->
                if (chime === failed) releaseSound()
                true
            }
            player.setOnPreparedListener { prepared ->
                if (chime === prepared) {
                    ready = true
                    if (requested) {
                        removeCallbacks(begin)
                        postOnAnimation(begin)
                    }
                }
            }
            player.prepareAsync()
        }.onFailure { releaseSound() }
    }

    private fun audible() = runCatching {
        val audio = context.getSystemService(AudioManager::class.java) ?: return@runCatching false
        !audio.isStreamMute(AudioManager.STREAM_MUSIC) && audio.getStreamVolume(AudioManager.STREAM_MUSIC) > 0 &&
            context.getSystemService(PowerManager::class.java)?.isInteractive == true &&
            context.getSystemService(KeyguardManager::class.java)?.isKeyguardLocked == false
    }.getOrDefault(false)

    fun start() {
        if (closed || requested) return
        requested = true
        // A slow audio service must not delay the picker or start the hit out of sync.
        if (ready || chime == null) postOnAnimation(begin) else postDelayed(begin, 120)
    }

    private fun releaseSound() {
        chime?.release()
        chime = null
    }

    fun dismiss() {
        if (closed) return
        closed = true
        removeCallbacks(begin)
        removeCallbacks(finish)
        releaseSound()
        remove(this)
    }

    override fun onDraw(c: Canvas) {
        if (closed) return
        if (startMs < 0) {
            c.drawColor(TvStyle.BASE)
            return
        }
        val t = SystemClock.uptimeMillis() - startMs
        val alpha = 1f - StartupMotion.exit(t)
        if (alpha <= 0f) return
        c.drawColor((TvStyle.BASE and 0xffffff) or ((alpha * 255).toInt() shl 24))
        val zoom = minOf(width * .18f / 32f, height * .25f / 24f) * StartupMotion.scale(t)
        val stroke = StartupMotion.stroke(t)
        val bloom = StartupMotion.bloom(t)
        c.save()
        c.translate(width * .5f, height * .5f)
        c.scale(zoom, zoom)
        c.translate(-17f, -14f)
        paint.shader = glow
        paint.alpha = ((.24f * stroke + .76f * bloom) * 255 * alpha).toInt()
        c.drawCircle(17f, 14f, 32f, paint)
        paint.shader = null

        if (stroke < 1f) reveal(c, stroke)
        if (alpha < 1f) c.saveLayerAlpha(0f, 0f, 34f, 28f, (alpha * 255).toInt())
        paint.color = 0xfff51328.toInt()
        c.drawPath(shape, paint)
        paint.color = 0xffbd0818.toInt()
        c.drawPath(left, paint)
        paint.color = 0xffff2d3a.toInt()
        c.drawPath(right, paint)
        if (stroke < 1f || bloom > 0) {
            if (stroke >= 1f) {
                transform.setRotate(16f)
                transform.postTranslate(-15f + 56f * (t - StartupMotion.HIT) / 410f, 0f)
            }
            sweep.setLocalMatrix(transform)
            paint.shader = sweep
            paint.alpha = if (stroke < 1f) 230 else (130 * bloom).toInt()
            c.drawPath(shape, paint)
            paint.shader = null
        }
        if (alpha < 1f) c.restore()
        c.restore()
        postInvalidateOnAnimation()
    }

    // Trace both edges of the ribbon. The light follows the moving cross-section
    // and passes over the folded faces once the two uprights are complete.
    private fun reveal(c: Canvas, progress: Float) {
        val step = progress * 4f
        mask.rewind()
        mask.moveTo(1f, 26f)
        when {
            step < 1f -> edge(1f, 26f - 24f * step, 8f, 26f - 13f * step)
            step < 2f -> {
                val f = step - 1f
                mask.lineTo(1f, 2f)
                val x = 1f + 16f * f
                if (x > 6f) mask.lineTo(6f, 2f)
                edge(x, 2f + (x - 6f).coerceAtLeast(0f), 8f + 9f * f, 13f + 9f * f)
            }
            else -> {
                mask.lineTo(1f, 2f); mask.lineTo(6f, 2f); mask.lineTo(17f, 13f)
                if (step < 3f) {
                    val f = step - 2f
                    val x = 17f + 16f * f
                    if (x > 28f) mask.lineTo(28f, 2f)
                    edge(x, 2f + (28f - x).coerceAtLeast(0f), 17f + 9f * f, 22f - 9f * f)
                } else {
                    val f = step - 3f
                    mask.lineTo(28f, 2f); mask.lineTo(33f, 2f)
                    edge(33f, 2f + 24f * f, 26f, 13f + 13f * f)
                    mask.lineTo(26f, 13f)
                }
                mask.lineTo(17f, 22f)
            }
        }
        if (step >= 1f) mask.lineTo(8f, 13f)
        mask.lineTo(8f, 26f)
        mask.close()
        c.clipPath(mask)
    }

    private fun edge(x1: Float, y1: Float, x2: Float, y2: Float) {
        mask.lineTo(x1, y1)
        mask.lineTo(x2, y2)
        val angle = Math.toDegrees(kotlin.math.atan2((y2 - y1).toDouble(), (x2 - x1).toDouble())).toFloat()
        transform.setRotate(angle - 90f)
        transform.postTranslate((x1 + x2) / 2f, (y1 + y2) / 2f)
    }
}
