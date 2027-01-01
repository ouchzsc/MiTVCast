import CastCore
import Foundation
import Observation

struct OnlineSource: Identifiable, Equatable, Codable {
    let id: UUID
    let name: String
    let url: URL
}

/// Keep subscription addresses separate from the shared library and discovery
/// settings. Never persist search terms, provider results or temporary streams.
struct OnlineSourceStore {
    let file: URL
    static var directory: URL {
        URL.applicationSupportDirectory.appending(path: "MiTVCast/Online", directoryHint: .isDirectory)
    }

    init(kind: OnlineKind, directory: URL) {
        file = directory.appendingPathComponent(kind.rawValue + ".json")
    }

    func read() throws -> [OnlineSource] {
        guard FileManager.default.fileExists(atPath: file.path) else { return [] }
        let values = try file.resourceValues(forKeys: [.isRegularFileKey, .isSymbolicLinkKey, .fileSizeKey])
        guard values.isRegularFile == true, values.isSymbolicLink == false, (values.fileSize ?? 0) < 1024 * 1024
        else { throw OnlineError.storage }
        let sources = try JSONDecoder().decode([OnlineSource].self, from: Data(contentsOf: file))
        guard sources.count <= 64, Set(sources.map(\.id)).count == sources.count,
              sources.allSatisfy({ OnlineAddress.resolve($0.url.absoluteString) == $0.url && !$0.name.isEmpty })
        else { throw OnlineError.storage }
        return sources
    }

    func write(_ sources: [OnlineSource]) throws {
        let directory = file.deletingLastPathComponent()
        let manager = FileManager.default
        do {
            try manager.createDirectory(at: directory, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
            guard directory.standardizedFileURL == directory.resolvingSymlinksInPath() else { throw OnlineError.storage }
            let data = try JSONEncoder().encode(sources)
            let temp = directory.appendingPathComponent(UUID().uuidString)
            guard manager.createFile(atPath: temp.path, contents: data, attributes: [.posixPermissions: 0o600]) else {
                throw OnlineError.storage
            }
            defer { try? manager.removeItem(at: temp) }
            guard rename(temp.path, file.path) == 0 else { throw OnlineError.storage }
        } catch { throw OnlineError.storage }
    }
}

@MainActor @Observable
final class OnlineLibraryModel {
    typealias Loader = @Sendable (URL, OnlineKind) async throws -> OnlinePage
    struct Screen {
        var page = OnlinePage()
        var site: OnlineSite?
        var number = 1
        var query = ""
        var group = ""
        var filter = ""
        var title = ""
        var detail: OnlineItem?
    }
    private let store: OnlineSourceStore
    private let load: Loader
    let kind: OnlineKind
    private(set) var sources = [OnlineSource]()
    private(set) var selected: OnlineSource?
    private(set) var loading = false
    private(set) var failure: OnlineError?
    private(set) var storageError = false
    var screen = Screen()
    private(set) var parents = [Screen]()
    @ObservationIgnored private var pending: Task<Void, Never>?
    @ObservationIgnored private var revision = 0
    var playing: OnlineItem?

    init(kind: OnlineKind, directory: URL = OnlineSourceStore.directory,
         load: @escaping Loader = { try await OnlineRequest.load($0, kind: $1) }) {
        self.kind = kind
        self.store = OnlineSourceStore(kind: kind, directory: directory)
        self.load = load
        do { sources = try store.read() } catch { storageError = true }
    }

    func open() {
        if selected == nil, let first = sources.first { select(first) }
    }

    func save(id: UUID? = nil, name: String, address: String) throws {
        guard !storageError else { throw OnlineError.storage }
        guard let url = OnlineAddress.resolve(address), let host = url.host else { throw OnlineError.invalidURL }
        guard kind != .live || url.pathExtension.lowercased() != "mp4" else { throw OnlineError.unsupported }
        guard !sources.contains(where: { $0.id != id && $0.url == url }) else { throw OnlineError.duplicate }
        guard id != nil || sources.count < 64 else { throw OnlineError.sourceLimit }
        let clean = name.trimmingCharacters(in: .whitespacesAndNewlines).prefix(64)
        let source = OnlineSource(id: id ?? UUID(), name: clean.isEmpty ? host : String(clean), url: url)
        var updated = sources
        if let id {
            guard let index = sources.firstIndex(where: { $0.id == id }) else { throw OnlineError.storage }
            updated[index] = source
        } else {
            updated.append(source)
        }
        try store.write(updated)
        sources = updated
        select(source)
    }

    func remove(_ source: OnlineSource) throws {
        let updated = sources.filter { $0.id != source.id }
        try store.write(updated)
        sources = updated
        guard selected == source else { return }
        cancel()
        selected = nil
        screen = Screen()
        failure = nil
        parents = []
        open()
    }

    func select(_ source: OnlineSource) {
        guard sources.contains(source) else { return }
        selected = source
        parents = []
        screen = Screen(title: source.name)
        reload()
    }

    func enter(_ site: OnlineSite) {
        guard parents.isEmpty, screen.page.sites.contains(site) else { return }
        parents.append(screen)
        screen = Screen(site: site, title: site.name)
        reload()
    }

    var remoteSearch: Bool { screen.site != nil && screen.detail == nil }
    var visibleItems: [OnlineItem] {
        let term = remoteSearch ? "" : screen.filter.trimmingCharacters(in: .whitespacesAndNewlines)
        return screen.page.items.filter {
            (screen.group.isEmpty || $0.group == screen.group) &&
                (term.isEmpty || $0.title.localizedCaseInsensitiveContains(term))
        }
    }

    func switchChannel(_ direction: Int) {
        guard kind == .live, let playing else { return }
        let channels = visibleItems
        guard channels.count > 1, let current = channels.firstIndex(of: playing) else { return }
        choose(channels[(current + (direction < 0 ? -1 : 1) + channels.count) % channels.count])
    }

    func choose(_ item: OnlineItem) {
        guard !loading, screen.page.items.contains(item) else { return }
        if let url = item.url, OnlineAddress.isMedia(url, kind: kind) {
            playing = item
        } else if let site = screen.site, screen.detail == nil, item.detailID != nil {
            parents.append(screen)
            screen = Screen(site: site, title: item.title, detail: item)
            reload()
        }
    }

    func back() {
        cancel()
        failure = nil
        screen = parents.popLast() ?? Screen()
    }

    func search(_ term: String, page: Int = 1) {
        guard screen.site != nil, screen.detail == nil else { return }
        screen.filter = term
        screen.query = term
        screen.group = ""
        screen.number = page
        reload()
    }

    func cancel() {
        revision += 1
        pending?.cancel()
        pending = nil
        loading = false
        playing = nil
    }

    func reload() {
        guard let source = selected else { return }
        cancel()
        failure = nil
        screen.group = ""
        screen.page = OnlinePage()
        if screen.site == nil && OnlineAddress.isMedia(source.url, kind: kind) {
            screen.page = OnlinePage(items: [OnlineItem(id: "direct", title: source.name, url: source.url)])
            return
        }
        let token = revision, request = screen
        loading = true
        pending = Task { [weak self, load, kind] in
            do {
                let url = try request.site.map {
                    try OnlineCatalog.query($0, page: request.number, search: request.query, detailID: request.detail?.detailID)
                } ?? source.url
                let page = try await load(url, kind)
                guard let self, self.revision == token else { return }
                guard !page.items.isEmpty || (request.site == nil && !page.sites.isEmpty) else {
                    throw OnlineError.empty
                }
                self.screen.page = page
                if request.site == nil, page.items.contains(where: { $0.detailID != nil }) {
                    self.screen.site = OnlineSite(id: source.id.uuidString, name: source.name, api: source.url)
                }
                self.loading = false
            } catch {
                guard let self, self.revision == token else { return }
                self.failure = error as? OnlineError ?? .network
                self.loading = false
            }
        }
    }
}
