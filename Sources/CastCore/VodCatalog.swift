import CryptoKit
import Foundation

/// The API address stays on the Mac. A TV can match its own subscription
/// by digest without learning address parameters from an offer.
public struct VodSite: Equatable, Sendable {
    public let source: String
    let name: String
    let url: URL

    public init?(name: String, url: URL) {
        let path = url.path.lowercased()
        guard path.hasSuffix("/api.php/provide/vod") || path.hasSuffix("/api.php/provide/vod/"),
              OnlineAddress.resolve(url.absoluteString) == url, Self.safeQuery(url) else { return nil }
        self.url = url
        source = SHA256.hash(data: Data(url.absoluteString.utf8)).map { String(format: "%02x", $0) }.joined()
        self.name = Self.label(name, fallback: "影视订阅", limit: 160)
    }

    fileprivate static func safeQuery(_ url: URL) -> Bool {
        guard let parts = URLComponents(url: url, resolvingAgainstBaseURL: false) else { return false }
        let sensitive = ["username", "user", "pass", "password", "passwd", "pwd", "access_token",
                         "api_key", "apikey", "authorization"]
        let fields = (parts.percentEncodedQuery ?? "").split { $0 == "&" || $0 == ";" }
        return fields.allSatisfy { field in
            guard let key = field.prefix(while: { $0 != "=" }).removingPercentEncoding else { return false }
            return !sensitive.contains(key.lowercased())
        }
    }

    fileprivate static func label(_ text: String, fallback: String, limit: Int = 320) -> String {
        let clean = OnlineItem.displayLabel(text, fallback: fallback)
        var units = clean.utf16.prefix(limit)
        if let last = units.last, UTF16.isLeadSurrogate(last) { units = units.dropLast() }
        return String(decoding: units, as: UTF16.self)
    }
}

/// Only the latest listing on this connection grants access to its details.
/// No incoming string is ever used as a URL, provider parameter or label.
final class VodCatalog {
    private let sites: [VodSite]
    private let load: (URL, OnlineKind) async throws -> OnlinePage
    private var details = [String: [String: String]]()

    init(sites: [VodSite], load: @escaping (URL, OnlineKind) async throws -> OnlinePage) {
        self.sites = sites
        self.load = load
    }

    func page(source: String, id: String, requestID: String) async throws -> [Data] {
        do {
            try Task.checkCancellation()
            guard let site = sites.first(where: { $0.source == source }) else { throw OnlineError.unsupported }
            let url: URL
            if id.isEmpty {
                details[source] = nil
                url = site.url
            } else {
                guard let detail = details[source]?[id] else { throw OnlineError.unsupported }
                let endpoint = OnlineSite(id: source, name: site.name, api: site.url)
                url = try OnlineCatalog.query(endpoint, detailID: detail)
            }
            let page = try await load(url, .vod)
            try Task.checkCancellation()
            var rows = [[String: String]]()
            var next = [String: String]()
            for item in page.items {
                var row = ["title": VodSite.label(item.title, fallback: "在线视频"),
                           "group": VodSite.label(item.group, fallback: "")]
                if id.isEmpty {
                    guard let detail = item.detailID else { continue }
                    let key = UUID().uuidString.lowercased()
                    next[key] = detail
                    row["id"] = key
                } else {
                    guard item.id.hasPrefix("episode-"), let media = item.url,
                          OnlineAddress.isMedia(media, kind: .vod), VodSite.safeQuery(media),
                          let path = URLComponents(url: media, resolvingAgainstBaseURL: false)?.percentEncodedPath.lowercased(),
                          path.hasSuffix(".mp4") || path.hasSuffix(".m3u8") else { continue }
                    row["url"] = media.absoluteString
                }
                rows.append(row)
                if rows.count == 500 { break }
            }
            let chunks = try Self.encode(rows, requestID: requestID)
            if id.isEmpty { details[source] = next }
            return chunks
        } catch {
            try Task.checkCancellation()
            // Don't include URLSession diagnostics (which can contain the API URL).
            return try Self.encode([], requestID: requestID)
        }
    }

    private static func encode(_ rows: [[String: String]], requestID: String) throws -> [Data] {
        var chunks = [Data]()
        var size = 0
        for offset in stride(from: 0, to: max(rows.count, 1), by: 8) {
            let fields: [String: Any] = ["op": "vodPage", "requestId": requestID, "offset": offset,
                                         "total": rows.count, "rows": Array(rows.dropFirst(offset).prefix(8))]
            let data = try JSONSerialization.data(withJSONObject: fields, options: .withoutEscapingSlashes)
            size += data.count
            guard data.count <= 64 * 1024, size <= 2 * 1024 * 1024 else { throw OnlineError.tooLarge }
            chunks.append(data)
        }
        return chunks
    }
}
