import CastCore
import Foundation
import Testing
@testable import MiTVCast

@MainActor struct OnlineAvailabilityTests {
    private let dir = FileManager.default.temporaryDirectory.resolvingSymlinksInPath()
        .appendingPathComponent(UUID().uuidString, isDirectory: true)

    private actor Fixture {
        private(set) var calls = [URL]()
        private(set) var peak = 0
        private var active = 0
        private var recovered = false

        func recover() { recovered = true }

        func check(_ url: URL) async -> OnlineHealth {
            calls.append(url)
            active += 1
            peak = max(active, peak)
            defer { active -= 1 }
            if url.path.contains("slow") {
                // Even a worker reporting failure after cancellation must be ignored.
                try? await Task.sleep(for: .seconds(10))
                return .unavailable
            }
            try? await Task.sleep(for: .milliseconds(12))
            if url.path.contains("uncertain") { return .unknown }
            if url.path.contains("broken") && !recovered { return .unavailable }
            return .available
        }
    }

    private func waitUntil(_ condition: () async -> Bool) async throws {
        for _ in 0..<500 {
            if await condition() { return }
            try await Task.sleep(for: .milliseconds(10))
        }
        try #require(await condition())
    }

    private func wait(_ model: OnlineLibraryModel) async throws {
        try await waitUntil { !model.loading && model.checkingTotal == 0 }
        #expect(model.failure == nil)
    }

    @Test func manualRefreshProbesUniqueLinksAndPreservesOrderFiltersAndUnknowns() async throws {
        defer { try? FileManager.default.removeItem(at: dir) }
        let fixture = Fixture()
        let model = OnlineLibraryModel(kind: .live, directory: dir, load: { url, kind in
            let data = """
            #EXTM3U
            #EXTINF:-1 group-title="新闻",新闻一
            broken.m3u8
            #EXTINF:-1 group-title="新闻",新闻二
            b.m3u8
            #EXTINF:-1 group-title="新闻",新闻三
            uncertain.m3u8
            #EXTINF:-1 group-title="其他",重复地址
            broken.m3u8
            """
            return try OnlineCatalog.parse(Data(data.utf8), source: url, kind: kind)
        }, check: { await fixture.check($0) })
        try model.save(name: "频道", address: "https://tv.example/list.m3u")
        try await wait(model)
        let original = model.visibleItems
        #expect(original.count == 4)
        #expect(await fixture.calls.isEmpty)
        model.screen.group = "新闻"
        model.screen.filter = "新闻"
        model.reload()
        try await wait(model)
        #expect(await fixture.calls.count == 3)
        #expect(model.screen.checkedCount == 3 && model.screen.uncheckedCount == 1)
        #expect(model.screen.unavailableCount == 2)
        #expect(model.screen.group == "新闻" && model.screen.filter == "新闻")
        #expect(model.visibleItems == [original[1], original[2]])
        model.screen.showsUnavailable = true
        #expect(model.visibleItems == Array(original.prefix(3)))
        model.screen.showsUnavailable = false
        model.choose(original[1])
        model.switchChannel(-1)
        #expect(model.playing == original[2])
        model.playing = nil
        model.screen.group = ""
        model.screen.filter = ""
        await fixture.recover()
        model.reload()
        try await wait(model)
        #expect(model.visibleItems == original && model.screen.unavailableCount == 0)
        #expect(await fixture.calls.count == 6)
        #expect(model.sources == OnlineLibraryModel(kind: .live, directory: dir).sources)
    }

    @Test func directSourceCanBeRevealedAndRetried() async throws {
        defer { try? FileManager.default.removeItem(at: dir) }
        let fixture = Fixture()
        let model = OnlineLibraryModel(kind: .vod, directory: dir, check: { await fixture.check($0) })
        try model.save(name: "短片", address: "https://vod.example/broken.mp4")
        let item = try #require(model.visibleItems.first)
        #expect(await fixture.calls.isEmpty)
        model.reload()
        try await wait(model)
        #expect(model.visibleItems.isEmpty && model.screen.unavailableCount == 1)
        #expect(model.sources.count == 1)
        model.screen.showsUnavailable = true
        #expect(model.visibleItems == [item])
        await fixture.recover()
        model.select(try #require(model.selected), refreshing: true)
        try await wait(model)
        #expect(model.visibleItems == [item] && !model.screen.showsUnavailable)
        #expect(await fixture.calls.count == 2)
    }

    @Test func noRecursiveChecksAcrossSitesAndEpisodeDetails() async throws {
        defer { try? FileManager.default.removeItem(at: dir) }
        let fixture = Fixture()
        let model = OnlineLibraryModel(kind: .vod, directory: dir, load: { url, _ in
            if url.path == "/sites" {
                return OnlinePage(sites: [.init(id: "s", name: "片库", api: URL(string: "https://vod.example/api")!)])
            }
            if url.query?.contains("ids=8") == true {
                return OnlinePage(items: [.init(id: "e", title: "第一集", url: URL(string: "https://vod.example/broken.mp4"))])
            }
            return OnlinePage(items: [.init(id: "series", title: "剧集", detailID: "8")])
        }, check: { await fixture.check($0) })
        try model.save(name: "站点", address: "https://vod.example/sites")
        try await wait(model)
        model.reload()
        try await wait(model)
        model.enter(try #require(model.screen.page.sites.first))
        try await wait(model)
        model.reload()
        try await wait(model)
        model.choose(try #require(model.visibleItems.first))
        try await wait(model)
        #expect(await fixture.calls.isEmpty)
        model.reload()
        try await wait(model)
        #expect(await fixture.calls.count == 1)
        #expect(model.visibleItems.isEmpty)
        model.back()
        #expect(model.screen.unavailableCount == 0 && model.visibleItems.first?.detailID == "8")
    }

    @Test func switchingSourceAndStartingPlaybackCancelOngoingChecks() async throws {
        defer { try? FileManager.default.removeItem(at: dir) }
        let fixture = Fixture()
        let model = OnlineLibraryModel(kind: .vod, directory: dir, load: { _, _ in
            OnlinePage(items: (0..<25).map {
                OnlineItem(id: String($0), title: "短片", url: URL(string: "https://vod.example/slow-\($0).mp4"))
            })
        }, check: { await fixture.check($0) })
        try model.save(name: "片单", address: "https://vod.example/list.m3u")
        try await wait(model)
        let list = try #require(model.selected)
        model.reload()
        try await waitUntil { await fixture.calls.count == 4 }
        #expect(!model.loading && model.checkingTotal == 25 && model.visibleItems.count == 25)
        try model.save(name: "新来源", address: "https://vod.example/new.mp4")
        try await wait(model)
        await Task.yield()
        #expect(model.screen.unavailableCount == 0 && model.visibleItems.first?.title == "新来源")
        model.select(list, refreshing: true)
        try await waitUntil { await fixture.calls.count == 8 }
        let first = try #require(model.visibleItems.first)
        model.choose(first)
        try await Task.sleep(for: .milliseconds(20))
        #expect(model.playing == first && model.checkingTotal == 0 && model.screen.unavailableCount == 0)
        #expect(await fixture.peak <= 4)
        #expect(await fixture.calls.count == 8)
    }

    @Test func localImportLoadsWithoutNetworkAndRechecksCopyAfterRelaunch() async throws {
        defer { try? FileManager.default.removeItem(at: dir) }
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        let file = dir.appendingPathComponent("电影.m3u")
        let fixture = Fixture()
        let offline: OnlineLibraryModel.Loader = { _, _ in
            Issue.record("Local files must never use the remote loader")
            throw OnlineError.network
        }
        try Data("#EXTM3U\n#EXTINF:-1,旧片\nhttps://vod.example/broken.mp4".utf8).write(to: file)
        let model = OnlineLibraryModel(kind: .vod, directory: dir, load: offline, check: { await fixture.check($0) })
        try await model.importPlaylist(file)
        try await wait(model)
        try FileManager.default.removeItem(at: file)
        let source = try #require(model.selected)
        #expect(source.isLocal && source.name == "电影")
        let copy = OnlineLibraryModel(kind: .vod, directory: dir, load: offline, check: { await fixture.check($0) })
        copy.open()
        try await wait(copy)
        #expect(copy.visibleItems.first?.title == "旧片")
        #expect(await fixture.calls.isEmpty)
        copy.reload()
        try await wait(copy)
        #expect(copy.screen.unavailableCount == 1 && copy.visibleItems.isEmpty)
        try Data("#EXTM3U\n#EXTINF:-1,新片\nhttps://vod.example/new.mp4".utf8).write(to: file)
        try await copy.importPlaylist(file, replacing: source)
        try await wait(copy)
        #expect(copy.visibleItems.first?.title == "新片" && copy.selected?.id == source.id)
        try copy.remove(try #require(copy.selected))
        #expect(copy.sources.isEmpty && FileManager.default.fileExists(atPath: file.path))
    }
}
