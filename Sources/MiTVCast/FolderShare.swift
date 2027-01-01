import AppKit
import CastCore
import Observation

/// The chosen TV is independent of the current target in the cast menu.
/// Closing the TV app drops the socket. Reopening it restores the browser.
@MainActor @Observable
final class FolderShare {
    private struct Destination: Codable {
        let bookmark: Data
        var ip: String
        var receiverID: String?
    }

    private static let key = "MiTVCast.videoLibrary"
    private(set) var root: URL?
    private(set) var ip = ""
    private(set) var online = false
    private(set) var status = ""
    @ObservationIgnored private var destination: Destination?
    @ObservationIgnored private var paused = false
    @ObservationIgnored private var current: VideoLibrary?
    // Independent IDs and thumbnail grants keep browsing on this Mac from
    // invalidating the page currently displayed on the TV (and vice versa).
    private(set) var localLibrary: VideoLibrary?
    @ObservationIgnored private var task: Task<Void, Never>?
    @ObservationIgnored private let defaults: UserDefaults
    @ObservationIgnored private var available: [Renderer] = []
    @ObservationIgnored weak var owner: CastController?

    init(defaults: UserDefaults = .standard) { self.defaults = defaults }

    func update(_ receivers: [Renderer]) { available = receivers }

    func choose(for tv: Renderer) {
        let picker = NSOpenPanel()
        picker.prompt = "共享此目录"
        picker.message = "允许电视 \(tv.ip) 浏览此目录及子目录、播放视频。封面取自同名 JPG、PNG 或视频画面。请只与可信电视共享。下次打开应用自动恢复，可随时停止。"
        picker.canChooseFiles = false
        picker.canChooseDirectories = true
        picker.allowsMultipleSelection = false
        picker.canCreateDirectories = false
        picker.directoryURL = root
        let completion: (NSApplication.ModalResponse) -> Void = { [weak self] result in
            guard let self, result == .OK, let url = picker.url, self.owner?.active != true else { return }
            do { try self.start(root: url, tv: tv) }
            catch { self.owner?.warning = "无法共享此目录，请检查目录和读取权限。" }
        }
        if let window = NSApp.mainWindow { picker.beginSheetModal(for: window, completionHandler: completion) }
        else { picker.begin(completionHandler: completion) }
    }

    func start(root: URL, tv: Renderer) throws {
        guard tv.isReceiver else { throw LibraryError.unavailable }
        let library = try VideoLibrary(root: root)
        let bookmark = try library.root.bookmarkData(options: .minimalBookmark)
        stop()
        destination = Destination(bookmark: bookmark, ip: tv.ip, receiverID: tv.receiverID)
        connect(library)
    }

    func restore() {
        guard root == nil, let data = defaults.data(forKey: Self.key),
              let saved = try? JSONDecoder().decode(Destination.self, from: data), saved.receiverID != nil else { return }
        var stale = false
        do {
            let url = try URL(resolvingBookmarkData: saved.bookmark, options: [.withoutUI, .withoutMounting],
                              relativeTo: nil, bookmarkDataIsStale: &stale)
            guard !stale else { throw LibraryError.changed }
            let library = try VideoLibrary(root: url)
            destination = saved
            connect(library)
        } catch {
            stop()
            owner?.warning = "上次共享的目录已变更或不可用，请重新选择。"
        }
    }

    // Preserve the selected folder and paired TV while the LAN switch is off.
    func pause() {
        paused = true
        task?.cancel()
        task = nil
        online = false
        if root != nil { status = "局域网互联已关闭，共享已暂停" }
    }

    func resume() {
        guard paused else { return }
        paused = false
        if let current { connect(current) } else { restore() }
    }

    func stop() {
        task?.cancel()
        task = nil
        online = false
        root = nil
        current = nil
        localLibrary = nil
        destination = nil
        defaults.removeObject(forKey: Self.key)
        ip = ""
        status = ""
    }

    private func target() throws -> Renderer {
        if let id = destination?.receiverID, let device = available.first(where: { $0.receiverID == id }) {
            return device
        }
        return try available.first(where: { $0.ip == ip }) ?? ReceiverBrowser.manual(ip: ip)
    }

    private func accept(id: String, tv: Renderer) throws {
        guard var saved = destination else { throw CancellationError() }
        if let expected = saved.receiverID, id != expected { throw LibraryError.differentTV }
        saved.receiverID = id
        saved.ip = tv.ip
        destination = saved
        ip = tv.ip
        // Persist only after a compatible receiver has identified itself.
        defaults.set(try JSONEncoder().encode(saved), forKey: Self.key)
    }

    private func connect(_ library: VideoLibrary) {
        guard let destination else { return }
        if current !== library {
            let index = try? VideoLibrary(root: library.root)
            localLibrary = index.flatMap { library.sameRoot(as: $0) ? $0 : nil }
        }
        current = library
        root = library.root
        ip = destination.ip
        guard !paused else { status = "局域网互联已关闭，共享已暂停"; return }
        status = "正在连接电视…"
        let client = LibraryClient(defaults: defaults)
        task = Task { [weak self] in
            while !Task.isCancelled {
                do {
                    guard let tv = try self?.target() else { return }
                    try await client.run(tv: tv, name: library.root.lastPathComponent,
                        onConnected: { [weak self] id in
                            guard let self, !Task.isCancelled, !self.paused, self.current === library else { throw CancellationError() }
                            try self.accept(id: id, tv: tv)
                        }, browse: { [weak self] id, offset, _ in
                            let page = try await library.page(id: id, offset: offset)
                            try Task.checkCancellation()
                            self?.online = true
                            self?.status = "电视已连接"
                            return page
                        }, thumbnail: { [weak self] id, profile in
                            guard self?.owner?.active == false else { return nil }
                            return await library.thumbnail(id: id, profile: profile)
                        }, select: { [weak self] id, requestID in
                            let video = try await library.video(id: id)
                            try Task.checkCancellation()
                            guard let owner = self?.owner else { throw CancellationError() }
                            try await owner.playFromLibrary(video, on: tv, requestID: requestID)
                        })
                } catch {
                    guard !Task.isCancelled else { return }
                    self?.online = false
                    self?.status = (error as? LocalizedError)?.errorDescription ?? "等待电视打开 MiTVCast"
                }
                do { try await Task.sleep(for: .seconds(3)) } catch { return }
            }
        }
    }

    deinit { task?.cancel() }
}
