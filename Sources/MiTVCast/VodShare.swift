import CastCore
import Foundation
import Observation

/// Share a fixed set of API subscriptions with one TV. Both the local UUID
/// and the URL digest must still match after an edit, removal or restart.
@MainActor @Observable
final class VodShare {
    private struct Destination: Codable {
        var ip: String
        var port: Int
        var receiverID: String?
        var grants: [String: String]
    }

    private static let key = "MiTVCast.vodShare"
    private let defaults: UserDefaults
    private let store: OnlineSourceStore
    private var destination: Destination?
    @ObservationIgnored private var lanEnabled = true
    @ObservationIgnored private var sites = [VodSite]()
    @ObservationIgnored private var task: Task<Void, Never>?

    var enabled: Bool { destination != nil }
    private(set) var online = false
    private(set) var status = ""

    init(defaults: UserDefaults = .standard, directory: URL = OnlineSourceStore.directory) {
        self.defaults = defaults
        store = OnlineSourceStore(kind: .vod, directory: directory)
        if let data = defaults.data(forKey: Self.key),
           var saved = try? JSONDecoder().decode(Destination.self, from: data),
           let id = saved.receiverID, UUID(uuidString: id) != nil, (1...64).contains(saved.grants.count) {
            saved.grants = saved.grants.reduce(into: [:]) { grants, pair in
                if let key = UUID(uuidString: pair.key) { grants[key.uuidString] = pair.value }
            }
            destination = saved
        }
    }

    nonisolated static func eligible(_ source: OnlineSource) -> Bool {
        VodSite(name: source.name, url: source.url) != nil
    }

    func start(_ target: OnlineTarget, sources: [OnlineSource]) {
        let tv = target.receiver
        guard tv.isReceiver, let port = tv.controlURL.port,
              tv.receiverID == nil || tv.receiverID.flatMap(UUID.init(uuidString:)) != nil else {
            status = "请选择 MiTVCast 电视。"
            return
        }
        var grants = [String: String]()
        for source in sources {
            grants[source.id.uuidString] = VodSite(name: source.name, url: source.url)?.source
        }
        guard (1...64).contains(grants.count) else {
            status = "请先添加支持的影视订阅。"
            return
        }
        stop()
        destination = Destination(ip: tv.ip, port: port, receiverID: tv.receiverID, grants: grants)
        reloadSources()
    }

    func stop() {
        disconnect()
        destination = nil
        sites = []
        defaults.removeObject(forKey: Self.key)
        status = ""
    }

    func update(_ targets: [OnlineTarget], lanEnabled: Bool) {
        self.lanEnabled = lanEnabled
        guard var saved = destination else { return }
        if let id = saved.receiverID,
           let tv = targets.map(\.receiver).first(where: { $0.isReceiver && $0.receiverID?.lowercased() == id.lowercased() }),
           let port = tv.controlURL.port, tv.ip != saved.ip || port != saved.port {
            disconnect()
            saved.ip = tv.ip
            saved.port = port
            destination = saved
        }
        if !lanEnabled || task == nil { reloadSources() }
    }

    func reloadSources() {
        guard var saved = destination else { return }
        guard let current = try? store.read() else {
            disconnect()
            status = "无法读取本机订阅，共享已暂停。"
            return
        }
        var remaining = [String: String]()
        var selected = [VodSite]()
        for source in current {
            let key = source.id.uuidString
            guard let digest = saved.grants[key], let site = VodSite(name: source.name, url: source.url),
                  digest == site.source else { continue }
            remaining[key] = digest
            if !selected.contains(where: { $0.source == digest }) { selected.append(site) }
        }
        guard !selected.isEmpty else {
            stop()
            status = "已共享的订阅已移除或更改，请重新选择。"
            return
        }
        saved.grants = remaining
        save(saved)
        if sites != selected || !lanEnabled { disconnect() }
        sites = selected
        guard lanEnabled else { status = "局域网互联已关闭，共享已暂停。"; return }
        if task == nil { connect() }
    }

    private func save(_ saved: Destination) {
        destination = saved
        // A manually entered IP is not a durable identity until the first hello.
        if saved.receiverID != nil, let data = try? JSONEncoder().encode(saved) {
            defaults.set(data, forKey: Self.key)
        }
    }

    private func disconnect() {
        task?.cancel()
        task = nil
        online = false
    }

    private func connect() {
        status = "正在连接电视…"
        let client = LibraryClient(defaults: defaults)
        task = Task { [weak self, sites] in
            while !Task.isCancelled {
                guard let target = self?.destination else { return }
                do {
                    let tv = try ReceiverBrowser.manual(ip: target.ip, port: target.port)
                    try await client.runVod(tv: tv, sites: sites, expectedID: target.receiverID) { [weak self] id in
                        guard let self, var paired = self.destination, !Task.isCancelled else { throw CancellationError() }
                        paired.receiverID = id
                        self.save(paired)
                        self.online = true
                        self.status = "已向 \(target.ip) 共享 \(sites.count) 个影视订阅"
                    }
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
