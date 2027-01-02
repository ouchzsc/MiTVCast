package local.mitvcast.tv

import android.annotation.SuppressLint
import android.content.Context
import android.content.Intent
import android.graphics.Color
import android.net.Uri
import android.view.Gravity
import android.webkit.RenderProcessGoneDetail
import android.webkit.WebResourceError
import android.webkit.WebResourceRequest
import android.webkit.WebResourceResponse
import android.webkit.WebSettings
import android.webkit.WebView
import android.webkit.WebViewClient
import android.widget.FrameLayout
import android.widget.TextView
import android.widget.Toast

/** A single, fixed CCTV page. Neither the LAN receiver nor an imported playlist can open a WebView. */
@SuppressLint("SetJavaScriptEnabled")
internal class LivePlayer(context: Context, val channel: LivePage) : FrameLayout(context) {
    private var browser: WebView? = null
    private var failed = false
    private val message = TextView(context).apply {
        setTextColor(Color.WHITE)
        setBackgroundColor(0xdb141417.toInt())
        setPadding(30, 16, 30, 16)
        textSize = 17f
        gravity = Gravity.CENTER
    }
    private val ready = Runnable { message.visibility = GONE }
    private val slow = Runnable {
        val web = browser ?: return@Runnable
        web.evaluateJavascript("!!document.querySelector('#player video')") { exists ->
            if (browser === web && (exists != "true" || web.alpha == 0f))
                hint("没有检测到播放器，请按菜单键重试或用浏览器打开")
        }
    }

    init {
        setBackgroundColor(Color.BLACK)
        keepScreenOn = true
        descendantFocusability = FOCUS_BLOCK_DESCENDANTS
        addView(message, LayoutParams(-2, -2, Gravity.BOTTOM or Gravity.CENTER_HORIZONTAL).apply {
            bottomMargin = (resources.displayMetrics.density * 28).toInt()
        })
        val web = try { WebView(context) } catch (_: Exception) { null }
        if (web == null) {
            hint("本机没有可用的网页播放器。按菜单键用浏览器打开，按返回键退出。")
        } else {
            browser = web
            // Don't flash the unscaled desktop navigation during a channel change.
            web.alpha = 0f
            web.setBackgroundColor(Color.BLACK)
            web.settings.apply {
                javaScriptEnabled = true
                domStorageEnabled = true
                mediaPlaybackRequiresUserGesture = false
                allowFileAccess = false
                allowContentAccess = false
                mixedContentMode = WebSettings.MIXED_CONTENT_NEVER_ALLOW
                // Request the landscape desktop layout instead of the phone app download page.
                userAgentString = userAgentString.replaceFirst(Regex("\\([^)]*\\)"), "(X11; Linux x86_64)")
                    .replace(" Mobile ", " ")
            }
            val layout = context.assets.open("player.js").bufferedReader().use { it.readText() }
            web.webViewClient = object : WebViewClient() {
                @Deprecated("Required on Android 6")
                override fun shouldOverrideUrlLoading(view: WebView, url: String) = url != channel.url

                override fun shouldOverrideUrlLoading(view: WebView, request: WebResourceRequest): Boolean =
                    if (request.isForMainFrame) request.url.toString() != channel.url else request.url.scheme != "https"

                override fun onPageFinished(view: WebView, url: String) {
                    if (browser !== view || failed || url != channel.url) return
                    view.evaluateJavascript(layout) {
                        if (browser !== view || failed) return@evaluateJavascript
                        view.alpha = 1f
                        hint(channel.title + "    左右换台    菜单重试    返回退出")
                        postDelayed(ready, 3800)
                    }
                }

                override fun onReceivedError(view: WebView, request: WebResourceRequest, error: WebResourceError) {
                    if (browser === view && request.isForMainFrame) unavailable()
                }

                override fun onReceivedHttpError(view: WebView, request: WebResourceRequest, error: WebResourceResponse) {
                    if (browser === view && request.isForMainFrame) unavailable()
                }

                override fun onRenderProcessGone(view: WebView, detail: RenderProcessGoneDetail): Boolean {
                    if (browser === view) {
                        close()
                        hint("网页播放器已退出，请按菜单键重试")
                    }
                    return true
                }
            }
            addView(web, 0, LayoutParams(-1, -1))
            hint("正在打开 " + channel.title)
            postDelayed(slow, 15000)
            web.loadUrl(channel.url)
        }
    }

    private fun unavailable() {
        failed = true
        removeCallbacks(slow)
        hint("加载失败，请按菜单键重试或用浏览器打开")
    }

    private fun hint(value: String) {
        removeCallbacks(ready)
        message.text = value
        message.visibility = VISIBLE
    }

    fun setPlaying(play: Boolean? = null) {
        val shouldPlay = play?.toString() ?: "v.paused"
        browser?.evaluateJavascript(
            "(() => {const v=document.querySelector('#player video'); if(v) $shouldPlay ? v.play() : v.pause()})()", null)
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
        removeCallbacks(slow)
        removeCallbacks(ready)
        val web = browser ?: return
        browser = null
        removeView(web)
        web.destroy()
    }
}
