import CryptoKit
import Foundation

/// Session-scoped directory for a TV that already has a matching subscription.
/// A request can filter that directory or refer to a title or poster it returned.
/// The TV never supplies a host, URL, query string or arbitrary parameter names.
actor CinemaRelay {
    typealias Loader = @Sendable (URL, Bool) async throws -> Data
    private let sites: [VodSite]
    private let load: Loader
    private var grants = [String: URL]()
    private var order = [String]()
    private static let limit = 2 << 20
    private static let allowed = ["ac", "pg", "area", "year", "wd", "ids", "t"]
    private static let fields = ["type_id", "type_name", "vod_name", "vod_sub", "vod_year", "vod_area",
        "vod_lang", "vod_actor", "vod_director", "vod_time", "vod_remarks", "vod_douban_id",
        "vod_douban_score", "vod_content", "vod_blurb"]

    init(_ sites: [VodSite], load: @escaping Loader = { url, poster in
        try await OnlineRequest.catalogData(url, vod: !poster).data
    }) {
        self.sites = sites
        self.load = load
    }

    private func grant(_ key: String, _ url: URL) {
        guard grants[key] == nil else { return }
        if order.count >= 4096 {
            for old in order.prefix(256) { grants[old] = nil }
            order.removeFirst(256)
        }
        grants[key] = url
        order.append(key)
    }

    private func address(_ site: VodSite, _ fields: [String: String]) throws -> URL {
        if let id = fields["ids"] {
            guard fields.count == 2, fields["ac"] == "detail",
                  let target = grants[site.source + "/id/" + id] else { throw OnlineError.invalidURL }
            return target
        }
        guard fields.keys.allSatisfy({ Self.allowed.contains($0) }),
              var parts = URLComponents(url: site.url, resolvingAgainstBaseURL: false) else { throw OnlineError.invalidURL }
        switch fields["ac"] {
        case "list":
            guard fields.keys.allSatisfy({ ["ac", "pg"].contains($0) }), fields["pg"] ?? "1" == "1"
            else { throw OnlineError.invalidURL }
        case "detail":
            guard (1...10000).contains(Int(fields["pg"] ?? "") ?? 0),
                  fields["t"].map({ (Int32($0) ?? 0) > 0 }) ?? true,
                  fields["year"].map({ (1800...2100).contains(Int($0) ?? 0) }) ?? true,
                  (fields["area"] ?? "").utf8.count <= 128, (fields["wd"] ?? "").utf8.count <= 512
            else { throw OnlineError.invalidURL }
        default: throw OnlineError.invalidURL
        }
        var items = (parts.percentEncodedQueryItems ?? []).filter {
            !Self.allowed.contains(($0.name.removingPercentEncoding ?? $0.name).lowercased())
        }
        for key in Self.allowed {
            guard let value = fields[key] else { continue }
            guard value.rangeOfCharacter(from: .controlCharacters) == nil,
                  let escaped = value.addingPercentEncoding(withAllowedCharacters: .alphanumerics)
            else { throw OnlineError.invalidURL }
            items.append(URLQueryItem(name: key, value: escaped))
        }
        parts.percentEncodedQueryItems = items
        guard let url = parts.url, let valid = OnlineAddress.resolve(url.absoluteString) else { throw OnlineError.invalidURL }
        return valid
    }

    private func episodes(_ data: Data, _ url: URL, _ row: inout [String: String]) {
        guard let page = try? OnlineCatalog.parse(data, source: url, kind: .vod) else { return }
        func clean(_ value: String) -> String {
            VodSite.label(value, fallback: "播放").replacingOccurrences(of: "$", with: "")
                .replacingOccurrences(of: "#", with: "")
        }
        var groups = [String](), lines = [[String]]()
        for item in page.items.prefix(500) {
            guard item.id.hasPrefix("episode-"), let media = item.url, VodSite.safeQuery(media),
                  ["mp4", "m3u8"].contains(media.pathExtension.lowercased()),
                  !media.absoluteString.contains("$$$") else { continue }
            let group = clean(item.group)
            if groups.last != group { groups.append(group); lines.append([]) }
            lines[lines.count - 1].append(clean(item.title) + "$" + media.absoluteString)
        }
        row["vod_play_from"] = groups.joined(separator: "$$$")
        row["vod_play_url"] = lines.map { $0.joined(separator: "#") }.joined(separator: "$$$")
    }

    func read(source: String, query: String) async throws -> Data {
        try Task.checkCancellation()
        guard query.utf8.count <= 2048, let site = sites.first(where: { $0.source == source }),
              let fields = try JSONSerialization.jsonObject(with: Data(query.utf8)) as? [String: String]
        else { throw OnlineError.unsupported }
        if let poster = fields["poster"] {
            guard fields.count == 1, let url = grants[source + "/pic/" + poster] else { throw OnlineError.invalidURL }
            let bytes = try await load(url, true)
            guard (12...Self.limit).contains(bytes.count),
                  bytes.starts(with: [0xff, 0xd8]) || bytes.starts(with: [0x89, 0x50, 0x4e, 0x47]) ||
                  bytes.starts(with: "RIFF".utf8) && bytes.dropFirst(8).starts(with: "WEBP".utf8)
            else { throw OnlineError.unsupported }
            return bytes
        }
        let url = try address(site, fields)
        let data = try await load(url, false)
        try Task.checkCancellation()
        let root = try OnlineCatalog.vodObject(data)
        let directory = fields["ac"] == "list"
        let key = directory ? "class" : "list"
        guard let rows = root[key] as? [[String: Any]], rows.count <= (directory ? 512 : 500)
        else { throw OnlineError.unsupported }
        var filtered = [[String: String]]()
        for record in rows {
            var row = [String: String]()
            for field in directory ? ["type_pid", "type_id", "type_name"] : Self.fields {
                let value = (record[field] as? String) ?? (record[field] as? NSNumber)?.stringValue ?? ""
                if !value.contains("://"), !value.hasPrefix("//") {
                    row[field] = String(value.prefix(["vod_content", "vod_blurb"].contains(field) ? 4096 : 512))
                }
            }
            if !directory {
                guard let id = OnlineCatalog.vodID(record["vod_id"]), fields["ids"] == nil || id == fields["ids"]
                else { continue }
                row["vod_id"] = id
                if let raw = record["vod_pic"] as? String, let image = OnlineAddress.resolve(raw, relativeTo: site.url),
                   VodSite.safeQuery(image), !["mp4", "m3u8"].contains(image.pathExtension.lowercased()) {
                    row["vod_pic"] = image.absoluteString
                    let hash = SHA256.hash(data: Data(image.absoluteString.utf8)).map { String(format: "%02x", $0) }.joined()
                    grant(source + "/pic/" + hash, image)
                }
                if fields["ids"] != nil {
                    episodes(data, url, &row)
                    filtered.append(row)
                    break
                }
                let endpoint = OnlineSite(id: source, name: site.name, api: site.url)
                grant(source + "/id/" + id, try OnlineCatalog.query(endpoint, detailID: id))
            }
            filtered.append(row)
        }
        let count = Int(root["pagecount"] as? String ?? "") ?? (root["pagecount"] as? Int) ?? 1
        let result = try JSONSerialization.data(withJSONObject: [key: filtered, "pagecount": min(count, 10000)],
                                                options: .withoutEscapingSlashes)
        guard result.count <= Self.limit else { throw OnlineError.tooLarge }
        return result
    }

    static func frames(_ data: Data, requestID: String) throws -> [String] {
        let text = Array(data.base64EncodedData())
        return try stride(from: 0, to: max(1, text.count), by: 32768).map { index in
            let chunk = String(decoding: text[index..<min(index + 32768, text.count)], as: UTF8.self)
            let fields: [String: Any] = ["op": "cinemaPage", "requestId": requestID, "data": chunk,
                                         "offset": index, "total": text.count]
            return String(decoding: try JSONSerialization.data(withJSONObject: fields, options: .withoutEscapingSlashes),
                          as: UTF8.self)
        }
    }
}
