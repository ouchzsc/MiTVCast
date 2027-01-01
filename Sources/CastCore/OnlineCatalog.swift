import Foundation

/// Decode catalog data only. No playlist options, scripts, parsers, or plugins
/// from a provider are executed. All resulting URLs pass the shared policy.
public enum OnlineCatalog {
    static let maxItems = 10_000
    static let maxSites = 128
    static let maxPages = 10_000

    public static func parse(_ data: Data, source: URL, kind: OnlineKind) throws -> OnlinePage {
        guard data.count <= 4 * 1024 * 1024 else { throw OnlineError.tooLarge }
        guard let base = OnlineAddress.resolve(source.absoluteString) else { throw OnlineError.invalidURL }
        let content = try decode(data)
        if content.first == "{" {
            guard kind == .vod else { throw OnlineError.unsupported }
            return try vod(content, source: base)
        }
        return try playlist(content, source: base, kind: kind)
    }

    /// Local catalogs have no base URL. Accept only absolute public HTTPS
    /// entries, filtering mixed lists just as we do for remote subscriptions.
    public static func parseLocalPlaylist(_ data: Data, kind: OnlineKind) throws -> OnlinePage {
        guard data.count <= 4 * 1024 * 1024 else { throw OnlineError.tooLarge }
        let content = try decode(data)
        let header = content.prefix(8).uppercased()
        guard header.hasPrefix("#EXTINF:") || header == "#EXTM3U" ||
                (header.hasPrefix("#EXTM3U") && header.last?.isWhitespace == true)
        else { throw OnlineError.unsupported }
        return try playlist(content, source: nil, kind: kind)
    }

    private static func decode(_ data: Data) throws -> Substring {
        guard var text = String(data: data, encoding: .utf8) else { throw OnlineError.unsupported }
        if text.first == "\u{feff}" { text.removeFirst() }
        let content = text.drop(while: \.isWhitespace)
        guard !content.isEmpty else { throw OnlineError.empty }
        return content
    }

    static func label(_ text: String) -> String {
        String(text.unicodeScalars.prefix(160).filter { !CharacterSet.controlCharacters.contains($0) })
            .trimmingCharacters(in: .whitespacesAndNewlines)
    }

    private static func playlist(_ text: Substring, source: URL?, kind: OnlineKind) throws -> OnlinePage {
        let lines = text.split(maxSplits: 60_000, whereSeparator: \.isNewline)
        guard lines.count <= 60_000 else { throw OnlineError.tooLarge }
        let header = text.prefix(10).uppercased()
        guard header.hasPrefix("#EXTM3U") || header.hasPrefix("#EXTINF:") || header.hasPrefix("#EXTGRP:")
            || header.hasPrefix("HTTP://") || header.hasPrefix("HTTPS://") else { throw OnlineError.unsupported }

        // A master playlist's variants and a media playlist's individual
        // segments are internal to HLS. Hand the original URL to the player.
        let hlsTags = ["#EXT-X-STREAM-INF:", "#EXT-X-I-FRAME-STREAM-INF:", "#EXT-X-TARGETDURATION:",
                       "#EXT-X-MEDIA-SEQUENCE:", "#EXT-X-ENDLIST"]
        if lines.contains(where: { line in
            let start = line.drop(while: \.isWhitespace).prefix(32).uppercased()
            return hlsTags.contains(where: start.hasPrefix)
        }) {
            guard let source, header.hasPrefix("#EXTM3U"), OnlineAddress.isMedia(source, kind: kind) else {
                throw OnlineError.unsupported
            }
            return OnlinePage(items: [OnlineItem(id: "hls", title: title(for: source), url: source)])
        }

        var items = [OnlineItem]()
        var name = "", group = ""
        for line in lines {
            guard line.utf8.count <= 16_384 else { throw OnlineError.tooLarge }
            let value = line.trimmingCharacters(in: .whitespaces)
            guard !value.isEmpty else { continue }
            if value.hasPrefix("#") {
                switch value.prefix(8).uppercased() {
                case "#EXTINF:":
                    let info = metadata(value.dropFirst(8))
                    name = info.title
                    if !info.group.isEmpty { group = info.group }
                case "#EXTGRP:":
                    group = label(String(value.dropFirst(8)))
                default:
                    if source == nil, value.prefix(7).uppercased() == "#EXT-X-" {
                        throw OnlineError.unsupported
                    }
                }
                continue
            }
            // Even a rejected URL consumes its metadata.
            defer { name = ""; group = "" }
            guard let url = OnlineAddress.resolve(value, relativeTo: source),
                  OnlineAddress.isMedia(url, kind: kind) else { continue }
            guard items.count < maxItems else { throw OnlineError.tooLarge }
            items.append(OnlineItem(id: "m3u-\(items.count)", title: name.isEmpty ? title(for: url) : name,
                                    group: group, url: url))
        }
        guard !items.isEmpty else { throw OnlineError.empty }
        return OnlinePage(items: items)
    }

    private static func title(for url: URL) -> String {
        let component = label(url.deletingPathExtension().lastPathComponent)
        return component.isEmpty || component == "/" ? (url.host ?? "媒体") : component
    }

    // The title delimiter is the first comma outside a quoted attribute.
    private static let attribute = try! NSRegularExpression(
        pattern: #"(?i)(?:^|\s)(group-title|tvg-name)\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s"']+))"#)

    private static func metadata(_ line: Substring) -> (title: String, group: String) {
        var quote: Character?
        var title = "", group = "", fallback = ""
        let comma = line.firstIndex { character in
            if let delimiter = quote {
                if character == delimiter { quote = nil }
            } else if character == "\"" || character == "'" {
                quote = character
            } else if character == "," {
                return true
            }
            return false
        }
        if let comma { title = label(String(line[line.index(after: comma)...])) }
        let attributes = String(line[..<(comma ?? line.endIndex)])
        for match in attribute.matches(in: attributes, range: NSRange(attributes.startIndex..., in: attributes)) {
            func field(_ index: Int) -> String? {
                Range(match.range(at: index), in: attributes).map { String(attributes[$0]) }
            }
            let value = label(field(2) ?? field(3) ?? field(4) ?? "")
            if field(1)?.lowercased() == "group-title" { group = value }
            else { fallback = value }
        }
        return (title.isEmpty ? fallback : title, group)
    }
}
