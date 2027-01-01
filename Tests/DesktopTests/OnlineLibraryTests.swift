import CastCore
import Foundation
import Testing
@testable import MiTVCast

@MainActor struct OnlineLibraryTests {
    private let files = FileManager.default
    private var folder: URL { files.temporaryDirectory.resolvingSymlinksInPath().appendingPathComponent(UUID().uuidString) }

    private func wait(_ model: OnlineLibraryModel) async throws {
        for _ in 0..<150 {
            if !model.loading { return }
            try await Task.sleep(for: .milliseconds(10))
        }
        try #require(!model.loading)
    }

    @Test func homeCardsFollowDevicesAndStayOutOfLANPickers() {
        let devices = HomeDevice.list(localName: "本机", peers: [], televisions: [])
        let list = DeviceHome.cards(devices)
        #expect(list.map(\.name) == ["本机", "电视直播", "在线影视"])
        #expect(list.map(\.kind) == [.mac, .live, .vod])
        #expect(list.dropFirst().allSatisfy { $0.destination(peers: [], televisions: []) == nil })
        #expect(DeviceHome.cards([]).map(\.kind) == [.live, .vod])
        let rows = (1...10).map { HomeDevice(id: "peer:\($0)", name: "设备", subtitle: "", kind: .windows) } + devices
        #expect(Array(DeviceHome.cards(rows).dropLast(2)) == rows)
    }

    @Test func subscriptionsArePrivateEditableAndSeparated() throws {
        let dir = folder
        defer { try? files.removeItem(at: dir) }
        let address = "https://media.example/stream.m3u8?token=sample"
        let model = OnlineLibraryModel(kind: .live, directory: dir)
        try model.save(name: "", address: address)
        let source = try #require(model.selected)
        #expect(source.name == "media.example")
        let file = OnlineSourceStore(kind: .live, directory: dir).file
        #expect(try files.attributesOfItem(atPath: file.path)[.posixPermissions] as? NSNumber == 0o600)
        #expect(throws: OnlineError.self) { try model.save(name: "重复", address: address) }
        #expect(throws: OnlineError.self) { try model.save(name: "无效", address: "file:///video.mp4") }
        #expect(throws: OnlineError.self) { try model.save(name: "点播", address: "https://media.example/v.mp4") }
        #expect(OnlineLibraryModel(kind: .vod, directory: dir).sources.isEmpty)
        try model.save(id: source.id, name: "频道二", address: "https://media.example/2.m3u8")
        let copy = OnlineLibraryModel(kind: .live, directory: dir)
        #expect(copy.sources.count == 1 && copy.sources.first?.name == "频道二")
        copy.open()
        let item = try #require(copy.screen.page.items.first)
        #expect(item.url?.path == "/2.m3u8" && copy.playing == nil)
        copy.choose(item)
        #expect(copy.playing == item)
        try copy.remove(try #require(copy.selected))
        #expect(copy.selected == nil && copy.playing == nil)
        #expect(OnlineLibraryModel(kind: .live, directory: dir).sources.isEmpty)
    }

    @Test func channelNavigationWrapsWithinTheActiveGroupAndFilter() async throws {
        let dir = folder
        defer { try? files.removeItem(at: dir) }
        let model = OnlineLibraryModel(kind: .live, directory: dir) { url, kind in
            let list = """
            #EXTM3U
            #EXTINF:-1 group-title="本地",城市频道一
            one.m3u8
            #EXTINF:-1 group-title="其他",城市频道二
            two.m3u8
            #EXTINF:-1 group-title="本地",电影频道
            three.m3u8
            #EXTINF:-1 group-title="本地",城市频道三
            four.m3u8
            """
            return try OnlineCatalog.parse(Data(list.utf8), source: url, kind: kind)
        }
        try model.save(name: "我的频道", address: "https://tv.example/list.m3u")
        try await wait(model)
        model.screen.group = "本地"
        model.screen.filter = "城市"
        #expect(model.visibleItems.count == 2)
        model.choose(try #require(model.visibleItems.first))
        model.switchChannel(-1)
        #expect(model.playing?.title == "城市频道三")
        model.switchChannel(1)
        #expect(model.playing?.title == "城市频道一")
    }

    @Test func realCatalogNavigationSearchEpisodeAndReturn() async throws {
        let dir = folder
        defer { try? files.removeItem(at: dir) }
        let model = OnlineLibraryModel(kind: .vod, directory: dir) { url, kind in
            let raw: String
            if url.path == "/config" {
                raw = #"{"sites":[{"name":"片库","type":1,"api":"https://api.example/videos"}]}"#
            } else if url.query?.contains("ids=8") == true {
                raw = #"{"list":[{"vod_id":"8","vod_name":"样片","vod_play_url":"正片$https://cdn.example/movie.mp4"}]}"#
            } else {
                let hasSearch = url.query?.contains("wd=ABC") == true
                raw = hasSearch ? #"{"list":[{"vod_id":8,"vod_name":"样片"}],"pagecount":2}"# :
                                   #"{"list":[{"vod_id":7,"vod_name":"初始"}]}"#
            }
            return try OnlineCatalog.parse(Data(raw.utf8), source: url, kind: kind)
        }
        try model.save(name: "片单", address: "https://api.example/config")
        try await wait(model)
        model.enter(try #require(model.screen.page.sites.first))
        try await wait(model)
        #expect(model.screen.page.items.first?.title == "初始")
        model.search("ABC")
        try await wait(model)
        #expect(model.screen.page.pages == 2)
        model.search("ABC", page: 2)
        try await wait(model)
        model.choose(try #require(model.screen.page.items.first))
        try await wait(model)
        let episode = try #require(model.screen.page.items.first)
        #expect(episode.title == "正片")
        model.choose(episode)
        #expect(model.playing?.url?.host == "cdn.example")
        model.back()
        #expect(model.playing == nil && model.screen.query == "ABC" && model.screen.number == 2)
        model.back()
        #expect(model.screen.page.sites.count == 1 && model.parents.isEmpty)
    }

    @Test func cancelOlderLoadsAndKeepSavedSourceForRetry() async throws {
        let dir = folder
        defer { try? files.removeItem(at: dir) }
        let model = OnlineLibraryModel(kind: .vod, directory: dir) { url, kind in
            if url.path == "/broken" { throw OnlineError.network }
            try? await Task.sleep(for: .milliseconds(60))
            return OnlinePage(items: [OnlineItem(id: "stale", title: "旧列表")])
        }
        try model.save(name: "旧来源", address: "https://a.example/slow")
        try model.save(name: "不可用", address: "https://a.example/broken")
        try await wait(model)
        #expect(model.failure == .network && model.sources.count == 2)
        model.reload()
        try await wait(model)
        #expect(model.failure == .network)
        try model.save(name: "当前", address: "https://a.example/play.mp4")
        try await Task.sleep(for: .milliseconds(100))
        #expect(model.screen.page.items.first?.title == "当前" && model.failure == nil)
    }
}
