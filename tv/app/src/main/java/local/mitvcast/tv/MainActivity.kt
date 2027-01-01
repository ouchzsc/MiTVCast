package local.mitvcast.tv

import android.app.Activity
import android.graphics.Bitmap
import android.graphics.Color
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.os.SystemClock
import android.view.Gravity
import android.view.KeyEvent
import android.view.PixelCopy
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
import androidx.media3.exoplayer.DefaultLoadControl
import androidx.media3.exoplayer.ExoPlayer
import androidx.media3.exoplayer.source.MediaSource
import androidx.media3.exoplayer.source.ProgressiveMediaSource
import androidx.media3.exoplayer.upstream.DefaultLoadErrorHandlingPolicy
import androidx.media3.exoplayer.upstream.LoadErrorHandlingPolicy
import okhttp3.HttpUrl.Companion.toHttpUrlOrNull
import okhttp3.OkHttpClient
import org.json.JSONObject
import java.net.Proxy
import kotlin.math.roundToInt

@UnstableApi
class MainActivity : Activity(), Player.Listener {
    private lateinit var surface: SurfaceView
    private lateinit var overlay: ReceiverOverlay
    private lateinit var library: MediaLibraries
    private lateinit var torrents: TorrentBrowser
    private lateinit var history: PlaybackHistory
    private var progress: PlaybackHistory.Session? = null
    private var download: TorrentSession? = null
    private var frameScheduled = false
    private val handler = Handler(Looper.getMainLooper())
    private var server: LanServer? = null
    private var player: ExoPlayer? = null
    private var remoteSeek: RemoteSeek? = null
    private var pausedForSeek = false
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
            download?.poll(player?.totalBufferedDuration ?: 0L) { overlay.torrentStatus = it }
            handler.postDelayed(this, 900)
        }
    }
    private val hide = Runnable {
        if (state == "PLAYING" && remoteSeek == null) {
            overlay.visibility = View.INVISIBLE
            overlay.resumedAt = null
        }
    }
    private val endFineSeek = Runnable { overlay.fineSeek = false }
    private val previewSeek = object : Runnable {
        override fun run() {
            val gesture = remoteSeek ?: return
            val exo = player ?: return
            val preview = gesture.preview(SystemClock.uptimeMillis())
            overlay.preview = preview
            // Keep taps responsive. Freeze the picture during a hold, but don't
            // restart the decoder or request new torrent pieces until key-up.
            if (preview.speed > 0 && exo.playWhenReady) {
                pausedForSeek = true
                exo.pause()
            }
            if (remoteSeek === gesture) handler.postDelayed(this, 50)
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        surface = SurfaceView(this)
        overlay = ReceiverOverlay(this)
        TorrentSession.cleanStale(cacheDir)
        val prefs = getSharedPreferences("playback", MODE_PRIVATE)
        history = PlaybackHistory(prefs.getString("positions", null)) {
            prefs.edit().putString("positions", it).apply()
        }
        torrents = TorrentBrowser(this, history, { source, id -> server?.requestTorrent(source, id) },
            ::playTorrent, ::showControls)
        torrents.view.visibility = View.INVISIBLE
        library = MediaLibraries(this, { source, id, offset -> server?.browse(source, id, offset) },
            { source, id, requestId -> server?.select(source, id, requestId) }, torrents::open,
            { source, id, token -> server?.thumbnail(source, id, token) })
            .apply { visibility = View.INVISIBLE }
        val root = FrameLayout(this).apply {
            setBackgroundColor(Color.BLACK)
            addView(surface, FrameLayout.LayoutParams(-1, -1, Gravity.CENTER))
            addView(this@MainActivity.overlay, FrameLayout.LayoutParams(-1, -1))
            addView(library, FrameLayout.LayoutParams(-1, -1))
            addView(torrents.view, FrameLayout.LayoutParams(-1, -1))
            addOnLayoutChangeListener { _, _, _, _, _, _, _, _, _ -> resizeVideo() }
        }
        setContentView(root)
    }

    @Suppress("DEPRECATION")
    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        if (!hasFocus) finishRemoteSeek()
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
        }, history::resumeSeconds, { peer, id ->
            server === current && state == "STOPPED" && !torrents.opened && library.acceptSelection(peer, id)
        }) { source, message ->
            if (server === current) {
                if (!torrents.receive(source, message)) library.receive(source, message)
                if (player == null) showControls()
            }
        }
        server = current
        current.start()
        tick.run()
    }

    override fun onStop() {
        library.reset()
        torrents.reset()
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
        val op = json.optString("op")
        // A command from the computer takes precedence over an unfinished preview.
        finishRemoteSeek(restorePlayback = op == "seek")
        when (op) {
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
        library.cancelPlaybackRequest()
        torrents.reset()
        releasePlayer()
        url = rawUrl
        title = json.optString("title").ifBlank { "来自电脑的视频" }
        live = json.optBoolean("live")
        offset = json.optInt("offset", 0).coerceAtLeast(0)
        if (json.has("mediaId")) {
            val id = json.getString("mediaId")
            progress = history.Session(PlaybackHistory.fileKey(id), live, offset)
            if (live && offset > 0 && offset == history.resumeSeconds(id)) {
                overlay.resumedAt = playbackTime(offset * 1000L)
            }
        }
        duration = json.optInt("duration", 0).coerceAtLeast(0)
        elapsed = 0
        error = ""
        val item = MediaItem.Builder().setUri(url).apply {
            if (live) setMimeType(MimeTypes.VIDEO_MP2T)
        }.build()
        val source = ProgressiveMediaSource.Factory(OkHttpDataSource.Factory(client))
            .createMediaSource(item)
        startPlayer(source)
    }

    private fun playTorrent(bytes: ByteArray, video: TorrentVideo) {
        releasePlayer()
        url = ""
        title = video.name
        live = false
        offset = 0
        elapsed = 0
        duration = 0
        error = ""
        val session = TorrentSession(cacheDir, bytes, video)
        download = session
        progress = history.Session(video.progressKey, live = false, offsetSeconds = 0)
        overlay.torrentStatus = "BT    正在连接下载节点…"
        // Only the extension is used for extractor selection. No HTTP server or local URI is exposed.
        val ext = video.name.substringAfterLast('.').lowercase()
        val source = ProgressiveMediaSource.Factory { TorrentDataSource(session) }
            .setLoadErrorHandlingPolicy(object : DefaultLoadErrorHandlingPolicy(0) {
                // The session has already retried the read for 90 seconds.
                // A Media3 retry would start a fresh timeout and hide the failure.
                override fun getRetryDelayMsFor(loadErrorInfo: LoadErrorHandlingPolicy.LoadErrorInfo): Long =
                    if (session.failure.isNotEmpty()) C.TIME_UNSET else super.getRetryDelayMsFor(loadErrorInfo)
            })
            .createMediaSource(MediaItem.fromUri("btstream:///video.$ext"))
        startPlayer(source)
        publish()
    }

    private fun startPlayer(source: MediaSource) {
        val builder = ExoPlayer.Builder(this)
        if (download != null) {
            builder.setLoadControl(DefaultLoadControl.Builder()
                .setBufferDurationsMs(10_000, 30_000, 2_000, 4_000)
                .setTargetBufferBytes(32 * 1024 * 1024).build())
        }
        val exo = builder.build()
        player = exo
        exo.addListener(this)
        exo.setVideoSurfaceView(surface)
        exo.setAudioAttributes(AudioAttributes.DEFAULT, true)
        // Give the extractor the saved position before preparation. An early seek from a
        // timeline callback can interrupt initial buffering, especially for torrent readers.
        val start = progress?.startPosition(duration * 1000L) ?: 0L
        if (start > 0) overlay.resumedAt = playbackTime(start)
        exo.setMediaSource(source, start)
        exo.prepare()
        exo.play()
    }

    private fun seek(position: Long) {
        val exo = player ?: return
        if (!live && exo.isCurrentMediaItemSeekable) {
            val limit = exo.duration.takeIf { it > 0 } ?: Long.MAX_VALUE
            val target = position.coerceIn(0, limit)
            progress?.manualSeek(target)
            overlay.resumedAt = null
            exo.seekTo(target)
        }
    }

    private fun beginRemoteSeek(exo: Player, event: KeyEvent, forward: Boolean) {
        if (event.repeatCount != 0 || remoteSeek?.keyCode == event.keyCode) return
        val fineTune = overlay.fineSeek
        finishRemoteSeek()
        if (!live && exo.isCurrentMediaItemSeekable) {
            val length = exo.duration.takeIf { it > 0 } ?: (duration * 1000L)
            remoteSeek = RemoteSeek(event.keyCode, forward, event.eventTime, exo.currentPosition, length, fineTune)
            overlay.resumedAt = null
            previewSeek.run()
        }
        showControls()
    }

    private fun finishRemoteSeek(releasedAt: Long? = null, restorePlayback: Boolean = true) {
        handler.removeCallbacks(endFineSeek)
        overlay.fineSeek = false
        val gesture = remoteSeek ?: return
        remoteSeek = null
        handler.removeCallbacks(previewSeek)
        overlay.preview = null
        val resume = pausedForSeek && restorePlayback
        pausedForSeek = false
        if (releasedAt != null) {
            val move = gesture.preview(releasedAt)
            seek(move.target)
            if (move.speed > 0 || gesture.fineTune) {
                overlay.fineSeek = true
                handler.postAtTime(endFineSeek, releasedAt + 2_000L)
            }
        }
        if (resume) player?.play()
        if (restorePlayback) showControls()
    }

    private fun recordPosition(exo: Player) {
        if (exo.playbackState == Player.STATE_READY && (live || exo.isCurrentMediaItemSeekable)) {
            progress?.observe(exo.currentPosition, paused = !exo.playWhenReady)
        }
    }

    private fun releasePlayer(completed: Boolean = false) {
        finishRemoteSeek(restorePlayback = false)
        frameScheduled = false
        player?.let { if (!completed) recordPosition(it) }
        progress?.finish(completed)
        progress = null
        overlay.resumedAt = null
        download?.stop()
        download = null
        overlay.torrentStatus = ""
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
            releasePlayer(completed = player.playbackState == Player.STATE_ENDED && player.playerError == null)
        }
        publish()
    }

    private fun describeError(failure: PlaybackException): String {
        download?.let {
            if (it.failure.isNotEmpty()) return it.failure
            return when (failure.errorCode / 1000) {
                2 -> "读取分片失败，请检查网络或电视存储空间"
                3 -> "无法识别视频格式，请换一个文件"
                4, 5 -> "电视无法直接解码此视频或音轨"
                else -> "BT 播放失败，请返回后重试"
            } + "（" + failure.errorCode + "）"
        }
        val reason = when (failure.errorCode / 1000) {
            2 -> "无法读取视频，请检查电脑的连接并重新投屏"
            3 -> "无法识别视频格式，请换一个视频试试"
            4 -> "电视无法解码此视频，请检查视频格式"
            5 -> "音频输出失败，请尝试音频兼容模式"
            else -> "播放失败，请在电脑上重新投屏"
        }
        return reason + "（" + failure.errorCode + "）"
    }

    override fun onRenderedFirstFrame() {
        // The TV already decoded this video at the viewer's request. Copy only the
        // video surface, never the display. A supplied cover always takes priority.
        if (Build.VERSION.SDK_INT < 24 || frameScheduled || download == null) return
        val key = torrents.libraryItem ?: return
        val active = player ?: return
        if (!library.needsFrame(key)) return
        frameScheduled = true
        handler.postDelayed({
            if (player !== active || !library.needsFrame(key) || !surface.holder.surface.isValid) {
                return@postDelayed
            }
            val w = minOf(384f, 216f * aspectRatio).roundToInt().coerceAtLeast(1)
            val h = minOf(216f, 384f / aspectRatio).roundToInt().coerceAtLeast(1)
            val frame = Bitmap.createBitmap(w, h, Bitmap.Config.ARGB_8888)
            try {
                PixelCopy.request(surface, frame, { status ->
                    if (status == PixelCopy.SUCCESS && player === active && torrents.libraryItem == key) {
                        library.rememberFrame(key, frame)
                    }
                }, handler)
            } catch (_: IllegalArgumentException) {
                // Surface was destroyed between the validity check and the request.
            }
        }, 1500)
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
        exo?.let {
            readPosition(it)
            recordPosition(it)
        }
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
        val choosing = state == "STOPPED" && torrents.opened
        torrents.view.visibility = if (choosing) View.VISIBLE else View.INVISIBLE
        val browsing = state == "STOPPED" && !choosing && library.opened
        library.display(browsing)
        overlay.canBrowse = library.connected && (error.isEmpty() || library.opened)
        overlay.torrentError = torrents.opened && error.isNotEmpty()
        overlay.visibility = if (browsing || choosing) View.INVISIBLE else View.VISIBLE
        handler.removeCallbacks(hide)
        if (state == "PLAYING" && remoteSeek == null) handler.postDelayed(hide, 3500)
    }

    override fun onKeyDown(keyCode: Int, event: KeyEvent): Boolean {
        val first = event.repeatCount == 0
        if (state == "STOPPED") {
            if (torrents.opened) return torrents.view.keyDown(keyCode, first) || super.onKeyDown(keyCode, event)
            if (keyCode == KeyEvent.KEYCODE_MENU || (!library.opened && keyCode == KeyEvent.KEYCODE_DPAD_UP)) {
                if (first) {
                    library.cancelPlaybackRequest()
                    torrents.favorites()
                }
                return true
            }
            if (library.keyDown(keyCode, first)) {
                showControls()
                return true
            }
        }
        val exo = player ?: return super.onKeyDown(keyCode, event)
        val forward = keyCode == KeyEvent.KEYCODE_DPAD_RIGHT || keyCode == KeyEvent.KEYCODE_MEDIA_FAST_FORWARD
        if (forward || keyCode == KeyEvent.KEYCODE_DPAD_LEFT || keyCode == KeyEvent.KEYCODE_MEDIA_REWIND) {
            beginRemoteSeek(exo, event, forward)
            return true
        }
        when (keyCode) {
            KeyEvent.KEYCODE_DPAD_CENTER, KeyEvent.KEYCODE_ENTER, KeyEvent.KEYCODE_MEDIA_PLAY_PAUSE ->
                if (first) {
                    val playing = exo.playWhenReady || pausedForSeek
                    finishRemoteSeek(restorePlayback = false)
                    if (playing) exo.pause() else exo.play()
                }
            KeyEvent.KEYCODE_MEDIA_PLAY, KeyEvent.KEYCODE_MEDIA_PAUSE -> {
                finishRemoteSeek(restorePlayback = false)
                if (keyCode == KeyEvent.KEYCODE_MEDIA_PLAY) exo.play() else exo.pause()
            }
            KeyEvent.KEYCODE_MEDIA_STOP -> stopPlayback()
            KeyEvent.KEYCODE_MENU, KeyEvent.KEYCODE_MEDIA_PREVIOUS -> if (first) {
                finishRemoteSeek()
                seek(0)
            }
            KeyEvent.KEYCODE_DPAD_UP, KeyEvent.KEYCODE_DPAD_DOWN, KeyEvent.KEYCODE_INFO -> Unit
            else -> return super.onKeyDown(keyCode, event)
        }
        showControls()
        return true
    }

    override fun onKeyUp(keyCode: Int, event: KeyEvent): Boolean {
        if (remoteSeek?.keyCode != keyCode) return super.onKeyUp(keyCode, event)
        finishRemoteSeek(if (event.isCanceled) null else event.eventTime)
        return true
    }

    @Suppress("DEPRECATION")
    @Deprecated("Required for TV remotes on older Android releases")
    override fun onBackPressed() {
        when {
            player != null || error.isNotEmpty() -> stopPlayback()
            torrents.back() -> showControls()
            library.back() -> showControls()
            else -> super.onBackPressed()
        }
    }
}
