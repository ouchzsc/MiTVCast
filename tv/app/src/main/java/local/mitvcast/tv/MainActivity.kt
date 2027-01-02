package local.mitvcast.tv

import android.app.Activity
import android.content.Intent
import android.graphics.Color
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.os.SystemClock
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
import androidx.media3.exoplayer.hls.HlsMediaSource
import androidx.media3.exoplayer.source.MediaSource
import androidx.media3.exoplayer.source.ProgressiveMediaSource
import okhttp3.HttpUrl.Companion.toHttpUrlOrNull
import okhttp3.OkHttpClient
import org.json.JSONObject
import java.net.Proxy
import java.security.MessageDigest
import kotlin.math.roundToInt

@UnstableApi
class MainActivity : Activity(), Player.Listener {
    private lateinit var surface: SurfaceView
    private lateinit var overlay: ReceiverOverlay
    private lateinit var subtitles: PlaybackSubtitles
    private lateinit var library: MediaLibraries
    private val onlineHttp = OnlineHttp()
    private val vod = VodBridge()
    private lateinit var online: OnlineLibrary
    private enum class OnlineOrigin { TV, COMPUTER }
    private var onlineOrigin: OnlineOrigin? = null
        set(value) {
            field = value
            overlay.onlineSource = value == OnlineOrigin.TV
        }
    private var intro: StartupMark? = null
    private var skipKey: Int? = null
    private lateinit var history: PlaybackHistory
    private var progress: PlaybackHistory.Session? = null
    private var playingVod: VodPlaying? = null
    private val handler = Handler(Looper.getMainLooper())
    private var server: LanServer? = null
    private var player: ExoPlayer? = null
    private var remoteSeek: RemoteSeek? = null
    private var pausedForSeek = false
    // A user dismissal survives buffering and a replacement stream for the same seek.
    private var controlsDismissed = false
    private var aspectRatio = 16f / 9
    private val client = OkHttpClient.Builder()
        .proxy(Proxy.NO_PROXY)
        .followRedirects(false)
        .followSslRedirects(false)
        .build()

    private var url = ""
    private var title = ""
    private var live = false
    private var liveMediaId: String? = null
    private var liveSeek: LiveSeek? = null
    private var followUp: Int? = null
    private val seekTimeout = Runnable {
        liveSeek?.clear()
        player?.let { checkPlaybackEnd(it) }
        publish()
        if (!controlsDismissed) showControls()
    }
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
    private val hide = Runnable {
        if (state == "PLAYING" && remoteSeek == null) hideControls()
    }

    private fun hideControls() {
        handler.removeCallbacks(hide)
        overlay.visibility = View.INVISIBLE
        subtitles.setControlsVisible(false)
        overlay.resumedAt = null
    }

    private fun dismissProgress(): Boolean {
        if (player == null || subtitles.menu.opened || overlay.visibility != View.VISIBLE) return false
        // Cancel a held preview without committing a seek. Only resume if the hold paused playback.
        finishRemoteSeek()
        controlsDismissed = true
        hideControls()
        return true
    }

    private val endFineSeek = Runnable { overlay.fineSeek = false }
    private val previewSeek = object : Runnable {
        override fun run() {
            val gesture = remoteSeek ?: return
            val exo = player ?: return
            val preview = gesture.preview(SystemClock.uptimeMillis())
            overlay.preview = preview
            // Keep taps responsive. Freeze the picture during a hold, but don't
            // restart the decoder until key-up.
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
        subtitles = PlaybackSubtitles(this)
        overlay = ReceiverOverlay(this).apply { visibility = View.INVISIBLE }
        val prefs = getSharedPreferences("playback", MODE_PRIVATE)
        history = PlaybackHistory(prefs.getString("positions", null)) {
            prefs.edit().putString("positions", it).apply()
        }
        online = OnlineLibrary(this, onlineHttp, vod, history) { entry, channel, playing ->
            playOnline(entry, channel, OnlineOrigin.TV, playing)
        }
        library = MediaLibraries(this, { kind -> online.open(kind); showControls() }, { source, id, offset -> server?.browse(source, id, offset) },
            { source, id, requestId -> server?.select(source, id, requestId) },
            { source, id, token, backdrop -> server?.artwork(source, id, token, backdrop) })
        val root = FrameLayout(this).apply {
            setBackgroundColor(Color.BLACK)
            addView(surface, FrameLayout.LayoutParams(-1, -1, Gravity.CENTER))
            addView(this@MainActivity.overlay, FrameLayout.LayoutParams(-1, -1))
            addView(subtitles.view, FrameLayout.LayoutParams(-1, -1, Gravity.CENTER))
            addView(subtitles.menu, FrameLayout.LayoutParams(-1, -1))
            addView(library, FrameLayout.LayoutParams(-1, -1))
            addView(online.view, FrameLayout.LayoutParams(-1, -1))
            addOnLayoutChangeListener { _, _, _, _, _, _, _, _, _ -> resizeVideo() }
        }
        if (savedInstanceState == null && motionEnabled(this)) {
            intro = StartupMark(this) { mark ->
                if (intro === mark) intro = null
                root.removeView(mark)
            }
            root.addView(intro, FrameLayout.LayoutParams(-1, -1))
        }
        setContentView(root)
    }

    @Suppress("DEPRECATION")
    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        if (!hasFocus) {
            intro?.dismiss()
            skipKey = null
            finishRemoteSeek()
        } else {
            window.decorView.systemUiVisibility = View.SYSTEM_UI_FLAG_FULLSCREEN or
                View.SYSTEM_UI_FLAG_HIDE_NAVIGATION or View.SYSTEM_UI_FLAG_IMMERSIVE_STICKY or
                View.SYSTEM_UI_FLAG_LAYOUT_FULLSCREEN or View.SYSTEM_UI_FLAG_LAYOUT_HIDE_NAVIGATION or
                View.SYSTEM_UI_FLAG_LAYOUT_STABLE
            intro?.start()
        }
    }

    override fun onPause() {
        intro?.dismiss()
        skipKey = null
        super.onPause()
    }

    override fun onStart() {
        super.onStart()
        overlay.endpoint = null
        lateinit var current: LanServer
        current = LanServer(this, { if (server === current) command(it) }, {
            if (server === current) overlay.endpoint = it
        }, history::resumeSeconds, { peer, id ->
            server === current && state == "STOPPED" && library.acceptSelection(peer, id)
        }, onlineHttp::validate, vod) { source, message ->
            if (server === current) {
                library.receive(source, message)
                if (player == null && message.optString("op") != "backdrop") showControls()
            }
        }
        server = current
        current.start()
        tick.run()
    }

    @Deprecated("Activity result callback for the system document picker")
    override fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        if (online.onFileResult(requestCode, data?.data?.takeIf { resultCode == RESULT_OK })) {
            showControls()
        } else {
            super.onActivityResult(requestCode, resultCode, data)
        }
    }

    override fun onStop() {
        online.reset()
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

    override fun onDestroy() {
        online.destroy()
        super.onDestroy()
    }

    private fun command(json: JSONObject) {
        val op = json.optString("op")
        if (op == "loadOnline") {
            intro?.dismiss()
            library.cancelPlaybackRequest()
            val entry = OnlineEntry(json.getString("title"), json.getString("url"), hls = json.getBoolean("hls"))
            playOnline(entry, json.getBoolean("live"), OnlineOrigin.COMPUTER)
            return
        }
        // A local online session belongs to the TV remote. For computer selections
        // LanServer restricts controls to the socket that started the current item.
        if (onlineOrigin == OnlineOrigin.TV && op != "load") return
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
        if (op != "load" || !controlsDismissed) showControls()
    }

    private fun load(json: JSONObject) {
        // LanServer pins this URL to the sending computer. Do not resolve manifests or redirects.
        val rawUrl = json.optString("url")
        val parsed = rawUrl.toHttpUrlOrNull() ?: return
        if (parsed.scheme != "http" || parsed.username.isNotEmpty() || parsed.password.isNotEmpty()) return
        // Incoming playback has priority, including while the start sound is being prepared.
        intro?.dismiss()
        library.cancelPlaybackRequest()
        val nextId = json.optString("mediaId").ifEmpty { null }
        val continuing = live && json.optBoolean("live") && player != null &&
            nextId != null && nextId == liveMediaId && !json.has("requestId")
        val stayPaused = continuing && player?.playWhenReady == false
        val queued = if (continuing) liveSeek?.followUp(json.optInt("offset")) else null
        val fineTune = continuing && overlay.fineSeek
        releasePlayer(continuing = continuing)
        onlineOrigin = null
        overlay.onlineLive = false
        url = rawUrl
        title = json.optString("title").ifBlank { "来自电脑的视频" }
        live = json.optBoolean("live")
        offset = json.optInt("offset", 0).coerceAtLeast(0)
        liveMediaId = if (live) nextId else null
        if (nextId != null) {
            val id = nextId
            progress = history.Session(PlaybackHistory.fileKey(id), live, offset)
            if (live && !continuing && offset > 0 && offset == history.resumeSeconds(id)) {
                overlay.resumedAt = playbackTime(offset * 1000L)
            }
        }
        duration = json.optInt("duration", 0).coerceAtLeast(0)
        if (json.has("liveSeek")) {
            liveSeek = LiveSeek(offset, duration)
            followUp = queued
            if (fineTune) enableFineSeek()
        }
        elapsed = 0
        error = ""
        val item = MediaItem.Builder().setUri(url).apply {
            if (live) setMimeType(if (parsed.encodedPath.endsWith("/video.mkv"))
                MimeTypes.VIDEO_MATROSKA else MimeTypes.VIDEO_MP2T)
        }.build()
        val source = ProgressiveMediaSource.Factory(OkHttpDataSource.Factory(client))
            .createMediaSource(item)
        startPlayer(source, stayPaused)
    }

    private fun playOnline(entry: OnlineEntry, channel: Boolean, origin: OnlineOrigin, playing: VodPlaying? = null) {
        val address = runCatching { onlineHttp.validate(entry.url) }.getOrNull() ?: return
        releasePlayer()
        onlineOrigin = origin
        overlay.onlineLive = channel
        // Private online URLs, including signed queries, never enter LAN state or history.
        url = ""
        offset = 0
        elapsed = 0
        duration = 0
        title = entry.title.takeUnless { it.isBlank() || "://" in it || '?' in it } ?: "在线播放"
        live = channel
        error = ""
        playingVod = playing
        if (playing != null) {
            progress = history.Session(playing.key, false, 0)
        } else if (!channel) {
            val key = MessageDigest.getInstance("SHA-256").digest(address.toByteArray())
                .joinToString("") { "%02x".format(it) }
            progress = history.Session("online:$key", false, 0)
        }
        val data = OkHttpDataSource.Factory(onlineHttp.client)
        val item = MediaItem.fromUri(address)
        val source = if (entry.hls || item.localConfiguration?.uri?.path?.endsWith(".m3u8", true) == true) {
            HlsMediaSource.Factory(data).createMediaSource(item)
        } else {
            ProgressiveMediaSource.Factory(data).createMediaSource(item)
        }
        startPlayer(source, paused = false)
        publish()
        showControls()
    }

    private fun startPlayer(source: MediaSource, paused: Boolean) {
        val exo = ExoPlayer.Builder(this).build()
        player = exo
        exo.trackSelectionParameters = exo.trackSelectionParameters.buildUpon()
            .setPreferredTextLanguages("zh-Hans", "zh", "zh-Hant")
            .setSelectUndeterminedTextLanguage(true)
            .build()
        exo.addListener(this)
        exo.setVideoSurfaceView(surface)
        exo.setAudioAttributes(AudioAttributes.DEFAULT, true)
        // Give the extractor the saved position before preparation. An early seek from a
        // timeline callback can interrupt initial buffering.
        val start = progress?.startPosition(duration * 1000L) ?: 0L
        if (start > 0) overlay.resumedAt = playbackTime(start)
        exo.setMediaSource(source, start)
        exo.playWhenReady = !paused
        exo.prepare()
    }

    private fun seekable(exo: Player): Boolean =
        if (live) liveSeek != null && server?.canSeek(url) == true else exo.isCurrentMediaItemSeekable

    private fun seek(position: Long) {
        val exo = player ?: return
        if (live) {
            val stream = liveSeek ?: return
            followUp = null
            if (stream.request(position) { server?.requestSeek(url, it) == true }) {
                overlay.resumedAt = null
                handler.removeCallbacks(seekTimeout)
                handler.postDelayed(seekTimeout, 8_000)
                publish()
            }
        } else if (exo.isCurrentMediaItemSeekable) {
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
        if (seekable(exo)) {
            val length = liveSeek?.lengthMs ?: exo.duration.takeIf { it > 0 } ?: (duration * 1000L)
            val origin = followUp?.let { it * 1000L } ?: liveSeek?.originMs(exo.currentPosition)
                ?: exo.currentPosition
            remoteSeek = RemoteSeek(event.keyCode, forward, event.eventTime, origin, length, fineTune)
            overlay.resumedAt = null
            previewSeek.run()
        }
        showControls()
    }

    private fun enableFineSeek() {
        overlay.fineSeek = true
        handler.removeCallbacks(endFineSeek)
        handler.postDelayed(endFineSeek, 2_000)
    }

    private fun finishRemoteSeek(releasedAt: Long? = null, restorePlayback: Boolean = true) {
        val gesture = remoteSeek ?: return
        handler.removeCallbacks(endFineSeek)
        overlay.fineSeek = false
        remoteSeek = null
        handler.removeCallbacks(previewSeek)
        overlay.preview = null
        val resume = pausedForSeek && restorePlayback
        pausedForSeek = false
        if (releasedAt != null) {
            val move = gesture.preview(releasedAt)
            seek(move.target)
            if (move.speed > 0 || gesture.fineTune) enableFineSeek()
        }
        if (resume) player?.play()
        if (restorePlayback) showControls()
    }

    private fun recordPosition(exo: Player) {
        if (exo.playbackState == Player.STATE_READY && (live || exo.isCurrentMediaItemSeekable)) {
            progress?.observe(exo.currentPosition, paused = !exo.playWhenReady)
        }
    }

    private fun releasePlayer(completed: Boolean = false, continuing: Boolean = false) {
        if (!continuing) controlsDismissed = false
        finishRemoteSeek(restorePlayback = false)
        handler.removeCallbacks(endFineSeek)
        overlay.fineSeek = false
        if (!continuing && liveSeek?.pending == true) server?.cancelSeek(url)
        handler.removeCallbacks(seekTimeout)
        liveMediaId = null
        liveSeek = null
        followUp = null
        player?.let { if (!completed) recordPosition(it) }
        progress?.finish(completed)
        playingVod?.let { online.finishVod(it, duration * 1000L, completed) }
        playingVod = null
        progress = null
        overlay.resumedAt = null
        player?.let {
            it.removeListener(this)
            it.clearVideoSurfaceView(surface)
            it.release()
        }
        player = null
        subtitles.reset(keepOff = continuing)
        overlay.hasSubtitles = false
    }

    private fun stopPlayback() {
        releasePlayer()
        overlay.onlineLive = false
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
        subtitles.update(player, events)
        overlay.hasSubtitles = subtitles.available
        if (player.playbackState == Player.STATE_READY) {
            followUp?.let { target ->
                followUp = null
                seek(target * 1000L)
            }
        }
        checkPlaybackEnd(player)
        publish()
    }

    private fun checkPlaybackEnd(player: Player) {
        // Closing the old HTTP pipe can race the replacement load on the socket.
        if (liveSeek?.pending == true) return
        if (player.playbackState == Player.STATE_ENDED || player.playerError != null) {
            // Keep the last resource and position in the terminal report until stop or load.
            readPosition(player)
            player.playerError?.let { error = describeError(it) }
            releasePlayer(completed = player.playbackState == Player.STATE_ENDED && player.playerError == null)
        }
    }

    private fun describeError(failure: PlaybackException): String {
        if (onlineOrigin != null) return when (failure.errorCode / 1000) {
            2 -> "无法连接在线片源，请返回重试或更换线路"
            3, 4 -> "这台电视不支持当前格式，请返回更换片源"
            else -> "在线播放失败，请返回重试"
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
        subtitles.resize(width, height, h)
        if (surface.layoutParams.width != width || surface.layoutParams.height != height) {
            surface.layoutParams = FrameLayout.LayoutParams(width, height, Gravity.CENTER)
        }
    }

    private fun readPosition(exo: Player) {
        elapsed = (exo.currentPosition.coerceAtLeast(0) / 1000).toInt()
        if (!live && exo.duration != C.TIME_UNSET && exo.duration >= 1000) {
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
        val report = JSONObject().put("op", "state")
        if (onlineOrigin != null) {
            if (onlineOrigin == OnlineOrigin.COMPUTER) {
                // Older senders use a nonzero duration as permission to seek.
                val seekDuration = if (!live && exo?.isCurrentMediaItemSeekable == true) duration else 0
                server?.publishOnline(state, elapsed, seekDuration, error)
            }
            // Other sockets (including old clients) only ever see an idle receiver.
            if (state == "STOPPED") {
                // The next periodic tick is public again, even after natural completion.
                elapsed = 0
                duration = 0
                title = ""
                onlineOrigin = null
                overlay.onlineLive = false
            }
            report.put("state", "STOPPED").put("url", "").put("elapsed", 0).put("duration", 0).put("error", "")
        } else {
            report.put("state", state).put("url", url).put("elapsed", elapsed)
                .put("duration", duration).put("error", error)
        }
        server?.broadcast(report)
        surface.keepScreenOn = exo != null
        // Only the TV display uses the original film timeline for a restarted stream.
        val target = liveSeek?.target
        overlay.render(if (target != null) "TRANSITIONING" else state, title, target ?: (elapsed + offset),
            if (duration > 0) duration + offset else 0, error, exo != null && seekable(exo))
        if (exo == null || (old != state && !controlsDismissed)) showControls()
    }

    private fun showControls() {
        controlsDismissed = false
        val browsing = state == "STOPPED" && library.opened
        online.display(browsing)
        library.display(browsing && !online.opened)
        overlay.canBrowse = error.isEmpty() || library.opened
        val visible = !browsing && !subtitles.menu.opened
        overlay.visibility = if (visible) View.VISIBLE else View.INVISIBLE
        subtitles.setControlsVisible(visible && player != null)
        handler.removeCallbacks(hide)
        if (state == "PLAYING" && remoteSeek == null) handler.postDelayed(hide, 3500)
    }

    override fun onKeyDown(keyCode: Int, event: KeyEvent): Boolean {
        if (skipKey == keyCode && event.repeatCount > 0) return true
        if (intro != null && keyCode != KeyEvent.KEYCODE_VOLUME_UP &&
            keyCode != KeyEvent.KEYCODE_VOLUME_DOWN && keyCode != KeyEvent.KEYCODE_VOLUME_MUTE) {
            skipKey = keyCode
            intro?.dismiss()
            return true
        }
        val first = event.repeatCount == 0
        // Handle the physical press before auto-hide can run between DOWN and UP.
        if (first && keyCode == KeyEvent.KEYCODE_BACK && dismissProgress()) {
            skipKey = keyCode
            return true
        }
        if (state == "STOPPED" && online.opened) {
            return online.keyDown(keyCode, first) || super.onKeyDown(keyCode, event)
        }
        if (state == "STOPPED" && library.keyDown(keyCode, first)) {
            showControls()
            return true
        }
        val exo = player ?: return super.onKeyDown(keyCode, event)
        if (subtitles.menu.key(keyCode, first) { subtitles.choose(exo, it) }) {
            showControls()
            return true
        }
        if (subtitles.available && (keyCode == KeyEvent.KEYCODE_DPAD_DOWN || keyCode == KeyEvent.KEYCODE_CAPTIONS)) {
            if (first) {
                finishRemoteSeek()
                subtitles.open()
                showControls()
            }
            return true
        }
        if (onlineOrigin == OnlineOrigin.TV && live) {
            val delta = when (keyCode) {
                KeyEvent.KEYCODE_CHANNEL_UP, KeyEvent.KEYCODE_DPAD_RIGHT -> 1
                KeyEvent.KEYCODE_CHANNEL_DOWN, KeyEvent.KEYCODE_DPAD_LEFT -> -1
                else -> 0
            }
            if (delta != 0) {
                if (first) online.channel(delta)
                return true
            }
        }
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
        if (skipKey == keyCode) {
            skipKey = null
            return true
        }
        if (remoteSeek?.keyCode != keyCode) return super.onKeyUp(keyCode, event)
        finishRemoteSeek(if (event.isCanceled) null else event.eventTime)
        return true
    }

    @Suppress("DEPRECATION")
    @Deprecated("Required for TV remotes on older Android releases")
    override fun onBackPressed() {
        when {
            intro != null -> intro?.dismiss()
            subtitles.menu.opened -> { subtitles.menu.close(); showControls() }
            dismissProgress() -> return
            player != null || error.isNotEmpty() -> stopPlayback()
            online.opened -> { online.back(); showControls() }
            library.back() -> showControls()
            else -> super.onBackPressed()
        }
    }
}
