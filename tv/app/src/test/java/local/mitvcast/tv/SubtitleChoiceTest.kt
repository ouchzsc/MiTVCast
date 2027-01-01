package local.mitvcast.tv

import org.junit.Assert.assertEquals
import org.junit.Test

class SubtitleChoiceTest {
    private val srt = "application/x-subrip"
    private val ass = "text/x-ssa"

    @Test fun picksSimplifiedSrtInALargeMultilingualMkv() {
        val choices = listOf(
            SubtitleChoice("eng", "English", srt, default = true),
            SubtitleChoice("chi", "简中", ass, default = true),
            SubtitleChoice("chi", "简中", srt),
            SubtitleChoice("chi", "繁中", ass),
            SubtitleChoice("chi", "繁中", srt)
        ) + List(52) { SubtitleChoice("ja", null, srt) }
        assertEquals(2, SubtitleChoice.preferred(choices))
        assertEquals(listOf("英文 · SRT", "简中 · ASS", "简中 · SRT", "繁中 · ASS", "繁中 · SRT"),
            choices.take(5).map { it.displayName() })
    }

    @Test fun scriptHasPriorityOverFormatAndRegion() {
        val choices = listOf(
            SubtitleChoice("en", null, srt, default = true),
            SubtitleChoice("zh-Hant-CN", null, srt),
            SubtitleChoice("zho", null, srt),
            SubtitleChoice("cmn_Hans_TW", null, ass)
        )
        for (i in choices.indices) assertEquals(i, SubtitleChoice.preferred(choices.take(i + 1)))
    }

    @Test fun recognizesTagsAndLabelsEvenWithMissingLanguage() {
        for (tag in listOf("zh_CN", "ZH-sg", "cmn-Hans", "chi-CN", "chs")) {
            assertEquals(tag, "简中", SubtitleChoice(tag, null, null).displayName())
        }
        for (tag in listOf("zh-TW", "zh-HK", "yue-MO", "zho-Hant", "CHT")) {
            assertEquals(tag, "繁中", SubtitleChoice(tag, null, null).displayName())
        }
        for (label in listOf("简体中文", "簡體中文", "简英双语", "Chinese (Simplified)", "CHS_ENG", "Hans")) {
            assertEquals(label, "简中", SubtitleChoice(null, label, null).displayName())
        }
        for (label in listOf("繁體中文", "繁中", "繁体", "Chinese [Traditional]", "CHT+ENG", "Hant")) {
            assertEquals(label, "繁中", SubtitleChoice("und", label, null).displayName())
        }
        for (label in listOf("Chinese", "中英双语", "普通话", "中文")) {
            assertEquals(label, "中文", SubtitleChoice(null, label, null).displayName())
        }
    }

    @Test fun completeDialogueWinsAndForcedOnlyTracksStillWork() {
        val forced = SubtitleChoice("zh-CN", null, srt, forced = true, default = true)
        val annotations = SubtitleChoice("chi", "简中 · Signs & Songs", srt)
        val forcedEnglish = SubtitleChoice("eng", "Forced", srt)
        val partial = listOf(forcedEnglish, annotations, forced)
        assertEquals(2, SubtitleChoice.preferred(partial))
        assertEquals(3, SubtitleChoice.preferred(partial + SubtitleChoice("zh-TW", null, ass)))
        assertEquals(3, SubtitleChoice.preferred(partial + SubtitleChoice("eng", "Full", srt)))
        assertEquals("简中 · SRT · 强制", forced.displayName())
        assertEquals("英文 · SRT · 强制", forcedEnglish.displayName())
    }

    @Test fun defaultsAndStableOrderWhenNoClearPreference() {
        val first = SubtitleChoice("ja", null, srt)
        val english = SubtitleChoice("en-US", null, ass)
        val chinese = SubtitleChoice("zh", null, ass)
        assertEquals(-1, SubtitleChoice.preferred(emptyList()))
        assertEquals(0, SubtitleChoice.preferred(listOf(first, first.copy(language = "ko"))))
        assertEquals(1, SubtitleChoice.preferred(listOf(first, english)))
        assertEquals(0, SubtitleChoice.preferred(listOf(first.copy(default = true), english)))
        assertEquals(1, SubtitleChoice.preferred(listOf(chinese, chinese.copy(default = true))))
        assertEquals(0, SubtitleChoice.preferred(listOf(chinese, chinese)))
    }

    @Test fun unknownMetadataCannotInjectTrackNamesOrFakeALanguage() {
        assertEquals("未知语言", SubtitleChoice(null, null, "application/x-media3-cues").displayName())
        assertEquals("未知语言", SubtitleChoice("und", "machine".repeat(200), "bad\ncodec").displayName())
        assertEquals("日文 · VTT", SubtitleChoice("jpn", "\u202E\n标题", "text/vtt").displayName())
        assertEquals("韩文 · PGS", SubtitleChoice("ko", null, "application/pgs").displayName())
        assertEquals("中文 · SRT", SubtitleChoice("cmn", null, "application/x-subrip; charset=utf8").displayName())
    }
}
