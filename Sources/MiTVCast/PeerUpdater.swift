import AppKit
import CastCore

@MainActor
enum PeerUpdater {
    private static var installing = false
    private static let session: URLSession = {
        let config = URLSessionConfiguration.ephemeral
        config.timeoutIntervalForRequest = 20
        config.timeoutIntervalForResource = 180
        config.httpAdditionalHeaders = ["User-Agent": "MiTVCast-Mac"]
        return URLSession(configuration: config, delegate: ReleaseDownloads(), delegateQueue: nil)
    }()

    private static func latest() async throws -> PeerRelease? {
        guard let version = AppVersion.number
        else { throw Problem("请使用已打包的 MiTVCast.app 检查更新。") }
        let (data, response) = try await session.data(from: PeerRelease.endpoint)
        guard (response as? HTTPURLResponse)?.statusCode == 200, response.url == PeerRelease.endpoint
        else { throw Problem("暂时无法从 GitHub 查询正式版，请稍后重试。") }
        return try PeerRelease.select(data, current: version)
    }

    static func check() async throws -> String? { try await latest()?.version }

    static func sendWindowsPackage(to device: PeerComputer, local: URL, link: PeerControl,
                                   report: @MainActor (String, Double?) -> Void) async throws -> String {
        guard !installing else { throw Problem("已有更新正在进行。") }
        installing = true
        defer { installing = false }
        report("正在核对本机构建签名和 ZIP 的 SHA-256…", nil)
        try Task.checkCancellation()
        let manager = FileManager.default
        let folder = manager.temporaryDirectory.appending(path: "MiTVCast-Transfer-" + UUID().uuidString)
        try manager.createDirectory(at: folder, withIntermediateDirectories: false,
                                    attributes: [.posixPermissions: 0o700])
        let notifications = NotificationCenter.default
        let observer = notifications.addObserver(forName: NSApplication.willTerminateNotification,
                                                 object: nil, queue: .main) { _ in
            try? FileManager.default.removeItem(at: folder)
        }
        defer {
            notifications.removeObserver(observer)
            try? manager.removeItem(at: folder)
        }

        let scoped = local.startAccessingSecurityScopedResource()
        defer { if scoped { local.stopAccessingSecurityScopedResource() } }
        let (release, copy) = try await LANRelease.snapshotWindowsPackage(local, in: folder)
        try Task.checkCancellation()
        report("正在等待 Windows 接收 \(release.version) 完整版…", nil)
        return try await link.transferUpdate(copy, release: release, to: device) { fraction in
            let progress = min(1, max(0, fraction))
            if progress >= 1 { report("文件已发送，正在等待 Windows 校验并确认…", nil) }
            else { report("正在发送 \(release.version) 完整版（\(Int(progress * 100))%）", progress) }
        }
    }

    static func install(canRestart: @escaping @MainActor () -> Bool) async throws -> String {
        guard !installing else { throw Problem("已在更新 MiTVCast。") }
        guard canRestart() else { throw Problem("正在投屏或未授权，请稍后重试。") }
        installing = true
        defer { installing = false }
        guard let release = try await latest() else { return "已是最新正式版" }
        let manager = FileManager.default
        let current = Bundle.main.bundleURL
        let parent = current.deletingLastPathComponent()
        guard current.pathExtension == "app", Bundle.main.bundleIdentifier == "local.mitvcast.MiTVCast",
              (try current.resourceValues(forKeys: [.isSymbolicLinkKey])).isSymbolicLink == false,
              manager.isWritableFile(atPath: parent.path),
              let permissions = try manager.attributesOfItem(atPath: parent.path)[.posixPermissions] as? NSNumber,
              permissions.intValue & 0o002 == 0
        else { throw Problem("请将 MiTVCast.app 移到个人可写的「应用程序」目录后再更新。") }
        let original = try current.resourceValues(forKeys: [.fileResourceIdentifierKey]).fileResourceIdentifier
        let backup = parent.appendingPathComponent("MiTVCast 备份 " + UUID().uuidString.prefix(8), isDirectory: true)
        try manager.createDirectory(at: backup, withIntermediateDirectories: false, attributes: [.posixPermissions: 0o700])
        var swapped = false
        defer { if !swapped { try? manager.removeItem(at: backup) } }
        let staged: URL
        do {
            let (file, response) = try await session.download(from: release.url)
            defer { try? manager.removeItem(at: file) }
            guard (response as? HTTPURLResponse)?.statusCode == 200 else { throw Problem("下载 Mac 版失败。") }
            staged = try await Task.detached(priority: .utility) {
                try release.stage(package: file, in: backup)
            }.value
        }
        try Task.checkCancellation()
        guard canRestart(), let original, let observed = try current.resourceValues(
            forKeys: [.fileResourceIdentifierKey]).fileResourceIdentifier, original.isEqual(observed)
        else { throw Problem("状态已变化，已取消更新。") }

        // Both directories reside on the same volume. A failed swap changes neither.
        guard renamex_np(current.path, staged.path, UInt32(RENAME_SWAP)) == 0 else {
            throw Problem("无法原地替换 MiTVCast.app，请确认应用目录可写。")
        }
        swapped = true
        let settings = NSWorkspace.OpenConfiguration()
        settings.createsNewApplicationInstance = true
        do {
            let app = try await NSWorkspace.shared.openApplication(at: current, configuration: settings)
            // Keep the caller's updating gate closed until launch has settled.
            try? await Task.sleep(for: .milliseconds(1200))
            guard app.processIdentifier != ProcessInfo.processInfo.processIdentifier, !app.isTerminated
            else { throw Problem("未能启动新版本。") }
        } catch {
            swapped = renamex_np(current.path, staged.path, UInt32(RENAME_SWAP)) != 0
            throw Problem(swapped ? "启动未成功，请从应用旁的备份目录恢复。" : "启动未成功，已恢复旧版本。")
        }
        if canRestart() { NSApp.terminate(nil) }
        return "已启动 MiTVCast \(release.version)，旧版保存在应用旁的备份目录"
    }

    private struct Problem: LocalizedError {
        let errorDescription: String?
        init(_ text: String) { errorDescription = text }
    }
}

private final class ReleaseDownloads: NSObject, URLSessionTaskDelegate {
    func urlSession(_ session: URLSession, task: URLSessionTask,
                    willPerformHTTPRedirection response: HTTPURLResponse, newRequest request: URLRequest,
                    completionHandler: @escaping (URLRequest?) -> Void) {
        guard task.originalRequest?.url?.host == "github.com", let url = request.url, url.scheme == "https",
              url.port == nil, url.user == nil, url.password == nil,
              ["release-assets.githubusercontent.com", "objects.githubusercontent.com"].contains(url.host)
        else { completionHandler(nil); return }
        completionHandler(request)
    }
}
