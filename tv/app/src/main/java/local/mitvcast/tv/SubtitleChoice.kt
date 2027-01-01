package local.mitvcast.tv

import java.util.Locale

/** One supported subtitle track. For Media3 cues, pass the original MIME from Format.codecs. */
internal data class SubtitleChoice(
    val language: String?,
    val label: String?,
    val mime: String?,
    val default: Boolean = false,
    val forced: Boolean = false
) {
    private enum class Chinese(val title: String) { SIMPLIFIED("简中"), GENERIC("中文"), TRADITIONAL("繁中") }

    private val chinese: Chinese?
    private val english: Boolean
    private val partial: Boolean
    private val title: String

    init {
        // Matroska often gives all Chinese tracks the same language, with the script only in the title.
        val tag = language.orEmpty().take(40).trim().lowercase().replace('_', '-')
        val code = tag.substringBefore('-')
        val metadata = tag + " " + label.orEmpty().take(160).lowercase()
        val words = token.findAll(metadata).map { it.value }.toSet()
        val isChinese = words.any { it in chineseCodes } || chineseTitle.containsMatchIn(metadata)
        chinese = when {
            "hans" in words || "chs" in words || "simplified" in words || simplified.containsMatchIn(metadata) ->
                Chinese.SIMPLIFIED
            "hant" in words || "cht" in words || "traditional" in words || traditional.containsMatchIn(metadata) ->
                Chinese.TRADITIONAL
            !isChinese -> null
            "cn" in words || "sg" in words -> Chinese.SIMPLIFIED
            "tw" in words || "hk" in words || "mo" in words -> Chinese.TRADITIONAL
            else -> Chinese.GENERIC
        }
        partial = forced || "forced" in words || annotations.containsMatchIn(metadata)
        english = chinese == null && (code == "en" || "eng" in words || "english" in words || "英文" in metadata)
        title = chinese?.title ?: when {
            english -> "英文"
            code == "ja" || code == "jpn" || "japanese" in words || "日文" in metadata -> "日文"
            code == "ko" || code == "kor" || "korean" in words || "韩文" in metadata -> "韩文"
            code == "und" || !languageCode.matches(code) -> "未知语言"
            else -> Locale.forLanguageTag(code).getDisplayLanguage(Locale.SIMPLIFIED_CHINESE).take(10)
                .ifBlank { "未知语言" }
        }
    }

    private val codec = when (mime?.substringBefore(';')?.trim()?.lowercase()) {
        "application/x-subrip", "srt", "subrip" -> "SRT"
        "text/x-ssa", "ssa", "ass" -> "ASS"
        "text/vtt", "application/x-mp4-vtt" -> "VTT"
        "application/ttml+xml" -> "TTML"
        "application/x-quicktime-tx3g" -> "TX3G"
        "application/pgs" -> "PGS"
        "application/dvbsubs" -> "DVB"
        "application/vobsub" -> "VobSub"
        "application/cea-608", "application/x-mp4-cea-608" -> "CC608"
        "application/cea-708" -> "CC708"
        else -> null
    }

    fun displayName(): String =
        listOfNotNull(title, codec, if (partial) "强制" else null).joinToString(" · ")

    private val codecRank = when {
        chinese == null -> 0
        codec == "SRT" -> 0
        codec == "ASS" -> 1
        else -> 2
    }

    companion object {
        private val token = Regex("[a-z]+")
        private val languageCode = Regex("[a-z]{2,3}")
        private val chineseCodes = setOf("zh", "chi", "zho", "cmn", "yue", "chinese", "mandarin")
        private val chineseTitle = Regex("中文|汉语|漢語|国语|國語|普通话|普通話|中字|中英|英中")
        private val simplified = Regex("简[中体英]|簡[中體英]|[中英][简簡]")
        private val traditional = Regex("繁[中体體英]|[中英]繁")
        private val annotations = Regex("""强制|強制|仅标识|僅標識|\bsigns\s*(?:&|and|/)\s*songs\b""")

        // Prefer complete dialogue. Within each Chinese script, SRT avoids ASS styling issues.
        // For other languages honor the file default, then prefer English. Equal tracks keep source order.
        private val preference = compareBy<SubtitleChoice>(
            { it.partial },
            { it.chinese?.ordinal ?: Chinese.entries.size },
            { it.codecRank },
            { !it.default },
            { !it.english }
        )

        fun preferred(choices: List<SubtitleChoice>): Int =
            choices.indices.minWithOrNull { a, b -> preference.compare(choices[a], choices[b]) } ?: -1
    }
}
