package local.mitvcast.tv

import android.app.Activity
import android.app.AlertDialog
import android.content.Context
import android.os.Handler
import android.os.Looper
import android.text.InputFilter
import android.text.InputType
import android.view.KeyEvent
import android.view.View
import android.view.inputmethod.EditorInfo
import android.widget.EditText
import android.widget.FrameLayout
import android.widget.Toast
import okhttp3.HttpUrl.Companion.toHttpUrlOrNull
import org.json.JSONArray
import java.util.concurrent.Executors
import java.util.concurrent.Future

/** Local to the TV. Subscription addresses never travel over the LAN protocol. */
internal class OnlineLibrary(
    private val activity: Activity,
    private val http: OnlineHttp,
    private val play: (OnlineEntry, Boolean) -> Unit
) {
    val view = OnlinePanel(activity).apply { visibility = View.GONE }
    var opened = false
        private set
    private val prefs = activity.getSharedPreferences("online", Context.MODE_PRIVATE)
    private val workers = Executors.newFixedThreadPool(2)
    private val main = Handler(Looper.getMainLooper())
    private val catalog = OnlineCatalog(http::fetch)
    private var task: Future<*>? = null
    private var revision = 0L
    private var dialog: AlertDialog? = null
    private var kind = OnlineKind.LIVE
    private val live get() = kind == OnlineKind.LIVE
    private var sources = mutableListOf<String>()
    private var rows = emptyList<OnlineEntry>()
    private var visible = emptyList<OnlineEntry>()
    private var parent: Page? = null
    private var selected = 0
    private var action = 0
    private var status = ""
    private var toolbar = emptyList<String>()
    private var filter = ""
    private data class Page(val rows: List<OnlineEntry>, val visible: List<OnlineEntry>, val index: Int, val filter: String)

    fun open(next: OnlineKind) {
        kind = next
        opened = true
        val list = runCatching { JSONArray(prefs.getString(kind.name, "[]")) }.getOrNull()
        sources = MutableList(minOf(16, list?.length() ?: 0)) { list!!.optString(it) }
            .mapNotNull { runCatching { http.validate(it) }.getOrNull() }.distinct().toMutableList()
        reload()
    }

    fun display(show: Boolean) {
        view.visibility = if (opened && show) View.VISIBLE else View.GONE
        if (!show) dialog?.dismiss()
    }

    private fun cancel() {
        revision++
        task?.cancel(true)
        task = null
    }

    fun reset() {
        cancel()
        opened = false
        display(false)
        rows = emptyList()
        visible = emptyList()
        parent = null
    }

    fun destroy() {
        reset()
        workers.shutdownNow()
        http.close()
    }

    private fun label(address: String): String {
        val host = address.toHttpUrlOrNull()?.host.orEmpty()
        val index = sources.indexOf(address)
        return if (sources.size <= 1 || index < 0) host else "订阅 ${index + 1}  ·  $host"
    }

    private fun save() {
        prefs.edit().putString(kind.name, JSONArray(sources).toString()).apply()
        reload()
    }

    private fun reload() {
        cancel()
        parent = null
        rows = emptyList()
        filter = ""
        if (sources.isEmpty()) {
            status = if (live) "添加 M3U 频道列表或 M3U8 直播地址。" else
                "添加 MP4、M3U8 视频地址、M3U 片单或 TVBox 纯数据订阅。"
            show(emptyList())
        } else read(null)
    }

    private fun read(entry: OnlineEntry?) {
        cancel()
        val stamp = revision
        val address = sources.first()
        val isLive = live
        status = if (entry == null) "正在读取订阅…" else "正在读取分集…"
        rows = emptyList()
        filter = ""
        visible = emptyList()
        selected = 0
        action = -1
        task = workers.submit {
            val result = runCatching {
                val list = if (entry != null) catalog.episodes(entry) else catalog.load(address, isLive)
                list.filter { runCatching { http.validate(it.url) }.isSuccess }
            }
            main.post {
                if (!opened || stamp != revision) return@post
                task = null
                rows = result.getOrNull().orEmpty()
                status = if (rows.isNotEmpty()) "" else
                    (result.exceptionOrNull() as? IllegalArgumentException)?.message?.take(70)
                        ?: "没有可播放的公网节目，请检查订阅。"
                show(rows)
            }
        }
        render()
    }

    private fun show(list: List<OnlineEntry>, index: Int = 0) {
        visible = list
        selected = index.coerceIn(0, maxOf(0, list.lastIndex))
        action = if (visible.isEmpty()) 0 else -1
        render()
    }

    private fun render() {
        toolbar = when {
            task != null -> emptyList()
            sources.isEmpty() -> listOf("添加订阅")
            rows.isEmpty() -> listOf("重试", "订阅管理")
            visible.isEmpty() -> listOf("显示全部", "搜索", "订阅管理")
            else -> listOf("分组", "搜索", "刷新", "订阅管理")
        }
        val header = parent?.let { it.visible[it.index].title } ?: kind.title
        val sub = sources.firstOrNull()?.let(::label).orEmpty()
        view.render(live, header, filter.ifBlank { sub }, visible, selected, status, toolbar, action)
    }

    private fun choose() {
        if (task != null) return
        val entry = visible.getOrNull(selected)
        when (toolbar.getOrNull(action)) {
            "添加订阅" -> edit()
            "订阅管理" -> manage()
            "刷新", "重试" -> read(parent?.let { it.visible[it.index] })
            "显示全部" -> applyFilter()
            "搜索" -> text("搜索当前列表", "输入片名或频道名", false) { query ->
                if (query.isBlank()) applyFilter() else applyFilter("搜索 · $query") { it.title.contains(query, true) }
            }
            "分组" -> {
                val names = listOf("全部") + rows.map { it.group }.distinct().filter { it.isNotBlank() }
                menu("分组", names) { i ->
                    if (i == 0) applyFilter() else applyFilter(names[i]) { it.group == names[i] }
                }
            }
            else -> if (entry != null) {
                if (entry.detail) {
                    parent = Page(rows, visible, selected, filter)
                    read(entry)
                } else play(entry, live)
            }
        }
    }

    private fun applyFilter(name: String = "", accept: (OnlineEntry) -> Boolean = { true }) {
        filter = name
        val result = rows.filter(accept)
        status = if (result.isEmpty()) "没有匹配的节目" else ""
        show(result)
    }

    fun channel(step: Int): Boolean {
        if (!opened || !live || visible.isEmpty()) return false
        val index = (selected + step + visible.size) % visible.size
        val entry = visible[index]
        if (entry.detail) return false
        selected = index
        render()
        play(entry, true)
        return true
    }

    fun back() {
        val previous = parent
        when {
            visible.isNotEmpty() && action >= 0 -> { action = -1; render() }
            filter.isNotEmpty() -> applyFilter()
            previous != null -> {
                cancel()
                parent = null
                rows = previous.rows
                filter = previous.filter
                status = ""
                show(previous.visible, previous.index)
            }
            else -> reset()
        }
    }

    fun keyDown(key: Int, first: Boolean): Boolean {
        when (key) {
            KeyEvent.KEYCODE_BACK -> return false
            KeyEvent.KEYCODE_MENU -> if (first) manage()
            KeyEvent.KEYCODE_DPAD_CENTER, KeyEvent.KEYCODE_ENTER, KeyEvent.KEYCODE_NUMPAD_ENTER,
            KeyEvent.KEYCODE_MEDIA_PLAY -> if (first) choose()
            KeyEvent.KEYCODE_DPAD_UP -> if (visible.isNotEmpty() && action < 0) {
                if (selected == 0) action = 0 else selected--
            }
            KeyEvent.KEYCODE_DPAD_DOWN -> if (visible.isNotEmpty()) {
                if (action >= 0) action = -1 else selected = minOf(selected + 1, visible.lastIndex)
            }
            KeyEvent.KEYCODE_DPAD_LEFT, KeyEvent.KEYCODE_PAGE_UP,
            KeyEvent.KEYCODE_DPAD_RIGHT, KeyEvent.KEYCODE_PAGE_DOWN -> {
                val delta = if (key == KeyEvent.KEYCODE_DPAD_LEFT || key == KeyEvent.KEYCODE_PAGE_UP) -1 else 1
                if (action >= 0 && toolbar.isNotEmpty()) action = (action + delta).coerceIn(toolbar.indices)
                else if (visible.isNotEmpty()) selected = (selected + 6 * delta).coerceIn(visible.indices)
            }
            else -> return false
        }
        render()
        return true
    }

    private fun present(next: AlertDialog) {
        dialog = next
        next.setOnDismissListener { if (dialog === next) dialog = null }
        next.show()
    }

    private fun menu(title: String, items: List<String>, choose: (Int) -> Unit) {
        present(AlertDialog.Builder(activity, R.style.ReceiverDialog).setTitle(title).setItems(items.toTypedArray()) { _, i ->
            choose(i)
        }.setNegativeButton("返回", null).create())
    }

    private fun manage() {
        val items = listOf("添加订阅") + sources.mapIndexed { i, value ->
            (if (i == 0) "当前   " else "") + label(value)
        }
        menu("${kind.title} · 订阅管理", items) { i ->
            if (i == 0) edit() else {
                val addr = sources[i - 1]
                menu(label(addr), listOf(if (i == 1) "刷新" else "切换到此订阅", "更换地址", "移除订阅")) { op ->
                    when (op) {
                        0 -> { sources.remove(addr); sources.add(0, addr); save() }
                        1 -> edit(addr)
                        2 -> present(AlertDialog.Builder(activity, R.style.ReceiverDialog).setTitle("移除这条订阅？")
                            .setMessage(label(addr)).setNegativeButton("取消", null)
                            .setPositiveButton("移除") { _, _ -> sources.remove(addr); save() }.create())
                    }
                }
            }
        }
    }

    private fun edit(old: String? = null) {
        if (old == null && sources.size >= 16) {
            Toast.makeText(activity, "已有 16 条订阅，请先移除不用的地址", Toast.LENGTH_LONG).show()
            return
        }
        text(if (old == null) "添加订阅" else "更换订阅地址", "https://", true) { value ->
            val url = http.validate(value)
            if (old != null) sources.remove(old)
            sources.remove(url)
            sources.add(0, url)
            save()
        }
    }

    private fun text(title: String, hint: String, address: Boolean, accept: (String) -> Unit) {
        val input = EditText(activity).also {
            it.hint = hint
            it.inputType = if (address) InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_URI or
                InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS else InputType.TYPE_CLASS_TEXT
            it.setSingleLine()
            it.isSaveEnabled = false
            it.imeOptions = EditorInfo.IME_ACTION_DONE or EditorInfo.IME_FLAG_NO_EXTRACT_UI
            it.filters = arrayOf(InputFilter.LengthFilter(if (address) 4097 else 64))
        }
        val prompt = AlertDialog.Builder(activity, R.style.ReceiverDialog).setTitle(title)
        if (address) prompt.setMessage("仅添加你有权观看的公网地址。订阅保存在这台电视上。")
        val field = FrameLayout(activity).apply {
            val space = (22 * resources.displayMetrics.density).toInt()
            setPadding(space, space / 2, space, 0)
            addView(input, FrameLayout.LayoutParams(-1, -2))
        }
        val window = prompt.setView(field).setPositiveButton(if (address) "保存并打开" else "搜索", null)
            .setNegativeButton("取消", null).create()
        present(window)
        val submit = window.getButton(AlertDialog.BUTTON_POSITIVE)
        submit.setOnClickListener {
            try {
                val value = input.text.toString().trim()
                require(value.length <= 4096)
                accept(value)
                window.dismiss()
            } catch (_: IllegalArgumentException) {
                input.requestFocus()
                input.error = "请填写不含账号和密码的公网 HTTP 或 HTTPS 地址"
            }
        }
        input.setOnEditorActionListener { _, id, event ->
            val enter = event?.keyCode == KeyEvent.KEYCODE_ENTER
            if (id == EditorInfo.IME_ACTION_DONE || enter) {
                if (event == null || event.action == KeyEvent.ACTION_UP) submit.performClick()
                true
            } else false
        }
        input.requestFocus()
    }
}
