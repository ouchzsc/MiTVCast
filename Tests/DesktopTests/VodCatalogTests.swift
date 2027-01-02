import CastCore
import Foundation
import Testing
@testable import MiTVCast

struct VodCatalogTests {
    private let a = OnlineSource(id: UUID(), name: "甲",
        url: URL(string: "https://a.example/api.php/provide/vod/?key=a%2Bb&t=18&area=old&year=1999&ac=list&pg=1")!)
    private let b = OnlineSource(id: UUID(), name: "乙", url: URL(string: "https://b.example/api.php/provide/vod/")!)

    @Test func cinemaRecognizesDirectAPIsAndKeepsExistingBookmarkDigests() {
        #expect(a.supportsCinema && b.supportsCinema)
        #expect(b.cinemaDigest == "f18deb14a74d38badf9a8856be28fc75f9ad19388a8909cec0c59c7f31922da4")
        #expect(OnlineSource(id: b.id, name: "新名称", url: b.url).cinemaDigest == b.cinemaDigest)
        for url in ["https://cinema.example/test.mp4", "https://cinema.example/list.m3u",
                    "mitvcast-playlist://vod/test", "https://cinema.example/box.json",
                    "https://cinema.example/api.php/provide/vod/?ac=list&%70assword=secret",
                    "http://cinema.example/api.php/provide/vod/", "https://10.0.0.1/api.php/provide/vod/"] {
            let other = OnlineSource(id: b.id, name: "测试", url: URL(string: url)!)
            #expect(!other.supportsCinema)
            #expect(other.cinemaDigest == nil)
        }
    }

    private static func params(_ url: URL) -> [String: String] {
        var result = [String: String]()
        for item in URLComponents(url: url, resolvingAgainstBaseURL: false)?.queryItems ?? [] {
            result[item.name] = item.value
        }
        return result
    }

    @Test func perProviderLeavesYearAndPagination() async throws {
        let catalog = VodCatalog(sources: [a, b], currentYear: 2026) { url in
            let p = Self.params(url)
            let first = url.host == "a.example"
            if first { #expect(url.query?.hasPrefix("key=a%2Bb&") == true) }
            let leaf = first ? 9 : 24
            if p["ac"] == "list" {
                #expect(p["t"] == nil && p["area"] == nil && p["year"] == nil)
                return Data("""
                    {"class":[{"type_id":1,"type_name":"电影片","type_pid":0},
                    {"type_id":"\(leaf)","type_name":"科幻片","type_pid":1},
                    {"type_id":40,"type_name":"记录片","type_pid":1}]}
                    """.utf8)
            }
            #expect(p["ac"] == "detail")
            #expect(p["t"] == String(leaf))
            #expect(p["area"] == "大陆")
            let year = try #require(p["year"])
            let pg = try #require(p["pg"])
            let name = pg == "1" ? "新世界" : "下一站"
            let count = first && year == "2026" ? 2 : 1
            #expect(pg == "1" || first && year == "2026")
            return Data("""
                {"pagecount":"\(count)","list":[{"vod_id":"\(year)-\(pg)","type_id":\(leaf),
                  "vod_year":"\(year)","vod_area":"\(first ? "中国大陆" : "大陆")","vod_name":"\(name)"}]}
                """.utf8)
        }
        #expect(await catalog.genres(.movie) == ["科幻片"])
        #expect(await catalog.genres(.documentary) == ["纪录片"])
        let query = VodQuery(section: .movie, area: "中国大陆")
        let top = try await catalog.page(query, reset: true)
        #expect(top.hasMore && top.failed == 0)
        #expect(top.items.count == 1 && top.items.first?.variants.count == 2)
        _ = try await catalog.page(query, reset: false)
        let older = try await catalog.page(query, reset: false)
        #expect(older.items.map(\.year) == [2026, 2026, 2025])
        let singleYear = try await catalog.page(VodQuery(section: .movie, genre: "科幻片", year: 2014,
                                                        area: "中国大陆"), reset: true)
        #expect(singleYear.items.map(\.year) == [2014])
        #expect(!singleYear.hasMore)
    }

    @Test func filtersInvalidMetadataAndPreservesVersions() throws {
        let data = Data("""
            {"list":[
            {"vod_id":1,"vod_name":"山河粤语","type_name":"香港剧","vod_douban_id":234,
             "vod_pic":"http://image.example/a.jpg","vod_content":"暂无简介","vod_blurb":"<p>故事简介</p>",
             "vod_score":"10.0","vod_douban_score":"0.0"},
            {"vod_id":"2","vod_name":"山河国语","type_name":"香港剧","vod_douban_id":234,"vod_douban_score":"8.3"},
            {"vod_id":"3","vod_name":"山河国语","type_name":"香港剧","vod_douban_id":290},
            {"vod_id":"4","vod_name":"山河 第二季","type_name":"香港剧","vod_douban_id":234},
            {"vod_id":true,"vod_name":"不合法","type_name":"香港剧"},
            {"vod_id":"3&year=4","vod_name":"不合法","type_name":"香港剧"}]}
            """.utf8)
        let parsed = try VodPage.parse(data, source: a).titles
        #expect(parsed.count == 4)
        #expect(parsed.first?.overview == "故事简介")
        #expect(parsed.first?.poster == nil && parsed.first?.rating == nil)
        #expect(parsed[1].rating == 8.3)
        #expect(VodTitle.merged(parsed, newest: false).count == 4)
    }

    @Test func searchAndResolveRestrictResultsToTheRequestedWork() async throws {
        let catalog = VodCatalog(sources: [a, b]) { url in
            let p = Self.params(url)
            #expect(p["t"] == nil && p["year"] == nil && p["area"] == nil)
            if let id = p["ids"] {
                #expect(id == "1" && p["wd"] == nil)
            } else {
                #expect(p["wd"] == "朋友2")
            }
            return Data("""
                {"list":[
                    {"vod_id":"2","vod_name":"别的剧2","type_name":"国产剧"},
                    {"vod_id":1,"vod_name":"朋友2","type_name":"国产剧","vod_year":"2026","vod_douban_id":"99"}
                ]}
                """.utf8)
        }
        let results = try await catalog.page(VodQuery(search: "朋友2", newest: true), reset: true)
        #expect(results.items.map(\.title) == ["朋友2"])
        let found = try #require(results.items.first)
        #expect(found.variants.map(\.sourceID) == [a.id, b.id])
        let restored = try await catalog.resolve(Array(found.variants.prefix(1)))
        #expect(restored.title == "朋友2" && restored.variants.count == 1)
        let full = await catalog.alternatives(for: restored)
        #expect(full.variants == found.variants)
    }

    @Test func strongMatchesKeepSequelsLanguagesAndConflictingIDsSeparate() {
        func work(_ id: String, _ name: String, db: Int?, language: String = "") -> VodTitle {
            VodTitle(id: id, title: name, year: 2020, section: .movie,
                     variants: [VodVariant(sourceID: a.id, detailID: id)], doubanID: db, language: language)
        }
        let merged = VodTitle.merged([
            work("a", "影片（2020）", db: 123, language: "国语"),
            work("b", "影片", db: 123, language: "粤语"),
            work("c", "影片", db: 123, language: "国语"),
            work("d", "影片2", db: 123),
            work("e", "影片", db: 456),
            work("f", "另 一 部", db: nil),
            work("g", "另一部2020", db: nil)
        ], newest: false)
        #expect(merged.count == 5)
        #expect(merged.first { $0.id == "a" }?.variants.map(\.detailID) == ["a", "c"])
        #expect(merged.first { $0.id == "f" }?.variants.map(\.detailID) == ["f", "g"])
    }

    @Test func unaffectedSourceSurvivesProviderFailureAndLatestIncludesUndated() async throws {
        let catalog = VodCatalog(sources: [a, b]) { url in
            if url.host == "a.example" { throw OnlineError.network }
            if Self.params(url)["ac"] == "list" {
                return Data(#"{"class":[{"type_id":1,"type_name":"国产剧"}]}"#.utf8)
            }
            #expect(Self.params(url)["year"] == nil)
            return Data("""
                {"list":[{"vod_id":1,"vod_name":"甲","vod_time":"2026-01-02","vod_year":2026},
                         {"vod_id":2,"vod_name":"乙","vod_time":"2026-02-02"}]}
                """.utf8)
        }
        let shelf = try await catalog.home(.series)
        #expect(shelf.failed == 1)
        #expect(shelf.items.map(\.title) == ["乙", "甲"])
        let page = try await catalog.page(VodQuery(section: .series, newest: true), reset: true)
        #expect(page.items.map(\.title) == ["乙", "甲"])
        #expect(page.failed == 1 && !page.hasMore)
    }
}
