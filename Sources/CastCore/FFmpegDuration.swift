import Darwin
import Foundation

/// FFmpeg writes the input summary to stderr in multiple writes. A read can
/// split even the fractional seconds. Only accept a complete duration line.
public final class FFmpegDurationParser: @unchecked Sendable {
    private let lock = NSLock()
    private var remaining = 64 << 10
    private var line = [UInt8]()

    public init() {}

    public func append(_ bytes: Data) -> Double? {
        lock.withLock {
            guard remaining > 0 else { return nil }
            for byte in bytes.prefix(remaining) {
                remaining -= 1
                if byte == 10 || byte == 13 {
                    defer { line.removeAll(keepingCapacity: true) }
                    guard line.starts(with: "  Duration: ".utf8) else { continue }
                    let text = String(decoding: line, as: UTF8.self)
                    guard let range = text.range(of: #"^  Duration: [0-9]{2,6}:[0-5][0-9]:[0-5][0-9]\.[0-9]+,"#,
                                                 options: .regularExpression) else { continue }
                    let fields = text[range].dropFirst("  Duration: ".count).dropLast()
                        .split(separator: ":").compactMap { Double($0) }
                    guard fields.count == 3 else { continue }
                    let seconds = fields[0] * 3600 + fields[1] * 60 + fields[2]
                    guard seconds > 0, seconds <= Double(Int32.max) else { continue }
                    remaining = 0
                    return seconds
                } else if line.count < 64 {
                    line.append(byte)
                }
            }
            return nil
        }
    }
}

extension LibraryVideo {
    /// Only a selection issued by VideoLibrary can be probed. FFmpeg receives
    /// the already opened file, never the selected path or an arbitrary URL.
    public func probeDuration(executable: URL? = AACStream.executable) async -> Double? {
        guard let executable, !Task.isCancelled else { return nil }
        return await DurationProbe().read(self, executable: executable)
    }
}

private final class DurationProbe: @unchecked Sendable {
    private static let queue = DispatchQueue(label: "MiTVCast.Duration", qos: .utility)
    private static let formats = [
        "mp4": "mov", "m4v": "mov", "mov": "mov", "3gp": "mov",
        "mkv": "matroska", "webm": "matroska", "avi": "avi", "flv": "flv",
        "ts": "mpegts", "mts": "mpegts", "m2ts": "mpegts",
        "mpeg": "mpeg", "mpg": "mpeg", "vob": "mpeg",
        "wmv": "asf", "ogv": "ogg", "rmvb": "rm"
    ]
    private let lock = NSLock()
    private let job = Process()
    private var cancelled = false

    private func cancel() {
        lock.withLock {
            cancelled = true
            if job.isRunning { kill(job.processIdentifier, SIGKILL) }
        }
    }

    func read(_ video: LibraryVideo, executable: URL) async -> Double? {
        // One probe at a time, including across peers. Queue time counts
        // toward the deadline so a malformed movie cannot build up work.
        DispatchQueue.global().asyncAfter(deadline: .now() + 2) { [weak self] in self?.cancel() }
        return await withTaskCancellationHandler {
            await withCheckedContinuation { continuation in
                Self.queue.async { [self] in
                    continuation.resume(returning: try? probe(video, executable: executable))
                }
            }
        } onCancel: { self.cancel() }
    }

    private func probe(_ video: LibraryVideo, executable: URL) throws -> Double? {
        let url = video.url
        guard !lock.withLock({ cancelled }), let format = Self.formats[url.pathExtension.lowercased()] else { return nil }
        let fd = open(url.path, O_RDONLY | O_NOFOLLOW_ANY | O_NONBLOCK | O_CLOEXEC)
        guard fd >= 0 else { return nil }
        let input = FileHandle(fileDescriptor: fd, closeOnDealloc: true)
        defer { try? input.close() }
        var before = stat()
        guard fstat(fd, &before) == 0, video.matches(url, before),
              before.st_mode & S_IFMT == S_IFREG, before.st_size > 0 else { return nil }

        let log = Pipe()
        job.executableURL = executable
        job.environment = ["LC_ALL": "C"]
        job.standardInput = input
        job.standardOutput = FileHandle.nullDevice
        job.standardError = log
        job.qualityOfService = .utility
        var args = ["-nostdin", "-hide_banner", "-nostats", "-v", "info", "-protocol_whitelist", "fd",
                    "-f", format, "-threads", "1", "-max_pixels", "33554432", "-max_alloc", "67108864",
                    "-max_streams", "64", "-probesize", "2097152", "-analyzeduration", "1000000"]
        if format == "mov" { args += ["-enable_drefs", "0", "-use_absolute_path", "0"] }
        job.arguments = args + ["-i", "fd:", "-map", "0:V:0", "-c", "copy", "-frames:v", "0", "-f", "null", "-"]
        try lock.withLock {
            guard !cancelled else { throw CancellationError() }
            try job.run()
        }
        defer {
            if job.isRunning { cancel() }
            job.waitUntilExit()
            try? log.fileHandleForReading.close()
        }

        let parser = FFmpegDurationParser()
        var seconds: Double?
        var remaining = 64 << 10
        while let part = try log.fileHandleForReading.read(upToCount: remaining + 1), !part.isEmpty {
            guard part.count <= remaining else { return nil }
            remaining -= part.count
            seconds = seconds ?? parser.append(part)
        }
        job.waitUntilExit()
        var current = stat()
        guard job.terminationStatus == 0, !lock.withLock({ cancelled }),
              fstatat(AT_FDCWD, url.path, &current, AT_SYMLINK_NOFOLLOW_ANY) == 0,
              video.matches(url, current), current.st_size == before.st_size,
              current.st_mtimespec.tv_sec == before.st_mtimespec.tv_sec,
              current.st_mtimespec.tv_nsec == before.st_mtimespec.tv_nsec else { return nil }
        return seconds
    }
}
