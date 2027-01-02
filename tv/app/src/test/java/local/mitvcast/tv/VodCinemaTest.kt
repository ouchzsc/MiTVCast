package local.mitvcast.tv

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class VodCinemaTest {
    private var saved: String? = null
    private val history = PlaybackHistory(null) {}
    private fun open() = VodCollection(history, saved) { saved = it }
    private val a = VodVariant("a".repeat(64), "42")
    private val b = VodVariant("b".repeat(64), "21")
    private val film = VodTitle("a/42", "演示影片", 2026, VodSection.MOVIE,
        poster = "https://example.org/poster?token=private", overview = "long description",
        variants = listOf(a, b))
    private fun titles(size: Int) = (1..size).map { film.copy(id = it.toString(), title = "电影 $it") }

    @Test fun subscriptionManagementIsReachableFromTheNavAndEmptyHome() {
        val screen = VodScreen(open())
        repeat(screen.tabs.size) { screen.move(dx = 1) }
        assertEquals(VodScreen.SETTINGS, screen.nav)
        assertEquals("管理", screen.tabs[screen.nav])
        screen.move(dx = -1)
        assertEquals(VodScreen.SEARCH, screen.nav)
        screen.move(dy = 1)
        assertEquals(listOf("刷新首页", "订阅管理"), screen.actions)
        screen.move(dx = 1)
        assertEquals("订阅管理", screen.actions[screen.action])
    }

    @Test fun remoteScrollsRailAndRetainsSelectionWhenHistoryAppears() {
        val screen = VodScreen(open())
        val movies = VodRow("近期电影", titles(18), VodSection.MOVIE)
        val shows = VodRow("近期电视剧", titles(2), VodSection.SERIES)
        screen.replace(listOf(movies, shows))
        screen.move(dy = 1)
        assertEquals(VodScreen.Focus.ACTIONS, screen.focus)
        screen.move(dy = 1)
        repeat(14) { screen.move(dx = 1) }
        assertEquals("电影 15", screen.item?.title)
        assertTrue(screen.item in screen.visible)
        assertEquals(VodScreen.RAIL, screen.visible.size)
        screen.replace(listOf(VodRow("继续观看", listOf(film)), movies, shows))
        assertEquals(1, screen.row)
        assertEquals("电影 15", screen.item?.title)
        screen.move(dy = 1)
        assertEquals("近期电视剧", screen.shelf?.name)
        assertEquals("电影 2", screen.item?.title)
        screen.move(dy = -1)
        screen.move(dy = -1)
        screen.move(dy = -1)
        assertEquals(VodScreen.Focus.ACTIONS, screen.focus)
        screen.move(dy = -1)
        assertEquals(VodScreen.Focus.NAV, screen.focus)
    }

    @Test fun remoteNavigatesResultsAndRequestsAnotherPageOnlyAtTheEnd() {
        val screen = VodScreen(open())
        screen.tab = 2
        screen.query = VodQuery(VodSection.SERIES)
        screen.more = true
        screen.replace(listOf(VodRow("电视剧", titles(20))))
        assertTrue("年份从新到旧" in screen.actions)
        screen.query = screen.query.copy(year = 2020)
        assertFalse("年份从新到旧" in screen.actions)
        screen.move(dy = 1)
        screen.move(dy = 1)
        assertFalse(screen.move(dy = 1))
        assertFalse(screen.move(dy = 1))
        assertEquals(16, screen.index)
        assertEquals(4, screen.visible.size)
        assertTrue(screen.move(dy = 1))
        screen.loading = true
        assertFalse(screen.move(dy = 1))
        screen.move(page = -1)
        screen.move(dy = -1)
        assertEquals(VodScreen.Focus.ACTIONS, screen.focus)
        screen.move(dy = -1)
        assertEquals(2, screen.nav)
    }

    @Test fun returningFromAllMoviesToTheShorterWatchMenuKeepsAValidTarget() {
        val screen = VodScreen(open())
        screen.replace(listOf(VodRow("继续观看", listOf(film)), VodRow("近期电影", titles(2), VodSection.MOVIE)))
        screen.move(dy = 1)
        screen.move(dy = 1)
        screen.move(dy = 1)
        screen.move(dx = -1)
        repeat(3) { screen.move(dx = 1) }
        assertEquals("全部电影", screen.actions[screen.action])
        screen.move(dy = 1)
        screen.move(dy = -1)
        screen.move(dy = -1)
        assertEquals(VodScreen.Focus.ACTIONS, screen.focus)
        assertEquals("收藏", screen.actions[screen.action])
    }

    @Test fun droppingLastFavoriteLeavesAnActionInsteadOfAnInvalidCardFocus() {
        val screen = VodScreen(open())
        screen.tab = VodScreen.MINE
        screen.replace(listOf(VodRow("我的收藏", listOf(film))))
        screen.focus = VodScreen.Focus.CARDS
        screen.action = 2
        screen.replace(emptyList())
        assertEquals("浏览首页", screen.actions[screen.action])
        assertEquals(VodScreen.Focus.ACTIONS, screen.focus)
        assertNull(screen.item)
        assertTrue(screen.visible.isEmpty())
    }

    @Test fun episodeResumeMatchesTheSavedSourceAndEpisodeAcrossDifferentLineOrders() {
        val play = VodPlaying(film, b, "第21集")
        val detail = VodDetail(film, false)
        val episodes = (1..25).map { OnlineEntry("第${it}集", "https://example.org/$it.mp4") }
        detail.lines = listOf(VodLine(a, "来源一", episodes.reversed()), VodLine(b, "来源二", episodes))
        detail.resume = VodProgress(play, 60_000, 80_000)
        detail.select(1)
        assertTrue(detail.canResume)
        assertEquals(20, detail.episode)
        assertEquals(18, detail.start)
        detail.select(0)
        assertFalse(detail.canResume)
        assertEquals(4, detail.episode)
        detail.move(0, 1, 0)
        assertTrue(detail.selecting)
        detail.move(0, 0, 1)
        assertEquals(22, detail.episode)
        detail.move(0, 0, -1)
        detail.move(0, -1, 0)
        assertFalse(detail.selecting)
    }

    @Test fun completedOrFailedPlaysNeverLeaveFalseWatchingEntries() {
        val collection = open()
        val play = VodPlaying(film, b, "第1集")
        collection.finish(play, 0, false)
        assertTrue(collection.watching().isEmpty())
        history.Session(play.key, false, 0).manualSeek(32_000)
        collection.finish(play, 83_000, false)
        assertEquals(32_000L, open().progress(film)?.elapsed)
        val failed = play.copy(episode = "第2集")
        collection.finish(failed, 0, false)
        assertEquals("第1集", collection.progress(film)?.playing?.episode)
        history.Session(play.key, false, 0).finish(true)
        collection.finish(play, 83_000, true)
        assertTrue(open().watching().isEmpty())
    }

    @Test fun collectionRestoresOnlyLabelsAndIdentifiersAndPrunesReplacedSources() {
        val collection = open()
        collection.toggle(film)
        val play = VodPlaying(film, a, "正片")
        history.Session(play.key, false, 0).manualSeek(8000L)
        collection.finish(play, 90_000, false)
        assertFalse(saved!!.contains("https://"))
        assertFalse(saved!!.contains("private"))
        assertFalse(saved!!.contains("long description"))
        assertEquals("演示影片", open().favorites().single().title)
        assertEquals(90_000L, open().progress(film)?.duration)
        collection.toggleSource(a.sourceID)
        assertTrue(open().watching().isEmpty())
        assertEquals(listOf(b), open().favorites().single().variants)
        collection.toggleSource(a.sourceID)
        assertEquals(1, open().watching().size)
        collection.reconcile(setOf(b.sourceID))
        assertTrue(open().watching().isEmpty())
        assertEquals(0L, history.position(play.key))
        assertEquals(listOf(b), open().favorites().single().variants)
        collection.reconcile(emptySet())
        assertTrue(open().favorites().isEmpty())
    }
}
