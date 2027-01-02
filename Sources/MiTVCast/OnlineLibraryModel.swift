import CastCore
import Foundation
import Observation

@MainActor @Observable
final class OnlineLibraryModel {
    typealias Loader = @Sendable (URL, OnlineKind) async throws -> OnlinePage
    typealias Checker = @Sendable (URL) async -> OnlineHealth
    struct Screen {
        var page = OnlinePage()
        var site: OnlineSite?
        var number = 1
        var query = ""
        var group = ""
        var filter = ""
        var title = ""
        var detail: OnlineItem?
        var unavailable: Set<URL> = []
        var showsUnavailable = false
        var uncheckedCount = 0
        var checkedCount = 0
        func isUnavailable(_ item: OnlineItem) -> Bool {
            item.url.map(unavailable.contains) ?? false
        }
        var unavailableCount: Int {
            unavailable.isEmpty ? 0 : page.items.filter(isUnavailable).count
        }
    }
    private let store: OnlineSourceStore
    private let load: Loader
    private let check: Checker
    private(set) var checkingTotal = 0
    private(set) var importing = false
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
         load: @escaping Loader = { try await OnlineRequest.load($0, kind: $1) },
         check: @escaping Checker = { await OnlineProbe.check($0) }) {
        self.kind = kind
        self.store = OnlineSourceStore(kind: kind, directory: directory)
        self.load = load
        self.check = check
        do { sources = try store.read() } catch { storageError = true }
    }

    func open() {
        if selected == nil, let first = sources.first { select(first) }
        else if selected != nil, !loading, failure == nil, screen.page.items.isEmpty, screen.page.sites.isEmpty {
            loadCurrent()
        }
    }

    func save(id: UUID? = nil, name: String, address: String) throws {
        guard !storageError, !importing else { throw OnlineError.storage }
        guard let url = OnlineAddress.resolve(address), let host = url.host else { throw OnlineError.invalidURL }
        guard kind != .live || url.pathExtension.lowercased() != "mp4" else { throw OnlineError.unsupported }
        guard !sources.contains(where: { $0.id != id && $0.url == url }) else { throw OnlineError.duplicate }
        guard id != nil || sources.count < 64 else { throw OnlineError.sourceLimit }
        let clean = name.trimmingCharacters(in: .whitespacesAndNewlines).prefix(64)
        let source = OnlineSource(id: id ?? UUID(), name: clean.isEmpty ? host : String(clean), url: url)
        var updated = sources
        if let id {
            guard let index = sources.firstIndex(where: { $0.id == id }), !sources[index].isLocal else { throw OnlineError.storage }
            updated[index] = source
        } else {
            updated.append(source)
        }
        try store.write(updated)
        sources = updated
        select(source)
    }

    func importPlaylist(_ file: URL, replacing source: OnlineSource? = nil) async throws {
        guard !storageError, !importing else { throw OnlineError.storage }
        if let source { guard source.isLocal, sources.contains(source) else { throw OnlineError.storage } }
        importing = true
        defer { importing = false }
        let name = source?.name ?? file.deletingPathExtension().lastPathComponent
        let imported = try await Task.detached(priority: .userInitiated) { [store] in
            let access = file.startAccessingSecurityScopedResource()
            defer { if access { file.stopAccessingSecurityScopedResource() } }
            return try store.importPlaylist(file, name: name, replacing: source?.id)
        }.value
        sources = try store.read()
        select(imported)
    }

    func remove(_ source: OnlineSource) throws {
        guard !storageError, !importing, sources.contains(source) else { throw OnlineError.storage }
        let updated = sources.filter { $0.id != source.id }
        try store.write(updated)
        sources = updated
        if source.isLocal { store.removePlaylist(source) }
        guard selected == source else { return }
        cancel()
        selected = nil
        screen = Screen()
        failure = nil
        parents = []
        open()
    }

    func select(_ source: OnlineSource, refreshing: Bool = false) {
        guard sources.contains(source) else { return }
        selected = source
        parents = []
        screen = Screen(title: source.name)
        loadCurrent(refreshing: refreshing)
    }

    func enter(_ site: OnlineSite) {
        guard parents.isEmpty, screen.page.sites.contains(site) else { return }
        parents.append(screen)
        screen = Screen(site: site, title: site.name)
        loadCurrent()
    }

    var remoteSearch: Bool { screen.site != nil && screen.detail == nil }
    var visibleItems: [OnlineItem] {
        let term = remoteSearch ? "" : screen.filter.trimmingCharacters(in: .whitespacesAndNewlines)
        return screen.page.items.filter {
            (screen.showsUnavailable || !screen.isUnavailable($0)) &&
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
            cancel()
            playing = item
        } else if let site = screen.site, screen.detail == nil, item.detailID != nil {
            parents.append(screen)
            screen = Screen(site: site, title: item.title, detail: item)
            loadCurrent()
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
        loadCurrent()
    }

    func cancel() {
        revision += 1
        pending?.cancel()
        pending = nil
        checkingTotal = 0
        loading = false
        playing = nil
    }

    func reload() {
        loadCurrent(refreshing: true)
    }

    private func loadCurrent(refreshing: Bool = false) {
        guard let source = selected else { return }
        cancel()
        failure = nil
        screen.unavailable = []
        screen.showsUnavailable = false
        screen.checkedCount = 0
        screen.uncheckedCount = 0
        if !refreshing { screen.group = "" }
        screen.page = OnlinePage()
        if screen.site == nil && OnlineAddress.isMedia(source.url, kind: kind) {
            screen.page = OnlinePage(items: [OnlineItem(id: "direct", title: source.name, url: source.url)])
            if refreshing { checkCurrentPage() }
            return
        }
        let token = revision, request = screen
        loading = true
        pending = Task { [weak self, load, kind, store] in
            do {
                let page: OnlinePage
                if source.isLocal {
                    page = try await Task.detached(priority: .userInitiated) {
                        try store.loadPlaylist(source)
                    }.value
                } else {
                    let url = try request.site.map {
                        try OnlineCatalog.query($0, page: request.number, search: request.query, detailID: request.detail?.detailID)
                    } ?? source.url
                    page = try await load(url, kind)
                }
                guard let self, self.revision == token else { return }
                guard !page.items.isEmpty || (request.site == nil && !page.sites.isEmpty) else {
                    throw OnlineError.empty
                }
                if !page.items.contains(where: { $0.group == self.screen.group }) { self.screen.group = "" }
                self.screen.page = page
                if request.site == nil, page.items.contains(where: { $0.detailID != nil }) {
                    self.screen.site = OnlineSite(id: source.id.uuidString, name: source.name, api: source.url)
                }
                self.loading = false
                if refreshing { self.checkCurrentPage() }
            } catch {
                guard let self, self.revision == token else { return }
                self.failure = error as? OnlineError ?? .network
                self.loading = false
            }
        }
    }

    /// Probe only direct links from an explicit refresh. The catalog is
    /// already interactive while requests run. A navigation invalidates both
    /// pending network work and any results that might arrive after it.
    private func checkCurrentPage() {
        var seen = Set<URL>()
        let urls = screen.page.items.compactMap(\.url).filter { seen.insert($0).inserted }
        guard !urls.isEmpty else { return }
        checkingTotal = urls.count
        let token = revision
        pending = Task { [weak self, check] in
            await withTaskGroup(of: (URL, OnlineHealth).self) { group in
                var requests = urls.makeIterator()
                func enqueue() {
                    guard !Task.isCancelled, let url = requests.next() else { return }
                    group.addTask { (url, await check(url)) }
                }
                for _ in 0..<min(4, urls.count) { enqueue() }
                var failed = Set<URL>()
                var completed = 0, unknown = 0
                let clock = ContinuousClock()
                var publish = clock.now
                while let (url, health) = await group.next() {
                    guard !Task.isCancelled, let self, self.revision == token else {
                        group.cancelAll()
                        return
                    }
                    if health == .unavailable { failed.insert(url) }
                    if health == .unknown { unknown += 1 }
                    completed += 1
                    // Avoid rebuilding a long grid on every fast failure.
                    if completed == urls.count || clock.now >= publish {
                        self.screen.unavailable = failed
                        self.screen.checkedCount = completed
                        self.screen.uncheckedCount = unknown
                        publish = clock.now.advanced(by: .milliseconds(200))
                    }
                    enqueue()
                }
            }
            guard let self, self.revision == token else { return }
            self.checkingTotal = 0
        }
    }
}
