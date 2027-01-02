package local.mitvcast.tv

import okhttp3.HttpUrl.Companion.toHttpUrl
import okio.ByteString.Companion.encodeUtf8
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.IOException
import java.util.concurrent.atomic.AtomicInteger

class VodCatalogTest {
    private val first = "https://a.example/api.php/provide/vod/?key=a%2Bb&T=10&area=old&year=1999&ac=list&pg=2&wd=old"
    private val second = "https://b.example/api.php/provide/vod"
    private val sources = listOf(first, second)

    @Test fun onlyDirectPublicMacCmsEndpointsUseTheMovieBrowser() {
        for (site in sources) assertTrue(VodCatalog.supports(site))
        for (site in listOf("http://tv.local/api.php/provide/vod", "https://user:secret@a.example/api.php/provide/vod",
            "http://127.0.0.1/api.php/provide/vod/", "file:///api.php/provide/vod/",
            "https://a.example/movie.mp4?ac=list", "https://a.example/playlist?path=/api.php/provide/vod/")) {
            assertFalse(site, VodCatalog.supports(site))
        }
    }

    @Test fun pagesAdvanceEachLeafAndYearIndependently() {
        VodCatalog(sources, 2027) { address ->
            val url = address.toHttpUrl()
            val a = url.host == "a.example"
            if (a) assertTrue(url.encodedQuery!!.startsWith("key=a%2Bb&"))
            assertNull(url.queryParameter("wd"))
            assertNull(url.queryParameter("T"))
            val id = if (a) 9 else 24
            val page = url.queryParameter("pg")
            val year = url.queryParameter("year")
            if (url.queryParameter("ac") == "list") {
                assertNull(year)
                assertNull(url.queryParameter("area"))
                assertNull(url.queryParameter("t"))
                assertEquals("1", page)
                """{"class":[{"type_id":1,"type_name":"电影片"},{"type_id":"$id","type_pid":1,"type_name":"科幻片"},
                     {"type_id":20,"type_pid":1,"type_name":"记录片"},{"type_id":26,"type_pid":1,"type_name":"预告片"}]}"""
            } else {
                assertEquals("detail", url.queryParameter("ac"))
                assertEquals(id.toString(), url.queryParameter("t"))
                assertEquals("大陆", url.queryParameter("area"))
                val pages = if (a && year == "2026") 2 else 1
                assertTrue(page == "1" || pages == 2 && page == "2")
                if (year == "2027") """{"list":[]}"""
                else """{"pagecount":"$pages","list":[
                    {"vod_id":"$year-$page","vod_name":"朋友$page","type_id":$id,"vod_area":"中国大陆","vod_year":"$year"},
                    {"vod_id":"bad","vod_name":"错误地区","type_id":$id,"vod_area":"英国","vod_year":"$year"},
                    {"vod_id":3,"vod_name":"错误年份","type_id":$id,"vod_area":"大陆","vod_year":"2000"},
                    {"vod_id":4,"vod_name":"错误类型","type_id":999,"vod_area":"大陆","vod_year":"$year"}]}"""
            }
        }.use { catalog ->
            assertEquals(listOf("科幻片"), catalog.genres(VodSection.MOVIE))
            assertEquals(listOf("纪录片"), catalog.genres(VodSection.DOCUMENTARY))
            val query = VodQuery(VodSection.MOVIE, area = "中国大陆")
            val top = catalog.page(query, true)
            assertEquals(2, top.items.single().variants.size)
            assertEquals(2026, top.items.single().year)
            assertTrue(top.hasMore)
            assertEquals(2, catalog.page(query, false).items.size)
            assertEquals(listOf(2026, 2026, 2025), catalog.page(query, false).items.map { it.year })
            val single = catalog.page(query.copy(year = 2014, genre = "科幻片"), true)
            assertEquals(2014, single.items.single().year)
            assertFalse(single.hasMore)
        }
    }

    @Test fun homeShowsPreferredRecentSubgenresAndSurvivesOneOfflineSource() {
        val calls = AtomicInteger()
        VodCatalog(sources) { address ->
            val url = address.toHttpUrl()
            if (url.host == "a.example") throw IOException(address)
            if (url.queryParameter("ac") == "list") {
                """{"class":[{"type_id":1,"type_name":"科幻片"},{"type_id":2,"type_name":"剧情片"},
                    {"type_id":3,"type_name":"动作片"}]}"""
            } else {
                assertNull(url.queryParameter("year"))
                val type = url.queryParameter("t")
                calls.incrementAndGet()
                when (type) {
                    "1" -> """{"list":[]}"""
                    "2" -> """{"list":[{"vod_id":2,"vod_name":"旧片","vod_year":"2026","vod_time":"2026-02-15"}]}"""
                    "3" -> """{"list":[{"vod_id":3,"vod_name":"新片","vod_time":"2026-03-01"}]}"""
                    else -> throw AssertionError()
                }
            }
        }.use { catalog ->
            val home = catalog.home(VodSection.MOVIE)
            assertEquals(listOf("新片", "旧片"), home.items.map { it.title })
            assertEquals(1, home.failed)
            assertEquals(2, calls.get())
            assertFalse(catalog.page(VodQuery(VodSection.MOVIE, newest = true), true).hasMore)
            assertEquals(5, calls.get())
        }
    }

    @Test fun preservesDifferentLanguagesSeasonsAndConflictingIds() {
        fun work(id: String, title: String, db: Long?, lang: String = "") =
            VodTitle(id, title, 2020, VodSection.MOVIE, variants = listOf(VodVariant("site", id)),
                doubanID = db, language = lang)
        val results = VodTitle.merged(listOf(
            work("a", "影片（2020）", 123, "国语"), work("b", "影片", 123, "粤语"),
            work("c", "影片", 123, "国语"), work("d", "影片2", 123), work("e", "影片", 456),
            work("f", "另 一 部", null), work("g", "另一部2020", null), work("h", "影片第二季", 123),
            work("i", "影片粤语", 123)
        ), false)
        assertEquals(7, results.size)
        assertEquals(listOf("a", "c"), results.first { it.id == "a" }.variants.map { it.detailID })
        assertEquals(listOf("f", "g"), results.first { it.id == "f" }.variants.map { it.detailID })
    }

    @Test fun searchResolvesSelectedDetailsOnlyAndCombinesPlayableRoutes() {
        val lookups = AtomicInteger()
        val separator = "$"
        VodCatalog(sources) { address ->
            val url = address.toHttpUrl()
            assertNull(url.queryParameter("t"))
            assertNull(url.queryParameter("area"))
            assertNull(url.queryParameter("year"))
            val a = url.host == "a.example"
            if (url.queryParameter("ids") != null) {
                assertNull(url.queryParameter("wd"))
                assertNull(url.queryParameter("pg"))
                assertEquals(if (a) "1" else "2", url.queryParameter("ids"))
                lookups.incrementAndGet()
            } else {
                assertEquals("朋友+2", url.queryParameter("wd"))
            }
            val episode = "第1集" + separator + "https://media.example/1.m3u8"
            val record = if (a) """
                {"vod_id":1,"vod_name":"朋友+2（2026）","type_name":"国产剧","vod_year":2026,
                 "vod_pic":"http://10.0.0.1/thumb.png","vod_content":"暂无简介","vod_blurb":"<p>往日&nbsp;记忆</p>",
                 "vod_douban_score":"0.0","vod_play_from":"甲${separator}${separator}${separator}乙","vod_play_url":"$episode#$episode#http://127.0.0.1/no.mp4${separator}${separator}${separator}上集$/a.mp4#下集$/b.mp4"}
            """ else """
                {"vod_id":"2","vod_name":"朋友+2","type_name":"国产剧","vod_year":"2026","vod_pic":"/cover.jpg",
                 "vod_douban_score":"8.3","vod_play_url":"$episode","vod_content":"<p>故事&nbsp;与旧时记忆</p>"}
            """
            """{"list":[{"vod_id":true,"vod_name":"朋友+2","type_name":"国产剧"},
                {"vod_id":"3&year=0","vod_name":"朋友+2","type_name":"国产剧"},
                {"vod_id":"other","vod_name":"另一部","type_name":"国产剧","vod_play_url":"wrong.mp4"},$record]}"""
        }.use { catalog ->
            val top = catalog.page(VodQuery(search = "朋友+2"), true).items.single()
            assertEquals(sources.map { it.encodeUtf8().sha256().hex() }, top.variants.map { it.sourceID })
            assertEquals(8.3, top.rating)
            assertEquals("https://b.example/cover.jpg", top.poster)
            assertEquals("故事 与旧时记忆", top.overview)
            assertEquals(0, lookups.get())
            val saved = catalog.resolve(top.variants.take(1))
            assertNull(saved.poster)
            assertNull(saved.rating)
            assertEquals("往日 记忆", saved.overview)
            val full = catalog.alternatives(saved)
            assertEquals(top.variants, full.variants)
            val lines = catalog.lines(full)
            assertEquals(2, lookups.get())
            assertEquals(listOf("a.example · 甲", "a.example · 乙", "b.example"), lines.map { it.name })
            assertEquals(listOf("第1集", "上集", "下集", "第1集"), lines.flatMap { it.episodes }.map { it.title })
        }
    }

    @Test fun malformedAndOversizedRepliesCannotLeakSubscriptionCredentials() {
        for (bad in listOf("""{"list":[],"list":[]}""", "[", "x".repeat(1_048_577), "[".repeat(64))) {
            VodCatalog(listOf(first)) { bad }.use { catalog ->
                val failure = assertThrows(OnlineCatalog.Invalid::class.java) {
                    catalog.page(VodQuery(search = "海岸"), true)
                }
                assertFalse(failure.message!!.contains("key"))
                assertNull(failure.cause)
            }
        }
    }

    @Test fun untrustedLabelsNeverPersistAddressesAndUnnamedEpisodesRemainDistinct() {
        val delimiter = "$"
        val routes = "www.example.org" + "$$$" + "备用"
        val play = "www.example.org" + delimiter + "/one.mp4#/two.mp4" + "$$$" + "/three.mp4"
        VodCatalog(listOf(first)) {
            """{"list":[{"vod_name":"www.example.org","type_name":"国产剧","vod_id":"1"},
                {"vod_name":"剧集","type_name":"国产剧","vod_id":"2","vod_director":"https://secret.example/",
                 "vod_pic":"https://media.example/stream.mp4","vod_remarks":"www.example.org",
                 "vod_content":"secret.example/path","vod_play_from":"$routes","vod_play_url":"$play"}]}"""
        }.use { catalog ->
            val item = catalog.page(VodQuery(), true).items.single()
            assertTrue(item.remarks.isBlank() && item.overview.isBlank() && item.director.isBlank())
            assertNull(item.poster)
            val route = catalog.lines(item).first()
            assertEquals("a.example · 线路 1", route.name)
            assertEquals(listOf("第 1 集", "第 2 集"), route.episodes.map { it.title })
        }
    }

    @Test fun rejectsPosterBombsAndDownsamplesBeforeDecoding() {
        assertNull(VodPosters.sampleSize("image/png", Int.MAX_VALUE, 10))
        assertNull(VodPosters.sampleSize("image/jpeg", 8000, 8000))
        assertNull(VodPosters.sampleSize("text/html", 20, 20))
        assertEquals(1, VodPosters.sampleSize("image/webp", 300, 450))
        assertEquals(4, VodPosters.sampleSize("image/jpeg", 1000, 1500))
    }
}
