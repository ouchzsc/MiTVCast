package local.mitvcast.tv

/** Only the displayed labels change. Playback, navigation and history keep the original name and ID. */
internal object LibraryCaption {
    data class Item(val name: String, val folder: Boolean = false) {
        val title = if (folder) name else name.substringBeforeLast('.').ifBlank { name }
    }

    private data class Episode(val index: Int, val show: String, val season: Int?, val number: Int, val suffix: String)

    private val marker = Regex(
        """(?i)(?<![a-z0-9])(?:s(?:eason)?[ ._-]*(\d{1,3})[ ._-]*)?e(?:pisode|p)?[ ._-]*(\d{1,4})(?![a-z0-9])""" +
        """|(?<![a-z0-9])(\d{1,2})x(\d{1,3})(?![a-z0-9])""" +
        """|(?:第\s*(\d{1,3})\s*季\s*)?第\s*(\d{1,4})\s*[集话話]"""
    )
    private val seasonEnd = Regex(
        """(?i)(?:第\s*[0-9零〇一二三四五六七八九十百两]+\s*季|(?<![a-z0-9])s(?:eason)?[ ._-]*\d{1,3})""" +
        """(?:\s*(?:\(\d{4}\)|（\d{4}）))?$"""
    )
    private val extra = Regex("""(?i)花絮|预告|預告|广告|廣告|特辑|样片|樣片|(?<![a-z0-9])(?:trailer|extras?|sample|ncop|nced|ads?)(?![a-z0-9])""")
    private val range = Regex("""(?i)^(?:[~～至到–]\s*)?(?:ep?)?\d{1,3}(?:$|[ ._-]|集)""")
    private fun String.clean() = trim(' ', '-', '.', '_', '·', '｜', '|', '—', '：', ':')

    private fun episode(index: Int, item: Item): Episode? {
        if (item.folder || extra.containsMatchIn(item.title)) return null
        val match = marker.findAll(item.title).singleOrNull() ?: return null
        val tail = item.title.substring(match.range.last + 1)
        val suffix = tail.clean()
        // "S02E03 - 123" is an episode with a numeric title. "S02E03-04" spans episodes.
        val numericTitle = tail.startsWith(" - ") && suffix.isNotEmpty() && suffix.all { it.isDigit() }
        if (!numericTitle && range.containsMatchIn(suffix)) return null
        val fields = match.groupValues
        val pair = when {
            fields[2].isNotEmpty() -> 2
            fields[4].isNotEmpty() -> 4
            else -> 6
        }
        return Episode(index, item.title.take(match.range.first).clean(), fields[pair - 1].toIntOrNull(),
            fields[pair].toInt(), suffix)
    }

    /** Compare the whole received batch, including the cards that are off screen. */
    fun titles(items: List<Item>, series: String?, paged: Boolean = false): List<String> {
        val titles = items.mapTo(mutableListOf()) { it.title }
        if (series == null) return titles
        val episodes = items.mapIndexedNotNull(::episode)
        val base = series.replace(seasonEnd, "").clean()
        val names = episodes.map { it.show }.filter { it.isNotEmpty() }
        val common = names.size > 1 && names.all { it.equals(names.first(), ignoreCase = true) }
        val matching = episodes.filter { it.show.isEmpty() || common ||
            it.show.equals(base, ignoreCase = true) || it.show.equals(series, ignoreCase = true) }
        for ((number, group) in matching.groupBy { it.number }) {
            // When other seasons may lie outside this batch, keep the season if it is known.
            val showSeason = paged || group.mapNotNull { it.season }.distinct().size > 1
            for ((season, cuts) in group.groupBy { if (showSeason) it.season else null }) {
                val prefix = if (season != null) "第 $season 季 · " else ""
                val label = "${prefix}第 $number 集"
                if (cuts.size == 1) {
                    titles[cuts.first().index] = label
                } else if (cuts.distinctBy { it.suffix.lowercase() }.size == cuts.size) {
                    for (cut in cuts) {
                        titles[cut.index] = if (cut.suffix.isEmpty()) label else "$label · ${cut.suffix}"
                    }
                } else if (cuts.distinctBy { titles[it.index] }.size < cuts.size) {
                    // Files differing only in extension should still be distinguishable.
                    for (cut in cuts) titles[cut.index] = items[cut.index].name
                }
            }
        }
        return titles
    }
}
