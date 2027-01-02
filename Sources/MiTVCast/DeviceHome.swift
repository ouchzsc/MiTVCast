import SwiftUI
import DeviceArtwork

struct HomeDevice: Identifiable, Equatable {
    enum Kind: String {
        case windows = "win", tv, mac, live, vod

        var symbol: String {
            switch self {
            case .windows: return "pc"
            case .tv: return "tv"
            case .mac: return "macbook"
            case .live: return "antenna.radiowaves.left.and.right"
            case .vod: return "play.rectangle"
            }
        }
    }

    let id: String
    let name: String
    let subtitle: String
    let kind: Kind
}

struct DeviceHome: View {
    let devices: [HomeDevice]
    let refreshing: Bool
    let choose: (HomeDevice) -> Void
    let refresh: () -> Void
    let settings: () -> Void
    let help: () -> Void
    var linkEnabled = true
    var enable: () -> Void = {}
    @FocusState private var focusedID: String?
    @State private var leadingID: String?
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    // TVs are playback targets. Keep them in the LAN list for the output
    // picker, and show only computers and online sources on the home row.
    static func cards(_ devices: [HomeDevice]) -> [HomeDevice] {
        devices.filter { $0.kind != .tv } + [
            HomeDevice(id: "online:live", name: "电视直播", subtitle: "CCTV · NBA", kind: .live),
            HomeDevice(id: "online:vod", name: "在线影视", subtitle: "电影与剧集", kind: .vod)
        ]
    }

    var body: some View {
        GeometryReader { area in
            let cards = Self.cards(devices)
            let columns = min(5, cards.count)
            let scale = min(1, (area.size.width - 64) / CGFloat(columns * 280 - 24), area.size.height / 510)
            VStack(spacing: 0) {
                DeviceTitleBar(home: true, refreshing: refreshing, action: refresh,
                               settings: settings)
                    .frame(height: 64)
                Spacer()
                Text("选择设备")
                    .font(.system(size: 30, weight: .semibold)).tracking(1)
                    .accessibilityAddTraits(.isHeader)
                    .padding(.bottom, 38)
                ScrollView(.horizontal) {
                    HStack(spacing: 24 * scale) {
                        ForEach(cards) { device in
                            deviceButton(device, scale: scale).id(device.id)
                        }
                    }
                    .scrollTargetLayout()
                    .padding(.horizontal, 32).padding(.vertical, 17)
                    .frame(minWidth: area.size.width)
                }
                .scrollBounceBehavior(.basedOnSize)
                .scrollPosition(id: $leadingID, anchor: .leading)
                .fixedSize(horizontal: false, vertical: true)
                .overlay {
                    if CGFloat(cards.count * 280 - 24) * scale > area.size.width - 63 {
                        HStack {
                            scrollButton(cards, delta: -3)
                            Spacer()
                            scrollButton(cards, delta: 3)
                        }
                    }
                }
                Spacer()
                HStack(spacing: 16) {
                    if !linkEnabled || devices.count == 1 {
                        Text(linkEnabled ? (refreshing ? "正在搜索其他设备…" : "暂未发现其他设备") : "局域网互联已关闭")
                            .font(.system(size: 13)).foregroundStyle(Color.soft)
                        if linkEnabled {
                            Button(refreshing ? "正在搜索…" : "重新搜索", action: refresh)
                                .buttonStyle(KeyButton(compact: true)).disabled(refreshing)
                        } else {
                            Button("开启互联", action: enable).buttonStyle(KeyButton(compact: true))
                        }
                    }
                    Button(action: help) {
                        Label("找不到设备？", systemImage: "questionmark.circle")
                            .font(.system(size: 13)).foregroundStyle(.white.opacity(0.68))
                            .padding(10).contentShape(Rectangle())
                    }
                    .buttonStyle(.plain)
                }
                .frame(height: 72)
            }
        }
        .foregroundStyle(.white)
        .background(Color.base.ignoresSafeArea())
    }

    private func scrollButton(_ cards: [HomeDevice], delta: Int) -> some View {
        Button {
            let current = cards.firstIndex { $0.id == leadingID } ?? 0
            let next = min(max(current + delta, 0), cards.count - 1)
            withAnimation(reduceMotion ? nil : .easeOut(duration: 0.2)) {
                leadingID = cards[next].id
            }
        } label: {
            Image(systemName: delta < 0 ? "chevron.left" : "chevron.right")
                .frame(width: 30, height: 42).background(Color.base.opacity(0.9), in: Capsule())
        }
        .buttonStyle(.plain).accessibilityLabel(delta < 0 ? "向左滚动" : "向右滚动")
    }

    private func deviceButton(_ device: HomeDevice, scale: CGFloat) -> some View {
        let label = device.id == "local" ? device.name + "，本机片库" : device.name + "，" + device.subtitle
        return Button { choose(device) } label: {
            DeviceLabel(device: device, scale: scale, focused: focusedID == device.id)
        }
        .buttonStyle(.plain)
        .focused($focusedID, equals: device.id)
        .onMoveCommand { direction in
            let cards = Self.cards(devices)
            guard let index = cards.firstIndex(of: device), direction == .left || direction == .right else { return }
            let next = index + (direction == .left ? -1 : 1)
            if cards.indices.contains(next) { focusedID = cards[next].id }
        }
        .accessibilityLabel(Text(verbatim: label))
        .help(Text(verbatim: device.id == "local" ? "打开本机片库" : device.name))
    }
}

private struct DeviceLabel: View {
    let device: HomeDevice
    let scale: CGFloat
    let focused: Bool
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @State private var hovered = false
    private var active: Bool { hovered || focused }

    var body: some View {
        VStack(spacing: 0) {
            HomeArtwork.image(device.kind.rawValue, fallback: device.kind.symbol)
                .resizable().scaledToFit()
                .frame(width: 256 * scale, height: 160 * scale)
                .scaleEffect(active && !reduceMotion ? 1.04 : 1)
                .accessibilityHidden(true)
            Text(verbatim: device.name)
                .font(.system(size: max(15, 19 * scale), weight: .semibold))
                .padding(.top, 21 * scale)
            Text(verbatim: device.subtitle)
                .font(.system(size: max(12, 14 * scale)))
                .foregroundStyle(Color.soft)
                .padding(.top, 6 * scale)
        }
        .lineLimit(1).truncationMode(.middle)
        .frame(width: 256 * scale)
        .contentShape(Rectangle())
        .overlay(alignment: .bottom) {
            Capsule().fill(Color.sea)
                .frame(width: 28, height: 3)
                .offset(y: 11).opacity(active ? 1 : 0)
        }
        .onHover { hovered = $0 }
        .animation(reduceMotion ? nil : .easeOut(duration: 0.15), value: active)
    }
}

enum HomeArtwork {
    private static let images: [String: NSImage] = {
        var result = [String: NSImage]()
        for item in DeviceArtwork.allCases {
            result[item.rawValue] = NSImage(data: item.data)
        }
        return result
    }()

    static func image(_ name: String, fallback: String) -> Image {
        if let image = images[name] { return Image(nsImage: image) }
        return Image(systemName: fallback)
    }
}

struct DeviceTitleBar: View {
    let home: Bool
    let refreshing: Bool
    let action: () -> Void
    let settings: () -> Void
    var body: some View {
        HStack(spacing: 8) {
            HomeArtwork.image("mark", fallback: "m.square.fill")
                .resizable().scaledToFit().frame(width: 25, height: 21)
                .foregroundStyle(.red).accessibilityHidden(true)
            Text("MiTVCast").font(.system(size: 18, weight: .bold)).tracking(-0.5)
        }
        .frame(maxWidth: .infinity)
        .overlay(alignment: .trailing) {
            HStack(spacing: 7) {
                Button(action: action) {
                    Image(systemName: home ? "arrow.triangle.2.circlepath" : "questionmark.circle")
                        .frame(width: 36, height: 36).contentShape(Circle())
                }
                .disabled(refreshing)
                .accessibilityLabel(home ? (refreshing ? "正在搜索设备" : "重新搜索设备") : "使用帮助")
                .help(home ? "重新搜索设备" : "使用帮助")
                Button(action: settings) {
                    Image(systemName: "gearshape").frame(width: 36, height: 36).contentShape(Circle())
                }
                .accessibilityLabel("设置").help("设置")
            }
            .buttonStyle(.plain)
            .font(.system(size: 16))
            .padding(.trailing, 28)
        }
    }
}
