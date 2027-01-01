import Foundation

/// The raw byte is part of the signed MCD1 request. Never renumber old modes.
public enum DesktopQuality: UInt8, CaseIterable, Sendable {
    case standard = 0, sharp = 1, smooth = 2
    case qhd = 3, uhd = 4, native = 5
    case qhd60 = 6, uhd60 = 7, native60 = 8

    public enum Resolution: CaseIterable, Sendable {
        case native, uhd, qhd, fullHD, hd

        /// Keep the frame rate when switching resolution. 720p is always 30 FPS.
        public func quality(fps: Int) -> DesktopQuality {
            switch self {
            case .native: return fps == 60 ? .native60 : .native
            case .uhd: return fps == 60 ? .uhd60 : .uhd
            case .qhd: return fps == 60 ? .qhd60 : .qhd
            case .fullHD: return fps == 60 ? .smooth : .sharp
            case .hd: return .standard
            }
        }

        // Native follows the monitor, including portrait and ultrawide displays.
        public var limit: (width: Int, height: Int)? {
            switch self {
            case .native: return nil
            case .uhd: return (3840, 2160)
            case .qhd: return (2560, 1440)
            case .fullHD: return (1920, 1080)
            case .hd: return (1280, 720)
            }
        }
    }

    public var resolution: Resolution {
        switch self {
        case .native, .native60: return .native
        case .uhd, .uhd60: return .uhd
        case .qhd, .qhd60: return .qhd
        case .smooth, .sharp: return .fullHD
        case .standard: return .hd
        }
    }

    public var fps: Int {
        switch self {
        case .smooth, .qhd60, .uhd60, .native60: return 60
        default: return 30
        }
    }

    public var minimumHostVersion: String? {
        switch self {
        case .native60, .uhd60, .qhd60: return "1.9.4"
        case .native, .uhd, .qhd: return "1.9.3"
        default: return nil
        }
    }

    public var requiresNewHost: Bool { minimumHostVersion != nil }
    public var limit: (width: Int, height: Int)? { resolution.limit }

    // Preserve per-computer preferences saved by older Mac versions.
    public var preference: String {
        guard let limit else { return "native\(fps)" }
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
        if resolution == .native && w == 0 && h == 0 {
            throw PeerFailure("主屏分辨率超出支持范围，请选择 4K 或更低的固定档位。")
        }
        guard (2...4096).contains(w), (2...4096).contains(h), w.isMultiple(of: 2), h.isMultiple(of: 2),
              w * h <= 4096 * 2160 else { throw invalid }
        if let limit, w > limit.width || h > limit.height { throw invalid }
        return CGSize(width: w, height: h)
    }
}
