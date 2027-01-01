import AVFoundation
import CastCore
import Observation

@MainActor @Observable
final class LibraryPlayerSession {
    private(set) var player = AVQueuePlayer()
    private let executable: URL?
    private(set) var elapsed = 0.0
    private(set) var duration = 0.0
    private(set) var paused = true
    private(set) var loading = false
    private(set) var failure: String?
    private(set) var subtitles: [SubtitleTrack] = []
    private(set) var selectedSubtitle: Int?
    private(set) var caption: String?
    @ObservationIgnored private var nativeAsset: AVAsset?
    @ObservationIgnored private var nativeGroup: AVMediaSelectionGroup?

    private var original: URL?
    private var prepared: URL?
    private var relay: LibraryPlayerRelay?
    private var remux: PlayerRemux?
    private var isHEVC = false
    private var clock: Task<Void, Never>?
    private var finished = false
    private var errorObserver: NSObjectProtocol?

    init(executable: URL? = AACStream.executable) { self.executable = executable }

    func start(url: URL, duration: Int) {
        stop()
        original = url
        elapsed = 0
        self.duration = Double(min(Int(Int32.max), max(0, duration)))
        failure = nil
        paused = false
        loading = true
        finished = false
        if player.status == .failed { player = AVQueuePlayer() }
        player.allowsExternalPlayback = false
        errorObserver = NotificationCenter.default.addObserver(forName: AVPlayerItem.failedToPlayToEndTimeNotification,
                                                                 object: nil, queue: .main) { [weak self] note in
            guard let item = note.object as? AVPlayerItem else { return }
            Task { @MainActor in
                guard let self, self.player.items().contains(item) else { return }
                self.fail()
            }
        }
        clock = Task { @MainActor [weak self] in
            do {
                try Task.checkCancellation()
                guard self != nil else { return }
                let media: URL
                if url.isFileURL {
                    media = url
                } else {
                    let relay = try LibraryPlayerRelay(url)
                    self?.relay = relay
                    media = try await relay.start()
                }
                try Task.checkCancellation()
                if media.pathExtension.lowercased() == "mkv" {
                    let info = await SubtitleTrack.inspectMedia(media, executable: self?.executable)
                    try Task.checkCancellation()
                    self?.isHEVC = info.isHEVC
                    self?.subtitles = info.subtitles
                    self?.selectedSubtitle = SubtitleTrack.preferred(in: info.subtitles)?.id
                    self?.prepared = media
                    try self?.restart(at: 0)
                } else {
                    let item = AVPlayerItem(url: media)
                    self?.prepared = media
                    self?.player.insert(item, after: nil)
                    if self?.paused == false { self?.player.play() }
                    if let group = try? await item.asset.loadMediaSelectionGroup(for: .legible) {
                        try Task.checkCancellation()
                        self?.configureNative(group)
                    }
                }
                while !Task.isCancelled {
                    try await Task.sleep(for: .milliseconds(self?.selectedSubtitle == nil ? 200 : 80))
                    guard let session = self else { break }
                    if !session.finished { try session.update() }
                }
            } catch {
                if !Task.isCancelled { self?.fail() }
            }
        }
    }

    private func configureNative(_ group: AVMediaSelectionGroup) {
        nativeAsset = player.currentItem?.asset
        nativeGroup = group
        subtitles = group.options.enumerated().map { index, option in
            SubtitleTrack(id: index, language: option.extendedLanguageTag ?? option.locale?.identifier ?? "",
                          title: option.displayName, codec: "native", isDefault: option == group.defaultOption,
                          forced: option.hasMediaCharacteristic(.containsOnlyForcedSubtitles))
        }
        selectedSubtitle = SubtitleTrack.preferred(in: subtitles)?.id
        applyNativeSelection()
    }

    private func applyNativeSelection() {
        guard let group = nativeGroup else { return }
        let selected = selectedSubtitle.flatMap { group.options.indices.contains($0) ? group.options[$0] : nil }
        player.currentItem?.select(selected, in: group)
    }

    func selectSubtitle(_ id: Int?) {
        guard selectedSubtitle != id, !finished, failure == nil else { return }
        if let id, !subtitles.contains(where: { $0.id == id }) { return }
        selectedSubtitle = id
        caption = nil
        if remux != nil {
            do { try restart(at: elapsed) } catch { fail() }
        } else {
            applyNativeSelection()
        }
    }

    func toggle() {
        if finished, let original {
            start(url: original, duration: Int(duration))
        } else {
            paused.toggle()
            if paused { player.pause() } else { player.play() }
        }
    }

    func seek(_ value: Double) {
        guard let prepared, duration > 0, value.isFinite else { return }
        let target = max(0, min(value, duration - 0.15))
        elapsed = target
        if remux != nil {
            do { try restart(at: target) } catch { fail() }
        } else {
            if finished {
                let item = AVPlayerItem(asset: nativeAsset ?? AVURLAsset(url: prepared))
                player.insert(item, after: nil)
                applyNativeSelection()
            }
            player.seek(to: CMTime(seconds: target, preferredTimescale: 600))
        }
        finished = false
    }

    private func restart(at position: Double) throws {
        guard let prepared else { return }
        player.removeAllItems()
        remux?.stop()
        caption = nil
        remux = try PlayerRemux(source: prepared, position: position, executable: executable,
                                subtitle: selectedSubtitle, isHEVC: isHEVC)
        loading = true
    }

    private func update() throws {
        if let remux {
            do {
                try remux.fill(player: player, paused: paused)
            } catch PlayerFailure.captionedRemux {
                // An unusable text stream must not prevent playback. Try once
                // with only the original video and audio, keeping the clock.
                selectedSubtitle = nil
                try restart(at: elapsed)
                return
            }
            if remux.duration > 0 { duration = remux.duration }
        }
        guard player.status != .failed else { throw PlayerFailure.unavailable }
        guard let item = player.currentItem else {
            if let remux, !remux.exhausted {
                loading = true
            } else {
                finished = true
                caption = nil
                paused = true
                loading = false
                if duration > 0 { elapsed = duration }
            }
            return
        }
        guard item.status != .failed else { throw PlayerFailure.unavailable }
        if item.status == .readyToPlay {
            let length = item.duration.seconds
            if remux == nil, length.isFinite, length > 0, length <= Double(Int32.max) { duration = length }
            let time = item.currentTime().seconds
            if time.isFinite {
                if time > 1.5 && item.presentationSize == .zero { throw PlayerFailure.unavailable }
                elapsed = max(0, (remux?.offset(for: item) ?? 0) + time)
                caption = remux?.caption(at: elapsed)
            }
            loading = !paused && player.timeControlStatus == .waitingToPlayAtSpecifiedRate
        }
    }

    private func fail() {
        let missing = original?.pathExtension.lowercased() == "mkv" && executable == nil
        stop()
        failure = missing ? "播放 MKV 需要包含 FFmpeg 的完整版 MiTVCast。" :
            "无法在这台 Mac 上播放。请检查片源连接和视频格式。"
    }

    func stop() {
        clock?.cancel()
        clock = nil
        if let errorObserver { NotificationCenter.default.removeObserver(errorObserver) }
        errorObserver = nil
        player.currentItem?.cancelPendingSeeks()
        player.pause()
        player.removeAllItems()
        remux?.stop()
        remux = nil
        isHEVC = false
        relay?.stop()
        relay = nil
        original = nil
        prepared = nil
        nativeGroup = nil
        nativeAsset = nil
        subtitles = []
        selectedSubtitle = nil
        caption = nil
        paused = true
        loading = false
    }
}

private enum PlayerFailure: Error {
    case unavailable, captionedRemux
}

/// AVFoundation does not demux Matroska. Feed AVQueuePlayer independent short
/// MP4 files. Never wait for the entire movie, re-encode video or write beside
/// the original. Completed segments are announced by FFmpeg, not guessed.
@MainActor
final class PlayerRemux {
    private let job = Process()
    private let directory: URL
    private let position: Double
    private let start: Double
    private let captions: CaptionPipe?
    private var parts = [AVPlayerItem: (file: URL, start: Double)]()
    private var next = 0
    private var suspended = false
    private(set) var exhausted = false
    private(set) var duration = 0.0
    private let log = Pipe()

    init(source: URL, position: Double, executable: URL? = AACStream.executable,
         subtitle: Int? = nil, isHEVC: Bool = false) throws {
        guard let executable else { throw PlayerFailure.unavailable }
        self.position = position
        // Reading a short lead-in preserves a cue that began before the seek.
        // The player skips this interval, including any complete earlier parts.
        start = subtitle == nil ? position : max(0, position - 10)
        captions = subtitle == nil ? nil : CaptionPipe()
        let manager = FileManager.default
        directory = manager.temporaryDirectory.appendingPathComponent("MiTVCast-\(UUID().uuidString)", isDirectory: true)
        try manager.createDirectory(at: directory, withIntermediateDirectories: false, attributes: [.posixPermissions: 0o700])
        do {
            let input: String
            var args = ["-nostdin", "-hide_banner", "-nostats", "-loglevel", "info", "-readrate", "1",
                        "-readrate_initial_burst", "18", "-f", "matroska"]
            if source.isFileURL {
                let fd = open(source.path, O_RDONLY | O_NONBLOCK | O_CLOEXEC | O_NOFOLLOW_ANY)
                guard fd >= 0 else { throw PlayerFailure.unavailable }
                let file = FileHandle(fileDescriptor: fd, closeOnDealloc: true)
                var info = stat()
                guard fstat(fd, &info) == 0, info.st_mode & S_IFMT == S_IFREG, info.st_size > 0
                else { throw PlayerFailure.unavailable }
                job.standardInput = file
                args += ["-protocol_whitelist", "fd"]
                input = "fd:"
            } else {
                guard source.scheme == "http", source.host == "127.0.0.1", source.port != nil,
                      source.user == nil, source.password == nil else { throw PlayerFailure.unavailable }
                args += ["-protocol_whitelist", "http,tcp", "-rw_timeout", "15000000",
                         "-reconnect", "1", "-reconnect_delay_max", "3", "-reconnect_max_retries", "2"]
                job.standardInput = FileHandle.nullDevice
                input = source.absoluteString
            }
            if start > 0 { args += ["-ss", String(start), "-noaccurate_seek"] }
            // MP4's edit list hides samples before the requested position.
            args += ["-i", input, "-map", "0:V:0", "-map", "0:a:0?", "-map_metadata", "-1",
                     "-map_chapters", "-1", "-c:v", "copy", "-tag:v", "hvc1"]
            if isHEVC {
                // Normalize HEVC parameter sets before segmenting. Some MKVs
                // otherwise produce empty hvcC boxes that AVFoundation rejects.
                args += ["-bsf:v", "hevc_mp4toannexb"]
            }
            args += ["-c:a", "aac", "-ac", "2", "-ar", "48000", "-b:a", "192k",
                     "-avoid_negative_ts", "disabled", "-f", "segment", "-segment_format", "mp4",
                     "-segment_time", "6", "-reset_timestamps", "1", "-segment_list_type", "csv",
                     "-segment_list_size", "16", "-segment_list", "ready.csv", "%06d.mp4"]
            if let subtitle {
                // Same demuxer, one selected text track. Never pass titles or remote paths
                // as arguments and never extract a complete movie to display subtitles.
                args += ["-map", "0:\(subtitle)", "-c:s", "srt", "-flush_packets", "1",
                         "-avoid_negative_ts", "disabled", "-f", "srt", "pipe:1"]
            }
            job.arguments = args
            job.executableURL = executable
            job.currentDirectoryURL = directory
            job.environment = ["LC_ALL": "C"]
            if let captions { job.standardOutput = captions.pipe }
            else { job.standardOutput = FileHandle.nullDevice }
            job.standardError = log
            try job.run()
            captions?.listen()
            let parser = FFmpegDurationParser()
            log.fileHandleForReading.readabilityHandler = { [weak self] reader in
                let bytes = reader.availableData
                guard !bytes.isEmpty else { reader.readabilityHandler = nil; return }
                guard let seconds = parser.append(bytes) else { return }
                Task { @MainActor in self?.duration = seconds }
            }
        } catch {
            try? manager.removeItem(at: directory)
            throw error
        }
    }

    func caption(at seconds: Double) -> String? { captions?.text(at: seconds - start) }

    func offset(for item: AVPlayerItem) -> Double? { parts[item]?.start }

    func fill(player: AVQueuePlayer, paused: Bool) throws {
        let current = player.items()
        // The queue may drop a failed item between clock ticks. Never keep
        // opening subsequent segments indefinitely after a decoder failure.
        guard !parts.keys.contains(where: { $0.status == .failed }) else { throw PlayerFailure.unavailable }
        for (item, part) in parts where !current.contains(item) {
            parts.removeValue(forKey: item)
            try? FileManager.default.removeItem(at: part.file)
        }
        guard !exhausted else { return }
        let running = job.isRunning
        if !running && job.terminationStatus != 0 {
            throw captions == nil ? PlayerFailure.unavailable : PlayerFailure.captionedRemux
        }
        try checkBudget()
        if let csv = try? String(contentsOf: directory.appendingPathComponent("ready.csv"), encoding: .utf8) {
            for row in csv.split(separator: "\n") {
                let fields = row.split(separator: ",")
                let filename = String(format: "%06d.mp4", next)
                guard fields.count == 3, fields[0] == filename,
                      let from = Double(fields[1]), from.isFinite,
                      let end = Double(fields[2]), end.isFinite else { continue }
                let file = directory.appendingPathComponent(filename)
                next += 1
                if start + end <= position && start < position {
                    try? FileManager.default.removeItem(at: file)
                    continue
                }
                let item = AVPlayerItem(url: file)
                parts[item] = (file, start + from)
                let wasEmpty = player.currentItem == nil
                player.insert(item, after: nil)
                if wasEmpty && position > start + from {
                    let time = CMTime(seconds: position - start - from, preferredTimescale: 600)
                    item.seek(to: time, toleranceBefore: .zero, toleranceAfter: .zero) { _ in }
                }
                if wasEmpty && !paused { player.play() }
            }
        }
        if !running {
            guard next > 0 else { throw PlayerFailure.unavailable }
            exhausted = true
            return
        }
        if !suspended && (parts.count >= 4 || (paused && !parts.isEmpty)) {
            suspended = job.suspend()
        } else if suspended && !paused && parts.count <= 2 {
            suspended = !job.resume()
        }
    }

    private func checkBudget() throws {
        let entries = try FileManager.default.contentsOfDirectory(at: directory, includingPropertiesForKeys: [.fileSizeKey])
        // The segment list itself is atomically replaced. Account only for
        // media files so a concurrent playlist write cannot cause a failure.
        let media = entries.filter { $0.pathExtension == "mp4" }
        let bytes = try media.reduce(0) { try $0 + ($1.resourceValues(forKeys: [.fileSizeKey]).fileSize ?? 0) }
        guard bytes < 512 * 1024 * 1024, media.count < 16 else { throw PlayerFailure.unavailable }
    }

    func stop() {
        captions?.stop()
        log.fileHandleForReading.readabilityHandler = nil
        if job.isRunning { kill(job.processIdentifier, SIGKILL) }
        try? FileManager.default.removeItem(at: directory)
        parts.removeAll()
    }
}

/// Parse on the pipe's queue so a dense track never schedules unbounded UI work.
private final class CaptionPipe: @unchecked Sendable {
    let pipe = Pipe()
    private let lock = NSLock()
    private var cues = SubtitleCues()

    func listen() {
        pipe.fileHandleForReading.readabilityHandler = { [weak self] reader in
            let data = reader.availableData
            if data.isEmpty { reader.readabilityHandler = nil }
            guard let self else { return }
            self.lock.withLock {
                if data.isEmpty { self.cues.finish() }
                else { self.cues.append(data) }
            }
        }
    }

    func text(at seconds: Double) -> String? { lock.withLock { cues.text(at: seconds) } }
    func stop() { pipe.fileHandleForReading.readabilityHandler = nil }
}
