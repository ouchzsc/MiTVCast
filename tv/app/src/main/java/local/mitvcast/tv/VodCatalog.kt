package local.mitvcast.tv

import okhttp3.HttpUrl
import okio.ByteString.Companion.encodeUtf8
import java.io.Closeable
import java.util.Calendar
import java.util.concurrent.Callable
import java.util.concurrent.CancellationException
import java.util.concurrent.Executors
import java.util.concurrent.Future
import java.util.concurrent.TimeUnit.SECONDS
import java.util.concurrent.atomic.AtomicLong

/** Blocking entry points run on the library workers. All metadata, including
 * concurrent home and filter requests, shares a single bounded network pool. */
internal class VodCatalog(
    addresses: List<String>,
    private val currentYear: Int = Calendar.getInstance().get(Calendar.YEAR),
    private val transport: VodTransport? = null,
    private val fetch: (String) -> String
) : Closeable {
    constructor(addresses: List<String>, transport: VodTransport) :
        this(addresses, transport = transport, fetch = { transport.http.fetchCatalog(it) })

    private inner class Source(val id: String, val api: HttpUrl) {
        val name = label(api.toString())
        val reader = transport?.takeIf { it.remote(id) }
        val parser = OnlineCatalog { address ->
            when {
                reader != null -> reader.fetch(id, address)
                transport != null && hasReaders -> transport.http.fetchCatalog(address, timeout = 4)
                else -> fetch(address)
            }
        }
        @Volatile var failedDiscovery: Long? = null
        val offline get() = failedDiscovery?.let { System.nanoTime() - it < SECONDS.toNanos(60) } == true

        fun poster(raw: String): String? {
            val url = parser.poster(api, raw) ?: return null
            return if (reader != null) reader.posterKey(id, raw, url) else url
        }

        fun playable(entry: OnlineEntry): Boolean {
            val selected = reader ?: return true
            return runCatching { VodBridge.mediaUrl(entry.url, selected.http::validate) }.isSuccess
        }

        fun url(query: VodQuery = VodQuery(), genre: VodGenre? = null, page: Int = 1,
                discovery: Boolean = false, detail: String? = null): HttpUrl {
            val target = api.newBuilder()
            for (key in api.queryParameterNames) {
                if (key.lowercase() in parameters) target.removeAllQueryParameters(key)
            }
            target.addQueryParameter("ac", if (discovery) "list" else "detail")
            if (detail != null) {
                require(vodID.matches(detail))
                return target.addQueryParameter("ids", detail).build()
            }
            target.addQueryParameter("pg", page.toString())
            if (genre != null) target.addQueryParameter("t", genre.id.toString())
            if (query.year != null) target.addQueryParameter("year", query.year.toString())
            if (query.areaTerm.isNotEmpty()) target.addQueryParameter("area", query.areaTerm)
            if (query.search.isNotBlank()) target.addQueryParameter("wd", query.search.trim())
            return target.build()
        }
    }

    private data class Feed(val source: Source, val genre: VodGenre? = null, val page: Int = 1)
    private data class Page(val items: List<VodTitle>, val more: Boolean)
    private data class Cursor(
        val query: VodQuery, val initial: List<Feed>, val year: Int?,
        val failed: Set<String>, val remaining: List<Feed> = initial, val items: List<VodTitle> = emptyList()
    )

    private val sources = addresses.distinct().take(16).mapNotNull { address ->
        endpoint(address)?.let { Source(address.encodeUtf8().sha256().hex(), it) }
    }
    private val hasReaders = sources.any { it.reader != null }
    private val pool = Executors.newFixedThreadPool(4)
    private val revision = AtomicLong()
    @Volatile private var cursor: Cursor? = null
    private var directory: Map<String, List<VodGenre>?> = emptyMap()
    private var discovered = 0L

    private fun checkActive() {
        if (pool.isShutdown || Thread.currentThread().isInterrupted) throw CancellationException()
    }

    // Preserve provider preference even if the first subscription is the slowest.
    // A stalled or malformed source must not discard the rest of the results.
    private fun <T, R> parallel(jobs: List<T>, load: (T) -> R): List<R?> {
        checkActive()
        val tasks = jobs.map { job -> Callable {
            checkActive()
            try {
                load(job)
            } catch (_: Exception) {
                null
            }
        } }
        val result = try {
            pool.invokeAll(tasks, 20, SECONDS).map { if (it.isCancelled) null else it.get() }
        } catch (_: InterruptedException) {
            Thread.currentThread().interrupt()
            throw CancellationException()
        }
        checkActive()
        return result
    }

    @Synchronized private fun discover(): Map<String, List<VodGenre>?> {
        checkActive()
        if (directory.isNotEmpty() && System.nanoTime() - discovered < SECONDS.toNanos(60)) return directory
        val lists = parallel(sources) { VodGenre.parse(it.parser.vodObject(it.url(discovery = true))) }
        directory = sources.map { it.id }.zip(lists).toMap()
        discovered = System.nanoTime()
        for (source in sources) source.failedDiscovery = if (directory[source.id] == null) discovered else null
        return directory
    }

    fun genres(section: VodSection): List<String> = discover().values.filterNotNull().flatten()
        .filter { it.section == section }.map { it.name }.distinct()

    private fun start(query: VodQuery, shelf: Boolean = false): Cursor {
        val feeds = mutableListOf<Feed>()
        val failed = mutableSetOf<String>()
        if (query.section == null) {
            val active = sources.filterNot { it.offline }.ifEmpty { sources }
            active.mapTo(feeds) { Feed(it) }
            sources.filterNot { it in active }.mapTo(failed) { it.id }
        } else {
            val all = discover()
            for (source in sources) {
                val genres = all[source.id]
                if (genres == null) {
                    failed.add(source.id)
                    continue
                }
                val matching = genres.filter {
                    it.section == query.section && (query.genre.isEmpty() || it.name == query.genre)
                }
                val selected = if (shelf) matching.sortedBy { preferred[it.name] ?: Int.MAX_VALUE }.take(2)
                    else matching
                // Limit request fan-out for third-party directories with hundreds of leaves.
                if (feeds.size + selected.size > MAX_FEEDS) failed.add(source.id)
                selected.take(MAX_FEEDS - feeds.size).mapTo(feeds) { Feed(source, it) }
            }
        }
        if (feeds.isEmpty() && failed.isNotEmpty()) unavailable()
        return Cursor(query, feeds, if (query.byYear) currentYear else query.year, failed)
    }

    private fun pages(feeds: List<Feed>, query: VodQuery, matching: Boolean = false): List<Page?> {
        val filter = if (matching) VodQuery() else query
        val keyword = VodTitle.normalized(filter.search.trim())
        val results = parallel(feeds) { feed ->
            val source = feed.source
            val root = source.parser.vodObject(source.url(query, feed.genre, feed.page))
            val rows = root.getAsJsonArray("list")
            require(rows.size() <= 500)
            val items = rows.mapNotNull { row ->
                if (!row.isJsonObject) null
                else row.asJsonObject.vodTitle(source.id, feed.genre, filter, keyword, source::poster)
            }
            val count = root.text("pagecount").toIntOrNull()?.coerceAtMost(10_000) ?: 1
            Page(items, rows.size() > 0 && feed.page < count)
        }
        if (feeds.isNotEmpty() && results.all { it == null }) unavailable()
        return results
    }

    fun home(section: VodSection): VodBatch {
        val state = start(VodQuery(section, newest = true), shelf = true)
        val pages = pages(state.initial, state.query)
        val failed = state.failed + state.initial.indices.filter { pages[it] == null }.map { state.initial[it].source.id }
        return VodBatch(VodTitle.merged(pages.filterNotNull().flatMap { it.items }, true), false, failed.size)
    }

    /** Drain every leaf's pages for a year before stepping back. An early-January
     * visit can skip an empty year, but never scans an entire empty catalogue. */
    fun page(query: VodQuery, reset: Boolean): VodBatch {
        val ticket = revision.incrementAndGet()
        var state = cursor?.takeIf { !reset && it.query == query } ?: start(query)
        val fetched = mutableListOf<VodTitle>()
        val failed = state.failed.toMutableSet()
        for (attempt in 1..2) {
            if (state.remaining.isEmpty()) break
            val pages = pages(state.remaining, query.copy(year = state.year))
            val next = mutableListOf<Feed>()
            for ((feed, page) in state.remaining.zip(pages)) {
                if (page == null) {
                    failed.add(feed.source.id)
                    continue
                }
                fetched.addAll(page.items)
                if (page.more) next.add(feed.copy(page = feed.page + 1))
            }
            val year = state.year
            state = if (next.isEmpty() && query.byYear && year != null && year > 1895) {
                state.copy(remaining = state.initial, year = year - 1)
            } else state.copy(remaining = next)
            if (fetched.isNotEmpty() || !query.byYear) break
        }
        val items = VodTitle.merged(state.items + fetched, query.newest)
        checkActive()
        if (ticket != revision.get()) throw CancellationException()
        state = state.copy(items = items, failed = failed)
        cursor = state
        return VodBatch(items, state.remaining.isNotEmpty(), failed.size)
    }

    fun alternatives(item: VodTitle): VodTitle {
        val missing = sources.filter { source -> !source.offline && item.variants.none { it.sourceID == source.id } }
        if (missing.isEmpty() || item.lookupName.isBlank()) return item
        val other = try {
            pages(missing.map { Feed(it) }, VodQuery(search = item.lookupName), matching = true)
        } catch (_: OnlineCatalog.Invalid) {
            return item
        }
        var found = item
        for (page in other.filterNotNull()) {
            for (title in page.items) if (found.matches(title)) found = found.merge(title)
        }
        return found
    }

    // Reuse the just-resolved bookmark when its detail page requests the lines.
    // No catalogue page or bookmark retains signed playback links.
    private class Detail(val title: VodTitle?, val lines: List<VodLine>, val loaded: Long = System.nanoTime())
    @Volatile private var resolved = emptyMap<VodVariant, Detail>()

    private fun detail(variant: VodVariant, name: String): Detail {
        val source = sources.first { it.id == variant.sourceID }
        val url = source.url(detail = variant.detailID)
        fun selected(target: HttpUrl) = source.parser.vodObject(target).getAsJsonArray("list")
            .first { it.isJsonObject && it.asJsonObject.text("vod_id") == variant.detailID }.asJsonObject
        val row = try {
            selected(url)
        } catch (error: Exception) {
            // A reconnected computer has no prior list grants. Search the same
            // source and require the exact saved ID before retrying its details.
            checkActive()
            if (source.reader == null || name.isBlank()) throw error
            selected(source.url(VodQuery(search = name)))
            selected(url)
        }
        val title = row.vodTitle(source.id, null, VodQuery(), "", source::poster)
        val groups = source.parser.vodEpisodes(url, row).filter(source::playable).groupBy { it.group }
        val lines = groups.map { (group, episodes) ->
            val name = if (groups.size == 1) source.name else source.name + " · " + group
            VodLine(variant, name, episodes)
        }
        return Detail(title, lines)
    }

    fun resolve(variants: List<VodVariant>, name: String = ""): VodTitle {
        val jobs = variants.distinct().take(32)
        val details = parallel(jobs) { detail(it, name) }
        val titles = details.mapNotNull { it?.title }
        var found = titles.firstOrNull() ?: throw OnlineCatalog.Invalid("暂时无法读取影片资料，请检查订阅。")
        for (title in titles.drop(1)) if (found.matches(title)) found = found.merge(title)
        resolved = jobs.zip(details).mapNotNull { (variant, detail) -> detail?.let { variant to it } }.take(4).toMap()
        return found
    }

    fun lines(item: VodTitle): List<VodLine> {
        val prior = resolved
        resolved = emptyMap()
        val details = parallel(item.variants.distinct().take(32)) { variant ->
            prior[variant]?.takeIf { System.nanoTime() - it.loaded < SECONDS.toNanos(30) } ?: detail(variant, item.lookupName)
        }
        val lines = details.filterNotNull().flatMap { it.lines }
            .distinctBy { it.variant.sourceID to it.episodes.map(OnlineEntry::url) }
        if (lines.isEmpty()) throw OnlineCatalog.Invalid("没有可播放的公网分集，请检查订阅。")
        return lines
    }

    override fun close() {
        revision.incrementAndGet()
        pool.shutdownNow().forEach { (it as? Future<*>)?.cancel(true) }
        resolved = emptyMap()
        cursor = null
    }

    companion object {
        private const val MAX_FEEDS = 64
        private val parameters = setOf("ac", "t", "pg", "year", "area", "wd", "ids")
        private val preferred = listOf("动作片", "剧情片", "国产剧", "韩国剧", "国产动漫", "日韩动漫",
            "大陆综艺", "日韩综艺", "短剧", "现代言情", "古装仙侠").withIndex().associate { it.value to it.index }
        val areas = listOf("中国大陆", "中国香港", "中国台湾", "美国", "韩国", "日本", "英国", "法国", "德国", "泰国", "印度", "加拿大")

        private fun endpoint(address: String): HttpUrl? = OnlineHttp.publicUrl(address)?.takeIf {
            address.length <= 4096 && it.encodedPath.trimEnd('/').endsWith("/api.php/provide/vod", true)
        }

        fun supports(address: String): Boolean = endpoint(address) != null

        fun label(address: String): String = when (val host = OnlineHttp.publicUrl(address)?.host) {
            "cj.lziapi.com" -> "量子影视"
            "app.bfzyapi.com" -> "暴风影视"
            else -> host ?: "影视订阅"
        }

        private fun unavailable(): Nothing = throw OnlineCatalog.Invalid("电视暂时无法读取影视目录，请检查网络或改用电脑读取。")
    }
}
