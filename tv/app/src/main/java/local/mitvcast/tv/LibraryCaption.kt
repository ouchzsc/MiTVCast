package local.mitvcast.tv

/** Keep the source name for navigation and playback. Only the caption is shortened. */
internal object LibraryCaption {
    private val marker = Regex("""(?i)(?<![a-z0-9])s(\d{1,3})[ ._-]*e(\d{1,4})(?![a-z0-9])""")
    private val numeric = Regex("""^第\s*(\d{1,4})\s*[集话話]""")
    private fun String.clean() = trim(' ', '-', '.', '_', '·', '｜', '|', '—', '：', ':')

    fun season(name: String) = marker.find(name)?.groupValues?.get(1)?.toIntOrNull()

    fun title(name: String, folder: Boolean, series: String? = null, showSeason: Boolean = false): String {
        if (folder) return name
        val stem = name.substringBeforeLast('.').ifBlank { name }
        if (series == null) return stem
        val text = stem.removePrefix(series).clean().ifBlank { return stem }
        val tag = marker.find(text)?.takeIf { it.range.first == 0 }
        val chinese = numeric.find(text)
        val prefix = when {
            tag != null -> {
                val s = if (showSeason) "第 ${tag.groupValues[1].toInt()} 季 " else ""
                s + "第 ${tag.groupValues[2].toInt()} 集"
            }
            chinese != null -> "第 ${chinese.groupValues[1].toInt()} 集"
            else -> return stem
        }
        val rest = text.substring((tag ?: chinese!!).range.last + 1).clean()
        return if (rest.isEmpty()) prefix else "$prefix · $rest"
    }
}
