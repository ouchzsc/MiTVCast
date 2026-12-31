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
    @Bindable var session: DesktopSession
    @State private var confirmForget = false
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
        .alert("忘记这台电脑的桌面授权？", isPresented: $confirmForget) {
            Button("忘记授权", role: .destructive) { session.forget() }
            Button("取消", role: .cancel) {}
        } message: {
            Text("将删除这台 Mac 保存的桌面证书，下次连接需重新配对。要撤销 Windows 上的授权，请在对方「远程桌面 → 已配对设备」里移除这台 Mac。")
        }
    }

    private var setup: some View {
        VStack(spacing: 15) {
            Image(systemName: "desktopcomputer").font(.system(size: 42, weight: .light))
                .foregroundStyle(Color.sea).accessibilityHidden(true)
            VStack(spacing: 6) {
                Text(session.device.name).font(.system(size: 23, weight: .semibold)).lineLimit(1)
                Text("Windows  ·  " + (session.device.address ?? "离线") + "  ·  " + session.device.id.prefix(8).uppercased())
                    .foregroundStyle(Color.soft).monospacedDigit()
            }
            switch session.phase {
            case .pairing(let pin):
                Text("请在这台 Windows 的「远程桌面 → 输入配对 PIN」中确认").font(.headline)
                Text(pin).font(.system(size: 40, weight: .medium, design: .monospaced)).tracking(9)
                    .padding(.leading, 9).padding(.horizontal, 25).padding(.vertical, 8)
                    .foregroundStyle(Color.sea).background(Color.sea.opacity(0.09), in: RoundedRectangle(cornerRadius: 14))
                Text("仅首次配对需要。授权后，这台 Mac 可以查看和操作整个 Windows 桌面。")
                    .foregroundStyle(Color.soft)
            case .checking, .starting:
                ProgressView().controlSize(.small)
                Text(session.phase == .checking ? "正在连接 Windows 桌面服务…" : "正在启动桌面串流…")
            case .live: EmptyView()
            default:
                if case let .failed(message) = session.phase {
                    Label(message, systemImage: "exclamationmark.circle").foregroundStyle(.orange)
                        .fixedSize(horizontal: false, vertical: true)
                }
                if !session.hasTrust {
                    VStack(alignment: .leading, spacing: 8) {
                        Text("首次使用").font(.headline)
                        Text("在 Windows 版 MiTVCast 1.8.2 的「电脑互控 → 远程桌面」中安装并设置 Sunshine。")
                        Text("点击下方「连接桌面」，把这台 Mac 显示的四位 PIN 输入 Windows。")
                            .foregroundStyle(Color.soft)
                    }.padding(16).background(Color.card, in: RoundedRectangle(cornerRadius: 12))
                } else {
                    Label("已保存本机桌面授权", systemImage: "lock.shield").foregroundStyle(Color.sea)
                }
                Button { session.connect() } label: { Label("连接桌面", systemImage: "arrow.right.circle.fill") }
                    .buttonStyle(KeyButton(primary: true))
            }
        }.frame(maxWidth: 564).padding(20)
    }

    private var controls: some View {
        HStack(spacing: 14) {
            if live {
                Circle().fill(Color.sea).frame(width: 7, height: 7)
                Text(session.metrics.isEmpty ? "已连接" : session.metrics).monospacedDigit()
                Spacer()
                ViewThatFits {
                    Text("点画面控制 · ⌘ 快捷键留在 Mac").foregroundStyle(Color.soft)
                    EmptyView()
                }
                Button { session.toggleMute() } label: {
                    InlineIcon(symbol: session.muted ? "speaker.slash.fill" : "speaker.wave.2.fill", color: .white)
                }.buttonStyle(.plain).help(session.muted ? "打开声音" : "静音")
                Button { session.window?.toggleFullScreen(nil) } label: {
                    InlineIcon(symbol: "arrow.up.left.and.arrow.down.right", color: .white)
                }.buttonStyle(.plain).help("切换全屏")
            } else {
                Picker("画质", selection: $session.quality) {
                    ForEach(DesktopQuality.allCases, id: \.self) { item in Text(item.rawValue).tag(item) }
                }.frame(width: 193).disabled(session.busy)
                Text("H.264 · 立体声").foregroundStyle(Color.soft)
                Spacer()
                if session.hasTrust && !session.busy {
                    Button("忘记授权…") { confirmForget = true }.buttonStyle(.plain).foregroundStyle(Color.soft)
                }
            }
            if session.busy {
                Button(live ? "断开连接" : "取消连接") { session.stop() }
                    .buttonStyle(KeyButton(compact: true))
            } else {
                Button("关闭") { session.window?.close() }.buttonStyle(KeyButton(compact: true))
            }
        }
    }
}
