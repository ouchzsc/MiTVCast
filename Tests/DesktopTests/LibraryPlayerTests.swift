import AVFoundation
import Foundation
import Testing
@testable import MiTVCast
import CastCore

struct LibraryPlayerTests {
    static let ffmpeg = ProcessInfo.processInfo.environment["MITVCAST_FFMPEG"].map(URL.init(fileURLWithPath:))
        ?? AACStream.executable

    @Test @MainActor func playbackLabels() {
        #expect(LibraryPlayerControls.displayTitle("A.B.1080p.MKV") == "A.B.1080p")
        #expect(LibraryPlayerControls.displayTitle("A.B") == "A.B")
        #expect(LibraryPlayerControls.clock(0) == "00:00")
        #expect(LibraryPlayerControls.clock(3599.999) == "59:59")
        #expect(LibraryPlayerControls.clock(7384.7) == "2:03:04")
        #expect(LibraryPlayerControls.clock(.nan) == "--:--")
        #expect(LibraryPlayerControls.clock(.infinity) == "--:--")
    }

    @Test func relayRejectsUnrecognizedStreamURLs() throws {
        for value in ["file:///tmp/test.mp4", "https://127.0.0.1:1000/test.mp4",
                      "http://example.invalid:1000/a.mp4", "http://127.0.0.1/a.mp4",
                      "http://127.0.0.1:1000/a.txt", "http://user@127.0.0.1:1000/a.mp4"] {
            let url = try #require(URL(string: value))
            #expect(throws: URLError.self) { _ = try LibraryPlayerRelay(url) }
        }
    }

    @Test func relayReadsOnlyTheRequestedRange() async throws {
        let movie = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString + ".mp4")
        let file = Data((0..<8192).map { UInt8(truncatingIfNeeded: $0) })
        try file.write(to: movie, options: .withoutOverwriting)
        defer { try? FileManager.default.removeItem(at: movie) }
        let source = VideoServer()
        defer { source.stop() }
        let stream = try await source.start(file: movie, localIP: "127.0.0.1", tvIP: "127.0.0.1")
        let relay = try LibraryPlayerRelay(stream)
        defer { relay.stop() }
        let local = try await relay.start()
        #expect(local.host == "127.0.0.1")
        let config = URLSessionConfiguration.ephemeral
        config.connectionProxyDictionary = ["HTTPEnable": false, "HTTPSEnable": false, "SOCKSEnable": false,
                                            "ProxyAutoConfigEnable": false, "ProxyAutoDiscoveryEnable": false]
        let session = URLSession(configuration: config)
        defer { session.invalidateAndCancel() }
        var request = URLRequest(url: local, timeoutInterval: 5)
        request.setValue("bytes=713-4001", forHTTPHeaderField: "Range")
        let (data, response) = try await session.data(for: request)
        let result = try #require(response as? HTTPURLResponse)
        #expect(result.statusCode == 206)
        #expect(result.mimeType == "video/mp4")
        #expect(result.value(forHTTPHeaderField: "Content-Range") == "bytes 713-4001/8192")
        #expect(data == file.subdata(in: 713..<4002))
        #expect(source.bytesSent == 3289)
    }

    @Test @MainActor func unavailableMKVIsReported() async throws {
        let player = LibraryPlayerSession(executable: nil)
        defer { player.stop() }
        player.start(url: URL(fileURLWithPath: "/tmp/\(UUID().uuidString).mkv"), duration: 0)
        for _ in 0..<50 where player.loading { try await Task.sleep(for: .milliseconds(10)) }
        #expect(player.paused && !player.loading)
        #expect(player.failure?.contains("FFmpeg") == true)
    }

    @Test(.enabled(if: LibraryPlayerTests.ffmpeg != nil))
    @MainActor func silentMatroskaPlaysAndSeeksBeforeFullConversion() async throws {
        let tool = try #require(Self.ffmpeg)
        let temp = FileManager.default.temporaryDirectory
        let canonical = try #require(realpath(temp.path, nil))
        defer { free(canonical) }
        let movie = URL(fileURLWithPath: String(cString: canonical)).appendingPathComponent(UUID().uuidString + ".mkv")
        defer { try? FileManager.default.removeItem(at: movie) }
        let producer = Process()
        producer.executableURL = tool
        producer.arguments = ["-nostdin", "-v", "error", "-f", "lavfi", "-i", "color=s=128x72:r=12:d=60",
                              "-c:v", "libx264", "-preset", "ultrafast", "-threads", "1", "-g", "24", movie.path]
        try producer.run()
        producer.waitUntilExit()
        try #require(producer.terminationStatus == 0)

        let player = LibraryPlayerSession(executable: tool)
        defer { player.stop() }
        player.player.isMuted = true
        player.start(url: movie, duration: 60)
        for _ in 0..<100 where player.loading { try await Task.sleep(for: .milliseconds(50)) }
        try #require(player.failure == nil && !player.loading)
        #expect(player.player.currentItem?.presentationSize.width == 128)
        #expect((1...5).contains(player.player.items().count))
        player.toggle()
        player.seek(42.5)
        for _ in 0..<100 where player.loading { try await Task.sleep(for: .milliseconds(50)) }
        #expect(player.failure == nil && player.paused && !player.loading)
        #expect(abs(player.elapsed - 42.5) < 0.5)
        player.stop()
        #expect(player.player.items().isEmpty)
    }
}
