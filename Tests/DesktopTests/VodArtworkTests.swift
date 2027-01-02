import Foundation
import Testing
@testable import MiTVCast

struct VodArtworkTests {
    @Test func exactMatchRequiresTypeYearAndUnambiguousTitle() throws {
        let query = try #require(VodTMDB.Query(title: "星海（2025）", year: 2025, movie: true))
        #expect(query.title == "星海")
        #expect(VodTMDB.Query(title: "星海", year: nil, movie: true) == nil)
        #expect(VodTMDB.Query(title: "https://example.org/secret", year: 2025, movie: false) == nil)
        #expect(VodTMDB.Query(title: "片名?token=secret", year: 2025, movie: false) == nil)
        let movie = #"{"id":1,"title":"星 海","release_date":"2025-01-01"}"#
        let show = #"{"id":2,"name":"星海","first_air_date":"2025-02-01"}"#
        let old = #"{"id":3,"title":"星海","release_date":"1998-03-01"}"#
        let other = #"{"id":4,"title":"星海2","release_date":"2025-04-01"}"#
        let data = Data(#"{"results":[\#(show),\#(old),\#(other),\#(movie)]}"#.utf8)
        #expect(try VodTMDB.match(query, data: data)?.id == 1)
        let tv = try #require(VodTMDB.Query(title: "星海", year: 2025, movie: false))
        #expect(try VodTMDB.match(tv, data: data)?.id == 2)
        let ambiguous = Data(#"{"results":[\#(movie),\#(movie)]}"#.utf8)
        #expect(try VodTMDB.match(query, data: ambiguous) == nil)
    }

    @Test func selectsTextlessBackdropLocalizedLogoAndRatedScore() throws {
        let query = try #require(VodTMDB.Query(title: "小镇", year: 2025, movie: false))
        let data = Data("""
        {"results":[{"id":10,"name":"小镇","first_air_date":"2025-04-01","overview":"剧情简介",
        "poster_path":"/poster.jpg","backdrop_path":"/fallback.jpg","vote_average":8.3,"vote_count":22}]}
        """.utf8)
        let images = Data("""
        {"backdrops":[{"width":1920,"height":1080,"iso_639_1":"zh","file_path":"/withText.jpg"},
        {"width":1920,"height":1080,"iso_639_1":null,"file_path":"/clear.jpg"}],
        "logos":[{"width":512,"height":200,"iso_639_1":"en","file_path":"/english.png"},
        {"width":512,"height":200,"iso_639_1":"zh","file_path":"/chinese.png"}]}
        """.utf8)
        let hit = try #require(try VodTMDB.match(query, data: data))
        let item = VodTMDB.enrich(hit, images: images)
        #expect(item.poster?.absoluteString == "https://image.tmdb.org/t/p/w500/poster.jpg")
        #expect(item.backdrop?.absoluteString == "https://image.tmdb.org/t/p/original/clear.jpg")
        #expect(item.logo?.lastPathComponent == "chinese.png")
        #expect(item.rating == 8.3 && item.overview == "剧情简介")
        #expect(VodTMDB.enrich(hit, images: nil).backdrop?.lastPathComponent == "fallback.jpg")
    }

    @Test func rejectsForeignImagePathsAndUnratedScores() throws {
        let query = try #require(VodTMDB.Query(title: "小镇", year: 2025, movie: true))
        let data = Data("""
        {"results":[{"id":10,"title":"小镇","release_date":"2025-04-01",
        "poster_path":"https://foreign.example/p.jpg","backdrop_path":"/../secret.jpg","vote_average":9,"vote_count":0}]}
        """.utf8)
        let hit = try #require(try VodTMDB.match(query, data: data))
        let item = VodTMDB.enrich(hit, images: nil)
        #expect(item.poster == nil && item.backdrop == nil && item.rating == nil)
    }

    @Test func keyAndBearerAreSentOnlyToTMDB() throws {
        let token = "example.testing.token"
        let request = try VodTMDB.request("search/movie", token, [.init(name: "query", value: "A+B")])
        #expect(request.url?.absoluteString == "https://api.themoviedb.org/3/search/movie?query=A%2BB")
        #expect(request.value(forHTTPHeaderField: "Authorization") == "Bearer " + token)
        let key = String(repeating: "d", count: 32)
        let validation = try VodTMDB.request("authentication", key, [])
        #expect(validation.url?.query == "api_key=" + key)
        #expect(validation.value(forHTTPHeaderField: "Authorization") == nil)
        #expect(throws: VodArtworkError.self) { try VodTMDB.request("authentication", token + "\nother", []) }
    }

    private actor Loader {
        var count = 0
        func read() async throws -> Data {
            count += 1
            try await Task.sleep(for: .milliseconds(10))
            // Single-pixel WebP, the same encoding as recent MacCMS posters.
            return Data(base64Encoded: "UklGRiIAAABXRUJQVlA4IBYAAAAwAQCdASoBAAEADsD+JaQAA3AAAAAA")!
        }
    }

    @Test func publicPostersShareOneDownloadAcrossSizesAndCanBeCleared() async throws {
        let directory = FileManager.default.temporaryDirectory.appending(path: UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: directory) }
        let loader = Loader()
        let cache = VodArtworkImages(directory: directory) { _ in try await loader.read() }
        for invalid in ["http://cdn.example/p.jpg", "https://127.0.0.1/p.png", "https://cdn.example/episode.m3u8"] {
            #expect(await cache.image(URL(string: invalid)!, maxPixels: 100) == nil)
        }
        #expect(await loader.count == 0)
        let url = URL(string: "https://cdn.example/p.webp?token=private")!
        async let first = cache.image(url, maxPixels: 200)
        async let second = cache.image(url, maxPixels: 500)
        let pair = await (first, second)
        #expect(pair.0?.height == 1 && pair.1?.width == 1)
        #expect(await loader.count == 1)
        let entries = try FileManager.default.contentsOfDirectory(at: directory, includingPropertiesForKeys: nil)
        let file = try #require(entries.first)
        #expect(entries.count == 1 && !file.lastPathComponent.contains("private"))
        #expect(try FileManager.default.attributesOfItem(atPath: file.path)[.posixPermissions] as? NSNumber == 0o600)
        let reopened = VodArtworkImages(directory: directory) { _ in try await loader.read() }
        #expect(await reopened.image(url, maxPixels: 100) != nil)
        #expect(await loader.count == 1)
        await cache.clear()
        #expect(try FileManager.default.contentsOfDirectory(atPath: directory.path).isEmpty)
        #expect(await cache.image(url, maxPixels: 500) != nil)
        #expect(await loader.count == 2)
        #expect(VodArtworkImages.decode(Data("<html></html>".utf8), pixels: 64) == nil)
    }
}
