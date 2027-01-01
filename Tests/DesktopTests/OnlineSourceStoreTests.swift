import CastCore
import Foundation
import Testing
@testable import MiTVCast

struct OnlineSourceStoreTests {
    private let files = FileManager.default
    private var folder: URL {
        files.temporaryDirectory.resolvingSymlinksInPath().appendingPathComponent(UUID().uuidString)
    }
    private let sample = """
        #EXTM3U
        #EXTINF:-1 group-title="体育",测试一
        https://media.example/one.m3u8?key=sample
        #EXTINF:-1,测试二
        https://media.example/two.mp4
        """

    private func fixture(_ dir: URL, _ name: String = "sample.m3u", text: String? = nil) throws -> URL {
        try files.createDirectory(at: dir, withIntermediateDirectories: true)
        let url = dir.appendingPathComponent(name)
        try Data((text ?? sample).utf8).write(to: url)
        return url
    }

    @Test func localParserUsesMetadataAndNeverResolvesRelativePaths() throws {
        let data = Data(("\u{feff}\r\n" + sample).utf8)
        let live = try OnlineCatalog.parseLocalPlaylist(data, kind: .live)
        let vod = try OnlineCatalog.parseLocalPlaylist(data, kind: .vod)
        #expect(live.items.map(\.title) == ["测试一"])
        #expect(live.items.first?.group == "体育")
        #expect(vod.items.map(\.title) == ["测试一", "测试二"])
        #expect(vod.items.first?.url?.query == "key=sample")
        let noHeader = Data("#EXTINF:-1,测试\r\nhttps://media.example/v.mp4".utf8)
        #expect(try OnlineCatalog.parseLocalPlaylist(noHeader, kind: .vod).items.first?.title == "测试")
        for invalid in [
            "https://media.example/v.mp4", "#EXTM3Ufake\nhttps://media.example/v.mp4",
            #"{"sites":[]}"#, "#EXTM3U", "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=4000\nhttps://media.example/v.m3u8",
            sample + "\n#EXT-X-KEY:METHOD=AES-128,URI=\"key\"", sample + "\n#ext-x-targetduration:6",
        ] {
            #expect(throws: OnlineError.self) {
                try OnlineCatalog.parseLocalPlaylist(Data(invalid.utf8), kind: .vod)
            }
        }
        for rejected in [
            "file:///private/movie.mp4", "../other.m3u8", "//media.example/v.mp4",
            "http://media.example/t.mp4", "https://user@media.example/v.mp4",
            "https://127.0.0.1/video.m3u8", "https://router.local/video.m3u8"
        ] {
            let mixed = Data((sample + "\n#EXTINF:-1,跳过\n" + rejected).utf8)
            #expect(try OnlineCatalog.parseLocalPlaylist(mixed, kind: .vod) == vod)
            #expect(throws: OnlineError.empty) {
                try OnlineCatalog.parseLocalPlaylist(Data(("#EXTM3U\n" + rejected).utf8), kind: .vod)
            }
        }
        // Remote subscriptions continue to support relative entries.
        let page = try OnlineCatalog.parse(Data("#EXTM3U\npart.m3u8".utf8),
                                           source: URL(string: "https://media.example/list")!, kind: .live)
        #expect(page.items.first?.url?.absoluteString == "https://media.example/part.m3u8")
    }

    @Test func legacyRemoteAndTwoLocalCategoriesSurviveMovingTheOriginal() throws {
        let dir = folder
        defer { try? files.removeItem(at: dir) }
        let input = try fixture(dir, "sample.M3U8")
        let live = OnlineSourceStore(kind: .live, directory: dir)
        let vod = OnlineSourceStore(kind: .vod, directory: dir)
        let remote = OnlineSource(id: UUID(), name: "远程", url: URL(string: "https://media.example/catalog")!)
        try JSONEncoder().encode([remote]).write(to: live.file)
        let source = try live.importPlaylist(input, name: "  直播  ")
        let movie = try vod.importPlaylist(input, name: "")
        try files.removeItem(at: input)
        #expect(source.isLocal && movie.isLocal && !remote.isLocal)
        #expect(source.name == "直播" && movie.name == "sample")
        #expect(OnlineAddress.resolve(source.url.absoluteString) == nil)
        #expect(try live.read() == [remote, source])
        let reloaded = OnlineSourceStore(kind: .vod, directory: dir)
        #expect(try reloaded.read() == [movie])
        #expect(try reloaded.loadPlaylist(movie).items.count == 2)
        #expect(try live.loadPlaylist(source).items.count == 1)
        #expect(throws: OnlineError.self) { try live.loadPlaylist(movie) }
        #expect(throws: OnlineError.self) { try live.loadPlaylist(remote) }
        let json = try String(contentsOf: live.file, encoding: .utf8)
        #expect(!json.contains(dir.lastPathComponent) && !json.contains("sample") && !json.contains("one.m3u8"))
        let copies = dir.appendingPathComponent("playlists-live")
        let copy = try #require(files.contentsOfDirectory(at: copies, includingPropertiesForKeys: nil).first)
        for file in [live.file, copy] {
            #expect(try files.attributesOfItem(atPath: file.path)[.posixPermissions] as? NSNumber == 0o600)
        }
        #expect(try files.attributesOfItem(atPath: copies.path)[.posixPermissions] as? NSNumber == 0o700)
    }

    @Test func replacementDeduplicationAndCleanupRespectReferences() throws {
        let dir = folder
        defer { try? files.removeItem(at: dir) }
        let store = OnlineSourceStore(kind: .live, directory: dir)
        let first = try store.importPlaylist(fixture(dir), name: "一")
        let same = try fixture(dir, "duplicate.m3u")
        #expect(throws: OnlineError.duplicate) { try store.importPlaylist(same, name: "二") }
        let replacement = try fixture(dir, "new.m3u", text: sample.replacingOccurrences(of: "测试一", with: "新节目"))
        let updated = try store.importPlaylist(replacement, name: "二", replacing: first.id)
        #expect(updated.id == first.id && updated.url != first.url)
        #expect(throws: OnlineError.self) { try store.loadPlaylist(first) }
        let second = try store.importPlaylist(same, name: "三")
        #expect(throws: OnlineError.duplicate) { try store.importPlaylist(same, name: "四", replacing: first.id) }
        #expect(try store.read() == [updated, second])
        store.removePlaylist(updated)
        #expect(try store.loadPlaylist(updated).items.first?.title == "新节目")
        try store.write([second])
        store.removePlaylist(updated)
        #expect(throws: OnlineError.self) { try store.loadPlaylist(updated) }
        #expect(try store.loadPlaylist(second).items.count == 1)
        #expect(files.fileExists(atPath: replacement.path))
    }

    @Test func invalidInputAndFailedIndexCommitKeepOriginalCopy() throws {
        let dir = folder
        defer { try? files.removeItem(at: dir) }
        let store = OnlineSourceStore(kind: .live, directory: dir)
        let source = try store.importPlaylist(fixture(dir), name: "A")
        let broken = try fixture(dir, "broken.m3u", text: "#EXTM3U\nfile:///any")
        #expect(throws: OnlineError.self) { try store.importPlaylist(broken, name: "错误", replacing: source.id) }
        // Simulate a readable legacy index almost at capacity. An update with
        // a longer name cannot commit even though writing the new copy worked.
        let url = URL(string: "https://media.example/list")!
        let id = UUID()
        let tiny = OnlineSource(id: id, name: "X", url: url)
        let overhead = try JSONEncoder().encode([source, tiny]).count
        let padded = OnlineSource(id: id, name: String(repeating: "X", count: 1024 * 1024 - overhead - 2), url: url)
        try store.write([source, padded])
        let replacement = try fixture(dir, "replacement.m3u", text: sample + "\nhttps://media.example/b.m3u8")
        #expect(throws: OnlineError.storage) { try store.importPlaylist(replacement, name: "新片单", replacing: source.id) }
        #expect(try store.read().first == source)
        #expect(try store.loadPlaylist(source).items.count == 1)
        let copies = dir.appendingPathComponent("playlists-live")
        #expect(try files.contentsOfDirectory(atPath: copies.path).count == 1)
    }

    @Test func unsafeFilesForgedIdentifiersTamperingAndLimitsAreRejected() throws {
        let dir = folder
        defer { try? files.removeItem(at: dir) }
        let store = OnlineSourceStore(kind: .live, directory: dir)
        let input = try fixture(dir)
        let link = dir.appendingPathComponent("link.m3u")
        try files.createSymbolicLink(at: link, withDestinationURL: input)
        #expect(throws: OnlineError.storage) { try store.importPlaylist(link, name: "link") }
        let large = dir.appendingPathComponent("large.m3u")
        try Data(repeating: 0, count: 4 * 1024 * 1024 + 1).write(to: large)
        #expect(throws: OnlineError.tooLarge) { try store.importPlaylist(large, name: "large") }
        let local = try store.importPlaylist(input, name: "一")
        let forged = OnlineSource(id: UUID(), name: "二", url: local.url)
        #expect(throws: OnlineError.storage) { try store.loadPlaylist(forged) }
        #expect(throws: OnlineError.storage) { try store.write([forged]) }
        let copies = dir.appendingPathComponent("playlists-live")
        let copy = try #require(files.contentsOfDirectory(at: copies, includingPropertiesForKeys: nil).first)
        try Data((sample + "\nhttps://media.example/new.m3u8").utf8).write(to: copy)
        #expect(throws: OnlineError.storage) { try store.loadPlaylist(local) }
        let full = (0..<64).map { OnlineSource(id: UUID(), name: "\($0)", url: URL(string: "https://media.example/\($0)")!) }
        try store.write(full)
        #expect(throws: OnlineError.sourceLimit) { try store.importPlaylist(input, name: "最后") }
    }
}
