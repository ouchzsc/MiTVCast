import AppKit
import SwiftUI
import CastCore

private extension DesktopQuality.Resolution {
    var title: String {
        if self == .automatic { return "自动（跟随窗口）" }
        guard let limit else { return "跟随 Windows 主屏" }
        return self == .uhd ? "4K (2160p)" : "\(limit.height)p"
    }
}

private extension DesktopQuality {
    var title: String { "\(resolution.title) · \(fps) FPS" }

    var detail: String {
        if self == .automatic { return "随窗口大小调整清晰度 · 目标 60 FPS" }
        let size = limit.map { "最高 \($0.width) × \($0.height) · 等比缩放" } ?? "主屏原始分辨率 · 奇数边长减 1 像素"
        let note = minimumHostVersion.map { "需要 Windows 版 \($0) 或更高版本" }
            ?? (self == .standard ? "720p 仅支持 30 FPS" : "H.264 · 仅画面 · 优先使用硬件编码")
        return size + "\n" + note
    }
}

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

    static func contentSizes(fitting available: NSSize) -> (initial: NSSize, minimum: NSSize) {
        let minimum = NSSize(width: min(680, available.width), height: min(448, available.height))
        // Only the initial canvas is 16:9. Leave resizing and full screen unconstrained.
        let footer: CGFloat = 58 + 1 // controls and divider
        let scale = min(1, available.width / 960, (available.height - footer) / 540)
        let initial = NSSize(width: max(minimum.width, floor(960 * scale)),
                             height: max(minimum.height, floor(540 * scale) + footer))
        return (initial, minimum)
    }

    func matches(_ target: PeerComputer) -> Bool {
        session.device.id == target.id && session.device.address == target.address && session.device.name == target.name
    }

    var isBusy: Bool { session.busy }

    func show() {
        window.deminiaturize(nil)
        window.makeKeyAndOrderFront(nil)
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
    private var live: Bool { session.phase == .live }

    var body: some View {
        VStack(spacing: 0) {
            ZStack {
                Color.black
                if let canvas = session.canvas {
                    VideoSurface(canvas: canvas)
                } else {
                    LinearGradient(colors: [Color.sea.opacity(0.07), Color.base], startPoint: .top, endPoint: .center)
                        .background(Color.base)
                    setup
                }
            }.frame(maxWidth: .infinity, maxHeight: .infinity)
            .background {
                GeometryReader { geometry in
                    let viewport = DesktopWindowSync.viewport(points: geometry.size, scale: displayScale)
                    Color.clear.onChange(of: viewport, initial: true) { _, value in session.measure(value) }
                }
            }
            Divider()
            controls.padding(.horizontal, 18).frame(height: 58).background(Color.card)
        }
        .tint(.sea)
    }

    private var setup: some View {
        VStack(spacing: 15) {
            Image(systemName: "desktopcomputer").font(.system(size: 42, weight: .light))
                .foregroundStyle(Color.sea).accessibilityHidden(true)
            VStack(spacing: 6) {
                Text(session.device.name).font(.system(size: 23, weight: .semibold)).lineLimit(1)
                Text((session.device.address ?? "离线") + "  ·  设备 " + session.device.id.prefix(8).uppercased())
                    .foregroundStyle(Color.soft).monospacedDigit()
            }
            switch session.phase {
            case .requesting, .starting:
                ProgressView().controlSize(.small)
                Text(session.phase == .requesting ? "正在确认 Windows 是否允许共享…" : "正在连接远程桌面…")
                    .font(.headline)
            case .live: EmptyView()
            default:
                if case let .failed(message) = session.phase {
                    Label(message, systemImage: "exclamationmark.circle").foregroundStyle(.orange)
                        .fixedSize(horizontal: false, vertical: true)
                }
                VStack(alignment: .leading, spacing: 8) {
                    Label("仅在受信任的家庭网络共享", systemImage: "lock.shield")
                        .font(.headline).foregroundStyle(Color.sea)
                    Text("请在 Windows 版 MiTVCast 的「电脑互控 → 远程桌面」中为当前专用网络开启共享。")
                    Text("连接后可查看和操作对方桌面。双方都能随时断开。")
                        .foregroundStyle(Color.soft)
                }
                .fixedSize(horizontal: false, vertical: true)
                .padding(16).background(Color.card, in: RoundedRectangle(cornerRadius: 12))
                Button { session.connect() } label: { Label("连接桌面", systemImage: "arrow.right.circle.fill") }
                    .buttonStyle(KeyButton(primary: true))
            }
        }.frame(maxWidth: 564).padding(20)
    }

    private var controls: some View {
        HStack(spacing: 14) {
            if live {
                Circle().fill(Color.sea).frame(width: 7, height: 7)
                if let fallback = session.legacyQuality {
                    Text("固定画质").foregroundStyle(Color.soft)
                        .help("本次使用" + fallback.title + "。两端升级到 1.9.5 或更高版本后可跟随窗口。")
                }
                Text(session.metrics.isEmpty ? "已连接" : session.metrics)
                    .monospacedDigit().lineLimit(1).minimumScaleFactor(0.85)
                    .layoutPriority(1).help((session.legacyQuality ?? session.quality).title + "\n" + session.metrics + "\n断开连接后可切换画质。")
                Spacer(minLength: 0)
                ViewThatFits(in: .horizontal) {
                    Text("点画面控制 · ⌘ 快捷键留在 Mac").fixedSize()
                    Text("点画面控制").fixedSize()
                    Color.clear.frame(width: 0, height: 0)
                }.foregroundStyle(Color.soft)
                Button { session.window?.toggleFullScreen(nil) } label: {
                    InlineIcon(symbol: "arrow.up.left.and.arrow.down.right", color: .white)
                }.buttonStyle(.plain).fixedSize().help("切换全屏")
            } else {
                Picker("画质", selection: Binding(get: { session.quality.resolution }, set: { resolution in
                    session.selectQuality(resolution.quality(fps: session.quality.fps))
                })) {
                    ForEach(DesktopQuality.Resolution.allCases, id: \.self) { item in Text(item.title).tag(item) }
                }
                .frame(width: 194).disabled(session.busy)
                .help("连接前选择画质。Mac 会记住这台电脑的选择。")
                if session.quality != .automatic {
                    Picker("帧率", selection: Binding(get: { session.quality.fps }, set: { rate in
                        session.selectQuality(session.quality.resolution.quality(fps: rate))
                    })) {
                        Text("30 FPS").tag(30)
                        Text("60 FPS").tag(60)
                    }
                    .pickerStyle(.segmented).labelsHidden().frame(width: 136)
                    .disabled(session.busy || session.quality == .standard)
                    .help("60 FPS 更流畅，实际帧率取决于 Windows 性能和网络。720p 仅支持 30 FPS。")
                }
                Text(session.quality.detail)
                    .font(.callout).foregroundStyle(Color.soft).monospacedDigit().lineLimit(2)
                Spacer(minLength: 0)
            }
            if session.busy {
                Button(live ? "断开连接" : "取消连接") { session.stop() }
                    .buttonStyle(KeyButton(compact: true)).fixedSize().layoutPriority(2)
            } else {
                Button("关闭") { session.window?.close() }.buttonStyle(KeyButton(compact: true)).fixedSize()
            }
        }
    }
}
