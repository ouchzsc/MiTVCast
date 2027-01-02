import CastCore
import Foundation

struct VodQuery: Hashable, Sendable {
    var section: VodSection?
    var genre = ""
    var year: Int?
    var search = ""
    var newest = false
    var area = ""

    var byYear: Bool { !newest && year == nil && search.isEmpty && section != nil }

    /// The provider's area filter matches substrings. Short spellings also
    /// cover older entries that omit the country prefix.
    var areaTerm: String {
        switch area {
        case "中国大陆", "中国香港", "中国台湾": return String(area.dropFirst(2))
        default: return area
        }
    }
}

struct VodBatch: Sendable {
    var items: [VodTitle]
    var hasMore: Bool
    var failed: Int
}

/// The two catalogs use different classification IDs and pagination. Keep
/// independent cursors for each leaf; never treat a provider's page number
/// as a global page number, or request a whole library to build an index.
actor VodCatalog {
    typealias Loader = @Sendable (URL) async throws -> Data
    private let sources: [OnlineSource]
    private let load: Loader
    private let currentYear: Int
    private typealias Directory = [UUID: [VodGenre]]
    private var directory: Task<Directory, Never>?
    private var fetchedAt = Date.distantPast

    private struct Feed {
        var source: OnlineSource
        var genre: VodGenre?
        var page = 1
        var detailID: String?

        func url(query: VodQuery, discovery: Bool = false) throws -> URL {
            let site = OnlineSite(id: source.id.uuidString, name: source.name, api: source.url)
            let base = try OnlineCatalog.query(site, page: page, search: query.search, detailID: detailID)
            if detailID != nil { return base }
            guard var parts = URLComponents(url: base, resolvingAgainstBaseURL: false),
                  query.area.utf8.count <= 128 else { throw OnlineError.invalidURL }
            var items = (parts.percentEncodedQueryItems ?? []).filter {
                !["t", "year", "area", "ac"].contains(($0.name.removingPercentEncoding ?? $0.name).lowercased())
            }
            items.append(URLQueryItem(name: "ac", value: discovery ? "list" : "detail"))
            if let genre { items.append(URLQueryItem(name: "t", value: String(genre.id))) }
            if let year = query.year { items.append(URLQueryItem(name: "year", value: String(year))) }
            if !query.area.isEmpty {
                let escaped = query.areaTerm.addingPercentEncoding(withAllowedCharacters: .alphanumerics)
                items.append(URLQueryItem(name: "area", value: escaped))
            }
            parts.percentEncodedQueryItems = items
            guard let url = parts.url, OnlineAddress.resolve(url.absoluteString) != nil else { throw OnlineError.invalidURL }
            return url
        }
    }

    private struct Cursor {
        let query: VodQuery
        let initial: [Feed]
        var remaining: [Feed]
        var year: Int?
        var items = [VodTitle]()
        var failures: Set<UUID>
        var more: Bool { !remaining.isEmpty }
    }

    private var revision = 0
    private var cursor: Cursor?
    private var active = 0
    private var waiting = [CheckedContinuation<Void, Never>]()

    init(sources: [OnlineSource], currentYear: Int = Calendar(identifier: .gregorian).component(.year, from: Date()),
         load: @escaping Loader = { try await OnlineRequest.catalogData($0, vod: true).data }) {
        self.sources = sources
        self.load = load
        self.currentYear = currentYear
    }

    // One shared budget covers shelves, filters, title lookups and history.
    private func data(_ url: URL) async throws -> Data {
        try Task.checkCancellation()
        if active < 5 { active += 1 }
        else { await withCheckedContinuation { waiting.append($0) } }
        defer {
            if waiting.isEmpty { active -= 1 } else { waiting.removeFirst().resume() }
        }
        try Task.checkCancellation()
        return try await load(url)
    }

    private func discover() async -> Directory {
        if let directory, Date().timeIntervalSince(fetchedAt) < 60 { return await directory.value }
        fetchedAt = Date()
        let task = Task {
            await withTaskGroup(of: (UUID, [VodGenre]?).self) { group -> Directory in
                for source in sources {
                    group.addTask {
                        let feed = Feed(source: source)
                        let genres = try? await VodGenre.parse(self.data(feed.url(query: VodQuery(), discovery: true)))
                        return (source.id, genres)
                    }
                }
                var result = Directory()
                for await (id, genres) in group { result[id] = genres }
                return result
            }
        }
        directory = task
        return await task.value
    }

    func genres(_ section: VodSection) async -> [String] {
        let all = await discover()
        var names = [String]()
        for source in sources {
            for item in all[source.id] ?? [] where item.section == section && !names.contains(item.name) {
                names.append(item.name)
            }
        }
        return names
    }

    private func start(_ query: VodQuery, shelf: Bool = false) async throws -> Cursor {
        var feeds = [Feed]()
        var failures = Set<UUID>()
        if let section = query.section {
            let all = await discover()
            for source in sources {
                guard let list = all[source.id] else { failures.insert(source.id); continue }
                var genres = list.filter { $0.section == section && (query.genre.isEmpty || query.genre == $0.name) }
                // Give the home screen a small representative selection.
                // The full category page always queries every matching leaf.
                if shelf {
                    let preferred = ["动作片", "剧情片", "国产剧", "韩国剧", "国产动漫", "日韩动漫",
                                     "大陆综艺", "日韩综艺", "短剧", "现代言情", "古装仙侠"]
                    genres.sort { (preferred.firstIndex(of: $0.name) ?? 99) < (preferred.firstIndex(of: $1.name) ?? 99) }
                    genres = Array(genres.prefix(2))
                }
                feeds += genres.map { Feed(source: source, genre: $0) }
            }
        } else {
            feeds = sources.map { Feed(source: $0) }
        }
        try Task.checkCancellation()
        if feeds.isEmpty && !failures.isEmpty { throw OnlineError.network }
        return Cursor(query: query, initial: feeds, remaining: feeds, year: query.byYear ? currentYear : query.year,
                      failures: failures)
    }

    /// Preserve subscription order independently of request completion order.
    private func fetch(_ feeds: [Feed], query: VodQuery, matchingVariants: Bool = false) async throws -> [VodPage?] {
        let pages = await withTaskGroup(of: (Int, VodPage?).self) { group -> [VodPage?] in
            func enqueue(_ index: Int) {
                let feed = feeds[index]
                group.addTask {
                    do {
                        let data = try await self.data(feed.url(query: query))
                        let page = try VodPage.parse(data, source: feed.source, page: feed.page,
                                                     genre: feed.genre, query: matchingVariants ? VodQuery() : query,
                                                     detailID: feed.detailID)
                        return (index, page)
                    } catch { return (index, nil) }
                }
            }
            var next = min(5, feeds.count)
            for index in 0..<next { enqueue(index) }
            var collected = [VodPage?](repeating: nil, count: feeds.count)
            for await (index, page) in group {
                collected[index] = page
                if next < feeds.count && !Task.isCancelled { enqueue(next); next += 1 }
            }
            return collected
        }
        try Task.checkCancellation()
        if !feeds.isEmpty && pages.allSatisfy({ $0 == nil }) { throw OnlineError.network }
        return pages
    }

    func home(_ section: VodSection) async throws -> VodBatch {
        let query = VodQuery(section: section, newest: true)
        let start = try await start(query, shelf: true)
        let pages = try await fetch(start.initial, query: query)
        let items = VodTitle.merged(pages.compactMap { $0 }.flatMap(\.titles), newest: true)
        let failed = start.failures.union(start.initial.indices.filter { pages[$0] == nil }.map { start.initial[$0].source.id })
        return VodBatch(items: items, hasMore: false, failed: failed.count)
    }

    func page(_ query: VodQuery, reset: Bool) async throws -> VodBatch {
        revision += 1
        let token = revision
        var state: Cursor
        if !reset, let cursor, cursor.query == query { state = cursor }
        else { state = try await start(query) }
        var fetched = [VodTitle]()
        // Advance a bounded number of empty years (e.g. early January).
        // A user can also jump directly to any year with the year picker.
        for _ in 0..<2 where state.more {
            var filter = query
            filter.year = state.year
            let pages = try await fetch(state.remaining, query: filter)
            var next = [Feed]()
            for (var feed, page) in zip(state.remaining, pages) {
                guard let page else { state.failures.insert(feed.source.id); continue }
                fetched += page.titles
                if page.more { feed.page += 1; next.append(feed) }
            }
            if next.isEmpty, query.byYear, let year = state.year, year > 1895 {
                state.year = year - 1
                next = state.initial
            }
            state.remaining = next
            if !fetched.isEmpty || !query.byYear { break }
        }
        guard token == revision, !Task.isCancelled else { throw CancellationError() }
        state.items = VodTitle.merged(state.items + fetched, newest: query.newest)
        cursor = state
        return VodBatch(items: state.items, hasMore: state.more, failed: state.failures.count)
    }

    func resolve(_ variants: [VodVariant]) async throws -> VodTitle {
        let feeds = variants.compactMap { variant -> Feed? in
            guard let source = sources.first(where: { $0.id == variant.sourceID }) else { return nil }
            return Feed(source: source, detailID: variant.detailID)
        }
        let pages = try await fetch(feeds, query: VodQuery())
        let items = pages.compactMap { $0 }.flatMap(\.titles)
        guard var found = items.first else { throw OnlineError.empty }
        for item in items.dropFirst() where found.matches(item) { found.merge(item) }
        return found
    }

    func alternatives(for item: VodTitle) async -> VodTitle {
        let present = Set(item.variants.map(\.sourceID))
        let feeds = sources.filter { !present.contains($0.id) }.map { Feed(source: $0) }
        guard !feeds.isEmpty, !item.title.isEmpty,
              let pages = try? await fetch(feeds, query: VodQuery(search: item.lookupName), matchingVariants: true)
        else { return item }
        var result = item
        for candidate in pages.compactMap({ $0 }).flatMap(\.titles) where result.matches(candidate) {
            result.merge(candidate)
        }
        return result
    }
}
