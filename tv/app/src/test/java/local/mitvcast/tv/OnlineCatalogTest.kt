package local.mitvcast.tv

import okhttp3.HttpUrl.Companion.toHttpUrl
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.IOException
import java.net.SocketTimeoutException
import java.util.concurrent.CancellationException

class OnlineCatalogTest {
    private val root = "https://example.org/tv/index.json?key=secret"

    @Test fun directMediaKeepsSignedQueryAndDoesNotReadBinaryData() {
        val catalog = OnlineCatalog { throw AssertionError("unexpected fetch") }
        for (path in listOf("https://video.example/a.MP4?x=%2B&y=1", "https://video.example/live.M3U8?t=2")) {
            val entry = catalog.load(path, true).single()
            assertFalse(entry.detail)
            assertEquals(path, entry.url)
            assertEquals(listOf(entry), catalog.episodes(entry))
        }
    }

    @Test fun extendedM3uResolvesRelativeAndProtocolRelativeSources() {
        val catalog = OnlineCatalog {
            "\uFEFF" + """
                #EXTM3U
                #EXTINF:-1 group-title="新闻,外语" tvg-name="频道一",早间,新闻
                #EXTVLCOPT:http-referrer=https://other.example/
                ../morning.m3u8?token=a%2Bb
                #EXTINF:0 tvg-name='备用频道',
                #EXTGRP:国际
                //cdn.example/stream?x=1
                #EXTINF:1,重复
                ../morning.m3u8?token=a%2Bb
                #EXTINF:1,忽略
                javascript:alert(1)
                #EXTINF:1,忽略
                file:///local/secret.mp4
            """.trimIndent()
        }
        assertEquals(listOf(
            OnlineEntry("早间,新闻", "https://example.org/morning.m3u8?token=a%2Bb", "新闻,外语"),
            OnlineEntry("备用频道", "https://cdn.example/stream?x=1", "国际")
        ), catalog.load(root, true))
    }

    @Test fun liveTextPreservesCategoryWithoutTreatingNamesAsPaths() {
        val result = OnlineCatalog {
            "本地频道,#genre#\n一台,https://cdn.example/live/a.m3u8\n二台,../live?id=2\n未知,plugin://csp/a.mp4"
        }.load(root, true)
        assertEquals(listOf(
            OnlineEntry("一台", "https://cdn.example/live/a.m3u8", "本地频道"),
            OnlineEntry("二台", "https://example.org/live?id=2", "本地频道")
        ), result)
    }

    @Test fun hlsManifestDoesNotBecomeAListOfFragments() {
        val catalog = OnlineCatalog { "#EXTM3U\n#EXT-X-TARGETDURATION:4\n#EXTINF:4,\npart0.ts\n#EXTINF:4,\npart1.ts" }
        val item = catalog.load(root, true).single()
        assertEquals(root, item.url)
        assertTrue(item.hls)
    }

    @Test fun typeOneSitesAndOnDemandDetailPreserveOpaqueParameters() {
        val calls = mutableListOf<String>()
        val catalog = OnlineCatalog { address ->
            calls += address
            when (calls.size) {
                1 -> """{"sites":[{"type":"1","name":"影院","api":"../catalog/api.php?token=a%2Bb&ac=other&ids=bad"}]}"""
                2 -> """{"list":[{"vod_name":"海岸","vod_id":"A&B=9"},{"vod_id":17,"vod_name":"春天"}]}"""
                3 -> """{"list":[{"vod_id":"other","vod_play_url":"wrong.mp4"},
                    {"vod_id":"A&B=9","vod_name":"海岸","vod_play_from":"主线${'$'}${'$'}${'$'}备用",
                    "vod_play_url":"第一集${'$'}clips/1.mp4#第二集$/hls/2.m3u8${'$'}${'$'}${'$'}第一集$//cdn.example/1.mkv"}]}"""
                else -> throw AssertionError("unexpected fetch")
            }
        }
        val entries = catalog.load(root, false)
        assertEquals(2, calls.size)
        assertEquals("https://example.org/catalog/api.php?token=a%2Bb&ac=list", calls[1])
        assertEquals(listOf("海岸", "春天"), entries.map { it.title })
        assertTrue(entries.all { it.detail && it.group == "影院" })
        val url = entries.first().url.toHttpUrl()
        assertEquals(listOf("detail"), url.queryParameterValues("ac"))
        assertEquals(listOf("A&B=9"), url.queryParameterValues("ids"))
        assertEquals("a+b", url.queryParameter("token"))
        assertEquals("17", entries.last().url.toHttpUrl().queryParameter("ids"))
        assertEquals(listOf(
            OnlineEntry("第一集", "https://example.org/catalog/clips/1.mp4", "主线"),
            OnlineEntry("第二集", "https://example.org/hls/2.m3u8", "主线"),
            OnlineEntry("第一集", "https://cdn.example/1.mkv", "备用")
        ), catalog.episodes(entries.first()))
        assertEquals(entries.first().url, calls.last())
        assertEquals(3, calls.size)
    }

    @Test fun directJsonListHandlesOneMovieAndInlineEpisodes() {
        val rows = OnlineCatalog {
            """{"list":[{"vod_name":"春天","vod_play_url":"正片${'$'}https://cdn.example/a.mp4?signature=x${'$'}y"},
                {"vod_name":"海岸","vod_play_url":"上集$1.mp4#下集$2.mp4"},
                {"vod_name":"危险","vod_play_url":"javascript:eval()#https://cdn.example/page.html"}]}"""
        }.load(root, false)
        assertEquals(listOf("春天", "海岸 · 上集", "海岸 · 下集"), rows.map { it.title })
        assertEquals("https://cdn.example/a.mp4?signature=x\$y", rows.first().url)
    }

    @Test fun detailDropsListAndSearchParametersWhilePreservingOpaqueValues() {
        val endpoint = "https://example.org/api?key=%2B%26&ac=list&pg=2&WD=film&pg=4&ids=old&sort=1"
        val entry = OnlineCatalog { """{"list":[{"vod_name":"海岸","vod_id":17}]}""" }.load(endpoint, false).single()
        assertEquals("https://example.org/api?key=%2B%26&sort=1&ac=detail&ids=17", entry.url)
    }

    @Test fun emptyMalformedAndOfflineCataloguesHaveDifferentSafeMessages() {
        fun failure(fetch: (String) -> String): String {
            val problem = assertThrows(OnlineCatalog.Invalid::class.java) { OnlineCatalog(fetch).load(root, false) }
            assertEquals(null, problem.cause)
            assertFalse(problem.description.contains("secret"))
            return problem.description
        }
        assertEquals("没有可直接播放的内容", failure { """{"list":[]}""" })
        assertEquals("订阅格式不正确", failure { "{secret" })
        assertEquals("订阅格式不正确", failure { """{"list":"secret"}""" })
        assertEquals("订阅格式不正确", failure { "<html>secret</html>" })
        val offline = failure { throw IOException(it) }
        assertTrue(offline.contains("无法连接") && offline.contains("电脑选片投屏"))
        val timeout = failure {
            if (it == root) """{"sites":[{"type":1,"api":"api"}]}""" else throw SocketTimeoutException(root)
        }
        assertTrue(timeout.contains("超时") && timeout.contains("电脑选片投屏"))
    }

    @Test fun liveConfigDoesNotVisitVodSitesOrTreatNestedConfigsAsRoots() {
        val calls = mutableListOf<String>()
        val entries = OnlineCatalog { url ->
            calls += url
            when (url) {
                root -> """{"sites":[{"type":1,"api":"vod"}],"lives":[
                    {"name":"直播","url":"channels.m3u"},{"name":"二台","url":"two.m3u8"},
                    {"url":"nested.json"},{"url":"channels.m3u"}]}"""
                "https://example.org/tv/channels.m3u" -> "#EXTM3U\n#EXTINF:-1,一台\none.m3u8"
                "https://example.org/tv/nested.json" -> """{"lives":[{"url":"$root"},{"url":"extra.m3u"}]}"""
                else -> throw AssertionError("unexpected request")
            }
        }.load(root, true)
        assertEquals(3, calls.size)
        assertEquals(listOf("一台", "二台"), entries.map { it.title })
        assertEquals("直播", entries.first().group)
    }

    @Test fun skipsExecutableSitesAndKeepsHealthySourceAfterFailures() {
        val calls = mutableListOf<String>()
        val result = OnlineCatalog { url ->
            calls += url
            when (url) {
                root -> """{"spider":"spider.jar","sites":[
                    {"type":3,"api":"script.js"},{"type":1,"api":"csp_Stub"},
                    {"type":1,"api":"file:///data/source.json"},{"type":1,"api":"loader.jar"},
                    {"type":1,"api":"$root"},{"type":1,"api":"down"},{"type":1,"api":"broken"},
                    {"type":1,"api":"ok","ext":"never.js"}]}"""
                "https://example.org/tv/down?ac=list" -> throw IOException(url)
                "https://example.org/tv/broken?ac=list" -> "{"
                "https://example.org/tv/ok?ac=list" -> """{"list":[{"vod_name":"测试","vod_play_url":"ok.mp4"}]}"""
                else -> throw AssertionError("unexpected request")
            }
        }.load(root, false)
        assertEquals("测试", result.single().title)
        assertEquals(4, calls.size)
    }

    @Test fun neverFollowsDetailRecursivelyOrLeaksUrls() {
        val calls = mutableListOf<String>()
        val catalog = OnlineCatalog { url ->
            calls += url
            """{"list":[{"vod_id":77,"vod_name":"海岸"}],"sites":[{"type":1,"api":"$root"}]}"""
        }
        val entry = catalog.load(root, false).single()
        assertThrows(IllegalArgumentException::class.java) { catalog.episodes(entry) }
        assertEquals(2, calls.size)
        val failure = assertThrows(IllegalArgumentException::class.java) {
            OnlineCatalog { throw IOException("cannot read $root") }.load(root, false)
        }
        assertFalse(failure.message.orEmpty().contains("secret"))
        assertEquals(null, failure.cause)
    }

    @Test fun boundsChildSitesAndProgrammes() {
        var requests = 0
        val entries = OnlineCatalog { url ->
            requests++
            if (url == root) (1..50).joinToString(",", """{"sites":[""", "]}") { """{"type":1,"api":"site$it"}""" }
            else """{"list":[{"vod_id":1}]}"""
        }.load(root, false)
        assertEquals(5, requests)
        assertEquals(4, entries.size)
        assertEquals(500, OnlineCatalog {
            (1..1000).joinToString("\n", "#EXTM3U\n") { "#EXTINF:0,台$it\n$it.m3u8" }
        }.load(root, true).size)
    }

    @Test fun rejectsOverlargeDeepOrInvalidSourcesAndNonHttpInputs() {
        for (text in listOf("x".repeat(1_048_577), "[".repeat(64) + "]".repeat(64),
            "{\"list\":[],\"list\":[]}", """{"list":[]} {"list":[]}""", "not a playlist")) {
            assertThrows(IllegalArgumentException::class.java) { OnlineCatalog { text }.load(root, false) }
        }
        for (address in listOf("file:///tmp/video.mp4", "jar://video", "data:text/plain,abc",
            "http:example.org/a.mp4", "https://login:secret@video.example/a.mp4", "https://example.org/script.js", "https://example.org/" + "a".repeat(4100))) {
            assertThrows(IllegalArgumentException::class.java) {
                OnlineCatalog { throw AssertionError("unexpected fetch") }.load(address, false)
            }
        }
    }

    @Test fun cancellationIsNotMistakenForOfflineSite() {
        assertThrows(CancellationException::class.java) {
            OnlineCatalog { if (it == root) """{"sites":[{"type":1,"api":"api"}]}""" else throw CancellationException() }
                .load(root, false)
        }
    }
}
