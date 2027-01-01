import SwiftUI
import CastCore

/// A source with an offline peer must never fall through to the local share.
struct LibrarySource: Equatable {
    let device: HomeDevice
    let peer: PeerComputer?

    init(_ device: HomeDevice, peers: [PeerComputer]) throws {
        self.device = device
        if device.id == "local" {
            peer = nil
        } else {
            guard let match = peers.first(where: { "peer:" + $0.id == device.id && $0.address != nil }) else {
                throw PeerFailure("片源电脑已离线，请重新搜索。")
            }
            peer = match
        }
    }
}

struct LibraryPath: Equatable {
    struct Folder: Hashable {
        let id: String
        let name: String
        var offset = 0
        var episodes: Int?
    }

    private(set) var parents: [Folder] = []
    private(set) var current = Folder(id: "", name: "共享视频")
    var refresh = UUID()

    mutating func enter(_ item: CastCore.LibraryItem) {
        guard item.folder, !item.id.isEmpty else { return }
        parents.append(current)
        current = Folder(id: item.id, name: item.name, episodes: item.episodes)
    }

    mutating func up() {
        if let parent = parents.popLast() { current = parent }
    }

    mutating func go(to offset: Int) {
        guard offset >= 0, offset.isMultiple(of: VideoLibrary.pageSize) else { return }
        current.offset = offset
    }
}

struct MoviePreview {
    let image: NSImage?
    let duration: Int
}

extension LibraryPage {
    // Legacy sources may still include torrents. Keep the server's original
    // offsets so filtering never makes a later page unreachable.
    var visibleItems: [CastCore.LibraryItem] {
        items.filter { $0.folder || !$0.name.lowercased().hasSuffix(".torrent") }
    }
}

extension CastCore.LibraryItem {
    var offersPreview: Bool { !folder || episodes != nil }

    var browseAction: String {
        if !folder { return "播放" }
        return (episodes ?? 0) > 0 ? "选集" : "打开"
    }

    @MainActor func badge(duration: Int) -> String? {
        if !folder { return duration > 0 ? CastController.clock(duration) : nil }
        guard let episodes else { return nil }
        return episodes > 0 ? "\(episodes) 集" : "合集"
    }

    var displayTitle: String {
        let title = (name as NSString).deletingPathExtension
        return folder || title.isEmpty ? name : title
    }
}

@MainActor @Observable
final class LibraryBrowser {
    struct Query: Equatable {
        let source: LibrarySource
        let path: LibraryPath
        let localRoot: URL?
    }

    var path = LibraryPath()
    private(set) var page: LibraryPage?
    private(set) var previews: [String: MoviePreview] = [:]
    private(set) var backdrop: NSImage?
    private(set) var problem: String?
    private(set) var loaded: Query?
    private var generation = UUID()

    func reset() {
        generation = UUID()
        path = LibraryPath()
        loaded = nil
        clear()
    }

    private func clear() {
        page = nil
        problem = nil
        previews.removeAll()
        backdrop = nil
    }

    // The sender issues thumbnail grants only for the latest page. Keep one
    // background in memory, independently of the small grid previews.
    private func loadBackdrop(_ query: Query, request: UUID, fetch: (String) async throws -> Data?) async {
        guard generation == request, path == query.path, !Task.isCancelled,
              backdrop == nil, let page, page.backdrop == 1,
              let feature = GalleryContents(page: page, folder: query.path.current).feature,
              let data = try? await fetch(feature.id),
              generation == request, path == query.path, !Task.isCancelled else { return }
        backdrop = NSImage(data: data)
    }

    func read(_ query: Query, page fetch: () async throws -> LibraryPage,
              preview: (String) async throws -> (image: Data?, duration: Int),
              backdrop: (String) async throws -> Data? = { _ in nil }) async {
        let request = UUID()
        generation = request
        if loaded != query || page == nil {
            clear()
            loaded = query
            do {
                let next = try await fetch()
                guard !Task.isCancelled, generation == request, path == query.path else { return }
                guard next.id == query.path.current.id, next.items.count <= VideoLibrary.pageSize,
                      Set(next.items.map(\.id)).count == next.items.count, next.offset >= 0,
                      next.offset <= next.total, next.offset.isMultiple(of: VideoLibrary.pageSize),
                      next.items.count <= next.total - next.offset else { throw LibraryError.invalid }
                page = next
            } catch {
                guard generation == request, !Task.isCancelled else { return }
                problem = error.localizedDescription
                return
            }
        }
        async let background: Void = loadBackdrop(query, request: request, fetch: backdrop)
        for item in page?.visibleItems ?? [] where item.offersPreview && previews[item.id] == nil {
            guard generation == request, path == query.path, !Task.isCancelled else { return }
            guard let result = try? await preview(item.id) else { continue }
            guard generation == request, path == query.path, !Task.isCancelled else { return }
            previews[item.id] = MoviePreview(image: result.image.flatMap(NSImage.init(data:)),
                                            duration: item.folder ? 0 : max(0, result.duration))
        }
        await background
    }
}
