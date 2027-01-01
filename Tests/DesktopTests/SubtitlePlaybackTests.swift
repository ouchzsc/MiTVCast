import AVFoundation
import Foundation
import Testing
@testable import MiTVCast
import CastCore

@Suite(.serialized, .enabled(if: LibraryPlayerTests.ffmpeg != nil))
@MainActor struct SubtitlePlaybackTests {
    private func movie(_ tool: URL, directory: URL, native: Bool) throws -> URL {
        let file = directory.appendingPathComponent(native ? "native.mp4" : "dialogue.mkv")
        let srt = directory.appendingPathComponent("text.srt")
        try """
        1
        00:00:00,200 --> 00:00:08,500
        首句

        2
        00:00:12,000 --> 00:00:16,000
        第二句

        3
        00:00:20,000 --> 00:00:26,000
        第三句

        """.write(to: srt, atomically: true, encoding: .utf8)
        let producer = Process()
        producer.executableURL = tool
        var args = ["-nostdin", "-v", "error", "-f", "lavfi", "-i", "color=s=128x72:r=12:d=28",
                    "-f", "lavfi", "-i", native ? "anullsrc=cl=stereo:d=28" : "anullsrc=cl=5.1:d=28",
                    "-i", srt.path, "-map", "0:v", "-map", "1:a", "-map", "2:s", "-map", "2:s",
                    "-c:v", "libx264", "-preset", "ultrafast", "-threads", "1", "-g", "24",
                    "-c:a", native ? "aac" : "eac3", "-metadata:s:a:0", "language=kor",
                    "-metadata:s:s:0", native ? "language=eng" : "language=chi",
                    "-metadata:s:s:1", "language=chi", "-disposition:s:0", "default", "-disposition:s:1", "0"]
        if native {
            args += ["-c:s", "mov_text"]
        } else {
            args += ["-c:s:0", "ass", "-c:s:1", "srt", "-metadata:s:s:0", "title=简中 ASS",
                     "-metadata:s:s:1", "title=简中 SRT"]
        }
        producer.arguments = args + [file.path]
        try producer.run()
        producer.waitUntilExit()
        try #require(producer.terminationStatus == 0)
        return file
    }

    private func directory() throws -> URL {
        let path = try #require(realpath(FileManager.default.temporaryDirectory.path, nil))
        defer { free(path) }
        let dir = URL(fileURLWithPath: String(cString: path))
            .appendingPathComponent(UUID().uuidString, isDirectory: true)
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: false)
        return dir
    }

    private func ready(_ session: LibraryPlayerSession, caption: String? = nil) async throws {
        for _ in 0..<150 {
            if session.failure != nil { break }
            if !session.loading && (caption == nil || session.caption == caption) { return }
            try await Task.sleep(for: .milliseconds(40))
        }
        try #require(session.failure == nil && !session.loading)
        #expect(session.caption == caption)
    }

    @Test(arguments: [false, true]) func movieWithTextTracks(overHTTP: Bool) async throws {
        let tool = try #require(LibraryPlayerTests.ffmpeg)
        let dir = try directory()
        defer { try? FileManager.default.removeItem(at: dir) }
        let file = try movie(tool, directory: dir, native: false)
        let server = VideoServer()
        defer { server.stop() }
        let url = overHTTP ? try await server.start(file: file, localIP: "127.0.0.1", tvIP: "127.0.0.1") : file
        let session = LibraryPlayerSession(executable: tool)
        defer { session.stop() }
        session.player.isMuted = true
        session.start(url: url, duration: 28)
        try await ready(session, caption: "首句")
        try #require(session.selectedSubtitle == 3)
        #expect(session.subtitles.map(\.id) == [2, 3])
        session.toggle()
        session.seek(7.5)
        try await ready(session, caption: "首句")
        #expect(abs(session.elapsed - 7.5) < 0.4)
        session.seek(10)
        try await ready(session)
        #expect(session.caption == nil)
        session.seek(22.5)
        try await ready(session, caption: "第三句")
        #expect(abs(session.elapsed - 22.5) < 0.4)
        session.selectSubtitle(2)
        try await ready(session, caption: "第三句")
        #expect(session.selectedSubtitle == 2 && session.paused)
        session.selectSubtitle(nil)
        try await ready(session)
        #expect(session.caption == nil && session.selectedSubtitle == nil)
        session.seek(13.5)
        session.selectSubtitle(3)
        try await ready(session, caption: "第二句")
        #expect(session.paused)
        session.stop()
        #expect(session.caption == nil && session.subtitles.isEmpty && session.player.items().isEmpty)
    }

    @Test func nativeMovieSelectsChineseAndCanDisableIt() async throws {
        let tool = try #require(LibraryPlayerTests.ffmpeg)
        let dir = try directory()
        defer { try? FileManager.default.removeItem(at: dir) }
        let file = try movie(tool, directory: dir, native: true)
        let tracks = await SubtitleTrack.inspect(file, executable: tool)
        #expect(SubtitleTrack.preferred(in: tracks)?.id == 3)
        let session = LibraryPlayerSession(executable: tool)
        defer { session.stop() }
        session.player.isMuted = true
        session.start(url: file, duration: 28)
        try await ready(session)
        let item = try #require(session.player.currentItem)
        let group = try #require(try await item.asset.loadMediaSelectionGroup(for: .legible))
        let selected = try #require(item.currentMediaSelection.selectedMediaOption(in: group))
        let tag = try #require(selected.extendedLanguageTag)
        #expect(tag == "chi" || tag.hasPrefix("zh"))
        #expect(!selected.hasMediaCharacteristic(.containsOnlyForcedSubtitles))
        session.selectSubtitle(nil)
        #expect(item.currentMediaSelection.selectedMediaOption(in: group) == nil)
    }
}
