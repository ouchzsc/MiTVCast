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
        window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 956, height: 606),
                          styleMask: [.titled, .closable, .resizable, .miniaturizable],
                          backing: .buffered, defer: false)
        super.init()
        session.window = window
        window.delegate = self
        window.isReleasedWhenClosed = false
        window.title = "远程桌面 · " + device.name
        window.collectionBehavior = [.fullScreenPrimary]
        window.appearance = NSAppearance(named: .darkAqua)
        window.backgroundColor = .black
        window.contentView = NSHostingView(rootView: DesktopView(session: session).preferredColorScheme(.dark))
        window.contentMinSize = NSSize(width: 680, height: 448)
        window.setContentSize(NSSize(width: 956, height: 606))
        window.center()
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
                    Text("请在 Windows 版 MiTVCast 1.9.0 或更高版本的「电脑互控 → 远程桌面」中为当前专用网络开启共享。")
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
                Text(session.metrics.isEmpty ? "已连接" : session.metrics)
                    .monospacedDigit().lineLimit(1).minimumScaleFactor(0.85)
                    .layoutPriority(1).help(session.metrics)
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
                Picker("画质", selection: Binding(get: { session.quality }, set: session.selectQuality)) {
                    ForEach(DesktopQuality.allCases, id: \.self) { item in Text(item.title).tag(item) }
                }.frame(width: 193).disabled(session.busy)
                Text("H.264 · 仅画面\n优先使用显卡编码，不可用时自动切换至软件编码")
                    .font(.callout).foregroundStyle(Color.soft).lineLimit(2)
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
