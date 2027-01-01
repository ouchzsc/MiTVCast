import CastCore
import SwiftUI
import UniformTypeIdentifiers

enum SettingsDialog {
    case sharing
    case television
    case confirmShare(URL)
    case disableLink
    case error(String)
}

struct DeviceSettings: View {
    let model: CastController
    let setLink: (Bool) -> Void
    let televisionSettings: () -> Void
    let advanced: () -> Void
    @Binding var dialog: SettingsDialog?

    private var link: PeerControl { model.computers.link }
    private var summary: String {
        let computer = model.library.root?.lastPathComponent
        let television = model.sharing.root?.lastPathComponent
        let pause = link.enabled ? "" : "互联已关闭，共享已暂停。"
        switch (computer, television) {
        case let (.some(name), .some(_)) where model.library.root == model.sharing.root:
            return pause + "「\(name)」已设为电脑和电视的共享文件夹。"
        case let (.some(name), .some(tv)):
            return pause + "电脑共享「\(name)」，电视共享「\(tv)」。"
        case let (.some(name), nil):
            return link.enabled ? "正在共享「\(name)」，已允许的电脑可以浏览和播放。" : pause + "电脑共享「\(name)」。"
        case let (nil, .some(name)):
            return pause + "「\(name)」仅共享给指定电视，其他电脑还不能浏览。"
        case (nil, nil):
            return "选择一个文件夹，让其他设备浏览和播放里面的视频。"
        }
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            row("共享视频", summary) {
                if model.library.root == nil && model.sharing.root == nil {
                    FolderButton("选择文件夹", dialog: $dialog)
                } else {
                    Button("管理共享") { dialog = .sharing }
                }
            }
            row("局域网互联", "仅在信任的网络开启，其他设备可以发现这台电脑。") {
                Toggle("局域网互联", isOn: Binding(get: { link.enabled }, set: { value in
                    if value { setLink(true) } else { dialog = .disableLink }
                }))
                .disabled(model.computers.updating)
            }
            if let error = link.error {
                Text(verbatim: error).foregroundStyle(Color.sea).padding(.top, 12)
            }
            HStack(spacing: 22) {
                Button("电视共享", action: televisionSettings)
                Button("更多设置", action: advanced)
                Spacer()
                AppVersionLabel()
            }
            .font(.system(size: 13))
            .foregroundStyle(Color.soft)
            .buttonStyle(.plain)
            .padding(.vertical, 18)
        }
        .padding(.bottom, 15)
    }

    private func row<Control: View>(_ title: String, _ detail: String,
                                    @ViewBuilder control: () -> Control) -> some View {
        HStack(spacing: 18) {
            VStack(alignment: .leading, spacing: 5) {
                Text(verbatim: title).font(.system(size: 16, weight: .semibold))
                Text(verbatim: detail).font(.system(size: 13.5)).foregroundStyle(Color.soft)
                    .lineSpacing(4).lineLimit(2).truncationMode(.middle).help(detail)
            }
            Spacer(minLength: 0)
            control().fixedSize()
        }
        .frame(minHeight: 89)
        .overlay(alignment: .bottom) { Divider() }
        .buttonStyle(KeyButton(compact: true))
        .toggleStyle(DeviceSwitchStyle()).labelsHidden()
    }
}

private struct FolderButton: View {
    let title: String
    @Binding var dialog: SettingsDialog?
    @State private var choosing = false

    init(_ title: String, dialog: Binding<SettingsDialog?>) {
        self.title = title
        _dialog = dialog
    }

    var body: some View {
        Button(title) { choosing = true }
            .fileImporter(isPresented: $choosing, allowedContentTypes: [.folder]) { result in
                switch result {
                case .success(let folder): dialog = .confirmShare(folder)
                case .failure(let error): dialog = .error(error.localizedDescription)
                }
            }
    }
}

struct SettingsPopup: View {
    let model: CastController
    let setLink: (Bool) -> Void
    @Binding var dialog: SettingsDialog?

    private func close() { dialog = nil }

    var body: some View {
        switch dialog {
        case .sharing:
            PagePanel("管理共享", close: close) { sharing }
        case .television:
            PagePanel("电视共享", close: close) { television }
        case .confirmShare(let url):
            PagePanel("共享给局域网电脑？", close: close) {
                folder(url)
                SettingsText("同一局域网内允许控制本机的电脑可以浏览这个文件夹和子文件夹，播放视频或投到电视。新电脑默认允许，可在设备详情中关闭。")
                if model.library.root != nil {
                    SettingsText("这会替换原来的电脑共享文件夹。电视共享设置保持不变。")
                }
                actions("共享此文件夹") {
                    do {
                        try model.library.share(url)
                        close()
                    } catch {
                        dialog = .error(error.localizedDescription)
                    }
                }
            }
        case .disableLink:
            PagePanel("关闭局域网互联？", close: close) {
                SettingsText("附近设备将无法找到这台电脑，视频共享会暂停，远程桌面也会断开。重新开启后会恢复共享设置。")
                actions("关闭互联") {
                    setLink(false)
                    close()
                }
                .disabled(model.computers.updating)
            }
        case .error(let message):
            PagePanel("无法共享文件夹", close: close) {
                SettingsText(message)
                Button("重新选择") { dialog = .sharing }.buttonStyle(KeyButton(compact: true))
            }
        case nil:
            EmptyView()
        }
    }

    @ViewBuilder private var television: some View {
        let share = model.sharing
        let targets = model.televisions.compactMap { $0.services.first(where: { $0.isReceiver }) }
        if let root = share.root {
            folder(root)
            let name = targets.first(where: { $0.ip == share.ip })?.name ?? share.ip
            SettingsText(name + "  ·  " + share.status)
            Button("停止电视共享") {
                close()
                Task { await model.stopSharing() }
            }.buttonStyle(KeyButton(compact: true)).disabled(model.busy)
            Divider()
        }
        if !model.computers.link.enabled {
            SettingsText("开启局域网互联后，可以选择要共享给电视的文件夹。")
        } else if targets.isEmpty {
            SettingsText("请在同一网络的电视上打开 MiTVCast，然后重新搜索。")
            Button("重新搜索") { model.refreshDevices() }
                .buttonStyle(KeyButton(compact: true)).disabled(model.searching || model.active)
        } else {
            SettingsText("选择电视，再选择供这台电视浏览的文件夹。电脑共享设置保持不变。")
            ForEach(targets) { tv in
                Button {
                    close()
                    DispatchQueue.main.async { share.choose(for: tv) }
                } label: {
                    HStack(spacing: 10) {
                        Image(systemName: "tv")
                        Text(verbatim: tv.name).lineLimit(1).truncationMode(.middle)
                        Spacer()
                        Text(share.root == nil ? "选择文件夹" : "重新选择").foregroundStyle(Color.soft)
                        Image(systemName: "chevron.right")
                    }.frame(minHeight: 34).contentShape(Rectangle())
                }.buttonStyle(.plain).disabled(model.active || model.busy)
            }
        }
    }

    @ViewBuilder private var sharing: some View {
        if let current = model.library.root {
            folder(current)
            SettingsText("停止后，其他电脑将无法再浏览这个文件夹。电视共享设置保持不变。")
        } else {
            SettingsText(model.sharing.root == nil ? "选择一个文件夹，供其他电脑浏览和播放里面的视频。" : "还没有向电脑共享视频。你可以沿用电视共享的文件夹，也可以另选一个。")
        }
        if let tv = model.sharing.root, tv != model.library.root {
            Divider()
            Text("电视共享").font(.system(size: 14, weight: .semibold))
            folder(tv)
            Button("将这个文件夹也共享给电脑…") { dialog = .confirmShare(tv) }
                .buttonStyle(KeyButton(compact: true))
        }
        HStack(spacing: 8) {
            Spacer(minLength: 0)
            FolderButton(model.library.root == nil && model.sharing.root == nil ? "选择文件夹" : "另选文件夹",
                         dialog: $dialog)
            if model.library.root != nil {
                Button("停止电脑共享") {
                    model.library.stop()
                    close()
                }
                .buttonStyle(KeyButton(primary: true, compact: true))
            }
        }
        .buttonStyle(KeyButton(compact: true))
        .padding(.top, 9)
    }

    private func folder(_ url: URL) -> some View {
        HStack(spacing: 11) {
            Image(systemName: "folder").font(.system(size: 20))
            VStack(alignment: .leading, spacing: 3) {
                Text(verbatim: url.lastPathComponent).font(.system(size: 15, weight: .semibold))
                    .lineLimit(1).truncationMode(.middle)
                Text(verbatim: url.path).font(.system(size: 12)).foregroundStyle(Color.soft)
                    .lineLimit(2).truncationMode(.middle)
            }
        }
        .help(url.path)
    }

    private func actions(_ label: String, confirm: @escaping () -> Void) -> some View {
        HStack(spacing: 8) {
            Spacer(minLength: 0)
            Button("取消", action: close).buttonStyle(KeyButton(compact: true))
            Button(label, action: confirm).buttonStyle(KeyButton(primary: true, compact: true))
        }
        .padding(.top, 9)
    }
}

struct DeviceHelp: View {
    let close: () -> Void
    let search: () -> Void
    let addTV: () -> Void

    var body: some View {
        PagePanel("找不到设备？", close: close) {
            SettingsText("确认电脑和电视都已连接到同一个局域网，并在每台设备上打开 MiTVCast。")
            SettingsText("如果仍然找不到，请检查应用的本地网络访问权限和设备的互联设置。")
            Button("手动添加电视…", action: addTV)
                .font(.system(size: 14)).buttonStyle(.plain).foregroundStyle(Color.sea)
            HStack(spacing: 8) {
                Spacer()
                Button("取消", action: close).buttonStyle(KeyButton(compact: true))
                Button("重新搜索", action: search).buttonStyle(KeyButton(primary: true, compact: true))
            }
            .padding(.top, 9)
        }
    }
}

struct DeviceDetails: View {
    let model: CastController
    let peer: PeerComputer?
    let close: () -> Void
    let advanced: () -> Void
    let settings: () -> Void
    private var link: PeerControl { model.computers.link }

    var body: some View {
        PagePanel(peer?.name ?? link.name, close: close) {
            if let peer {
                if let device = link.computers.first(where: { $0.id == peer.id }) {
                    permissions(device)
                } else {
                    SettingsText("这台电脑已离线。请在它重新上线后查看设备权限。")
                }
            } else {
                SettingsText("macOS　·　MiTVCast " + AppVersion.description)
                Button("管理本机共享", action: settings).buttonStyle(KeyButton(compact: true))
            }
        }
    }

    @ViewBuilder private func permissions(_ device: PeerComputer) -> some View {
        SettingsText(description(device))
            .task(id: device.id) {
                if device.address != nil, device.canControl, !link.waiting(device.id), !model.computers.updating {
                    link.request(.status, from: device.id)
                }
            }
        Divider()
        Text("对方在本机的权限").font(.system(size: 16, weight: .semibold))
        VStack(spacing: 0) {
            permission("允许控制播放和访问共享视频", isOn: Binding(get: { device.allowsControl },
                set: { link.setControl($0, for: device.id) }))
                .disabled(device.address == nil && !device.allowsControl)
                .padding(.vertical, 11)
            if device.allowsControl {
                Divider()
                permission("允许请求更新 MiTVCast", isOn: Binding(get: { device.allowsUpdates },
                    set: { link.setUpdates($0, for: device.id) }))
                    .disabled(device.address == nil && !device.allowsUpdates)
                    .padding(.vertical, 11)
            }
        }
        .font(.system(size: 14)).toggleStyle(DeviceSwitchStyle())
        .disabled(!link.enabled)
        SettingsText("只对本机已向电脑共享的文件夹生效，不含桌面访问权限。")
        if let error = link.error { Text(verbatim: error).foregroundStyle(Color.sea) }
        Button("更多操作…", action: advanced).buttonStyle(KeyButton(compact: true))
    }

    private func permission(_ title: String, isOn: Binding<Bool>) -> some View {
        HStack {
            Text(verbatim: title)
            Spacer()
            Toggle(title, isOn: isOn).labelsHidden()
        }
    }

    private func description(_ device: PeerComputer) -> String {
        let platform = device.platform == "Mac" ? "macOS" : device.platform
        guard device.address != nil else { return platform + "　·　已离线" }
        // Peer advertisements don't carry a version. Never substitute the local build number.
        if device.canControl, let reply = link.messages[device.id] {
            let parts = reply.components(separatedBy: " · ")
            let fields = parts[0].split(separator: " ")
            if parts.count >= 2, fields.count == 2, fields[0] == device.platform,
               fields[1].split(separator: ".").count == 3,
               fields[1].allSatisfy({ $0.isNumber || $0 == "." }) {
                return platform + "　·　MiTVCast " + fields[1]
            }
        }
        return platform + "　·　在线"
    }
}

private struct SettingsText: View {
    let value: String

    init(_ value: String) { self.value = value }

    var body: some View {
        Text(verbatim: value)
            .font(.system(size: 14)).foregroundStyle(Color.soft)
            .lineSpacing(5).fixedSize(horizontal: false, vertical: true)
    }
}

private struct DeviceSwitchStyle: ToggleStyle {
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    func makeBody(configuration: Configuration) -> some View {
        Button { configuration.isOn.toggle() } label: {
            Capsule()
                .fill(configuration.isOn ? Color.actionRed : Color(white: 0.40))
                .frame(width: 38, height: 23)
                .overlay(alignment: configuration.isOn ? .trailing : .leading) {
                    Circle().fill(.white).frame(width: 17, height: 17)
                        .shadow(color: .black.opacity(0.14), radius: 1, y: 1)
                        .padding(3)
                }
                .animation(reduceMotion ? nil : .easeOut(duration: 0.13), value: configuration.isOn)
                .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .accessibilityRepresentation {
            Toggle(isOn: configuration.$isOn) { configuration.label }.toggleStyle(.switch)
        }
    }
}
