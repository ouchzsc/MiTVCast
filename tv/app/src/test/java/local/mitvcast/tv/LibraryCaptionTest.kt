package local.mitvcast.tv

import local.mitvcast.tv.LibraryCaption.Item
import org.junit.Assert.assertEquals
import org.junit.Test

class LibraryCaptionTest {
    private fun titles(vararg files: String, series: String? = "夏天", paged: Boolean = false) =
        LibraryCaption.titles(files.map { Item(it) }, series, paged)

    @Test fun seasonFolderWithTenLongCaptions() {
        val files = (1..10).map { Item("远方：山与海 S02E${it.toString().padStart(2, '0')} - 标题 $it.mkv") }
        assertEquals((1..10).map { "第 $it 集" }, LibraryCaption.titles(files, "远方：山与海 第二季"))
        assertEquals("远方：山与海 S02E01 - 标题 1.mkv", files.first().name)
        assertEquals(listOf("第 10 集"), LibraryCaption.titles(files.takeLast(1), "远方：山与海 第二季"))
        assertEquals("远方：山与海 S02E01 - 标题 1", LibraryCaption.titles(files, null).first())
    }

    @Test fun singleEpisodeInSeasonFolderWithYear() {
        for (series in listOf("剧名 第二季（2026）", "剧名 第二季 (2026)", "剧名 S02(2026)")) {
            assertEquals(listOf("第 1 集"), titles("剧名 S02E01 - 示例.mkv", series = series))
        }
        assertEquals(listOf("剧名 S02E01 - 示例"),
            titles("剧名 S02E01 - 示例.mkv", series = "剧名 第二季（加长版）"))
    }

    @Test fun shortensOnlyRecognizableEpisodes() {
        assertEquals(listOf("第 1 集", "第 2 集", "第 3 集", "第 4 集", "第 5 集", "第 6 集"),
            titles("夏天 S01E01 - 车站.mkv", "夏天.EP02.日出.mp4", "第 003 集 · 海边.mov", "夏天.1x04.雪夜.mkv",
                "夏天 第1季 第05集 夕阳.mkv", "夏天.S01E06.1080p.WEB-DL.mkv"))
        assertEquals(listOf("第 1 集", "第 2 集"), titles("Summer.S02E01.mkv", "Summer.S02E02.mkv"))
    }

    @Test fun guardsAmbiguousAndUnrelatedTitles() {
        val stems = listOf("夏天 花絮", "夏天 第02集 预告片", "夏天 S01E03-E05", "夏天 S01E07-09",
            "秋天.S01E02", "夏天 2025", "夏天 第1集至第3集", "夏天.S01E01.trailer")
        val names = stems.map { Item("$it.mp4") } + Item("夏天 S01E01.X", true)
        assertEquals(stems + "夏天 S01E01.X", LibraryCaption.titles(names, "夏天"))
        assertEquals(listOf("夏天 S01E01"), titles("夏天 S01E01.mp4", series = null))
    }

    @Test fun numericCaptionIsNotAnEpisodeRange() {
        assertEquals(listOf("第 3 集", "夏天 S02E03-04", "夏天 S02E05 - E06"),
            titles("夏天 S02E03 - 123.mkv", "夏天 S02E03-04.mkv", "夏天 S02E05 - E06.mkv"))
    }

    @Test fun keepSeasonWhenNecessary() {
        assertEquals(listOf("第 1 季 · 第 1 集", "第 2 季 · 第 1 集", "第 2 集"),
            titles("S01E01.mp4", "S02E01.mp4", "S02E02.mp4"))
        assertEquals(listOf("第 2 季 · 第 12 集"), titles("S02E12.mp4", paged = true))
    }

    @Test fun distinctCutsAndFallback() {
        assertEquals(listOf("第 1 集 · 正片", "第 1 集 · 加长版", "第 2 集"),
            titles("夏天 S01E01 - 正片.mp4", "夏天 第01集 加长版.mkv", "夏天 第02集 海边.mkv"))
        assertEquals(listOf("夏天 S01E01 - 正片", "夏天 第01集 正片"),
            titles("夏天 S01E01 - 正片.mp4", "夏天 第01集 正片.mkv"))
        assertEquals(listOf("S01E01.mp4", "S01E01.mkv"), titles("S01E01.mp4", "S01E01.mkv"))
    }
}
