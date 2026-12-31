import Darwin
import Foundation
import Testing
@testable import CastCore

@Suite final class VideoServerTests {
    private let server = VideoServer()
    private let file = FileManager.default.temporaryDirectory
        .appendingPathComponent("\(UUID().uuidString)-本地 视频.MP4")
    private let loopback = "127.0.0.1"
    private let movie = Data("0123456789".utf8)
    private let session: URLSession = {
        let config = URLSessionConfiguration.ephemeral
        config.connectionProxyDictionary = [:]
        config.urlCache = nil
        config.timeoutIntervalForRequest = 3
        return URLSession(configuration: config)
    }()

    init() throws { try movie.write(to: file) }
    deinit {
        server.stop()
        session.invalidateAndCancel()
        try? FileManager.default.removeItem(at: file)
    }

    private func start() async throws -> URL {
        try await server.start(file: file, localIP: loopback, tvIP: loopback)
    }

    private func request(_ url: URL, _ method: String = "GET", range: String? = nil)
        async throws -> (Data, HTTPURLResponse) {
        var req = URLRequest(url: url)
        req.httpMethod = method
        req.setValue(range, forHTTPHeaderField: "Range")
        let (data, response) = try await session.data(for: req)
        return (data, try #require(response as? HTTPURLResponse))
    }

    @Test func testMovieAndHeaders() async throws {
        let url = try await start()
        #expect(url.host == loopback)
        #expect(url.pathExtension == "mp4")
        #expect(!url.path.contains("本地"))
        let (empty, head) = try await request(url, "HEAD")
        #expect(empty.isEmpty)
        #expect(head.statusCode == 200)
        #expect(head.value(forHTTPHeaderField: "Content-Length") == "10")
        #expect(head.value(forHTTPHeaderField: "Content-Type") == "video/mp4")
        #expect(head.value(forHTTPHeaderField: "Accept-Ranges") == "bytes")
        #expect(head.value(forHTTPHeaderField: "contentFeatures.dlna.org") == VideoServer.contentFeatures)
        #expect(server.bytesSent == 0)
        let (data, response) = try await request(url)
        #expect(response.statusCode == 200)
        #expect(data == movie)
        #expect(server.bytesSent == 10)
    }

    @Test func testByteRangesAndSeeks() async throws {
        let url = try await start()
        for (raw, interval) in [("0-0", 0..<1), ("2-6", 2..<7), ("8-", 8..<10),
                               ("-4", 6..<10), ("9-999", 9..<10), ("-42", 0..<10)] {
            let (data, response) = try await request(url, range: "bytes=\(raw)")
            #expect(response.statusCode == 206)
            #expect(data == movie.subdata(in: interval))
            #expect(response.value(forHTTPHeaderField: "Content-Range") ==
                    "bytes \(interval.lowerBound)-\(interval.upperBound - 1)/10")
        }
        for raw in ["10-", "-0", "8-7", "invalid", "1-2,5-6"] {
            let (data, response) = try await request(url, range: "bytes=\(raw)")
            #expect(response.statusCode == 416)
            #expect(response.value(forHTTPHeaderField: "Content-Range") == "bytes */10")
            #expect(data.isEmpty)
        }
    }

    @Test func testConcurrentReadsKeepOriginalFile() async throws {
        let blob = Data((0..<800_000).map { UInt8(truncatingIfNeeded: $0) })
        try blob.write(to: file)
        let url = try await start()
        // Even if a new file replaces this path, the cast must keep serving the selected file.
        try movie.write(to: file, options: .atomic)
        async let first = request(url, range: "bytes=0-399999")
        async let last = request(url, range: "bytes=399999-")
        let (a, b) = try await (first, last)
        #expect(a.0 == blob.prefix(400_000))
        #expect(b.0 == blob.suffix(400_001))
    }

    @Test func testOnlySelectedPathAndMethod() async throws {
        let url = try await start()
        let unknown = try await request(url.deletingLastPathComponent().appendingPathComponent("other.mp4"))
        #expect(unknown.1.statusCode == 404)
        let disallowed = try await request(url, "POST")
        #expect(disallowed.1.statusCode == 405)
        #expect(server.bytesSent == 0)
    }

    @Test func testSenderRestrictionRestartAndStop() async throws {
        let other = try await server.start(file: file, localIP: loopback, tvIP: "127.0.0.2")
        await checkUnreachable(other)
        let url = try await start()
        let next = try await start()
        #expect(next.path != url.path)
        await checkUnreachable(url)
        let response = try await request(next)
        #expect(response.0 == movie)
        server.stop()
        await checkUnreachable(next)
    }

    @Test func testStopInterruptsActiveStream() async throws {
        // Use a sparse file larger than the socket buffers. Hold the reader back until stop().
        let handle = try FileHandle(forWritingTo: file)
        let size = 64 * 1024 * 1024
        try handle.truncate(atOffset: UInt64(size))
        try handle.close()
        let url = try await start()
        let client = socket(AF_INET, SOCK_STREAM, 0)
        try #require(client >= 0)
        defer { close(client) }
        var timeout = timeval(tv_sec: 3, tv_usec: 0)
        let limit = socklen_t(MemoryLayout<timeval>.size)
        let configured = setsockopt(client, SOL_SOCKET, SO_RCVTIMEO, &timeout, limit)
        try #require(configured == 0)
        var address = sockaddr_in()
        address.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        address.sin_family = sa_family_t(AF_INET)
        address.sin_port = UInt16(try #require(url.port)).bigEndian
        address.sin_addr.s_addr = inet_addr(loopback)
        let connected = withUnsafePointer(to: &address) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                connect(client, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
            }
        }
        try #require(connected == 0)
        let message = "GET \(url.path) HTTP/1.1\r\nHost: localhost\r\n\r\n"
        let sent = message.withCString { send(client, $0, message.utf8.count, 0) }
        try #require(sent == message.utf8.count)
        var buffer = [UInt8](repeating: 0, count: 32 * 1024)
        var received = recv(client, &buffer, buffer.count, 0)
        try #require(received > 0)
        server.stop()
        while true {
            let n = recv(client, &buffer, buffer.count, 0)
            if n <= 0 {
                #expect(n == 0 || errno == ECONNRESET)
                break
            }
            received += n
        }
        #expect(received < size)
    }

    private func checkUnreachable(_ url: URL) async {
        do {
            _ = try await request(url)
            Issue.record("Unexpected connection to \(url)")
        } catch {}
    }

    @Test func testRejectsInvalidAddressesAndEmptyVideo() async throws {
        do {
            _ = try await server.start(file: file, localIP: "0.0.0.0", tvIP: loopback)
            Issue.record("Wildcard address should be rejected")
        } catch {}
        try Data().write(to: file)
        do {
            _ = try await start()
            Issue.record("Empty file should be rejected")
        } catch {}
    }
}
