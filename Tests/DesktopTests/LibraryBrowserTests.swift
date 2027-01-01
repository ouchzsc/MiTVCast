import DeviceArtwork
import AppKit
import Testing
@testable import CastCore
@testable import MiTVCast

@MainActor
struct LibraryBrowserTests {
    private let local = HomeDevice(id: "local", name: "书房", subtitle: "macOS", kind: .mac)
    private let folder = CastCore.LibraryItem(id: "folder", name: "第一季.2026", folder: true, size: 0)
    private let movie = CastCore.LibraryItem(id: "movie", name: "星空.S01E02.MKV", folder: false, size: 8)

    private func query(_ browser: LibraryBrowser, root: String = "one") throws -> LibraryBrowser.Query {
        try .init(source: LibrarySource(local, peers: []), path: browser.path,
                  localRoot: URL(fileURLWithPath: "/tmp/" + root, isDirectory: true))
    }

    private func page(_ items: [CastCore.LibraryItem]) -> LibraryPage {
        .init(id: "", offset: 0, total: items.count, items: items)
    }

    @Test func onlyLocalDeviceMayUseTheLocalLibrary() throws {
        func peer(_ id: String, _ address: String?) -> PeerComputer {
            PeerComputer(id: id, name: local.name, platform: "Mac", address: address,
                         allowsControl: true, allowsUpdates: false, canControl: true, canUpdate: false)
        }
        let original = peer("a", "192.0.2.1")
        let device = HomeDevice(id: "peer:a", name: local.name, subtitle: "macOS", kind: .mac)
        #expect(try LibrarySource(local, peers: [original]).peer == nil)
        #expect(try LibrarySource(device, peers: [original]).peer == original)
        let replacements = [peer("a", nil), peer("b", original.address)]
        #expect(throws: PeerFailure.self) { try LibrarySource(device, peers: replacements) }
        #expect(throws: PeerFailure.self) { try LibrarySource(device, peers: []) }
    }

    @Test func nestedFoldersRestoreOffsetsAndKeepDottedNames() {
        #expect(movie.displayTitle == "星空.S01E02")
        #expect(folder.displayTitle == folder.name)
        var path = LibraryPath()
        let size = VideoLibrary.pageSize
        path.go(to: size)
        path.go(to: -size)
        path.go(to: size + 1)
        path.enter(movie)
        #expect(path.current.id == "" && path.current.offset == size)
        path.enter(folder)
        path.go(to: 2 * size)
        path.enter(.init(id: "inner", name: "花絮", folder: true, size: 0))
        #expect(path.current.offset == 0)
        path.up()
        #expect(path.current.id == folder.id && path.current.offset == 2 * size)
        path.up()
        #expect(path.current.id == "" && path.current.offset == size && path.parents.isEmpty)
    }

    @Test func refreshInvalidatesCachedPageAndOnlyRequestsMoviePreviews() async throws {
        let browser = LibraryBrowser()
        var loads = 0, requests = [String]()
        for pass in 1...3 {
            if pass == 3 { browser.path.refresh = UUID() }
            await browser.read(try query(browser), page: {
                loads += 1
                return page([folder, movie])
            }, preview: { id in
                requests.append(id)
                return (nil, pass)
            })
        }
        #expect(loads == 2)
        #expect(requests == [movie.id, movie.id])
        #expect(browser.previews[movie.id]?.duration == 3)
    }

    @Test func onlyVisibleFeatureOnANegotiatedPageLoadsAFullSizeImage() async throws {
        let browser = LibraryBrowser()
        let other = CastCore.LibraryItem(id: "other", name: "Other.mp4", folder: false, size: 1)
        var requests = [String]()
        var listing = page([folder, movie, other])
        for pass in 0...2 {
            if pass == 1 {
                listing.backdrop = 1
                browser.path.refresh = UUID()
            }
            await browser.read(try query(browser), page: { listing }, preview: { _ in (nil, 38) },
                               backdrop: { requests.append($0); return DeviceArtwork.mac.data })
            #expect(requests == (pass == 0 ? [] : [movie.id]))
            #expect(browser.previews[movie.id]?.duration == 38)
            #expect((browser.backdrop != nil) == (pass > 0))
        }
        browser.path.enter(.init(id: folder.id, name: "第一季", folder: true, size: 0, episodes: 1))
        await browser.read(try query(browser), page: {
            LibraryPage(id: folder.id, offset: 0, total: 1, items: [movie], backdrop: 1)
        }, preview: { _ in (nil, 10) }, backdrop: { _ in Issue.record(); return nil })
        #expect(browser.backdrop == nil)
    }

    @Test func refreshDiscardsAnOutstandingBackgroundAndKeepsOrdinaryPreviews() async throws {
        let browser = LibraryBrowser()
        let first = try query(browser), second = try query(browser, root: "two")
        var listing = page([movie])
        listing.backdrop = 1
        await browser.read(first, page: { listing }, preview: { _ in (nil, 1) }, backdrop: { _ in
            await browser.read(second, page: { listing }, preview: { _ in (DeviceArtwork.mac.data, 2) },
                               backdrop: { _ in throw LibraryError.unavailable })
            return DeviceArtwork.mac.data
        })
        #expect(browser.loaded == second && browser.backdrop == nil)
        #expect(browser.previews[movie.id]?.duration == 2)
        #expect(browser.previews[movie.id]?.image?.isValid == true)
    }

    @Test func canceledPageCanRetryAndRejectsDuplicateIdentifiers() async throws {
        let browser = LibraryBrowser()
        let request = try query(browser)
        await Task { @MainActor in
            await browser.read(request, page: {
                withUnsafeCurrentTask { $0?.cancel() }
                return page([movie])
            }, preview: { _ in (nil, 1) })
        }.value
        #expect(browser.page == nil && browser.problem == nil)
        await browser.read(request, page: { page([movie, movie]) }, preview: { _ in (nil, 2) })
        #expect(browser.page == nil && browser.problem != nil && browser.previews.isEmpty)
        await browser.read(request, page: { page([movie]) }, preview: { _ in (nil, 3) })
        #expect(browser.problem == nil && browser.previews[movie.id]?.duration == 3)
    }

    @Test func stalePageAndPreviewCannotReplaceNewShareAtSamePath() async throws {
        let browser = LibraryBrowser()
        let first = try query(browser), second = try query(browser, root: "two")
        // Complete the replacement read inside the older callback to force the late reply.
        await browser.read(first, page: {
            await browser.read(second, page: { page([folder]) }, preview: { _ in (nil, 0) })
            return page([movie])
        }, preview: { _ in (nil, 1) })
        #expect(browser.page == page([folder]) && browser.previews.isEmpty)
        await browser.read(first, page: { page([movie]) }, preview: { _ in
            await browser.read(second, page: { page([movie]) }, preview: { _ in (nil, 42) })
            return (nil, 5)
        })
        #expect(browser.loaded == second && browser.previews[movie.id]?.duration == 42)
        browser.reset()
        #expect(browser.loaded == nil && browser.page == nil && browser.previews.isEmpty)
    }

    @Test func localFolderPlaysWithoutSharingOrDiscoveryAndCanBeReselected() async throws {
        let files = FileManager.default, key = UUID().uuidString
        let root = files.temporaryDirectory.appendingPathComponent(key, isDirectory: true)
        try files.createDirectory(at: root, withIntermediateDirectories: false)
        defer { try? files.removeItem(at: root) }
        let defaults = try #require(UserDefaults(suiteName: key))
        defer { defaults.removePersistentDomain(forName: key) }
        let link = PeerControl(file: root.appendingPathComponent("peer.json"), name: "Test")
        let device = try #require(HomeDevice.list(localName: link.name, peers: [], televisions: []).first)
        let source = try LibrarySource(device, peers: [])
        let library = DesktopLibrary(defaults: defaults, link: link)
        #expect(!link.enabled && library.localRoot == nil)
        let folder = root.appending(path: "Movies")
        try files.createDirectory(at: folder, withIntermediateDirectories: false)
        try Data([1, 2, 3]).write(to: folder.appending(path: "Test.mp4"))
        try library.selectLocalFolder(folder)
        #expect(throws: LibraryError.self) { try library.selectLocalFolder(root.appending(path: "Missing")) }
        #expect(library.hasLocalSelection && library.root == nil)
        let page = try await library.page(source.peer, folder: "", offset: 0)
        let movie = try #require(page.items.first)
        let viewing = LibraryViewing()
        await viewing.play(MovieChoice(source: source, item: movie, preview: nil), on: library)
        #expect(viewing.local?.url == library.localRoot?.appending(path: "Test.mp4"))
        #expect(viewing.local?.url.isFileURL == true && viewing.television == nil)
        #expect(!link.enabled && defaults.data(forKey: "MiTVCast.desktopLibrary.v1") == nil)
        #expect(defaults.data(forKey: "MiTVCast.videoLibrary") == nil)
        viewing.close(library)

        // An unrelated folder created at the previous path is not the user's selection.
        try files.removeItem(at: folder)
        try files.createDirectory(at: folder, withIntermediateDirectories: false)
        let restored = DesktopLibrary(defaults: defaults, link: link)
        #expect(restored.localRoot == nil)
        try restored.selectLocalFolder(folder)
        #expect(try await restored.page(nil, folder: "", offset: 0).items.isEmpty)
    }

    @Test func isolatedShareResolvesCoverAndRevokesPlaybackWhenStopped() async throws {
        let files = FileManager.default, key = UUID().uuidString
        let root = files.temporaryDirectory.appendingPathComponent(key, isDirectory: true)
        try files.createDirectory(at: root, withIntermediateDirectories: false)
        defer { try? files.removeItem(at: root) }
        let defaults = try #require(UserDefaults(suiteName: key))
        defer { defaults.removePersistentDomain(forName: key) }
        let link = PeerControl(file: root.appendingPathComponent("peer.json"), name: "Test")
        let library = DesktopLibrary(defaults: defaults, link: link)
        try Data("fixture".utf8).write(to: root.appendingPathComponent("Test.mp4"))
        try DeviceArtwork.mac.data.write(to: root.appendingPathComponent("Test.png"))
        try library.share(root)
        let browser = LibraryBrowser()
        let request = LibraryBrowser.Query(source: try LibrarySource(local, peers: []),
                                           path: browser.path, localRoot: library.root)
        await browser.read(request, page: {
            try await library.page(nil, folder: "", offset: 0)
        }, preview: { try await library.preview(nil, id: $0) },
           backdrop: { try await library.backdrop(nil, id: $0) })
        #expect(browser.backdrop?.isValid == true)
        let item = try #require(browser.page?.items.first)
        #expect(browser.page?.total == 1 && item.displayTitle == "Test")
        #expect(browser.previews[item.id]?.image?.isValid == true)
        let url = try await library.playURL(nil, id: item.id)
        #expect(url == library.root?.appendingPathComponent("Test.mp4"))
        library.stop()
        await #expect(throws: LibraryError.self) { try await library.playURL(nil, id: item.id) }
    }
}
