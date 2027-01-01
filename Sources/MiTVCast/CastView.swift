import SwiftUI
import CastCore

struct CastView: View {
    let model: CastController
    @State private var showingPlayer = false
    @State private var localPage = false
    @State private var showHelp = false
    @State private var settings = false
    private struct PeerSelection: Identifiable { let id: String }
    @State private var computer: PeerSelection?
    @State private var discoveryHelp = false
    @State private var showAddress = false
    @State private var problem: String?

    private var peers: [PeerComputer] {
        model.computers.link.enabled ? model.computers.link.computers : []
    }

    var body: some View {
        Group {
            if showingPlayer {
                player
            } else {
                let devices = HomeDevice.list(localName: model.computers.link.name, peers: peers, televisions: model.televisions)
                DeviceHome(devices: devices, refreshing: model.searching, choose: choose,
                           refresh: model.refreshDevices, settings: { settings = true }, help: { discoveryHelp = true })
                    .overlay(alignment: .bottomTrailing) {
                        if model.active {
                            Button { showingPlayer = true } label: {
                                Label(model.summary, systemImage: "airplayvideo")
                            }.buttonStyle(KeyButton(primary: true, compact: true)).padding(20)
                        }
                    }
            }
        }
        .frame(minWidth: 750, minHeight: 494)
        .background(Color.base.ignoresSafeArea())
        .foregroundStyle(.white)
        .tint(Color.sea)
        .onChange(of: model.movie) { _, url in
            if url != nil, !showingPlayer {
                localPage = true
                showingPlayer = true
            }
        }
        .onChange(of: model.warning) { _, message in
            if !showingPlayer, let message { problem = message }
        }
        .sheet(item: $computer) { selection in
            ComputerPanel(model: model.computers, deviceID: selection.id)
        }
        .sheet(isPresented: $settings) { ComputerPanel(model: model.computers) }
        .sheet(isPresented: $discoveryHelp) { discovery }
        .alert("MiTVCast", isPresented: Binding(get: { problem != nil }, set: { if !$0 { problem = nil } })) {
            Button("好") { problem = nil }
        } message: { Text(problem ?? "") }
    }

    private func choose(_ device: HomeDevice) {
        switch device.destination(peers: peers, televisions: model.televisions) {
        case .peer(let id):
            computer = PeerSelection(id: id)
        case .television(let renderer):
            if model.active, model.selected?.ip != renderer.ip {
                problem = "正在向另一台电视投屏。请先停止当前播放，再选择这台电视。"
                return
            }
            localPage = false
            if model.selected?.ip != renderer.ip { model.select(renderer) }
            showingPlayer = true
        case .local:
            localPage = true
            showingPlayer = true
        case nil:
            problem = "设备已离线，请重新搜索。"
        }
    }

    private var discovery: some View {
        VStack(alignment: .leading, spacing: 18) {
            Text("找不到设备？").font(.title2.bold())
            Text("请确认设备连接到同一局域网，并在「系统设置 → 隐私与安全性 → 本地网络」中允许 MiTVCast 访问。")
            Label("电脑", systemImage: "desktopcomputer").font(.headline)
            Text("在两台电脑上打开 MiTVCast，在设置中确认「局域网互控」已开启。只在受信任的网络中开启。")
            Label("电视", systemImage: "tv").font(.headline)
            Text("在电视上打开 MiTVCast 或启用 DLNA。也可以输入电视端显示的接收地址。")
            if let hint = model.searchHint { Text(hint).font(.callout).foregroundStyle(.orange) }
            HStack {
                Button("添加电视端") { showAddress = true }
                    .disabled(model.active)
                    .popover(isPresented: $showAddress) {
                        ReceiverAddressForm(model: model) { discoveryHelp = false }
                    }
                Spacer()
                Button("返回") { discoveryHelp = false }.keyboardShortcut(.cancelAction)
                Button("重新搜索") {
                    discoveryHelp = false
                    model.refreshDevices()
                }.buttonStyle(KeyButton(primary: true, compact: true))
            }
        }
        .fixedSize(horizontal: false, vertical: true)
        .lineSpacing(3).padding(26).frame(width: 450).background(Color.base)
    }

    private var player: some View {
        VStack(spacing: 0) {
            HStack(spacing: 12) {
                Button { showingPlayer = false } label: {
                    Label("全部设备", systemImage: "chevron.left")
                }
                .buttonStyle(.plain).foregroundStyle(Color.soft).keyboardShortcut(.cancelAction)
                Divider().frame(height: 16)
                Text(verbatim: localPage ? model.computers.link.name + " · 本机" : model.television?.displayName ?? "电视已离线")
                    .lineLimit(1).truncationMode(.middle).font(.system(size: 18, weight: .semibold))
                Spacer()
                FolderShareButton(model: model)
                if localPage {
                    Divider().frame(height: 16).padding(.horizontal, 5)
                    Button { settings = true } label: {
                        Label("电脑互控", systemImage: "desktopcomputer.and.macbook")
                    }.buttonStyle(.plain).foregroundStyle(Color.soft)
                }
                Divider().frame(height: 16).padding(.horizontal, 5)
                Button { showHelp.toggle() } label: {
                    Label("投屏帮助", systemImage: "questionmark.circle")
                        .font(.system(size: 13, weight: .medium))
                        .foregroundStyle(Color.soft)
                }
                .buttonStyle(.plain)
                .popover(isPresented: $showHelp, arrowEdge: .bottom) { HelpView() }
            }
            .padding(.bottom, 20)
            HStack(spacing: 18) {
                MovieView(model: model)
                TelevisionList(model: model)
                    .frame(width: 276)
            }
            .frame(maxHeight: .infinity)
            if let message = model.warning {
                HStack(spacing: 8) {
                    Image(systemName: "exclamationmark.triangle.fill").foregroundStyle(.orange)
                    Text(message).font(.callout).lineLimit(2).fixedSize(horizontal: false, vertical: true)
                    Spacer()
                    Button { model.warning = nil } label: { InlineIcon(symbol: "xmark") }
                        .buttonStyle(.plain).accessibilityLabel("关闭提示")
                }
                .padding(.leading, 12).padding(.trailing, 6).padding(.vertical, 4)
                .background(.orange.opacity(0.10), in: RoundedRectangle(cornerRadius: 10))
                .padding(.top, 12)
            }
            PlayerBar(model: model).padding(.top, 22)
        }
        .padding(.horizontal, 28)
        .padding(.top, 20)
        .padding(.bottom, 26)
    }
}

private struct FolderShareButton: View {
    let model: CastController
    @State private var showDetails = false

    private var share: FolderShare { model.sharing }
    private var target: Renderer? { model.television?.services.first(where: \.isReceiver) }

    var body: some View {
        Button {
            if share.root == nil, let target, !model.active {
                share.choose(for: target)
            } else {
                showDetails = true
            }
        } label: {
            HStack(spacing: 6) {
                Image(systemName: share.root == nil ? "folder.badge.plus" : "folder.fill")
                if let root = share.root {
                    Text(root.lastPathComponent).lineLimit(1).truncationMode(.middle).frame(maxWidth: 150)
                        .fixedSize(horizontal: true, vertical: false)
                    Circle().fill(share.online ? Color.sea : .orange).frame(width: 7, height: 7)
                } else {
                    Text("共享目录")
                }
            }
            .font(.system(size: 13, weight: .medium))
            .foregroundStyle(share.root == nil ? Color.soft : Color.sea)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .accessibilityLabel(share.root == nil ? "共享目录" : "管理共享目录")
        .help(share.root == nil ? "让电视用遥控器浏览这个 Mac 上的视频" : "管理共享目录 · " + share.status)
        .popover(isPresented: $showDetails, arrowEdge: .bottom) {
            VStack(alignment: .leading, spacing: 13) {
                Text("共享目录").font(.headline)
                if let root = share.root {
                    Label(root.lastPathComponent, systemImage: "folder.fill")
                        .lineLimit(1).truncationMode(.middle).foregroundStyle(Color.sea)
                    Text(root.path).font(.caption).foregroundStyle(.secondary)
                        .lineLimit(2).truncationMode(.middle).textSelection(.enabled)
                    HStack(spacing: 7) {
                        Circle().fill(share.online ? Color.sea : .orange).frame(width: 7, height: 7)
                        Text(share.status).fixedSize(horizontal: false, vertical: true)
                        Spacer(minLength: 4)
                        Text(share.ip).monospacedDigit().foregroundStyle(.secondary)
                    }.font(.callout)
                    Divider()
                }
                Text(instructions).font(.callout).foregroundStyle(.secondary)
                    .lineSpacing(3).fixedSize(horizontal: false, vertical: true)
                HStack {
                    if share.root != nil {
                        Button("停止共享", role: .destructive) {
                            showDetails = false
                            Task { await model.stopSharing() }
                        }.disabled(model.busy)
                    }
                    Spacer()
                    Button(share.root == nil ? "选择目录…" : "重新选择…") {
                        guard let target else { return }
                        showDetails = false
                        DispatchQueue.main.async { share.choose(for: target) }
                    }.disabled(target == nil || model.active)
                }
            }.frame(width: 302).padding(18)
        }
    }

    private var instructions: String {
        if model.active { return "投屏结束后可以更换目录。停止共享也会结束从目录发起的播放。" }
        if target == nil { return "请在电视上打开新版 MiTVCast，并在右侧选中这台电视。也可以点「＋」输入接收地址。" }
        if let target, share.root != nil && target.ip != share.ip {
            return "重新选择目录后，共享将切换到当前选中的电视（\(target.ip)）。"
        }
        return "保持 Mac 唤醒并运行 MiTVCast。在电视上用方向键选片，按确认键播放。下次打开时会自动恢复共享。"
    }
}

private struct MovieView: View {
    let model: CastController
    @State private var target = false

    var body: some View {
        ZStack {
            if model.movie == nil {
                VStack(spacing: 0) {
                    Image(systemName: "play.rectangle")
                        .font(.system(size: 50, weight: .light)).padding(.bottom, 18).accessibilityHidden(true)
                    Text("选择要投屏的视频").font(.system(size: 20, weight: .semibold))
                    Text("也可以拖入 MP4、MOV、MKV 等本地视频")
                        .font(.system(size: 13)).foregroundStyle(Color.soft).padding(.top, 8)
                    Button { model.chooseMovie() } label: {
                        Label("选择视频", systemImage: "folder")
                    }
                    .buttonStyle(KeyButton(primary: true, compact: true))
                    .padding(.top, 21)
                }
            } else {
                ZStack {
                    if let poster = model.poster {
                        GeometryReader { frame in
                            Image(nsImage: poster).resizable().scaledToFit()
                                .frame(width: frame.size.width, height: frame.size.height)
                        }
                        .background(.black.opacity(0.65))
                    } else {
                        Image(systemName: "film").font(.system(size: 62, weight: .thin)).foregroundStyle(Color.sea)
                    }
                    if !model.active {
                        VStack {
                            HStack(spacing: 8) {
                                Spacer()
                                Button("更换视频") { model.chooseMovie() }
                                    .font(.system(size: 12, weight: .medium)).padding(.horizontal, 12).frame(height: 30)
                                    .background(.black.opacity(0.65), in: Capsule())
                                Button { model.clearMovie() } label: {
                                    InlineIcon(symbol: "xmark", color: .white).background(.black.opacity(0.65), in: Circle())
                                }.help("移除视频")
                            }.buttonStyle(.plain)
                            Spacer()
                        }.padding(12)
                    } else {
                        VStack {
                            HStack {
                                Label(model.summary, systemImage: model.paused ? "pause.fill" : "airplayvideo")
                                    .font(.system(size: 12, weight: .semibold))
                                    .foregroundStyle(Color.sea)
                                    .padding(.horizontal, 12).frame(height: 30)
                                    .background(.black.opacity(0.75), in: Capsule())
                                Spacer()
                            }
                            Spacer()
                        }.padding(14)
                    }
                }
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .background {
            Color.card.overlay(Color.sea.opacity(target ? 0.16 : 0))
        }
        .clipShape(RoundedRectangle(cornerRadius: 20))
        .overlay(RoundedRectangle(cornerRadius: 20)
            .strokeBorder(target ? Color.sea : Color.edge, lineWidth: target ? 2 : 1))
        .dropDestination(for: URL.self) { files, _ in
            guard !model.active, let first = files.first else { return false }
            if files.count > 1 { model.warning = "每次请选择一个视频文件。"; return false }
            model.load(first)
            return true
        } isTargeted: { target = $0 && !model.active }
    }
}

private struct TelevisionList: View {
    @Bindable var model: CastController
    @State private var showAddress = false

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            HStack(spacing: 8) {
                Text("附近的电视").font(.system(size: 16, weight: .semibold))
                Spacer()
                Button { showAddress = true } label: { InlineIcon(symbol: "plus") }
                .buttonStyle(.plain).disabled(model.active)
                .help("通过 IP 添加 MiTVCast 电视端").accessibilityLabel("添加电视端")
                .popover(isPresented: $showAddress, arrowEdge: .bottom) {
                    ReceiverAddressForm(model: model)
                }
                if model.searching {
                    ProgressView().controlSize(.small).frame(width: 28, height: 28)
                } else {
                    Button { Task { await model.refresh() } } label: {
                        InlineIcon(symbol: "arrow.clockwise")
                    }
                    .buttonStyle(.plain).disabled(model.active)
                    .help("重新搜索电视  ⌘R").accessibilityLabel("重新搜索电视")
                }
            }
            if model.televisions.isEmpty {
                Spacer()
                VStack(spacing: 12) {
                    Image(systemName: model.searching ? "dot.radiowaves.left.and.right" : "tv")
                        .font(.system(size: 32, weight: .light)).foregroundStyle(Color.soft)
                    Text(model.searching ? "正在搜索电视…" : "未发现电视")
                        .font(.system(size: 14, weight: .semibold))
                    Text(model.searchHint ?? "请确认电视已开机，并且和这台 Mac 在同一局域网内。")
                        .font(.system(size: 12)).foregroundStyle(Color.soft)
                        .multilineTextAlignment(.center).lineSpacing(3)
                        .fixedSize(horizontal: false, vertical: true)
                }.padding(.horizontal, 10).frame(maxWidth: .infinity)
                Spacer()
            } else {
                ScrollView {
                    VStack(spacing: 7) {
                        ForEach(model.televisions) { tv in
                            row(tv)
                        }
                    }
                }
                .scrollBounceBehavior(.basedOnSize)
                .frame(minHeight: 73)
                if let hint = model.searchHint {
                    Text(hint).font(.caption).lineLimit(2).foregroundStyle(.orange)
                }
                if let tv = model.television, let selected = model.selected {
                    if let audio = model.audio {
                        VStack(alignment: .leading, spacing: 5) {
                            Toggle("音频兼容", isOn: $model.compatibleAudio)
                                .toggleStyle(.switch).controlSize(.small)
                                .font(.system(size: 13, weight: .medium))
                                .disabled(model.active || !model.canEncode)
                            Text(model.compatibleAudio ? "\(audio.codec) → AAC 双声道 · 实时" : "\(audio.codec) · 原片直传")
                                .font(.system(size: 12)).foregroundStyle(Color.soft)
                        }
                        .help(model.canEncode ? "实时转换第一条音轨，保留画面，不生成整片副本" : "需安装 FFmpeg 7 或更高版本才能开启音频兼容")
                    }
                    VStack(alignment: .leading, spacing: 9) {
                        Text("接收服务").font(.system(size: 12, weight: .medium)).foregroundStyle(Color.soft)
                        Menu {
                            ForEach(tv.services) { service in
                                Button { model.select(service, pin: true) } label: {
                                    if selected == service {
                                        Label(displayName(service), systemImage: "checkmark")
                                    } else {
                                        Text(displayName(service))
                                    }
                                }
                            }
                        } label: {
                            Label(displayName(selected), systemImage: "dot.radiowaves.left.and.right")
                        }
                        .menuStyle(.borderlessButton).menuIndicator(.visible)
                        .tint(.white)
                        .frame(maxWidth: .infinity, alignment: .leading)
                        .padding(.horizontal, 11).frame(height: 38)
                        .background(.white.opacity(0.055), in: RoundedRectangle(cornerRadius: 10))
                        .overlay(RoundedRectangle(cornerRadius: 10).strokeBorder(Color.edge))
                        .disabled(model.active)
                    }
                }
            }
        }
        .padding(19)
        .background(Color.card, in: RoundedRectangle(cornerRadius: 20))
        .overlay(RoundedRectangle(cornerRadius: 20).strokeBorder(Color.edge))
    }

    private func displayName(_ renderer: Renderer) -> String {
        if renderer.isReceiver { return "MiTVCast 电视端" }
        return renderer.model.lowercased() == "hyperdlna" ? "小米原生 DLNA" : renderer.name
    }

    private func row(_ tv: Television) -> some View {
        let checked = model.selected?.ip == tv.id
        let name = tv.displayName
        return Button {
            if !checked { model.select(tv.primary) }
        } label: {
            HStack(spacing: 11) {
                Image(systemName: "tv")
                    .font(.system(size: 21, weight: .medium))
                    .foregroundStyle(checked ? Color.sea : Color.soft)
                VStack(alignment: .leading, spacing: 5) {
                    Text(name).font(.system(size: 14, weight: .medium)).lineLimit(1).truncationMode(.middle)
                    Text(tv.id).font(.system(size: 12, design: .monospaced)).foregroundStyle(Color.soft)
                }
                Spacer(minLength: 0)
                Image(systemName: checked ? "checkmark.circle.fill" : "circle")
                    .font(.system(size: 17)).foregroundStyle(checked ? Color.sea : .soft)
            }
            .padding(.horizontal, 13).frame(height: 72)
            .background(checked ? Color.sea.opacity(0.075) : Color.white.opacity(0.035), in: RoundedRectangle(cornerRadius: 12))
            .overlay(RoundedRectangle(cornerRadius: 12).strokeBorder(checked ? Color.sea.opacity(0.55) : Color.edge))
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain).disabled(model.active)
        .help(name + " · " + tv.id)
    }
}

private struct ReceiverAddressForm: View {
    let model: CastController
    @Environment(\.dismiss) private var dismiss
    @State private var address: String
    @State private var addressError: String?

    private let added: () -> Void

    init(model: CastController, added: @escaping () -> Void = {}) {
        self.model = model
        self.added = added
        _address = State(initialValue: model.selected?.ip ?? "")
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text("添加 MiTVCast 电视端").font(.headline)
            Text("打开电视上的 MiTVCast，输入等待界面下方的接收地址。")
                .font(.callout).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            TextField("电视 IP 或接收地址", text: $address)
                .textFieldStyle(.roundedBorder).onSubmit(addReceiver)
            if let addressError {
                Text(addressError).font(.caption).foregroundStyle(.orange)
                    .fixedSize(horizontal: false, vertical: true)
            }
            HStack {
                Spacer()
                Button("取消") { dismiss() }
                Button("添加", action: addReceiver).buttonStyle(.borderedProminent)
                    .disabled(address.isEmpty)
            }
        }.frame(width: 265).padding(18)
    }

    private func addReceiver() {
        do {
            try model.addReceiver(address)
            dismiss()
            added()
        } catch { addressError = error.localizedDescription }
    }
}

private struct PlayerBar: View {
    let model: CastController
    @State private var dragging: Double?

    var body: some View {
        HStack(spacing: 16) {
            if model.active {
                Button {
                    Task { await model.perform(.toggle) }
                } label: {
                    Image(systemName: model.paused ? "play.fill" : "pause.fill")
                        .font(.system(size: 16)).foregroundStyle(Color.ink)
                        .frame(width: 42, height: 42).background(Color.actionRed, in: Circle())
                }
                .buttonStyle(.plain).help(model.paused ? "继续播放" : "暂停播放")
                .keyboardShortcut(.space, modifiers: []).disabled(!model.playing || model.busy)
                VStack(spacing: 4) {
                    HStack {
                        Text(model.movie?.lastPathComponent ?? "视频").font(.headline).lineLimit(1).truncationMode(.middle)
                        Spacer()
                        Text("\(model.estimatedTime && dragging == nil ? "约 " : "")\(CastController.clock(Int(dragging ?? Double(model.elapsed)))) / \(model.duration > 0 ? CastController.clock(model.duration) : "--:--")")
                            .font(.system(size: 12).monospacedDigit()).foregroundStyle(Color.soft)
                    }
                    Slider(value: Binding(get: { dragging ?? Double(min(model.elapsed, model.duration)) },
                                          set: { dragging = $0 }),
                           in: 0...Double(max(1, model.duration)), step: 1) { editing in
                        if !editing, let seconds = dragging {
                            dragging = nil
                            Task { await model.perform(.seek(Int(seconds))) }
                        }
                    }.controlSize(.small).disabled(model.busy || !model.playing || model.duration == 0)
                        .accessibilityLabel("播放进度")
                }
                Button { Task { await model.perform(.stop) } } label: {
                    Label("停止投屏", systemImage: "stop.fill")
                }.buttonStyle(KeyButton()).disabled(model.busy)
            } else {
                Image(systemName: model.movie == nil ? "lock.shield" : "film")
                    .font(.system(size: 22, weight: .regular))
                    .foregroundStyle(model.movie == nil ? Color.soft : Color.sea)
                VStack(alignment: .leading, spacing: 5) {
                    Text(model.movie?.lastPathComponent ?? "局域网直传")
                        .font(.system(size: 14, weight: .semibold)).lineLimit(1).truncationMode(.middle)
                    Text(model.movie == nil ? "仅所选电视可读取视频，无需上传云端" :
                            [model.note, model.metadata].compactMap { $0 }.joined(separator: "   ·   "))
                        .font(.system(size: 12)).foregroundStyle(Color.soft).lineLimit(1)
                }
                Spacer(minLength: 2)
                Button { Task { await model.cast() } } label: {
                    Label("开始投屏", systemImage: "airplayvideo").frame(minWidth: 100)
                }
                .buttonStyle(KeyButton(primary: true)).keyboardShortcut(.return, modifiers: [])
                .disabled(!model.canCast)
            }
        }.frame(height: 48)
    }
}

private struct HelpView: View {
    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text("投屏帮助").font(.headline)
            tip("用电视选片", "选中电视后，点顶部的「共享目录」选一个文件夹。电视上按上下键选择、左右键翻页、确认键打开或播放。点 Mac 顶部的文件夹名称可停止共享。")
            tip("MiTVCast 电视端", "在电视上打开 MiTVCast，Mac 会自动发现它。也可以点「＋」输入电视显示的接收地址。接收端打开期间，同一子网的设备无需配对即可控制播放器。")
            tip("找不到电视", "确认两台设备在同一局域网。请在系统设置的「隐私与安全性 → 本地网络」中允许 MiTVCast 访问。使用电视自带 DLNA 时，开启投屏后按 ⌘R。")
            tip("无法播放", "如果防火墙询问，请允许 MiTVCast 接收入站连接。也可以切换接收服务，或关闭音频兼容后重试。")
            tip("声音断续", "开启「音频兼容」可实时将第一条音轨转为 AAC 双声道。画面不重新编码，独立字幕和其他音轨不会随流发送。拖动进度会从附近的关键帧重新播放。")
            tip("播放中", "保持应用运行和 Mac 联网。空格键暂停或继续，部分接收服务不支持跳转。停止投屏会关闭本地视频服务。")
        }.padding(20).frame(width: 326)
    }

    private func tip(_ title: String, _ info: String) -> some View {
        VStack(alignment: .leading, spacing: 5) {
            Text(title).font(.subheadline.bold())
            Text(info).font(.callout).foregroundStyle(.secondary).lineSpacing(3).fixedSize(horizontal: false, vertical: true)
        }
    }
}
