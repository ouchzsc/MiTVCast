import Foundation

extension OnlineCatalog {
    private typealias Record = [String: Any]

    /// MacCMS GET parameters replace any previous operation on this endpoint.
    /// Keep unrelated provider parameters in their original escaped form.
    public static func query(_ site: OnlineSite, page: Int = 1, search: String = "",
                             detailID: String? = nil) throws -> URL {
        guard (1...maxPages).contains(page), let api = endpoint(site.api.absoluteString),
              var parts = URLComponents(url: api, resolvingAgainstBaseURL: false) else {
            throw OnlineError.invalidURL
        }
        var replaced = ["ac", "pg", "wd", "ids"]
        if detailID != nil { replaced += ["t", "year", "area"] }
        var items = (parts.percentEncodedQueryItems ?? []).filter {
            !replaced.contains(($0.name.removingPercentEncoding ?? $0.name).lowercased())
        }
        var operation = URLComponents()
        if let detailID {
            guard validID(detailID) else { throw OnlineError.invalidURL }
            operation.queryItems = [URLQueryItem(name: "ac", value: "detail"), URLQueryItem(name: "ids", value: detailID)]
        } else {
            var list = [URLQueryItem(name: "ac", value: "list"), URLQueryItem(name: "pg", value: String(page))]
            let keyword = search.trimmingCharacters(in: .whitespacesAndNewlines)
            guard keyword.utf8.count <= 512, keyword.rangeOfCharacter(from: .controlCharacters) == nil else {
                throw OnlineError.invalidURL
            }
            if !keyword.isEmpty { list.append(URLQueryItem(name: "wd", value: keyword)) }
            operation.queryItems = list
        }
        // PHP's query decoder treats an unescaped plus sign as a space.
        items += (operation.percentEncodedQueryItems ?? []).map {
            URLQueryItem(name: $0.name, value: $0.value?.replacingOccurrences(of: "+", with: "%2B"))
        }
        parts.percentEncodedQueryItems = items
        guard let url = parts.url, let checked = OnlineAddress.resolve(url.absoluteString) else {
            throw OnlineError.invalidURL
        }
        return checked
    }

    /// Richer catalog clients can consume metadata without decoding playback
    /// URLs or relaxing the size and nesting limits of the basic parser.
    public static func vodObject(_ data: Data) throws -> [String: Any] {
        guard data.count <= 4 * 1024 * 1024 else { throw OnlineError.tooLarge }
        guard !data.contains(0), String(data: data, encoding: .utf8) != nil else { throw OnlineError.unsupported }
        // Limit structural expansion before Foundation allocates nested objects.
        var quoted = false, escaped = false
        var depth = 0, separators = 0
        for byte in data {
            if escaped { escaped = false; continue }
            if quoted && byte == 92 { escaped = true; continue }
            if byte == 34 { quoted.toggle(); continue }
            if quoted { continue }
            switch byte {
            case 91, 123: depth += 1
            case 93, 125: depth -= 1
            case 44: separators += 1
            default: break
            }
            guard depth <= 32, separators <= 200_000 else { throw OnlineError.tooLarge }
        }
        guard let json = try? JSONSerialization.jsonObject(with: data) as? Record else {
            throw OnlineError.unsupported
        }
        return json
    }

    static func vod(_ text: Substring, source: URL) throws -> OnlinePage {
        let json = try vodObject(Data(text.utf8))
        if let sites = json["sites"] as? [Any] { return try providers(sites) }
        guard let list = json["list"] as? [Any] else { throw OnlineError.unsupported }
        guard list.count <= maxItems else { throw OnlineError.tooLarge }
        guard !list.isEmpty else { throw OnlineError.empty }

        let parameters = URLComponents(url: source, resolvingAgainstBaseURL: false)?.queryItems ?? []
        let explicitList = parameters.contains { $0.name == "ac" && $0.value == "list" }
        let detail = parameters.first { $0.name == "ids" }?.value
        // Some APIs include play fields in search results. Only expand the
        // selected record, never another title returned in its place.
        if let detail {
            guard let row = list.compactMap({ $0 as? Record }).first(where: { scalar($0["vod_id"]) == detail }) else {
                throw OnlineError.empty
            }
            return try episodes(row, source: source)
        }
        if !explicitList, list.count == 1, let row = list.first as? Record,
           let play = row["vod_play_url"] as? String, !play.isEmpty {
            return try episodes(row, source: source)
        }

        var seen = Set<String>()
        var items = [OnlineItem]()
        for case let row as Record in list {
            guard let id = vodID(row["vod_id"]), let raw = row["vod_name"] as? String else { continue }
            let name = label(raw)
            guard !name.isEmpty, seen.insert(id).inserted else { continue }
            let group = label(row["type_name"] as? String ?? "")
            items.append(OnlineItem(id: "vod-" + id, title: name, group: group, detailID: id))
        }
        guard !items.isEmpty else { throw OnlineError.empty }
        let pages = Int(scalar(json["pagecount"]) ?? "") ?? 1
        return OnlinePage(items: items, pages: min(maxPages, max(1, pages)))
    }

    private static func scalar(_ value: Any?) -> String? {
        if let text = value as? String { return text.trimmingCharacters(in: .whitespacesAndNewlines) }
        guard let number = value as? NSNumber, CFGetTypeID(number) == CFNumberGetTypeID(),
              let integer = Int(number.stringValue) else { return nil }
        return String(integer)
    }

    public static func vodID(_ value: Any?) -> String? {
        guard let id = scalar(value), validID(id) else { return nil }
        return id
    }

    private static func validID(_ id: String) -> Bool {
        !id.isEmpty && id.utf8.count <= 128 && id.utf8.allSatisfy {
            (48...57).contains($0) || (65...90).contains($0) || (97...122).contains($0) || [45, 46, 95].contains($0)
        }
    }

    private static func endpoint(_ value: String) -> URL? {
        guard let url = OnlineAddress.resolve(value),
              !["js", "mjs", "py", "jar", "dex", "so", "wasm"].contains(url.pathExtension.lowercased()) else {
            return nil
        }
        return url
    }

    private static func providers(_ rows: [Any]) throws -> OnlinePage {
        var sites = [OnlineSite]()
        var seen = Set<URL>()
        for case let row as Record in rows {
            guard scalar(row["type"]) == "1", let api = row["api"] as? String,
                  let url = endpoint(api), seen.insert(url).inserted else { continue }
            guard sites.count < maxSites else { throw OnlineError.tooLarge }
            let name = label(row["name"] as? String ?? row["key"] as? String ?? "")
            sites.append(OnlineSite(id: "site-\(sites.count)", name: name.isEmpty ? (url.host ?? "站点") : name, api: url))
        }
        guard !sites.isEmpty else { throw OnlineError.unsupported }
        return OnlinePage(sites: sites)
    }

    private static func episodes(_ record: Record, source: URL) throws -> OnlinePage {
        guard let play = record["vod_play_url"] as? String else { throw OnlineError.unsupported }
        let names = record["vod_play_from"] as? String ?? ""
        guard names.utf8.count <= 65_536,
              play.utf8.lazy.filter({ $0 == 35 || $0 == 36 }).prefix(4 * maxItems + 1).count <= 4 * maxItems else {
            throw OnlineError.tooLarge
        }
        let groups = names.components(separatedBy: "$$$")
        let streams = play.components(separatedBy: "$$$")
        guard streams.count <= maxSites else { throw OnlineError.tooLarge }
        let title = label(record["vod_name"] as? String ?? "")
        var items = [OnlineItem]()
        for (index, stream) in streams.enumerated() {
            let group = groups.indices.contains(index) ? label(groups[index]) : ""
            let episodes = stream.split(separator: "#", maxSplits: maxItems)
            guard episodes.count <= maxItems else { throw OnlineError.tooLarge }
            for (number, entry) in episodes.enumerated() {
                let raw = entry.trimmingCharacters(in: .whitespacesAndNewlines)
                let fields = raw.split(separator: "$", maxSplits: 1, omittingEmptySubsequences: false)
                let named = fields.count == 2 && !raw.lowercased().hasPrefix("https://")
                let path = named ? String(fields[1]) : raw
                guard let url = OnlineAddress.resolve(path, relativeTo: source),
                      OnlineAddress.isMedia(url, kind: .vod) else { continue }
                guard items.count < maxItems else { throw OnlineError.tooLarge }
                let name = named ? label(String(fields[0])) : ""
                let fallback = episodes.count == 1 && !title.isEmpty ? title : "第 \(number + 1) 集"
                items.append(OnlineItem(id: "episode-\(index)-\(number)", title: name.isEmpty ? fallback : name,
                                        group: group.isEmpty ? "线路 \(index + 1)" : group, url: url))
            }
        }
        guard !items.isEmpty else { throw OnlineError.unsupported }
        return OnlinePage(items: items)
    }
}
