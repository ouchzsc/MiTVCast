import CastCore
import Foundation
import Observation

enum VodTab: Hashable {
    case home, category(VodSection), search, mine
}

@MainActor @Observable
final class VodBrowser {
    let catalog: VodCatalog
    let sources: [OnlineSource]
    static let shelves: [VodSection] = [.movie, .series, .anime, .variety, .short, .documentary]
    var tab = VodTab.home
    var featured: VodTitle?
    var detail: VodTitle?
    var autoplay = false
    var rows = [VodSection: [VodTitle]]()
    var failed = Set<VodSection>()
    var loadingHome = false
    var search = ""
    var genre = ""
    var year: Int?
    var area = ""
    var newest = false
    var query = VodQuery()
    var genres = [String]()
    var results = [VodTitle]()
    var loading = false
    var more = false
    var message: String?
    var partial = false
    var revision = 0
    @ObservationIgnored private var request: Task<Void, Never>?
    @ObservationIgnored private var homeTask: Task<Void, Never>?

    init(sources: [OnlineSource]) {
        self.sources = sources
        catalog = VodCatalog(sources: sources)
    }

    /// A shelf is a preview of recent updates. Prefer entries with a usable
    /// poster and synopsis, without losing sparse catalogs or reordering dates.
    static func preview(_ recent: [VodTitle]) -> [VodTitle] {
        let illustrated = recent.filter { $0.poster != nil && $0.overview.count >= 20 }
        return Array((illustrated.count >= 6 ? illustrated : recent).prefix(18))
    }

    func home(refresh: Bool = false) {
        guard !sources.isEmpty, refresh || rows.isEmpty && !loadingHome else { return }
        homeTask?.cancel()
        loadingHome = true
        failed = []
        if refresh { rows = [:]; featured = nil }
        homeTask = Task { [weak self, catalog] in
            for section in Self.shelves {
                guard !Task.isCancelled else { return }
                let page = try? await catalog.home(section)
                guard !Task.isCancelled, let self else { return }
                guard let page else {
                    self.failed.insert(section)
                    continue
                }
                if page.failed > 0 { self.failed.insert(section) }
                if !page.items.isEmpty {
                    let titles = Self.preview(page.items)
                    self.rows[section] = titles
                    if self.featured == nil {
                        self.featured = titles.first { $0.poster != nil && $0.overview.count >= 20 } ?? titles.first
                    }
                }
            }
            self?.loadingHome = false
        }
    }

    func change(_ next: VodTab) {
        request?.cancel()
        tab = next
        loading = false
        search = ""
        genre = ""
        year = nil
        area = ""
        newest = next == .category(.sport)
        genres = []
        results = []
        message = nil
        more = false
        partial = false
        if case .category = next { filter() }
    }

    func filter() {
        switch tab {
        case .category(let section):
            query = VodQuery(section: section, genre: genre, year: year, newest: newest, area: area)
        case .search:
            let term = search.trimmingCharacters(in: .whitespacesAndNewlines)
            guard !term.isEmpty else { return }
            query = VodQuery(search: term, newest: true)
        default: return
        }
        load(reset: true)
    }

    func load(reset: Bool) {
        guard reset || more && !loading else { return }
        request?.cancel()
        if reset { results = []; more = false; partial = false; revision += 1 }
        loading = true
        message = nil
        request = Task { [weak self, catalog, query, tab] in
            guard !Task.isCancelled else { return }
            if case let .category(section) = tab {
                let list = await catalog.genres(section)
                if Task.isCancelled { return }
                self?.genres = list
            }
            do {
                let page = try await catalog.page(query, reset: reset)
                guard !Task.isCancelled, let self else { return }
                self.results = page.items
                self.more = page.hasMore
                self.partial = page.failed > 0
            } catch {
                guard !Task.isCancelled else { return }
                self?.message = (error as? OnlineError)?.localizedDescription ?? OnlineError.network.localizedDescription
            }
            self?.loading = false
        }
    }

    func show(_ item: VodTitle, play: Bool = false) {
        autoplay = play
        detail = item
    }

    func cancel() {
        request?.cancel()
        homeTask?.cancel()
        loadingHome = false
    }
}

struct VodLine: Identifiable {
    struct Key: Hashable {
        let variant: VodVariant
        let group: String
    }
    let id: Key
    let name: String
    let episodes: [OnlineItem]

    static func lines(for variant: VodVariant, name: String, items: [OnlineItem]) -> [Self] {
        var groups = [String: [OnlineItem]](), seen = Set<URL>(), order = [String]()
        for item in items {
            guard let url = item.url, OnlineAddress.isMedia(url, kind: .vod), seen.insert(url).inserted else { continue }
            if groups[item.group] == nil { order.append(item.group) }
            groups[item.group, default: []].append(item)
        }
        return order.map { group in
            let caption = order.count > 1 ? name + " · " + group : name
            return Self(id: Key(variant: variant, group: group), name: caption, episodes: groups[group] ?? [])
        }
    }

    func resume(_ progress: VodBookmark.Progress?, episode: OnlineItem) -> Double {
        guard let progress, !progress.episode.isEmpty, progress.episode == episode.title,
              progress.variant == id.variant else { return 0 }
        return progress.elapsed
    }
}

@MainActor @Observable
final class VodDetails {
    typealias Fetch = @Sendable (URL) async throws -> OnlinePage
    private(set) var item: VodTitle
    private(set) var lines = [VodLine]()
    private(set) var loading = true
    private(set) var failed = 0
    var selection: VodLine.Key?
    var line: VodLine? { lines.first { $0.id == selection } ?? lines.first }

    init(_ title: VodTitle) { item = title }

    func load(sources: [OnlineSource], progress: VodBookmark.Progress?,
              enrich: (VodTitle) async -> VodTitle,
              fetch: @escaping Fetch = { try await OnlineRequest.load($0, kind: .vod) }) async {
        loading = true
        failed = 0
        let title = await enrich(item)
        guard !Task.isCancelled else { return }
        item = title
        let jobs = title.variants.compactMap { variant -> (VodVariant, OnlineSource)? in
            guard let source = sources.first(where: { $0.id == variant.sourceID }) else { return nil }
            return (variant, source)
        }
        var bySource = [Int: [VodLine]]()
        await withTaskGroup(of: (Int, [VodLine]).self) { group in
            func add(_ index: Int) {
                let (variant, source) = jobs[index]
                group.addTask {
                    let site = OnlineSite(id: source.id.uuidString, name: source.name, api: source.url)
                    guard !Task.isCancelled,
                          let url = try? OnlineCatalog.query(site, detailID: variant.detailID),
                          let page = try? await fetch(url) else { return (index, []) }
                    return (index, VodLine.lines(for: variant, name: source.name, items: page.items))
                }
            }
            for index in 0..<min(4, jobs.count) { add(index) }
            var next = min(4, jobs.count)
            for await (index, found) in group {
                guard !Task.isCancelled else { return }
                bySource[index] = found
                if next < jobs.count { add(next); next += 1 }
            }
        }
        guard !Task.isCancelled else { return }
        var known = [UUID: Set<[URL]>]()
        lines = jobs.indices.flatMap { bySource[$0] ?? [] }.filter {
            known[$0.id.variant.sourceID, default: []].insert($0.episodes.compactMap(\.url)).inserted
        }
        failed = jobs.count - bySource.values.filter { !$0.isEmpty }.count
        selection = lines.first(where: { $0.id.variant == progress?.variant })?.id ?? lines.first?.id
        loading = false
    }
}
