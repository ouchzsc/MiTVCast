import Foundation

/// The raw byte is part of the signed MCD1 request. Keep the original three
/// values stable even when reordering the Mac's quality menu.
public enum DesktopQuality: UInt8, CaseIterable, Sendable {
    case native = 5
    case uhd = 4
    case qhd = 3
    case smooth = 2
    case sharp = 1
    case standard = 0

    public var fps: Int { self == .smooth ? 60 : 30 }
    public var requiresNewHost: Bool { rawValue >= 3 }

    /// Fixed modes fit inside a rectangle. Native follows the monitor's
    /// aspect and orientation, including portrait and ultrawide displays.
    public var limit: (width: Int, height: Int)? {
        switch self {
        case .native: return nil
        case .uhd: return (3840, 2160)
        case .qhd: return (2560, 1440)
        case .smooth, .sharp: return (1920, 1080)
        case .standard: return (1280, 720)
        }
    }

    // Preserve per-computer preferences saved by older Mac versions.
    public var preference: String {
        guard let limit else { return "native30" }
        return "\(limit.height)p\(fps)"
    }

    public init(preference: String?) {
        self = Self.allCases.first { $0.preference == preference } ?? .smooth
    }

    func negotiatedSize(_ header: Data) throws -> CGSize {
        let invalid = PeerFailure("Windows 返回的桌面尺寸无效，请检查显示器或降低画质。")
        guard header.count == 4 else { throw invalid }
        let w = header.prefix(2).reduce(0) { ($0 << 8) | Int($1) }
        let h = header.suffix(2).reduce(0) { ($0 << 8) | Int($1) }
        if self == .native && w == 0 && h == 0 {
            throw PeerFailure("主屏分辨率超出支持范围，请选择 4K 或更低的固定档位。")
        }
        guard (2...4096).contains(w), (2...4096).contains(h), w.isMultiple(of: 2), h.isMultiple(of: 2),
              w * h <= 4096 * 2160 else { throw invalid }
        if let limit, w > limit.width || h > limit.height { throw invalid }
        return CGSize(width: w, height: h)
    }
}
