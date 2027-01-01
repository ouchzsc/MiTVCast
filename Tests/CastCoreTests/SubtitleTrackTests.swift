import Foundation
import Testing
@testable import CastCore

struct SubtitleTrackTests {
    @Test func firstVideoIgnoresCoverArtAndOutputMapping() {
        #expect(SubtitleTrack.usesHEVC("  Stream #0:0: Video: hevc (Main 10), yuv420p10le"))
        #expect(SubtitleTrack.usesHEVC("  Stream #0:0: Video: mjpeg (attached pic)\n  Stream #0:1[0x2](und): Video: hevc"))
        #expect(!SubtitleTrack.usesHEVC("  Stream #0:0: Video: h264\n  Stream #0:1: Video: hevc"))
        #expect(!SubtitleTrack.usesHEVC("Stream mapping:\n  Stream #0:0: Video: hevc"))
        #expect(!SubtitleTrack.usesHEVC("        title : Video: hevc"))
    }

    @Test func fullDialogueBeforeSignsSongsAndForcedTracks() {
        for title in ["Signs & Songs", "Forced", "Songs and Signs", "简体强制"] {
            let signs = SubtitleTrack(id: 2, language: "chi", title: "简中 " + title, codec: "subrip",
                                      isDefault: true, forced: false)
            let forced = SubtitleTrack(id: 3, language: "chi", title: "简体", codec: "subrip",
                                       isDefault: false, forced: true)
            let full = SubtitleTrack(id: 4, language: "chi", title: "简中", codec: "ass",
                                     isDefault: false, forced: false)
            #expect(SubtitleTrack.preferred(in: [signs, forced, full]) == full)
            #expect(SubtitleTrack.preferred(in: [signs]) == signs)
        }
    }

    @Test func titlesLanguagesAndSupportedCodecs() throws {
        let tracks = SubtitleTrack.parse("""
          Stream #0:0: Video: h264
          Stream #0:1(kor): Audio: eac3, 48000 Hz, 5.1(side)
          Stream #0:2(chi): Subtitle: ass (ssa) (default)
              Metadata:
                title           : Chinese (Simplified)
          Stream #0:3(chi): Subtitle: subrip (srt)
              Metadata:
                title           : 简体中文
          Stream #0:4(chi): Subtitle: ass (ssa)
              Metadata:
                title           : 繁體中文
          Stream #0:5(chi): Subtitle: subrip (srt)
              Metadata:
                title           : Traditional Chinese
          Stream #0:6(chi): Subtitle: hdmv_pgs_subtitle (default)
          Stream #0:7[0x8](eng): Subtitle: mov_text (tx3g / 0x67337874) (default)
              Metadata:
                handler_name    : English
          Stream #0:8: Attachment: ttf
          Stream #0:9(chi): Subtitle: subrip (forced)
          Stream #0:10: Subtitle: dvd_subtitle
          Stream #0:58: Subtitle: webvtt
          Stream #0:256: Subtitle: subrip
        Stream mapping:
          Stream #0:1: Subtitle: subrip
        """)
        try #require(tracks.map(\.id) == [2,3,4,5,7,9,58])
        #expect(tracks.first?.isDefault == true)
        #expect(tracks.first?.language == "chi")
        #expect(tracks[4].title == "English")
        #expect(tracks[5].forced)
        #expect(SubtitleTrack.preferred(in: tracks)?.id == 3)
        #expect(SubtitleTrack.preferred(in: tracks.filter { $0.id != 3 })?.id == 2)
        #expect(SubtitleTrack.preferred(in: tracks.filter { $0.id > 3 })?.id == 5)
        #expect(SubtitleTrack.preferred(in: tracks.filter { [58,7].contains($0.id) })?.id == 7)
        #expect(SubtitleTrack.preferred(in: []) == nil)
    }

    @Test func probeSkipsUntrustedNetworkAndUnsupportedContainers() async throws {
        let tool = URL(fileURLWithPath: "/usr/bin/false")
        for path in ["http://192.0.2.1:1234/video.mkv", "https://127.0.0.1:9999/media.mkv",
                     "http://127.0.0.1:9999/media.mp4", "file:///tmp/no-subtitles.ogg"] {
            let url = try #require(URL(string: path))
            #expect(await SubtitleTrack.inspect(url, executable: tool).isEmpty)
        }
    }
}
