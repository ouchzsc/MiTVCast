import Foundation

/// Available physical pixels in the controller window. The host fits the
/// desktop inside these bounds and may send a smaller picture.
public struct DesktopViewport: Sendable, Equatable {
    public let width: Int
    public let height: Int

    public init?(width: Int, height: Int) {
        guard (2...8192).contains(width), (2...8192).contains(height),
              width.isMultiple(of: 2), height.isMultiple(of: 2) else { return nil }
        self.width = width
        self.height = height
    }

    fileprivate var request: Data {
        Data([5, UInt8(width >> 8), UInt8(truncatingIfNeeded: width),
              UInt8(height >> 8), UInt8(truncatingIfNeeded: height)])
    }
}

/// MCD1 has no resize request ID. Keep one request outstanding until the
/// matching size arrives, even when Windows returns the previous size.
struct DesktopWire {
    enum Header: Equatable {
        case heartbeat, resized, frame(Int)
    }

    private let quality: DesktopQuality
    private var pending: DesktopViewport?
    private(set) var size: CGSize?

    init(quality: DesktopQuality, viewport: DesktopViewport?) throws {
        guard (quality == .automatic) == (viewport != nil) else {
            throw PeerFailure("桌面画质与窗口尺寸不匹配。")
        }
        self.quality = quality
        pending = viewport
    }

    func answer(_ challenge: Data, using offer: DesktopInvitation) throws -> Data {
        var proof = try offer.answer(challenge, mode: quality.rawValue)
        if let pending { proof.append(pending.request) }
        return proof
    }

    mutating func requestResize(_ viewport: DesktopViewport) throws -> Data {
        guard quality == .automatic, size != nil, pending == nil else {
            throw PeerFailure("当前无法调整桌面尺寸。")
        }
        pending = viewport
        return viewport.request
    }

    mutating func acceptSize(_ header: Data) throws -> CGSize {
        guard size == nil || pending != nil else { throw PeerFailure("收到未请求的桌面尺寸。") }
        let actual = try quality.negotiatedSize(header)
        if let pending, actual.width > CGFloat(pending.width) || actual.height > CGFloat(pending.height) {
            throw PeerFailure("Windows 返回的桌面尺寸超出了窗口范围。")
        }
        size = actual
        pending = nil
        return actual
    }

    func packetHeader(_ length: UInt32) throws -> Header {
        switch length {
        case 0: return .heartbeat
        case UInt32.max where pending != nil && size != nil: return .resized
        case 5...8_388_608: return .frame(Int(length))
        default: throw PeerFailure("桌面帧长度无效。")
        }
    }
}
