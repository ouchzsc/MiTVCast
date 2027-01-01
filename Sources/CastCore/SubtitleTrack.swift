import Foundation
import Darwin

/// Index is the absolute input stream number, never a subtitle-relative offset.
public struct SubtitleTrack: Equatable, Sendable, Identifiable {
    public let id: Int
    public let language, title, codec: String
    public let isDefault, forced: Bool

    public init(id: Int, language: String, title: String, codec: String, isDefault: Bool, forced: Bool) {
        self.id = id
        self.language = String(language.prefix(40))
        self.title = String(title.unicodeScalars.filter { !CharacterSet.controlCharacters.contains($0) }.prefix(100))
        self.codec = codec
        self.isDefault = isDefault
        self.forced = forced
    }

    private var chinese: Bool {
        let code = language.lowercased().split(whereSeparator: { $0 == "-" || $0 == "_" }).first
        let label = title.lowercased()
        return ["zh","chi","zho","cmn","yue","chs","cht"].contains(String(code ?? "")) ||
            ["chinese","中文","汉语","漢語","简中","繁中","简体","簡體","繁体","繁體"].contains(where: label.contains)
    }

    private var priority: Int {
        let label = (language + " " + title).lowercased()
        let simplified = ["简体","簡體","简中","簡中","简字","simplified","hans","zh-cn","zh_cn","chs"].contains(where: label.contains)
        let traditional = ["繁体","繁體","繁中","繁字","traditional","hant","zh-tw","zh_tw","cht"].contains(where: label.contains)
        let family = simplified ? 0 : chinese && !traditional ? 1 : traditional ? 2 : 3
        let format = ["subrip", "srt"].contains(codec) ? 0 : ["ass", "ssa"].contains(codec) ? 1 : 2
        // Many containers name a signs-only track without setting the forced flag.
        let partial = forced || label.range(of: #"\b(?:forced|signs?(?:\s*(?:&|and|\+)\s*songs?)?|songs? only)\b|强制|強制|仅标牌|僅標牌"#,
                                            options: .regularExpression) != nil
        return family * 100 + (partial ? 400 : 0) + (family < 3 ? format * 4 : 0) + (isDefault ? 0 : 1)
    }

    public static func preferred(in tracks: [Self]) -> Self? {
        tracks.min { ($0.priority, $0.id) < ($1.priority, $1.id) }
    }

    public static func inspect(_ source: URL, selection: LibraryVideo? = nil,
                               executable: URL? = AACStream.executable) async -> [Self] {
        await inspectMedia(source, selection: selection, executable: executable).subtitles
    }

    /// The same bounded input header query identifies the primary video codec.
    public static func inspectMedia(_ source: URL, selection: LibraryVideo? = nil,
                                    executable: URL? = AACStream.executable) async -> (subtitles: [Self], isHEVC: Bool) {
        guard let executable, !Task.isCancelled,
              ["mkv", "mp4", "m4v", "mov"].contains(source.pathExtension.lowercased()) else { return ([], false) }
        let header = await SubtitleProbe().read(source, selection: selection, tool: executable)
        return (parse(header), usesHEVC(header))
    }

    static func usesHEVC(_ log: String) -> Bool {
        for line in log.split(separator: "\n") {
            if line.hasPrefix("Output #") || line.hasPrefix("Stream mapping:") { break }
            guard line.hasPrefix("  Stream #0:"), !line.contains("(attached pic)"),
                  let match = line.firstMatch(of: #/^  Stream #0:[0-9]+(?:\[[^\]]+\])?(?:\([^)]*\))?: Video: ([a-z0-9_]+)\b/#)
            else { continue }
            return match.1 == "hevc"
        }
        return false
    }

    // Bundled FFmpeg prints the container summary before its output mapping.
    // Ignore bitmap codecs, attachments, metadata continuations and duplicate IDs.
    static func parse(_ log: String) -> [Self] {
        let header = try! NSRegularExpression(pattern: #"^  Stream #0:([0-9]{1,3})(?:\[[^\]]+\])?(?:\(([^)]*)\))?: Subtitle: ([a-z0-9_]+)\b"#)
        let codecs = ["subrip", "srt", "ass", "ssa", "mov_text", "webvtt", "text"]
        var result = [Self]()
        var current: Self?
        var seen = Set<Int>()
        func finish() {
            if let track = current, seen.insert(track.id).inserted { result.append(track) }
            current = nil
        }
        for raw in log.split(separator: "\n") {
            if raw.hasPrefix("Output #") || raw.hasPrefix("Stream mapping:") { break }
            if raw.hasPrefix("  Stream #") {
                finish()
                let line = String(raw.prefix(1024))
                let range = NSRange(line.startIndex..., in: line)
                guard let match = header.firstMatch(in: line, range: range) else { continue }
                func field(_ index: Int) -> String {
                    Range(match.range(at: index), in: line).map { String(line[$0]) } ?? ""
                }
                guard let id = Int(field(1)), id < 256, codecs.contains(field(3)) else { continue }
                current = Self(id: id, language: field(2), title: "", codec: field(3),
                               isDefault: line.contains("(default)"), forced: line.contains("(forced)"))
            } else if let track = current, raw.hasPrefix("      "), let colon = raw.firstIndex(of: ":") {
                let key = raw[..<colon].trimmingCharacters(in: .whitespaces).lowercased()
                if key == "title" || (key == "handler_name" && track.title.isEmpty) {
                    let title = raw[raw.index(after: colon)...].trimmingCharacters(in: .whitespaces)
                    current = Self(id: track.id, language: track.language, title: title,
                                   codec: track.codec, isDefault: track.isDefault, forced: track.forced)
                }
            }
        }
        finish()
        return result
    }
}

/// Read headers only. A local input is a pinned regular file; the only HTTP
/// input accepted is the player relay's one-use loopback URL. Fail open to
/// ordinary video playback on missing/unsupported metadata or timeout.
private final class SubtitleProbe: @unchecked Sendable {
    private let job = Process()
    private let lock = NSLock()
    private var cancelled = false

    private func cancel() {
        lock.withLock {
            cancelled = true
            if job.isRunning { kill(job.processIdentifier, SIGKILL) }
        }
    }

    func read(_ source: URL, selection: LibraryVideo?, tool: URL) async -> String {
        DispatchQueue.global().asyncAfter(deadline: .now() + 4) { [weak self] in self?.cancel() }
        return await withTaskCancellationHandler {
            await withCheckedContinuation { continuation in
                DispatchQueue.global(qos: .userInitiated).async { [self] in
                    continuation.resume(returning: (try? probe(source, selection: selection, tool: tool)) ?? "")
                }
            }
        } onCancel: { cancel() }
    }

    private func probe(_ source: URL, selection: LibraryVideo?, tool: URL) throws -> String {
        let matroska = source.pathExtension.lowercased() == "mkv"
        var args = ["-nostdin", "-hide_banner", "-nostats", "-loglevel", "info", "-threads", "1",
                    "-max_streams", "256", "-max_alloc", "67108864", "-probesize", "2097152",
                    "-analyzeduration", "1500000", "-f", matroska ? "matroska" : "mov"]
        if source.isFileURL {
            let fd = open(source.path, O_RDONLY | O_CLOEXEC | O_NONBLOCK | O_NOFOLLOW_ANY)
            guard fd >= 0 else { return "" }
            let file = FileHandle(fileDescriptor: fd, closeOnDealloc: true)
            var info = stat()
            guard fstat(fd, &info) == 0, info.st_mode & S_IFMT == S_IFREG, info.st_size > 0,
                  selection?.matches(source, info) != false else { return "" }
            job.standardInput = file
            if !matroska { args += ["-enable_drefs", "0", "-use_absolute_path", "0"] }
            args += ["-protocol_whitelist", "fd", "-i", "fd:"]
        } else {
            guard matroska, selection == nil, source.scheme == "http", source.host == "127.0.0.1",
                  source.port != nil, source.user == nil, source.password == nil else { return "" }
            job.standardInput = FileHandle.nullDevice
            args += ["-protocol_whitelist", "http,tcp", "-rw_timeout", "3000000", "-i", source.absoluteString]
        }
        let pipe = Pipe()
        job.environment = ["LC_ALL": "C"]
        job.executableURL = tool
        job.arguments = args + ["-map", "0:V:0", "-c", "copy", "-frames:v", "0", "-f", "null", "-"]
        job.standardOutput = FileHandle.nullDevice
        job.standardError = pipe
        try lock.withLock {
            guard !cancelled else { throw CancellationError() }
            try job.run()
        }
        defer {
            if job.isRunning { cancel() }
            job.waitUntilExit()
            try? pipe.fileHandleForReading.close()
        }
        var data = Data()
        while let chunk = try pipe.fileHandleForReading.read(upToCount: 8192), !chunk.isEmpty {
            guard data.count + chunk.count <= 256 * 1024 else { return "" }
            data.append(chunk)
        }
        job.waitUntilExit()
        guard job.terminationStatus == 0, !lock.withLock({ cancelled }) else { return "" }
        return String(decoding: data, as: UTF8.self)
    }
}
