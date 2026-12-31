import AVFoundation
import Darwin

/// Inspect track headers only. The original file remains untouched.
public struct AudioCompatibility: Sendable {
    public let codec: String
    public let recommended: Bool

    public static func inspect(_ file: URL) async -> AudioCompatibility? {
        guard file.isFileURL, ["mp4", "mov", "m4v"].contains(file.pathExtension.lowercased()) else { return nil }
        let asset = AVURLAsset(url: file)
        guard let video = try? await asset.loadTracks(withMediaType: .video).first,
              let audio = try? await asset.loadTracks(withMediaType: .audio).first,
              let videoFormat = try? await video.load(.formatDescriptions).first,
              [kCMVideoCodecType_H264, kCMVideoCodecType_HEVC].contains(videoFormat.mediaSubType.rawValue),
              let format = try? await audio.load(.formatDescriptions).first else { return nil }
        switch format.mediaSubType.rawValue {
        case kAudioFormatAC3: return Self(codec: "AC-3", recommended: true)
        case kAudioFormatEnhancedAC3: return Self(codec: "E-AC-3", recommended: true)
        case kAudioFormatMPEG4AAC: return Self(codec: "AAC", recommended: false)
        case kAudioFormatMPEG4AAC_HE, kAudioFormatMPEG4AAC_HE_V2: return Self(codec: "HE-AAC", recommended: false)
        case kAudioFormatLinearPCM: return Self(codec: "PCM", recommended: false)
        case kAudioFormatMPEGLayer3: return Self(codec: "MP3", recommended: false)
        default: return Self(codec: "原音轨", recommended: false)
        }
    }
}

/// One bounded pipe per actual GET. HEAD, file selection and discovery never start an encoder.
public final class AACStream: LiveStreamSource, @unchecked Sendable {
    public static var executable: URL? {
        let bundled = Bundle.main.bundleURL.appendingPathComponent("Contents/Helpers/ffmpeg")
        return [bundled, URL(fileURLWithPath: "/opt/homebrew/bin/ffmpeg"),
                URL(fileURLWithPath: "/usr/local/bin/ffmpeg")]
            .first { FileManager.default.isExecutableFile(atPath: $0.path) }
    }

    private let file: URL
    private let tool: URL
    private let offset: Int
    private let identity: stat
    private let fromLibrary: Bool
    private let lock = NSLock()
    private var jobs: [UUID: Process] = [:]
    private var stopped = false
    private var failed = false
    public var hasFailed: Bool { lock.withLock { failed && jobs.isEmpty && !stopped } }

    public init(file: URL, offset: Int = 0, executable: URL? = AACStream.executable, selection: LibraryVideo? = nil) throws {
        guard let executable else { throw Failure.missingTool }
        var info = stat()
        fromLibrary = selection != nil
        guard file.isFileURL, fstatat(AT_FDCWD, file.path, &info, fromLibrary ? AT_SYMLINK_NOFOLLOW_ANY : 0) == 0,
              info.st_mode & S_IFMT == S_IFREG,
              info.st_size > 0 else { throw Failure.invalidFile }
        if let selection, !selection.matches(file, info) { throw LibraryError.changed }
        self.file = file
        self.offset = max(0, offset)
        self.tool = executable
        identity = info
    }

    public func stream(write: @escaping @Sendable (Data) -> Bool) throws {
        do {
            try produce(write)
        } catch {
            lock.withLock { if !stopped { failed = true } }
            throw error
        }
    }

    private func produce(_ write: (Data) -> Bool) throws {
        let fd = open(file.path, O_RDONLY | O_CLOEXEC | O_NONBLOCK | (fromLibrary ? O_NOFOLLOW_ANY : 0))
        guard fd >= 0 else { throw Failure.invalidFile }
        let input = FileHandle(fileDescriptor: fd, closeOnDealloc: true)
        defer { try? input.close() }
        var info = stat()
        guard fstat(fd, &info) == 0, info.st_ino == identity.st_ino, info.st_dev == identity.st_dev,
              info.st_size == identity.st_size else { throw Failure.invalidFile }

        let id = UUID()
        let pipe = Pipe()
        let job = Process()
        job.executableURL = tool
        // A seekable regular file is passed as stdin. No paths, network protocols or
        // shell expansion are available to the demuxer. Only MPEG-TS goes to stdout.
        var args = ["-hide_banner", "-loglevel", "error", "-nostdin",
                    "-readrate", "1", "-readrate_initial_burst", "12",
                    "-protocol_whitelist", "fd", "-f", "mov"]
        if offset > 0 { args += ["-ss", String(offset), "-noaccurate_seek"] }
        job.arguments = args + ["-i", "fd:", "-map", "0:V:0", "-map", "0:a:0",
                                "-c:v", "copy", "-c:a", "aac", "-profile:a", "aac_low",
                                "-ar", "48000", "-ac", "2", "-b:a", "192k",
                                "-muxdelay", "0", "-f", "mpegts", "pipe:1"]
        job.standardInput = input
        job.standardOutput = pipe
        job.standardError = FileHandle.nullDevice
        try lock.withLock {
            guard !stopped, jobs.count < 2 else { throw CancellationError() }
            try job.run()
            jobs[id] = job
            failed = false
        }
        defer {
            try? pipe.fileHandleForReading.close()
            if job.isRunning { job.terminate() }
            job.waitUntilExit()
            lock.withLock { jobs[id] = nil }
        }
        while !lock.withLock({ stopped }) {
            let chunk = try autoreleasepool { try pipe.fileHandleForReading.read(upToCount: 64 * 1024) }
            guard let chunk, !chunk.isEmpty else {
                job.waitUntilExit()
                if job.terminationStatus != 0 && !lock.withLock({ stopped }) { throw Failure.encoding }
                return
            }
            if !write(chunk) { return }
        }
    }

    public func stop() {
        let active = lock.withLock {
            stopped = true
            return Array(jobs.values)
        }
        for job in active where job.isRunning { job.terminate() }
    }

    private enum Failure: LocalizedError {
        case missingTool, invalidFile, encoding
        var errorDescription: String? {
            switch self {
            case .missingTool: return "未找到 FFmpeg，请关闭音频兼容后重试。"
            case .invalidFile: return "视频已改变或无法读取，请重新选择。"
            case .encoding: return "实时音频转换失败，请尝试原片直传。"
            }
        }
    }
}

/// Some TVs report zero for the duration and position of a lengthless transport stream.
public struct StreamClock {
    private let offset: Int
    private var lastPlaying: TimeInterval?
    private var seconds: Double = 0
    public private(set) var estimated = false

    public init(offset: Int = 0) { self.offset = max(0, offset) }

    public mutating func update(uptime: TimeInterval, playing: Bool, reported: Int?) -> Int {
        if let reported, reported > 0 {
            seconds = Double(reported)
            estimated = false
        } else {
            if let lastPlaying { seconds += max(0, uptime - lastPlaying) }
            estimated = true
        }
        lastPlaying = playing ? uptime : nil
        return offset + Int(seconds)
    }
}
