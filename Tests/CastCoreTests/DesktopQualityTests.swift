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
            (.qhd, 3, "1440p30", 30), (.uhd, 4, "2160p30", 30), (.native, 5, "native30", 30),
            (.qhd60, 6, "1440p60", 60), (.uhd60, 7, "2160p60", 60), (.native60, 8, "native60", 60),
            (.automatic, 9, "automatic", 60)
        ]
        #expect(DesktopQuality.allCases.count == expected.count)
        for (quality, mode, key, rate) in expected {
            #expect(quality.rawValue == mode)
            #expect(quality.preference == key)
            #expect(DesktopQuality(preference: key) == quality)
            #expect(quality.fps == rate)
            #expect(quality.requiresNewHost == (mode >= 3))
            #expect(quality.minimumHostVersion == (mode == 9 ? "1.9.5" : mode > 5 ? "1.9.4" : mode > 2 ? "1.9.3" : nil))
            #expect(quality.resolution.quality(fps: rate) == quality)
        }
        #expect(DesktopQuality(preference: nil) == .automatic)
        #expect(DesktopQuality(preference: "invalid") == .automatic)
    }

    @Test func rateSwitchKeepsResolutionAndDoesNotInvent720p60() {
        for resolution in DesktopQuality.Resolution.allCases {
            let regular = resolution.quality(fps: 30)
            let fast = resolution.quality(fps: 60)
            #expect(regular.resolution == resolution)
            #expect(fast.resolution == resolution)
            #expect(regular.fps == (resolution == .automatic ? 60 : 30))
            #expect(fast.fps == (resolution == .hd ? 30 : 60))
        }
        #expect(DesktopQuality.Resolution.hd.quality(fps: 60) == .standard)
        #expect(DesktopQuality(preference: "native60") == .native60)
        #expect(DesktopQuality(preference: "720p60") == .automatic)
    }

    @Test func automaticUsesSignedVersionAndFittedWindowOnLegacyHosts() throws {
        let normal = try #require(DesktopViewport(width: 1920, height: 1080))
        let wide = try #require(DesktopViewport(width: 3840, height: 1080))
        let large = try #require(DesktopViewport(width: 2560, height: 1440))
        let full = try #require(DesktopViewport(width: 3840, height: 2160))
        let auto = DesktopQuality.automatic
        for version in ["1.9.5", "1.9.10", "1.10.0", "2.0.0"] {
            #expect(auto.resolved(hostVersion: version, viewport: normal) == .automatic)
        }
        #expect(auto.resolved(hostVersion: "1.9.4", viewport: wide) == .smooth)
        #expect(auto.resolved(hostVersion: "1.9.4", viewport: large) == .qhd60)
        #expect(auto.resolved(hostVersion: "1.9.4", viewport: full) == .uhd60)
        #expect(auto.resolved(hostVersion: "1.9.3", viewport: large) == .qhd)
        #expect(auto.resolved(hostVersion: "1.9.3", viewport: full) == .uhd)
        for version in [nil, "1.9.2", "broken", "1.9.5beta"] {
            #expect(auto.resolved(hostVersion: version, viewport: full) == .smooth)
            #expect(DesktopQuality.native60.resolved(hostVersion: version, viewport: normal) == .native60)
        }
    }

    @Test func fixedModesAcceptSmallerScreensButNotAnOversizedReply() throws {
        let modes: [(DesktopQuality, Int, Int)] = [
            (.standard, 1280, 720), (.sharp, 1920, 1080), (.smooth, 1920, 1080),
            (.qhd, 2560, 1440), (.uhd, 3840, 2160),
            (.qhd60, 2560, 1440), (.uhd60, 3840, 2160)
        ]
        for (mode, w, h) in modes {
            #expect(try mode.negotiatedSize(header(w, h)) == CGSize(width: w, height: h))
            #expect(try mode.negotiatedSize(header(900, 600)) == CGSize(width: 900, height: 600))
            #expect(throws: PeerFailure.self) { try mode.negotiatedSize(header(w + 2, h)) }
            #expect(throws: PeerFailure.self) { try mode.negotiatedSize(header(w, h + 2)) }
        }
    }

    @Test(arguments: [DesktopQuality.native, .native60])
    func nativeModeAcceptsPortraitUltrawideAnd4K(quality: DesktopQuality) throws {
        for (w, h) in [(3840, 2160), (2160, 3840), (3440, 1440), (4096, 2160), (2160, 4096), (1366, 768)] {
            let reply = (Data([255]) + header(w, h)).dropFirst()
            #expect(try quality.negotiatedSize(reply) == CGSize(width: w, height: h))
        }
        for (w, h) in [(4098, 1200), (1200, 4098), (4096, 2162), (3000, 3000)] {
            #expect(throws: PeerFailure.self) { try quality.negotiatedSize(header(w, h)) }
        }
    }

    @Test func malformedSizesAndRefusalsNeverStartTheCanvas() {
        for quality in DesktopQuality.allCases {
            for bytes in [Data(), Data([0, 2, 0]), Data([0, 2, 0, 2, 0]), header(0, 0), header(0, 720),
                          header(1279, 720), header(1280, 719), header(65535, 65535)] {
                #expect(throws: PeerFailure.self) { try quality.negotiatedSize(bytes) }
            }
        }
    }

    @Test(arguments: [DesktopQuality.native, .native60])
    func nativeLimitOffersAFixedMode(quality: DesktopQuality) {
        do {
            _ = try quality.negotiatedSize(header(0, 0))
            Issue.record("An unsupported native size should never be displayed.")
        } catch {
            #expect(error.localizedDescription.contains("4K"))
        }
    }
}
