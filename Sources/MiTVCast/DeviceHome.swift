import SwiftUI

struct HomeDevice: Identifiable, Equatable {
    enum Kind: String {
        case windows = "win", tv, mac

        var symbol: String {
            switch self {
            case .windows: return "pc"
            case .tv: return "tv"
            case .mac: return "macbook"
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
    @FocusState private var focusedID: String?

    var body: some View {
        GeometryReader { area in
            let columns = min(3, max(1, Int(area.size.width / 224)))
            let scale = min(1, area.size.width / CGFloat(columns * 312), max(0.8, area.size.height / 520))
            VStack(spacing: 0) {
                header.frame(height: 64 * scale)
                GeometryReader { content in
                    ScrollView {
                        VStack(spacing: 47 * scale) {
                            Text("选择设备")
                                .font(.system(size: 31 * scale, weight: .semibold))
                                .tracking(scale)
                                .accessibilityAddTraits(.isHeader)
                            rows(columns: columns, scale: scale)
                        }
                        .padding(.top, 12)
                        .padding(.bottom, 21)
                        .frame(maxWidth: .infinity, minHeight: content.size.height)
                    }
                    .scrollBounceBehavior(.basedOnSize)
                }
                Button(action: help) {
                    Label("找不到设备？", systemImage: "questionmark.circle")
                        .font(.system(size: 13)).foregroundStyle(.white.opacity(0.68))
                        .padding(10).contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .frame(height: 82 * scale)
            }
        }
        .foregroundStyle(.white)
        .background(Color.base.ignoresSafeArea())
    }

    private var header: some View {
        HStack(spacing: 8) {
            HomeArtwork.image("mark", fallback: "m.square.fill")
                .resizable().scaledToFit().frame(width: 25, height: 21)
                .foregroundStyle(.red).accessibilityHidden(true)
            Text("MiTVCast").font(.system(size: 18, weight: .bold)).tracking(-0.5)
        }
        .frame(maxWidth: .infinity)
        .overlay(alignment: .trailing) {
            HStack(spacing: 7) {
                Button(action: refresh) {
                    Image(systemName: "arrow.triangle.2.circlepath")
                        .frame(width: 36, height: 36).contentShape(Circle())
                }
                .disabled(refreshing)
                .accessibilityLabel(refreshing ? "正在搜索设备" : "重新搜索设备")
                .help("重新搜索设备")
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

    // Center each row independently so a lone device or a partial last row
    // stays aligned with the title even while discovery updates the list.
    private func rows(columns: Int, scale: CGFloat) -> some View {
        LazyVStack(spacing: 36 * scale) {
            ForEach(0..<((devices.count + columns - 1) / columns), id: \.self) { row in
                HStack(spacing: 28 * scale) {
                    ForEach(devices.dropFirst(row * columns).prefix(columns)) { device in
                        Button { choose(device) } label: {
                            DeviceLabel(device: device, scale: scale, focused: focusedID == device.id)
                        }
                        .buttonStyle(.plain)
                        .focused($focusedID, equals: device.id)
                        .accessibilityLabel(Text(verbatim: device.name + "，" + device.subtitle))
                        .help(Text(verbatim: device.name))
                    }
                }
            }
        }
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

private enum HomeArtwork {
    // Resolve artwork once. A SwiftPM debug executable has no app bundle.
    private static let images: [String: NSImage] = {
        var result = [String: NSImage]()
        for name in ["win", "tv", "mac", "mark"] {
            if let url = Bundle.main.url(forResource: name, withExtension: "png", subdirectory: "DeviceArt") {
                result[name] = NSImage(contentsOf: url)
            }
            #if DEBUG
            if result[name] == nil {
                let root = URL(fileURLWithPath: #filePath).deletingLastPathComponent()
                    .deletingLastPathComponent().deletingLastPathComponent()
                result[name] = NSImage(contentsOf: root.appendingPathComponent("Resources/DeviceArt/\(name).png"))
            }
            #endif
        }
        return result
    }()

    static func image(_ name: String, fallback: String) -> Image {
        if let image = images[name] { return Image(nsImage: image) }
        return Image(systemName: fallback)
    }
}
