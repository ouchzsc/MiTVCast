import AppKit
import AVFoundation
import CastCore
import Observation
import UniformTypeIdentifiers

@MainActor private protocol PlaybackControls {
    func play() async throws
    func pause() async throws
    func seek(to seconds: Int) async throws
    func stop() async throws
}

extension Transport: PlaybackControls {}
extension ReceiverClient: PlaybackControls {}

@MainActor @Observable
final class CastController {
    var televisions: [Television] = []
    var selected: Renderer?
    var searching = false
    var searchHint: String?
    var movie: URL?
    var fileSize: Int64 = 0
    var poster: NSImage?
    var duration = 0
    var elapsed = 0
    var active = false
    var playing = false
    var paused = false
    var busy = false
    var note: String?
    var warning: String?
    var received: Int64 = 0
    var audio: AudioCompatibility?
    var checkingAudio = false
    var compatibleAudio = false
    var estimatedTime = false
    let canEncode = AACStream.executable != nil
    let sharing: FolderShare
    let vodShare: VodShare
    let computers: ComputerControl
    let library: DesktopLibrary
    @ObservationIgnored private(set) var librarySession: UUID?

    init(defaults: UserDefaults = .standard) {
        sharing = FolderShare(defaults: defaults)
        vodShare = VodShare(defaults: defaults)
        computers = ComputerControl(defaults: defaults)
        library = DesktopLibrary(defaults: defaults, link: computers.link, television: sharing)
        library.owner = self
        sharing.owner = self
        computers.owner = self
    }

    @ObservationIgnored private var server = VideoServer()
    @ObservationIgnored private var previewTask: Task<Void, Never>?
    @ObservationIgnored private var pollTask: Task<Void, Never>?
    @ObservationIgnored private var monitor: PlaybackMonitor?
    @ObservationIgnored private var activity: NSObjectProtocol?
    @ObservationIgnored private var revision = 0
    @ObservationIgnored private var originalDuration = 0
    @ObservationIgnored private var preferred: Renderer?
    @ObservationIgnored private var pinnedService = false
    @ObservationIgnored private var dlna: [Renderer] = []
    @ObservationIgnored private var receivers: [Renderer] = []
    @ObservationIgnored private var manualReceiver: Renderer?
    @ObservationIgnored private let browser = ReceiverBrowser()
    @ObservationIgnored private var client: ReceiverClient?
    @ObservationIgnored private var librarySelection: LibraryVideo?
    @ObservationIgnored private var liveSource: AACStream?
    @ObservationIgnored private var clock = StreamClock()

    var fromLibrary: Bool { librarySelection != nil }
    var television: Television? { televisions.first { $0.id == selected?.ip } }
    var canCast: Bool { selected != nil && movie != nil && !active && !busy && !checkingAudio }
    var summary: String {
        if !active { return note ?? (movie == nil ? "本地视频" : "已选择视频") }
        if !playing { return received > 0 ? "正在缓冲" : "正在连接电视" }
        return paused ? "已暂停" : "正在播放"
    }
    var metadata: String {
        var parts = [movie?.pathExtension.uppercased() ?? "", Self.size(fileSize)]
        if duration > 0 { parts.append(Self.clock(duration)) }
        return parts.joined(separator: "   ·   ")
    }

    func discoverContinuously() async {
        updateVodShare()
        if !computers.link.enabled { sharing.pause() }
        sharing.restore()
        browser.start { [weak self] results in
            self?.receivers = results
            self?.sharing.update(results)
            self?.updateDevices()
        }
        defer { browser.stop() }
        while !Task.isCancelled {
            await refresh(silent: !televisions.isEmpty)
            do { try await Task.sleep(for: .seconds(televisions.isEmpty ? 10 : 45)) }
            catch { return }
        }
    }

    func refreshDevices() {
        computers.link.discover()
        Task { await refresh() }
    }

    func refresh(silent: Bool = false) async {
        guard !active, !searching else { return }
        searching = true
        if !silent { searchHint = nil }
        defer { searching = false }
        do {
            let results = try await Discovery.search()
            try Task.checkCancellation()
            dlna = results
            updateDevices()
        } catch is CancellationError { return }
        catch {
            dlna = []
            updateDevices()
            if !active && televisions.isEmpty { searchHint = error.localizedDescription }
        }
    }

    func updateVodShare() {
        var targets = receivers
        if let manualReceiver, !targets.contains(where: { $0.id == manualReceiver.id }) {
            targets.append(manualReceiver)
        }
        vodShare.update(OnlineTarget.list(Television.group(targets)), lanEnabled: computers.link.enabled)
    }

    private func updateDevices() {
        updateVodShare()
        guard !active else { return }
        var devices = receivers + dlna
        if let manualReceiver, !receivers.contains(where: { $0.id == manualReceiver.id }),
           let refreshed = try? ReceiverBrowser.manual(ip: manualReceiver.ip) {
            devices.append(refreshed)
        }
        televisions = Television.group(devices)
        selected = Television.preferred(in: televisions, previous: preferred, pinned: pinnedService)
        if let selected { preferred = selected }
        searchHint = selected == nil && !televisions.isEmpty ? "请选择要投屏的电视。" : nil
    }

    func addReceiver(_ address: String) throws {
        guard !active else { return }
        let ip = address.trimmingCharacters(in: .whitespacesAndNewlines)
        let device = try ReceiverBrowser.manual(ip: ip.hasSuffix(":18765") ? String(ip.dropLast(6)) : ip)
        manualReceiver = device
        select(device, pin: true)
        updateDevices()
    }

    func select(_ renderer: Renderer, pin: Bool = false) {
        guard !active else { return }
        selected = renderer
        preferred = renderer
        pinnedService = pin
        searchHint = nil
        warning = nil
        note = nil
    }

    func chooseMovie() {
        guard !active else { return }
        let picker = NSOpenPanel()
        picker.message = "选择要投到电视上的本地视频"
        picker.prompt = "选择视频"
        picker.allowedContentTypes = [.movie, .video] + ["mkv", "webm", "avi", "ts", "m2ts", "mts", "flv", "wmv", "vob", "rmvb", "ogv"].compactMap { UTType(filenameExtension: $0) }
        picker.canChooseDirectories = false
        picker.allowsMultipleSelection = false
        let completion: (NSApplication.ModalResponse) -> Void = { [weak self] result in
            if result == .OK, let url = picker.url { self?.load(url) }
        }
        if let window = NSApp.mainWindow {
            picker.beginSheetModal(for: window, completionHandler: completion)
        } else {
            picker.begin(completionHandler: completion)
        }
    }

    func load(_ url: URL) {
        guard !active else { warning = "请先停止当前投屏，再更换视频。"; return }
        guard url.isFileURL, VideoServer.mimeType(for: url) != "application/octet-stream" else {
            warning = "请选择本地视频文件，例如 MP4、MOV 或 MKV。"; return
        }
        guard let info = try? url.resourceValues(forKeys: [.isRegularFileKey, .fileSizeKey, .isReadableKey]),
              info.isRegularFile == true, info.isReadable == true, let size = info.fileSize, size > 0 else {
            warning = "文件为空或无法读取，请重新选择。"; return
        }
        clearMovie()
        movie = url
        fileSize = Int64(size)
        checkingAudio = true
        previewTask = Task { [weak self] in
            let asset = AVURLAsset(url: url)
            let info = await AudioCompatibility.inspect(url)
            guard !Task.isCancelled, let self else { return }
            self.audio = info
            self.compatibleAudio = self.canEncode && info?.recommended == true
            if !self.compatibleAudio { self.checkingAudio = false }
            // Negotiate live seeking on the very first load, after the
            // original duration is known even when a TV chose the movie.
            let seconds = (try? await asset.load(.duration))?.seconds ?? 0
            guard !Task.isCancelled else { return }
            self.checkingAudio = false
            if seconds.isFinite, seconds > 0, seconds < 1e8 {
                let total = Int(seconds.rounded(.up))
                self.originalDuration = total
                if !self.active || self.duration == 0 { self.duration = total }
            }
            let generator = AVAssetImageGenerator(asset: asset)
            generator.appliesPreferredTrackTransform = true
            generator.maximumSize = CGSize(width: 1240, height: 800)
            let time = CMTime(seconds: seconds.isFinite && seconds > 1 ? min(seconds * 0.15, 8) : 0, preferredTimescale: 600)
            if let frame = try? await generator.image(at: time), !Task.isCancelled {
                self.poster = NSImage(cgImage: frame.image, size: .zero)
            }
        }
    }

    func clearMovie() {
        guard !active else { return }
        previewTask?.cancel()
        checkingAudio = false
        compatibleAudio = false
        audio = nil
        librarySelection = nil
        librarySession = nil
        movie = nil
        fileSize = 0
        poster = nil
        duration = 0
        originalDuration = 0
        elapsed = 0
        note = nil
        warning = nil
    }

    func controlPlayback(_ op: PeerCommand) async throws -> String {
        guard !busy else { throw PeerFailure("对方正在操作，请稍后再试。") }
        switch op {
        case .play:
            guard !active, canCast, librarySelection == nil else {
                throw PeerFailure(active ? "正在投屏，暂停后请点「继续」。" : "请先在对方电脑上选好本地视频和电视。")
            }
            await cast()
            guard active else { throw PeerFailure("未能启动投屏，请检查电视连接。") }
            return "已开始投屏"
        case .pause, .resume:
            guard active && playing else { throw PeerFailure("对方暂无可控制的投屏。") }
            let shouldPause = op == .pause
            if paused != shouldPause { await perform(.toggle) }
            guard active && paused == shouldPause else { throw PeerFailure("电视未确认播放状态。") }
            return paused ? "已暂停" : "正在播放"
        case .stop:
            if !active { return "对方未投屏" }
            await perform(.stop)
            guard warning == nil else { throw PeerFailure("已停止传送，电视未确认停止。") }
            return "已停止投屏"
        default: throw PeerFailure("不支持的操作。")
        }
    }

    func cast() async {
        guard canCast, let file = movie, let tv = selected else { return }
        librarySelection = nil
        await begin(file, on: tv)
    }

    func playFromLibrary(_ video: LibraryVideo, on tv: Renderer, requestID: String? = nil,
                         session: UUID? = nil) async throws {
        // The remote may return to the list and select again before the next poll.
        if active, !busy, let client, (try? client.snapshot().state) == "STOPPED" { finish() }
        guard !active, !busy else { throw LibraryError.busy }
        select(tv)
        load(video.url)
        guard movie == video.url, warning == nil else { throw LibraryError.changed }
        librarySelection = video
        librarySession = session
        // Use the same audio detection as a file dropped onto the Mac.
        while checkingAudio {
            try await Task.sleep(for: .milliseconds(50))
        }
        try Task.checkCancellation()
        guard !active, !busy, movie == video.url, librarySelection != nil, selected?.ip == tv.ip,
              librarySession == session else {
            throw LibraryError.busy
        }
        selected = tv
        await begin(video.url, on: tv, requestID: requestID)
        if !active { throw LibraryError.playback }
    }

    func releaseLibrarySession(_ ticket: UUID) {
        guard librarySession == ticket else { return }
        if active { finish("共享已结束") }
        clearMovie()
    }

    func stopSharing() async {
        sharing.stop()
        if librarySelection != nil, librarySession == nil {
            if active { await perform(.stop) }
            clearMovie()
        }
    }

    private func begin(_ file: URL, on tv: Renderer, at seek: Int? = nil, requestID: String? = nil) async {
        pollTask?.cancel()
        revision += 1
        let token = revision
        active = true
        playing = false
        paused = false
        busy = true
        note = nil
        warning = nil
        elapsed = seek ?? 0
        estimatedTime = false
        received = 0
        duration = originalDuration
        let remote = Transport(tv)
        do {
            if tv.isReceiver, client == nil {
                let id = try VideoServer.mediaID(for: file, selection: librarySelection)
                let receiver = ReceiverClient(tv, mediaID: id)
                receiver.onLiveSeek = { [weak self, weak receiver] seconds in
                    guard let self, let receiver, self.client === receiver else { return }
                    let current = self.revision
                    Task { @MainActor [weak self, weak receiver] in
                        guard let self, let receiver, self.client === receiver, self.revision == current,
                              self.active, !self.busy, self.compatibleAudio, self.liveSource != nil,
                              self.movie != nil, (0..<self.duration).contains(seconds),
                              let state = try? receiver.snapshot(), state.state != "STOPPED" else { return }
                        await self.perform(.seek(seconds))
                    }
                }
                client = receiver
            }
            var offset = seek ?? 0
            if compatibleAudio, let client {
                offset = try await client.liveOffset(seek: seek)
                if seek == nil && duration > 0 && offset >= duration { offset = 0 }
            }
            guard token == revision else { return }
            elapsed = offset
            clock = StreamClock(offset: offset)
            let url: URL
            let candidate = VideoServer()
            let title = file.deletingPathExtension().lastPathComponent
            if compatibleAudio {
                let subtitle: Int?
                if client?.supportsSubtitleMKV == true {
                    let tracks = await SubtitleTrack.inspect(file, selection: librarySelection)
                    guard revision == token, !Task.isCancelled else { throw CancellationError() }
                    subtitle = SubtitleTrack.preferred(in: tracks)?.id
                } else {
                    subtitle = nil
                }
                let stream = try AACStream(file: file, offset: offset, selection: librarySelection,
                                           subtitleIndex: subtitle)
                liveSource = stream
                url = try await candidate.startStream(file: file, localIP: tv.localIP, tvIP: tv.ip,
                                                   source: stream, selection: librarySelection)
            } else {
                url = try await candidate.start(file: file, localIP: tv.localIP, tvIP: tv.ip, selection: librarySelection)
            }
            guard token == revision else { candidate.stop(); return }
            server.stop()
            server = candidate
            let remaining = max(0, duration - offset)
            if let receiver = client {
                try await receiver.cast(url: url, title: title, duration: remaining,
                                        live: compatibleAudio, offset: offset, requestID: requestID)
            } else if compatibleAudio {
                try await remote.castStream(url: url, title: title, duration: remaining)
            } else {
                try await remote.cast(url: url, title: title, mime: VideoServer.mimeType(for: file), size: fileSize)
            }
            guard token == revision else { return }
            if activity == nil {
                activity = ProcessInfo.processInfo.beginActivity(options: [.idleSystemSleepDisabled, .userInitiated],
                                                                 reason: "向电视传输本地视频")
            }
            monitor = PlaybackMonitor(mediaURL: url)
            busy = false
            let start = ProcessInfo.processInfo.systemUptime
            pollTask = Task { [weak self] in
                while !Task.isCancelled {
                    await self?.poll(remote, start: start)
                    try? await Task.sleep(for: .milliseconds(900))
                }
            }
        } catch {
            guard token == revision else { return }
            finish()
            warning = error.localizedDescription
        }
    }

    private func poll(_ remote: Transport, start: TimeInterval) async {
        guard !busy, !Task.isCancelled else { return }
        let token = revision
        let state: String?
        let pos: (elapsed: Int, duration: Int, uri: String)?
        if let client {
            do {
                let report = try client.snapshot()
                state = report.state
                pos = (report.elapsed, report.duration, report.uri)
                if state == "STOPPED" { finish("投屏已结束"); return }
            } catch {
                finish()
                warning = error.localizedDescription
                return
            }
        } else {
            state = try? await remote.state()
            guard !Task.isCancelled, token == revision else { return }
            pos = try? await remote.position()
        }
        guard !Task.isCancelled, token == revision else { return }
        received = server.bytesSent
        if liveSource?.hasFailed == true {
            finish()
            warning = "实时音频转换失败，请关闭「音频兼容」后尝试原片直传。"
            return
        }
        let uptime = ProcessInfo.processInfo.systemUptime - start
        let event = monitor?.observe(state: state, uri: pos?.uri, uptime: uptime, bytes: received)
        switch event {
        case .finished: finish("投屏已结束"); return
        case .replaced: finish("电视已切换内容"); return
        case .noData: finish(); warning = "电视没有读取视频，请检查 Mac 防火墙，或切换接收服务重试。"; return
        case .unreachable: finish(); warning = "电视连接已断开，请重新搜索。"; return
        case .playing: playing = true; paused = false
        case .paused: playing = true; paused = true
        default: break
        }
        if compatibleAudio {
            let position = clock.update(uptime: uptime, playing: playing && !paused && state != "TRANSITIONING",
                                        reported: pos?.elapsed)
            elapsed = duration > 0 ? min(duration, position) : position
            estimatedTime = clock.estimated
        } else if let pos {
            if pos.duration > 0 { duration = pos.duration }
            elapsed = pos.elapsed
        }
    }

    enum Action { case toggle, seek(Int), stop }

    func perform(_ action: Action) async {
        guard active, !busy, let tv = selected else { return }
        revision += 1
        let token = revision
        busy = true
        warning = nil
        defer { if token == revision { busy = false } }
        let remote: any PlaybackControls = client ?? Transport(tv)
        do {
            switch action {
            case .toggle:
                if paused { try await remote.play() } else { try await remote.pause() }
                guard token == revision else { return }
                paused.toggle()
            case .seek(let second):
                // A live stream has no byte range index. Give the TV a new URL for the requested time.
                if compatibleAudio, let movie {
                    await begin(movie, on: tv, at: min(second, max(0, duration - 1)))
                    return
                }
                try await remote.seek(to: second)
                guard token == revision else { return }
                elapsed = second
            case .stop:
                try await remote.stop()
                guard token == revision else { return }
                finish("已停止投屏")
            }
        } catch {
            guard token == revision else { return }
            if case .stop = action {
                finish()
                warning = "已关闭本地视频服务。电视未确认停止，可能仍会播放缓存内容。"
            } else {
                warning = error.localizedDescription
            }
        }
    }

    private func finish(_ message: String? = nil) {
        pollTask?.cancel()
        pollTask = nil
        client?.disconnect()
        client = nil
        server.stop()
        liveSource = nil
        if let activity { ProcessInfo.processInfo.endActivity(activity) }
        activity = nil
        monitor = nil
        librarySession = nil
        note = message
        active = false
        playing = false
        paused = false
        busy = false
        revision += 1
        updateDevices()
    }

    static func clock(_ seconds: Int) -> String {
        if seconds >= 3600 { return String(format: "%d:%02d:%02d", seconds / 3600, seconds / 60 % 60, seconds % 60) }
        return String(format: "%02d:%02d", seconds / 60, seconds % 60)
    }

    static func size(_ bytes: Int64) -> String {
        ByteCountFormatter.string(fromByteCount: bytes, countStyle: .file)
    }
}
