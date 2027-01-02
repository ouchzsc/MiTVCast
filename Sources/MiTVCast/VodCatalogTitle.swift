import CastCore
import Foundation

enum VodSection: String, CaseIterable, Codable, Sendable {
    case movie = "电影", series = "电视剧", anime = "动漫", variety = "综艺"
    case short = "短剧", documentary = "纪录片", sport = "体育"

    static func classify(_ name: String) -> VodSection? {
        switch name {
        case "记录片", "纪录片", "纪录": return .documentary
        case "体育", "体育赛事", "足球", "篮球", "网球", "斯诺克": return .sport
        case "短剧", "短剧大全", "AI漫剧", "重生民国", "穿越年代", "现代言情", "反转爽文",
             "女恋总裁", "闪婚离婚", "都市脑洞", "古装仙侠": return .short
        case "预告片", "电影解说": return nil
        case "电影": return .movie
        default:
            if name.contains("动漫") { return .anime }
            if name.contains("综艺") { return .variety }
            if name.hasSuffix("剧") { return .series }
            if name.hasSuffix("片") { return .movie }
            return nil
        }
    }
}

struct VodVariant: Hashable, Codable, Sendable {
    var sourceID: UUID
    var detailID: String
}

struct VodTitle: Identifiable, Sendable {
    var id: String
    var title: String
    var year: Int?
    var section: VodSection
    var genre = ""
    var area = ""
    var poster: URL?
    var overview = ""
    var rating: Double?
    var remarks = ""
    var actors = ""
    var director = ""
    var variants: [VodVariant] = []

    var doubanID: Int?
    var updated = ""
    var language = ""

    static func normalized(_ text: String) -> String {
        text.folding(options: [.caseInsensitive, .widthInsensitive], locale: nil)
            .filter { !$0.isWhitespace && !$0.isPunctuation }
    }

    /// One catalog appends the release year to disambiguate titles, while
    /// the other often stores it only in vod_year.
    var lookupName: String {
        guard let year else { return title }
        for suffix in ["(\(year))", "（\(year)）", String(year)] where title.hasSuffix(suffix) {
            let base = String(title.dropLast(suffix.count)).trimmingCharacters(in: .whitespaces)
            if !base.isEmpty { return base }
        }
        return title
    }

    /// Dubbed and original-language cuts often share a Douban ID. Never
    /// interchange those records, or episodes from different seasons.
    private var edition: String {
        var value = Self.normalized(lookupName)
        let dubbed = ["粤语", "国语", "普通话", "原声", "日语", "英语", "韩语", "台配", "中配"]
            .first { value.hasSuffix($0) || value.hasSuffix($0 + "版") } ?? ""
        if !dubbed.isEmpty { value.removeLast(dubbed.count + (value.hasSuffix("版") ? 1 : 0)) }
        let part = value.range(of: #"(第[一二三四五六七八九十百0-9]+[季部]|(?<![0-9])[0-9]{1,2})$"#,
                               options: .regularExpression).map { String(value[$0]) } ?? ""
        return dubbed + part
    }

    private var exactKey: String? {
        doubanID.map { "db:\($0):\(edition)" }
    }

    private var nameKey: String? {
        guard let year else { return nil }
        let key = Self.normalized(lookupName)
        guard !key.isEmpty else { return nil }
        return "name:\(section.rawValue):\(year):\(key)"
    }

    /// Only fall back to name and year in the absence of a conflicting ID.
    func matches(_ other: Self) -> Bool {
        if !language.isEmpty && !other.language.isEmpty && language != other.language { return false }
        if let a = exactKey, let b = other.exactKey { return a == b }
        if let nameKey, nameKey == other.nameKey { return true }
        return variants.contains { other.variants.contains($0) }
    }

    mutating func merge(_ other: Self) {
        for variant in other.variants where !variants.contains(variant) { variants.append(variant) }
        if poster == nil { poster = other.poster }
        if rating == nil { rating = other.rating }
        if year == nil { year = other.year }
        if doubanID == nil { doubanID = other.doubanID }
        if language.isEmpty { language = other.language }
        if area.isEmpty { area = other.area }
        if director.isEmpty { director = other.director }
        if actors.isEmpty { actors = other.actors }
        if overview.count < other.overview.count { overview = other.overview }
        if remarks.isEmpty || (updated < other.updated && !other.remarks.isEmpty) { remarks = other.remarks }
        updated = max(updated, other.updated)
    }

    static func merged(_ titles: [Self], newest: Bool) -> [Self] {
        var result = [Self]()
        var index = [String: [Int]]()
        for title in titles {
            let keys = [title.exactKey, title.nameKey, title.id].compactMap { $0 }
            let position: Int
            if let i = keys.flatMap({ index[$0] ?? [] }).first(where: { result[$0].matches(title) }) {
                result[i].merge(title)
                position = i
            } else {
                position = result.count
                result.append(title)
            }
            for key in keys where index[key]?.contains(position) != true { index[key, default: []].append(position) }
        }
        return result.sorted { a, b in
            if !newest && a.year != b.year { return (a.year ?? 0) > (b.year ?? 0) }
            if a.updated != b.updated { return a.updated > b.updated }
            if a.title != b.title { return a.title.localizedStandardCompare(b.title) == .orderedAscending }
            return a.id < b.id
        }
    }
}

struct VodGenre: Sendable {
    let id: Int
    let name: String
    let section: VodSection

    static func parse(_ data: Data) throws -> [Self] {
        let json = try OnlineCatalog.vodObject(data)
        guard let rows = json["class"] as? [[String: Any]], !rows.isEmpty, rows.count <= 512 else {
            throw OnlineError.unsupported
        }
        var names = [Int: String]()
        var parents = [Int: Int]()
        for row in rows {
            guard let id = Int(row.text("type_id")), id > 0 else { continue }
            names[id] = row.text("type_name")
            parents[id] = Int(row.text("type_pid")) ?? 0
        }

        // MacCMS parent IDs return only records assigned directly to that
        // node. Query each leaf by its own provider-specific numeric ID.
        let groups = Set(parents.values)
        return names.keys.sorted().compactMap { id in
            guard !groups.contains(id), let name = names[id], !name.isEmpty,
                  name != "预告片", name != "电影解说" else { return nil }
            let parent = names[parents[id] ?? 0] ?? ""
            guard let section = VodSection.classify(name) ?? VodSection.classify(parent) else { return nil }
            return Self(id: id, name: name == "记录片" ? "纪录片" : name, section: section)
        }
    }
}

struct VodPage {
    var titles: [VodTitle]
    var more: Bool

    static func parse(_ data: Data, source: OnlineSource, page: Int = 1, genre: VodGenre? = nil,
                      query: VodQuery = VodQuery(), detailID: String? = nil) throws -> Self {
        let json = try OnlineCatalog.vodObject(data)
        guard let rows = json["list"] as? [[String: Any]], rows.count <= 10_000 else {
            throw OnlineError.unsupported
        }
        let pages = min(10_000, Int(json.text("pagecount")) ?? 1)
        let keyword = VodTitle.normalized(query.search)
        let titles = rows.compactMap { row -> VodTitle? in
            guard let id = OnlineCatalog.vodID(row["vod_id"]), detailID == nil || id == detailID else { return nil }
            let name = row.text("vod_name")
            guard !name.isEmpty, !name.contains("://"), !name.hasPrefix("//") else { return nil }
            let type = row.text("type_name")
            guard let section = genre?.section ?? VodSection.classify(type),
                  query.section == nil || query.section == section else { return nil }
            if let genre, let actual = Int(row.text("type_id")), actual != genre.id { return nil }
            if !keyword.isEmpty, !VodTitle.normalized(name).contains(keyword),
               !VodTitle.normalized(row.text("vod_sub", limit: 512)).contains(keyword) { return nil }
            let year = Int(row.text("vod_year")).flatMap { (1800...2100).contains($0) ? $0 : nil }
            guard query.year == nil || query.year == year else { return nil }
            let area = row.text("vod_area")
            guard query.area.isEmpty || area.contains(query.areaTerm) else { return nil }
            let rating = Double(row.text("vod_douban_score")).flatMap { $0 > 0 && $0 <= 10 ? $0 : nil }
            let db = Int(row.text("vod_douban_id")).flatMap { $0 > 0 ? $0 : nil }
            let poster = OnlineAddress.resolve(row.text("vod_pic", limit: 4096), relativeTo: source.url)
            return VodTitle(id: source.id.uuidString + "/" + id, title: name, year: year, section: section,
                            genre: genre?.name ?? type, area: area, poster: poster,
                            overview: row.synopsis(for: name), rating: rating, remarks: row.text("vod_remarks"),
                            actors: row.text("vod_actor"), director: row.text("vod_director"),
                            variants: [VodVariant(sourceID: source.id, detailID: id)],
                            doubanID: db, updated: row.text("vod_time"), language: row.dub)
        }
        return Self(titles: titles, more: page < pages && !rows.isEmpty)
    }
}

private extension Dictionary where Key == String, Value == Any {
    var dub: String {
        switch text("vod_lang") {
        case "粤语", "广东话": return "粤语"
        case "汉语普通话", "普通话", "国语": return "国语"
        default: return ""
        }
    }

    func text(_ key: String, limit: Int = 160) -> String {
        if let n = self[key] as? NSNumber, CFGetTypeID(n) == CFNumberGetTypeID() { return n.stringValue }
        guard let text = self[key] as? String else { return "" }
        return String(text.unicodeScalars.prefix(limit).filter { !CharacterSet.controlCharacters.contains($0) })
            .trimmingCharacters(in: .whitespacesAndNewlines)
    }

    func synopsis(for title: String) -> String {
        for key in ["vod_content", "vod_blurb"] {
            let value = text(key, limit: 4096)
                .replacingOccurrences(of: "<[^>]*>", with: " ", options: .regularExpression)
                .replacingOccurrences(of: "&nbsp;", with: " ")
                .replacingOccurrences(of: "&amp;", with: "&")
                .replacingOccurrences(of: "&quot;", with: "\"")
                .split(whereSeparator: \.isWhitespace).joined(separator: " ")
            if !value.isEmpty, value != title, !value.hasPrefix("暂无"), !value.contains("://") {
                return String(value.prefix(1000))
            }
        }
        return ""
    }
}
