package local.mitvcast.tv

import com.google.gson.JsonSyntaxException
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test

class OfficialLiveTest {
    @Test fun catalogAllowsOnlyTheBundledCctvChannelPaths() {
        val valid = """{"id":"cctv5plus","title":"CCTV-5+ 体育赛事","group":"CCTV","url":"https://tv.cctv.com/live/cctv5plus/"}"""
        val invalid = listOf(valid.replace("https:", "http:"), valid.replace("tv.cctv.com", "tv.cctv.com.example"),
            valid.replace("cctv5plus", "unknown"), valid.replace("/cctv5plus/", "/cctv5/"),
            valid.replace("CCTV", "NBA"), valid.replace("tv.cctv.com", "login@tv.cctv.com"))
        assertTrue(OfficialLive.catalog(invalid.joinToString(",", "[", "]")).isEmpty())
        assertEquals(listOf(LivePage("cctv5plus", "CCTV-5+ 体育赛事", "https://tv.cctv.com/live/cctv5plus/")),
            OfficialLive.catalog("[$valid,$valid]"))
    }

    @Test fun onlyCurrentProgramsWithAnExplicitFreeFlagAreAvailable() {
        val reply = """[
            {"c":"cctv1","t":"综合","ints":100,"inte":200,"vip_flag":0,"burl":"https://other.example/"},
            {"c":"cctv2","t":"会员","ints":100,"inte":200,"vip_flag":1},
            {"c":"cctv3","t":"缺少标记","ints":100,"inte":200},
            {"c":"cctv4","t":"未知","ints":100,"inte":200,"vip_flag":null},
            {"c":"cctv5","t":"字符串","ints":100,"inte":200,"vip_flag":"0"},
            {"c":"cctv6","t":"错误类型","ints":100,"inte":200,"vip_flag":false},
            {"c":"cctv7","t":"结束","ints":50,"inte":100,"vip_flag":0},
            {"c":"cctv8","t":"未开播","ints":101,"inte":200,"vip_flag":0},
            {"c":"cctv10","t":"异常时长","ints":100,"inte":2000000,"vip_flag":0},
            {"c":"other","t":"未知频道","ints":100,"inte":200,"vip_flag":0},
            {"c":"cctvjilu","t":"https://invalid.example/","ints":100,"inte":200,"vip_flag":0},
            {"c":"cctvchild","t":"少儿","ints":99,"inte":101,"vip_flag":0}
        ]"""
        val result = OfficialLive.programs({ url ->
            assertTrue(url.startsWith("https://api.cntv.cn/epg/nowepg?c="))
            assertTrue("cctvchild" in url && "cctv5plus" in url && "cctvjilu" in url)
            reply
        }, 100_000)
        assertEquals(mapOf("cctv1" to LiveProgram("综合", 200_000), "cctvchild" to LiveProgram("少儿", 101_000)), result)
    }

    @Test fun ambiguousOrMalformedAccessInformationCannotEnableAChannel() {
        val row = """{"c":"cctv5","t":"体育","ints":100,"inte":200,"vip_flag":0}"""
        val paid = row.replace("flag\":0", "flag\":1")
        assertTrue(OfficialLive.programs({ "[$row,$paid]" }, 100_001).isEmpty())
        assertTrue(OfficialLive.programs({ "[$row]" }, 200_000).isEmpty())
        val duplicate = row.replace("flag\":0", "flag\":1,\"vip_flag\":0")
        assertThrows(JsonSyntaxException::class.java) { OfficialLive.programs({ "[$duplicate]" }, 100_001) }
        assertThrows(IllegalArgumentException::class.java) { OfficialLive.programs({ " ".repeat(1_048_577) }) }
    }

    @Test fun matchesGamesButNotReplaysOrOtherLeagues() {
        assertEquals("独行侠  vs  火箭", OfficialLive.matchup("2026/2027赛季美国职业篮球联赛-常规赛(独行侠-火箭)"))
        assertEquals("NBA 季后赛", OfficialLive.matchup("NBA 季后赛"))
        for (title in listOf("2026/2027赛季美国职业篮球联赛-常规赛(独行侠-火箭)", "美国男篮职业联赛决赛",
                "美职篮常规赛", "NBA季后赛", "nba 常规赛")) assertTrue(title, OfficialLive.isNBAGame(title))
        for (title in listOf("NBA集锦", "NBA前瞻", "NBA回放", "实况录像-美国职业篮球联赛", "美职篮赛后专访",
                "WNBA总决赛", "中国男子篮球职业联赛", "体坛快讯")) assertFalse(title, OfficialLive.isNBAGame(title))
    }

    @Test fun beijingSchedulesMergeSplitBroadcastsBeforeFilteringOutStartedGames() {
        val calls = mutableListOf<String>()
        val fetch: (String) -> String = { url ->
            calls += url.substringAfter("&d=")
            if (url.endsWith("20270102")) """{"data":{"cctv5":{"list":[
                {"title":"NBA 常规赛","startTime":1798852800,"endTime":1798862400},
                {"title":"NBA 回放","startTime":1798873380,"endTime":1798876410},
                {"title":"NBA 错误时间","startTime":1798873380,"endTime":1798873379}
            ]}}}""" else """{"data":{"cctv5":{"list":[
                {"title":"美职篮 凯尔特人-开拓者","startTime":1798949700,"endTime":1798954500},
                {"title":"体坛快讯","startTime":1798948800,"endTime":1798949700},
                {"title":"美职篮 凯尔特人-开拓者","startTime":1798945200,"endTime":1798948800}
            ]}}}"""
        }
        // 00:00 Beijing is still the previous date in UTC.
        val games = OfficialLive.previews(fetch, 1_798_819_200_000)
        assertEquals(listOf("20270102", "20270103"), calls)
        assertEquals(listOf(LivePreview("cctv5", "NBA 常规赛", 1_798_852_800_000),
            LivePreview("cctv5", "美职篮 凯尔特人-开拓者", 1_798_945_200_000)), games)
        assertTrue(OfficialLive.previews(fetch, 1_798_948_800_000).isEmpty())
    }

    @Test fun previewsShowOnlyTheNextFourGamesInOrder() {
        val rows = (6 downTo 1).joinToString(",") {
            """{"title":"NBA 比赛$it","startTime":${1798852800 + it},"endTime":1798862400}"""
        }
        val games = OfficialLive.previews({ """{"data":{"cctv5plus":{"list":[$rows]}}}""" }, 1_798_852_800_000)
        assertEquals(listOf("NBA 比赛1", "NBA 比赛2", "NBA 比赛3", "NBA 比赛4"), games.map { it.title })
    }
}
