import AppKit
import Testing
@testable import CastCore
@testable import MiTVCast

@MainActor struct DesktopWindowSizingTests {
    @Test func landscapeCanvasExcludesControlsAndFitsVisibleContent() {
        let large = DesktopWindow.contentSizes(fitting: NSSize(width: 1920, height: 1080))
        #expect(large.initial == NSSize(width: 960, height: 540 + 65))
        #expect(large.minimum == NSSize(width: 680, height: 448))
        #expect(DesktopWindow.viewport(content: large.initial, scale: 2) == DesktopViewport(width: 1920, height: 1080))
        #expect(DesktopWindow.viewport(content: NSSize(width: 960, height: 65), scale: 2) == nil)

        let narrow = DesktopWindow.contentSizes(fitting: NSSize(width: 800, height: 1200))
        #expect(narrow.initial == NSSize(width: 800, height: 450 + 65))
        let short = DesktopWindow.contentSizes(fitting: NSSize(width: 1280, height: 450 + 65))
        #expect(short.initial == narrow.initial)

        let small = NSSize(width: 640, height: 400)
        let constrained = DesktopWindow.contentSizes(fitting: small)
        #expect(constrained.initial == small)
        #expect(constrained.minimum == small)
    }

    @Test func setupLayoutPreservesWindowMinimumAndUserResize() throws {
        let app = NSApplication.shared
        guard let screen = NSScreen.main else { return }
        let id = UUID().uuidString
        let link = PeerControl(file: FileManager.default.temporaryDirectory.appendingPathComponent(id), name: "Test")
        let device = PeerComputer(id: id, name: "Windows", platform: "Windows", address: "192.168.1.2",
                                  allowsControl: true, allowsUpdates: true, canControl: true, canUpdate: true)
        let desktop = DesktopWindow(device: device, link: link, onClose: {})
        defer { desktop.close() }
        let window = try #require(app.windows.first { $0.delegate === desktop })
        let content = try #require(window.contentView)
        let sizes = DesktopWindow.contentSizes(fitting: window.contentRect(forFrameRect: screen.visibleFrame).size)
        window.layoutIfNeeded()
        content.layoutSubtreeIfNeeded()
        _ = content.fittingSize // Force the size negotiation that used to make setup over 1500 pt tall.
        #expect(content.frame.size == sizes.initial)
        for size in [sizes.minimum, sizes.initial] {
            window.setContentSize(size)
            window.layoutIfNeeded()
            content.layoutSubtreeIfNeeded()
            #expect(!window.isVisible)
            #expect(content.frame.size == size)
            #expect(window.contentMinSize == sizes.minimum)
        }
    }
}
