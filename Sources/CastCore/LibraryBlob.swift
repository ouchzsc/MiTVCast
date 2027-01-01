import CryptoKit
import Darwin
import Foundation

/// MC2 signs the offer, not the file name or a caller-provided URL. One TCP
/// request supplies the 32 ASCII token bytes and receives a big-endian UInt32
/// length and exactly that many bytes. The signed digest binds the response.
public final class LibraryBlob: @unchecked Sendable {
    private static let limit = 512 * 1024
    private static var failure: PeerFailure { PeerFailure("共享视频数据已失效，请刷新后重试。") }
    private static func digest(_ data: Data) -> String {
        SHA256.hash(data: data).map { String(format: "%02x", $0) }.joined()
    }

    public let offer: String
    private let source: DispatchSourceRead
    private let lock = NSLock()
    private var client: Int32?
    private var attempts = 0

    public init(data: Data, localIP: String, peerIP: String) throws {
        guard (1...Self.limit).contains(data.count) else { throw Self.failure }
        let peer = try Self.address(peerIP).sin_addr.s_addr
        var address = try Self.address(localIP)
        let fd = socket(AF_INET, SOCK_STREAM, 0)
        guard fd >= 0 else { throw Self.failure }
        var length = socklen_t(address.sin_len)
        let bound = withUnsafeMutablePointer(to: &address) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                Darwin.bind(fd, $0, length) == 0 && listen(fd, 2) == 0 && getsockname(fd, $0, &length) == 0
            }
        }
        guard bound, fcntl(fd, F_SETFL, O_NONBLOCK) == 0, fcntl(fd, F_SETFD, FD_CLOEXEC) == 0 else {
            close(fd)
            throw Self.failure
        }
        let token = PeerMessage.randomID()
        offer = "blob,\(UInt16(bigEndian: address.sin_port)),\(token),\(Self.digest(data))"
        source = DispatchSource.makeReadSource(fileDescriptor: fd, queue: DispatchQueue(label: "MiTVCast.LibraryBlob"))
        source.setCancelHandler { close(fd) }
        // A private serial queue permits only one candidate transfer at a time.
        source.setEventHandler { [weak self] in
            self?.serve(fd, peer: peer, token: token, data: data)
        }
        source.resume()
        DispatchQueue.global().asyncAfter(deadline: .now() + 15) { [weak self] in self?.stop() }
    }

    public func stop() {
        lock.withLock {
            source.cancel()
            // The worker owns close(). Interrupt IO without racing descriptor reuse.
            if let client { shutdown(client, SHUT_RDWR) }
        }
    }

    deinit { stop() }

    private func serve(_ fd: Int32, peer: in_addr_t, token: String, data: Data) {
        var remote = sockaddr_in()
        var size = socklen_t(MemoryLayout<sockaddr_in>.size)
        let socket = withUnsafeMutablePointer(to: &remote) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { accept(fd, $0, &size) }
        }
        guard socket >= 0 else { return }
        attempts += 1
        defer {
            lock.withLock { client = nil }
            close(socket)
            if attempts >= 8 { stop() }
        }
        guard remote.sin_addr.s_addr == peer,
              lock.withLock({ client = socket; return !source.isCancelled }) else { return }
        do {
            let channel = try Channel(socket, seconds: 5)
            guard try channel.read(32) == Data(token.utf8) else { return }
            let header = withUnsafeBytes(of: UInt32(data.count).bigEndian) { Data($0) }
            try channel.write(header)
            try channel.write(data)
            source.cancel()
        } catch { /* A disconnected or invalid client gets no further data. */ }
    }

    public static func fetch(_ offer: String, from peerIP: String) async throws -> Data {
        let (port, token, hash) = try fields(offer, tag: "blob")
        guard PeerMessage.isID(token), hash.utf8.count == 64,
              hash.utf8.allSatisfy({ (48...57).contains($0) || (97...102).contains($0) }) else { throw failure }
        let host = try address(peerIP, port: port)
        try Task.checkCancellation()
        let data: Data = try await withCheckedThrowingContinuation { continuation in
            DispatchQueue.global(qos: .userInitiated).async {
                continuation.resume(with: Result {
                    let fd = socket(AF_INET, SOCK_STREAM, 0)
                    guard fd >= 0 else { throw failure }
                    defer { close(fd) }
                    let channel = try Channel(fd, seconds: 8)
                    try connect(fd, host)
                    try channel.write(Data(token.utf8))
                    let count = try channel.read(4).reduce(0) { ($0 << 8) | Int($1) }
                    guard (1...limit).contains(count) else { throw failure }
                    let payload = try channel.read(count)
                    guard digest(payload) == hash else { throw failure }
                    return payload
                })
            }
        }
        try Task.checkCancellation()
        return data
    }

    private static func fields(_ offer: String, tag: String) throws -> (UInt16, String, String) {
        guard offer.utf8.count <= 180 else { throw failure }
        let parts = offer.split(separator: ",", omittingEmptySubsequences: false)
        guard parts.count == 4, parts[0] == tag, let port = UInt16(parts[1]),
              port >= 1024, String(port) == parts[1] else { throw failure }
        return (port, String(parts[2]), String(parts[3]))
    }

    public static func streamOffer(_ url: URL) throws -> String {
        guard let ip = url.host, let port = url.port, url.pathComponents.count == 3 else { throw failure }
        let offer = "stream,\(port),\(url.pathComponents[1]),\(url.pathExtension)"
        guard try streamURL(offer, from: ip).absoluteString == url.absoluteString else { throw failure }
        return offer
    }

    public static func streamURL(_ offer: String, from peerIP: String) throws -> URL {
        _ = try address(peerIP)
        let (port, token, ext) = try fields(offer, tag: "stream")
        guard let id = UUID(uuidString: token), id.uuidString == token.uppercased(),
              token != "00000000-0000-0000-0000-000000000000",
              ext.utf8.allSatisfy({ (48...57).contains($0) || (97...122).contains($0) }),
              let url = URL(string: "http://\(peerIP):\(port)/\(token)/video.\(ext)"),
              VideoServer.mimeType(for: url) != "application/octet-stream" else { throw failure }
        return url
    }

    /// A UDP connect asks the kernel for the route; it sends no datagram.
    public static func localIP(for peerIP: String) throws -> String {
        var target = try address(peerIP, port: 18768)
        let fd = socket(AF_INET, SOCK_DGRAM, 0)
        guard fd >= 0 else { throw failure }
        defer { close(fd) }
        try connect(fd, target)
        var size = socklen_t(target.sin_len)
        let result = withUnsafeMutablePointer(to: &target) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { getsockname(fd, $0, &size) }
        }
        guard result == 0 else { throw failure }
        return PeerDatagram.LAN.string(target.sin_addr)
    }

    private static func address(_ ip: String, port: UInt16 = 0) throws -> sockaddr_in {
        var addr = sockaddr_in()
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        addr.sin_port = port.bigEndian
        guard inet_pton(AF_INET, ip, &addr.sin_addr) == 1,
              PeerDatagram.LAN.string(addr.sin_addr) == ip else { throw failure }
        switch UInt32(bigEndian: addr.sin_addr.s_addr) {
        case 0x0a000000...0x0affffff, 0xac100000...0xac1fffff, 0xc0a80000...0xc0a8ffff, 0x7f000001: return addr
        default: throw failure
        }
    }

    private static func connect(_ fd: Int32, _ address: sockaddr_in) throws {
        let result = withUnsafePointer(to: address) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { Darwin.connect(fd, $0, socklen_t(address.sin_len)) }
        }
        guard result == 0 || errno == EINPROGRESS else { throw failure }
    }

    /// Absolute deadline also limits peers sending a single byte at a time.
    private struct Channel {
        let fd: Int32
        let deadline: TimeInterval

        init(_ fd: Int32, seconds: TimeInterval) throws {
            self.fd = fd
            deadline = ProcessInfo.processInfo.systemUptime + seconds
            var yes: Int32 = 1
            guard fcntl(fd, F_SETFD, FD_CLOEXEC) == 0, fcntl(fd, F_SETFL, O_NONBLOCK) == 0,
                  setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &yes, socklen_t(MemoryLayout.size(ofValue: yes))) == 0
            else { throw failure }
        }

        func transfer(_ event: Int16, size: Int, step: (Int) -> Int) throws {
            var offset = 0
            var pollfd = Darwin.pollfd(fd: fd, events: event, revents: 0)
            while offset < size {
                let ms = Int32((deadline - ProcessInfo.processInfo.systemUptime) * 1000)
                guard ms > 0 else { throw failure }
                let result = Darwin.poll(&pollfd, 1, ms)
                if result < 0 && errno == EINTR { continue }
                guard result > 0, pollfd.revents & event != 0 else { throw failure }
                let n = step(offset)
                if n < 0 && (errno == EINTR || errno == EAGAIN) { continue }
                guard n > 0 else { throw failure }
                offset += n
            }
        }

        func read(_ count: Int) throws -> Data {
            var data = Data(count: count)
            try data.withUnsafeMutableBytes { bytes in
                try transfer(Int16(POLLIN), size: count) { recv(fd, bytes.baseAddress! + $0, count - $0, 0) }
            }
            return data
        }

        func write(_ data: Data) throws {
            try data.withUnsafeBytes { bytes in
                try transfer(Int16(POLLOUT), size: bytes.count) {
                    send(fd, bytes.baseAddress! + $0, bytes.count - $0, 0)
                }
            }
        }
    }
}
