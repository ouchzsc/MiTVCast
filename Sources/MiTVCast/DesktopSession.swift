import AppKit
import CastCore
import DesktopKit
import Observation

enum DesktopQuality: String, CaseIterable {
    case smooth = "720p · 60 FPS"
    case standard = "1080p · 60 FPS"
    case economy = "1080p · 30 FPS"

    var width: Int32 { self == .smooth ? 1280 : 1920 }
    var height: Int32 { self == .smooth ? 720 : 1080 }
    var fps: Int32 { self == .economy ? 30 : 60 }
    var size: CGSize { CGSize(width: Int(width), height: Int(height)) }
}

@MainActor @Observable
final class DesktopSession {
    enum Phase: Equatable {
        case idle, checking, pairing(String), starting, live, failed(String)
    }

    let device: PeerComputer
    let link: PeerControl
    var quality = DesktopQuality.standard
    private(set) var phase = Phase.idle
    private(set) var metrics = ""
    private(set) var muted = false
    private(set) var hasTrust = false
    private(set) var canvas: DesktopCanvas?
    @ObservationIgnored weak var window: NSWindow?
    @ObservationIgnored private var transport: DesktopTransport?
    @ObservationIgnored private var work: Task<Void, Never>?
    @ObservationIgnored private var monitor: Task<Void, Never>?
    private var folder: URL {
        URL.applicationSupportDirectory.appending(path: "MiTVCast/Desktop").appending(path: device.id)
    }
    private var record: URL { folder.appending(path: "desktop.pair") }
    var busy: Bool {
        switch phase {
        case .idle, .failed: return false
        default: return true
        }
    }

    init(device: PeerComputer, link: PeerControl) {
        self.device = device
        self.link = link
        hasTrust = FileManager.default.fileExists(atPath: record.path)
    }

    func forget() {
        guard !busy, hasTrust else { return }
        do {
            try FileManager.default.removeItem(at: record)
            hasTrust = false
            phase = .idle
        } catch { phase = .failed("无法移除本机授权记录，请检查个人应用目录权限。") }
    }

    func connect() {
        guard !busy, let destination = link.desktopDestination(for: device) else {
            if !busy { phase = .failed("设备离线、地址已变化或权限已关闭。请关闭窗口并重新选择电脑。") }
            return
        }
        phase = .checking
        work = Task { [weak self] in
            guard let self, !Task.isCancelled else { return }
            do {
                let session = try DesktopTransport(address: destination.address, directory: self.folder)
                self.transport = session
                self.observe(session)
                let pairing = try await session.prepare()
                try Task.checkCancellation()
                if pairing {
                    let pin = String(format: "%04d", Int.random(in: 0...9999))
                    self.phase = .pairing(pin)
                    try await session.pair(pin)
                    try Task.checkCancellation()
                    self.hasTrust = true
                }
                guard self.link.desktopDestination(for: self.device) == destination else {
                    throw PeerFailure("设备地址或权限已变化，请重新选择电脑。")
                }
                self.phase = .starting
                session.media.setMuted(self.muted)
                try await session.start(self.quality)
                try Task.checkCancellation()
                self.canvas = DesktopCanvas(media: session.media, size: self.quality.size)
                self.phase = .live
            } catch {
                if !Task.isCancelled { self.stop(reason: error.localizedDescription) }
            }
        }
    }

    private func observe(_ session: DesktopTransport) {
        monitor = Task { [weak self] in
            var lastFrames: Int32 = 0
            var lastSample = ProcessInfo.processInfo.systemUptime
            var lastFrame = lastSample
            while !Task.isCancelled {
                do { try await Task.sleep(for: .seconds(1)) } catch { return }
                guard let self, self.transport === session else { return }
                guard self.link.desktopDestination(for: self.device) != nil else {
                    self.stop(reason: "设备离线、权限已关闭或地址已变化。请重新选择电脑。")
                    return
                }
                guard self.phase == .live else {
                    lastFrame = ProcessInfo.processInfo.systemUptime
                    lastSample = lastFrame
                    continue
                }
                var code: Int32 = 0
                if mt_ended(session.handle, &code) {
                    self.stop(reason: code == 0 ? "Windows 已结束桌面会话。" : "串流中断（\(code)）。请确认连接后重试。")
                    return
                }
                let frames = mt_frame_count(session.handle)
                let now = ProcessInfo.processInfo.systemUptime
                if frames != lastFrames { lastFrame = now }
                if now - lastFrame > 12 {
                    self.stop(reason: "未能显示桌面画面，请检查 Windows 显示器和编码器，或降低画质后再试。")
                    return
                }
                let fps = Int((Double(frames - lastFrames) / max(0.01, now - lastSample)).rounded())
                let rtt = mt_rtt()
                self.metrics = "\(self.quality.height)p · \(fps) FPS" + (rtt >= 0 ? " · 往返 \(rtt) ms" : "")
                lastSample = now
                lastFrames = frames
            }
        }
    }

    func toggleMute() {
        muted.toggle()
        transport?.media.setMuted(muted)
    }

    func stop(reason: String? = nil) {
        canvas?.releaseInput()
        canvas = nil
        work?.cancel()
        work = nil
        monitor?.cancel()
        monitor = nil
        transport?.close()
        transport = nil
        metrics = ""
        hasTrust = FileManager.default.fileExists(atPath: record.path)
        phase = reason.map(Phase.failed) ?? .idle
    }
}

// Moonlight is process-global. Serialize all blocking calls, including teardown,
// so closing a window while pairing never races a new connection or frees its renderer.
@MainActor private final class DesktopTransport {
    private static let queue = DispatchQueue(label: "MiTVCast.Desktop", qos: .userInitiated)
    // Allocated before submitting work and freed on the serial queue after its last job.
    nonisolated(unsafe) let handle: OpaquePointer
    let media = DesktopMedia()
    private var closed = false

    init(address: String, directory: URL) throws {
        try FileManager.default.createDirectory(at: directory.deletingLastPathComponent(),
                                                withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
        let context = Unmanaged.passUnretained(media).toOpaque()
        guard let pointer = mt_create(address, directory.path, context, { renderer, buffer, count in
            guard let renderer, let buffer else { return false }
            let media = Unmanaged<DesktopMedia>.fromOpaque(renderer).takeUnretainedValue()
            return autoreleasepool {
                media.submitVideo(Data(bytesNoCopy: UnsafeMutableRawPointer(mutating: buffer),
                                       count: Int(count), deallocator: .none))
            }
        }, { renderer, buffer, count in
            guard let renderer, let buffer else { return }
            let media = Unmanaged<DesktopMedia>.fromOpaque(renderer).takeUnretainedValue()
            media.submitAudio(Data(bytes: buffer, count: Int(count)))
        }) else { throw PeerFailure("无法初始化桌面连接，请检查个人应用目录权限。") }
        handle = pointer
    }

    func prepare() async throws -> Bool { try await perform { mt_prepare($0) } == 1 }

    func pair(_ pin: String) async throws {
        _ = try await perform { mt_pair($0, pin) }
    }

    func start(_ quality: DesktopQuality) async throws {
        _ = try await perform { mt_start($0, quality.width, quality.height, quality.fps) }
    }

    private func perform(_ call: @escaping @Sendable (OpaquePointer) -> Int32) async throws -> Int32 {
        guard !closed else { throw CancellationError() }
        return try await withCheckedThrowingContinuation { continuation in
            Self.queue.async { [self] in
                let result = call(handle)
                if result >= 0 { continuation.resume(returning: result) }
                else {
                    let message = mt_error(handle).map { String(cString: $0) } ?? ""
                    continuation.resume(throwing: PeerFailure(message.isEmpty ? "桌面连接失败，请稍后重试。" : message))
                }
            }
        }
    }

    func close() {
        guard !closed else { return }
        closed = true
        mt_interrupt(handle)
        media.stop()
        Self.queue.async { [self] in mt_close(handle) }
    }
}
