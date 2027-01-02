package local.mitvcast.tv

internal data class VodRow(val name: String, val items: List<VodTitle>, val section: VodSection? = null)

/** Positions refer to an entire shelf, not just its currently visible cards. */
internal class VodScreen(val collection: VodCollection) {
    enum class Focus { NAV, ACTIONS, CARDS }
    companion object {
        const val HOME = 0
        const val MORE = 6
        const val MINE = 7
        const val SEARCH = 8
        const val SOURCE = 9
        const val SETTINGS = 10
        const val RAIL = 7
        const val GRID = 8
        const val PAGE = GRID * 2
        val shelves = VodSection.entries.filter { it != VodSection.SPORT }
    }

    var tab = HOME
    var nav = HOME
    var focus = Focus.NAV
    var action = 0
    var query = VodQuery()
    var loading = false
    var more = false
    var error = false
    var status = ""
    var detail: VodDetail? = null
    var row = 0
    var index = 0
    var rows = emptyList<VodRow>()
        private set

    val grid get() = tab != HOME && tab != MINE
    val shelf get() = rows.getOrNull(row)
    val items get() = shelf?.items.orEmpty()
    val item get() = items.getOrNull(index)
    val start get() = if (grid) index / PAGE * PAGE else
        (index - RAIL + 2).coerceIn(0, maxOf(0, items.size - RAIL))
    val visible get() = items.subList(start, minOf(start + if (grid) PAGE else RAIL, items.size))
    val next get() = rows.getOrNull(row + 1)?.name
    val tabs get() = listOf("首页", "电影", "电视剧", "动漫", "综艺", "短剧",
        if (tab == MORE) query.section?.label ?: "更多" else "更多", "我的", "搜索", "换源", "管理")

    val actions: List<String> get() {
        if (grid) {
            val filters = if (tab == SEARCH) listOf("搜索  " + query.search) else
                listOf(query.genre.ifBlank { "全部类型" }, query.area.ifBlank { "全部地区" },
                    query.year?.let { "$it 年" } ?: "全部年份") +
                    if (query.year == null) listOf(if (query.newest) "最近更新" else "年份从新到旧") else emptyList()
            return filters + when {
                loading -> emptyList()
                error -> listOf("重试")
                more -> listOf("加载更多")
                else -> emptyList()
            }
        }
        val title = item ?: return if (tab == MINE) listOf("浏览首页") else listOf("刷新首页", "换源", "订阅管理")
        val resume = collection.progress(title)
        return listOf(when {
            resume != null -> "继续播放"
            title.section == VodSection.MOVIE -> "播放"
            else -> "选集"
        }, "详情", if (collection.favorite(title)) "已收藏" else "收藏") +
            listOfNotNull(shelf?.section?.let { "全部" + it.label })
    }

    fun replace(list: List<VodRow>, keep: Boolean = true) {
        val name = shelf?.name
        val id = item?.id
        rows = list.filter { it.items.isNotEmpty() }
        row = if (!keep) 0 else (rows.indexOfFirst { it.name == name }.takeIf { it >= 0 } ?: row)
            .coerceIn(0, maxOf(0, rows.lastIndex))
        index = if (!keep) 0 else (items.indexOfFirst { it.id == id }.takeIf { it >= 0 } ?: index)
            .coerceIn(0, maxOf(0, items.lastIndex))
        action = action.coerceIn(actions.indices)
        if (items.isEmpty() && focus == Focus.CARDS) focus = Focus.ACTIONS
    }

    /** True means the last grid row was crossed and another network page is required. */
    fun move(dx: Int = 0, dy: Int = 0, page: Int = 0): Boolean {
        detail?.let { it.move(dx, dy, page); return false }
        when (focus) {
            Focus.NAV -> {
                nav = (nav + dx).coerceIn(tabs.indices)
                if (dy > 0) focus = Focus.ACTIONS
            }
            Focus.ACTIONS -> {
                action = (action + dx).coerceIn(actions.indices)
                if (dy < 0) { focus = Focus.NAV; nav = tab }
                if (dy > 0 && item != null) focus = Focus.CARDS
            }
            Focus.CARDS -> if (grid) {
                val remaining = (index / GRID + 1) * GRID < items.size
                if (dy < 0 && index < GRID) focus = Focus.ACTIONS
                else if ((dy > 0 && !remaining || dx > 0 && index == items.lastIndex ||
                        page > 0 && start + PAGE >= items.size) && (more || error)) return !loading
                else index = (index + dx + GRID * dy + PAGE * page).coerceIn(items.indices)
            } else {
                if (dy < 0 && row == 0 || dx < 0 && index == 0) focus = Focus.ACTIONS
                else if (dy != 0 && row + dy in rows.indices) {
                    row += dy
                    index = minOf(index, items.lastIndex)
                    action = action.coerceIn(actions.indices)
                } else index = (index + dx + RAIL * page).coerceIn(items.indices)
            }
        }
        return false
    }
}

internal class VodDetail(var item: VodTitle, var autoplay: Boolean) {
    companion object {
        const val COLUMNS = 6
        const val PAGE = COLUMNS * 3
    }
    var loading = true
    var lines = emptyList<VodLine>()
    var route = 0
    var action = 0
    var episode = 0
    var selecting = false
    val line get() = lines.getOrNull(route)
    val episodes get() = line?.episodes.orEmpty()
    val start get() = episode / PAGE * PAGE
    val visible get() = episodes.subList(start, minOf(start + PAGE, episodes.size))
    var resume: VodProgress? = null
    val canResume get() = resume?.playing?.let { playing ->
        playing.variant == line?.variant && episodes.any { it.title == playing.episode }
    } == true

    fun select(index: Int) {
        val old = episodes.getOrNull(episode)?.title
        route = index
        val preferred = if (canResume) resume?.playing?.episode else old
        episode = episodes.indexOfFirst { it.title == preferred }.coerceAtLeast(0)
    }

    fun actions(favorite: Boolean) = listOf(when {
        loading -> "读取中…"
        line == null -> "重试"
        canResume -> "继续播放"
        else -> "播放"
    }) + listOfNotNull(if (lines.size > 1) "切换线路 · " + lines.size else null,
        if (favorite) "已收藏" else "收藏", if (resume != null) "移除记录" else null)

    fun move(dx: Int, dy: Int, page: Int) {
        if (!selecting) {
            action = (action + dx).coerceIn(actions(false).indices)
            if (dy > 0 && episodes.isNotEmpty()) selecting = true
        } else if (dy < 0 && episode < COLUMNS || dx < 0 && episode == 0) selecting = false
        else episode = (episode + dx + COLUMNS * dy + PAGE * page).coerceIn(episodes.indices)
    }
}
