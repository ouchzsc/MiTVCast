import SwiftUI
import CastCore

extension DesktopQuality {
    // Keep every wire profile available, with automatic first and higher
    // frame rates first within each resolution. Never reorder raw values.
    static let menuChoices: [DesktopQuality] = [
        .automatic, .native60, .native, .uhd60, .uhd,
        .qhd60, .qhd, .smooth, .sharp, .standard
    ]

    fileprivate var resolutionTitle: String {
        switch resolution {
        case .automatic: return "自动（跟随窗口）"
        case .native: return "跟随 Windows 主屏"
        case .uhd: return "4K"
        case .qhd: return "1440p"
        case .fullHD: return "1080p"
        case .hd: return "720p"
        }
    }

    var menuTitle: String { "\(resolutionTitle)　·　\(fps) 帧/秒" }

    fileprivate var hint: String {
        if self == .automatic { return "根据窗口的实际像素调整清晰度。旧版 Windows 会自动选择固定画质。" }
        let size = limit.map { "最高 \($0.width) × \($0.height)，等比缩放。" } ?? "使用 Windows 主屏的原始分辨率。"
        return size + (minimumHostVersion.map { "需要 Windows 版 \($0) 或以上。" } ?? "")
    }
}

/// The main route and the reconnect screen share one setup and one preference.
/// Only the separate desktop window owns the connection and keyboard focus.
struct RemoteConnectPage: View {
    private let device: PeerComputer
    private let model: ComputerControl?
    private let session: DesktopSession?
    private let connect: () -> Void
    @AppStorage private var preference: String
    @State private var picking = false

    init(model: ComputerControl, device: PeerComputer, connect: @escaping () -> Void) {
        self.init(device: device, model: model, session: nil, connect: connect)
    }

    init(session: DesktopSession) {
        self.init(device: session.device, model: nil, session: session, connect: session.connect)
    }

    private init(device: PeerComputer, model: ComputerControl?, session: DesktopSession?, connect: @escaping () -> Void) {
        self.device = device
        self.model = model
        self.session = session
        self.connect = connect
        _preference = AppStorage(wrappedValue: DesktopQuality.automatic.preference, DesktopSession.qualityKey(for: device.id))
    }

    private var selected: DesktopQuality { DesktopQuality(preference: preference) }
    private var phase: DesktopSession.Phase { session?.phase ?? .idle }

    private var unavailable: String? {
        guard let model else { return nil } // The session independently validates every invitation.
        if !model.link.enabled { return "请先在本机设置中开启局域网互联。" }
        if device.address == nil { return "这台电脑已离线，请重新搜索。" }
        if !device.canControl { return "请先在 Windows 上允许这台 Mac 控制播放。" }
        if model.updating || model.link.waiting(device.id) { return "正在处理其他请求，请稍后重试。" }
        return nil
    }

    var body: some View {
        GeometryReader { area in
            let compact = area.size.height < 430
            ScrollView {
                VStack(spacing: 0) {
                    HomeArtwork.image("win", fallback: "pc")
                        .resizable().scaledToFit().frame(width: compact ? 134 : 188)
                        .accessibilityHidden(true).padding(.bottom, compact ? 9 : 19)
                    Text(verbatim: "连接" + device.name)
                        .font(.system(size: 21, weight: .semibold))
                        .lineLimit(1).truncationMode(.middle).accessibilityAddTraits(.isHeader)
                        .help(Text(verbatim: device.name + " · " + (device.address ?? "离线") +
                                   " · 设备 " + device.id.prefix(8).uppercased()))
                    switch phase {
                    case .requesting, .starting:
                        HStack(spacing: 10) {
                            ProgressView().controlSize(.small)
                            Text(phase == .requesting ? "正在确认 Windows 是否允许共享…" : "正在连接远程桌面…")
                        }.foregroundStyle(Color.soft).padding(.vertical, 24)
                        Button("取消连接") { session?.stop() }.buttonStyle(KeyButton(compact: true))
                    case .live:
                        EmptyView()
                    case .idle, .failed:
                        setup(compact: compact)
                    }
                }
                .multilineTextAlignment(.center)
                .font(.system(size: 14))
                .frame(maxWidth: 600)
                .padding(.horizontal, 18).padding(.top, 8)
                .padding(.bottom, compact ? 12 : 46)
                .frame(maxWidth: .infinity, minHeight: area.size.height)
            }
            .scrollBounceBehavior(.basedOnSize)
            .sheet(isPresented: $picking) {
                QualityPanel(deviceName: device.name, selected: selected) { choice in
                    if let session { session.selectQuality(choice) }
                    else { preference = choice.preference }
                    picking = false
                }
                .frame(width: min(390, area.size.width - 20),
                       height: min(568, max(260, area.size.height - 12)))
                .background(Color(red: 32/255, green: 32/255, blue: 34/255))
                .preferredColorScheme(.dark)
            }
            .onChange(of: phase) { _, _ in picking = false }
        }
        .foregroundStyle(.white)
        .background(Color.base)
    }

    @ViewBuilder private func setup(compact: Bool) -> some View {
        Group {
            if case .failed(let message) = phase {
                Text(verbatim: message).foregroundStyle(.orange)
            } else {
                Text(unavailable ?? "请先在 Windows 上允许当前网络访问桌面。")
                    .foregroundStyle(Color.soft)
            }
        }
        .lineSpacing(4).fixedSize(horizontal: false, vertical: true)
        .padding(.top, 8).padding(.bottom, compact ? 11 : 20)
        VStack(spacing: 0) {
            Divider()
            HStack {
                Text("画质").fontWeight(.semibold)
                Spacer(minLength: 8)
                Button { picking = true } label: {
                    HStack(spacing: 9) {
                        Text(selected.menuTitle).font(.system(size: 14, weight: .medium)).monospacedDigit()
                        Image(systemName: "chevron.down").font(.system(size: 12))
                    }
                }
                .buttonStyle(KeyButton(compact: true))
                .accessibilityLabel("连接画质").accessibilityValue(selected.menuTitle)
                .help(selected.hint)
            }.padding(.vertical, compact ? 10 : 15)
            Divider()
        }
        .frame(maxWidth: 385)
        .padding(.bottom, compact ? 16 : 26)
        Button(action: connect) {
            Label("连接桌面", systemImage: "desktopcomputer")
                .font(.system(size: 16, weight: .semibold)).frame(minWidth: 125)
        }
        .buttonStyle(KeyButton(primary: true))
        .disabled(unavailable != nil)
        Text("可查看主屏画面和操作键鼠，不传输桌面声音。")
            .font(.system(size: 13)).foregroundStyle(Color.soft).padding(.top, compact ? 11 : 15)
    }
}

private struct QualityPanel: View {
    let deviceName: String
    let selected: DesktopQuality
    let choose: (DesktopQuality) -> Void
    @Environment(\.dismiss) private var dismiss
    @State private var hovered: DesktopQuality?

    var body: some View {
        VStack(alignment: .leading, spacing: 13) {
            HStack {
                Text("连接画质").font(.system(size: 19, weight: .semibold)).accessibilityAddTraits(.isHeader)
                Spacer()
                Button { dismiss() } label: { InlineIcon(symbol: "xmark", color: .white) }
                    .buttonStyle(.plain).accessibilityLabel("关闭").keyboardShortcut(.cancelAction)
            }
            GeometryReader { area in
                let choices = DesktopQuality.menuChoices
                let height = min(44, max(34, floor(area.size.height / CGFloat(choices.count))))
                ScrollViewReader { reader in
                    ScrollView {
                        VStack(spacing: 0) {
                            ForEach(choices, id: \.self) { item in row(item, height: height) }
                        }
                    }
                    .scrollBounceBehavior(.basedOnSize)
                    .onAppear { reader.scrollTo(selected) }
                }
            }
            Text(verbatim: "这台 Mac 会记住「\(deviceName)」的画质设置。")
                .font(.system(size: 14)).foregroundStyle(Color.soft)
                .lineLimit(2).truncationMode(.middle).fixedSize(horizontal: false, vertical: true)
        }
        .padding(23)
        .foregroundStyle(.white)
    }

    private func row(_ item: DesktopQuality, height: CGFloat) -> some View {
        let chosen = item == selected
        return Button { choose(item) } label: {
            HStack(spacing: 10) {
                Text(item.resolutionTitle).font(.system(size: 15, weight: .medium))
                Spacer(minLength: 4)
                Text("\(item.fps) 帧/秒").monospacedDigit().font(.system(size: 14))
                    .foregroundStyle(.white.opacity(0.84))
                Image(systemName: "checkmark")
                    .font(.system(size: 16, weight: .bold))
                    .foregroundStyle(Color(red: 1, green: 98/255, blue: 107/255))
                    .frame(width: 24).opacity(chosen ? 1 : 0).accessibilityHidden(true)
            }
            .padding(.horizontal, 13).frame(height: height)
            .background(chosen ? Color(red: 58/255, green: 39/255, blue: 42/255) : .clear)
            .overlay(Color.white.opacity(hovered == item ? 0.08 : 0))
            .overlay(alignment: .leading) {
                if chosen { Rectangle().fill(Color.sea).frame(width: 3) }
            }
            .clipShape(RoundedRectangle(cornerRadius: chosen ? 4 : 9))
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .accessibilityLabel(item.menuTitle)
        .accessibilityAddTraits(chosen ? .isSelected : [])
        .help(item.hint)
        .onHover { over in hovered = over ? item : nil }
    }
}
