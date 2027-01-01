import AVFoundation
import Foundation
import Testing
@testable import MiTVCast

@Suite(.enabled(if: LibraryPlayerTests.ffmpeg != nil))
@MainActor struct HEVCPlaybackTests {
    private func run(_ tool: URL, _ arguments: [String]) throws -> Data {
        let process = Process(), output = Pipe()
        process.executableURL = tool
        process.arguments = ["-nostdin", "-v", "error"] + arguments
        process.standardOutput = output
        try process.run()
        let bytes = output.fileHandleForReading.readDataToEndOfFile()
        process.waitUntilExit()
        try #require(process.terminationStatus == 0)
        return bytes
    }

    // Parameter sets can move between the container and the byte stream. Compare
    // just the compressed picture slices, which must survive remuxing verbatim.
    private func firstPicture(_ tool: URL, _ file: URL) throws -> Data {
        let picture = try run(tool, ["-i", file.path, "-map", "0:v:0", "-c:v", "copy", "-frames:v", "1",
                                     "-bsf:v", "hevc_mp4toannexb,filter_units=pass_types=0-31", "-f", "hevc", "pipe:1"])
        try #require(!picture.isEmpty)
        return picture
    }

    private func decode(_ session: LibraryPlayerSession, caption: String) async throws -> URL {
        for _ in 0..<150 {
            if session.failure != nil || (!session.loading && session.caption == caption) { break }
            try await Task.sleep(for: .milliseconds(40))
        }
        try #require(session.failure == nil && !session.loading && session.caption == caption)
        let item = try #require(session.player.currentItem)
        let asset = try #require(item.asset as? AVURLAsset)
        let track = try #require(try await asset.loadTracks(withMediaType: .video).first)
        let format = try #require(try await track.load(.formatDescriptions).first)
        #expect(format.mediaSubType.rawValue == kCMVideoCodecType_HEVC)
        // A ready player item alone does not establish that the decoder has
        // received the HEVC parameter sets needed to produce an actual picture.
        let generator = AVAssetImageGenerator(asset: asset)
        let frame = try await generator.image(at: item.currentTime()).image
        #expect(frame.width == 192 && frame.height == 144)
        return asset.url
    }

    @Test func main10WithTextSubtitlesDecodesBeforeAndAfterSeekWithoutReencoding() async throws {
        let tool = try #require(LibraryPlayerTests.ffmpeg)
        let root = try #require(realpath(FileManager.default.temporaryDirectory.path, nil))
        defer { free(root) }
        let directory = URL(fileURLWithPath: String(cString: root)).appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: false)
        defer { try? FileManager.default.removeItem(at: directory) }
        let movie = directory.appendingPathComponent("main10.mkv")
        let text = directory.appendingPathComponent("text.srt")
        try """
        1
        00:00:00,200 --> 00:00:04,500
        开始

        2
        00:00:12,000 --> 00:00:15,500
        跳转后

        """.write(to: text, atomically: true, encoding: .utf8)
        _ = try run(tool, ["-f", "lavfi", "-i", "testsrc2=s=192x144:r=24:d=16,format=yuv420p10le",
                           "-f", "lavfi", "-i", "anullsrc=cl=5.1:r=48000:d=16", "-i", text.path,
                           "-map", "0:v", "-map", "1:a", "-map", "2:s", "-metadata:s:s:0", "language=chi",
                           "-c:v", "libx265", "-profile:v", "main10", "-preset", "ultrafast", "-g", "48", "-bf", "0",
                           "-x265-params", "pools=none:frame-threads=1:log-level=error:scenecut=0:open-gop=0",
                           "-color_primaries", "bt709", "-color_trc", "bt709", "-colorspace", "bt709",
                           "-c:a", "eac3", "-c:s", "srt", movie.path])

        let session = LibraryPlayerSession(executable: tool)
        defer { session.stop() }
        session.player.isMuted = true
        session.start(url: movie, duration: 16)
        let first = try await decode(session, caption: "开始")
        session.toggle()
        let original = try firstPicture(tool, movie)
        #expect(try firstPicture(tool, first) == original)
        session.seek(14)
        let second = try await decode(session, caption: "跳转后")
        #expect(first != second)
        #expect(session.paused && abs(session.elapsed - 14) < 0.4)
    }
}
