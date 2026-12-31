import AppKit
import AVFoundation
import CastCore
import Observation
import UniformTypeIdentifiers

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

    @ObservationIgnored private let server = VideoServer()
    @ObservationIgnored private var previewTask: Task<Void, Never>?
    @ObservationIgnored private var pollTask: Task<Void, Never>?
    @ObservationIgnored private var monitor: PlaybackMonitor?
    @ObservationIgnored private var activity: NSObjectProtocol?
    @ObservationIgnored private var revision = 0
    @ObservationIgnored private var originalDuration = 0
    @ObservationIgnored private var preferred: Renderer?
    @ObservationIgnored private var liveSource: AACStream?
    @ObservationIgnored private var clock = StreamClock()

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
        while !Task.isCancelled {
            await refresh(silent: !televisions.isEmpty)
            do { try await Task.sleep(for: .seconds(televisions.isEmpty ? 10 : 45)) }
            catch { return }
        }
    }

    func refresh(silent: Bool = false) async {
        guard !active, !searching else { return }
        searching = true
        if !silent { searchHint = nil }
        defer { searching = false }
        do {
            let groups = Television.group(try await Discovery.search())
            try Task.checkCancellation()
            guard !active else { return }
            televisions = groups
            selected = Television.preferred(in: groups, previous: preferred)
            if let selected { preferred = selected }
            searchHint = selected == nil && !groups.isEmpty ? "请选择要投屏的电视。" : nil
        } catch is CancellationError { return }
        catch {
            guard !active else { return }
            searchHint = error.localizedDescription
            televisions = []
            selected = nil
        }
    }

    func select(_ renderer: Renderer) {
        guard !active else { return }
        selected = renderer
        preferred = renderer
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
            self.checkingAudio = false
            let seconds = (try? await asset.load(.duration))?.seconds ?? 0
            guard !Task.isCancelled else { return }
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
        movie = nil
        fileSize = 0
        poster = nil
        duration = 0
        originalDuration = 0
        elapsed = 0
        note = nil
        warning = nil
    }

    func cast() async {
        guard canCast, let file = movie, let tv = selected else { return }
        await begin(file, on: tv, at: 0)
    }

    private func begin(_ file: URL, on tv: Renderer, at offset: Int) async {
        pollTask?.cancel()
        revision += 1
        active = true
        playing = false
        paused = false
        busy = true
        note = nil
        warning = nil
        elapsed = offset
        estimatedTime = false
        clock = StreamClock(offset: offset)
        received = 0
        duration = originalDuration
        let remote = Transport(tv)
        do {
            let url: URL
            let title = file.deletingPathExtension().lastPathComponent
            if compatibleAudio {
                let stream = try AACStream(file: file, offset: offset)
                liveSource = stream
                url = try await server.startStream(file: file, localIP: tv.localIP, tvIP: tv.ip, source: stream)
                try await remote.castStream(url: url, title: title, duration: max(0, duration - offset))
            } else {
                url = try await server.start(file: file, localIP: tv.localIP, tvIP: tv.ip)
                try await remote.cast(url: url, title: title, mime: VideoServer.mimeType(for: file), size: fileSize)
            }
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
            finish()
            warning = error.localizedDescription
        }
    }

    private func poll(_ remote: Transport, start: TimeInterval) async {
        guard !busy else { return }
        let token = revision
        let state = try? await remote.state()
        guard !Task.isCancelled, token == revision else { return }
        let pos = try? await remote.position()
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
        busy = true
        warning = nil
        defer { busy = false }
        let remote = Transport(tv)
        do {
            switch action {
            case .toggle:
                if paused { try await remote.play() } else { try await remote.pause() }
                paused.toggle()
            case .seek(let second):
                // A live TS has no byte range index. Give the TV a new URL for the requested time.
                if compatibleAudio, let movie {
                    await begin(movie, on: tv, at: min(second, max(0, duration - 1)))
                    return
                }
                try await remote.seek(to: second)
                elapsed = second
            case .stop:
                try await remote.stop()
                finish("已停止投屏")
            }
        } catch {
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
        server.stop()
        liveSource = nil
        if let activity { ProcessInfo.processInfo.endActivity(activity) }
        activity = nil
        monitor = nil
        note = message
        active = false
        playing = false
        paused = false
        busy = false
        revision += 1
    }

    static func clock(_ seconds: Int) -> String {
        if seconds >= 3600 { return String(format: "%d:%02d:%02d", seconds / 3600, seconds / 60 % 60, seconds % 60) }
        return String(format: "%02d:%02d", seconds / 60, seconds % 60)
    }

    static func size(_ bytes: Int64) -> String {
        ByteCountFormatter.string(fromByteCount: bytes, countStyle: .file)
    }
}
