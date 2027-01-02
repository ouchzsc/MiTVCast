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
    @ObservationIgnored private var progress: ((Double, Double) -> Void)?
    @ObservationIgnored private(set) var retrySeconds = 0.0

    // AVPlayer can briefly report zero or the requested (not yet decoded)
    // time during a seek. Neither is a reliable resume position.
    private enum Position {
        case resume(Double), seeking(UUID), confirmed, interrupted
    }
    @ObservationIgnored private var position: Position = .confirmed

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

    func start(url: URL, live: Bool, startSeconds: Double = 0,
               progress: ((Double, Double) -> Void)? = nil) {
        stop()
        self.live = live
        if !live {
            self.progress = progress
            if startSeconds.isFinite, startSeconds > 0 {
                retrySeconds = startSeconds
                position = .resume(startSeconds)
            }
        }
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
                        let complete = self.progress
                        self.shutdown()
                        self.finished = true
                        if self.duration > 0 {
                            self.elapsed = self.duration
                            complete?(self.duration, self.duration)
                        }
                    } else {
                        self.fail()
                    }
                }
            }
            observers.append(token)
        }
        player.replaceCurrentItem(with: item)
        if case .resume = position { return }
        if !paused { player.play() }
    }

    private func update() {
        guard player.status != .failed, player.currentItem?.status != .failed else { fail(); return }
        if let item = player.currentItem, item.status == .readyToPlay {
            let length = item.duration.seconds
            if !live, length.isFinite, length > 0, length <= Double(Int32.max) { duration = length }
            if case let .resume(start) = position {
                if duration > 0 {
                    if start < duration - 0.15 { seek(start) }
                    else { position = .confirmed }
                }
                // Some playlists only publish a duration after playback begins.
                if !paused, player.timeControlStatus == .paused { player.play() }
            }
            if case .seeking = position {
                loading = !paused
            } else {
                let time = item.currentTime().seconds
                if time.isFinite, time >= 0, time != elapsed {
                    elapsed = time
                    lastProgress = .now
                }
                checkpoint(at: time)
                loading = !paused && player.timeControlStatus == .waitingToPlayAtSpecifiedRate
            }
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
            checkpoint(force: true)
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
        let token = UUID()
        position = .seeking(token)
        player.seek(to: CMTime(seconds: target, preferredTimescale: 600),
                    toleranceBefore: .zero, toleranceAfter: .zero) { [weak self] finished in
            Task { @MainActor in
                guard let self, case .seeking(token) = self.position else { return }
                self.position = finished ? .confirmed : .interrupted
            }
        }
    }

    private func checkpoint(at time: Double? = nil, force: Bool = false) {
        guard let progress, case .confirmed = position, duration > 0,
              let item = player.currentItem, item.status == .readyToPlay else { return }
        let current = time ?? item.currentTime().seconds
        guard current.isFinite, current > 0, current < duration, current != retrySeconds,
              force || abs(current - retrySeconds) >= 5 else { return }
        retrySeconds = current
        progress(current, duration)
    }

    private func fail() {
        checkpoint(force: true)
        shutdown()
        failure = live ? "直播连接中断，请检查网络或稍后重试。" : "无法播放这部视频，请检查网络或更换片源。"
    }

    private func shutdown() {
        position = .confirmed
        progress = nil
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
        checkpoint(force: true)
        shutdown()
        retrySeconds = 0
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
