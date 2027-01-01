package local.mitvcast.tv

import org.junit.Assert.assertEquals
import org.junit.Test

class LibraryCaptionTest {
    @Test fun shortensOnlyRecognizableEpisodeTitles() {
        assertEquals("第 1 集 · 车站", LibraryCaption.title("夏天 S01E01 - 车站.mkv", false, "夏天"))
        assertEquals("第 2 季 第 12 集", LibraryCaption.title("S02E12.mp4", false, "夏天", true))
        assertEquals("第 12 集 · 海边", LibraryCaption.title("第 012 集 · 海边.mov", false, "夏天"))
        assertEquals("夏天 花絮", LibraryCaption.title("夏天 花絮.mp4", false, "夏天"))
        assertEquals("夏天 S01E01", LibraryCaption.title("夏天 S01E01.mp4", false))
        assertEquals("S01E01.X", LibraryCaption.title("S01E01.X", true, "剧集"))
        assertEquals("秋天.S01E02", LibraryCaption.title("秋天.S01E02.mp4", false, "夏天"))
        assertEquals(2, LibraryCaption.season("剧名.S02E12.mkv"))
    }
}
