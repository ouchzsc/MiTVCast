import Foundation
import Testing
@testable import CastCore

@Suite struct DesktopViewportTests {
    private let hd = Data([5, 0, 2, 208]) // 1280 × 720
    private let fullHD = Data([7, 128, 4, 56]) // 1920 × 1080

    @Test func requestBoundsAreEvenAndIndependentOfVideoLimits() throws {
        for value in [Int.min, -2, 0, 1, 3, 8191, 8193, 8194, Int.max] {
            #expect(DesktopViewport(width: value, height: 720) == nil)
            #expect(DesktopViewport(width: 1280, height: value) == nil)
        }
        let viewport = try #require(DesktopViewport(width: 8192, height: 2))
        #expect(viewport.width == 8192)
        #expect(viewport.height == 2)
        #expect(DesktopViewport(width: 2, height: 8192) != nil)
        #expect(throws: PeerFailure.self) { try DesktopWire(quality: .automatic, viewport: nil) }
        #expect(throws: PeerFailure.self) { try DesktopWire(quality: .smooth, viewport: viewport) }
    }

    @Test func manualSessionOnlyAcceptsTheInitialSizeAndVideoOrHeartbeats() throws {
        var wire = try DesktopWire(quality: .smooth, viewport: nil)
        let viewport = try #require(DesktopViewport(width: 1920, height: 1080))
        #expect(throws: PeerFailure.self) { try wire.acceptSize(Data([10, 0, 5, 160])) }
        let initial = try wire.acceptSize(fullHD)
        #expect(initial == CGSize(width: 1920, height: 1080))
        #expect(throws: PeerFailure.self) { try wire.requestResize(viewport) }
        #expect(throws: PeerFailure.self) { try wire.acceptSize(hd) }
        #expect(try wire.packetHeader(0) == .heartbeat)
        #expect(try wire.packetHeader(5) == .frame(5))
        #expect(try wire.packetHeader(8_388_608) == .frame(8_388_608))
        for length: UInt32 in [1, 4, 8_388_609, .max - 1, .max] {
            #expect(throws: PeerFailure.self) { try wire.packetHeader(length) }
        }
    }

    @Test func everyResizeGetsOneReplyIncludingUnchangedSizes() throws {
        let large = try #require(DesktopViewport(width: 2560, height: 1440))
        let small = try #require(DesktopViewport(width: 1280, height: 720))
        var wire = try DesktopWire(quality: .automatic, viewport: large)
        #expect(throws: PeerFailure.self) { try wire.requestResize(small) }
        #expect(throws: PeerFailure.self) { try wire.packetHeader(.max) }
        let initial = try wire.acceptSize(fullHD)
        #expect(throws: PeerFailure.self) { try wire.packetHeader(.max) }
        let request = try wire.requestResize(small)
        #expect(request == Data([5]) + hd)
        #expect(throws: PeerFailure.self) { try wire.requestResize(large) }
        #expect(try wire.packetHeader(512) == .frame(512))
        #expect(try wire.packetHeader(0) == .heartbeat)
        #expect(wire.size == initial)
        #expect(try wire.packetHeader(.max) == .resized)
        #expect(throws: PeerFailure.self) { try wire.acceptSize(fullHD) }
        let smaller = try wire.acceptSize(hd)
        #expect(smaller == CGSize(width: 1280, height: 720))
        #expect(throws: PeerFailure.self) { try wire.packetHeader(.max) }
        _ = try wire.requestResize(large)
        #expect(try wire.packetHeader(.max) == .resized)
        let unchanged = try wire.acceptSize(hd)
        #expect(unchanged == smaller)
        #expect(throws: PeerFailure.self) { try wire.acceptSize(hd) }
        _ = try wire.requestResize(small)
    }

    @Test func validationChecksBothViewportAxesAndDecoderLimits() throws {
        let viewport = try #require(DesktopViewport(width: 1280, height: 720))
        var wire = try DesktopWire(quality: .automatic, viewport: viewport)
        for invalid in [Data(), hd.dropLast(), hd + Data([0]), Data([0, 0, 0, 0]),
                        Data([5, 2, 2, 208]), Data([5, 0, 2, 210]), Data([5, 0, 2, 207])] {
            #expect(throws: PeerFailure.self) { try wire.acceptSize(invalid) }
        }
        _ = try wire.acceptSize(hd)
        let retina = try #require(DesktopViewport(width: 8192, height: 8192))
        let request = try wire.requestResize(retina)
        #expect(request == Data([5, 32, 0, 32, 0]))
        #expect(throws: PeerFailure.self) { try wire.acceptSize(Data([16, 2, 4, 0])) }
        #expect(throws: PeerFailure.self) { try wire.acceptSize(Data([16, 0, 16, 0])) }
        let valid = try wire.acceptSize(Data([15, 0, 8, 112]))
        #expect(valid == CGSize(width: 3840, height: 2160))
    }
}
