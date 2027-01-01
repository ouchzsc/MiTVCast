import SwiftUI

struct PagePanel<Content: View>: View {
    private let title: String
    private let close: () -> Void
    private let content: Content

    init(_ title: String, close: @escaping () -> Void, @ViewBuilder content: () -> Content) {
        self.title = title
        self.close = close
        self.content = content()
    }

    var body: some View {
        ZStack {
            Color.black.opacity(0.6).ignoresSafeArea()
                .onTapGesture(perform: close).accessibilityHidden(true)
            VStack(alignment: .leading, spacing: 16) {
                HStack(spacing: 12) {
                    Text(verbatim: title)
                        .font(.system(size: 19, weight: .semibold))
                        .lineLimit(1).truncationMode(.middle).help(title)
                        .accessibilityAddTraits(.isHeader)
                    Spacer(minLength: 0)
                    Button(action: close) {
                        InlineIcon(symbol: "xmark", color: .white.opacity(0.85))
                    }
                    .buttonStyle(.plain).keyboardShortcut(.cancelAction).accessibilityLabel("关闭")
                }
                ViewThatFits(in: .vertical) {
                    panelBody.fixedSize(horizontal: false, vertical: true)
                    ScrollView { panelBody }
                }
            }
            .font(.system(size: 14)).foregroundStyle(.white)
            .padding(24).frame(maxWidth: 410)
            .background {
                RoundedRectangle(cornerRadius: 14)
                    .fill(Color(red: 32/255, green: 32/255, blue: 34/255))
                    .shadow(color: .black.opacity(0.44), radius: 24, y: 16)
            }
            .overlay(RoundedRectangle(cornerRadius: 14).stroke(.white.opacity(0.11)))
            .padding(16)
        }
    }

    private var panelBody: some View {
        VStack(alignment: .leading, spacing: 12) { content }
            .frame(maxWidth: .infinity, alignment: .leading)
    }
}

struct DeviceIdentity<Actions: View>: View {
    let device: HomeDevice
    let status: String
    let compact: Bool
    @ViewBuilder let actions: () -> Actions

    var body: some View {
        GeometryReader { area in
            let artworkWidth = min(compact ? 190 : 235, area.size.width * 0.32)
            HStack(alignment: .bottom, spacing: 16) {
                VStack(alignment: .leading, spacing: 21) {
                    VStack(alignment: .leading, spacing: 8) {
                        HStack(spacing: 9) {
                            Image(systemName: device.kind == .windows ? "display" : device.kind.symbol)
                                .font(.system(size: 16)).accessibilityHidden(true)
                            Text(verbatim: device.id == "local" ? "macOS" : device.subtitle)
                            if !status.isEmpty {
                                Circle().frame(width: 3, height: 3)
                                Text(verbatim: status)
                            }
                        }
                        .font(.system(size: 13, weight: .medium))
                        .foregroundStyle(.white.opacity(0.77))
                        Text(verbatim: device.name)
                            .font(.system(size: area.size.width < 500 ? 28 : 35, weight: .semibold))
                            .tracking(-0.55).accessibilityAddTraits(.isHeader)
                            .help(Text(verbatim: device.name))
                    }
                    .lineLimit(1).truncationMode(.middle)
                    if Actions.self != EmptyView.self { HStack(spacing: 10, content: actions) }
                }
                .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .leading)
                HomeArtwork.image(device.kind.rawValue, fallback: device.kind.symbol)
                    .resizable().scaledToFit().frame(width: artworkWidth)
                    .padding(.trailing, 18).padding(.bottom, 4).accessibilityHidden(true)
            }
        }
        .frame(height: compact ? 140 : 179)
    }
}

extension DeviceIdentity where Actions == EmptyView {
    init(device: HomeDevice, status: String, compact: Bool) {
        self.init(device: device, status: status, compact: compact) { EmptyView() }
    }
}

struct SourcePicker: View {
    let television: HomeDevice
    let sources: [HomeDevice]
    let localAvailable: Bool
    let choose: (HomeDevice) -> Void
    let manual: () -> Void
    @State private var singleColumn = false
    @State private var hovered: String?

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            DeviceIdentity(device: television, status: "在线", compact: true)
            HStack(spacing: 12) {
                Text(verbatim: "在" + television.name + "上看")
                    .font(.system(size: 20, weight: .semibold)).lineLimit(1).truncationMode(.middle)
                    .accessibilityAddTraits(.isHeader)
                Text("选择提供视频的电脑")
                    .font(.system(size: 13)).foregroundStyle(Color.soft).fixedSize()
            }
            .frame(height: 69)
            LazyVGrid(columns: Array(repeating: GridItem(.flexible(), spacing: 18),
                                     count: singleColumn ? 1 : 2), spacing: 18) {
                ForEach(sources) { source in
                    Button { choose(source) } label: { card(source) }
                        .buttonStyle(.plain)
                        .onHover { hovered = $0 ? source.id : nil }
                        .help(Text(verbatim: source.name + " · " + source.subtitle))
                }
            }
            Button(action: manual) {
                Label("从这台 Mac 选择视频投屏…", systemImage: "folder")
                    .font(.system(size: 13)).foregroundStyle(Color.soft)
                    .padding(.vertical, 10).contentShape(Rectangle())
            }
            .buttonStyle(.plain).padding(.top, 12)
        }
        .onGeometryChange(for: Bool.self) { $0.size.width < 540 } action: { singleColumn = $0 }
    }

    private func card(_ source: HomeDevice) -> some View {
        let local = source.id == "local"
        let duplicate = sources.contains { $0.id != source.id && $0.name == source.name }
        let detail = local ? (localAvailable ? "本机 · 浏览片库" : "本机 · 选择文件夹") :
            (duplicate ? source.subtitle : "浏览共享视频")
        return HStack(spacing: 15) {
            Image(systemName: source.kind == .windows ? "display" : source.kind.symbol)
                .font(.system(size: 29, weight: .light)).frame(width: 36).accessibilityHidden(true)
            VStack(alignment: .leading, spacing: 6) {
                Text(verbatim: source.name).font(.system(size: 17, weight: .semibold))
                Text(verbatim: detail).font(.system(size: 13)).foregroundStyle(Color.soft)
            }
            .lineLimit(1).truncationMode(.middle)
            Spacer(minLength: 0)
            Image(systemName: "chevron.right").font(.system(size: 15)).accessibilityHidden(true)
        }
        .padding(.horizontal, 23).frame(height: 103)
        .background(.white.opacity(hovered == source.id ? 0.10 : 0.05), in: RoundedRectangle(cornerRadius: 8))
        .contentShape(Rectangle())
    }
}

struct OutputPicker: View {
    let televisions: [HomeDevice]
    let selected: HomeDevice?
    let choose: (HomeDevice?) -> Void
    let close: () -> Void
    @State private var hovered: String?

    var body: some View {
        PagePanel("在哪里播放？", close: close) {
            VStack(spacing: 0) {
                row(nil)
                ForEach(televisions) { row($0) }
            }
        }
    }

    private func row(_ tv: HomeDevice?) -> some View {
        let id = tv?.id ?? "local"
        let chosen = selected?.id == tv?.id
        let duplicate = tv != nil && televisions.contains { $0.id != id && $0.name == tv?.name }
        let title = tv?.name ?? "这台 Mac"
        return Button { choose(tv) } label: {
            HStack(spacing: 11) {
                Image(systemName: tv == nil ? "desktopcomputer" : "tv")
                    .frame(width: 20).accessibilityHidden(true)
                Text(verbatim: title).lineLimit(1).truncationMode(.middle)
                Spacer(minLength: 0)
                if duplicate, let tv {
                    Text(verbatim: tv.subtitle).font(.system(size: 12)).foregroundStyle(Color.soft)
                }
                if chosen {
                    Image(systemName: "checkmark").fontWeight(.bold)
                        .foregroundStyle(Color(red: 1, green: 98/255, blue: 107/255))
                        .accessibilityHidden(true)
                }
            }
            .font(.system(size: 15, weight: .medium))
            .padding(.horizontal, 12).frame(minHeight: 44)
            .background(chosen ? Color(red: 58/255, green: 39/255, blue: 42/255) : .clear)
            .overlay(hovered == id ? Color.white.opacity(0.07) : .clear)
            .overlay(alignment: .leading) {
                if chosen { Rectangle().fill(Color.sea).frame(width: 3) }
            }
            .clipShape(RoundedRectangle(cornerRadius: chosen ? 4 : 10))
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .accessibilityAddTraits(chosen ? .isSelected : [])
        .help(Text(verbatim: title))
        .onHover { hovered = $0 ? id : nil }
    }
}
