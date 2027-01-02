package local.mitvcast.tv

import android.app.Activity
import android.app.AlertDialog
import android.content.Context
import android.content.Intent
import android.net.Uri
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
import okio.ByteString.Companion.encodeUtf8
import org.json.JSONArray
import java.util.concurrent.Executors
import java.util.concurrent.Future

/** Local to the TV. Subscription addresses never travel over the LAN protocol. */
internal class OnlineLibrary(
    private val activity: Activity,
    private val http: OnlineHttp,
    history: PlaybackHistory,
    private val play: (OnlineEntry, Boolean, VodPlaying?) -> Unit
) {
    private val panel = OnlinePanel(activity)
    val view = FrameLayout(activity).apply {
        visibility = View.GONE
        addView(panel, FrameLayout.LayoutParams(-1, -1))
    }
    var opened = false
        private set
    private val prefs = activity.getSharedPreferences("online", Context.MODE_PRIVATE)
    private val collection = VodCollection(history, prefs.getString("cinema", null)) {
        prefs.edit().putString("cinema", it).apply()
    }
    private var cinema: VodCinema? = null
    private var guide: LiveGuide? = null
    private val workers = Executors.newFixedThreadPool(2)
    private val main = Handler(Looper.getMainLooper())
    private val catalog = OnlineCatalog(http::fetch)
    private val local = LocalPlaylist(activity)
    private val probe = OnlineProbe(http)
    private var scan: OnlineScan? = null
    private val hiddenBySource = mutableMapOf<String, Set<String>>()
    private var hidden = emptySet<String>()
    private var onlyHidden = false
    private var matches: (OnlineEntry) -> Boolean = { true }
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
    private data class Page(
        val rows: List<OnlineEntry>, val visible: List<OnlineEntry>, val index: Int, val filter: String,
        val hidden: Set<String>, val onlyHidden: Boolean, val matches: (OnlineEntry) -> Boolean
    )

    private data class PickerState(val page: Page, val parent: Page?, val action: Int)
    private var beforePicker: PickerState? = null
    private var importing = false

    init {
        // Remove obsolete per-computer grants without changing the subscription list or its IDs.
        val obsolete = prefs.all.keys.filter { it == "vodReader" || it.startsWith("vodReader:") }
        if (obsolete.isNotEmpty()) prefs.edit().apply { obsolete.forEach { remove(it) } }.apply()
    }

    private fun snapshot() = Page(rows, visible, selected, filter, hidden, onlyHidden, matches)

    private fun restore(page: Page) {
        rows = page.rows
        filter = page.filter
        hidden = page.hidden
        onlyHidden = page.onlyHidden
        matches = page.matches
        status = ""
        show(page.visible, page.index)
    }

    private fun select(next: OnlineKind) {
        cancel()
        kind = next
        opened = true
        val list = runCatching { JSONArray(prefs.getString(kind.name, "[]")) }.getOrNull()
        sources = MutableList(minOf(16, list?.length() ?: 0)) { list!!.optString(it) }
            .mapNotNull { runCatching { if (local.exists(it)) it else http.validate(it) }.getOrNull() }
            .distinct().toMutableList()
    }

    fun open(next: OnlineKind) {
        select(next)
        reload()
    }

    fun display(show: Boolean) {
        view.visibility = if (opened && show) View.VISIBLE else View.GONE
        guide?.display(opened && show)
        if (!show) {
            cinema?.cancelAutoplay()
            dialog?.dismiss()
        }
    }

    fun finishVod(playing: VodPlaying, durationMs: Long, completed: Boolean) {
        collection.finish(playing, durationMs, completed)
        cinema?.refreshCollection()
    }

    private fun cancel() {
        guide?.let {
            it.close()
            view.removeView(it)
            panel.visibility = View.VISIBLE
            guide = null
        }
        cinema?.let {
            it.close()
            view.removeView(it)
            panel.visibility = View.VISIBLE
            cinema = null
        }
        importing = false
        revision++
        scan?.cancel()
        scan = null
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
        // Closing pooled HTTPS sockets performs network I/O on some Android TVs.
        workers.execute { http.close() }
        workers.shutdown()
    }

    private fun label(address: String): String {
        if (!live && VodCatalog.supports(address)) return VodCatalog.label(address)
        val host = address.toHttpUrlOrNull()?.host ?: local.label(address).substringBeforeLast('.')
        val index = sources.indexOf(address)
        return if (sources.size <= 1 || index < 0) host else "订阅 ${index + 1}  ·  $host"
    }

    private fun save(single: Boolean = false) {
        prefs.edit().putString(kind.name, JSONArray(sources).toString()).apply()
        // Explicit edits open the new address immediately, including local playlists.
        reload(single, landing = false)
    }

    private fun sourceID(address: String) = address.encodeUtf8().sha256().hex()

    private fun reload(single: Boolean = false, landing: Boolean = true) {
        cancel()
        parent = null
        rows = emptyList()
        visible = emptyList()
        hidden = emptySet()
        resetFilter()
        if (live && landing) {
            val page = LiveGuide(activity, http, { reload(landing = false) }, ::manage, ::menu)
            guide = page
            panel.visibility = View.GONE
            view.addView(page, FrameLayout.LayoutParams(-1, -1))
            return
        }
        if (!live) {
            val sites = sources.filter(VodCatalog::supports)
            collection.reconcile(sites.map(::sourceID).toSet())
            val enabled = sites.filter { collection.enabled(sourceID(it)) }
            if (!single && sites.isNotEmpty() && (landing || sources.firstOrNull() in sites)) {
                val page = VodCinema(activity, http, enabled, collection, ::menu, ::manage,
                    manageRefresh = { reload() },
                    search = { accept -> text("搜索影片", "输入片名，搜索已启用的来源", false, accept) },
                    play = { entry, playing -> play(entry, false, playing) })
                cinema = page
                panel.visibility = View.GONE
                view.addView(page, FrameLayout.LayoutParams(-1, -1))
                page.start()
                return
            }
        }
        if (sources.isEmpty()) {
            status = if (live) "添加 M3U 频道列表或 M3U8 直播地址。" else
                "添加 MacCMS 点播订阅以浏览影视首页。也支持 MP4、M3U8、M3U 片单和 TVBox 纯数据订阅。"
            show(emptyList())
        } else read(null)
    }

    private fun read(entry: OnlineEntry?, refresh: Boolean = false) {
        cancel()
        val stamp = revision
        val address = sources.first()
        val isLive = live
        val previous = if (refresh && rows.isNotEmpty()) snapshot() else null
        val prior = if (refresh) visible.getOrNull(selected) else null
        status = if (entry == null) "正在读取订阅…" else "正在读取分集…"
        rows = emptyList()
        resetFilter()
        visible = emptyList()
        selected = 0
        action = -1
        task = workers.submit {
            val result = runCatching {
                val list = when {
                    entry != null -> catalog.episodes(entry)
                    local.exists(address) -> local.load(address)
                    else -> catalog.load(address, isLive)
                }
                list.filter { OnlineHttp.publicUrl(it.url) != null }
            }
            main.post {
                if (!opened || stamp != revision) return@post
                task = null
                val loaded = result.getOrNull().orEmpty()
                val message = when (val error = result.exceptionOrNull()) {
                    is OnlineCatalog.Invalid -> error.description
                    null -> if (loaded.isEmpty()) "没有可播放的公网节目，请检查订阅。" else ""
                    else -> "无法读取订阅，请检查地址或片单。"
                }
                if (loaded.isEmpty() && previous != null) {
                    restore(previous)
                    notice("$message\n暂时显示上次的列表。")
                    return@post
                }
                rows = loaded
                val lastHidden = previous?.hidden ?: if (entry == null) hiddenBySource[address].orEmpty() else emptySet()
                hidden = lastHidden.intersect(rows.map { it.url }.toSet())
                if (previous != null && (!previous.onlyHidden || hidden.isNotEmpty())) {
                    filter = previous.filter
                    matches = previous.matches
                    onlyHidden = previous.onlyHidden
                }
                status = message
                val items = filtered()
                val index = items.indexOfFirst { it.url == prior?.url }
                show(items, index.takeIf { it >= 0 } ?: previous?.index ?: 0)
                if (refresh && loaded.isNotEmpty()) checkLinks(stamp, address)
            }
        }
        render()
    }

    private fun checkLinks(stamp: Long, address: String) {
        val batch = OnlineScan(probe::check)
        scan = batch
        val prior = hidden
        batch.start(rows) { update ->
            main.post {
                if (!opened || revision != stamp || scan !== batch) return@post
                if (update.finished) scan = null
                val old = visible.getOrNull(selected)
                hidden = if (update.finished) update.unavailable else prior + update.unavailable
                if (update.finished && parent == null) hiddenBySource[address] = hidden
                if (onlyHidden && hidden.isEmpty()) resetFilter()
                val done = update.checked
                val total = update.total
                status = when {
                    total == 0 -> "列表已刷新，选集后可检查分集"
                    !update.finished -> "检测中  $done / $total"
                    done < total -> "已检测 $done / $total，其余保留"
                    else -> "已检测 $done 项"
                }
                visible = filtered()
                selected = visible.indexOf(old).takeIf { it >= 0 }
                    ?: selected.coerceIn(0, maxOf(visible.lastIndex, 0))
                render()
            }
        }
    }

    private fun resetFilter() {
        filter = ""
        matches = { true }
        onlyHidden = false
    }

    private fun filtered() = rows.filter { (it.url in hidden) == onlyHidden && matches(it) }

    private fun show(list: List<OnlineEntry>, index: Int = 0) {
        visible = list
        selected = index.coerceIn(0, maxOf(0, list.lastIndex))
        action = if (visible.isEmpty()) 0 else -1
        render()
    }

    private fun render() {
        if (cinema != null || guide != null) return
        toolbar = when {
            importing -> emptyList()
            task != null -> listOf("订阅管理")
            sources.isEmpty() -> listOf("添加订阅", "导入片单")
            rows.isEmpty() -> listOf("重试", "订阅管理")
            visible.isEmpty() && filter.isEmpty() && hidden.isNotEmpty() ->
                listOf("查看隐藏", "刷新", "订阅管理")
            visible.isEmpty() -> listOf("显示全部", "刷新", "订阅管理")
            else -> listOf("分组", "搜索", "刷新", "订阅管理")
        }
        if (toolbar.isNotEmpty()) {
            if (visible.isEmpty()) action = maxOf(action, 0)
            action = minOf(action, toolbar.lastIndex)
        }
        val header = parent?.let { it.visible[it.index].title } ?: kind.title
        val sub = sources.firstOrNull()?.let(::label).orEmpty()
        val message = when {
            task != null || rows.isEmpty() -> status
            visible.isEmpty() && filter.isNotEmpty() -> if (hidden.isEmpty()) "没有匹配的节目" else
                "没有匹配的节目，已隐藏 " + hidden.size + " 项。返回全部后可查看。"
            onlyHidden && scan != null -> status
            onlyHidden -> "可尝试播放，刷新后会重新检测"
            hidden.isNotEmpty() -> listOf(status, "已隐藏 " + hidden.size + " 项" +
                if (visible.isEmpty()) "" else "，在分组中查看").filter { it.isNotEmpty() }.joinToString("  ·  ")
            else -> status
        }
        panel.render(live, header, filter.ifBlank { sub }, visible, selected, message, toolbar, action)
    }

    private fun choose() {
        if (toolbar.getOrNull(action) == "订阅管理") return manage()
        if (task != null) return
        val entry = visible.getOrNull(selected)
        when (toolbar.getOrNull(action)) {
            "添加订阅" -> edit()
            "导入片单" -> pickFile()
            "查看隐藏" -> applyFilter("已隐藏", hiddenOnly = true)
            "刷新", "重试" -> read(parent?.let { it.visible[it.index] }, refresh = true)
            "显示全部" -> applyFilter()
            "搜索" -> text("搜索当前列表", "输入片名或频道名", false) { query ->
                if (query.isBlank()) applyFilter() else applyFilter("搜索 · $query") { it.title.contains(query, true) }
            }
            "分组" -> {
                val groups = rows.filterNot { it.url in hidden }.map { it.group }.distinct().filter { it.isNotBlank() }
                val names = listOf("全部") + groups +
                    if (hidden.isEmpty()) emptyList() else listOf("查看隐藏（" + hidden.size + "）")
                menu("分组", names) { i ->
                    when {
                        i == 0 -> applyFilter()
                        i > groups.size -> applyFilter("已隐藏", hiddenOnly = true)
                        else -> applyFilter(names[i]) { it.group == names[i] }
                    }
                }
            }
            else -> if (entry != null) {
                if (entry.detail) {
                    parent = snapshot()
                    read(entry)
                } else play(entry, live, null)
            }
        }
    }

    private fun applyFilter(name: String = "", hiddenOnly: Boolean = false, accept: (OnlineEntry) -> Boolean = { true }) {
        filter = name
        matches = accept
        onlyHidden = hiddenOnly
        show(filtered())
    }

    fun channel(step: Int): Boolean {
        if (!opened || !live || visible.isEmpty()) return false
        val index = (selected + step + visible.size) % visible.size
        val entry = visible[index]
        if (entry.detail) return false
        selected = index
        render()
        play(entry, true, null)
        return true
    }

    fun back() {
        guide?.let {
            if (!it.stopPlayer()) reset()
            return
        }
        cinema?.let {
            if (!it.back()) reset()
            return
        }
        val previous = parent
        when {
            visible.isNotEmpty() && action >= 0 -> { action = -1; render() }
            filter.isNotEmpty() -> applyFilter()
            previous != null -> {
                cancel()
                parent = null
                restore(previous)
            }
            live -> reload()
            else -> reset()
        }
    }

    fun keyDown(key: Int, first: Boolean): Boolean {
        guide?.let { return it.keyDown(key, first) }
        cinema?.let { return it.keyDown(key, first) }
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
        if (importing) return
        val actions = mutableListOf("添加订阅", "导入片单")
        if (!live) {
            if (cinema != null) actions.add(0, "刷新首页")
            else if (sources.any(VodCatalog::supports)) actions.add(0, "影视首页")
        }
        val items = actions + sources.mapIndexed { i, value ->
            when {
                cinema == null -> (if (i == 0) "当前   " else "") + label(value)
                !VodCatalog.supports(value) -> label(value)
                collection.enabled(sourceID(value)) -> "首页显示   " + label(value)
                else -> "首页隐藏   " + label(value)
            }
        }
        menu(kind.title + " · 订阅管理", items) { i ->
            when (actions.getOrNull(i)) {
                "刷新首页", "影视首页" -> reload()
                "添加订阅" -> edit()
                "导入片单" -> pickFile()
                else -> sourceMenu(sources[i - actions.size], i == actions.size)
            }
        }
    }

    private fun sourceMenu(addr: String, current: Boolean) {
        val items = mutableListOf(if (cinema != null) "进入列表" else if (current) "刷新" else "切换到此订阅")
        if (!live && VodCatalog.supports(addr)) {
            items.add(if (collection.enabled(sourceID(addr))) "在首页隐藏" else "在首页显示")
        }
        if (!local.exists(addr)) items.add("更换地址")
        items.add("移除订阅")
        menu(label(addr), items) { op ->
            when (items[op]) {
                "刷新" -> {
                    if (parent != null) rows = emptyList()
                    parent = null
                    read(null, refresh = true)
                }
                "切换到此订阅" -> { sources.remove(addr); sources.add(0, addr); save() }
                "进入列表" -> { sources.remove(addr); sources.add(0, addr); save(single = true) }
                "在首页隐藏", "在首页显示" -> {
                    collection.toggleSource(sourceID(addr))
                    reload()
                }
                "更换地址" -> edit(addr)
                "移除订阅" -> present(AlertDialog.Builder(activity, R.style.ReceiverDialog).setTitle("移除这条订阅？")
                    .setMessage(label(addr)).setNegativeButton("取消", null)
                    .setPositiveButton("移除") { _, _ ->
                        sources.remove(addr)
                        hiddenBySource.remove(addr)
                        save()
                        local.remove(addr)
                    }.create())
            }
        }
    }

    private fun notice(message: String) = Toast.makeText(activity, message, Toast.LENGTH_LONG).show()

    @Suppress("DEPRECATION")
    private fun pickFile() {
        if (sources.size >= 16) return notice("已有 16 条订阅，请先移除不用的订阅")
        val intent = Intent(Intent.ACTION_OPEN_DOCUMENT).apply {
            addCategory(Intent.CATEGORY_OPENABLE)
            type = "*/*"
            addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
        }
        try {
            activity.startActivityForResult(intent, if (live) PICK_LIVE else PICK_VOD)
            beforePicker = if (rows.isNotEmpty()) PickerState(snapshot(), parent, action) else null
        } catch (_: android.content.ActivityNotFoundException) {
            notice("此电视没有文件选择器，可用网址添加订阅")
        } catch (_: SecurityException) {
            notice("无法打开文件选择器，可用网址添加订阅")
        }
    }

    fun onFileResult(requestCode: Int, uri: Uri?): Boolean {
        val next = when (requestCode) {
            PICK_LIVE -> OnlineKind.LIVE
            PICK_VOD -> OnlineKind.VOD
            else -> return false
        }
        select(next)
        val last = beforePicker
        beforePicker = null
        fun goBack() {
            if (last == null) reload() else {
                importing = false
                task = null
                parent = last.parent
                restore(last.page)
                action = last.action
                render()
            }
        }
        if (uri == null || sources.size >= 16) {
            goBack()
            return true
        }
        val stamp = revision
        parent = null
        rows = emptyList()
        resetFilter()
        status = "正在导入片单…"
        importing = true
        task = workers.submit {
            val id = runCatching { local.importFile(uri) }.getOrNull()?.takeIf { saved ->
                val valid = runCatching {
                    local.load(saved).any { runCatching { http.validate(it.url) }.isSuccess }
                }.getOrDefault(false)
                if (!valid) local.remove(saved)
                valid
            }
            main.post {
                if (!opened || stamp != revision) {
                    if (id != null) local.remove(id)
                    return@post
                }
                if (id == null) {
                    notice("无法导入，请选择 2 MiB 以内、含公网地址的 UTF-8 M3U 片单")
                    goBack()
                } else {
                    sources.add(0, id)
                    save()
                }
            }
        }
        show(emptyList())
        return true
    }

    private companion object {
        const val PICK_LIVE = 7101
        const val PICK_VOD = 7102
    }

    private fun edit(old: String? = null) {
        if (old == null && sources.size >= 16) {
            Toast.makeText(activity, "已有 16 条订阅，请先移除不用的地址", Toast.LENGTH_LONG).show()
            return
        }
        text(if (old == null) "添加订阅" else "更换订阅地址", "https://", true) { value ->
            val url = http.validate(value)
            if (old != null && old != url) {
                sources.remove(old)
                hiddenBySource.remove(old)
            }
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
