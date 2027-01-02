import SwiftUI
import CastCore
import UniformTypeIdentifiers

struct CastView: View {
    let model: CastController
    private enum Route: Equatable {
        case home, settings, sources(HomeDevice), library, desktop, manual(Bool), online(OnlineKind)
    }
    private enum Dialog {
        case help, details(LibrarySource), output, confirm(MovieChoice, HomeDevice)
    }
    private struct Advanced: Identifiable { let id: String? }
    @State private var route: Route = .home
    @State private var source: HomeDevice?
    @State private var viaTV: HomeDevice?
    @State private var output: HomeDevice?
    @State private var browser = LibraryBrowser()
    @State private var viewing = LibraryViewing()
    @State private var onlineCast = OnlineCasting()
    @State private var dialog: Dialog?
    @State private var preferences: SettingsDialog?
    @State private var advanced: Advanced?
    @State private var addAddress = false
    @State private var choosingLocalFolder = false
    @State private var problem: String?

    private var link: PeerControl { model.computers.link }
    private var peers: [PeerComputer] { link.enabled ? link.computers : [] }
    private var devices: [HomeDevice] {
        HomeDevice.list(localName: link.name, peers: peers, televisions: model.televisions)
    }
    private var localDevice: HomeDevice {
        HomeDevice(id: "local", name: link.name, subtitle: "macOS", kind: .mac)
    }
    private var isPresenting: Bool { dialog != nil || preferences != nil }
    private var onlineOutput: OnlineOutput {
        OnlineOutput(cast: onlineCast, share: model.vodShare, enabled: link.enabled,
                     busy: model.active || model.busy || viewing.television != nil,
                     targets: OnlineTarget.list(model.televisions), searching: model.searching,
                     refresh: model.refreshDevices)
    }
    private var current: LibrarySource? {
        guard let source, let device = devices.first(where: { $0.id == source.id }) else { return nil }
        return try? LibrarySource(device, peers: peers)
    }

    var body: some View {
        ZStack {
            content
                .disabled(isPresenting || viewing.opening)
                .accessibilityHidden(isPresenting)
            if viewing.opening {
                Color.black.opacity(0.38).ignoresSafeArea()
                ProgressView("正在连接…").controlSize(.small)
            }
            popup
        }
        .frame(minWidth: 750, minHeight: 494)
        .background(Color.base.ignoresSafeArea())
        .foregroundStyle(.white)
        .tint(Color.sea)
        .onChange(of: current?.peer) { previous, next in
            guard previous != nil, previous?.address != next?.address || next?.canControl != true else { return }
            browser.reset()
            if case .confirm = dialog { closePopup() }
        }
        .onChange(of: model.library.localRoot) { _, _ in
            if source?.id == "local" {
                browser.reset()
                if case .confirm = dialog { closePopup() }
            }
        }
        .onChange(of: model.movie) { _, url in
            // An incoming TV or peer library request changes the same movie
            // property as ⌘O. Only a user-opened file enters manual casting.
            guard url != nil, !model.fromLibrary else { return }
            viewing.close(model.library)
            viewing.showTV = false
            closePopup()
            route = .manual(true)
        }
        .onChange(of: model.warning) { _, message in
            if case .manual = route { return }
            if let message { problem = message }
        }
        .onChange(of: model.computers.desktopNotice) { _, message in
            if let message, advanced == nil { problem = message; model.computers.desktopNotice = nil }
        }
        .onChange(of: viewing.problem) { _, message in
            if let message { problem = message; viewing.problem = nil }
        }
        .onChange(of: onlineCast.problem) { _, message in
            if let message { problem = message; onlineCast.problem = nil }
        }
        .onChange(of: onlineOutput.targets) { _, targets in
            if let target = onlineCast.pending?.target, !targets.contains(target) {
                onlineCast.cancelPending()
                problem = "电视已离线或设备已变化，请重新选择。"
            }
        }
        .onChange(of: link.enabled) { _, enabled in
            if !enabled { onlineCast.disconnect() }
        }
        .onChange(of: onlineOutput.busy) { _, busy in
            if busy { onlineCast.cancelPending() }
        }
        .task(id: viewing.television?.id) { await viewing.poll(on: model.library) }
        .onDisappear { viewing.close(model.library); onlineCast.disconnect() }
        .sheet(item: $advanced) { target in
            ComputerPanel(model: model.computers, deviceID: target.id)
        }
        .sheet(isPresented: $addAddress) {
            ReceiverAddressForm(model: model) { route = .home }
        }
        .fileImporter(isPresented: $choosingLocalFolder, allowedContentTypes: [.folder]) { result in
            guard route == .library, source?.id == "local" else { return }
            do {
                try model.library.selectLocalFolder(result.get())
                browser.reset()
            } catch {
                problem = "无法打开本机片库，请检查文件夹和读取权限。"
            }
        }
        .alert("MiTVCast", isPresented: Binding(get: { problem != nil }, set: { if !$0 { problem = nil } })) {
            Button("好") { problem = nil }
        } message: { Text(problem ?? "") }
    }

    @ViewBuilder private var content: some View {
        if let local = viewing.local {
            let movie = local.movie
            LibraryPlayer(url: local.url, title: movie.item.name, source: movie.source.device.name,
                          poster: movie.preview?.image, duration: movie.preview?.duration ?? 0,
                          back: closeLocal, end: closeLocal)
        } else if let tv = viewing.television, viewing.showTV {
            TelevisionControls(session: tv, back: { viewing.showTV = false }) { action, seconds in
                Task { await viewing.control(action, seconds: seconds, on: model.library) }
            }
        } else if case let .online(kind) = route {
            OnlineLibrary(kind: kind, output: onlineOutput, back: home).id(kind)
        } else if case let .manual(local) = route {
            ManualCastView(model: model, localPage: local, back: home)
        } else {
            navigation.overlay(alignment: .bottomTrailing) {
                if let session = viewing.television {
                    Button { viewing.showTV = true } label: {
                        Label(session.device.name + " · 返回播放", systemImage: "airplayvideo")
                            .lineLimit(1).frame(maxWidth: 220)
                    }.buttonStyle(KeyButton(primary: true, compact: true)).padding(20)
                } else if model.active {
                    Button { route = .manual(false) } label: {
                        Label(model.summary, systemImage: "airplayvideo")
                    }.buttonStyle(KeyButton(primary: true, compact: true)).padding(20)
                }
            }
        }
    }

    @ViewBuilder private var navigation: some View {
        if route == .home {
            VStack(spacing: 0) {
                DeviceHome(devices: devices, refreshing: model.searching, choose: choose,
                           refresh: search, settings: settings, help: { dialog = .help },
                           linkEnabled: link.enabled, enable: { setLink(true) })
                OnlineCastBar(cast: onlineCast)
            }
        } else if route == .library, let current {
            libraryPage(current)
        } else {
            VStack(spacing: 0) {
                DeviceTitleBar(home: false, refreshing: false, action: { dialog = .help }, settings: settings)
                    .frame(height: 64)
                HStack(spacing: 12) {
                    backButton
                    Spacer()
                }
                .frame(height: 32).padding(.horizontal, 52).padding(.top, 11)
                if route == .desktop, let peer = current?.peer {
                    RemoteConnectPage(model: model.computers, device: peer) {
                        model.computers.showDesktop(peer, connect: true)
                    }.id(peer.id)
                } else {
                    ScrollView {
                        sections.frame(maxWidth: .infinity, alignment: .leading)
                            .padding(.horizontal, 52)
                    }
                    .scrollBounceBehavior(.basedOnSize)
                    .id(browser.path.current)
                }
            }
        }
    }

    @ViewBuilder private var sections: some View {
        switch route {
        case .settings:
            DeviceIdentity(device: localDevice, status: "本机", compact: true)
            DeviceSettings(model: model, setLink: setLink, televisionSettings: { preferences = .television },
                           advanced: { advanced = Advanced(id: nil) }, dialog: $preferences)
        case .sources(let device):
            if let tv = devices.first(where: { $0.id == device.id }) {
                SourcePicker(television: tv, sources: devices.filter { $0.kind != .tv },
                             localAvailable: model.library.localRoot != nil, choose: { browse($0, via: tv) },
                             manual: { manual(tv) })
            } else { offline }
        case .library, .desktop: offline
        case .home, .manual, .online: EmptyView()
        }
    }

    private var offline: some View {
        VStack(spacing: 20) {
            Text("这台设备已离线。").font(.title2)
            Button("重新搜索", action: search).buttonStyle(KeyButton(primary: true))
        }.frame(maxWidth: .infinity).padding(.top, 105)
    }

    private var backButton: some View {
        Button(action: back) {
            HStack(spacing: 5) {
                Image(systemName: "chevron.left")
                Text(verbatim: backTitle).lineLimit(1).truncationMode(.middle)
            }.padding(.vertical, 5).contentShape(Rectangle())
        }
        .buttonStyle(.plain).foregroundStyle(.white.opacity(0.82))
        .font(.system(size: 14, weight: .medium))
        .keyboardShortcut(.cancelAction)
        .help(Text(verbatim: backTitle))
    }

    private func libraryHeader(_ source: LibrarySource) -> some View {
        VStack(spacing: 0) {
            DeviceTitleBar(home: false, refreshing: false, action: { dialog = .help }, settings: settings)
                .frame(height: 49)
                .overlay(alignment: .leading) {
                    backButton.frame(maxWidth: 198, alignment: .leading).padding(.leading, 84)
                }
            HStack(spacing: 13) {
                HStack(spacing: 8) {
                    Image(systemName: source.device.kind.symbol).foregroundStyle(Color.soft)
                    Text(verbatim: source.peer == nil ? "本机片库" : source.device.name)
                        .font(.system(size: 16, weight: .semibold))
                        .help(Text(verbatim: source.peer == nil ? model.library.localRoot?.path ?? "本机片库" : source.device.name))
                    if !browser.path.parents.isEmpty {
                        Image(systemName: "chevron.right").font(.system(size: 11)).foregroundStyle(Color.soft)
                        Text(verbatim: browser.path.current.name)
                            .font(.system(size: 16, weight: .semibold))
                            .help(Text(verbatim: browser.path.current.name))
                    }
                }
                .lineLimit(1).truncationMode(.middle)
                .accessibilityElement(children: .combine).accessibilityAddTraits(.isHeader)
                Button { browser.path.refresh = UUID() } label: {
                    InlineIcon(symbol: "arrow.clockwise")
                }.accessibilityLabel("刷新目录").help("刷新目录")
                if source.peer == nil { localFolders }
                Spacer(minLength: 0)
                if source.peer?.platform == "Windows" {
                    Button { route = .desktop } label: {
                        Label("远程桌面", systemImage: "display")
                            .fixedSize().padding(.vertical, 7).contentShape(Rectangle())
                    }
                    Divider().frame(height: 15)
                }
                Button { dialog = .output } label: {
                    HStack(spacing: 6) {
                        Image(systemName: output == nil ? "laptopcomputer" : "tv")
                        Text(verbatim: output.map { "在\($0.name)上播放" } ?? "在这台 Mac 上播放")
                            .lineLimit(1).truncationMode(.middle)
                        Image(systemName: "chevron.down").font(.system(size: 11))
                    }.padding(.vertical, 7).contentShape(Rectangle())
                }
                .frame(maxWidth: 240, alignment: .trailing)
                .fixedSize(horizontal: true, vertical: false)
                .help(Text(verbatim: "播放位置 · " + (output?.name ?? "这台 Mac")))
                .layoutPriority(1)
                Button { dialog = .details(source) } label: {
                    InlineIcon(symbol: "ellipsis", color: .white)
                }.accessibilityLabel("设备详情与权限").help("设备详情与权限")
            }
            .buttonStyle(.plain).font(.system(size: 13, weight: .medium))
            .padding(.horizontal, 36).frame(height: 43).padding(.bottom, 4)
        }
    }

    private var localFolders: some View {
        Menu {
            if let root = model.library.localRoot {
                Text(verbatim: root.path)
            }
            Button("选择本机片库文件夹…") { choosingLocalFolder = true }
            if model.library.hasLocalSelection {
                Button(model.library.root != nil || model.sharing.root != nil ? "恢复使用共享文件夹" : "移除本机片库位置") {
                    model.library.clearLocalFolder()
                    browser.reset()
                }
            }
        } label: {
            InlineIcon(symbol: "folder")
        }
        .menuStyle(.borderlessButton).menuIndicator(.hidden).fixedSize()
        .accessibilityLabel("本机片库文件夹")
        .help("选择本机片库文件夹，不更改共享设置")
    }

    private func libraryPage(_ source: LibrarySource) -> some View {
        let query = LibraryBrowser.Query(source: source, path: browser.path,
                                         localRoot: source.peer == nil ? model.library.localRoot : nil)
        let allowed = source.peer?.canControl ?? (query.localRoot != nil)
        let visible = browser.loaded == query && allowed
        return VStack(alignment: .leading, spacing: 0) {
            libraryHeader(source)
            GeometryReader { area in
                ScrollView {
                    Group {
                        if !allowed {
                            if source.peer == nil {
                                inactive("选择视频文件夹，即可在这台 Mac 上播放。不会更改共享设置。", button: "选择文件夹") {
                                    choosingLocalFolder = true
                                }
                            } else {
                                inactive("对方尚未允许这台 Mac 浏览视频，请在片源电脑的设备详情中允许控制播放。",
                                         button: "重新搜索", action: search)
                            }
                        } else if visible, let error = browser.problem {
                            if source.peer == nil && browser.path.parents.isEmpty {
                                inactive("无法读取本机片库，请检查文件夹和读取权限。", button: "重新选择文件夹") {
                                    choosingLocalFolder = true
                                }
                            } else {
                                inactive(error, button: browser.path.parents.isEmpty ? "重新加载" : "返回片库") {
                                    browser.reset()
                                }
                            }
                        } else if visible, let page = browser.page {
                            if page.visibleItems.isEmpty && page.total <= VideoLibrary.pageSize {
                                inactive("这个文件夹里还没有视频。", button: "刷新目录") { browser.path.refresh = UUID() }
                            } else {
                                MovieGrid(page: page, folder: query.path.current, viewport: area.size,
                                          previews: browser.previews, backdrop: browser.backdrop,
                                          choose: { select($0, from: source) },
                                          go: { browser.path.go(to: $0) })
                            }
                        } else {
                            ProgressView("正在读取目录…").controlSize(.small).padding(.top, 45)
                        }
                    }.frame(maxWidth: .infinity)
                }
                .scrollBounceBehavior(.basedOnSize)
                .id(browser.path.current)
            }
        }
        .task(id: query) {
            guard allowed else { return }
            let folder = query.path.current
            await browser.read(query, page: {
                try await model.library.page(source.peer, folder: folder.id, offset: folder.offset)
            }, preview: { try await model.library.preview(source.peer, id: $0) },
               backdrop: { try await model.library.backdrop(source.peer, id: $0) })
        }
    }

    private func inactive(_ text: String, button: String, action: @escaping () -> Void) -> some View {
        VStack(spacing: 16) {
            Text(verbatim: text).font(.system(size: 15)).foregroundStyle(Color.soft).multilineTextAlignment(.center)
            Button(button, action: action).buttonStyle(KeyButton(compact: true))
        }.padding(.vertical, 28).padding(.horizontal, 36).frame(maxWidth: .infinity)
    }

    @ViewBuilder private var popup: some View {
        if preferences != nil {
            SettingsPopup(model: model, setLink: setLink, dialog: $preferences)
        } else {
            switch dialog {
            case .help:
                DeviceHelp(close: closePopup, search: search) {
                    closePopup()
                    if model.active { problem = "请在当前投屏结束后再添加电视。" }
                    else { addAddress = true }
                }
            case .details(let source):
                DeviceDetails(model: model, peer: source.peer, close: closePopup, advanced: {
                    closePopup()
                    advanced = Advanced(id: source.peer?.id)
                }, settings: settings)
            case .output:
                OutputPicker(televisions: devices.filter { $0.kind == .tv }, selected: output, choose: {
                    output = $0
                    closePopup()
                }, close: closePopup)
            case let .confirm(movie, tv):
                PagePanel("在\(tv.name)上播放？", close: closePopup) {
                    Text(verbatim: "将用「\(movie.source.device.name)」上的《\(movie.item.displayTitle)》替换电视当前播放的内容。")
                        .foregroundStyle(Color.soft).lineSpacing(5).lineLimit(5).truncationMode(.middle)
                    HStack(spacing: 8) {
                        Spacer()
                        Button("取消", action: closePopup).buttonStyle(KeyButton(compact: true))
                        Button("在电视上播放") { confirm(movie, on: tv) }
                            .buttonStyle(KeyButton(primary: true, compact: true))
                    }.padding(.top, 9)
                }
            case nil: EmptyView()
            }
        }
    }

    private var backTitle: String {
        if route == .desktop { return source?.name ?? "共享视频" }
        if route == .library {
            if source?.id == "local", browser.path.parents.last?.id == "" { return "本机片库" }
            return browser.path.parents.last?.name ?? viaTV?.name ?? "全部设备"
        }
        return "全部设备"
    }

    private func back() {
        if route == .desktop { route = .library }
        else if route == .library, !browser.path.parents.isEmpty { browser.path.up() }
        else if route == .library, let tv = viaTV { route = .sources(tv); browser.reset() }
        else { home() }
    }

    private func closePopup() { dialog = nil; preferences = nil }
    private func closeLocal() { viewing.close(model.library) }
    private func home() { closePopup(); route = .home; browser.reset() }
    private func search() {
        home()
        if link.enabled { model.refreshDevices() }
        else { problem = "请先在本机设置中开启局域网互联。" }
    }
    private func settings() { closePopup(); route = .settings; browser.reset() }

    private func setLink(_ enabled: Bool) {
        model.computers.enable(enabled)
        if !enabled {
            viewing.forgetTV()
            home()
        } else if !link.enabled {
            problem = link.error ?? "局域网互联未能开启，请稍后重试。"
        }
    }

    private func choose(_ device: HomeDevice) {
        if device.kind == .live || device.kind == .vod {
            route = .online(device.kind == .live ? .live : .vod)
            return
        }
        switch device.destination(peers: peers, televisions: model.televisions) {
        case .local, .peer: browse(device, via: nil)
        case .television: route = .sources(device)
        case nil: problem = "设备已离线，请重新搜索。"
        }
    }

    private func manual(_ tv: HomeDevice) {
        guard case let .television(renderer) = tv.destination(peers: peers, televisions: model.televisions)
        else { problem = "电视已离线。"; return }
        guard !model.active || model.selected?.ip == renderer.ip else {
            problem = "正在向另一台电视投屏，请先结束当前播放。"
            return
        }
        if model.selected?.ip != renderer.ip { model.select(renderer) }
        route = .manual(false)
    }

    private func browse(_ device: HomeDevice, via tv: HomeDevice?) {
        browser.reset()
        output = tv
        viaTV = tv
        source = device
        route = .library
    }

    private func select(_ item: CastCore.LibraryItem, from source: LibrarySource) {
        guard !item.folder else { browser.path.enter(item); return }
        let movie = MovieChoice(source: source, item: item, preview: browser.previews[item.id])
        if let output {
            if let session = viewing.television, session.device.id != output.id {
                problem = "请先结束另一台电视上的投屏，再切换电视。"
                return
            }
            dialog = .confirm(movie, output)
        } else {
            Task { await viewing.play(movie, on: model.library) }
        }
    }

    private func confirm(_ movie: MovieChoice, on tv: HomeDevice) {
        closePopup()
        guard case let .television(renderer) = tv.destination(peers: peers, televisions: model.televisions),
              movie.source == current else {
            problem = "电视或片源电脑已变化，请重新选择。"
            return
        }
        Task { await viewing.cast(movie, to: tv, renderer: renderer, on: model.library) }
    }
}
