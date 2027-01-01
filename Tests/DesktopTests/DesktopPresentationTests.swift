import AVFoundation
import Foundation
import Testing
@testable import CastCore
@testable import MiTVCast

struct DesktopPresentationTests {
    private static let ffmpeg = ProcessInfo.processInfo.environment["MITVCAST_FFMPEG"].map(URL.init(fileURLWithPath:))
        ?? AACStream.executable

    @MainActor @Test func preferenceFollowsDeviceNotAddress() throws {
        let suite = UUID().uuidString
        let settings = try #require(UserDefaults(suiteName: suite))
        defer { settings.removePersistentDomain(forName: suite) }
        let link = PeerControl(file: FileManager.default.temporaryDirectory.appendingPathComponent(suite), name: "Test")
        func session(_ id: String, _ address: String) -> DesktopSession {
            let device = PeerComputer(id: id, name: "Windows", platform: "Windows", address: address,
                                      allowsControl: true, allowsUpdates: true, canControl: true, canUpdate: true)
            return DesktopSession(device: device, link: link, defaults: settings)
        }
        let first = session("one", "192.168.1.10")
        #expect(first.quality == .automatic)
        for quality in DesktopQuality.allCases {
            first.selectQuality(quality)
            #expect(session("one", "192.168.1.11").quality == quality)
            #expect(session("two", "192.168.1.10").quality == .automatic)
        }
    }

    @Test func qualityMenuIncludesAllProfilesAndUnambiguousLabels() {
        let menu = DesktopQuality.menuChoices
        #expect(menu.first == .automatic)
        #expect(menu.map(\.rawValue).sorted() == DesktopQuality.allCases.map(\.rawValue).sorted())
        #expect(Set(menu.map(\.menuTitle)).count == menu.count)
    }

    @MainActor @Test func openSetupAdoptsQualityFromDevicePageWithoutAuthorizingConnection() throws {
        let suite = UUID().uuidString
        let settings = try #require(UserDefaults(suiteName: suite))
        defer { settings.removePersistentDomain(forName: suite) }
        let link = PeerControl(file: FileManager.default.temporaryDirectory.appendingPathComponent(suite), name: "Test")
        let device = PeerComputer(id: suite, name: "Windows", platform: "Windows", address: nil,
                                  allowsControl: true, allowsUpdates: false, canControl: false, canUpdate: false)
        let session = DesktopSession(device: device, link: link, defaults: settings)
        settings.set(DesktopQuality.uhd60.preference, forKey: DesktopSession.qualityKey(for: suite))
        session.connect()
        #expect(session.quality == .uhd60)
        #expect(!session.busy)
        #expect(session.canvas == nil)
        guard case .failed = session.phase else {
            Issue.record("Cannot connect without a current control grant")
            return
        }
        session.selectQuality(.automatic)
        #expect(session.phase == .idle)
        #expect(settings.string(forKey: DesktopSession.qualityKey(for: suite)) == DesktopQuality.automatic.preference)
    }

    @MainActor @Test func pointerCoordinatesUseTheRealStreamSize() throws {
        let bounds = CGRect(x: 0, y: 0, width: 960, height: 540)
        for (w, h) in [(2560, 1440), (3840, 2160), (3440, 1440), (2160, 3840)] {
            let size = CGSize(width: w, height: h)
            let center = try #require(DesktopCanvas.position(CGPoint(x: 480, y: 270), in: bounds, video: size, dragging: false))
            #expect(Int(center.0) == w / 2 && Int(center.1) == h / 2)
            let edge = try #require(DesktopCanvas.position(CGPoint(x: 961, y: -1), in: bounds, video: size, dragging: true))
            #expect(Int(edge.0) == w - 1 && Int(edge.1) == h - 1)
            if w * 9 != h * 16 {
                #expect(DesktopCanvas.position(.zero, in: bounds, video: size, dragging: false) == nil)
            }
        }
    }

    @Test func viewportUsesPhysicalCanvasPixels() {
        let points = CGSize(width: 960, height: 540.5)
        #expect(DesktopWindowSync.viewport(points: points, scale: 2) == DesktopViewport(width: 1920, height: 1080))
        #expect(DesktopWindowSync.viewport(points: points, scale: 1) == DesktopViewport(width: 960, height: 540))
        #expect(DesktopWindowSync.viewport(points: .zero, scale: 2) == nil)
        #expect(DesktopWindowSync.viewport(points: points, scale: .infinity) == nil)
        let wall = CGSize(width: 5000, height: 3000)
        #expect(DesktopWindowSync.viewport(points: wall, scale: 2) == DesktopViewport(width: 8192, height: 6000))
    }

    @Test func resizeWaitsForAckAndCoalescesChangesUntilDisconnect() throws {
        let a = try #require(DesktopViewport(width: 1920, height: 1080))
        let b = try #require(DesktopViewport(width: 2560, height: 1440))
        let c = try #require(DesktopViewport(width: 3024, height: 1800))
        var sync = DesktopWindowSync()
        sync.measure(a)
        #expect(sync.request() == nil)
        sync.start(a)
        #expect(sync.request() == nil)
        sync.measure(b)
        #expect(sync.request() == b)
        sync.measure(a)
        sync.measure(c)
        #expect(sync.request() == nil)
        sync.acknowledge()
        #expect(sync.request() == c)
        sync.acknowledge()
        #expect(sync.request() == nil)
        sync.measure(b)
        #expect(sync.needsResize)
        sync.start(nil)
        #expect(sync.request() == nil)
        sync.acknowledge()
        #expect(sync.request() == nil)
    }

    @MainActor @Test func normalizedPointerKeepsEdgesAcrossChangesAndExcludesBars() throws {
        let bounds = CGRect(x: 0, y: 0, width: 960, height: 540)
        let media = DesktopMedia()
        defer { media.stop() }
        let canvas = DesktopCanvas(client: DesktopClient(), media: media, size: bounds.size, normalized: true)
        for (w, h) in [(1920, 1080), (3024, 1700), (2160, 3840), (3440, 1440)] {
            canvas.beginResize()
            #expect(canvas.resizing && !canvas.hasHeldInputs)
            canvas.finishResize(CGSize(width: w, height: h))
            #expect(!canvas.resizing)
            let video = canvas.videoSize
            let center = try #require(DesktopCanvas.position(CGPoint(x: 480, y: 270), in: bounds, video: video,
                                                            dragging: false, normalized: true))
            #expect(center.0 == 16384 && center.1 == 16384)
            let edge = try #require(DesktopCanvas.position(CGPoint(x: -10, y: -10), in: bounds, video: video,
                                                          dragging: true, normalized: true))
            #expect(edge.0 == 0 && edge.1 == 32767)
            if w * 9 != h * 16 {
                #expect(DesktopCanvas.position(.zero, in: bounds, video: video, dragging: false, normalized: true) == nil)
            }
        }
    }

    // Generate a single IDR locally. No desktop capture or network connection.
    @Test(.enabled(if: DesktopPresentationTests.ffmpeg != nil),
          arguments: [(1920, 1080, 60), (2560, 1440, 30), (3840, 2160, 30), (1366, 768, 30),
                      (2560, 1440, 60), (3840, 2160, 60), (3440, 1440, 60), (2160, 3840, 60)])
    func h264MatchesTheNegotiatedSize(width: Int, height: Int, fps: Int) throws {
        let job = Process()
        let output = Pipe()
        let tool = try #require(Self.ffmpeg)
        job.executableURL = tool
        job.arguments = ["-nostdin", "-v", "error", "-f", "lavfi", "-i", "color=s=\(width)x\(height):r=\(fps)",
                         "-frames:v", "1", "-c:v", "libx264", "-preset", "ultrafast", "-threads", "1",
                         "-x264-params", "aud=1:repeat-headers=1:annexb=1", "-f", "h264", "pipe:1"]
        job.standardOutput = output
        try job.run()
        let data = output.fileHandleForReading.readDataToEndOfFile()
        job.waitUntilExit()
        try #require(job.terminationStatus == 0)
        let frame = try #require(DesktopFrame(data))
        var format: CMVideoFormatDescription?
        let size = CGSize(width: width, height: height)
        let wrong = CGSize(width: width - 2, height: height)
        #expect(try frame.makeSample(format: &format, size: wrong) == nil)
        #expect(try frame.makeSample(format: &format, size: size) != nil)
    }
}
