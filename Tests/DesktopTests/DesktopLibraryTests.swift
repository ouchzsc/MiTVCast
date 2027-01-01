import Foundation
import ImageIO
import Testing
import UniformTypeIdentifiers
@testable import CastCore
@testable import MiTVCast

@MainActor @Suite struct DesktopLibraryTests {
    // Discovery and signed requests stay in memory. The two real data
    // transports bind only to loopback, with no shared defaults or URL cache.
    @MainActor private final class Pair {
        private let suite = "MiTVCast.tests." + UUID().uuidString
        private let folder = FileManager.default.temporaryDirectory.appending(path: UUID().uuidString)
        let media: URL
        let defaults: UserDefaults
        let sourceLink: PeerControl, viewerLink: PeerControl
        var source: DesktopLibrary
        let viewer: DesktopLibrary
        let http: URLSession

        init() throws {
            media = folder.appending(path: "视频", directoryHint: .isDirectory)
            try FileManager.default.createDirectory(at: media, withIntermediateDirectories: true)
            defaults = try #require(UserDefaults(suiteName: suite))
            let viewerDefaults = try #require(UserDefaults(suiteName: suite + ".viewer"))
            let server = PeerControl(file: folder.appending(path: "sender/state"), name: "片源电脑")
            let client = PeerControl(file: folder.appending(path: "viewer/state"), name: "播放电脑")
            sourceLink = server
            viewerLink = client
            source = DesktopLibrary(defaults: defaults, link: server)
            viewer = DesktopLibrary(defaults: viewerDefaults, link: client)
            let config = URLSessionConfiguration.ephemeral
            config.connectionProxyDictionary = [:]
            config.urlCache = nil
            config.timeoutIntervalForRequest = 2
            http = URLSession(configuration: config)
            server.transmit = { [weak client] wire, _ in client?.receive(wire, from: "127.0.0.1") }
            client.transmit = { [weak server] wire, _ in server?.receive(wire, from: "127.0.0.1") }
            server.start()
            client.start()
            server.discover()
        }

        func restore(television: FolderShare? = nil) {
            source.disconnect()
            source = DesktopLibrary(defaults: defaults, link: sourceLink, television: television)
        }

        func close() {
            source.disconnect()
            viewer.disconnect()
            sourceLink.stop()
            viewerLink.stop()
            http.invalidateAndCancel()
            defaults.removePersistentDomain(forName: suite)
            defaults.removePersistentDomain(forName: suite + ".viewer")
            try? FileManager.default.removeItem(at: folder)
        }

        func expectClosed(_ url: URL) async {
            // A revoked URL must fail on the next read, even before the pruning timer fires.
            await #expect(throws: URLError.self) { try await http.data(from: url) }
        }
    }

    @Test func tvBookmarkDoesNotOptIntoDesktopSharing() async throws {
        let pair = try Pair()
        defer { pair.close() }
        let peer = try #require(pair.viewerLink.computers.first)
        struct TVShare: Codable { let bookmark: Data, ip: String, receiverID: String }
        let record = TVShare(bookmark: try pair.media.bookmarkData(options: .minimalBookmark),
                             ip: "127.0.0.1", receiverID: UUID().uuidString)
        let saved = try JSONEncoder().encode(record)
        pair.defaults.set(saved, forKey: "MiTVCast.videoLibrary")
        let tv = FolderShare(defaults: pair.defaults)
        tv.pause()
        tv.restore()
        #expect(tv.root?.lastPathComponent == "视频")
        pair.restore(television: tv)
        #expect(pair.source.root == nil)
        #expect(pair.source.localRoot == tv.root)
        #expect(try await pair.source.page(nil, folder: "", offset: 0).items.isEmpty)
        await #expect(throws: PeerFailure.self) { try await pair.viewer.page(peer, folder: "", offset: 0) }
        try pair.source.share(pair.media)
        let original = try #require(pair.source.root)
        pair.restore()
        #expect(pair.source.root == original)
        #expect(try await pair.viewer.page(peer, folder: "", offset: 0).items.isEmpty)
        pair.source.stop()
        pair.restore()
        #expect(pair.source.root == nil)
        #expect(pair.defaults.data(forKey: "MiTVCast.videoLibrary") == saved)
        await #expect(throws: PeerFailure.self) { try await pair.viewer.page(peer, folder: "", offset: 0) }
    }

    @Test func localFolderNeverReplacesOrCreatesNetworkGrants() async throws {
        let pair = try Pair()
        defer { pair.close() }
        let peer = try #require(pair.viewerLink.computers.first)
        let personal = pair.media.deletingLastPathComponent().appending(path: "本机")
        try FileManager.default.createDirectory(at: personal, withIntermediateDirectories: false)
        try Data([1]).write(to: personal.appending(path: "Local.mp4"))
        try Data([2]).write(to: pair.media.appending(path: "Shared.mp4"))
        try pair.source.selectLocalFolder(personal)
        #expect(pair.source.root == nil)
        await #expect(throws: PeerFailure.self) { try await pair.viewer.page(peer, folder: "", offset: 0) }

        try pair.source.share(pair.media)
        pair.restore()
        #expect(pair.source.root != pair.source.localRoot)
        let local = try await pair.source.page(nil, folder: "", offset: 0)
        let remote = try await pair.viewer.page(peer, folder: "", offset: 0)
        #expect(local.items.map(\.name) == ["Local.mp4"])
        #expect(remote.items.map(\.name) == ["Shared.mp4"])
        let id = try #require(local.items.first?.id)
        await #expect(throws: PeerFailure.self) { try await pair.viewer.playURL(peer, id: id) }
        pair.source.clearLocalFolder()
        #expect(pair.source.localRoot == pair.source.root)
        await #expect(throws: LibraryError.self) { try await pair.source.playURL(nil, id: id) }
        try pair.source.selectLocalFolder(personal)
        pair.source.stop()
        #expect(pair.source.root == nil && pair.source.localRoot?.lastPathComponent == "本机")
        await #expect(throws: PeerFailure.self) { try await pair.viewer.page(peer, folder: "", offset: 0) }
    }

    @Test func peerAndLocalYearOrderAgreeEvenWhenTheMovieYearIsOnlyInItsFolder() async throws {
        let pair = try Pair()
        defer { pair.close() }
        let peer = try #require(pair.viewerLink.computers.first)
        let newest = pair.media.appending(path: "Z (2026)")
        try FileManager.default.createDirectory(at: newest, withIntermediateDirectories: false)
        try Data([1]).write(to: newest.appending(path: "Z.mp4"))
        let dated = (1994...2025).reversed().map { "Film (\($0)).mp4" }
        let remaining = dated + ["Archive.mp4"]
        for name in remaining { try Data([2]).write(to: pair.media.appending(path: name)) }
        try pair.source.share(pair.media)
        var titles = [String]()
        for offset in [0, VideoLibrary.pageSize] {
            let local = try await pair.source.page(nil, folder: "", offset: offset)
            let remote = try await pair.viewer.page(peer, folder: "", offset: offset)
            #expect(local.items.map(\.name) == remote.items.map(\.name))
            let gallery = GalleryContents(page: remote, folder: LibraryPath().current)
            if offset == 0 { #expect(gallery.feature?.name == "Z.mp4") }
            else { #expect(gallery.feature == nil) }
            titles += ([gallery.feature].compactMap { $0 } + gallery.tiles).map(\.name)
        }
        #expect(titles == ["Z.mp4"] + remaining)
    }

    @Test func folderPagesAndCoverTravelThroughSignedOffers() async throws {
        let pair = try Pair()
        defer { pair.close() }
        let peer = try #require(pair.viewerLink.computers.first)
        let folder = pair.media.appending(path: "旅行")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: false)
        let bytes = Data("fixture".utf8)
        for file in ["隐藏.torrent", ".private.mp4", "说明.txt"] { try bytes.write(to: pair.media.appending(path: file)) }
        for i in 1...32 { try bytes.write(to: folder.appending(path: "第\(i)集.mp4")) }
        let movie = folder.appending(path: "第33集.mp4")
        let ffmpeg = ProcessInfo.processInfo.environment["MITVCAST_FFMPEG"]
        if let ffmpeg {
            let job = Process()
            job.executableURL = URL(fileURLWithPath: ffmpeg)
            job.arguments = ["-nostdin", "-v", "error", "-f", "lavfi", "-i", "color=s=160x90:r=5:d=2",
                             "-c:v", "mpeg4", "-threads", "1", movie.path]
            try job.run()
            job.waitUntilExit()
            try #require(job.terminationStatus == 0)
        } else { try bytes.write(to: movie) }
        let context = try #require(CGContext(data: nil, width: 960, height: 540, bitsPerComponent: 8, bytesPerRow: 0,
                                            space: CGColorSpaceCreateDeviceRGB(), bitmapInfo: CGImageAlphaInfo.noneSkipLast.rawValue))
        context.setFillColor(red: 1, green: 0, blue: 0, alpha: 1)
        context.fill(CGRect(x: 0, y: 0, width: 960, height: 540))
        let cover = folder.appending(path: "第33集.png")
        let dest = try #require(CGImageDestinationCreateWithURL(cover as CFURL, UTType.png.identifier as CFString, 1, nil))
        CGImageDestinationAddImage(dest, try #require(context.makeImage()), nil)
        try #require(CGImageDestinationFinalize(dest))
        try FileManager.default.copyItem(at: cover, to: folder.appending(path: "第1集.png"))

        try pair.source.share(pair.media)
        let root = try await pair.viewer.page(peer, folder: "", offset: 0)
        #expect(root.items.map(\.name) == ["旅行"])
        #expect(root.backdrop == 1)
        let directory = try #require(root.items.first)
        #expect(directory.folder && directory.episodes == 33)
        let series = try await pair.viewer.preview(peer, id: directory.id)
        #expect(series.duration == 0)
        func checkCover(_ data: Data?) throws {
            let bytes = try #require(data)
            #expect(bytes.starts(with: [0xff, 0xd8, 0xff]) && bytes.count <= 64 * 1024)
            let source = try #require(CGImageSourceCreateWithData(bytes as CFData, nil))
            let pixels = try #require(CGImageSourceCreateImageAtIndex(source, 0, nil))
            #expect(pixels.width == 768 && pixels.height == 432)
        }
        try checkCover(series.image)
        func checkBackdrop(_ id: String) async throws {
            let raw = try #require(try await pair.viewer.backdrop(peer, id: id))
            #expect(DesktopLibrary.validBackdrop(raw))
            let source = try #require(CGImageSourceCreateWithData(raw as CFData, nil))
            let pixels = try #require(CGImageSourceCreateImageAtIndex(source, 0, nil))
            #expect(pixels.width == 960 && pixels.height == 540)
        }
        try await checkBackdrop(directory.id)
        await #expect(throws: PeerFailure.self) { try await pair.viewer.playURL(peer, id: directory.id) }
        let first = try await pair.viewer.page(peer, folder: directory.id, offset: 0)
        #expect(first.total == 33 && first.items.count == 32)
        await #expect(throws: PeerFailure.self) { try await pair.viewer.backdrop(peer, id: directory.id) }
        let last = try await pair.viewer.page(peer, folder: directory.id, offset: 32)
        #expect(last.offset == 32 && last.items.map(\.name) == ["第33集.mp4"])
        let item = try #require(last.items.first)
        let art = try await pair.viewer.preview(peer, id: item.id)
        #expect(art.duration == (ffmpeg == nil ? 0 : 2))
        try checkCover(art.image)
        try await checkBackdrop(item.id)
        await #expect(throws: PeerFailure.self) { try await pair.viewer.playURL(peer, id: directory.id) }
        await #expect(throws: PeerFailure.self) { try await pair.viewer.page(peer, folder: item.id, offset: 0) }
    }

    @Test func remoteBackgroundChecksBothDimensionsAndPayloadBeforeDecoding() throws {
        func make(_ width: Int, _ height: Int, type: UTType = .jpeg) throws -> Data {
            let context = try #require(CGContext(data: nil, width: width, height: height, bitsPerComponent: 8,
                bytesPerRow: 0, space: CGColorSpaceCreateDeviceRGB(), bitmapInfo: CGImageAlphaInfo.noneSkipLast.rawValue))
            let data = NSMutableData()
            let dest = try #require(CGImageDestinationCreateWithData(data, type.identifier as CFString, 1, nil))
            CGImageDestinationAddImage(dest, try #require(context.makeImage()), nil)
            try #require(CGImageDestinationFinalize(dest))
            return data as Data
        }
        let good = try make(1920, 1080)
        #expect(DesktopLibrary.validBackdrop(good))
        #expect(!DesktopLibrary.validBackdrop(good.dropLast(2)))
        #expect(!DesktopLibrary.validBackdrop(good + Data(count: 320 * 1024) + Data([0xff, 0xd9])))
        #expect(try !DesktopLibrary.validBackdrop(make(1921, 8)))
        #expect(try !DesktopLibrary.validBackdrop(make(8, 1081)))
        #expect(try !DesktopLibrary.validBackdrop(make(100, 100, type: .png)))
    }

    @Test func streamsUseReaderScopedIDsAndHonorRangesAndClose() async throws {
        let pair = try Pair()
        defer { pair.close() }
        let peer = try #require(pair.viewerLink.computers.first)
        let video = pair.media.appending(path: "片段.mp4")
        try Data("0123456789".utf8).write(to: video)
        try pair.source.share(pair.media)
        let local = try await pair.source.page(nil, folder: "", offset: 0)
        let localID = try #require(local.items.first?.id)
        let canonicalRoot = try #require(pair.source.root)
        #expect(try await pair.source.playURL(nil, id: localID).path == canonicalRoot.appending(path: video.lastPathComponent).path)
        let remote = try await pair.viewer.page(peer, folder: "", offset: 0)
        let id = try #require(remote.items.first?.id)
        #expect(id != localID)
        await #expect(throws: PeerFailure.self) { try await pair.viewer.playURL(peer, id: localID) }
        await #expect(throws: LibraryError.self) { try await pair.source.playURL(nil, id: id) }
        let url = try await pair.viewer.playURL(peer, id: id)
        try #require(url.host == "127.0.0.1" && url.lastPathComponent == "video.mp4")
        await pair.viewer.close(peer, id: localID)
        var request = URLRequest(url: url)
        request.setValue("bytes=2-5", forHTTPHeaderField: "Range")
        let (data, raw) = try await pair.http.data(for: request)
        let response = try #require(raw as? HTTPURLResponse)
        #expect(response.statusCode == 206)
        #expect(response.value(forHTTPHeaderField: "Content-Range") == "bytes 2-5/10")
        #expect(data == Data("2345".utf8))
        await pair.viewer.close(peer, id: id)
        await pair.expectClosed(url)
    }

    @Test func revocationStopAndReshareRetireOldStreamsAndIDs() async throws {
        let pair = try Pair()
        defer { pair.close() }
        let peer = try #require(pair.viewerLink.computers.first)
        try Data([1, 2, 3]).write(to: pair.media.appending(path: "短片.mp4"))
        try pair.source.share(pair.media)
        func open() async throws -> (String, URL) {
            let list = try await pair.viewer.page(peer, folder: "", offset: 0)
            let id = try #require(list.items.first?.id)
            let url = try await pair.viewer.playURL(peer, id: id)
            try #require(url.host == "127.0.0.1")
            #expect(try await pair.http.data(from: url).0 == Data([1, 2, 3]))
            return (id, url)
        }
        let (id, stream) = try await open()
        pair.sourceLink.setControl(false, for: pair.viewerLink.localID)
        await pair.expectClosed(stream)
        await #expect(throws: PeerFailure.self) { try await pair.viewer.page(peer, folder: "", offset: 0) }
        pair.sourceLink.setControl(true, for: pair.viewerLink.localID)
        pair.viewerLink.discover()
        await #expect(throws: PeerFailure.self) { try await pair.viewer.playURL(peer, id: id) }
        let (nextID, next) = try await open()
        pair.source.stop()
        await pair.expectClosed(next)
        await #expect(throws: PeerFailure.self) { try await pair.viewer.page(peer, folder: "", offset: 0) }
        try pair.source.share(pair.media)
        await #expect(throws: PeerFailure.self) { try await pair.viewer.playURL(peer, id: nextID) }
        let (lastID, last) = try await open()
        #expect(lastID != nextID && lastID != id)
        try pair.source.share(pair.media)
        await pair.expectClosed(last)
        await #expect(throws: PeerFailure.self) { try await pair.viewer.playURL(peer, id: lastID) }
    }
}
