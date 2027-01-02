package local.mitvcast.tv

import com.google.gson.JsonObject
import java.text.Normalizer

internal enum class VodSection(val label: String) {
    MOVIE("电影"), SERIES("电视剧"), ANIME("动漫"), VARIETY("综艺"),
    SHORT("短剧"), DOCUMENTARY("纪录片"), SPORT("体育");

    companion object {
        fun classify(name: String): VodSection? = when (name) {
            "记录片", "纪录片", "纪录" -> DOCUMENTARY
            "体育", "体育赛事", "足球", "篮球", "网球", "斯诺克" -> SPORT
            "短剧", "短剧大全", "AI漫剧", "重生民国", "穿越年代", "现代言情", "反转爽文",
            "女恋总裁", "闪婚离婚", "都市脑洞", "古装仙侠" -> SHORT
            "电影" -> MOVIE
            "预告片", "电影解说" -> null
            else -> when {
                "动漫" in name -> ANIME
                "综艺" in name -> VARIETY
                name.endsWith("剧") -> SERIES
                name.endsWith("片") -> MOVIE
                else -> null
            }
        }
    }
}

internal data class VodQuery(
    val section: VodSection? = null,
    val genre: String = "",
    val year: Int? = null,
    val search: String = "",
    val newest: Boolean = false,
    val area: String = ""
) {
    val byYear get() = !newest && section != null && year == null && search.isBlank()
    val areaTerm get() = when (area) {
        "中国大陆", "中国香港", "中国台湾" -> area.drop(2)
        else -> area
    }
}

internal data class VodBatch(val items: List<VodTitle>, val hasMore: Boolean, val failed: Int)
internal data class VodVariant(val sourceID: String, val detailID: String)
internal data class VodLine(val variant: VodVariant, val name: String, val episodes: List<OnlineEntry>)

internal data class VodTitle(
    val id: String,
    val title: String,
    val year: Int?,
    val section: VodSection,
    val genre: String = "",
    val area: String = "",
    val poster: String? = null,
    val overview: String = "",
    val rating: Double? = null,
    val remarks: String = "",
    val actors: String = "",
    val director: String = "",
    val variants: List<VodVariant> = emptyList(),
    val doubanID: Long? = null,
    val updated: String = "",
    val language: String = ""
) {
    // Some providers append the release year even when vod_year is present.
    val lookupName = when {
        year == null -> title
        title.endsWith("($year)") || title.endsWith("（$year）") -> title.dropLast(6)
        else -> title.removeSuffix(year.toString())
    }.trim().ifEmpty { title }

    private val normalizedName = normalized(lookupName)
    private val nameKey = if (year != null && normalizedName.isNotEmpty()) "$section:$year:$normalizedName" else null
    private val exactKey = doubanID?.let {
        // A single ID can describe several seasons or language editions.
        val dubbed = dub.find(normalizedName)?.groupValues?.get(1).orEmpty()
        val sequel = part.find(normalizedName.replace(dub, ""))?.value.orEmpty()
        "db:$it:$dubbed:$sequel"
    }

    fun matches(other: VodTitle): Boolean {
        if (language.isNotEmpty() && other.language.isNotEmpty() && language != other.language) return false
        if (exactKey != null && other.exactKey != null) return exactKey == other.exactKey
        return (nameKey != null && nameKey == other.nameKey) || variants.any { it in other.variants }
    }

    fun merge(other: VodTitle) = copy(
        variants = (variants + other.variants).distinct().take(32),
        poster = poster ?: other.poster, rating = rating ?: other.rating,
        year = year ?: other.year, doubanID = doubanID ?: other.doubanID,
        genre = genre.ifEmpty { other.genre },
        language = language.ifEmpty { other.language }, area = area.ifEmpty { other.area },
        director = director.ifEmpty { other.director }, actors = actors.ifEmpty { other.actors },
        overview = if (overview.length >= other.overview.length) overview else other.overview,
        remarks = if (remarks.isEmpty() || (updated < other.updated && other.remarks.isNotEmpty())) other.remarks else remarks,
        updated = maxOf(updated, other.updated)
    )

    companion object {
        private val separator = Regex("""[\s\p{Z}\p{P}]""")
        private val dub = Regex("""(粤语|国语|普通话|原声|日语|英语|韩语|台配|中配)版?$""")
        private val part = Regex("""(第[一二三四五六七八九十百0-9]+[季部]|(?<![0-9])[0-9]{1,2})$""")

        fun normalized(text: String): String =
            Normalizer.normalize(text, Normalizer.Form.NFKC).lowercase().replace(separator, "")

        fun merged(titles: List<VodTitle>, newest: Boolean): List<VodTitle> {
            val result = mutableListOf<VodTitle>()
            val index = mutableMapOf<String, MutableSet<Int>>()
            for (title in titles) {
                val keys = listOfNotNull(title.exactKey, title.nameKey, title.id)
                val position = keys.firstNotNullOfOrNull { key ->
                    index[key]?.firstOrNull { result[it].matches(title) }
                } ?: result.size
                if (position == result.size) result.add(title) else result[position] = result[position].merge(title)
                for (key in keys) index.getOrPut(key) { mutableSetOf() }.add(position)
            }
            return result.sortedWith(compareByDescending<VodTitle> { if (newest) 0 else it.year ?: 0 }
                .thenByDescending { it.updated }.thenBy { it.title }.thenBy { it.id })
        }
    }
}

internal data class VodGenre(val id: Int, val name: String, val section: VodSection) {
    companion object {
        fun parse(root: JsonObject): List<VodGenre> {
            val rows = root.getAsJsonArray("class")
            require(rows.size() in 1..512)
            val labels = sortedMapOf<Int, String>()
            val parents = mutableMapOf<Int, Int>()
            for (row in rows) {
                if (!row.isJsonObject) continue
                val obj = row.asJsonObject
                val id = obj.text("type_id").toIntOrNull()?.takeIf { it > 0 } ?: continue
                labels[id] = obj.text("type_name")
                parents[id] = obj.text("type_pid").toIntOrNull() ?: 0
            }
            // In MacCMS, "t" selects an exact category, not its descendants.
            val groups = parents.values.toSet()
            return labels.mapNotNull { (id, name) ->
                if (id in groups || name.isEmpty() || name == "预告片" || name == "电影解说") return@mapNotNull null
                val section = VodSection.classify(name) ?: VodSection.classify(labels[parents[id]].orEmpty())
                    ?: return@mapNotNull null
                VodGenre(id, if (name == "记录片") "纪录片" else name, section)
            }
        }
    }
}

internal val vodID = Regex("[a-zA-Z0-9_.-]{1,128}")
private val htmlTag = Regex("<[^<>]*>")
private val whitespace = Regex("""[\s\p{Z}\p{Cc}\p{Cf}]+""")

private fun JsonObject.raw(field: String): String = get(field)?.takeIf { it.isJsonPrimitive }?.asString.orEmpty()
internal fun JsonObject.text(field: String, limit: Int = 160): String = onlineLabel(raw(field), limit)

internal fun JsonObject.vodTitle(
    sourceID: String, genre: VodGenre?, query: VodQuery, keyword: String, poster: (String) -> String?
): VodTitle? {
    val id = text("vod_id").takeIf(vodID::matches) ?: return null
    val title = text("vod_name")
    if (title.isBlank()) return null
    val kind = text("type_name")
    val section = genre?.section ?: VodSection.classify(kind) ?: return null
    if (query.section != null && section != query.section) return null
    val actual = text("type_id").toIntOrNull()
    if (genre != null && actual != null && actual != genre.id) return null
    if (keyword.isNotEmpty() && keyword !in VodTitle.normalized(title) &&
        keyword !in VodTitle.normalized(text("vod_sub", 512))) return null
    val year = text("vod_year").toIntOrNull()?.takeIf { it in 1800..2100 }
    if (query.year != null && query.year != year) return null
    val area = text("vod_area")
    if (query.areaTerm !in area) return null
    val language = when (text("vod_lang")) {
        "粤语", "广东话" -> "粤语"
        "汉语普通话", "普通话", "国语" -> "国语"
        else -> ""
    }
    return VodTitle(
        "$sourceID/$id", title, year, section, genre?.name ?: kind, area,
        poster = poster(raw("vod_pic")), overview = synopsis(title),
        rating = text("vod_douban_score").toDoubleOrNull()?.takeIf { it > 0 && it <= 10 },
        remarks = text("vod_remarks"), actors = text("vod_actor"), director = text("vod_director"),
        variants = listOf(VodVariant(sourceID, id)),
        doubanID = text("vod_douban_id").toLongOrNull()?.takeIf { it > 0 },
        updated = text("vod_time"), language = language
    )
}

private fun JsonObject.synopsis(title: String): String {
    for (field in listOf("vod_content", "vod_blurb")) {
        val value = raw(field).take(4096).replace(htmlTag, " ").replace("&nbsp;", " ")
            .replace("&amp;", "&").replace("&quot;", "\"").replace(whitespace, " ").trim()
        val clean = onlineLabel(value, 1000)
        if (clean.isNotEmpty() && clean != title && !clean.startsWith("暂无")) return clean
    }
    return ""
}
