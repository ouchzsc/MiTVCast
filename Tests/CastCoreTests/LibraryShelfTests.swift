import Foundation
import Testing
@testable import CastCore

struct LibraryShelfTests {
    private let files = FileManager.default

    private func shelf(_ names: [String]) throws -> URL {
        let root = files.temporaryDirectory.resolvingSymlinksInPath().appendingPathComponent(UUID().uuidString)
        for name in names {
            let url = root.appendingPathComponent(name)
            try files.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
            try Data([1, 2, 3]).write(to: url)
        }
        return root
    }

    @Test func aMovieKeepsItsFileIdentityFromBrowsingThroughPlayback() async throws {
        let root = try shelf(["电影/1917.mkv", "电影/1917.srt", "电影/1917.jpg", "电影/.隐藏.mp4", "电影/seed.torrent"])
        defer { try? files.removeItem(at: root) }
        let library = try VideoLibrary(root: root)
        let page = try await library.page(id: "", offset: 0)
        let movie = try #require(page.items.first)
        #expect(page.total == 1 && !movie.folder && movie.name == "1917.mkv")
        #expect(movie.episodes == nil && movie.size == 3)
        let video = try await library.video(id: movie.id)
        let url = library.root.appendingPathComponent("电影/1917.mkv")
        #expect(video.url == url)
        #expect(try VideoServer.mediaID(for: url, selection: video) == VideoServer.mediaID(for: url))

        // A legacy client that requests torrent files still has a route to the mixed folder.
        let legacy = try await library.page(id: "", offset: 0, includeTorrents: true)
        let group = try #require(legacy.items.first)
        #expect(group.folder && group.episodes == 0)
        let contents = try await library.page(id: group.id, offset: 0, includeTorrents: true)
        #expect(contents.items.contains(movie))
        #expect(contents.total == 2)
        #expect(try await library.page(id: "", offset: 0) == page)
    }

    @Test func expandMovieGroupsBeforeSortingAndPaging() async throws {
        var names = (1...30).map { "film\($0).mp4" }
        names += ["a/film31 (2024).mkv", "a/film32.mp4", "a/film33.mp4",
                  "b/film34 (2025).mkv", "b/film35 - 花絮.mp4"]
        let root = try shelf(names)
        defer { try? files.removeItem(at: root) }
        let library = try VideoLibrary(root: root)
        let first = try await library.page(id: "", offset: 0)
        let last = try await library.page(id: "", offset: 32)
        #expect(first.total == 35 && first.items.count == 32 && last.total == 35)
        #expect(first.items.prefix(2).map(\.name) == ["film34 (2025).mkv", "film31 (2024).mkv"])
        #expect(last.items.map(\.name) == ["film32.mp4", "film33.mp4", "film35 - 花絮.mp4"])
        #expect(Set((first.items + last.items).map(\.id)).count == 35)
        #expect(try await library.page(id: "", offset: 0) == first)
    }

    @Test func markedMoviesLeadTheShelfWithoutReorderingOtherEntries() async throws {
        let movies = ["电影 (2025) 1920x1080.mkv", "Film 2 [2024].mp4", "Film 10 [2024].mp4",
                      "Film.2021.1080p.mkv", "1917 (2019).mkv", "Classic (1968).mp4"]
        let others = ["2001 太空漫游.mkv", "Clip 1920×1080.mov", "Extra (2026) 花絮.mp4",
                      "Screen Recording 2026-10-02 12-34-56.mov", "Undated.mp4"]
        let episodes = ["Show S01E02 (2020).mp4", "Show S01E10 (2026).mp4"]
        let root = try shelf(movies + others + episodes.map { "Series/\($0)" } + ["Notes/readme.txt"])
        defer { try? files.removeItem(at: root) }
        let library = try VideoLibrary(root: root)
        let page = try await library.page(id: "", offset: 0)
        let natural = others.sorted { $0.localizedStandardCompare($1) == .orderedAscending }
        #expect(page.items.map(\.name) == movies + ["Notes", "Series"] + natural)
        let series = try #require(page.items.first { $0.name == "Series" })
        let season = try await library.page(id: series.id, offset: 0)
        #expect(season.items.map(\.name) == episodes)
    }

    @Test func distinguishReleaseTagsFromTitlesAndVideoMetadata() {
        for (name, year) in [("1917 (2019)", 2019), ("电影 (2025) 1920x1080", 2025),
                             ("旅途（2026）", 2026), ("Film [2025] 2020", 2025),
                             ("Film.2024.1080p.WEB-DL", 2024), ("Film 2023", 2023)] {
            #expect(LibraryNames.movieYear(name) == year)
        }
        for name in ["2001 太空漫游", "1917", "2046.1080p", "电影 1920×1080", "Film 1080 x 1920",
                     "Clip 1920 x 1080", "Clip 2160p", "Film 2026-06-30", "Film 2026.01.02",
                     "Film2022", "Film S02E01 (2026)", "Film 2025 sample", "Sample (2026)"] {
            #expect(LibraryNames.movieYear(name) == nil)
        }
        #expect(LibraryNames.movieYear("预告片", singleMovieFolder: "电影 (2025)") == nil)
        #expect(LibraryNames.movieYear("Sample", singleMovieFolder: "电影 (2025)") == nil)
    }

    @Test func onlySingleMovieFoldersSupplyAMissingReleaseYear() async throws {
        let root = try shelf(["Solo (2024)/Main.mp4", "Solo (2024)/Main.jpg",
                              "Other (2026)/Cut (2020).mkv", "Group (2025)/First (2023).mp4",
                              "Group (2025)/Second.mp4", "Classic (1999).mp4"])
        defer { try? files.removeItem(at: root) }
        let library = try VideoLibrary(root: root)
        let page = try await library.page(id: "", offset: 0)
        #expect(page.items.map(\.name) == ["Main.mp4", "First (2023).mp4", "Cut (2020).mkv",
                                           "Classic (1999).mp4", "Second.mp4"])
        let first = try #require(page.items.first)
        let selected = try await library.video(id: first.id)
        #expect(selected.url == library.root.appendingPathComponent("Solo (2024)/Main.mp4"))
    }

    @Test func datedSeasonsMixWithMoviesButEpisodesKeepNaturalOrder() async throws {
        let season = "剧名 第二季（2026）"
        let episodes = ["第 2 集 (2020).mkv", "第 10 集 (2027).mkv"]
        let root = try shelf(["电影 (2027).mp4", "Film (2025).mkv", "剧名.Season.1.2024/01.mkv",
                              "花絮 (2028)/readme.txt", "资料 (2029)/notes.txt"] + episodes.map { season + "/" + $0 })
        defer { try? files.removeItem(at: root) }
        let library = try VideoLibrary(root: root)
        for includeTorrents in [false, true] {
            let page = try await library.page(id: "", offset: 0, includeTorrents: includeTorrents)
            #expect(page.items.prefix(4).map(\.name) == ["电影 (2027).mp4", season, "Film (2025).mkv", "剧名.Season.1.2024"])
            let group = try #require(page.items.first { $0.name == season })
            #expect(group.folder && group.episodes == 2)
            let contents = try await library.page(id: group.id, offset: 0)
            #expect(contents.items.map(\.name) == episodes)
        }
    }

    @Test func seasonCollectionsAndRecordingsRetainTheirOwnNavigation() async throws {
        let root = try shelf(["剧集/第一季/01.mp4", "剧集/第一季/02.mp4", "剧集/Season 2/剧集.S02E01.mp4",
                              "剧集/Season 2/花絮.mp4", "特辑/第1集.mkv", "合集/甲.mov", "合集/乙.mov",
                              "混合/单片.mp4", "混合/子目录/视频.mp4", "录屏/游戏.mp4",
                              "录像/2027-01-01 23-45-00.mp4", "测试/Screen Recording 1.mov",
                              "体育/EP01.mkv", "新剧/E01.mp4", "不相关/笔记.txt"])
        defer { try? files.removeItem(at: root) }
        let library = try VideoLibrary(root: root)
        let top = try await library.page(id: "", offset: 0)
        #expect(top.items.allSatisfy { $0.folder && $0.size == 0 })
        let byName = Dictionary(uniqueKeysWithValues: top.items.map { ($0.name, $0) })
        #expect(byName["剧集"]?.episodes == 3)
        for name in ["特辑", "体育", "新剧"] {
            #expect(byName[name]?.episodes == 1)
        }
        for name in ["合集", "混合", "录屏", "录像", "测试"] {
            #expect(byName[name]?.episodes == 0)
        }
        let plain = try #require(byName["不相关"])
        #expect(plain.episodes == nil)
        #expect(await !library.isPreviewFolder(id: plain.id))
        let series = try #require(byName["剧集"])
        #expect(await library.isPreviewFolder(id: series.id))
        await #expect(throws: LibraryError.self) { try await library.video(id: series.id) }
        await #expect(throws: LibraryError.self) { try await library.torrent(id: series.id) }
        let seasons = try await library.page(id: series.id, offset: 0)
        #expect(seasons.items.map { $0.episodes ?? 0 }.sorted() == [1, 2])
        #expect(await !library.isPreviewFolder(id: series.id))
    }

    @Test func aSwappedDirectoryInvalidatesTheSameMovieEvenIfHardLinked() async throws {
        let root = try shelf(["单片/相同文件.mp4"])
        defer { try? files.removeItem(at: root) }
        let library = try VideoLibrary(root: root)
        let page = try await library.page(id: "", offset: 0)
        let movie = try #require(page.items.first)
        let video = try await library.video(id: movie.id)
        let moved = root.appendingPathComponent(".moved")
        let original = root.appendingPathComponent("单片")
        try files.moveItem(at: original, to: moved)
        try files.createDirectory(at: original, withIntermediateDirectories: false)
        try files.linkItem(at: moved.appendingPathComponent("相同文件.mp4"), to: video.url)
        await #expect(throws: LibraryError.self) { try await library.video(id: movie.id) }
        #expect(throws: LibraryError.self) { try VideoServer.mediaID(for: video.url, selection: video) }
        let next = try await library.page(id: "", offset: 0)
        #expect(next.items.first?.id != movie.id)
        try files.removeItem(at: original)
        try files.createSymbolicLink(at: original, withDestinationURL: moved)
        #expect(try await library.page(id: "", offset: 0).items.isEmpty)
    }
}
