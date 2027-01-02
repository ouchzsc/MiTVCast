package local.mitvcast.tv

import com.google.gson.GsonBuilder
import com.google.gson.JsonElement
import com.google.gson.JsonObject
import com.google.gson.Strictness
import com.google.gson.reflect.TypeToken
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale
import java.util.TimeZone

internal data class LivePage(val id: String, val title: String, val url: String)

internal data class LiveProgram(val title: String, val endMs: Long)
internal data class LivePreview(val channel: String, val title: String, val startMs: Long)

/** Only the bundled directory supplies links. Neither EPG response is a source of URLs. */
internal object OfficialLive {
    private val channels = listOf(
        "cctv1", "cctv2", "cctv3", "cctv4", "cctv5", "cctv5plus", "cctv6", "cctv7", "cctv8",
        "cctvjilu", "cctv10", "cctv11", "cctv12", "cctv13", "cctvchild", "cctv15", "cctv16", "cctv17"
    )
    private val sports = listOf("cctv5", "cctv5plus", "cctv16")
    private const val EPG = "https://api.cntv.cn/epg/"
    private const val DAY_MS = 86_400_000L
    private val gson = GsonBuilder().setStrictness(Strictness.STRICT).create()
    // A map rejects duplicate fields and preserves the distinction between 0 and "0".
    private val rowType = object : TypeToken<List<Map<String, JsonElement>?>>() {}
    private val league = Regex("美国职业篮球联赛|美国男篮职业联赛|美国男子职业篮球联赛|美职篮|(?<![a-z])NBA(?![a-z])",
        RegexOption.IGNORE_CASE)
    private val other = Regex("录像|录播|回放|重播|集锦|精华|精选|五佳|十佳|回顾|经典|前瞻|预告|赛前|赛后|新闻|快讯|专访")

    fun catalog(json: String): List<LivePage> = rows(json).mapNotNull { row ->
        val id = row["id"].text()
        val title = onlineLabel(row["title"].text())
        val url = row["url"].text()
        if (id !in channels || row["group"].text() != "CCTV" || title.isEmpty() ||
            url != "https://tv.cctv.com/live/$id/") return@mapNotNull null
        LivePage(id, title, url)
    }.distinctBy { it.id }

    fun programs(fetch: (String) -> String, now: Long = System.currentTimeMillis()): Map<String, LiveProgram> {
        val url = "${EPG}nowepg?c=${channels.joinToString(",")}&serviceId=tvcctv"
        val current = rows(fetch(url)).filter { row ->
            val start = row["ints"].millis() ?: return@filter false
            val end = row["inte"].millis() ?: return@filter false
            start <= now && now < end && end - start <= DAY_MS
        }.groupBy { it["c"].text() }
        return buildMap {
            for (id in channels) {
                val row = current[id]?.singleOrNull() ?: continue
                if (row["vip_flag"].number() != "0") continue
                val title = row["t"].title()
                val end = row["inte"].millis() ?: continue
                if (title.isNotEmpty()) put(id, LiveProgram(title, end))
            }
        }
    }

    fun isNBAGame(title: String): Boolean = league.containsMatchIn(title) && !other.containsMatchIn(title)

    fun matchup(title: String): String {
        val pair = Regex("""[(（]([^()（）-]+)-([^()（）-]+)[)）]""").find(title) ?: return title
        return pair.groupValues[1].trim() + "  vs  " + pair.groupValues[2].trim()
    }

    /** Daily schedules have no access flag for individual broadcasts. They only supply previews. */
    fun previews(fetch: (String) -> String, now: Long = System.currentTimeMillis()): List<LivePreview> {
        val date = SimpleDateFormat("yyyyMMdd", Locale.US).apply { timeZone = TimeZone.getTimeZone("Asia/Shanghai") }
        val games = mutableListOf<LivePreview>()
        for (day in 0..1) {
            val key = date.format(Date(now + day * DAY_MS))
            val url = "${EPG}getEpgInfoByChannelNew?c=${sports.joinToString(",")}&serviceId=tvcctv&d=$key"
            val response = gson.fromJson(document(fetch(url)), JsonObject::class.java)
            val data = response?.getAsJsonObject("data") ?: continue
            for (id in sports) {
                val rows = data.getAsJsonObject(id)?.getAsJsonArray("list") ?: continue
                for (item in rows) {
                    if (!item.isJsonObject) continue
                    val row = item.asJsonObject
                    val title = row["title"].title()
                    if (!isNBAGame(title)) continue
                    val start = row["startTime"].millis() ?: continue
                    val end = row["endTime"].millis() ?: continue
                    if (end > start && date.format(Date(start)) == key) games += LivePreview(id, title, start)
                }
            }
        }
        // The noon news can split a single game in two. Merge before removing games already underway.
        return games.sortedBy { it.startMs }.distinctBy { date.format(Date(it.startMs)) to it.title }
            .filter { it.startMs > now }.take(4)
    }

    private fun document(raw: String): String {
        require(raw.length <= 1_048_576)
        return raw.removePrefix("\uFEFF")
    }

    private fun rows(raw: String) = requireNotNull(gson.fromJson(document(raw), rowType)).filterNotNull()

    private fun JsonElement?.text() =
        if (this != null && isJsonPrimitive && asJsonPrimitive.isString) asString else ""

    private fun JsonElement?.title() = text().takeIf { it.length <= 120 }?.let { onlineLabel(it) }.orEmpty()

    private fun JsonElement?.number() =
        if (this != null && isJsonPrimitive && asJsonPrimitive.isNumber) asString else null

    private fun JsonElement?.millis() =
        number()?.toLongOrNull()?.takeIf { it in 1..Long.MAX_VALUE / 1000 }?.times(1000)
}
