package local.mitvcast.tv

import android.content.Context
import android.graphics.Canvas
import android.os.Handler
import android.os.Looper
import android.view.KeyEvent
import android.view.View
import local.mitvcast.tv.VodScreen.Focus
import okio.ByteString.Companion.encodeUtf8
import java.util.Calendar
import java.util.concurrent.Executors
import java.util.concurrent.Future

/** One instance per set of enabled subscriptions. All screen mutations happen on the main thread. */
internal class VodCinema(
    context: Context,
    http: OnlineHttp,
    addresses: List<String>,
    bridge: VodBridge,
    val readers: Map<String, String>,
    private val collection: VodCollection,
    private val menu: (String, List<String>, (Int) -> Unit) -> Unit,
    private val manage: () -> Unit,
    private val switchSource: () -> Unit,
    private val manageRefresh: () -> Unit,
    private val search: ((String) -> Unit) -> Unit,
    private val play: (OnlineEntry, VodPlaying) -> Unit
) : View(context) {
    private val sources = addresses.associate {
        val key = it.encodeUtf8().sha256().hex()
        key to (VodCatalog.label(it) + if (key in readers) " · 电脑代读" else "")
    }
    private val transport = VodTransport(http, bridge, readers::get)
    private val catalog = VodCatalog(addresses, transport)
    private val posters = VodPosters(transport::poster)
    private val screen = VodScreen(collection)
    private val painter = VodCanvas(context, screen, posters, sources)
    private val main = Handler(Looper.getMainLooper())
    private val workers = Executors.newFixedThreadPool(3)
    private val shelves = mutableListOf<VodRow>()
    private var loadingHome = false
    private var partialHome = false
    private var touched = false
    private var closed = false
    private var genres = emptyList<String>()
    private var request: Future<*>? = null
    private var revision = 0
    private var details: Future<*>? = null
    private var restoring = false
    private val resolved = mutableMapOf<String, VodTitle?>()
    val canReconnect get() = screen.tab == VodScreen.HOME && screen.detail == null && (!touched || shelves.isEmpty())

    fun start() {
        loadingHome = sources.isNotEmpty()
        refreshCollection()
        if (!loadingHome) return
        workers.execute {
            for (section in VodScreen.shelves) {
                if (Thread.currentThread().isInterrupted) return@execute
                val batch = runCatching { catalog.home(section) }.getOrNull()
                val recent = batch?.items.orEmpty()
                val illustrated = recent.filter { it.poster != null && it.overview.length >= 20 }
                val items = (if (illustrated.size >= 6) illustrated else recent).take(18)
                main.post {
                    if (closed) return@post
                    if (items.isNotEmpty()) shelves += VodRow("近期" + section.label, items, section)
                    if (batch == null || batch.failed > 0) partialHome = true
                    loadingHome = section != VodScreen.shelves.last()
                    if (screen.tab == VodScreen.HOME) refreshCollection()
                }
            }
        }
    }

    fun close() {
        closed = true
        workers.shutdownNow()
        main.removeCallbacksAndMessages(null)
        catalog.close()
        posters.close()
    }

    fun cancelAutoplay() { screen.detail?.autoplay = false }

    private fun row(name: String, saved: List<VodTitle>) = VodRow(name, saved.map { resolved[it.id] ?: it })

    fun refreshCollection() {
        screen.detail?.let {
            it.resume = collection.progress(it.item)
            it.action = it.action.coerceIn(it.actions(false).indices)
        }
        if (!screen.grid) {
            val mine = screen.tab == VodScreen.MINE
            val watching = row("继续观看", collection.watching())
            val rows = if (mine) listOf(watching, row("我的收藏", collection.favorites()))
                else listOf(watching) + shelves
            screen.replace(rows)
            screen.status = when {
                sources.isEmpty() -> "尚未启用片源，请在「管理」中选择要在首页显示的订阅。"
                mine && screen.item == null -> "暂无收藏和观看记录。在影片详情页选择「收藏」，或在这台电视上开始播放。"
                mine -> ""
                loadingHome && screen.item == null -> "正在读取影视栏目…"
                screen.item == null -> "未能读取影视栏目。可重试，或选择「换源」让已连接的电脑读取。"
                partialHome -> "部分来源未能加载"
                loadingHome -> "正在加载更多栏目…"
                else -> ""
            }
            if (screen.item != null && !touched) screen.focus = Focus.CARDS
            if (screen.item == null && !loadingHome && !touched) screen.focus = Focus.ACTIONS
        }
        render()
    }

    // Saved entries persist without poster URLs. Fetch metadata only for the visible shelf.
    private fun restoreSaved() {
        if (restoring || screen.grid || screen.shelf?.section != null || screen.detail != null) return
        // Leave a worker available for a user selection even with a full shelf of cold bookmarks.
        val item = (listOfNotNull(screen.item) + screen.visible).firstOrNull {
            it.genre.isEmpty() && it.poster == null && it.id !in resolved
        } ?: return
        restoring = true
        workers.execute {
            val result = runCatching { catalog.resolve(item.variants, item.title) }.getOrNull()
            main.post {
                if (closed) return@post
                restoring = false
                resolved[item.id] = result?.let(item::merge)
                if (!screen.grid) refreshCollection()
            }
        }
    }

    private fun render() {
        restoreSaved()
        val detail = screen.detail
        val urls = if (detail == null) listOf(screen.item?.poster) + screen.visible.map { it.poster }
            else listOf(detail.item.poster)
        posters.show(urls) { invalidate() }
        contentDescription = when {
            detail != null -> detail.item.title + "，" + if (detail.selecting) detail.episodes[detail.episode].title
                else detail.actions(collection.favorite(detail.item))[detail.action]
            screen.focus == Focus.NAV -> screen.tabs[screen.nav]
            screen.focus == Focus.ACTIONS -> screen.actions.getOrNull(screen.action)
            else -> screen.shelf?.name.orEmpty() + "，" + screen.item?.title.orEmpty()
        }
        invalidate()
    }

    override fun onDraw(canvas: Canvas) = painter.draw(canvas, width, height)

    fun back(): Boolean {
        when {
            screen.detail != null -> {
                details?.cancel(true)
                screen.detail = null
                render()
            }
            screen.tab != VodScreen.HOME -> change(VodScreen.HOME)
            else -> return false
        }
        return true
    }

    fun keyDown(key: Int, first: Boolean): Boolean {
        touched = true
        if (first && key != KeyEvent.KEYCODE_BACK) cancelAutoplay()
        val next = when (key) {
            KeyEvent.KEYCODE_MENU -> { if (first) manage(); return true }
            KeyEvent.KEYCODE_SEARCH -> { if (first && screen.detail == null) askSearch(); return true }
            KeyEvent.KEYCODE_DPAD_CENTER, KeyEvent.KEYCODE_ENTER, KeyEvent.KEYCODE_NUMPAD_ENTER,
            KeyEvent.KEYCODE_MEDIA_PLAY -> { if (first) choose(); return true }
            KeyEvent.KEYCODE_DPAD_LEFT -> screen.move(dx = -1)
            KeyEvent.KEYCODE_DPAD_RIGHT -> screen.move(dx = 1)
            KeyEvent.KEYCODE_DPAD_UP -> screen.move(dy = -1)
            KeyEvent.KEYCODE_DPAD_DOWN -> screen.move(dy = 1)
            KeyEvent.KEYCODE_PAGE_UP -> screen.move(page = -1)
            KeyEvent.KEYCODE_PAGE_DOWN -> screen.move(page = 1)
            else -> return false
        }
        if (next) load(screen.items.isEmpty(), advance = true) else render()
        return true
    }

    private fun choose() {
        screen.detail?.let { return chooseDetail(it) }
        when (screen.focus) {
            Focus.CARDS -> screen.item?.let { open(it) }
            Focus.NAV -> when (screen.nav) {
                VodScreen.HOME, VodScreen.MINE -> change(screen.nav)
                VodScreen.SEARCH -> askSearch()
                VodScreen.SOURCE -> switchSource()
                VodScreen.SETTINGS -> manage()
                VodScreen.MORE -> {
                    val list = listOf(VodSection.DOCUMENTARY, VodSection.SPORT)
                    menu("更多分类", list.map { it.label }) { category(list[it]) }
                }
                else -> category(VodScreen.shelves[screen.nav - 1])
            }
            Focus.ACTIONS -> if (screen.grid) filter() else {
                val item = screen.item
                if (item == null) when {
                    screen.tab == VodScreen.MINE -> change(VodScreen.HOME)
                    screen.action == 0 -> manageRefresh()
                    screen.action == 1 -> switchSource()
                    else -> manage()
                } else when (screen.action) {
                    0 -> open(item, item.section == VodSection.MOVIE || collection.progress(item) != null)
                    1 -> open(item)
                    2 -> { collection.toggle(item); refreshCollection() }
                    3 -> screen.shelf?.section?.let(::category)
                }
            }
        }
    }

    private fun category(section: VodSection) {
        val tab = (section.ordinal + 1).coerceAtMost(VodScreen.MORE)
        change(tab, VodQuery(section, newest = section == VodSection.SPORT))
    }

    private fun askSearch() = search { term ->
        if (term.isNotBlank()) change(VodScreen.SEARCH, VodQuery(search = term, newest = true))
    }

    private fun change(tab: Int, query: VodQuery = VodQuery()) {
        revision++
        request?.cancel(true)
        screen.tab = tab
        screen.nav = tab
        screen.action = 0
        screen.query = query
        screen.focus = Focus.ACTIONS
        genres = emptyList()
        if (screen.grid) load(true) else {
            refreshCollection()
            if (screen.item != null) screen.focus = Focus.CARDS
            render()
        }
    }

    private fun filter() {
        val q = screen.query
        fun apply(query: VodQuery) {
            screen.query = query
            load(true)
        }
        when (screen.actions[screen.action]) {
            "重试", "加载更多" -> load(screen.items.isEmpty(), advance = true)
            else -> when {
                screen.tab == VodScreen.SEARCH -> askSearch()
                screen.action == 0 -> {
                    val choices = genres
                    menu("类型", listOf("全部类型") + choices) {
                        apply(q.copy(genre = choices.getOrNull(it - 1).orEmpty()))
                    }
                }
                screen.action == 1 -> menu("地区", listOf("全部地区") + VodCatalog.areas) {
                    apply(q.copy(area = VodCatalog.areas.getOrNull(it - 1).orEmpty()))
                }
                screen.action == 2 -> year { apply(q.copy(year = it)) }
                else -> menu("排序", listOf("年份从新到旧", "最近更新")) { apply(q.copy(newest = it == 1)) }
            }
        }
    }

    private fun year(select: (Int?) -> Unit) {
        val current = Calendar.getInstance().get(Calendar.YEAR)
        val decades = (current - 10) / 10 * 10 downTo 1890 step 10
        val options = listOf("全部年份") + (0..9).map { (current - it).toString() } + decades.map { "$it 年代" }
        menu("年份", options) { index ->
            when {
                index == 0 -> select(null)
                index <= 10 -> select(current + 1 - index)
                else -> {
                    val decade = decades.elementAt(index - 11)
                    val years = minOf(current - 10, decade + 9) downTo maxOf(1895, decade)
                    menu("选择年份", years.map(Int::toString)) { select(years.elementAt(it)) }
                }
            }
        }
    }

    private fun load(reset: Boolean, advance: Boolean = false) {
        request?.cancel(true)
        val stamp = ++revision
        val query = screen.query
        val prior = screen.items.size
        val anchor = screen.item?.id
        screen.loading = true
        screen.status = "正在读取…"
        screen.error = false
        if (reset) {
            screen.more = false
            screen.replace(emptyList())
        }
        screen.action = screen.action.coerceIn(screen.actions.indices)
        render()
        request = workers.submit {
            val result = runCatching {
                val names = query.section?.let { catalog.genres(it) }.orEmpty()
                main.post { if (revision == stamp && !closed) genres = names }
                catalog.page(query, reset)
            }
            main.post {
                if (closed || stamp != revision) return@post
                val batch = result.getOrNull()
                screen.loading = false
                screen.error = batch == null
                if (batch != null) {
                    screen.more = batch.hasMore
                    val name = query.section?.label ?: "搜索结果"
                    screen.replace(listOf(VodRow(name, batch.items)), keep = !reset)
                    if (advance && batch.items.size > prior && screen.focus != Focus.NAV &&
                        (anchor == null || anchor == screen.item?.id)) {
                        screen.index = prior
                        screen.focus = Focus.CARDS
                    }
                }
                screen.status = when {
                    batch == null -> "读取失败，请重试或换源"
                    batch.items.isEmpty() && batch.hasMore -> "本批没有匹配的影片，可加载更多"
                    batch.items.isEmpty() -> "没有匹配的影片"
                    batch.failed > 0 -> "部分来源未能加载"
                    else -> ""
                }
                render()
            }
        }
    }

    private fun open(item: VodTitle, autoplay: Boolean = false) {
        val detail = VodDetail(item, autoplay)
        screen.detail = detail
        detail.resume = collection.progress(item)
        render()
        details = workers.submit {
            val result = runCatching {
                val loaded = if (item.genre.isEmpty() && item.poster == null)
                    runCatching { item.merge(catalog.resolve(item.variants, item.title)) }.getOrDefault(item) else item
                val movie = catalog.alternatives(loaded)
                movie to catalog.lines(movie)
            }.getOrNull()
            main.post {
                if (closed || screen.detail !== detail) return@post
                detail.loading = false
                if (result != null) {
                    detail.item = result.first
                    detail.lines = result.second
                    val saved = detail.resume?.playing?.variant
                    detail.select(detail.lines.indexOfFirst { it.variant == saved }.coerceAtLeast(0))
                }
                render()
                if (detail.autoplay && detail.line != null && isShown) playSelected(detail)
            }
        }
    }

    private fun chooseDetail(detail: VodDetail) {
        if (detail.selecting) return playSelected(detail)
        val item = detail.item
        when (detail.actions(collection.favorite(item))[detail.action]) {
            "读取中…" -> Unit
            "重试" -> open(item)
            "播放", "继续播放" -> {
                if (detail.canResume) detail.select(detail.route)
                playSelected(detail)
            }
            "收藏", "已收藏" -> { collection.toggle(item); refreshCollection() }
            "移除记录" -> { collection.forget(item); refreshCollection() }
            else -> menu("选择线路", detail.lines.mapIndexed { index, line ->
                (if (index == detail.route) "当前   " else "") + line.name + "   ·   " + line.episodes.size + " 集"
            }) { detail.select(it); render() }
        }
    }

    private fun playSelected(detail: VodDetail) {
        val line = detail.line ?: return
        val entry = detail.episodes[detail.episode]
        val item = detail.item
        val title = if (entry.title == item.title) item.title else item.title + " · " + entry.title
        play(entry.copy(title = title), VodPlaying(item, line.variant, entry.title))
    }
}
