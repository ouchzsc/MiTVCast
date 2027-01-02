package local.mitvcast.tv

import android.content.Context
import android.content.Intent
import android.graphics.Color
import android.net.Uri
import android.view.Gravity
import android.widget.FrameLayout
import android.widget.TextView
import android.widget.Toast
import org.mozilla.geckoview.AllowOrDeny
import org.mozilla.geckoview.GeckoResult
import org.mozilla.geckoview.GeckoRuntime
import org.mozilla.geckoview.GeckoSession
import org.mozilla.geckoview.GeckoSession.NavigationDelegate.LoadRequest
import org.mozilla.geckoview.GeckoSession.PermissionDelegate
import org.mozilla.geckoview.GeckoSession.PermissionDelegate.ContentPermission
import org.mozilla.geckoview.GeckoSessionSettings
import org.mozilla.geckoview.GeckoView
import org.mozilla.geckoview.MediaSession

internal class LivePlayer(context: Context, val channel: LivePage) : FrameLayout(context) {
    private val runtime = GeckoRuntime.getDefault(context.applicationContext)
    private val view = GeckoView(context)
    private val browser = GeckoSession(GeckoSessionSettings.Builder()
        .userAgentMode(GeckoSessionSettings.USER_AGENT_MODE_DESKTOP)
        .build())
    private var media: MediaSession? = null
    private var playing = false
    private var closed = false
    private val message = TextView(context).apply {
        setTextColor(Color.WHITE)
        setBackgroundColor(0xdb141417.toInt())
        setPadding(30, 16, 30, 16)
        textSize = 17f
        gravity = Gravity.CENTER
        text = "正在打开 " + channel.title
    }

    init {
        setBackgroundColor(Color.BLACK)
        keepScreenOn = true
        descendantFocusability = FOCUS_BLOCK_DESCENDANTS
        addView(view, LayoutParams(-1, -1))
        addView(message, LayoutParams(-2, -2, Gravity.BOTTOM or Gravity.CENTER_HORIZONTAL).apply {
            bottomMargin = (resources.displayMetrics.density * 28).toInt()
        })
        browser.navigationDelegate = object : GeckoSession.NavigationDelegate {
            override fun onLoadRequest(session: GeckoSession, request: LoadRequest) =
                GeckoResult.fromValue(if (request.uri == channel.url) AllowOrDeny.ALLOW else AllowOrDeny.DENY)
            override fun onSubframeLoadRequest(session: GeckoSession, request: LoadRequest) =
                GeckoResult.fromValue(if (request.uri.startsWith("https://")) AllowOrDeny.ALLOW else AllowOrDeny.DENY)
        }
        browser.permissionDelegate = object : PermissionDelegate {
            override fun onContentPermissionRequest(session: GeckoSession, perm: ContentPermission): GeckoResult<Int> {
                val allowed = Uri.parse(perm.uri).host == "tv.cctv.com" &&
                    (perm.permission == PermissionDelegate.PERMISSION_AUTOPLAY_AUDIBLE ||
                        perm.permission == PermissionDelegate.PERMISSION_AUTOPLAY_INAUDIBLE)
                return GeckoResult.fromValue(if (allowed) ContentPermission.VALUE_ALLOW else ContentPermission.VALUE_DENY)
            }
        }
        browser.mediaSessionDelegate = object : MediaSession.Delegate {
            override fun onActivated(session: GeckoSession, mediaSession: MediaSession) { media = mediaSession }
            override fun onPlay(session: GeckoSession, mediaSession: MediaSession) {
                playing = true
                message.visibility = GONE
                android.util.Log.i("MiLive", "play")
            }
            override fun onPause(session: GeckoSession, mediaSession: MediaSession) {
                playing = false
                android.util.Log.i("MiLive", "pause")
            }
        }
        browser.progressDelegate = object : GeckoSession.ProgressDelegate {
            override fun onPageStop(session: GeckoSession, success: Boolean) {
                android.util.Log.i("MiLive","finished " + success)
                if (!success) message.text = "加载失败，请按菜单键重试或用浏览器打开"
                else message.visibility = GONE
            }
        }
        browser.open(runtime)
        view.setSession(browser)
        runtime.webExtensionController.ensureBuiltIn("resource://android/assets/cctv/", "tv@mitvcast.local")
            .accept({ if (!closed) browser.loadUri(channel.url) }, {
                android.util.Log.e("MiLive", "extension", it)
                // GeckoResult.accept uses the creating looper, here the view's UI looper.
                @Suppress("WrongThread")
                message.text = "加载失败，请按菜单键重试或用浏览器打开"
            })
    }

    fun setPlaying(play: Boolean? = null) {
        if (play ?: !playing) media?.play() else media?.pause()
    }

    fun external() {
        val intent = Intent(Intent.ACTION_VIEW, Uri.parse(channel.url)).addCategory(Intent.CATEGORY_BROWSABLE)
        try {
            context.startActivity(intent)
        } catch (_: Exception) {
            Toast.makeText(context, "未找到可打开央视网的浏览器", Toast.LENGTH_LONG).show()
        }
    }

    fun close() {
        closed = true
        view.releaseSession()
        browser.close()
    }
}
