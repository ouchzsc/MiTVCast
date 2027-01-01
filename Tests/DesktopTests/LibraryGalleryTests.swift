import AppKit
import DeviceArtwork
import Testing
@testable import CastCore
@testable import MiTVCast

@MainActor
struct LibraryGalleryTests {
    typealias Item = CastCore.LibraryItem
    private let folder = Item(id: "plain", name: "资料", folder: true, size: 0)
    private let movie = Item(id: "film", name: "夏日 (2023).mp4", folder: false, size: 256)
    private let series = Item(id: "series", name: "山路 第一季", folder: true, size: 0, episodes: 10)
    private let collection = Item(id: "set", name: "合辑", folder: true, size: 0, episodes: 0)
    private let hidden = Item(id: "hidden", name: "旧文件.TORRENT", folder: false, size: 1)

    private func gallery(_ items: [Item], in parent: Item? = nil, offset: Int = 0) -> GalleryContents {
        var path = LibraryPath()
        if let parent { path.enter(parent) }
        path.go(to: offset)
        let page = LibraryPage(id: path.current.id, offset: offset, total: offset + items.count, items: items)
        return GalleryContents(page: page, folder: path.current)
    }

    @Test func onlyExplicitCoverFoldersCanRequestArtAndNeverAsAVideo() async throws {
        let browser = LibraryBrowser()
        let local = HomeDevice(id: "local", name: "电脑", subtitle: "本机", kind: .mac)
        let request = LibraryBrowser.Query(source: try LibrarySource(local, peers: []),
                                           path: browser.path, localRoot: nil)
        let items = [folder, series, movie, hidden, collection]
        var requests = [String]()
        await browser.read(request, page: {
            .init(id: "", offset: 0, total: items.count, items: items)
        }, preview: { id in
            requests.append(id)
            return (DeviceArtwork.mac.data, 90)
        })
        #expect(requests == [series.id, movie.id, collection.id])
        #expect(browser.previews[series.id]?.duration == 0)
        #expect(browser.previews[collection.id]?.image?.isValid == true)
        #expect(browser.previews[movie.id]?.duration == 90)
        #expect(series.browseAction == "选集" && series.badge(duration: 60) == "10 集")
        #expect(collection.browseAction == "打开" && collection.badge(duration: 60) == "合集")
        #expect(folder.browseAction == "打开" && folder.badge(duration: 60) == nil)
        #expect(movie.browseAction == "播放" && movie.badge(duration: 90) == "01:30")
    }

    @Test func featureKeepsOriginalIdentityAndDoesNotRepeat() {
        let first = gallery([hidden, folder, movie, series, collection])
        #expect(first.feature == movie && first.tiles == [folder, series, collection])
        let onlySeries = gallery([series])
        #expect(onlySeries.feature == series && onlySeries.tiles.isEmpty)
        let ordinary = gallery([folder])
        #expect(ordinary.feature == nil && ordinary.tiles == [folder])
        let second = gallery([hidden, series, movie], offset: VideoLibrary.pageSize)
        #expect(second.feature == nil && second.tiles == [series, movie])
    }

    @Test func newestMovieRemainsFeaturedRegardlessOfSizeOrFolderArtwork() {
        let newest = Item(id: "new", name: "远方（2026）.mp4", folder: false, size: 1)
        let items = [newest, movie, series, collection]
        let first = gallery(items)
        #expect(first.feature == newest && first.tiles == [movie, series, collection])
        let later = gallery(items, offset: VideoLibrary.pageSize)
        #expect(later.feature == nil && later.tiles == items)
    }

    @Test func episodeTitlesAreOnlySimplifiedInsideTheMatchingSeries() {
        let one = Item(id: "one", name: "山路 S01E01 - 车站.mkv", folder: false, size: 12)
        let two = Item(id: "two", name: "s01e02.MP4", folder: false, size: 9)
        let extra = Item(id: "extra", name: "别的节目.S01E03 特辑.mkv", folder: false, size: 24)
        let episodes = gallery([one, two, extra], in: series)
        #expect(episodes.feature == nil && episodes.tiles == [one, two, extra])
        #expect(episodes.title(for: one) == "第 1 集")
        #expect(episodes.title(for: two) == "第 2 集")
        #expect(episodes.title(for: extra) == extra.displayTitle)
        #expect(gallery([one], in: collection).title(for: one) == one.displayTitle)
        #expect(gallery([one]).title(for: one) == one.displayTitle)
        let next = Item(id: "next", name: "山路 S02E01 - 重返.mkv", folder: false, size: 13)
        let seasons = gallery([one, next], in: series)
        #expect(seasons.title(for: next) == "第 2 季 · 第 1 集")
        #expect(seasons.title(for: one) == "第 1 季 · 第 1 集")
        #expect(gallery([one], in: series, offset: VideoLibrary.pageSize).title(for: one) == "第 1 季 · 第 1 集")
        #expect(one.name == "山路 S01E01 - 车站.mkv")
    }

    @Test func episodeCardsDropShowAndIndividualTitlesButKeepTheOriginalItems() {
        let show = Item(id: "s2", name: "山路：归程 第二季", folder: true, size: 0, episodes: 10)
        let items = (1...10).map { n in
            Item(id: "e\(n)", name: String(format: "山路：归程 S02E%02d - %@.mkv", n, n == 3 ? "123" : "雨夜"), folder: false, size: 9)
        }
        let dated = Item(id: "s2", name: show.name + "（2026）", folder: true, size: 0, episodes: 10)
        let page = gallery(items, in: show)
        let yearPage = gallery(items, in: dated)
        #expect(yearPage.tiles.map { yearPage.title(for: $0) } == (1...10).map { "第 \($0) 集" })
        #expect(page.tiles == items)
        #expect(page.tiles.map { page.title(for: $0) } == (1...10).map { "第 \($0) 集" })
    }

    @Test func distinguishEditionsAndKeepUnrelatedOrAmbiguousNames() {
        func file(_ name: String) -> Item { Item(id: name, name: name, folder: false, size: 1) }
        let first = file("山路 S01E01 - 配音.mkv")
        let second = file("山路 S01E01 - 原声.mkv")
        let items = [file("山路.S01.E02.雨夜.mp4"), file("EP03 - 旅程.mp4"),
                     file("第04集 风景.mkv"), file("05.mp4"), file("1x06 - 遇见.mkv")]
        let ambiguous = [file("山路 S01E07-08.mkv"), file("山路 S01E09E10.mkv"),
                         file("山路 S01E11 花絮.mp4"), file("番外.mp4"), file("另一部 S01E12.mkv"), folder]
        let gallery = gallery([first, second] + items + ambiguous, in: series)
        #expect(gallery.title(for: first) == "第 1 集 · 配音")
        #expect(gallery.title(for: second) == "第 1 集 · 原声")
        #expect(items.map { gallery.title(for: $0) } == (2...6).map { "第 \($0) 集" })
        for item in ambiguous { #expect(gallery.title(for: item) == item.displayTitle) }
    }

    @Test func onlySeasonConflictsNeedSeasonLabelsAndContainersStayDistinct() {
        let items = ["S01E01.mp4", "S02E01.mp4", "S02E02 远方.mkv", "S02E03.mp4", "S02E03.mkv"].map {
            Item(id: $0, name: $0, folder: false, size: 1)
        }
        let page = gallery(items, in: series)
        #expect(items.map { page.title(for: $0) } == [
            "第 1 季 · 第 1 集", "第 2 季 · 第 1 集", "第 2 集", "S02E03.mp4", "S02E03.mkv"
        ])
    }

    @Test func episodeContextAndPageAreRestoredAfterNestedNavigation() {
        var path = LibraryPath()
        path.enter(series)
        path.go(to: VideoLibrary.pageSize)
        path.enter(collection)
        #expect(path.current.episodes == 0)
        path.up()
        #expect(path.current.episodes == 10 && path.current.offset == VideoLibrary.pageSize)
        path.up()
        #expect(path.current.episodes == nil && path.current.id.isEmpty)
    }
}
