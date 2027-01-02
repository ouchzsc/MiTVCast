import Foundation

public enum OnlineKind: String, Codable, Sendable, CaseIterable {
    case live, vod
}

public struct OnlineItem: Identifiable, Equatable, Sendable {
    public let id: String
    public let title: String
    public let group: String
    public let url: URL?
    public let detailID: String?

    public init(id: String, title: String, group: String = "", url: URL? = nil, detailID: String? = nil) {
        self.id = id
        self.title = title
        self.group = group
        self.url = url
        self.detailID = detailID
    }

    /// A playlist can use a URL as its label. Keep addresses out of titles,
    /// including when a provider returns them for an entire series.
    public static func displayLabel(_ value: String, fallback: String) -> String {
        let text = value.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !text.isEmpty, !text.contains("://"), !text.contains("?"),
              !text.hasPrefix("//"), !text.lowercased().hasPrefix("www."),
              text.rangeOfCharacter(from: .controlCharacters) == nil else { return fallback }
        return String(text.prefix(160))
    }

    public func castTitle(kind: OnlineKind, series: String?) -> String {
        let name = Self.displayLabel(title, fallback: kind == .live ? "在线直播" : "在线视频")
        let show = Self.displayLabel(series ?? "", fallback: "")
        let label = show.isEmpty || show == name ? name : "\(show) · \(name)"
        return String(decoding: label.utf16.prefix(512), as: UTF16.self)
    }
}

public struct OnlineSite: Identifiable, Equatable, Sendable {
    public let id: String
    public let name: String
    public let api: URL

    public init(id: String, name: String, api: URL) {
        self.id = id
        self.name = name
        self.api = api
    }
}

public struct OnlinePage: Equatable, Sendable {
    public let items: [OnlineItem]
    public let sites: [OnlineSite]
    public let pages: Int

    public init(items: [OnlineItem] = [], sites: [OnlineSite] = [], pages: Int = 1) {
        self.items = items
        self.sites = sites
        self.pages = pages
    }
}

public enum OnlineError: LocalizedError, Sendable {
    case invalidURL, unsupported, tooLarge, empty, network, playback
    case duplicate, sourceLimit, storage

    public var errorDescription: String? {
        switch self {
        case .invalidURL: return "请使用公网 HTTPS 地址，去掉用户名、密码和片段标记。"
        case .unsupported: return "无法识别这个来源。请检查格式，或换用无需插件的直链。"
        case .tooLarge: return "订阅内容过多，请换用较小的片单。"
        case .empty: return "没有可用的节目。请检查来源是否提供可直接播放的 HTTPS 地址。"
        case .network: return "暂时无法连接这个来源，请检查网络或稍后重试。"
        case .playback: return "播放失败，请重试或换用这台 Mac 支持的视频。"
        case .duplicate: return "这个地址已经添加过了。"
        case .sourceLimit: return "来源数量已达上限，请先移除不再使用的来源。"
        case .storage: return "无法访问本机订阅，请检查存储空间和文件权限。"
        }
    }
}
