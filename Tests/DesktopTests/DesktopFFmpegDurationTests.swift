import Foundation
import Testing
@testable import CastCore
@testable import MiTVCast

struct DesktopFFmpegDurationTests {
    static let tool = ProcessInfo.processInfo.environment["MITVCAST_FFMPEG"].map(URL.init(fileURLWithPath:))
        ?? AACStream.executable

    @Test(.enabled(if: DesktopFFmpegDurationTests.tool != nil))
    @MainActor func previewRoundsMatroskaSecondsAndRemuxKeepsTheFraction() async throws {
        let ffmpeg = try #require(Self.tool)
        let suite = UUID().uuidString
        let preferences = try #require(UserDefaults(suiteName: suite))
        defer { preferences.removePersistentDomain(forName: suite) }
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(suite, isDirectory: true)
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: false)
        defer { try? FileManager.default.removeItem(at: root) }
        let link = PeerControl(file: root.appendingPathComponent("devices.json"), name: "Mac")
        let library = DesktopLibrary(defaults: preferences, link: link, executable: ffmpeg)
        defer { library.stop() }
        let producer = Process()
        producer.executableURL = ffmpeg
        producer.arguments = ["-nostdin", "-v", "error", "-f", "lavfi", "-i", "color=s=128x72:r=5:d=3.2",
                              "-c:v", "libx264", "-preset", "ultrafast", "-threads", "1",
                              root.appendingPathComponent("旅行.MKV").path]
        try producer.run()
        producer.waitUntilExit()
        try #require(producer.terminationStatus == 0)
        try library.share(root)
        let page = try await library.page(nil, folder: "", offset: 0)
        let movie = try #require(page.items.first)
        let preview = try await library.preview(nil, id: movie.id)
        #expect(preview.duration == 4)
        #expect(preview.image != nil)
        let source = try await library.playURL(nil, id: movie.id)
        let remux = try PlayerRemux(source: source, position: 0, executable: ffmpeg)
        defer { remux.stop() }
        for _ in 0..<100 where remux.duration == 0 {
            try await Task.sleep(for: .milliseconds(20))
        }
        #expect(remux.duration == 3.2)
    }
}
