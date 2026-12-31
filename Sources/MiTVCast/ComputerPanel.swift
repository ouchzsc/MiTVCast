import SwiftUI
import CastCore

struct ComputerPanel: View {
    let model: ComputerControl
    @Environment(\.dismiss) private var dismiss
    @State private var selectedID: String?
    @State private var confirmation: PeerComputer?
    private var link: PeerControl { model.link }
    private var selected: PeerComputer? {
        link.computers.first(where: { $0.id == selectedID })
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 15) {
            HStack(spacing: 10) {
                Image(systemName: "desktopcomputer.and.macbook").foregroundStyle(Color.sea).font(.title2)
                Text("电脑互控").font(.title2.bold())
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
                    Text(link.name).lineLimit(1)
                    Text("·  " + link.localID.prefix(8).uppercased()).monospaced().foregroundStyle(Color.soft)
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
        .padding(22).frame(width: 744).background(Color.base).tint(Color.sea)
        .onAppear { model.refreshLogin(); link.discover() }
        .onChange(of: link.computers.map(\.id), initial: true) { _, ids in
            if selectedID == nil { selectedID = link.computers.first(where: { $0.address != nil })?.id }
            if let selectedID, !ids.contains(selectedID) { self.selectedID = nil }
        }
        .onChange(of: link.enabled) { _, enabled in
            if !enabled { selectedID = nil }
        }
        .alert("更新对方的 MiTVCast？",
               isPresented: Binding(get: { confirmation != nil }, set: { if !$0 { confirmation = nil } }),
               presenting: confirmation) { device in
            Button("请求更新") { link.request(.update, from: device.id) }
            Button("取消", role: .cancel) {}
        } message: { device in
            Text("「" + device.name + "」将自行检查、校验并安装 GitHub 正式版。有新版本时会重启对方的 MiTVCast。")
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

    private func detail(_ device: PeerComputer) -> some View {
        VStack(alignment: .leading, spacing: 9) {
            Text(device.name).font(.headline).lineLimit(1)
            Text([device.platform, device.address ?? "离线", "设备 " + device.id.prefix(8).uppercased()]
                .filter { !$0.isEmpty }.joined(separator: " · "))
                .foregroundStyle(Color.soft).font(.caption).monospacedDigit()
            if device.canControl {
                VStack(spacing: 6) {
                    HStack {
                        action("查询状态", "info.circle", .status, device)
                        action("唤起窗口", "macwindow", .show, device)
                        if device.platform == "Windows" {
                            Button {
                                model.showDesktop(device)
                            } label: {
                                Label("远程桌面", systemImage: "rectangle.on.rectangle")
                                    .font(.system(size: 13, weight: .medium))
                                    .frame(maxWidth: .infinity).frame(height: 32)
                                    .foregroundStyle(Color.ink)
                                    .background(Color.sea, in: RoundedRectangle(cornerRadius: 8))
                            }
                            .buttonStyle(.plain)
                            .disabled(model.updating)
                            .help("需在 Windows 版 MiTVCast 1.9.0 或更高版本中单独开启桌面共享")
                        }
                    }
                    HStack {
                        action("投屏", "airplayvideo", .play, device)
                        action("暂停", "pause.fill", .pause, device)
                        action("继续", "play.fill", .resume, device)
                        action("停止", "stop.fill", .stop, device)
                    }
                    HStack {
                        action("检查对方更新", "arrow.clockwise", .check, device)
                        action("更新对方", "arrow.down.circle", .update, device).disabled(!device.canUpdate)
                            .help(device.canUpdate ? "请求安装正式版" : "请在对方电脑上允许本机更新")
                    }
                }.disabled(link.waiting(device.id))
                Text(link.messages[device.id] ?? (device.canUpdate ? "可以控制对方的 MiTVCast 并请求更新。" : "对方允许控制投屏，尚未允许更新。"))
                    .font(.callout).foregroundStyle(Color.sea).lineLimit(2)
                    .help(link.messages[device.id] ?? "")
            } else {
                Label(device.address == nil ? "对方已离线" : "已发现这台电脑",
                      systemImage: device.address == nil ? "moon" : "checkmark.circle")
                    .foregroundStyle(Color.sea).font(.headline).padding(.top, 12)
                Text(device.address == nil ? "请确认电脑已唤醒、已登录并正在运行 MiTVCast。" :
                     "要从本机操作对方，请在对方的「电脑互控」里选中「" + link.name + "」，允许本机控制。")
                    .lineSpacing(4).foregroundStyle(Color.soft).fixedSize(horizontal: false, vertical: true)
            }
            Spacer(minLength: 0)
            Divider()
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
    }

    private func action(_ title: String, _ symbol: String, _ op: PeerCommand, _ device: PeerComputer) -> some View {
        Button {
            if op == .update { confirmation = device }
            else { link.request(op, from: device.id) }
        } label: {
            HStack(spacing: 5) {
                Image(systemName: symbol).font(.system(size: 12))
                Text(title).lineLimit(1)
            }.frame(maxWidth: .infinity).frame(height: 32)
                .foregroundStyle(op == .update ? Color.sea : .white)
                .background(Color.white.opacity(0.085), in: RoundedRectangle(cornerRadius: 8))
                .contentShape(Rectangle())
        }.buttonStyle(.plain)
        .opacity(op == .update && !device.canUpdate ? 0.4 : 1)
    }
}
