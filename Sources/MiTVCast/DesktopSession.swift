import AppKit
import CastCore
import Observation

// Only one change can be in flight. Keep the latest canvas even while the
// initial invitation or a previous encoder change is still being processed.
struct DesktopWindowSync {
    private(set) var latest: DesktopViewport?
    private(set) var sent: DesktopViewport?
    private(set) var pendingSince: ContinuousClock.Instant?

    static func viewport(points: CGSize, scale: CGFloat) -> DesktopViewport? {
        let w = points.width * scale, h = points.height * scale
        guard scale > 0, w.isFinite, h.isFinite, w >= 2, h >= 2 else { return nil }
        // The host already caps each picture dimension at 4096, so a larger
        // canvas axis cannot further constrain its aspect fit.
        return DesktopViewport(width: Int(min(w, 8192)) & ~1, height: Int(min(h, 8192)) & ~1)
    }

    mutating func measure(_ viewport: DesktopViewport?) {
        latest = viewport
    }

    mutating func start(_ viewport: DesktopViewport?) {
        sent = viewport
        pendingSince = nil
    }

    var needsResize: Bool { sent != nil && latest != nil && latest != sent && pendingSince == nil }

    mutating func request(now: ContinuousClock.Instant = .now) -> DesktopViewport? {
        guard needsResize else { return nil }
        pendingSince = now
        sent = latest
        return sent
    }

    mutating func acknowledge() { pendingSince = nil }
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
    private(set) var picture = ""
    private(set) var metrics = ""
    private(set) var legacyQuality: DesktopQuality?
    @ObservationIgnored private var sync = DesktopWindowSync()
    @ObservationIgnored private var resizeWork: Task<Void, Never>?
    private(set) var canvas: DesktopCanvas?
    @ObservationIgnored weak var window: NSWindow?
    @ObservationIgnored private var client: DesktopClient?
    @ObservationIgnored private var media: DesktopMedia?
    @ObservationIgnored private var work: Task<Void, Never>?
    @ObservationIgnored private var monitor: Task<Void, Never>?

    private static let changed = "设备离线、地址已变化或权限已关闭。请返回设备首页重新选择这台电脑。"

    var busy: Bool {
        switch phase {
        case .idle, .failed: return false
        default: return true
        }
    }

    static func qualityKey(for id: String) -> String { "MiTVCast.desktop.quality." + id }

    init(device: PeerComputer, link: PeerControl, defaults: UserDefaults = .standard) {
        self.device = device
        self.link = link
        self.defaults = defaults
        qualityKey = Self.qualityKey(for: device.id)
        quality = DesktopQuality(preference: defaults.string(forKey: qualityKey))
    }

    // Preserve the user's choice across DHCP changes and encoder fallbacks.
    func selectQuality(_ choice: DesktopQuality) {
        guard !busy else { return }
        quality = choice
        defaults.set(choice.preference, forKey: qualityKey)
        phase = .idle
    }

    func measure(_ viewport: DesktopViewport?) {
        guard sync.latest != viewport else { return }
        sync.measure(viewport)
        scheduleResize()
    }

    private func scheduleResize() {
        resizeWork?.cancel()
        guard phase == .live, sync.needsResize, let client else { return }
        resizeWork = Task { [weak self, weak client] in
            do { try await Task.sleep(for: .milliseconds(500)) } catch { return }
            guard let self, let client, self.client === client, let canvas = self.canvas else { return }
            // A drag or key press may have started during the debounce interval.
            if canvas.hasHeldInputs { self.scheduleResize(); return }
            guard let viewport = self.sync.request() else { return }
            canvas.beginResize()
            do { try client.requestResize(viewport) }
            catch { self.stop(reason: error.localizedDescription) }
        }
    }

    func connect() {
        guard !busy else { return }
        // A setup window may already be open when the user changes the
        // preference on the computer's page. Only a fresh request adopts it.
        quality = DesktopQuality(preference: defaults.string(forKey: qualityKey))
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
                // Request the invitation first. A Windows host that hasn't seen
                // this Mac yet only initiates mutual discovery for desk1.
                let invitation = try await self.link.openDesktop(self.device)
                try Task.checkCancellation()
                var mode = self.quality
                var viewport: DesktopViewport?
                if mode == .automatic {
                    let version = try await self.link.desktopHostVersion(self.device)
                    try Task.checkCancellation()
                    guard let measured = self.sync.latest else {
                        throw PeerFailure("暂时无法获取窗口大小，请展开窗口后重试。")
                    }
                    mode = mode.resolved(hostVersion: version, viewport: measured)
                    if mode == .automatic { viewport = measured }
                    else { self.legacyQuality = mode }
                }
                guard self.link.desktopDestination(for: self.device) == target else { throw PeerFailure(Self.changed) }
                self.phase = .starting
                let media = DesktopMedia()
                self.media = media
                self.sync.start(viewport)
                let size = try await client.start(invitation, quality: mode, viewport: viewport, media: media,
                                                  onResize: { [weak self, weak client] size in
                    guard let self, let client, self.client === client else { return }
                    self.canvas?.finishResize(size)
                    self.sync.acknowledge()
                    self.scheduleResize()
                }) { [weak self, weak client] reason in
                    guard let self, let client, self.client === client else { return }
                    self.stop(reason: reason)
                }
                try Task.checkCancellation()
                guard self.link.desktopDestination(for: self.device) == target else { throw PeerFailure(Self.changed) }
                self.canvas = DesktopCanvas(client: client, media: media, size: size, normalized: mode == .automatic)
                self.phase = .live
                self.scheduleResize()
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
                if let start = self.sync.pendingSince, now - start > .seconds(12) {
                    self.stop(reason: "Windows 调整画面超时，请重新连接或选择固定画质。")
                    return
                }
                let frames = client.frames
                if frames != lastFrames { lastFrame = now }
                if now - lastFrame > .seconds(12) {
                    self.stop(reason: "未能收到可显示的画面，请检查 Windows 的显示器和编码器，或降低画质后重试。")
                    return
                }
                let fps = Int((Double(frames - lastFrames) / ((now - lastSample) / .seconds(1))).rounded())
                let size = canvas.videoSize
                self.picture = "\(Int(size.width)) × \(Int(size.height)) · \(fps) 帧/秒"
                self.metrics = self.picture +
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
        resizeWork?.cancel()
        resizeWork = nil
        sync.start(nil)
        legacyQuality = nil
        previous?.close()
        media?.stop()
        media = nil
        picture = ""
        metrics = ""
        phase = reason.map(Phase.failed) ?? .idle
    }
}
