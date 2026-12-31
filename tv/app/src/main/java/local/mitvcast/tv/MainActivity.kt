package local.mitvcast.tv

import android.app.Activity
import android.graphics.Color
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.view.Gravity
import android.view.KeyEvent
import android.view.SurfaceView
import android.view.View
import android.widget.FrameLayout
import androidx.media3.common.AudioAttributes
import androidx.media3.common.C
import androidx.media3.common.MediaItem
import androidx.media3.common.MimeTypes
import androidx.media3.common.PlaybackException
import androidx.media3.common.Player
import androidx.media3.common.VideoSize
import androidx.media3.common.util.UnstableApi
import androidx.media3.datasource.okhttp.OkHttpDataSource
import androidx.media3.exoplayer.ExoPlayer
import androidx.media3.exoplayer.source.ProgressiveMediaSource
import okhttp3.HttpUrl.Companion.toHttpUrlOrNull
import okhttp3.OkHttpClient
import org.json.JSONObject
import java.net.Proxy
import kotlin.math.roundToInt

@UnstableApi
class MainActivity : Activity(), Player.Listener {
    private lateinit var surface: SurfaceView
    private lateinit var overlay: ReceiverOverlay
    private lateinit var library: LibraryView
    private val handler = Handler(Looper.getMainLooper())
    private var server: LanServer? = null
    private var player: ExoPlayer? = null
    private var aspectRatio = 16f / 9
    private val client = OkHttpClient.Builder()
        .proxy(Proxy.NO_PROXY)
        .followRedirects(false)
        .followSslRedirects(false)
        .build()

    private var url = ""
    private var title = ""
    private var live = false
    private var offset = 0
    private var elapsed = 0
    private var duration = 0
    private var error = ""
    private var state = "STOPPED"

    private val tick = object : Runnable {
        override fun run() {
            if (server == null) return
            publish()
            handler.postDelayed(this, 900)
        }
    }
    private val hide = Runnable { if (state == "PLAYING") overlay.visibility = View.INVISIBLE }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        surface = SurfaceView(this)
        overlay = ReceiverOverlay(this)
        library = LibraryView(this, { id, offset -> server?.browse(id, offset) },
            { id -> server?.select(id) }).apply { visibility = View.INVISIBLE }
        val root = FrameLayout(this).apply {
            setBackgroundColor(Color.BLACK)
            addView(surface, FrameLayout.LayoutParams(-1, -1, Gravity.CENTER))
            addView(this@MainActivity.overlay, FrameLayout.LayoutParams(-1, -1))
            addView(library, FrameLayout.LayoutParams(-1, -1))
            addOnLayoutChangeListener { _, _, _, _, _, _, _, _, _ -> resizeVideo() }
        }
        setContentView(root)
    }

    @Suppress("DEPRECATION")
    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        if (hasFocus) {
            window.decorView.systemUiVisibility = View.SYSTEM_UI_FLAG_FULLSCREEN or
                View.SYSTEM_UI_FLAG_HIDE_NAVIGATION or View.SYSTEM_UI_FLAG_IMMERSIVE_STICKY or
                View.SYSTEM_UI_FLAG_LAYOUT_FULLSCREEN or View.SYSTEM_UI_FLAG_LAYOUT_HIDE_NAVIGATION or
                View.SYSTEM_UI_FLAG_LAYOUT_STABLE
        }
    }

    override fun onStart() {
        super.onStart()
        overlay.endpoint = null
        lateinit var current: LanServer
        current = LanServer(this, { if (server === current) command(it) }, {
            if (server === current) overlay.endpoint = it
        }) {
            if (server === current) {
                library.receive(it)
                if (player == null) showControls()
            }
        }
        server = current
        current.start()
        tick.run()
    }

    override fun onStop() {
        library.reset()
        stopPlayback()
        val previous = server
        server = null
        previous?.stop()
        handler.removeCallbacksAndMessages(null)
        overlay.visibility = View.INVISIBLE
        client.connectionPool.evictAll()
        super.onStop()
    }

    private fun command(json: JSONObject) {
        when (json.optString("op")) {
            "load" -> load(json)
            "stop" -> stopPlayback()
            "play" -> player?.play()
            "pause" -> player?.pause()
            "seek" -> seek(json.optLong("seconds", 0) * 1000L)
        }
        publish()
        showControls()
    }

    private fun load(json: JSONObject) {
        // LanServer pins this URL to the sending Mac. Do not resolve manifests or redirects.
        val rawUrl = json.optString("url")
        val parsed = rawUrl.toHttpUrlOrNull() ?: return
        if (parsed.scheme != "http" || parsed.username.isNotEmpty() || parsed.password.isNotEmpty()) return
        library.playbackStarted()
        releasePlayer()
        url = rawUrl
        title = json.optString("title").ifBlank { "来自 Mac 的视频" }
        live = json.optBoolean("live")
        offset = json.optInt("offset", 0).coerceAtLeast(0)
        duration = json.optInt("duration", 0).coerceAtLeast(0)
        elapsed = 0
        error = ""
        val item = MediaItem.Builder().setUri(url).apply {
            if (live) setMimeType(MimeTypes.VIDEO_MP2T)
        }.build()
        val source = ProgressiveMediaSource.Factory(OkHttpDataSource.Factory(client))
            .createMediaSource(item)
        val exo = ExoPlayer.Builder(this).build()
        player = exo
        exo.addListener(this)
        exo.setVideoSurfaceView(surface)
        exo.setAudioAttributes(AudioAttributes.DEFAULT, true)
        exo.setMediaSource(source)
        exo.prepare()
        exo.play()
    }

    private fun seek(position: Long) {
        val exo = player ?: return
        if (!live && exo.isCurrentMediaItemSeekable) {
            val limit = exo.duration.takeIf { it > 0 } ?: Long.MAX_VALUE
            exo.seekTo(position.coerceIn(0, limit))
        }
    }

    private fun releasePlayer() {
        player?.let {
            it.removeListener(this)
            it.clearVideoSurfaceView(surface)
            it.release()
        }
        player = null
    }

    private fun stopPlayback() {
        releasePlayer()
        error = ""
        url = ""
        elapsed = 0
        duration = 0
        offset = 0
        title = ""
        publish()
    }

    override fun onEvents(player: Player, events: Player.Events) {
        if (this.player !== player) return
        if (player.playbackState == Player.STATE_ENDED || player.playerError != null) {
            // Keep the last resource and position in the terminal report until stop or load.
            readPosition(player)
            player.playerError?.let { error = describeError(it) }
            releasePlayer()
        }
        publish()
    }

    private fun describeError(failure: PlaybackException): String {
        val reason = when (failure.errorCode / 1000) {
            2 -> "无法读取视频，请检查 Mac 的连接并重新投屏"
            3 -> "无法识别视频格式，请换一个视频试试"
            4 -> "电视无法解码此视频，请检查视频格式"
            5 -> "音频输出失败，请尝试音频兼容模式"
            else -> "播放失败，请在 Mac 上重新投屏"
        }
        return reason + "（" + failure.errorCode + "）"
    }

    override fun onVideoSizeChanged(videoSize: VideoSize) {
        if (videoSize.width > 0 && videoSize.height > 0) {
            aspectRatio = videoSize.width * videoSize.pixelWidthHeightRatio / videoSize.height
            resizeVideo()
        }
    }

    private fun resizeVideo() {
        val w = overlay.width
        val h = overlay.height
        if (w <= 0 || h <= 0 || !aspectRatio.isFinite() || aspectRatio <= 0f) return
        val width = minOf(w, (h * aspectRatio).roundToInt()).coerceAtLeast(1)
        val height = minOf(h, (w / aspectRatio).roundToInt()).coerceAtLeast(1)
        if (surface.layoutParams.width != width || surface.layoutParams.height != height) {
            surface.layoutParams = FrameLayout.LayoutParams(width, height, Gravity.CENTER)
        }
    }

    private fun readPosition(exo: Player) {
        elapsed = (exo.currentPosition.coerceAtLeast(0) / 1000).toInt()
        if (exo.duration != C.TIME_UNSET && exo.duration >= 1000) {
            duration = (exo.duration / 1000).toInt()
        }
    }

    private fun publish() {
        val exo = player
        exo?.let { readPosition(it) }
        val old = state
        state = when {
            error.isNotEmpty() -> "ERROR"
            exo == null -> "STOPPED"
            !exo.playWhenReady || exo.playbackSuppressionReason != Player.PLAYBACK_SUPPRESSION_REASON_NONE ->
                "PAUSED_PLAYBACK"
            exo.isPlaying -> "PLAYING"
            else -> "TRANSITIONING"
        }
        server?.broadcast(JSONObject().put("op", "state").put("state", state)
            .put("url", url).put("elapsed", elapsed).put("duration", duration).put("error", error))
        surface.keepScreenOn = exo != null
        // Only the TV display uses the original film timeline for a restarted stream.
        overlay.render(state, title, elapsed + offset, if (duration > 0) duration + offset else 0,
            error, !live && exo?.isCurrentMediaItemSeekable == true)
        if (old != state || exo == null) showControls()
    }

    private fun showControls() {
        val browsing = state == "STOPPED" && library.opened
        library.visibility = if (browsing) View.VISIBLE else View.INVISIBLE
        overlay.canBrowse = library.connected && (error.isEmpty() || library.opened)
        overlay.visibility = if (browsing) View.INVISIBLE else View.VISIBLE
        handler.removeCallbacks(hide)
        if (state == "PLAYING") handler.postDelayed(hide, 3500)
    }

    override fun onKeyDown(keyCode: Int, event: KeyEvent): Boolean {
        val first = event.repeatCount == 0
        if (state == "STOPPED" && library.keyDown(keyCode, first)) {
            showControls()
            return true
        }
        val exo = player ?: return super.onKeyDown(keyCode, event)
        when (keyCode) {
            KeyEvent.KEYCODE_DPAD_CENTER, KeyEvent.KEYCODE_ENTER, KeyEvent.KEYCODE_MEDIA_PLAY_PAUSE ->
                if (first) { if (exo.playWhenReady) exo.pause() else exo.play() }
            KeyEvent.KEYCODE_MEDIA_PLAY -> exo.play()
            KeyEvent.KEYCODE_MEDIA_PAUSE -> exo.pause()
            KeyEvent.KEYCODE_MEDIA_STOP -> stopPlayback()
            KeyEvent.KEYCODE_DPAD_LEFT, KeyEvent.KEYCODE_MEDIA_REWIND -> seek(exo.currentPosition - 10000)
            KeyEvent.KEYCODE_DPAD_RIGHT, KeyEvent.KEYCODE_MEDIA_FAST_FORWARD -> seek(exo.currentPosition + 10000)
            KeyEvent.KEYCODE_DPAD_UP, KeyEvent.KEYCODE_DPAD_DOWN, KeyEvent.KEYCODE_INFO -> Unit
            else -> return super.onKeyDown(keyCode, event)
        }
        showControls()
        return true
    }

    @Suppress("DEPRECATION")
    @Deprecated("Required for TV remotes on older Android releases")
    override fun onBackPressed() {
        when {
            player != null || error.isNotEmpty() -> stopPlayback()
            library.back() -> showControls()
            else -> super.onBackPressed()
        }
    }
}
