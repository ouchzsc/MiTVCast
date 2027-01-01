import Foundation
import Testing
@testable import CastCore

struct DesktopQualityTests {
    private func header(_ width: Int, _ height: Int) -> Data {
        Data([UInt8(width >> 8), UInt8(truncatingIfNeeded: width),
              UInt8(height >> 8), UInt8(truncatingIfNeeded: height)])
    }

    @Test func stableWireValuesAndSavedChoices() {
        let expected: [(DesktopQuality, UInt8, String, Int)] = [
            (.standard, 0, "720p30", 30), (.sharp, 1, "1080p30", 30), (.smooth, 2, "1080p60", 60),
            (.qhd, 3, "1440p30", 30), (.uhd, 4, "2160p30", 30), (.native, 5, "native30", 30)
        ]
        #expect(DesktopQuality.allCases.count == expected.count)
        for (quality, mode, key, rate) in expected {
            #expect(quality.rawValue == mode)
            #expect(quality.preference == key)
            #expect(DesktopQuality(preference: key) == quality)
            #expect(quality.fps == rate)
            #expect(quality.requiresNewHost == (mode >= 3))
        }
        #expect(DesktopQuality(preference: nil) == .smooth)
        #expect(DesktopQuality(preference: "invalid") == .smooth)
    }

    @Test func fixedModesAcceptSmallerScreensButNotAnOversizedReply() throws {
        let modes: [(DesktopQuality, Int, Int)] = [
            (.standard, 1280, 720), (.sharp, 1920, 1080), (.smooth, 1920, 1080),
            (.qhd, 2560, 1440), (.uhd, 3840, 2160)
        ]
        for (mode, w, h) in modes {
            #expect(try mode.negotiatedSize(header(w, h)) == CGSize(width: w, height: h))
            #expect(try mode.negotiatedSize(header(900, 600)) == CGSize(width: 900, height: 600))
            #expect(throws: PeerFailure.self) { try mode.negotiatedSize(header(w + 2, h)) }
            #expect(throws: PeerFailure.self) { try mode.negotiatedSize(header(w, h + 2)) }
        }
    }

    @Test func nativeModeAcceptsPortraitUltrawideAnd4K() throws {
        for (w, h) in [(3840, 2160), (2160, 3840), (3440, 1440), (4096, 2160), (2160, 4096), (1366, 768)] {
            let reply = (Data([255]) + header(w, h)).dropFirst()
            #expect(try DesktopQuality.native.negotiatedSize(reply) == CGSize(width: w, height: h))
        }
        for (w, h) in [(4098, 1200), (1200, 4098), (4096, 2162), (3000, 3000)] {
            #expect(throws: PeerFailure.self) { try DesktopQuality.native.negotiatedSize(header(w, h)) }
        }
    }

    @Test func malformedSizesAndRefusalsNeverStartTheCanvas() {
        for quality in DesktopQuality.allCases {
            for bytes in [Data(), Data([0, 2, 0]), Data([0, 2, 0, 2, 0]), header(0, 0), header(0, 720),
                          header(1279, 720), header(1280, 719), header(65535, 65535)] {
                #expect(throws: PeerFailure.self) { try quality.negotiatedSize(bytes) }
            }
        }
        do {
            _ = try DesktopQuality.native.negotiatedSize(header(0, 0))
            Issue.record("An unsupported native size should never be displayed.")
        } catch {
            #expect(error.localizedDescription.contains("4K"))
        }
    }
}
