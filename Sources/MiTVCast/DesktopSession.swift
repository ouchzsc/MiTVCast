import AppKit
import CastCore
import Observation

enum DesktopQuality: String, CaseIterable {
    case smooth = "1080p60"
    case sharp = "1080p30"
    case standard = "720p30"

    var width: Int { self == .standard ? 1280 : 1920 }
    var height: Int { self == .standard ? 720 : 1080 }
    var fps: Int { self == .smooth ? 60 : 30 }
    var title: String { "\(height)p · \(fps) FPS" }
}

@MainActor @Observable
final class DesktopSession {
    enum Phase: Equatable {
        case idle, requesting, starting, live, failed(String)
    }

    let device: PeerComputer
    private let link: PeerControl
    private let defaults: UserDefaults
    private let qualityKey: String
    private(set) var quality: DesktopQuality
    private(set) var phase = Phase.idle
    private(set) var metrics = ""
    private(set) var canvas: DesktopCanvas?
    @ObservationIgnored weak var window: NSWindow?
    @ObservationIgnored private var client: DesktopClient?
    @ObservationIgnored private var media: DesktopMedia?
    @ObservationIgnored private var work: Task<Void, Never>?
    @ObservationIgnored private var monitor: Task<Void, Never>?

    private static let changed = "设备离线、地址已变化或权限已关闭。请从「电脑互控」重新选择这台电脑。"

    var busy: Bool {
        switch phase {
        case .idle, .failed: return false
        default: return true
        }
    }

    init(device: PeerComputer, link: PeerControl, defaults: UserDefaults = .standard) {
        self.device = device
        self.link = link
        self.defaults = defaults
        qualityKey = "MiTVCast.desktop.quality." + device.id
        quality = defaults.string(forKey: qualityKey).flatMap(DesktopQuality.init(rawValue:)) ?? .smooth
    }

    // Preserve the user's choice across DHCP changes and encoder fallbacks.
    func selectQuality(_ choice: DesktopQuality) {
        guard !busy else { return }
        quality = choice
        defaults.set(choice.rawValue, forKey: qualityKey)
    }

    func connect() {
        guard !busy else { return }
        guard let target = link.desktopDestination(for: device) else {
            phase = .failed(Self.changed)
            return
        }
        let client = DesktopClient()
        self.client = client
        phase = .requesting
        observe(client, target: target)
        work = Task { [weak self] in
            guard let self, !Task.isCancelled else { return }
            do {
                let invitation = try await self.link.openDesktop(self.device)
                try Task.checkCancellation()
                guard self.link.desktopDestination(for: self.device) == target else { throw PeerFailure(Self.changed) }
                self.phase = .starting
                let media = DesktopMedia()
                self.media = media
                let size = try await client.start(invitation, width: self.quality.width, height: self.quality.height,
                                                  fps: self.quality.fps, media: media) { [weak self, weak client] reason in
                    guard let self, let client, self.client === client else { return }
                    self.stop(reason: reason)
                }
                try Task.checkCancellation()
                guard self.link.desktopDestination(for: self.device) == target else { throw PeerFailure(Self.changed) }
                guard (1...4096).contains(size.width), (1...4096).contains(size.height) else {
                    throw PeerFailure("对方返回的桌面尺寸无效，请重新连接。")
                }
                self.canvas = DesktopCanvas(client: client, media: media, size: size)
                self.phase = .live
            } catch {
                if self.client === client { self.stop(reason: error.localizedDescription) }
            }
        }
    }

    private func observe(_ client: DesktopClient, target: DesktopDestination) {
        monitor = Task { [weak self] in
            var lastFrames = 0
            var lastSample = ContinuousClock.now
            var lastFrame = lastSample
            let deadline = lastSample + .seconds(30)
            while !Task.isCancelled {
                do { try await Task.sleep(for: .seconds(1)) } catch { return }
                guard let self, self.client === client else { return }
                guard self.link.desktopDestination(for: self.device) == target else {
                    self.stop(reason: Self.changed)
                    return
                }
                let now = ContinuousClock.now
                guard let canvas = self.canvas else {
                    if now >= deadline {
                        self.stop(reason: "连接超时，请确认 Windows 上已开启桌面共享，并允许 MiTVCast 通过专用网络防火墙。")
                        return
                    }
                    lastFrame = now
                    lastSample = now
                    continue
                }
                let frames = client.frames
                if frames != lastFrames { lastFrame = now }
                if now - lastFrame > .seconds(12) {
                    self.stop(reason: "未能收到可显示的画面，请检查 Windows 的显示器和编码器，或降低画质后重试。")
                    return
                }
                let fps = Int((Double(frames - lastFrames) / ((now - lastSample) / .seconds(1))).rounded())
                let size = canvas.videoSize
                self.metrics = "\(Int(size.width)) × \(Int(size.height)) · \(fps) FPS" +
                    (client.encoderLabel.map { " · " + $0 } ?? "") +
                    (client.rtt.map { " · 往返 \($0) ms" } ?? "")
                lastSample = now
                lastFrames = frames
            }
        }
    }

    func stop(reason: String? = nil) {
        let previous = client
        client = nil
        canvas?.releaseInput()
        canvas = nil
        work?.cancel()
        work = nil
        monitor?.cancel()
        monitor = nil
        previous?.close()
        media?.stop()
        media = nil
        metrics = ""
        phase = reason.map(Phase.failed) ?? .idle
    }
}
