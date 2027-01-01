import Foundation

/// Incremental UTF-8 SRT from one FFmpeg process. A seek starts a new parser.
struct SubtitleCues {
    private struct Cue {
        let start: Double
        let end: Double
        let text: String
    }

    private static let maxCues = 512
    private static let maxBlockBytes = 8192
    private static let maxTextBytes = 4096

    private var cues = [Cue]()
    private var block = [UInt8]()
    private var afterCR = false
    private var lineHasText = false
    private var discarding = false
    private var elapsed = 0.0

    init() {}

    mutating func append(_ bytes: Data) {
        // Frame by ASCII delimiters before decoding, including when a pipe
        // read ends inside a multibyte character or between CR and LF.
        for byte in bytes {
            let pairedLF = afterCR && byte == 10
            afterCR = byte == 13
            if pairedLF { continue }
            let newline = afterCR || byte == 10
            if newline && !lineHasText {
                finish()
                continue
            }
            if byte != 32 && byte != 9 { lineHasText = !newline }
            guard !discarding else { continue }
            if block.count == Self.maxBlockBytes {
                // Never reinterpret the tail of an oversized cue as another cue.
                discarding = true
            } else {
                block.append(newline ? 10 : byte)
            }
        }
    }

    /// Flush the last cue even when FFmpeg closed the pipe without a blank line.
    mutating func finish() {
        defer {
            block.removeAll(keepingCapacity: true)
            lineHasText = false
            discarding = false
        }
        guard !discarding, !block.isEmpty, cues.count < Self.maxCues,
              let raw = String(bytes: block, encoding: .utf8) else { return }
        var lines = raw.trimmingCharacters(in: .whitespacesAndNewlines.union(["\u{feff}"]))
            .split(separator: "\n", maxSplits: 2)
        if let first = lines.first, UInt64(first.trimmingCharacters(in: .whitespaces)) != nil {
            lines.removeFirst()
        }
        guard lines.count >= 2 else { return }
        let bounds = lines.removeFirst().components(separatedBy: "-->")
        guard bounds.count == 2, let start = Self.time(bounds[0]),
              let last = bounds[1].split(whereSeparator: \.isWhitespace).first,
              let end = Self.time(String(last)), start < end, end > elapsed else { return }
        let text = Self.plainText(lines.joined(separator: "\n"))
        guard !text.isEmpty, text.utf8.count <= Self.maxTextBytes else { return }
        cues.append(Cue(start: start, end: end, text: text))
    }

    mutating func text(at seconds: Double) -> String? {
        guard seconds.isFinite, seconds >= 0 else { return nil }
        elapsed = seconds
        cues.removeAll { $0.end <= seconds }
        var seen = Set<String>()
        var result = ""
        for cue in cues where cue.start <= seconds {
            guard seen.insert(cue.text).inserted else { continue }
            let separator = result.isEmpty ? "" : "\n"
            guard result.utf8.count + separator.utf8.count + cue.text.utf8.count <= Self.maxTextBytes else { break }
            result += separator + cue.text
        }
        return result.isEmpty ? nil : result
    }

    private static func time(_ value: String) -> Double? {
        let stamp = value.trimmingCharacters(in: .whitespaces)
        guard let match = stamp.wholeMatch(of: #/(-?)([0-9]{1,6}):([0-5][0-9]):([0-5][0-9])[,.]([0-9]{3})/#),
              let hours = Int(match.2), let minutes = Int(match.3),
              let seconds = Int(match.4), let millis = Int(match.5) else { return nil }
        let total = ((hours * 60 + minutes) * 60 + seconds) * 1000 + millis
        return Double(match.1.isEmpty ? total : -total) / 1000
    }

    private static func plainText(_ value: String) -> String {
        // Only remove known markup. Dialogue can contain literal <, > or {}.
        var text = value.replacingOccurrences(of: #"(?i)<br\s*/?>"#, with: "\n", options: .regularExpression)
            .replacingOccurrences(of: #"(?i)</?(?:b|i|u|s|em|strong|font|span|ruby|rt)\b[^<>\n]*>|\{\\[^{}\n]*\}|[\x00-\x08\x0b-\x1f\x7f]"#,
                                  with: "", options: .regularExpression)
        for (from, to) in [(#"\N"#, "\n"), (#"\n"#, "\n"), (#"\h"#, " "), ("&nbsp;", " "),
                           ("&lt;", "<"), ("&gt;", ">"), ("&quot;", "\""), ("&apos;", "'"), ("&amp;", "&")] {
            text = text.replacingOccurrences(of: from, with: to)
        }
        return text.split(separator: "\n").map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }
            .filter { !$0.isEmpty }.joined(separator: "\n")
    }
}
