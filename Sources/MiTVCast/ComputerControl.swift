import AppKit
import CastCore
import Observation
import ServiceManagement

@MainActor @Observable
final class ComputerControl {
    let link = PeerControl()
    var loginEnabled = false
    var loginMessage: String?
    var desktopNotice: String?
    var updateMessage: String?
    private(set) var updating = false
    @ObservationIgnored private var lastCheck: Date?
    @ObservationIgnored private var checkMessage: String?
    @ObservationIgnored private var lastUpdate: Date?
    @ObservationIgnored private var lastReveal: Date?
    @ObservationIgnored weak var owner: CastController?
    @ObservationIgnored var revealWindow: (() -> Void)?
    @ObservationIgnored private var desktop: DesktopWindow?

    func showDesktop(_ target: PeerComputer, connect: Bool = false) {
        guard !updating else { return }
        if let desktop {
            if desktop.matches(target) {
                desktop.show(connect: connect)
                return
            }
            guard !desktop.isBusy else {
                desktopNotice = "另一台电脑的远程桌面仍在使用。请先断开，再连接这台电脑。"
                return
            }
            desktop.close()
        }
        let window = DesktopWindow(device: target, link: link) { [weak self] in self?.desktop = nil }
        desktop = window
        window.show(connect: connect)
    }
    @ObservationIgnored private let defaults: UserDefaults
    @ObservationIgnored private var restoring: Task<Void, Never>?
    private static let preference = "MiTVCast.peerControl.enabled"

    init(defaults: UserDefaults) {
        self.defaults = defaults
        defaults.register(defaults: [Self.preference: true])
        link.handler = { [weak self] op, sender in
            guard let self else { throw PeerFailure("互控已关闭。") }
            return try await self.handle(op, from: sender)
        }
    }

    func restore() {
        guard defaults.bool(forKey: Self.preference), !link.enabled, restoring == nil else { return }
        restoring = Task { [weak self] in
            defer { self?.restoring = nil }
            // During an upgrade the previous process may briefly still own the port.
            for _ in 0..<6 {
                guard let self, !Task.isCancelled, self.defaults.bool(forKey: Self.preference) else { return }
                self.link.start()
                if self.link.enabled {
                    self.owner?.sharing.resume()
                    self.owner?.updateVodShare()
                    return
                }
                try? await Task.sleep(for: .seconds(1))
            }
        }
    }

    func enable(_ enabled: Bool) {
        restoring?.cancel()
        if enabled {
            link.start()
            if link.enabled {
                defaults.set(true, forKey: Self.preference)
                owner?.sharing.resume()
            }
        } else {
            defaults.set(false, forKey: Self.preference)
            desktop?.close()
            owner?.sharing.pause()
            owner?.library.disconnect()
            link.stop()
        }
        owner?.updateVodShare()
    }

    func refreshLogin() {
        let status = SMAppService.mainApp.status
        loginEnabled = status == .enabled || status == .requiresApproval
        loginMessage = status == .requiresApproval ? "请前往「系统设置 → 通用 → 登录项」允许 MiTVCast 运行。" : nil
    }

    func login(_ enable: Bool) {
        do {
            if enable { try SMAppService.mainApp.register() }
            else { try SMAppService.mainApp.unregister() }
            refreshLogin()
        } catch {
            refreshLogin()
            loginMessage = "无法更改登录项，请把应用放入「应用程序」并在系统设置中检查权限。"
        }
    }

    func reveal() {
        revealWindow?()
        NSApp.unhide(nil)
        NSApp.activate(ignoringOtherApps: true)
        if let window = NSApp.windows.first(where: { $0.title == "MiTVCast" }) {
            window.deminiaturize(nil)
            window.makeKeyAndOrderFront(nil)
        }
    }

    private func canRestart(_ sender: String) -> Bool {
        guard let owner else { return false }
        return desktop == nil && link.allowsUpdate(from: sender) && !owner.active && !owner.busy && !owner.checkingAudio
    }

    func transferWindowsUpdate(to device: PeerComputer, local: URL,
                               report: @MainActor (String, Double?) -> Void) async throws -> String {
        guard !updating, !link.waiting(device.id) else { throw PeerFailure("正在处理另一项操作，请稍后再试。") }
        guard desktop == nil, let owner, !owner.active, !owner.busy, !owner.checkingAudio else {
            throw PeerFailure("请先结束投屏、关闭远程桌面，并等待正在进行的操作完成。")
        }
        guard link.enabled, device.platform == "Windows", device.canUpdate, device.address != nil,
              link.computers.contains(where: { $0.id == device.id && $0.name == device.name &&
                  $0.platform == device.platform && $0.address == device.address && $0.canUpdate }) else {
            throw PeerFailure("目标电脑已离线、地址已变化或更新权限已关闭。请重新选择。")
        }
        // Block local, library and incoming playback requests until the sender
        // has stopped serving the verified archive and removed its private copy.
        owner.busy = true
        updating = true
        defer {
            owner.busy = false
            updating = false
        }
        return try await PeerUpdater.sendWindowsPackage(to: device, local: local, link: link, report: report)
    }

    private func handle(_ op: PeerCommand, from sender: String) async throws -> String {
        guard let owner, link.enabled else { throw PeerFailure("互控已关闭。") }
        switch op {
        case .show:
            if lastReveal.map({ Date().timeIntervalSince($0) >= 3 }) ?? true {
                lastReveal = Date()
                reveal()
            }
            return "已显示 MiTVCast 窗口"
        case .status:
            let state = owner.active ? owner.summary : "未投屏"
            return ["Mac " + AppVersion.description, state, updateMessage].compactMap { $0 }.joined(separator: " · ")
        case .check:
            if updating { return updateMessage ?? "正在更新" }
            if let lastCheck, (0..<60).contains(Date().timeIntervalSince(lastCheck)) {
                return checkMessage ?? "正在检查更新"
            }
            lastCheck = Date()
            checkMessage = nil
            do {
                let version = try await PeerUpdater.check()
                let result = version.map { "可更新至 " + $0 } ?? "暂无更高的正式版"
                checkMessage = result
                return result
            } catch {
                checkMessage = "检查失败，请确认对方可以连接 GitHub。"
                throw PeerFailure("检查失败，请确认对方可以连接 GitHub。")
            }
        case .update:
            guard canRestart(sender) else { throw PeerFailure("请先结束投屏或关闭远程桌面，并确认更新授权。") }
            if let lastUpdate, (0..<60).contains(Date().timeIntervalSince(lastUpdate)) {
                return updateMessage ?? "请稍后再试。"
            }
            if !updating {
                lastUpdate = Date()
                updating = true
                updateMessage = "正在检查并下载更新"
                Task { [weak self] in
                    guard let self else { return }
                    defer { self.updating = false }
                    do {
                        self.updateMessage = try await PeerUpdater.install { [weak self] in
                            self?.canRestart(sender) == true
                        }
                    } catch {
                        self.updateMessage = "更新失败，请检查网络、授权和应用目录权限。"
                        self.owner?.warning = "更新失败。" + error.localizedDescription
                    }
                }
            }
            return updateMessage ?? "正在更新"
        default:
            guard !updating else { throw PeerFailure("更新中，请稍后再试。") }
            return try await owner.controlPlayback(op)
        }
    }
}
