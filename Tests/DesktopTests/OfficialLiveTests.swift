import CastCore
import Foundation
import Testing
@testable import MiTVCast

struct OfficialLiveTests {
    @Test func bundledChannelsUseExactCctvPaths() throws {
        let valid = #"{"id":"cctv5plus","title":"CCTV-5+ 体育赛事","group":"CCTV","url":"https://tv.cctv.com/live/cctv5plus/"}"#
        let invalid = [("https:", "http:"), ("tv.cctv.com", "tv.cctv.com.example"), ("cctv5plus", "unknown"),
                       ("/cctv5plus/", "/cctv5/"), ("CCTV", "NBA"), ("tv.cctv.com", "login@tv.cctv.com")]
            .map { valid.replacingOccurrences(of: $0.0, with: $0.1) }.joined(separator: ",")
        #expect(try OfficialLive.catalog(Data("[\(invalid)]".utf8)).isEmpty)
        let result = try OfficialLive.catalog(Data("[\(valid),\(valid)]".utf8))
        #expect(result == [LiveChannel(id: "cctv5plus", title: "CCTV-5+ 体育赛事",
                                       url: URL(string: "https://tv.cctv.com/live/cctv5plus/")!)])
        #expect(OfficialLive.channels.count == 18)
        #expect(OfficialLive.channels.filter { $0.id == "cctv5plus" } == result)
    }

    @Test func onlyCurrentProgramsWithAnExplicitFreeFlagAreAvailable() async throws {
        let result = try await OfficialLive.programs(now: Date(timeIntervalSince1970: 100)) { url in
            #expect(url.absoluteString.hasPrefix("https://api.cntv.cn/epg/nowepg?c="))
            #expect(url.absoluteString.contains("cctvchild"))
            #expect(url.absoluteString.contains("cctv5plus"))
            #expect(url.absoluteString.contains("cctvjilu"))
            return Data("""
                [
                 {"c":"cctv1","t":"综合","ints":100,"inte":200,"vip_flag":0,"burl":"https://other.example/"},
                 {"c":"cctv2","t":"会员","ints":100,"inte":200,"vip_flag":1},
                 {"c":"cctv3","t":"缺少标记","ints":100,"inte":200},
                 {"c":"cctv4","t":"未知","ints":100,"inte":200,"vip_flag":null},
                 {"c":"cctv5","t":"字符串","ints":100,"inte":200,"vip_flag":"0"},
                 {"c":"cctv6","t":"错误类型","ints":100,"inte":200,"vip_flag":false},
                 {"c":"cctv7","t":"结束","ints":50,"inte":100,"vip_flag":0},
                 {"c":"cctv8","t":"未开播","ints":101,"inte":200,"vip_flag":0},
                 {"c":"cctv10","t":"异常时长","ints":100,"inte":2000000,"vip_flag":0},
                 {"c":"cctv11","t":"小数","ints":100,"inte":200,"vip_flag":0.0},
                 {"c":"cctv12","t":"\(String(repeating: "字", count: 121))","ints":100,"inte":200,"vip_flag":0},
                 {"c":"other","t":"未知频道","ints":100,"inte":200,"vip_flag":0},
                 {"c":"cctvjilu","t":"https://invalid.example/","ints":100,"inte":200,"vip_flag":0},
                 {"c":"cctvchild","t":"少儿","ints":99,"inte":101,"vip_flag":0}
                ]
                """.utf8)
        }
        #expect(result == ["cctv1": LiveProgram(title: "综合", end: Date(timeIntervalSince1970: 200)),
                           "cctvchild": LiveProgram(title: "少儿", end: Date(timeIntervalSince1970: 101))])
    }

    @Test func ambiguousOrMalformedAccessInformationCannotEnableAChannel() async throws {
        let now = Date(timeIntervalSince1970: 100.001)
        let row = #"{"c":"cctv5","t":"体育","ints":100,"inte":200,"vip_flag":0}"#
        let paid = row.replacingOccurrences(of: #"flag":0"#, with: #"flag":1"#)
        for reply in ["[\(row),\(paid)]", "[\(paid),\(row)]", "[\(row),\(row),\(row)]"] {
            let programs = try await OfficialLive.programs(now: now) { _ in Data(reply.utf8) }
            #expect(programs.isEmpty)
        }
        let ended = try await OfficialLive.programs(now: Date(timeIntervalSince1970: 200)) { _ in Data("[\(row)]".utf8) }
        #expect(ended.isEmpty)
        for key in ["vip_flag", #"vip_\u0066lag"#] {
            let duplicate = row.replacingOccurrences(of: #"flag":0"#, with: "flag\":1,\"\(key)\":0")
            await #expect(throws: OnlineError.unsupported) {
                try await OfficialLive.programs(now: now) { _ in Data("[\(duplicate)]".utf8) }
            }
        }
        await #expect(throws: OnlineError.tooLarge) {
            try await OfficialLive.programs(now: now) { _ in Data(repeating: 32, count: 1_048_577) }
        }
    }

    @Test func matchesGamesButNotReplaysOrOtherLeagues() {
        #expect(OfficialLive.matchup("2026/2027赛季美国职业篮球联赛-常规赛(独行侠-火箭)") == "独行侠  vs  火箭")
        #expect(OfficialLive.matchup("NBA 季后赛") == "NBA 季后赛")
        for title in ["2026/2027赛季美国职业篮球联赛-常规赛(独行侠-火箭)", "美国男篮职业联赛决赛",
                      "美国男子职业篮球联赛", "美职篮常规赛", "NBA季后赛", "nba 常规赛"] {
            #expect(OfficialLive.isNBAGame(title))
        }
        for title in ["NBA集锦", "NBA前瞻", "NBA回放", "实况录像-美国职业篮球联赛", "美职篮赛后专访",
                      "NBA精选", "WNBA总决赛", "中国男子篮球职业联赛", "体坛快讯"] {
            #expect(!OfficialLive.isNBAGame(title))
        }
    }

    @Test func beijingSchedulesMergeSplitBroadcastsBeforeFilteringOutStartedGames() async throws {
        let fetch: OfficialLive.Loader = { url in
            let prefix = "https://api.cntv.cn/epg/getEpgInfoByChannelNew?c=cctv5,cctv5plus,cctv16&serviceId=tvcctv&d="
            #expect(url.absoluteString.hasPrefix(prefix))
            if url.absoluteString == prefix + "20270102" {
                return Data("""
                    {"data":{"cctv5":{"list":[
                        {"title":"NBA 常规赛","startTime":1798852800,"endTime":1798862400},
                        {"title":"NBA 回放","startTime":1798873380,"endTime":1798876410},
                        {"title":"NBA 错误时间","startTime":1798873380,"endTime":1798873379}
                    ]}}}
                    """.utf8)
            }
            return Data("""
                {"data":{"cctv5":{"lvUrl":"https://other.example/","list":[
                    {"title":"美职篮 凯尔特人-开拓者","startTime":1798949700,"endTime":1798954500},
                    {"title":"体坛快讯","startTime":1798948800,"endTime":1798949700},
                    {"title":"美职篮 凯尔特人-开拓者","startTime":1798945200,"endTime":1798948800}
                ]}}}
                """.utf8)
        }
        // Beijing midnight still falls on the previous day in UTC.
        let games = try await OfficialLive.previews(now: Date(timeIntervalSince1970: 1_798_819_200), fetch: fetch)
        let channel = try #require(OfficialLive.channels.first { $0.id == "cctv5" })
        #expect(games == [LivePreview(channel: channel, title: "NBA 常规赛", start: Date(timeIntervalSince1970: 1_798_852_800)),
                          LivePreview(channel: channel, title: "美职篮 凯尔特人-开拓者", start: Date(timeIntervalSince1970: 1_798_945_200))])
        let duringNews = try await OfficialLive.previews(now: Date(timeIntervalSince1970: 1_798_948_800), fetch: fetch)
        #expect(duringNews.isEmpty)
    }

    @Test func previewsShowOnlyTheNextFourGamesInOrder() async throws {
        let rows = (1...6).reversed().map {
            #"{"title":"NBA 比赛\#($0)","startTime":\#(1798852800 + $0),"endTime":1798862400}"#
        }.joined(separator: ",")
        let games = try await OfficialLive.previews(now: Date(timeIntervalSince1970: 1_798_852_800)) { _ in
            Data(#"{"data":{"cctv5plus":{"list":[\#(rows)]}}}"#.utf8)
        }
        #expect(games.map(\.title) == ["NBA 比赛1", "NBA 比赛2", "NBA 比赛3", "NBA 比赛4"])
    }
}
