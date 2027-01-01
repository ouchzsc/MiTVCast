import AVFoundation
import Observation

@MainActor protocol OnlinePlayerRelay: AnyObject {
    func start() async throws -> URL
    func stop()
}

extension OnlineRelay: OnlinePlayerRelay {}

/// Online playback is isolated from the LAN library and never passes its
/// original URL (or an arbitrary redirect) to AVFoundation.
@MainActor @Observable
final class OnlinePlayerSession {
    typealias Factory = @MainActor (URL) throws -> any OnlinePlayerRelay

    private(set) var player = AVPlayer()
    private(set) var elapsed = 0.0
    private(set) var duration = 0.0
    private(set) var paused = true
    private(set) var loading = false
    private(set) var finished = false
    private(set) var failure: String?

    private let makeRelay: Factory
    @ObservationIgnored private var relay: (any OnlinePlayerRelay)?
    @ObservationIgnored private var opening: Task<Void, Never>?
    @ObservationIgnored private var clock: Task<Void, Never>?
    @ObservationIgnored private var observers: [NSObjectProtocol] = []
    @ObservationIgnored private var lastProgress = ContinuousClock.now
    @ObservationIgnored private var live = false

    init(makeRelay: @escaping Factory = { try OnlineRelay($0) }) {
        self.makeRelay = makeRelay
    }

    static func isLocalEndpoint(_ url: URL) -> Bool {
        guard let parts = URLComponents(url: url, resolvingAgainstBaseURL: true),
              parts.scheme == "http", parts.percentEncodedHost == "127.0.0.1",
              let port = parts.port, (1...65535).contains(port),
              parts.user == nil, parts.password == nil, parts.query == nil, parts.fragment == nil,
              ["mp4", "m3u8"].contains(url.pathExtension.lowercased()) else { return false }
        return true
    }

    func start(url: URL, live: Bool) {
        stop()
        self.live = live
        loading = true
        paused = false
        lastProgress = .now
        if player.status == .failed {
            let muted = player.isMuted
            player = AVPlayer()
            player.isMuted = muted
        }
        player.allowsExternalPlayback = false
        do {
            let bridge = try makeRelay(url)
            relay = bridge
            opening = Task { @MainActor [weak self] in
                do {
                    try Task.checkCancellation()
                    let local = try await bridge.start()
                    try Task.checkCancellation()
                    guard let self, self.relay === bridge else { return }
                    guard Self.isLocalEndpoint(local) else { self.fail(); return }
                    self.attach(local)
                } catch {
                    if !Task.isCancelled { self?.fail() }
                }
            }
        } catch {
            fail()
            return
        }
        clock = Task { @MainActor [weak self] in
            while !Task.isCancelled {
                do { try await Task.sleep(for: .milliseconds(200)) } catch { return }
                guard let self else { return }
                self.update()
            }
        }
    }

    private func attach(_ url: URL) {
        // MP4 data must be self-contained. HLS needs references to the other
        // opaque resources on this listener, never to files or another site.
        let restrictions: AVAssetReferenceRestrictions = url.pathExtension.lowercased() == "mp4" ? .forbidAll :
            [.forbidCrossSiteReference, .forbidRemoteReferenceToLocal, .forbidLocalReferenceToRemote,
             .forbidLocalReferenceToLocal]
        let asset = AVURLAsset(url: url, options: [
            AVURLAssetReferenceRestrictionsKey: NSNumber(value: restrictions.rawValue),
            AVURLAssetShouldSupportAliasDataReferencesKey: false
        ])
        let item = AVPlayerItem(asset: asset)
        for name in [AVPlayerItem.didPlayToEndTimeNotification, AVPlayerItem.failedToPlayToEndTimeNotification] {
            let token = NotificationCenter.default.addObserver(forName: name, object: item, queue: .main) {
                [weak self, weak item] _ in
                Task { @MainActor in
                    guard let self, let item, self.player.currentItem === item else { return }
                    if name == AVPlayerItem.didPlayToEndTimeNotification && !self.live {
                        self.shutdown()
                        self.finished = true
                        if self.duration > 0 { self.elapsed = self.duration }
                    } else {
                        self.fail()
                    }
                }
            }
            observers.append(token)
        }
        player.replaceCurrentItem(with: item)
        if !paused { player.play() }
    }

    private func update() {
        guard player.status != .failed, player.currentItem?.status != .failed else { fail(); return }
        if let item = player.currentItem, item.status == .readyToPlay {
            let length = item.duration.seconds
            if !live, length.isFinite, length > 0, length <= Double(Int32.max) { duration = length }
            let time = item.currentTime().seconds
            if time.isFinite, time >= 0, time != elapsed {
                elapsed = time
                lastProgress = .now
            }
            loading = !paused && player.timeControlStatus == .waitingToPlayAtSpecifiedRate
        }
        // A paused stream may legitimately make no progress. Opening and
        // buffering, including a stalled relay, must always be recoverable.
        if (!paused || loading) && lastProgress.duration(to: .now) > .seconds(30) { fail() }
    }

    func toggle() {
        guard relay != nil else { return }
        paused.toggle()
        if paused {
            player.pause()
        } else {
            lastProgress = .now
            if player.currentItem != nil { player.play() }
        }
    }

    func seek(_ seconds: Double) {
        guard !live, seconds.isFinite, duration > 0, player.currentItem?.status == .readyToPlay else { return }
        let target = max(0, min(seconds, duration - 0.15))
        elapsed = target
        lastProgress = .now
        player.seek(to: CMTime(seconds: target, preferredTimescale: 600))
    }

    private func fail() {
        shutdown()
        failure = live ? "直播连接中断，请检查网络或稍后重试。" : "无法播放这部视频，请检查网络或更换片源。"
    }

    private func shutdown() {
        opening?.cancel()
        opening = nil
        clock?.cancel()
        clock = nil
        observers.forEach { NotificationCenter.default.removeObserver($0) }
        observers.removeAll()
        player.pause()
        player.currentItem?.cancelPendingSeeks()
        player.replaceCurrentItem(with: nil)
        relay?.stop()
        relay = nil
        loading = false
        paused = true
    }

    func stop() {
        shutdown()
        failure = nil
        finished = false
        elapsed = 0
        duration = 0
    }

    deinit {
        opening?.cancel()
        clock?.cancel()
        observers.forEach { NotificationCenter.default.removeObserver($0) }
        if let relay { Task { @MainActor in relay.stop() } }
    }
}
