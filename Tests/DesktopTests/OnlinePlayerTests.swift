import AVFoundation
import Foundation
import Testing
@testable import MiTVCast

@MainActor struct OnlinePlayerTests {
    private let address = URL(string: "https://example.invalid/test.m3u8")!

    @MainActor private final class DelayedRelay: OnlinePlayerRelay {
        var waiting: CheckedContinuation<URL, Error>?
        var stops = 0
        func start() async throws -> URL {
            try await withCheckedThrowingContinuation { waiting = $0 }
        }
        func stop() { stops += 1 }
        func complete(with url: URL) {
            waiting?.resume(returning: url)
            waiting = nil
        }
    }

    private func waitFor(_ predicate: () -> Bool) async throws {
        for _ in 0..<160 {
            if predicate() { return }
            try await Task.sleep(for: .milliseconds(50))
        }
        try #require(predicate())
    }

    @Test func onlyLocalRelayEndpointsReachThePlayer() throws {
        for path in ["media.mp4", "media.m3u8"] {
            let local = try #require(URL(string: "http://127.0.0.1:1234/id/" + path))
            #expect(OnlinePlayerSession.isLocalEndpoint(local))
        }
        for text in ["https://example.invalid/test.mp4", "file:///tmp/test.mp4", "http://127.0.0.1:0/test.mp4",
                     "http://localhost:1234/test.mp4", "http://user@127.0.0.1:1234/test.mp4",
                     "http://127.0.0.1/test.mp4", "http://127.0.0.1:1234/x.mp4?private",
                     "http://127.0.0.1:1234/x.m3u8#fragment", "http://127.0.0.1:1234/x.html"] {
            let invalid = try #require(URL(string: text))
            #expect(!OnlinePlayerSession.isLocalEndpoint(invalid))
        }
        #expect(OnlinePlayer.label("  山与海  ", fallback: "直播") == "山与海")
        #expect(OnlinePlayer.label(address.absoluteString, fallback: "直播") == "直播")
    }

    @Test func switchingAndClosingIgnoreLateRepliesAndStopEachRelay() async throws {
        let first = DelayedRelay(), second = DelayedRelay()
        var pending = [first, second]
        let session = OnlinePlayerSession { _ in pending.removeFirst() }
        session.player.isMuted = true
        defer {
            first.complete(with: address)
            second.complete(with: address)
            session.stop()
        }
        session.start(url: address, live: false)
        try await waitFor { first.waiting != nil }
        session.start(url: address, live: true)
        try await waitFor { second.waiting != nil }
        first.complete(with: address)
        try await Task.sleep(for: .milliseconds(50))
        #expect(first.stops == 1 && session.loading && session.failure == nil)
        session.stop()
        second.complete(with: address)
        try await Task.sleep(for: .milliseconds(50))
        #expect(second.stops == 1 && session.paused && !session.loading)
        #expect(session.failure == nil && session.player.currentItem == nil)
    }

    @Test func failureIsRedactedAndRetryCreatesAFreshRelay() async throws {
        let invalid = DelayedRelay()
        var attempts = 0
        let session = OnlinePlayerSession { url in
            attempts += 1
            if attempts == 1 { throw NSError(domain: url.absoluteString, code: 1) }
            return invalid
        }
        defer { invalid.complete(with: address); session.stop() }
        session.start(url: address, live: false)
        #expect(session.failure != nil && session.failure?.contains("example") == false)
        session.start(url: address, live: false)
        try await waitFor { invalid.waiting != nil }
        #expect(session.failure == nil)
        invalid.complete(with: address)
        try await waitFor { session.failure != nil }
        #expect(invalid.stops == 1 && session.player.currentItem == nil && session.paused)
        #expect(!session.loading && session.failure?.contains("example") == false)
    }

    @Test func failedOpenPreservesTheResumePointWithoutReportingZero() {
        let session = OnlinePlayerSession { _ in throw URLError(.cannotConnectToHost) }
        var reports = 0
        session.start(url: address, live: false, startSeconds: 123) { _, _ in reports += 1 }
        #expect(session.failure != nil && session.retrySeconds == 123)
        session.stop()
        #expect(reports == 0)
        #expect(session.retrySeconds == 0)
    }

    @Test(.enabled(if: LibraryPlayerTests.ffmpeg != nil))
    func resumesOnceAndSavesOnlyConfirmedProgress() async throws {
        let tool = try #require(LibraryPlayerTests.ffmpeg)
        let origin = try RelayTestOrigin(files: Self.fixture(using: tool))
        defer { origin.stop() }
        let base = try await origin.start()
        let session = OnlinePlayerSession { try origin.relay($0) }
        defer { session.stop() }
        session.player.isMuted = true
        let layer = AVPlayerLayer(player: session.player)
        layer.bounds = CGRect(x: 0, y: 0, width: 160, height: 90)
        defer { layer.player = nil }

        for name in ["video.mp4", "movie.m3u8"] {
            var reports = [(Double, Double)]()
            session.start(url: base.appending(path: name), live: false, startSeconds: 8) {
                reports.append(($0, $1))
            }
            try await waitFor { session.failure != nil || (session.player.currentItem?.currentTime().seconds ?? 0) > 8.2 }
            try #require(session.failure == nil)
            session.toggle()
            #expect(reports.first.map { $0.0 >= 8 && $0.0 < $0.1 } == true)
            // Scrubbing back must not reapply the opening bookmark. A pending
            // seek at shutdown must not replace the last confirmed position.
            session.seek(1)
            try await waitFor { reports.last.map { abs($0.0 - 1) < 0.5 } == true }
            session.seek(13)
            session.stop()
            #expect(reports.last.map { abs($0.0 - 1) < 0.5 } == true)
        }

        // Exiting before the first five-second interval still saves playback.
        var lastPosition = 0.0
        session.start(url: base.appending(path: "video.mp4"), live: false) { current, _ in lastPosition = current }
        try await waitFor { session.elapsed > 0.1 }
        session.stop()
        #expect(lastPosition > 0)
    }

    @Test(.enabled(if: LibraryPlayerTests.ffmpeg != nil))
    func mutedMovieAndLivePlaylistUseOnlyLocalRelay() async throws {
        let tool = try #require(LibraryPlayerTests.ffmpeg)
        let files = try Self.fixture(using: tool)
        let origin = try RelayTestOrigin(files: files)
        defer { origin.stop() }
        let base = try await origin.start()
        let session = OnlinePlayerSession { try origin.relay($0) }
        defer { session.stop() }
        session.player.isMuted = true
        // The fixture has no audio. A video-only HLS stream needs a visible
        // media consumer, even when no actual test window is on screen.
        let layer = AVPlayerLayer(player: session.player)
        layer.bounds = CGRect(x: 0, y: 0, width: 160, height: 90)
        defer { layer.player = nil }

        for name in ["video.mp4", "movie.m3u8", "live.m3u8"] {
            let live = name == "live.m3u8"
            var reports = [(Double, Double)]()
            session.start(url: base.appending(path: name), live: live) { reports.append(($0, $1)) }
            try await waitFor { session.failure != nil || (!session.loading && session.elapsed > 0.1) }
            try #require(session.failure == nil)
            try await waitFor { layer.isReadyForDisplay }
            let item = try #require(session.player.currentItem)
            let asset = try #require(item.asset as? AVURLAsset)
            #expect(OnlinePlayerSession.isLocalEndpoint(asset.url))
            #expect(asset.url.port != base.port && session.player.isMuted)
            #expect(asset.referenceRestrictions.contains(.forbidRemoteReferenceToLocal))
            #expect(asset.referenceRestrictions.contains(.forbidCrossSiteReference))
            if name == "video.mp4" { #expect(asset.referenceRestrictions == .forbidAll) }
            #expect(!session.player.allowsExternalPlayback)
            #expect(item.presentationSize.width == 160)
            session.toggle()
            #expect(session.paused)
            if live {
                let previous = session.elapsed
                session.seek(2)
                #expect(session.elapsed == previous && session.duration == 0)
            } else {
                try #require(session.duration >= 14)
                session.seek(8)
                try await waitFor { abs(item.currentTime().seconds - 8) < 1.0 }
                #expect(session.paused)
                session.toggle()
                try await waitFor { session.elapsed > 8.1 }
                #expect(!session.paused)
            }
            NotificationCenter.default.post(name: AVPlayerItem.didPlayToEndTimeNotification, object: item)
            try await waitFor { session.player.currentItem == nil }
            #expect(session.paused && session.finished == !live)
            #expect((session.failure != nil) == live)
            session.stop()
            if live {
                #expect(reports.isEmpty)
            } else {
                #expect(reports.last.map { $0.0 == $0.1 && $0.1 > 0 } == true)
                #expect(reports.filter { $0.0 == $0.1 }.count == 1)
            }
            #expect(session.player.currentItem == nil && session.elapsed == 0 && session.duration == 0)
        }
    }

    private static func fixture(using tool: URL) throws -> [String: Data] {
        let directory = FileManager.default.temporaryDirectory.appending(path: UUID().uuidString)
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: false)
        defer { try? FileManager.default.removeItem(at: directory) }
        func prepare(_ args: [String]) throws {
            let process = Process()
            process.executableURL = tool
            process.currentDirectoryURL = directory
            process.arguments = ["-nostdin", "-v", "error"] + args
            try process.run()
            process.waitUntilExit()
            try #require(process.terminationStatus == 0)
        }
        try prepare(["-f", "lavfi", "-i", "color=s=160x90:r=12:d=16", "-an", "-c:v", "libx264",
                     "-preset", "ultrafast", "-threads", "1", "-g", "24", "-movflags", "+faststart", "video.mp4"])
        try prepare(["-i", "video.mp4", "-c", "copy", "-f", "hls", "-hls_time", "2",
                     "-hls_list_size", "0", "-hls_segment_filename", "clip-%d.ts", "movie.m3u8"])
        var files = [String: Data]()
        for file in try FileManager.default.contentsOfDirectory(at: directory, includingPropertiesForKeys: nil) {
            files["/" + file.lastPathComponent] = try Data(contentsOf: file)
        }
        let playlist = try String(contentsOf: directory.appending(path: "movie.m3u8"), encoding: .utf8)
        files["/live.m3u8"] = Data(playlist.replacingOccurrences(of: "#EXT-X-ENDLIST", with: "").utf8)
        return files
    }
}
