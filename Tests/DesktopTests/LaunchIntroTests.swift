import AVFAudio
import DeviceArtwork
import Testing
@testable import MiTVCast

@MainActor
struct LaunchIntroTests {
    @Test func skippingStopsSoundAndPreventsReplayEvenAfterReopening() {
        let intro = LaunchIntro()
        var starts = 0, stops = 0
        func play() -> (() -> Void)? {
            starts += 1
            return { stops += 1 }
        }
        #expect(intro.phase == .pending)
        intro.begin(foreground: true, reduceMotion: false, hasMedia: false, sound: play)
        guard case .playing = intro.phase else { Issue.record("未进入片头"); return }
        intro.begin(foreground: true, reduceMotion: false, hasMedia: false, sound: play)
        #expect(starts == 1 && stops == 0)
        intro.finish()
        intro.finish()
        intro.begin(foreground: true, reduceMotion: false, hasMedia: false, sound: play)
        #expect(starts == 1 && stops == 1)
        #expect(intro.phase == .finished)
    }

    @Test func automaticOrInterruptedLaunchBypassesBothSoundAndAnimation() {
        for (foreground, reduced, media, alreadySkipped) in [
            (false, false, false, false), (true, true, false, false),
            (true, false, true, false), (true, false, false, true)
        ] {
            let intro = LaunchIntro()
            if alreadySkipped { intro.finish() }
            var played = false
            intro.begin(foreground: foreground, reduceMotion: reduced, hasMedia: media) {
                played = true
                return nil
            }
            #expect(!played && intro.phase == .finished)
            intro.begin(foreground: true, reduceMotion: false, hasMedia: false) {
                played = true
                return nil
            }
            #expect(!played && intro.phase == .finished)
        }
    }

    @Test func missingPlayerDoesNotBlockTransition() {
        let intro = LaunchIntro()
        intro.begin(foreground: true, reduceMotion: false, hasMedia: false) { nil }
        guard case .playing = intro.phase else { Issue.record("音频不可用时仍应继续片头"); return }
        intro.finish()
        #expect(intro.phase == .finished)
    }

    @Test func startupSoundIsEmbeddedAndFitsTheTransitionWithoutPlaying() throws {
        let player = try AVAudioPlayer(data: DeviceArtwork.startupSound)
        #expect(abs(player.duration - LaunchIntro.duration) < 0.01)
        #expect(!player.isPlaying)
    }
}
