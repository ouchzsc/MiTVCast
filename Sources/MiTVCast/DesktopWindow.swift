import AppKit
import SwiftUI
import CastCore

@MainActor final class DesktopWindow: NSObject, NSWindowDelegate {
    private let session: DesktopSession
    private let window: NSWindow
    private let onClose: () -> Void

    init(device: PeerComputer, link: PeerControl, onClose: @escaping () -> Void) {
        session = DesktopSession(device: device, link: link)
        self.onClose = onClose
        let style: NSWindow.StyleMask = [.titled, .closable, .resizable, .miniaturizable]
        let screen = NSScreen.main
        let available = screen.map { NSWindow.contentRect(forFrameRect: $0.visibleFrame, styleMask: style).size }
        let sizes = Self.contentSizes(fitting: available ?? NSSize(width: CGFloat.infinity, height: CGFloat.infinity))
        window = NSWindow(contentRect: NSRect(origin: .zero, size: sizes.initial), styleMask: style,
                          backing: .buffered, defer: false, screen: screen)
        super.init()
        session.window = window
        window.delegate = self
        window.isReleasedWhenClosed = false
        window.title = "远程桌面 · " + device.name
        window.collectionBehavior = [.fullScreenPrimary]
        window.appearance = NSAppearance(named: .darkAqua)
        window.backgroundColor = .black
        // A hosting view used as the window's content view replaces AppKit's minimum
        // with the height of the setup text measured at its narrowest possible width.
        let container = NSView(frame: window.contentLayoutRect)
        let host = NSHostingView(rootView: DesktopView(session: session).preferredColorScheme(.dark))
        host.sizingOptions = []
        host.frame = container.bounds
        host.autoresizingMask = [.width, .height]
        container.addSubview(host)
        window.contentView = container
        window.contentMinSize = sizes.minimum
        window.center()
    }

    fileprivate static let footerHeight: CGFloat = 65

    static func contentSizes(fitting available: NSSize) -> (initial: NSSize, minimum: NSSize) {
        let minimum = NSSize(width: min(680, available.width), height: min(448, available.height))
        // Only the initial canvas is 16:9. Leave resizing and full screen unconstrained.
        let footer = footerHeight
        let scale = min(1, available.width / 960, (available.height - footer) / 540)
        let initial = NSSize(width: max(minimum.width, floor(960 * scale)),
                             height: max(minimum.height, floor(540 * scale) + footer))
        return (initial, minimum)
    }

    func matches(_ target: PeerComputer) -> Bool {
        session.device.id == target.id && session.device.address == target.address && session.device.name == target.name
    }

    var isBusy: Bool { session.busy }

    func show(connect: Bool = false) {
        window.deminiaturize(nil)
        window.makeKeyAndOrderFront(nil)
        // A click on the main page can arrive before the hosting view's
        // first layout. Measure this window (never the smaller setup page).
        if connect, !session.busy {
            session.measure(Self.viewport(content: window.contentLayoutRect.size, scale: window.backingScaleFactor))
            session.connect()
        }
    }

    static func viewport(content: CGSize, scale: CGFloat) -> DesktopViewport? {
        DesktopWindowSync.viewport(points: CGSize(width: content.width, height: content.height - footerHeight),
                                   scale: scale)
    }

    func close() { window.close() }
    func windowWillClose(_ notification: Notification) {
        session.stop()
        onClose()
    }
}

private struct VideoSurface: NSViewRepresentable {
    let canvas: DesktopCanvas
    func makeNSView(context: Context) -> DesktopCanvas { canvas }
    func updateNSView(_ nsView: DesktopCanvas, context: Context) {}
}

private struct DesktopView: View {
    let session: DesktopSession
    @Environment(\.displayScale) private var displayScale
    @State private var fullScreen = false

    var body: some View {
        GeometryReader { area in
            let viewport = DesktopWindow.viewport(content: area.size, scale: displayScale)
            Group {
                if let canvas = session.canvas {
                    VStack(spacing: 0) {
                        VideoSurface(canvas: canvas)
                            .frame(maxWidth: .infinity, maxHeight: .infinity)
                            .background(Color.black)
                        controls
                            .padding(.horizontal, 18)
                            .frame(height: DesktopWindow.footerHeight)
                            .background(Color.base)
                    }
                } else {
                    RemoteConnectPage(session: session)
                }
            }
            .onChange(of: viewport, initial: true) { _, value in session.measure(value) }
        }
        .onReceive(NotificationCenter.default.publisher(for: NSWindow.didEnterFullScreenNotification,
                                                          object: session.window)) { _ in fullScreen = true }
        .onReceive(NotificationCenter.default.publisher(for: NSWindow.didExitFullScreenNotification,
                                                          object: session.window)) { _ in fullScreen = false }
        .tint(Color.sea)
    }

    private var controls: some View {
        HStack(spacing: 11) {
            Circle().fill(Color(red: 70/255, green: 203/255, blue: 139/255))
                .frame(width: 7, height: 7).accessibilityHidden(true)
            Text(verbatim: session.device.name)
                .truncationMode(.middle)
                .fixedSize(horizontal: false, vertical: true)
                .help(Text(verbatim: session.device.name))
            Text("·")
            Text(session.picture.isEmpty ? "已连接" : session.picture)
                .monospacedDigit().layoutPriority(2)
                .help((session.legacyQuality ?? session.quality).menuTitle + "\n" + session.metrics + "\n断开连接后可切换画质。")
            if let fallback = session.legacyQuality {
                Text("固定画质").foregroundStyle(Color.soft)
                    .help("本次使用" + fallback.menuTitle + "。两端升级到 1.9.5 或更高版本后可跟随窗口。")
            }
            Spacer(minLength: 0)
            ViewThatFits(in: .horizontal) {
                Text("点画面控制，⌘ 快捷键留在 Mac").fixedSize()
                Text("点画面控制").fixedSize()
                Color.clear.frame(width: 0, height: 0)
            }
            .foregroundStyle(Color.soft).layoutPriority(-1)
            Button { session.window?.toggleFullScreen(nil) } label: {
                InlineIcon(symbol: fullScreen ? "arrow.down.right.and.arrow.up.left" : "arrow.up.left.and.arrow.down.right",
                           color: .white)
            }
            .buttonStyle(.plain).fixedSize()
            .accessibilityLabel(fullScreen ? "退出全屏" : "全屏").help(fullScreen ? "退出全屏" : "全屏")
            Button("断开连接") { session.window?.close() }
                .buttonStyle(KeyButton(compact: true)).fixedSize().layoutPriority(2)
        }
        .font(.system(size: 13))
        .foregroundStyle(.white)
        .lineLimit(1)
    }
}
