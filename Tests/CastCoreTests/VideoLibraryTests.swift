import Foundation
import Testing
@testable import CastCore

struct VideoLibraryTests {
    private let files = FileManager.default

    private func folder() throws -> URL {
        let url = files.temporaryDirectory.resolvingSymlinksInPath().appendingPathComponent(UUID().uuidString)
        try files.createDirectory(at: url, withIntermediateDirectories: true)
        return url
    }

    @Test func browsesOnlySharedVideosAndFolders() async throws {
        let root = try folder()
        defer { try? files.removeItem(at: root) }
        let folder = root.appendingPathComponent("科幻 2026")
        try files.createDirectory(at: folder, withIntermediateDirectories: true)
        for name in ["第10集.MP4", "第2集.mkv", "字幕.srt", ".private.mov", "cover.png", "科幻 2026/第一集.mov"] {
            try Data([1, 2, 3]).write(to: root.appendingPathComponent(name))
        }
        try Data().write(to: root.appendingPathComponent("empty.avi"))
        try files.createSymbolicLink(at: root.appendingPathComponent("link.mp4"),
                                     withDestinationURL: root.appendingPathComponent("第10集.MP4"))
        try files.createSymbolicLink(at: root.appendingPathComponent("loop"), withDestinationURL: root)
        let library = try VideoLibrary(root: root)
        let page = try await library.page(id: "", offset: 0)
        #expect(page.items.map(\.name) == ["科幻 2026", "第2集.mkv", "第10集.MP4"])
        #expect(page.items.allSatisfy { UUID(uuidString: $0.id) != nil })
        #expect(page.items == (try await library.page(id: "", offset: 0)).items)
        let first = try #require(page.items.first)
        #expect(first.folder)
        await #expect(throws: LibraryError.self) { try await library.video(id: first.id) }
        let sub = try await library.page(id: first.id, offset: 0)
        let child = try #require(sub.items.first)
        #expect(child.name == "第一集.mov" && !child.folder && child.size == 3)
        #expect(try await library.video(id: child.id).url.lastPathComponent == child.name)
        for id in ["..", "../x.mp4", folder.path, UUID().uuidString, child.id] {
            await #expect(throws: LibraryError.self) { try await library.page(id: id, offset: 0) }
        }
    }

    @Test func paginationAndRefresh() async throws {
        let root = try folder()
        defer { try? files.removeItem(at: root) }
        for i in 1...35 { try Data([2]).write(to: root.appendingPathComponent("clip\(i).mp4")) }
        let library = try VideoLibrary(root: root)
        let first = try await library.page(id: "", offset: 0)
        let last = try await library.page(id: "", offset: 32)
        #expect(first.items.count == 32 && first.total == 35 && first.offset == 0)
        #expect(last.items.map(\.name) == ["clip33.mp4", "clip34.mp4", "clip35.mp4"])
        for item in last.items { try files.removeItem(at: root.appendingPathComponent(item.name)) }
        let refresh = try await library.page(id: "", offset: 32)
        #expect(refresh.offset == 0 && refresh.total == 32)
        await #expect(throws: LibraryError.self) { try await library.page(id: "", offset: -1) }
        await #expect(throws: LibraryError.self) { try await library.page(id: "", offset: 1) }
    }

    @Test func deniesSwappedParentAndReplacedFiles() async throws {
        let root = try folder()
        let extra = try folder()
        defer { try? files.removeItem(at: root); try? files.removeItem(at: extra) }
        let dir = root.appendingPathComponent("shows")
        let movie = dir.appendingPathComponent("sample.mp4")
        try files.createDirectory(at: dir, withIntermediateDirectories: true)
        try Data([1]).write(to: movie)
        let library = try VideoLibrary(root: root)
        let page = try await library.page(id: "", offset: 0)
        let subID = try #require(page.items.first?.id)
        let sub = try await library.page(id: subID, offset: 0)
        let id = try #require(sub.items.first?.id)
        let old = try await library.video(id: id)
        try files.moveItem(at: movie, to: extra.appendingPathComponent("sample.mp4"))
        try Data([2]).write(to: movie)
        await #expect(throws: LibraryError.self) { try await library.video(id: id) }
        let server = VideoServer()
        defer { server.stop() }
        await #expect(throws: LibraryError.self) {
            try await server.start(file: old.url, localIP: "127.0.0.1", tvIP: "127.0.0.1", selection: old)
        }
        try files.moveItem(at: dir, to: root.appendingPathComponent("moved"))
        try files.createSymbolicLink(at: dir, withDestinationURL: extra)
        await #expect(throws: LibraryError.self) { try await library.page(id: subID, offset: 0) }
        await #expect(throws: LibraryError.self) { try await library.video(id: id) }
        await #expect(throws: (any Error).self) {
            try await server.start(file: old.url, localIP: "127.0.0.1", tvIP: "127.0.0.1", selection: old)
        }
    }
}
