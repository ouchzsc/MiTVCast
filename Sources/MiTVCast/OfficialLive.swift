import CastCore
import Foundation

struct LiveChannel: Identifiable, Equatable, Sendable {
    let id: String
    let title: String
    let url: URL
}

struct LiveProgram: Equatable, Sendable {
    let title: String
    let end: Date
}

struct LivePreview: Identifiable, Equatable, Sendable {
    let channel: LiveChannel
    let title: String
    let start: Date
    var id: String { "\(channel.id):\(start.timeIntervalSince1970):\(title)" }
}

enum OfficialLive {
    typealias Loader = @Sendable (URL) async throws -> Data
    private typealias Row = [String: Any]
    private static let epg = "https://api.cntv.cn/epg/"
    private static let allowed: Set<String> = [
        "cctv1", "cctv2", "cctv3", "cctv4", "cctv5", "cctv5plus", "cctv6", "cctv7", "cctv8",
        "cctvjilu", "cctv10", "cctv11", "cctv12", "cctv13", "cctvchild", "cctv15", "cctv16", "cctv17"
    ]
    static let channels = (try? catalog(Data(PackageResources.official_json))) ?? []
    private static let sports = channels.filter { ["cctv5", "cctv5plus", "cctv16"].contains($0.id) }

    // Only the bundled directory supplies destinations. Never follow URLs from the programme guide.
    static func catalog(_ data: Data) throws -> [LiveChannel] {
        var seen = Set<String>()
        return try rows(data).compactMap { row in
            let title = label(row["title"], limit: 180)
            guard let id = row["id"] as? String, allowed.contains(id), row["group"] as? String == "CCTV",
                  !title.isEmpty, let path = row["url"] as? String, path == "https://tv.cctv.com/live/\(id)/",
                  let url = URL(string: path), seen.insert(id).inserted else { return nil }
            return LiveChannel(id: id, title: title, url: url)
        }
    }

    static func programs(now: Date = Date(), fetch: Loader = { try await OnlineRequest.catalogData($0).data })
        async throws -> [String: LiveProgram] {
        let ids = channels.map(\.id).joined(separator: ",")
        let url = URL(string: "\(epg)nowepg?c=\(ids)&serviceId=tvcctv")!
        let entries = try rows(await fetch(url))
        var current = [String: LiveProgram]()
        var seen = Set<String>()
        for row in entries {
            guard let id = row["c"] as? String, allowed.contains(id),
                  let start = date(row["ints"]), let end = date(row["inte"]),
                  start <= now, now < end, end.timeIntervalSince(start) <= 86_400 else { continue }
            // Count even paid and malformed entries. Two current listings make the channel ambiguous.
            guard seen.insert(id).inserted else {
                current.removeValue(forKey: id)
                continue
            }
            let title = label(row["t"])
            guard number(row["vip_flag"]) == 0, !title.isEmpty else { continue }
            current[id] = LiveProgram(title: title, end: end)
        }
        return current
    }

    static func isNBAGame(_ title: String) -> Bool {
        let league = "美国职业篮球联赛|美国男篮职业联赛|美国男子职业篮球联赛|美职篮|(?<![a-z])NBA(?![a-z])"
        let other = "录像|录播|回放|重播|集锦|精华|精选|五佳|十佳|回顾|经典|前瞻|预告|赛前|赛后|新闻|快讯|专访"
        return title.range(of: league, options: [.regularExpression, .caseInsensitive]) != nil &&
            title.range(of: other, options: .regularExpression) == nil
    }

    static func matchup(_ title: String) -> String {
        title.replacingOccurrences(of: #"^.*?[(（]([^()（）-]+)-([^()（）-]+)[)）].*$"#,
                                   with: "$1  vs  $2", options: .regularExpression)
    }

    // Daily schedules have no per-programme access flag and can only provide previews.
    static func previews(now: Date = Date(), fetch: Loader = { try await OnlineRequest.catalogData($0).data })
        async throws -> [LivePreview] {
        let formatter = DateFormatter()
        formatter.locale = Locale(identifier: "en_US_POSIX")
        formatter.timeZone = TimeZone(identifier: "Asia/Shanghai")
        formatter.dateFormat = "yyyyMMdd"
        let ids = sports.map(\.id).joined(separator: ",")
        var games = [LivePreview]()
        for day in 0...1 {
            let key = formatter.string(from: now.addingTimeInterval(Double(day) * 86_400))
            let url = URL(string: "\(epg)getEpgInfoByChannelNew?c=\(ids)&serviceId=tvcctv&d=\(key)")!
            guard let root = try document(await fetch(url)) as? Row, let schedule = root["data"] as? Row else { continue }
            var slots = [LivePreview]()
            for channel in sports {
                guard let feed = schedule[channel.id] as? Row, let list = feed["list"] as? [Any] else { continue }
                for case let row as Row in list {
                    let title = label(row["title"])
                    guard isNBAGame(title), let start = date(row["startTime"]), let end = date(row["endTime"]), end > start,
                          formatter.string(from: start) == key else { continue }
                    slots.append(LivePreview(channel: channel, title: title, start: start))
                }
            }
            // News may split a game in two. Keep the first slot before excluding games already underway.
            var seen = Set<String>()
            for slot in slots.sorted(by: { $0.start < $1.start }) where seen.insert(slot.title).inserted {
                if slot.start > now { games.append(slot) }
            }
        }
        return Array(games.prefix(4))
    }

    private static func label(_ value: Any?, limit: Int = 120) -> String {
        guard let text = value as? String, text.utf16.count <= limit else { return "" }
        let clean = text.replacingOccurrences(of: #"[\p{Cc}\p{Cf}]"#, with: " ",
            options: .regularExpression).trimmingCharacters(in: .whitespacesAndNewlines)
        let address = #"(?i)://|//|www\.|[a-z0-9.-]+\.[a-z]{2,}[/#?]|[?&][\w.-]+="#
        return clean.range(of: address, options: .regularExpression) == nil ? clean : ""
    }

    private static func number(_ value: Any?) -> Int64? {
        guard let number = value as? NSNumber, CFGetTypeID(number) == CFNumberGetTypeID(),
              !CFNumberIsFloatType(number as CFNumber) else { return nil }
        return number.int64Value
    }

    private static func date(_ value: Any?) -> Date? {
        guard let seconds = number(value), (1...Int64.max / 1000).contains(seconds) else { return nil }
        return Date(timeIntervalSince1970: Double(seconds))
    }

    private static func document(_ data: Data) throws -> Any {
        guard data.count <= 1_048_576 else { throw OnlineError.tooLarge }
        guard !data.contains(0), String(data: data, encoding: .utf8) != nil else { throw OnlineError.unsupported }
        return try JSONSerialization.jsonObject(with: data)
    }

    private static func rows(_ data: Data) throws -> [Row] {
        guard let list = try document(data) as? [Any] else { throw OnlineError.unsupported }
        let rows = list.compactMap { $0 as? Row }
        // Foundation collapses duplicate keys. Both feeds are flat records, so each unquoted
        // colon must correspond to one decoded field, including keys spelled with Unicode escapes.
        var quoted = false, escaped = false, fields = 0
        for byte in data {
            if escaped { escaped = false }
            else if byte == 0x5c { escaped = true }
            else if byte == 0x22 { quoted.toggle() }
            else if byte == 0x3a, !quoted { fields += 1 }
        }
        guard rows.reduce(0, { $0 + $1.count }) == fields else { throw OnlineError.unsupported }
        return rows
    }
}
