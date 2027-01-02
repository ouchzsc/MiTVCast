package local.mitvcast.tv

import com.google.gson.JsonArray
import com.google.gson.JsonElement
import com.google.gson.JsonNull
import com.google.gson.JsonObject
import com.google.gson.JsonPrimitive
import com.google.gson.Strictness
import com.google.gson.stream.JsonReader
import com.google.gson.stream.JsonToken
import okhttp3.HttpUrl
import okhttp3.HttpUrl.Companion.toHttpUrlOrNull
import java.io.InterruptedIOException
import java.io.StringReader
import java.util.concurrent.CancellationException

private val controls = Regex("""[\p{Cc}\p{Cf}]""")
private val addressInLabel = Regex("""(?i)://|//|www\.|[a-z0-9.-]+\.[a-z]{2,}[/#?]|[?&][\w.-]+=""")

/** Never copy signed URLs into the canvas, accessibility tree or saved labels. */
internal fun onlineLabel(value: String, limit: Int = 180): String {
    val text = value.take(limit).replace(controls, " ").trim()
    return if (addressInLabel.containsMatchIn(text)) "" else text
}

internal data class OnlineEntry(
    val title: String,
    val url: String,
    val group: String = "",
    val detail: Boolean = false,
    val hls: Boolean = false,
    val remoteId: String? = null
)

/**
 * Data only. Each call has its own budget. Only the root may introduce sites and
 * only an explicit selection can open a detail endpoint. The fetcher and player
 * must enforce the same network policy, including redirects and HLS subrequests.
 */
internal class OnlineCatalog(private val fetch: (String) -> String) {
    fun load(address: String, live: Boolean): List<OnlineEntry> =
        Request().read(address, live, null)

    fun localPlaylist(text: String): List<OnlineEntry> = Request().local(text)

    fun episodes(entry: OnlineEntry): List<OnlineEntry> {
        if (entry.detail) return Request().read(entry.url, false, entry)
        val url = resolve(null, entry.url) ?: throw Invalid("播放地址无效")
        return listOf(entry.copy(url = url.toString()))
    }

    /** Rich MacCMS pages use the same document limits as the original list reader. */
    fun vodObject(url: HttpUrl): JsonObject {
        require(url.toString().length <= MAX_URL)
        val raw = fetch(url.toString())
        require(raw.length <= MAX_DOCUMENT)
        return BoundedJson(raw.trimStart { it.isWhitespace() || it == '\uFEFF' }).read().asJsonObject
    }

    fun poster(base: HttpUrl, raw: String): String? {
        val address = resolve(base, raw)?.takeUnless { it.media() }?.toString() ?: return null
        return OnlineHttp.publicUrl(address)?.toString()
    }

    fun vodEpisodes(url: HttpUrl, row: JsonObject): List<OnlineEntry> =
        Request().selected(url, row).filter { OnlineHttp.publicUrl(it.url) != null }

    class Invalid(val description: String) : IllegalArgumentException(description)

    private inner class Request {
        private val entries = linkedMapOf<String, OnlineEntry>()
        private val visited = mutableSetOf<HttpUrl>()
        private var remaining = MAX_TOTAL
        private var sites = 0
        private var siteFailure: Invalid? = null

        fun local(text: String): List<OnlineEntry> {
            require(text.length <= MAX_TOTAL)
            val raw = text.trimStart { it.isWhitespace() || it == '\uFEFF' }
            require(raw.lineSequence().first().trim().substringBefore(' ').equals("#EXTM3U", true))
            require(raw.lineSequence().none { it.trimStart().startsWith("#EXT-X-", true) })
            playlist(raw, null, "")
            if (entries.isEmpty()) throw Invalid("片单中没有可播放的绝对地址")
            return entries.values.toList()
        }

        fun read(address: String, live: Boolean, detail: OnlineEntry?): List<OnlineEntry> {
            val base = resolve(null, address) ?: throw Invalid("请输入有效的 HTTP 或 HTTPS 地址")
            if (detail == null && base.media()) {
                add(base, if (live) "直播" else "在线视频", "")
            } else {
                document(base, live, "", root = detail == null, detail = detail)
            }
            if (entries.isEmpty()) {
                throw siteFailure ?: Invalid(if (detail == null) "没有可直接播放的内容" else "没有可播放的分集")
            }
            return entries.values.toList()
        }

        private fun add(url: HttpUrl, title: String, group: String, detail: Boolean = false, hls: Boolean = false) {
            if (entries.size >= MAX_ENTRIES || url.toString().length > MAX_URL) return
            val key = url.toString()
            if (key !in entries) entries[key] = OnlineEntry(
                display(title).ifEmpty { "节目 ${entries.size + 1}" }, key, display(group), detail, hls
            )
        }

        private fun document(
            base: HttpUrl, live: Boolean, group: String, root: Boolean = false, detail: OnlineEntry? = null
        ) {
            if (visited.size >= MAX_SITES + 1 || remaining <= 0 || !visited.add(base)) return
            if (Thread.currentThread().isInterrupted) throw CancellationException("加载已取消")
            val raw = try {
                fetch(base.toString())
            } catch (_: CancellationException) {
                throw CancellationException("加载已取消")
            } catch (_: InterruptedException) {
                Thread.currentThread().interrupt()
                throw CancellationException("加载已取消")
            } catch (e: OnlineHttp.SourceError) {
                throw Invalid(e.description)
            } catch (_: InterruptedIOException) {
                throw Invalid("电视连接片源超时。请检查网络后重试，或用电脑选片投屏。")
            } catch (_: Exception) {
                throw Invalid("电视无法连接片源。请检查网络后重试，或用电脑选片投屏。")
            }
            remaining -= raw.length
            if (raw.length > MAX_DOCUMENT || remaining < 0) throw Invalid("订阅内容过大")
            val text = raw.trimStart { it.isWhitespace() || it == '\uFEFF' }
            if (!text.startsWith('{') && !text.startsWith('[')) {
                playlist(text, base, group)
                if (entries.isEmpty() && text.isNotBlank() && !text.startsWith("#EXTM3U", true)) {
                    throw Invalid("订阅格式不正确")
                }
                return
            }
            val obj = try {
                BoundedJson(text).read()
            } catch (_: Exception) {
                throw Invalid("订阅格式不正确")
            }
            val siteKey = if (live) "lives" else "sites"
            if (obj.isJsonObject && obj.asJsonObject["list"]?.isJsonArray != true &&
                (!root || obj.asJsonObject[siteKey]?.isJsonArray != true)) {
                throw Invalid("订阅格式不正确")
            }
            val rows = if (obj.isJsonArray) obj.asJsonArray else obj.array("list")
            val wanted = if (detail == null) null else base.queryParameter("ids")
            for (row in rows) {
                if (entries.size >= MAX_ENTRIES) return
                if (!row.isJsonObject) continue
                val id = row.field("vod_id")
                if (wanted != null && id.isNotBlank() && id != wanted) continue
                val name = display(row.field("vod_name").ifBlank { row.field("name") })
                    .ifBlank { detail?.title.orEmpty() }
                val category = group.ifBlank { row.field("type_name") }
                val play = row.field("vod_play_url").ifBlank { row.field("play_url") }.ifBlank { row.field("url") }
                if (play.isNotBlank()) {
                    links(base, name, category, play, row.field("vod_play_from"), detail != null)
                } else if (detail == null && id.length in 1..128 && ',' !in id && id.none { it.isISOControl() }) {
                    add(base.api(id), name, category, detail = true)
                }
            }
            if (!root) return
            // Nested configurations, spider/jar/ext and parser directives are never followed.
            val ownList = base.api()
            for (site in obj.array(siteKey)) {
                if (sites >= MAX_SITES || entries.size >= MAX_ENTRIES || remaining <= 0) return
                if (!site.isJsonObject) continue
                val type = site.field("type")
                if (type != "1" && !(live && (type.isEmpty() || type == "0"))) continue
                val api = resolve(base, site.field(if (live) "url" else "api")) ?: continue
                val target = if (live || api.media()) api else api.api()
                if (api == base || target in visited || target == ownList || target.toString().length > MAX_URL) continue
                sites++
                val label = display(site.field("name"))
                if (target.media()) add(target, label, "")
                else try {
                    document(target, live, label)
                } catch (e: Invalid) {
                    // Report an offline site only if no other site supplies a usable result.
                    if (siteFailure == null) siteFailure = e
                }
            }
        }

        fun selected(url: HttpUrl, row: JsonObject): List<OnlineEntry> {
            val from = row.field("vod_play_from")
            val line = onlineLabel(from.substringBefore("$$$"), 100).ifEmpty { "线路 1" }
            val title = onlineLabel(row.field("vod_name")).ifEmpty { "正片" }
            links(url, title, line, row.field("vod_play_url"), from, detail = true)
            return entries.values.toList()
        }

        private fun links(
            base: HttpUrl, name: String, category: String, play: String, from: String, detail: Boolean
        ) {
            val sources = from.take(2048).splitToSequence("$$$").take(16).toList()
            val multiple = "$$$" in play
            for ((i, line) in play.splitToSequence("$$$").take(16).withIndex()) {
                val group = if (multiple) onlineLabel(sources.getOrNull(i).orEmpty(), 100).ifEmpty { "线路 ${i + 1}" } else category
                val serial = '#' in line
                for ((number, part) in line.splitToSequence('#').take(MAX_ENTRIES * 2).withIndex()) {
                    if (entries.size >= MAX_ENTRIES) return
                    if (part.length > MAX_URL + 160) continue
                    val value = part.trim()
                    val split = value.indexOf('$').takeIf { it >= 0 && it < 160 &&
                        !value.substring(0, it).contains("://") && '?' !in value.substring(0, it) } ?: -1
                    val url = resolve(base, value.substring(split + 1)) ?: continue
                    if (!url.media()) continue
                    val label = if (split > 0) onlineLabel(value.substring(0, split), 100) else ""
                    val title = when {
                        label.isEmpty() && detail && serial -> "第 ${number + 1} 集"
                        label.isEmpty() -> name
                        detail || name.isEmpty() -> label
                        serial -> "$name · $label"
                        else -> name
                    }
                    add(url, title, group)
                }
            }
        }

        private fun playlist(text: String, base: HttpUrl?, site: String) {
            val lines = text.lineSequence().map { it.trim() }
            // An HLS manifest describes one programme, not a list of selectable segments.
            if (base != null && lines.take(64).any { it.startsWith("#EXT-X-", ignoreCase = true) }) {
                add(base, site.ifEmpty { "在线视频" }, "", hls = true)
                return
            }
            var title = ""
            var group = ""
            var extended = false
            var genre = ""
            for (line in lines.take(16_384)) {
                if (entries.size >= MAX_ENTRIES) return
                if (line.isBlank()) continue
                if (line.length > 8192) {
                    title = ""
                    group = ""
                    continue
                }
                when {
                    line.startsWith("#EXTM3U", true) -> extended = true
                    line.startsWith("#EXTINF:", true) -> {
                        extended = true
                        var quote: Char? = null
                        val comma = line.indexOfFirst { c ->
                            if (quote == c) quote = null else if (quote == null && (c == '"' || c == '\'')) quote = c
                            c == ',' && quote == null
                        }
                        val meta = if (comma < 0) line else line.substring(0, comma)
                        val attrs = attribute.findAll(meta).associate { match ->
                            match.groupValues[1].lowercase() to match.groupValues.drop(2).firstOrNull { it.isNotEmpty() }.orEmpty()
                        }
                        title = if (comma < 0) "" else line.substring(comma + 1).trim()
                        if (title.isBlank()) title = attrs["tvg-name"].orEmpty()
                        group = attrs["group-title"].orEmpty()
                    }
                    line.startsWith("#EXTGRP:", true) -> group = line.substringAfter(':')
                    line.startsWith('#') -> Unit
                    else -> {
                        // TVBox live text may use "group,#genre#" then "channel,URL".
                        val named = !extended && ',' in line && line.substringBefore(',').none { it in ":?/" }
                        val link = if (named) line.substringAfter(',').trim() else line
                        if (named) {
                            title = line.substringBefore(',').trim()
                            if (link.equals("#genre#", true)) {
                                genre = title
                                title = ""
                                continue
                            }
                        }
                        val url = resolve(base, link)
                        if (url != null && (url.media() || (extended || named) &&
                                link.none { it.isWhitespace() } && '.' !in url.pathSegments.last())) {
                            add(url, title, group.ifBlank { genre.ifBlank { site } })
                        }
                        title = ""
                        group = ""
                    }
                }
            }
        }
    }

    /** Bound both nesting and total allocations, including ignored third-party metadata. */
    private class BoundedJson(text: String) {
        private val reader = JsonReader(StringReader(text)).apply { strictness = Strictness.STRICT }
        private var nodes = 0

        fun read(): JsonElement = value(0).also { require(reader.peek() == JsonToken.END_DOCUMENT) }

        private fun value(depth: Int): JsonElement {
            require(depth <= 16 && ++nodes <= 40_000)
            return when (reader.peek()) {
                JsonToken.BEGIN_OBJECT -> JsonObject().apply {
                    reader.beginObject()
                    while (reader.hasNext()) {
                        val key = reader.nextName()
                        require(!has(key))
                        add(key, value(depth + 1))
                    }
                    reader.endObject()
                }
                JsonToken.BEGIN_ARRAY -> JsonArray().apply {
                    reader.beginArray()
                    while (reader.hasNext()) add(value(depth + 1))
                    reader.endArray()
                }
                JsonToken.STRING, JsonToken.NUMBER -> JsonPrimitive(reader.nextString())
                else -> { reader.skipValue(); JsonNull.INSTANCE }
            }
        }
    }

    private companion object {
        const val MAX_SITES = 4
        const val MAX_DOCUMENT = 1_048_576
        const val MAX_TOTAL = MAX_DOCUMENT * 2
        const val MAX_ENTRIES = 500
        const val MAX_URL = 4096
        val media = setOf("m3u8", "mp4", "m4v", "mkv", "webm", "mov", "ts", "mp3", "aac", "m4a", "flv")
        val scheme = Regex("^[a-zA-Z][a-zA-Z0-9+.-]*:")
        val authority = Regex("""^https?://[^/?#@]+(?:[/?#]|$)""", RegexOption.IGNORE_CASE)
        val blocked = setOf("js", "mjs", "jar", "class", "apk", "dex", "so", "py", "html", "htm")
        val attribute = Regex("""(?i)(?:^|\s)(group-title|tvg-name)\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s,]+))""")

        fun display(text: String) = text.take(100).replace(controls, " ").trim()
        fun HttpUrl.media() = pathSegments.last().substringAfterLast('.', "").lowercase() in media

        fun resolve(base: HttpUrl?, input: String): HttpUrl? {
            if (input.length !in 1..MAX_URL) return null
            val value = input.trim()
            if (value.isBlank() || value.startsWith("csp_", true) || value.any { it.isISOControl() || it in "\\|<>" }) return null
            if ((base == null || scheme.containsMatchIn(value)) && !authority.containsMatchIn(value)) return null
            val url = if (base == null) value.toHttpUrlOrNull() else base.resolve(value)
            if (url == null || url.username.isNotEmpty() || url.password.isNotEmpty() ||
                url.pathSegments.last().substringAfterLast('.', "").lowercase() in blocked) return null
            return url.newBuilder().fragment(null).build().takeIf { it.toString().length <= MAX_URL }
        }

        fun HttpUrl.api(id: String? = null): HttpUrl {
            val builder = newBuilder()
            for (name in queryParameterNames) {
                when (name.lowercase()) {
                    "ac", "ids" -> builder.removeAllQueryParameters(name)
                    "pg", "wd" -> if (id != null) builder.removeAllQueryParameters(name)
                }
            }
            builder.addQueryParameter("ac", if (id == null) "list" else "detail")
            if (id != null) builder.addQueryParameter("ids", id)
            return builder.build()
        }

        fun JsonElement.array(name: String): JsonArray =
            if (isJsonObject && asJsonObject[name]?.isJsonArray == true) asJsonObject.getAsJsonArray(name) else JsonArray()
        fun JsonElement.field(name: String): String =
            asJsonObject[name]?.takeIf { it.isJsonPrimitive }?.asString?.trim().orEmpty()
    }
}
