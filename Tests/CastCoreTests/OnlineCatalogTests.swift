import Foundation
import Testing
@testable import CastCore

struct OnlineCatalogTests {
    private let source = URL(string: "https://media.example.com/lists/menu.m3u")!
    private let api = URL(string: "https://vod.example.com/api.php/provide/vod/")!

    @Test func channelsPreserveOrderAndConsumeMetadataOnce() throws {
        let playlist = """
        #EXTM3U
        #EXTINF:-1 tvg-logo="https://img.example.com/a,b.png" group-title="新闻, 资讯",新闻台, 高清
        ../live/one.m3u8
        #EXTINF:-1 tvg-name='电影台',
        #EXTGRP:影视
        #EXTVLCOPT:http-referrer=https://unused.example.com/
        /live/two.m3u8?lang=zh
        #EXTINF:-1 group-title="丢弃",无效
        file:///tmp/invalid.m3u8
        three.m3u8
        #EXTINF:-1 group-title=体育,新闻台, 高清
        https://cdn.example.com/four.m3u8
        """
        let bytes = Data(("\u{feff}" + playlist.replacingOccurrences(of: "\n", with: "\r\n")).utf8)
        let page = try OnlineCatalog.parse(bytes, source: source, kind: .live)
        #expect(page.items.map(\.title) == ["新闻台, 高清", "电影台", "three", "新闻台, 高清"])
        #expect(page.items.map(\.group) == ["新闻, 资讯", "影视", "", "体育"])
        #expect(page.items.compactMap { $0.url?.absoluteString } == [
            "https://media.example.com/live/one.m3u8", "https://media.example.com/live/two.m3u8?lang=zh",
            "https://media.example.com/lists/three.m3u8", "https://cdn.example.com/four.m3u8"
        ])
        #expect(Set(page.items.map(\.id)).count == 4)
        #expect(page.items.allSatisfy { $0.detailID == nil })
        #expect(page.sites.isEmpty && page.pages == 1)
    }

    @Test func onDemandPlaylistsAndDirectHLS() throws {
        let vod = Data("#EXTM3U\n#EXTINF:10,短片\nclip.mp4".utf8)
        let list = try OnlineCatalog.parse(vod, source: source, kind: .vod)
        #expect(list.items.first?.url?.absoluteString == "https://media.example.com/lists/clip.mp4")
        let url = URL(string: "https://cdn.example.com/show/master.m3u8?token=abc")!
        for body in ["#EXT-X-STREAM-INF:BANDWIDTH=1234567\nlow/main.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=3000000\nhigh/main.m3u8",
                     "#EXT-X-TARGETDURATION:6\n#EXTINF:6,\n1.ts\n#EXTINF:6,\n2.ts\n#EXT-X-ENDLIST"] {
            for kind in OnlineKind.allCases {
                let data = Data(("#EXTM3U\n" + body).utf8)
                let page = try OnlineCatalog.parse(data, source: url, kind: kind)
                #expect(page.items.count == 1)
                #expect(page.items.first?.url == url)
                #expect(page.items.first?.detailID == nil)
            }
        }
    }

    @Test func tvBoxOnlySelectsDirectTypeOneEndpoints() throws {
        let config = Data("""
        {"spider":"https://cdn.example.com/plugin.jar", "sites":[
          {"name":"插件","type":3,"api":"https://example.com/plugin"},
          {"name":"脚本","type":1,"api":"https://example.com/plugin.js?x=1"},
          {"name":"类型错误","type":true,"api":"https://example.com/test"},
          {"name":"爬虫","type":1,"api":"csp_Foo"},
          {"name":"本地","type":1,"api":"https://127.0.0.1/vod"},
          {"name":"电影","type":1,"api":"\(api.absoluteString)"},
          {"name":"重复","type":1,"api":"\(api.absoluteString)"},
          {"name":"纪录","type":"1","api":"https://documentary.example.com/catalog"}]}
        """.utf8)
        let page = try OnlineCatalog.parse(config, source: source, kind: .vod)
        #expect(page.sites.map(\.name) == ["电影", "纪录"])
        #expect(page.sites.first?.api == api)
        #expect(page.items.isEmpty)
        #expect(throws: OnlineError.self) { try OnlineCatalog.parse(config, source: source, kind: .live) }
    }

    @Test func listAndSearchKeepIdentifiersForDetail() throws {
        let raw = Data("""
        {"pagecount":"17","list":[{"vod_id":21,"vod_name":"电影","type_name":"动作"},
         {"vod_id":"ab-09","vod_name":"纪录片"},{"vod_id":21,"vod_name":"重复"},
         {"vod_id":true,"vod_name":"错误类型"},{"vod_id":"3&ids=4","vod_name":"错误标识"}]}
        """.utf8)
        let page = try OnlineCatalog.parse(raw, source: api, kind: .vod)
        #expect(page.pages == 17 && page.sites.isEmpty)
        #expect(page.items.map(\.title) == ["电影", "纪录片"])
        #expect(page.items.map(\.group) == ["动作", ""])
        #expect(page.items.compactMap(\.detailID) == ["21", "ab-09"])
        #expect(page.items.allSatisfy { $0.url == nil })

        let site = OnlineSite(id: "a", name: "电影", api: api)
        let search = try OnlineCatalog.query(site, search: "电影")
        let single = Data(#"{"list":[{"vod_id":21,"vod_name":"电影","vod_play_url":"正片$https://media.example.com/movie.mp4"}]}"#.utf8)
        let result = try OnlineCatalog.parse(single, source: search, kind: .vod)
        #expect(result.items.first?.detailID == "21")
        #expect(result.items.first?.url == nil)
    }

    @Test func detailPreservesSourceAndEpisodeOrder() throws {
        let json = Data("""
        {"list":[{"vod_id":42,"vod_name":"剧集","vod_play_from":"高清$$$备用$$$插件",
         "vod_play_url":"第一集$https://cdn.example.com/1.m3u8#第二集$/video/2.mp4$$$第1集$https://alt.example.com/1.mp4$$$播放$javascript:noop()"}]}
        """.utf8)
        let site = OnlineSite(id: "a", name: "电影", api: api)
        let detail = try OnlineCatalog.query(site, detailID: "42")
        let page = try OnlineCatalog.parse(json, source: detail, kind: .vod)
        #expect(page.items.map(\.group) == ["高清", "高清", "备用"])
        #expect(page.items.map(\.title) == ["第一集", "第二集", "第1集"])
        #expect(page.items.compactMap { $0.url?.absoluteString } == [
            "https://cdn.example.com/1.m3u8", "https://vod.example.com/video/2.mp4", "https://alt.example.com/1.mp4"
        ])
        #expect(page.items.allSatisfy { $0.detailID == nil })
        #expect(try OnlineCatalog.parse(json, source: api, kind: .vod) == page)
        let wrong = try OnlineCatalog.query(site, detailID: "43")
        #expect(throws: OnlineError.self) { try OnlineCatalog.parse(json, source: wrong, kind: .vod) }
    }

    @Test func queriesReplacePreviousOperationsAndEscapeUserInput() throws {
        let url = try #require(URL(string: api.absoluteString + "?key=a%2Bb&ac=detail&ids=old&PG=7&wd=before"))
        let site = OnlineSite(id: "a", name: "测试", api: url)
        let list = try OnlineCatalog.query(site)
        #expect(list.query == "key=a%2Bb&ac=list&pg=1")
        let search = try OnlineCatalog.query(site, page: 3, search: " 电影 + &ids=4#  ")
        let fields = try #require(URLComponents(url: search, resolvingAgainstBaseURL: false)?.queryItems)
        #expect(fields.map(\.name) == ["key", "ac", "pg", "wd"])
        #expect(fields.compactMap(\.value) == ["a+b", "list", "3", "电影 + &ids=4#"])
        #expect(search.query?.contains("+") == false)
        let detail = try OnlineCatalog.query(site, search: "ignored", detailID: "123")
        #expect(detail.query == "key=a%2Bb&ac=detail&ids=123")
        #expect(throws: OnlineError.self) { try OnlineCatalog.query(site, page: 0) }
        #expect(throws: OnlineError.self) { try OnlineCatalog.query(site, detailID: "1,2") }
    }

    @Test func malformedUnsupportedAndOversizedSources() throws {
        for input in ["", "<html>Not a playlist</html>", "{bad-json}", #"{"sites":[{"type":3,"api":"csp_A"}]}"#,
                      #"{"list":[]}"#, "#EXTM3U\njavascript:alert(1)", "#EXTM3U\nfile:///tmp/clip.mp4"] {
            #expect(throws: OnlineError.self) {
                try OnlineCatalog.parse(Data(input.utf8), source: source, kind: .vod)
            }
        }
        let large = Data(repeating: 65, count: 4 * 1024 * 1024 + 1)
        #expect(throws: OnlineError.tooLarge) { try OnlineCatalog.parse(large, source: source, kind: .live) }
        let channels = "#EXTM3U\n" + String(repeating: "clip.m3u8\n", count: 10_001)
        #expect(throws: OnlineError.tooLarge) { try OnlineCatalog.parse(Data(channels.utf8), source: source, kind: .live) }
        let sites = (0..<129).map { #"{"type":1,"api":"https://vod.example.com/site/\#($0)"}"# }
        let config = Data(("{\"sites\":[" + sites.joined(separator: ",") + "]}").utf8)
        #expect(throws: OnlineError.tooLarge) { try OnlineCatalog.parse(config, source: source, kind: .vod) }
    }
}
