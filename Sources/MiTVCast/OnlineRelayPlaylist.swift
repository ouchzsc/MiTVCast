import CastCore
import Foundation

/// Only emit HLS constructs we understand. In particular, steering manifests,
/// interstitial assets and variable definitions must never reach AVPlayer.
enum OnlinePlaylist {
    typealias Kind = OnlineRoutes.Resource.Kind
    typealias Route = (String, Kind) throws -> String
    private static let scalar: Set<String> = [
        "#EXT-X-VERSION", "#EXT-X-TARGETDURATION", "#EXT-X-MEDIA-SEQUENCE",
        "#EXT-X-DISCONTINUITY-SEQUENCE", "#EXT-X-PLAYLIST-TYPE", "#EXT-X-I-FRAMES-ONLY",
        "#EXT-X-ENDLIST", "#EXT-X-DISCONTINUITY", "#EXT-X-INDEPENDENT-SEGMENTS",
        "#EXT-X-PROGRAM-DATE-TIME", "#EXT-X-BYTERANGE", "#EXT-X-GAP", "#EXT-X-BITRATE"
    ]
    private static let references: [String: Kind] = [
        "#EXT-X-KEY": .key, "#EXT-X-SESSION-KEY": .key, "#EXT-X-MAP": .segment,
        "#EXT-X-PART": .segment, "#EXT-X-PRELOAD-HINT": .segment,
        "#EXT-X-MEDIA": .playlist, "#EXT-X-I-FRAME-STREAM-INF": .playlist,
        "#EXT-X-RENDITION-REPORT": .playlist
    ]

    static func rewrite(_ data: Data, route: Route) throws -> Data {
        guard data.count <= OnlineRoutes.playlistLimit else { throw OnlineError.tooLarge }
        guard var text = String(data: data, encoding: .utf8) else { throw OnlineError.unsupported }
        if text.hasPrefix("\u{feff}") { text.removeFirst() }
        text = text.replacingOccurrences(of: "\r\n", with: "\n")
        guard !text.contains("{$"), !text.contains("\r"),
              !text.unicodeScalars.contains(where: {
                  $0.value != 10 && (CharacterSet.controlCharacters.contains($0) ||
                                     CharacterSet.newlines.contains($0))
              }) else { throw OnlineError.unsupported }
        let lines = text.split(separator: "\n", maxSplits: 32768, omittingEmptySubsequences: false)
        guard lines.first == "#EXTM3U", lines.count <= 32768 else { throw OnlineError.unsupported }
        var result = Data("#EXTM3U\n".utf8)
        var variant = false, media = false
        for raw in lines.dropFirst() {
            guard raw.utf8.count <= 16384 else { throw OnlineError.tooLarge }
            let line = raw.trimmingCharacters(in: .whitespaces)
            if line.isEmpty { continue }
            let output: String
            if !line.hasPrefix("#") {
                output = try route(line, variant ? .playlist : .segment)
                variant = false
                media = true
            } else {
                let pair = line.split(separator: ":", maxSplits: 1, omittingEmptySubsequences: false)
                let tag = String(pair[0])
                let value = pair.count == 1 ? "" : String(pair[1])
                if scalar.contains(tag) {
                    guard value.utf8.count <= 96, value.range(of: #"^[A-Za-z0-9+.:@-]*\z"#, options: .regularExpression) != nil
                    else { throw OnlineError.unsupported }
                    output = line
                } else if tag == "#EXTINF" {
                    let duration = String(value.prefix { $0 != "," })
                    guard let seconds = Double(duration), seconds.isFinite, seconds >= 0 else { throw OnlineError.unsupported }
                    output = "#EXTINF:" + duration + ","
                } else if references[tag] != nil || ["#EXT-X-STREAM-INF", "#EXT-X-START", "#EXT-X-PART-INF"].contains(tag) {
                    output = tag + ":" + (try attributes(value, kind: references[tag], route: route))
                    if tag == "#EXT-X-STREAM-INF" { variant = true }
                    if tag == "#EXT-X-PART" || tag == "#EXT-X-I-FRAME-STREAM-INF" { media = true }
                } else {
                    continue
                }
            }
            result.append(contentsOf: output.utf8)
            result.append(10)
            guard result.count <= 2 * OnlineRoutes.playlistLimit else { throw OnlineError.tooLarge }
        }
        guard media && !variant else { throw OnlineError.empty }
        return result
    }

    /// Tokenize quoted strings so commas in CODECS, names and signed URLs do
    /// not turn into attributes. Reject ambiguous or repeated URI fields.
    private static func attributes(_ value: String, kind: Kind?, route: Route) throws -> String {
        var input = value[...]
        var names = Set<String>(), fields = [String]()
        while !input.isEmpty {
            let name = String(input.prefix { $0 != "=" })
            guard !name.isEmpty, name.range(of: #"^[A-Z0-9-]+\z"#, options: .regularExpression) != nil,
                  names.insert(name).inserted, names.count <= 64 else { throw OnlineError.unsupported }
            input = input.dropFirst(name.count + 1)
            let quoted = input.first == "\""
            let raw: String
            if quoted {
                input = input.dropFirst()
                guard let end = input.firstIndex(of: "\"") else { throw OnlineError.unsupported }
                raw = String(input[..<end])
                input = input[input.index(after: end)...]
            } else {
                raw = String(input.prefix { $0 != "," })
                guard !raw.isEmpty, !raw.contains("\"") else { throw OnlineError.unsupported }
                input = input.dropFirst(raw.count)
            }
            if name == "URI" {
                guard let kind, quoted else { throw OnlineError.unsupported }
                fields.append("URI=\"\(try route(raw, kind))\"")
            } else {
                guard !name.hasSuffix("-URI"), !raw.contains("://"), !raw.contains("\\"),
                      name != "KEYFORMAT" || raw == "identity" else { throw OnlineError.unsupported }
                fields.append(name + "=" + (quoted ? "\"\(raw)\"" : raw))
            }
            if !input.isEmpty {
                guard input.removeFirst() == ",", !input.isEmpty else { throw OnlineError.unsupported }
            }
        }
        guard !fields.isEmpty else { throw OnlineError.unsupported }
        return fields.joined(separator: ",")
    }
}
