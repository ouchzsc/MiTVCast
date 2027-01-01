import CryptoKit
import Darwin
import Foundation

public enum LiveStreamFormat: String, Sendable {
    case mpegTS = "ts"
    case matroska = "mkv"
}

/// A source produces one live stream per GET, on the caller's worker.
/// Return once write reports false. stop() must cancel current and future streams.
public protocol LiveStreamSource: Sendable {
    var format: LiveStreamFormat { get }
    func stream(write: @escaping @Sendable (Data) -> Bool) throws
    func stop()
}

public extension LiveStreamSource {
    var format: LiveStreamFormat { .mpegTS }
}

/// A single cast exposes one open file to one renderer. Each start rotates the URL.
public final class VideoServer: @unchecked Sendable {
    private let lock = NSLock()
    private var session: Session?

    static let contentFeatures = "DLNA.ORG_OP=01;DLNA.ORG_CI=0;DLNA.ORG_FLAGS=01700000000000000000000000000000"
    static let streamFeatures = "DLNA.ORG_OP=00;DLNA.ORG_CI=1;DLNA.ORG_FLAGS=01700000000000000000000000000000"
    private static let mimeTypes = [
        "mp4": "video/mp4", "m4v": "video/mp4", "mov": "video/quicktime",
        "mkv": "video/x-matroska", "webm": "video/webm", "avi": "video/x-msvideo",
        "mpeg": "video/mpeg", "mpg": "video/mpeg", "vob": "video/mpeg",
        "ts": "video/mp2t", "mts": "video/mp2t", "m2ts": "video/mp2t",
        "wmv": "video/x-ms-wmv", "flv": "video/x-flv", "3gp": "video/3gpp",
        "ogv": "video/ogg", "rmvb": "application/vnd.rn-realmedia-vbr"
    ]

    public init() {}

    /// Bytes written for the current movie, excluding HTTP headers. Seeking may resend bytes.
    public var bytesSent: Int64 {
        lock.withLock { session?.bytesSent ?? 0 }
    }

    public static func mimeType(for file: URL) -> String {
        mimeType(forExtension: file.pathExtension.lowercased())
    }

    fileprivate static func mimeType(forExtension suffix: String) -> String {
        mimeTypes[suffix] ?? "application/octet-stream"
    }

    /// Same identity after a rename, across folder and direct casts, and for
    /// every temporary stream URL. Never hash the movie contents or send paths.
    public static func mediaID(for file: URL, selection: LibraryVideo? = nil) throws -> String {
        var info = stat()
        guard file.isFileURL, fstatat(AT_FDCWD, file.path, &info, selection == nil ? 0 : AT_SYMLINK_NOFOLLOW_ANY) == 0,
              info.st_mode & S_IFMT == S_IFREG, info.st_size > 0 else { throw ServerError.unreadable }
        if let selection, !selection.matches(file, info) { throw LibraryError.changed }
        let volume = (try? file.resourceValues(forKeys: [.volumeUUIDStringKey]))?.volumeUUIDString ?? String(info.st_dev)
        let modified = info.st_mtimespec
        let identity = "mac/1/\(volume)/\(info.st_ino)/\(info.st_size)/\(modified.tv_sec)/\(modified.tv_nsec)"
        return SHA256.hash(data: Data(identity.utf8)).map { String(format: "%02x", $0) }.joined()
    }

    public func start(file: URL, localIP: String, tvIP: String, selection: LibraryVideo? = nil) async throws -> URL {
        try Task.checkCancellation()
        let next = try Session(file: file, localIP: localIP, tvIP: tvIP, selection: selection)
        replace(with: next)
        return next.url
    }

    public func startStream(file: URL, localIP: String, tvIP: String, source: LiveStreamSource,
                            selection: LibraryVideo? = nil) async throws -> URL {
        try Task.checkCancellation()
        let next = try Session(file: file, localIP: localIP, tvIP: tvIP, source: source, selection: selection)
        replace(with: next)
        return next.url
    }

    private func replace(with next: Session?) {
        let previous = lock.withLock {
            defer { session = next }
            return session
        }
        // Stopping an encoder may itself access the server or wait for a worker.
        previous?.stop()
    }

    public func stop() { replace(with: nil) }

    deinit { stop() }
}

private enum ServerError: LocalizedError {
    case invalidAddress, unreadable, empty, listen

    var errorDescription: String? {
        switch self {
        case .invalidAddress: return "局域网地址无效，请重新搜索电视。"
        case .unreadable: return "无法读取视频，请检查文件和访问权限后重新选择。"
        case .empty: return "视频文件为空，请重新选择。"
        case .listen: return "无法在本机开启视频服务，请检查网络连接和本地网络权限。"
        }
    }
}

private final class Session: @unchecked Sendable {
    let url: URL
    private let movie: Movie
    private let tv: in_addr_t
    private let listener: DispatchSourceRead
    private let queue = DispatchQueue(label: "MiTVCast.VideoServer")
    private var clients = Set<Int32>() // accessed only on queue
    private var total: Int64 = 0
    var bytesSent: Int64 { queue.sync { total } }

    init(file: URL, localIP: String, tvIP: String, source: LiveStreamSource? = nil, selection: LibraryVideo?) throws {
        var address = sockaddr_in()
        address.sin_family = sa_family_t(AF_INET)
        address.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        var renderer = in_addr()
        guard inet_pton(AF_INET, localIP, &address.sin_addr) == 1,
              inet_pton(AF_INET, tvIP, &renderer) == 1,
              address.sin_addr.s_addr != INADDR_ANY, renderer.s_addr != INADDR_ANY else {
            throw ServerError.invalidAddress
        }
        tv = renderer.s_addr
        movie = try Movie(file: file, source: source, selection: selection)

        let fd = socket(AF_INET, SOCK_STREAM, 0)
        guard fd >= 0 else { throw ServerError.listen }
        var length = socklen_t(address.sin_len)
        let bound = withUnsafeMutablePointer(to: &address) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                Darwin.bind(fd, $0, length) == 0 && listen(fd, 8) == 0 &&
                    getsockname(fd, $0, &length) == 0
            }
        }
        guard bound, fcntl(fd, F_SETFL, O_NONBLOCK) == 0, fcntl(fd, F_SETFD, FD_CLOEXEC) == 0,
              let mediaURL = URL(string: "http://\(localIP):\(UInt16(bigEndian: address.sin_port))\(movie.path)") else {
            close(fd)
            throw ServerError.listen
        }
        url = mediaURL
        listener = DispatchSource.makeReadSource(fileDescriptor: fd, queue: queue)
        listener.setEventHandler { [weak self] in self?.acceptClient(fd) }
        listener.setCancelHandler { close(fd) }
        listener.resume()
    }

    func stop() {
        queue.sync {
            listener.cancel()
            // Interrupt blocked reads/writes. Only the worker's completion closes its descriptor.
            for client in clients { shutdown(client, SHUT_RDWR) }
        }
        movie.source?.stop()
    }

    private func acceptClient(_ fd: Int32) {
        guard !listener.isCancelled else { return }
        var peer = sockaddr_in()
        var length = socklen_t(MemoryLayout<sockaddr_in>.size)
        let client = withUnsafeMutablePointer(to: &peer) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { accept(fd, $0, &length) }
        }
        guard client >= 0 else { return }
        var yes: Int32 = 1
        var timeout = timeval(tv_sec: 10, tv_usec: 0)
        guard peer.sin_addr.s_addr == tv, clients.count < 8,
              fcntl(client, F_SETFL, 0) == 0, fcntl(client, F_SETFD, FD_CLOEXEC) == 0,
              setsockopt(client, SOL_SOCKET, SO_NOSIGPIPE, &yes, socklen_t(MemoryLayout.size(ofValue: yes))) == 0,
              setsockopt(client, SOL_SOCKET, SO_RCVTIMEO, &timeout, socklen_t(MemoryLayout.size(ofValue: timeout))) == 0 else {
            close(client)
            return
        }
        clients.insert(client)
        DispatchQueue.global(qos: .userInitiated).async { [self] in
            movie.serve(client) { [self] count in queue.sync { total += Int64(count) } }
            queue.async { [self] in
                clients.remove(client)
                close(client)
            }
        }
    }
}

/// Serialize writes and invalidate an escaped callback before its socket can be reused.
private final class StreamWriter: @unchecked Sendable {
    private let lock = NSLock()
    private var sink: ((Data) -> Bool)?

    init(_ sink: @escaping (Data) -> Bool) { self.sink = sink }

    func write(_ data: Data) -> Bool {
        lock.withLock { sink?(data) ?? false }
    }

    func invalidate() { lock.withLock { sink = nil } }
}

private struct Movie: Sendable {
    let file: URL
    let source: LiveStreamSource?
    let path: String
    let mimeType: String
    let size: Int64
    let handle: FileHandle

    init(file: URL, source: LiveStreamSource?, selection: LibraryVideo?) throws {
        guard file.isFileURL else { throw ServerError.unreadable }
        self.file = file
        self.source = source
        let fd = open(file.path, O_RDONLY | O_NONBLOCK | O_CLOEXEC | (selection == nil ? 0 : O_NOFOLLOW_ANY))
        guard fd >= 0 else { throw ServerError.unreadable }
        handle = FileHandle(fileDescriptor: fd, closeOnDealloc: true)
        var info = stat()
        guard fstat(fd, &info) == 0, info.st_mode & S_IFMT == S_IFREG else { throw ServerError.unreadable }
        if let selection, !selection.matches(file, info) { throw LibraryError.changed }
        guard info.st_size > 0 else { throw ServerError.empty }
        size = info.st_size
        let suffix = source?.format.rawValue ?? file.pathExtension.lowercased()
        mimeType = VideoServer.mimeType(forExtension: suffix)
        let ext = mimeType == "application/octet-stream" && suffix != "zip" ? "bin" : suffix
        path = "/\(UUID().uuidString)/video.\(ext)"
    }

    func serve(_ client: Int32, record: @escaping @Sendable (Int) -> Void) {
        func reject(_ status: String, extra: String = "") {
            _ = sendText(client, "HTTP/1.1 \(status)\r\n\(extra)Content-Length: 0\r\nConnection: close\r\n\r\n")
        }
        guard let request = readHeaders(client) else { return }
        let lines = request.components(separatedBy: "\r\n")
        let start = lines[0].split(separator: " ")
        guard start.count == 3 else { return reject("400 Bad Request") }
        guard start[1] == path else { return reject("404 Not Found") }
        guard start[0] == "GET" || start[0] == "HEAD" else {
            return reject("405 Method Not Allowed", extra: "Allow: GET, HEAD\r\n")
        }
        if let source {
            // A transcoder may reopen the path for each GET. Reject a replaced file.
            var pinned = stat(), current = stat()
            guard fstat(handle.fileDescriptor, &pinned) == 0,
                  fstatat(AT_FDCWD, file.path, &current, 0) == 0,
                  pinned.st_dev == current.st_dev, pinned.st_ino == current.st_ino else {
                return reject("410 Gone")
            }
            // Live streams have no known length or byte offsets. Ignore Range probes and delimit by EOF.
            let headers = "HTTP/1.1 200 OK\r\nContent-Type: \(mimeType)\r\n" +
                "Accept-Ranges: none\r\ntransferMode.dlna.org: Streaming\r\n" +
                "contentFeatures.dlna.org: \(VideoServer.streamFeatures)\r\nConnection: close\r\n\r\n"
            guard sendText(client, headers), start[0] == "GET" else { return }
            let writer = StreamWriter { data in
                data.withUnsafeBytes { sendAll(client, $0[...], record: record) }
            }
            defer { writer.invalidate() }
            // After the headers, an encoder error can only terminate the response.
            try? source.stream { writer.write($0) }
            return
        }
        let ranges = lines.dropFirst().filter { $0.lowercased().hasPrefix("range:") }
        var range = 0..<size
        var status = "200 OK"
        var extra = ""
        if let header = ranges.first {
            let value = header.dropFirst(6).trimmingCharacters(in: .whitespaces).lowercased()
            guard ranges.count == 1, let bytes = byteRange(value) else {
                return reject("416 Range Not Satisfiable", extra: "Content-Range: bytes */\(size)\r\n")
            }
            range = bytes
            status = "206 Partial Content"
            extra = "Content-Range: bytes \(range.lowerBound)-\(range.upperBound - 1)/\(size)\r\n"
        }
        let headers = "HTTP/1.1 \(status)\r\n\(extra)" +
            "Content-Type: \(mimeType)\r\nContent-Length: \(range.upperBound - range.lowerBound)\r\n" +
            "Accept-Ranges: bytes\r\ntransferMode.dlna.org: Streaming\r\n" +
            "contentFeatures.dlna.org: \(VideoServer.contentFeatures)\r\nConnection: close\r\n\r\n"
        guard sendText(client, headers), start[0] == "GET" else { return }

        // pread keeps simultaneous seeks independent and pins the original file even after a rename.
        var offset = range.lowerBound
        var buffer = [UInt8](repeating: 0, count: 256 * 1024)
        while offset < range.upperBound {
            let length = min(buffer.count, Int(range.upperBound - offset))
            let count = pread(handle.fileDescriptor, &buffer, length, offset)
            if count < 0 && errno == EINTR { continue }
            guard count > 0, buffer.withUnsafeBytes({ sendAll(client, $0.prefix(count), record: record) }) else { break }
            offset += Int64(count)
        }
    }

    private func byteRange(_ value: String) -> Range<Int64>? {
        guard value.hasPrefix("bytes=") else { return nil }
        let pair = value.dropFirst(6).split(separator: "-", omittingEmptySubsequences: false)
        guard pair.count == 2 else { return nil }
        if pair[0].isEmpty {
            guard let n = Int64(pair[1]), n > 0 else { return nil }
            return max(0, size - n)..<size
        }
        guard let first = Int64(pair[0]), first >= 0, first < size else { return nil }
        if pair[1].isEmpty { return first..<size }
        guard let last = Int64(pair[1]), last >= first else { return nil }
        return first..<(min(size - 1, last) + 1)
    }

    private func readHeaders(_ client: Int32) -> String? {
        var data = Data()
        let end = Data([13, 10, 13, 10])
        var bytes = [UInt8](repeating: 0, count: 2048)
        while data.count < 16 * 1024 {
            let count = recv(client, &bytes, bytes.count, 0)
            if count < 0 && errno == EINTR { continue }
            guard count > 0 else { break }
            data.append(contentsOf: bytes.prefix(count))
            if let delimiter = data.range(of: end) {
                return String(decoding: data[..<delimiter.lowerBound], as: UTF8.self)
            }
        }
        return nil
    }

    private func sendText(_ client: Int32, _ text: String) -> Bool {
        Data(text.utf8).withUnsafeBytes { sendAll(client, $0[...]) }
    }

    private func sendAll(_ client: Int32, _ bytes: Slice<UnsafeRawBufferPointer>, record: (Int) -> Void = { _ in }) -> Bool {
        var remaining = UnsafeRawBufferPointer(rebasing: bytes)
        while !remaining.isEmpty {
            let n = send(client, remaining.baseAddress, remaining.count, 0)
            if n < 0 && errno == EINTR { continue }
            guard n > 0 else { return false }
            record(n)
            remaining = UnsafeRawBufferPointer(rebasing: remaining.dropFirst(n))
        }
        return true
    }
}
