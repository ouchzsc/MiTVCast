import Foundation
import Testing
@testable import CastCore

struct FFmpegDurationTests {
    static let ffmpeg = ProcessInfo.processInfo.environment["MITVCAST_FFMPEG"].map(URL.init(fileURLWithPath:))
        ?? AACStream.executable

    @Test func readsAcrossEverySplitWithoutAcceptingPartialSeconds() {
        let input = Data("Input #0:\n  Duration: 01:02:03.45, start: 0.0, bitrate: 12 kb/s\n".utf8)
        for split in 0..<input.count {
            let parser = FFmpegDurationParser()
            #expect(parser.append(input.prefix(split)) == nil)
            #expect(parser.append(input.dropFirst(split)) == 3723.45)
            #expect(parser.append(input) == nil)
        }
    }

    @Test func ignoresMetadataInvalidTimesAndUnboundedLogs() {
        let parser = FFmpegDurationParser()
        #expect(parser.append(Data("    Duration: 00:00:55.55, title\n  Duration: N/A, start: 0.0\n".utf8)) == nil)
        #expect(parser.append(Data("  Duration: 00:60:00.00,\n  Duration: 999999:00:00.00,\n".utf8)) == nil)
        #expect(parser.append(Data(repeating: 65, count: 65536)) == nil)
        #expect(parser.append(Data("\n  Duration: 00:00:10.00,\n".utf8)) == nil)
    }

    @Test(.enabled(if: FFmpegDurationTests.ffmpeg != nil))
    func probesOnlyTheSelectedFile() async throws {
        let tool = try #require(Self.ffmpeg)
        let manager = FileManager.default
        let root = manager.temporaryDirectory.appendingPathComponent(UUID().uuidString, isDirectory: true)
        try manager.createDirectory(at: root, withIntermediateDirectories: false)
        defer { try? manager.removeItem(at: root) }
        let movie = root.appendingPathComponent("Movie 01.mkv")
        let producer = Process()
        producer.executableURL = tool
        producer.arguments = ["-nostdin", "-v", "error", "-f", "lavfi", "-i", "color=s=128x72:r=12:d=6.5",
                              "-c:v", "libx264", "-preset", "ultrafast", "-threads", "1", movie.path]
        try producer.run()
        producer.waitUntilExit()
        try #require(producer.terminationStatus == 0)
        let library = try VideoLibrary(root: root)
        let page = try await library.page(id: "", offset: 0)
        let item = try #require(page.items.first)
        let selection = try await library.video(id: item.id)
        #expect(await selection.probeDuration(executable: nil) == nil)
        #expect(await selection.probeDuration(executable: tool) == 6.5)
        let original = root.appendingPathComponent("original.mkv")
        try manager.moveItem(at: movie, to: original)
        try manager.copyItem(at: original, to: movie)
        #expect(await selection.probeDuration(executable: tool) == nil)
        try manager.removeItem(at: movie)
        try manager.createSymbolicLink(at: movie, withDestinationURL: original)
        #expect(await selection.probeDuration(executable: tool) == nil)
    }
}
