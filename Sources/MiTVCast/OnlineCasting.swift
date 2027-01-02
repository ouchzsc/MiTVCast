import CastCore
import Foundation
import Observation

struct OnlineTarget: Identifiable, Equatable {
    let name: String
    let receiver: Renderer
    var id: String { receiver.id + "|" + (receiver.receiverID ?? "") }

    static func list(_ televisions: [Television]) -> [Self] {
        televisions.compactMap { tv in
            guard let receiver = tv.services.first(where: \.isReceiver) else { return nil }
            return OnlineTarget(name: tv.displayName, receiver: receiver)
        }
    }
}

struct OnlineSelection {
    let item: OnlineItem
    let kind: OnlineKind
    let series: String?
    var title: String { item.castTitle(kind: kind, series: series) }
}

extension OnlineLibraryModel {
    func selection(for item: OnlineItem) -> OnlineSelection? {
        guard !loading, !importing, item.detailID == nil, let url = item.url,
              OnlineAddress.isMedia(url, kind: kind), visibleItems.contains(item) else { return nil }
        return OnlineSelection(item: item, kind: kind, series: screen.detail?.title)
    }
}

@MainActor protocol OnlineTransport: AnyObject {
    func castOnline(item: OnlineItem, kind: OnlineKind, series: String?) async throws
    func onlineSnapshot() throws -> ReceiverClient.OnlineSnapshot?
    func play() async throws
    func pause() async throws
    func seek(to seconds: Int) async throws
    func stop() async throws
    func disconnect()
}

extension ReceiverClient: OnlineTransport {}

/// The TV reads the selected stream directly. Closing this control connection
/// must never send stop. Only a matching TV report can confirm a new session.
@MainActor @Observable
final class OnlineCasting {
    struct Playback: Identifiable {
        let id = UUID()
        let target: OnlineTarget
        let title: String
        let live: Bool
        var state: String?
        var elapsed = 0
        var duration = 0
        var canToggle: Bool { state == "PLAYING" || state == "PAUSED_PLAYBACK" }
        var hasTimeline: Bool { !live && duration > 0 }
        var canSeek: Bool { canToggle && hasTimeline }
        var status: String {
            switch state {
            case "PLAYING": return "正在播放"
            case "PAUSED_PLAYBACK": return "已暂停"
            case "TRANSITIONING": return "正在缓冲"
            default: return "正在连接"
            }
        }
    }

    private let make: @MainActor (Renderer) -> OnlineTransport
    private(set) var active: Playback?
    private(set) var pending: Playback?
    private(set) var sending = false
    var problem: String?
    @ObservationIgnored private var opening: OnlineTransport?
    @ObservationIgnored private var player: OnlineTransport?
    @ObservationIgnored private var startTask: Task<Void, Never>?
    @ObservationIgnored private var monitor: Task<Void, Never>?

    init(make: @escaping @MainActor (Renderer) -> OnlineTransport = { ReceiverClient($0) }) {
        self.make = make
    }

    func start(_ choice: OnlineSelection, to target: OnlineTarget, available: [OnlineTarget]) {
        guard pending == nil, !sending else { return }
        guard target.receiver.isReceiver, available.contains(target) else {
            problem = "电视已离线或设备已变化，请重新选择。"
            return
        }
        guard active == nil || active?.target.id == target.id else {
            problem = "请先停止播放或断开控制，再切换到另一台电视。"
            return
        }
        problem = nil
        let client = make(target.receiver)
        opening = client
        pending = Playback(target: target, title: choice.title, live: choice.kind == .live)
        startTask = Task { [weak self] in
            do {
                try Task.checkCancellation()
                try await client.castOnline(item: choice.item, kind: choice.kind, series: choice.series)
                while !Task.isCancelled {
                    guard let self, self.opening === client || self.player === client else { return }
                    if let report = try client.onlineSnapshot() {
                        if report.state == "STOPPED" { self.finish(client); return }
                        if self.opening === client {
                            // Keep the existing control socket until the replacement is acknowledged.
                            self.clearPlayer()
                            self.player = client
                            self.monitor = self.startTask
                            self.active = self.pending
                            self.opening = nil
                            self.startTask = nil
                            self.pending = nil
                        }
                        if self.active?.state != report.state { self.active?.state = report.state }
                        if self.active?.elapsed != report.elapsed { self.active?.elapsed = report.elapsed }
                        if self.active?.duration != report.duration { self.active?.duration = report.duration }
                    }
                    try await Task.sleep(for: .milliseconds(250))
                }
            } catch {
                guard !Task.isCancelled else { return }
                self?.finish(client, error: error)
            }
        }
    }

    enum Action { case toggle, backward, forward, seek(Int), stop }

    func control(_ action: Action, id: UUID) async {
        guard let player, let active, active.id == id, pending == nil, !sending else { return }
        sending = true
        defer { if self.player === player { sending = false } }
        func seek(to seconds: Int) async throws {
            guard active.canSeek else { return }
            // The TV accepts seek commands up to seven days.
            try await player.seek(to: max(0, min(active.duration - 1, seconds, 604_800)))
        }
        do {
            // The receiver heartbeat confirms control changes, not the send.
            switch action {
            case .stop: try await player.stop()
            case .toggle:
                if active.state == "PAUSED_PLAYBACK" { try await player.play() }
                else if active.state == "PLAYING" { try await player.pause() }
            case .backward: try await seek(to: active.elapsed - 15)
            case .forward: try await seek(to: active.elapsed + 15)
            case .seek(let seconds): try await seek(to: seconds)
            }
        } catch {
            finish(player, error: error)
        }
    }

    func cancelPending() {
        startTask?.cancel()
        startTask = nil
        opening?.disconnect()
        opening = nil
        pending = nil
    }

    func disconnect() {
        cancelPending()
        clearPlayer()
    }

    private func clearPlayer() {
        monitor?.cancel()
        monitor = nil
        player?.disconnect()
        player = nil
        active = nil
        sending = false
    }

    private func finish(_ channel: OnlineTransport, error: Error? = nil) {
        if opening === channel { cancelPending() }
        else if player === channel { clearPlayer() }
        else { return }
        if let error { problem = error.localizedDescription }
    }
}
