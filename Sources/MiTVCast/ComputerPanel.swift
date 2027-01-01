import SwiftUI
import CastCore
import UniformTypeIdentifiers

struct ComputerPanel: View {
    let model: ComputerControl
    let deviceID: String?
    @Environment(\.dismiss) private var dismiss
    @State private var selectedID: String?
    @State private var showsMore = false
    @State private var confirmation: PeerComputer?
    @State private var packageTarget: PeerComputer?

    init(model: ComputerControl, deviceID: String? = nil) {
        self.model = model
        self.deviceID = deviceID
    }

    private var link: PeerControl { model.link }
    private var selected: PeerComputer? {
        // The home screen pins the peer. Only the settings sidebar may auto-select.
        guard let id = deviceID ?? selectedID else { return nil }
        return link.computers.first(where: { $0.id == id })
    }

    var body: some View {
        Group {
            if let deviceID { devicePage(deviceID) }
            else { settings }
        }
        .background(Color.base)
        .tint(Color.sea)
        .onAppear { link.discover() }
        .sheet(item: $packageTarget) { device in
            WindowsTransferPanel(model: model, device: device)
        }
        .alert("暂时无法打开远程桌面",
               isPresented: Binding(get: { model.desktopNotice != nil }, set: { if !$0 { model.desktopNotice = nil } }),
               presenting: model.desktopNotice) { _ in
            Button("好", role: .cancel) { model.desktopNotice = nil }
        } message: { notice in
            Text(verbatim: notice)
        }
        .alert("更新对方的 MiTVCast？",
               isPresented: Binding(get: { confirmation != nil }, set: { if !$0 { confirmation = nil } }),
               presenting: confirmation) { device in
            Button("请求更新") { link.request(.update, from: device.id) }
            Button("取消", role: .cancel) {}
        } message: { device in
            Text("「" + device.name + "」（ID " + device.id.prefix(8).uppercased() + "）将自行下载并校验 GitHub 正式版。有新版本时会重启对方的 MiTVCast。")
        }
    }

    private func devicePage(_ id: String) -> some View {
        VStack(alignment: .leading, spacing: 18) {
            HStack {
                Button { dismiss() } label: {
                    Label("全部设备", systemImage: "chevron.left")
                }.keyboardShortcut(.cancelAction)
                Spacer()
                if link.enabled {
                    Button { link.discover() } label: {
                        Label("重新搜索", systemImage: "arrow.clockwise")
                    }
                }
            }.buttonStyle(.plain).foregroundStyle(Color.soft)
            if let error = link.error {
                Text(error).font(.callout).foregroundStyle(.orange)
            }
            if link.enabled, let device = selected {
                pinnedDetail(device)
            } else {
                VStack(spacing: 12) {
                    Image(systemName: link.enabled ? "moon" : "network.slash").font(.largeTitle)
                    Text(link.enabled ? "这台电脑已离线" : "局域网互控已关闭")
                        .font(.title2.bold())
                    Text("设备 " + id.prefix(8).uppercased()).font(.caption.monospaced())
                    Text(link.enabled ? "请确认对方已唤醒并正在运行 MiTVCast，再重新搜索。" :
                         "请返回全部设备，在设置中开启局域网互控。")
                }
                .foregroundStyle(Color.soft)
                .frame(maxWidth: .infinity, minHeight: 235)
            }
            if let message = model.updateMessage {
                Text(message).foregroundStyle(Color.soft).font(.callout)
            }
        }
        .padding(26).frame(width: 580)
    }

    private var settings: some View {
        VStack(alignment: .leading, spacing: 15) {
            HStack(spacing: 10) {
                Image(systemName: "desktopcomputer.and.macbook").foregroundStyle(Color.sea).font(.title2)
                Text("电脑互控").font(.title2.bold())
                if !link.enabled { AppVersionLabel() }
                Spacer()
                Toggle("登录后自动运行", isOn: Binding(get: { model.loginEnabled }, set: model.login))
                    .toggleStyle(.checkbox)
                Toggle("局域网互控", isOn: Binding(get: { link.enabled }, set: model.enable))
                    .toggleStyle(.switch).controlSize(.small)
            }
            if let problem = link.error ?? model.loginMessage {
                Text(problem).foregroundStyle(.orange).font(.callout)
            }
            if link.enabled {
                HStack(spacing: 6) {
                    Circle().fill(Color.sea).frame(width: 7, height: 7)
                    Text("本机").foregroundStyle(Color.soft)
                    Text(link.name).lineLimit(1).layoutPriority(-1).help(link.name)
                    Text("·  " + link.localID.prefix(8).uppercased()).monospaced().foregroundStyle(Color.soft).fixedSize()
                    AppVersionLabel().padding(.leading, 4)
                    Spacer()
                    Text("同网设备默认可控制和更新 MiTVCast").foregroundStyle(Color.soft)
                }.font(.callout)
                HStack(alignment: .top, spacing: 12) {
                    sidebar.frame(width: 226)
                    Group {
                        if let device = selected { detail(device) }
                        else { empty }
                    }
                    .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
                    .padding(18).background(Color.card, in: RoundedRectangle(cornerRadius: 14))
                }.frame(height: 354)
            } else {
                VStack(spacing: 14) {
                    Image(systemName: "network").font(.system(size: 40)).foregroundStyle(Color.sea)
                    Text("本机已隐藏").font(.title3.bold())
                    Text("开启后，同一局域网的设备默认能控制本机 MiTVCast 并请求更新。\n请只在可信家庭网络中开启。")
                        .multilineTextAlignment(.center).lineSpacing(5).foregroundStyle(Color.soft)
                    Button("开启局域网互控") { model.enable(true) }
                        .buttonStyle(KeyButton(primary: true, compact: true)).padding(.top, 5)
                }.frame(maxWidth: .infinity).frame(height: 295)
                    .background(Color.card, in: RoundedRectangle(cornerRadius: 14))
            }
            HStack {
                Text(model.updateMessage ?? (link.enabled ? "关窗后留在菜单栏。完全退出后，其他电脑无法唤起本机。" : "隐藏时暂停发现和控制，保留已有的设备限制。"))
                    .foregroundStyle(Color.soft).font(.callout).lineLimit(2)
                Spacer()
                Button("完成") { dismiss() }.keyboardShortcut(.defaultAction)
            }
        }
        .padding(22).frame(width: 744)
        .onAppear { model.refreshLogin() }
        .onChange(of: link.computers.map(\.id), initial: true) { _, ids in
            if selectedID == nil { selectedID = link.computers.first(where: { $0.address != nil })?.id }
            if let selectedID, !ids.contains(selectedID) { self.selectedID = nil }
        }
        .onChange(of: link.enabled) { _, enabled in
            if !enabled { selectedID = nil }
        }
    }

    private var sidebar: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack {
                Text("附近的电脑").font(.headline)
                Spacer()
                Button { link.discover() } label: { InlineIcon(symbol: "arrow.clockwise") }
                    .buttonStyle(.plain).help("重新搜索")
            }
            if link.computers.isEmpty {
                Text("正在搜索…").foregroundStyle(Color.soft).padding(.top, 8)
                Spacer()
            } else {
                ScrollView {
                    LazyVStack(spacing: 6) {
                        ForEach(link.computers) { device in
                            Button { selectedID = device.id } label: {
                                HStack(spacing: 9) {
                                    Image(systemName: device.platform == "Mac" ? "laptopcomputer" : "desktopcomputer")
                                        .foregroundStyle(device.id == selected?.id ? Color.sea : Color.soft)
                                    VStack(alignment: .leading, spacing: 4) {
                                        Text(device.name).fontWeight(.medium).lineLimit(1)
                                        Text(availability(device)).foregroundStyle(Color.soft).font(.caption)
                                    }
                                    Spacer(minLength: 0)
                                }.padding(10)
                                    .background(device.id == selected?.id ? Color.sea.opacity(0.13) : Color.white.opacity(0.03),
                                                in: RoundedRectangle(cornerRadius: 10))
                                    .contentShape(Rectangle())
                            }.buttonStyle(.plain)
                        }
                    }
                }
            }
        }.padding(12).background(Color.card, in: RoundedRectangle(cornerRadius: 14))
    }

    private func availability(_ device: PeerComputer) -> String {
        if device.address == nil { return "离线" }
        if device.canUpdate { return "在线 · 可控制和更新" }
        if device.canControl { return "在线 · 可控制" }
        return "在线 · 仅发现"
    }

    private var empty: some View {
        VStack(spacing: 12) {
            Image(systemName: "dot.radiowaves.left.and.right").font(.largeTitle).foregroundStyle(Color.sea)
            Text(link.computers.isEmpty ? "等待另一台电脑" : "从左侧选择电脑").font(.headline)
            Text("在同一局域网的另一台电脑上打开 MiTVCast 1.8.1 或更高版本。若始终未出现，请检查局域网互控设置和防火墙的 UDP 18768 权限。")
                .multilineTextAlignment(.center).lineSpacing(4).foregroundStyle(Color.soft)
        }.frame(maxWidth: .infinity, maxHeight: .infinity)
    }

    @ViewBuilder private func pinnedDetail(_ device: PeerComputer) -> some View {
        HStack(spacing: 16) {
            VStack(alignment: .leading, spacing: 6) {
                Text(verbatim: device.name).font(.title.bold()).foregroundStyle(.white)
                    .lineLimit(1).truncationMode(.middle).help(Text(verbatim: device.name))
                Text([device.platform, device.address == nil ? "离线" : "在线"]
                    .filter { !$0.isEmpty }.joined(separator: " · "))
                    .foregroundStyle(Color.soft)
            }
            Spacer(minLength: 0)
            if device.canControl && device.platform == "Windows" {
                desktop(device).fixedSize()
            }
        }
        if device.canControl {
            playback(device)
        } else {
            unavailable(device)
        }
        HStack(spacing: 22) {
            if device.canControl {
                Button { link.request(.status, from: device.id) } label: {
                    Label("查询状态", systemImage: "info.circle")
                }.disabled(link.waiting(device.id))
                Button { link.request(.show, from: device.id) } label: {
                    Label("唤起窗口", systemImage: "macwindow")
                }.disabled(link.waiting(device.id))
            }
            Spacer()
            Button { showsMore.toggle() } label: {
                HStack(spacing: 6) {
                    Text("更多")
                    Image(systemName: showsMore ? "chevron.up" : "chevron.down").font(.caption)
                }.contentShape(Rectangle())
            }
            .accessibilityValue(showsMore ? "已展开" : "已收起")
            .help("设备信息、更新和权限")
        }.buttonStyle(.plain).foregroundStyle(Color.soft)
        if device.canControl, let message = link.messages[device.id] {
            Text(verbatim: message).font(.callout).lineLimit(2).help(Text(verbatim: message))
        }
        if showsMore {
            Divider()
            VStack(alignment: .leading, spacing: 12) {
                identity(device)
                if device.canControl {
                    updates(device)
                    if !device.canUpdate {
                        Text("对方允许控制投屏，尚未允许更新。").font(.callout).foregroundStyle(Color.soft)
                    }
                }
                permissions(device)
            }
        }
    }

    private func detail(_ device: PeerComputer) -> some View {
        VStack(alignment: .leading, spacing: 9) {
            Text(verbatim: device.name).font(.headline).lineLimit(1)
                .truncationMode(.middle).help(Text(verbatim: device.name))
            identity(device)
            if device.canControl {
                VStack(spacing: 6) {
                    HStack {
                        action("查询状态", "info.circle", .status, device)
                        action("唤起窗口", "macwindow", .show, device)
                        if device.platform == "Windows" { desktop(device) }
                    }.disabled(link.waiting(device.id))
                    playback(device)
                    updates(device)
                }
                Text(link.messages[device.id] ?? (device.canUpdate ? "可以控制对方的 MiTVCast 并请求更新。" : "对方允许控制投屏，尚未允许更新。"))
                    .font(.callout).foregroundStyle(link.messages[device.id] == nil ? Color.soft : .white)
                    .lineLimit(2).help(link.messages[device.id] ?? "")
            } else {
                unavailable(device)
            }
            Spacer(minLength: 0)
            Divider()
            permissions(device)
        }
    }

    private func identity(_ device: PeerComputer) -> some View {
        Text([device.platform, device.address ?? "离线", "设备 " + device.id.prefix(8).uppercased()]
            .filter { !$0.isEmpty }.joined(separator: " · "))
            .foregroundStyle(Color.soft).font(deviceID == nil ? .caption : .callout).monospacedDigit()
            .textSelection(.enabled)
    }

    private func desktop(_ device: PeerComputer) -> some View {
        Button { model.showDesktop(device) } label: {
            Label("远程桌面", systemImage: "rectangle.on.rectangle")
                .frame(maxWidth: .infinity)
        }
        .buttonStyle(KeyButton(primary: true, compact: deviceID == nil))
        .disabled(model.updating || link.waiting(device.id))
        .help("需在 Windows 版 MiTVCast 1.9.0 或更高版本中单独开启桌面共享")
    }

    private func playback(_ device: PeerComputer) -> some View {
        HStack {
            action("投屏", "airplayvideo", .play, device)
            action("暂停", "pause.fill", .pause, device)
            action("继续", "play.fill", .resume, device)
            action("停止", "stop.fill", .stop, device)
        }.disabled(link.waiting(device.id))
    }

    private func updates(_ device: PeerComputer) -> some View {
        HStack {
            action("检查对方更新", "arrow.clockwise", .check, device)
            action("更新对方", "arrow.down.circle", .update, device).disabled(!device.canUpdate)
                .help(device.canUpdate ? "让对方自行从 GitHub 下载并更新" : "请在对方电脑上允许本机更新")
            if device.platform == "Windows" {
                Button { packageTarget = device } label: {
                    actionLabel("局域网传包", "shippingbox")
                }.buttonStyle(.plain)
                    .disabled(!device.canUpdate)
                    .opacity(device.canUpdate ? 1 : 0.4)
                    .help("从这台 Mac 发送本机签名构建的 ZIP，需要 Windows 版 MiTVCast 1.9.1 或更高版本")
            }
        }.disabled(model.updating || link.waiting(device.id))
    }

    @ViewBuilder private func unavailable(_ device: PeerComputer) -> some View {
        Label(device.address == nil ? "对方已离线" : "对方尚未允许控制",
              systemImage: device.address == nil ? "moon" : "lock")
            .font(.headline).padding(.top, 8)
        Text(device.address == nil ? "请确认电脑已唤醒、已登录并正在运行 MiTVCast。" :
             "要从本机操作对方，请在对方的「电脑互控」里选中「" + link.name + "」，允许本机控制。")
            .lineSpacing(4).foregroundStyle(Color.soft).fixedSize(horizontal: false, vertical: true)
    }

    @ViewBuilder private func permissions(_ device: PeerComputer) -> some View {
        Text("此设备在本机的权限").font(.callout.bold())
        HStack(spacing: 18) {
            Toggle("允许控制本机投屏", isOn: Binding(get: { device.allowsControl },
                    set: { link.setControl($0, for: device.id) }))
                .disabled(device.address == nil && !device.allowsControl)
            Toggle("允许更新本机 MiTVCast", isOn: Binding(get: { device.allowsUpdates },
                    set: { link.setUpdates($0, for: device.id) }))
                .disabled(!device.allowsControl || (device.address == nil && !device.allowsUpdates))
        }.toggleStyle(.checkbox)
        Text("限制只针对当前设备标识。在公共网络请关闭局域网互控。")
            .font(.caption).foregroundStyle(Color.soft).fixedSize(horizontal: false, vertical: true)
    }

    private func action(_ title: String, _ symbol: String, _ op: PeerCommand, _ device: PeerComputer) -> some View {
        Button {
            if op == .update { confirmation = device }
            else { link.request(op, from: device.id) }
        } label: { actionLabel(title, symbol) }
        .buttonStyle(.plain)
        .opacity(op == .update && !device.canUpdate ? 0.4 : 1)
    }

    private var actionHeight: CGFloat { deviceID == nil ? 36 : 38 }

    private func actionLabel(_ title: String, _ symbol: String) -> some View {
        HStack(spacing: 5) {
            Image(systemName: symbol).font(.system(size: 12))
            Text(title).lineLimit(1)
        }.frame(maxWidth: .infinity).frame(height: actionHeight)
            .foregroundStyle(.white)
            .background(Color.white.opacity(0.085), in: RoundedRectangle(cornerRadius: 8))
            .contentShape(Rectangle())
    }
}

private struct WindowsTransferPanel: View {
    let model: ComputerControl
    let device: PeerComputer
    @Environment(\.dismiss) private var dismiss
    @State private var selecting = false
    @State private var file: URL?
    @State private var job: Task<Void, Never>?
    @State private var progress: Double?
    @State private var message = ""
    @State private var finished = false

    var body: some View {
        VStack(alignment: .leading, spacing: 16) {
            Label("局域网传包", systemImage: "shippingbox").font(.title2.bold())
            VStack(alignment: .leading, spacing: 6) {
                Text(device.name).font(.headline).lineLimit(1)
                Text("Windows · " + (device.address ?? "离线") + " · ID " + device.id.uppercased())
                    .font(.caption.monospaced()).foregroundStyle(Color.soft)
                Text("请核对接收电脑的 ID。传包需要 Windows 版 MiTVCast 1.9.1 或更高版本，旧版请使用「更新对方」。")
                    .font(.callout).foregroundStyle(Color.soft)
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            .padding(14).background(Color.card, in: RoundedRectangle(cornerRadius: 12))

            if job == nil && !finished {
                HStack {
                    Button("选择 ZIP…") { selecting = true }
                    Text(file?.lastPathComponent ?? "本机签名构建的 Windows 完整版 ZIP")
                        .lineLimit(1).truncationMode(.middle).foregroundStyle(Color.soft)
                }
                Text("将同名的 .zip.sig 签名文件放在 ZIP 旁边。两台电脑会独立校验签名和文件内容，全程走局域网，无需上传 GitHub。Windows 安装更高版本后会重启 MiTVCast。")
                    .foregroundStyle(Color.soft).font(.callout)
            }
            if job != nil {
                if let progress { ProgressView(value: progress) }
                else { ProgressView().controlSize(.small) }
            }
            if !message.isEmpty {
                Text(message).font(.callout).foregroundStyle(job == nil && !finished ? Color.orange : .sea)
                    .lineLimit(4).help(message)
            }
            HStack {
                Spacer()
                if let job {
                    Button("取消传包") { job.cancel() }.buttonStyle(KeyButton(compact: true))
                } else {
                    Button(finished ? "完成" : "取消") { dismiss() }.buttonStyle(KeyButton(compact: true))
                    if !finished {
                        Button("发送并更新") { send() }
                            .buttonStyle(KeyButton(primary: true, compact: true))
                            .disabled(model.updating || file == nil)
                    }
                }
            }
        }
        .padding(22).frame(width: 516).background(Color.base).tint(Color.sea)
        .interactiveDismissDisabled(job != nil)
        .onDisappear { job?.cancel() }
        .fileImporter(isPresented: $selecting, allowedContentTypes: [.zip]) { result in
            do { file = try result.get(); message = "" }
            catch { message = "无法选择该文件，请重新选择。" }
        }
    }

    private func send() {
        guard job == nil, let source = file else { return }
        progress = nil
        message = ""
        job = Task { @MainActor in
            defer { job = nil }
            do {
                let reply = try await model.transferWindowsUpdate(to: device, local: source) { status, fraction in
                    message = status
                    progress = fraction
                }
                message = reply
                finished = true
            } catch {
                if Task.isCancelled {
                    message = "已取消本机传输。若对方已收到完整安装包，请用「查询状态」确认结果。"
                } else { message = error.localizedDescription }
            }
        }
    }
}
