import Foundation
import Observation

public struct PeerComputer: Identifiable, Equatable {
    public let id: String
    public let name: String
    public let platform: String
    public let address: String?
    // Inbound grants are local. Outbound grants come from a fresh signed discovery reply.
    public let allowsControl: Bool
    public let allowsUpdates: Bool
    public let canControl: Bool
    public let canUpdate: Bool
}

public struct PeerFailure: LocalizedError {
    public let errorDescription: String?
    public init(_ message: String) { errorDescription = message }
}

@MainActor @Observable
public final class PeerControl {
    private struct Restriction: Codable {
        let name: String
        let platform: String
        let control: Bool
    }
    private struct State: Codable {
        let privateKey: Data
        var restrictions = [String: Restriction]()
        var seen = [String: Int64]()
    }
    private struct Nearby {
        let name, address, platform: String
        let access: Int
        let lastSeen: Int64
        let searchNumber: UInt64
    }
    private struct Request {
        let target, address: String
        let command: PeerCommand
        let wire: Data
        let created: Int64
        var timeout: Int64 { command == .check ? 40 : (command == .play ? 24 : 10) }
    }
    private final class Transfer {
        let nonce = PeerMessage.randomID()
        let server = VideoServer()
        let id, address: String
        var reply, status: PeerMessage?
        var query: String?
        init(_ id: String, _ address: String) { self.id = id; self.address = address }
    }
    private struct Reply {
        let data: Data
        let expires: Int64
    }
    private struct LibraryQuery {
        let id, address: String
        var reply: PeerMessage?
    }

    public private(set) var enabled = false
    public private(set) var messages = [String: String]()
    public private(set) var error: String?
    public let name: String
    public var localID: String { identity.id }
    public var computers: [PeerComputer] {
        Set(nearby.keys).union(state.restrictions.keys).map { id in
            let saved = state.restrictions[id], recent = nearby[id]
            return PeerComputer(id: id, name: recent?.name ?? saved?.name ?? "电脑",
                                platform: recent?.platform ?? saved?.platform ?? "",
                                address: recent?.address, allowsControl: saved?.control ?? true,
                                allowsUpdates: saved == nil, canControl: (recent?.access ?? 0) > 0,
                                canUpdate: recent?.access == 2)
        }.sorted { a, b in
            if (a.address != nil) != (b.address != nil) { return a.address != nil }
            if a.canControl != b.canControl { return a.canControl }
            if a.allowsControl != b.allowsControl { return a.allowsControl }
            return a.name == b.name ? a.id < b.id : a.name < b.name
        }
    }

    public typealias Handler = @MainActor (PeerCommand, String) async throws -> String
    @ObservationIgnored public var handler: Handler?
    @ObservationIgnored public var libraryAccessChanged: (@MainActor () -> Void)?
    @ObservationIgnored public var libraryHandler: (@MainActor (_ sender: String, _ address: String, _ value: String) async throws -> String)?
    @ObservationIgnored private let file: URL
    @ObservationIgnored private let now: () -> Int64
    @ObservationIgnored private var network: PeerDatagram?
    @ObservationIgnored var transmit: ((Data, String?) -> Void)?
    @ObservationIgnored private var timer: Task<Void, Never>?
    @ObservationIgnored private var generation = 0
    @ObservationIgnored private var searchNumber: UInt64 = 0
    @ObservationIgnored private var searches = [String: (time: Int64, number: UInt64)]()
    @ObservationIgnored private var replies = [String: Reply]()
    @ObservationIgnored private var readReceipts = [String: Int64]()
    @ObservationIgnored private var libraryReceipts = [String: Int64]()
    @ObservationIgnored private var libraryQueries = [String: LibraryQuery]()
    @ObservationIgnored private var challenges = [String: Int64]()
    @ObservationIgnored private var nextDiscovery: Int64 = 0
    @ObservationIgnored private var desktopRequest: (nonce: String, id: String, address: String)?
    @ObservationIgnored private var desktopReply: PeerMessage?
    @ObservationIgnored private var transfer: Transfer?
    @ObservationIgnored private var loadFailed = false
    private let identity: PeerIdentity
    private var state: State
    private var nearby = [String: Nearby]()
    private var pending = [String: Request]()

    public convenience init() {
        // v2 stores the installation identity and per-device restrictions.
        let path = URL.applicationSupportDirectory.appending(path: "MiTVCast/PeerControl/devices-v2.json")
        self.init(file: path, name: Host.current().localizedName ?? "Mac")
    }

    init(file: URL, name: String, now: @escaping () -> Int64 = { Int64(Date().timeIntervalSince1970) }) {
        self.file = file
        self.now = now
        let label = PeerMessage.clean(name, limit: 96)
        self.name = label.isEmpty ? "Mac" : label
        if FileManager.default.fileExists(atPath: file.path) {
            do {
                let loaded = try JSONDecoder().decode(State.self, from: Data(contentsOf: file))
                let savedIdentity = try PeerIdentity(raw: loaded.privateKey)
                guard loaded.restrictions.count <= 64, loaded.seen.count <= 512,
                      loaded.restrictions.keys.allSatisfy(PeerMessage.isID), loaded.restrictions[savedIdentity.id] == nil
                else { throw PeerFailure("记录无效") }
                identity = savedIdentity
                state = loaded
                return
            } catch { loadFailed = true }
        }
        let fresh = PeerIdentity()
        identity = fresh
        state = State(privateKey: fresh.raw)
        if loadFailed { error = "无法读取设备身份和授权记录，请检查个人资料目录。" }
    }

    @discardableResult private func save(_ changed: State) -> Bool {
        guard !loadFailed else { return false }
        do {
            let directory = file.deletingLastPathComponent()
            try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true,
                                                     attributes: [.posixPermissions: 0o700])
            try FileManager.default.setAttributes([.posixPermissions: 0o700], ofItemAtPath: directory.path)
            try JSONEncoder().encode(changed).write(to: file, options: .atomic)
            try FileManager.default.setAttributes([.posixPermissions: 0o600], ofItemAtPath: file.path)
            state = changed
            self.error = nil
            return true
        } catch {
            self.error = "无法保存设备身份或授权记录，操作已取消。"
            return false
        }
    }

    public func start() {
        guard !enabled, !loadFailed else { return }
        generation += 1
        if transmit == nil {
            let net = PeerDatagram { [weak self] data, ip in
                MainActor.assumeIsolated { self?.receive(data, from: ip) }
            }
            do { try net.start() }
            catch { self.error = "无法监听 UDP 18768，请检查是否已打开另一个 MiTVCast。"; return }
            network = net
        }
        guard save(state) else { network?.stop(); network = nil; return }
        enabled = true
        discover()
        timer = Task { [weak self] in
            while !Task.isCancelled {
                do { try await Task.sleep(for: .seconds(1)) } catch { return }
                guard let self, self.enabled else { return }
                self.tick()
            }
        }
    }

    public func stop() {
        transfer?.server.stop()
        transfer = nil
        desktopRequest = nil
        desktopReply = nil
        libraryQueries.removeAll()
        enabled = false
        libraryAccessChanged?()
        generation += 1
        timer?.cancel()
        timer = nil
        network?.stop()
        network = nil
        nearby.removeAll()
        searches.removeAll()
        challenges.removeAll()
        pending.removeAll()
        replies.removeAll()
        messages.removeAll()
    }

    public func discover() {
        guard enabled else { return }
        nextDiscovery = now() + 4
        probe(nil)
    }

    private func probe(_ address: String?) {
        let nonce = PeerMessage.randomID(), time = now()
        if searches.count >= 16 { searches.removeAll() }
        searchNumber &+= 1
        searches[nonce] = (time, searchNumber)
        send(PeerMessage.encode(from: identity, to: "*", at: time, nonce: nonce, op: "find", name: name), address)
    }

    // The default is open on this LAN. Only exceptions are stored. Removing
    // control also removes update access. Restoring control alone does not restore updates.
    private func access(_ id: String) -> Int {
        guard let rule = state.restrictions[id] else { return 2 }
        return rule.control ? 1 : 0
    }

    private func active(_ id: String, at time: Int64) -> Nearby? {
        guard let peer = nearby[id], (0...15).contains(time - peer.lastSeen) else { return nil }
        return peer
    }

    public func allowsUpdate(from id: String) -> Bool {
        enabled && access(id) == 2 && active(id, at: now()) != nil
    }

    public func allowsLibrary(from id: String, address: String) -> Bool {
        enabled && access(id) > 0 && active(id, at: now())?.address == address
    }

    /// Page artwork may arrive out of order. Keep these requests independent
    /// of the status button, desktop invitations and each other.
    public func libraryRequest(_ peer: PeerComputer, value: String) async throws -> String {
        try Task.checkCancellation()
        guard let address = peer.address, peer.canControl else { throw PeerFailure("电脑离线或未授权访问。") }
        guard libraryQueries.count < 32 else { throw PeerFailure("共享视频请求过多，请稍后再试。") }
        let nonce = PeerMessage.randomID()
        let wire = PeerMessage.encode(from: identity, to: peer.id, at: now(), nonce: nonce,
                                      op: "lib1", name: name, value: value)
        guard !wire.isEmpty else { throw PeerFailure("共享视频请求无效。") }
        libraryQueries[nonce] = LibraryQuery(id: peer.id, address: address)
        defer { libraryQueries[nonce] = nil }
        let start = ContinuousClock.now
        let cast = value.hasPrefix("cast,")
        let timeout = Duration.seconds(cast ? 24 : 10)
        // Retrieve the cached reply even if a slow cast completed after the
        // first few retries and the single completion packet was dropped.
        let delays = cast ? [0, 1, 3, 6, 10, 15, 20, 23] : [0, 1, 3, 6, 9]
        var attempt = 0
        while ContinuousClock.now - start < timeout {
            try Task.checkCancellation()
            guard enabled, let query = libraryQueries[nonce] else { throw CancellationError() }
            guard let current = active(peer.id, at: now()), current.address == address,
                  current.name == peer.name, current.platform == peer.platform, current.access > 0 else {
                throw PeerFailure("电脑地址或权限已变化，请重新选择。")
            }
            if let reply = query.reply {
                guard reply.name == peer.name else { throw PeerFailure("电脑名称已变化，请重新选择。") }
                guard reply.op == "ok" else { throw PeerFailure(reply.value) }
                return reply.value
            }
            if attempt < delays.count, ContinuousClock.now - start >= .seconds(delays[attempt]) {
                send(wire, address)
                attempt += 1
            }
            try await Task.sleep(for: .milliseconds(50))
        }
        throw PeerFailure("未收到共享视频回复，请确认对方在线且已更新 MiTVCast。")
    }

    /// Only a local click can hand off to a desktop client. Do not let a new
    /// discovery silently change the destination while a sheet is open.
    public func desktopDestination(for selection: PeerComputer) -> DesktopDestination? {
        desktopDestination(for: selection, on: .current())
    }

    /// A compatibility hint only. Never use cached UI text or a version as
    /// authority to connect. A desktop invitation still needs its own nonce.
    public func desktopHostVersion(_ selection: PeerComputer) async throws -> String? {
        try await desktopHostVersion(selection, networks: { .current() })
    }

    func desktopHostVersion(_ selection: PeerComputer, networks: () -> PeerDatagram.LAN) async throws -> String? {
        guard let (_, status) = try await desktopResponse(to: selection, query: .status, networks: networks)
        else { return nil }
        let fields = status.components(separatedBy: " · ")
        guard fields.count >= 2, fields[0].hasPrefix("Windows "), !fields[1].isEmpty else { return nil }
        // Another controller may have started an update. Windows also checks
        // this independently when authorizing the subsequent invitation.
        let updating = ["正在检查并下载更新", "已核对局域网更新包发布签名", "正在从 Mac 接收局域网更新 ",
                        "正在校验局域网更新 ", "正在准备重启至 MiTVCast ", "正在重启至 MiTVCast "]
        if fields.dropFirst().contains(where: { field in updating.contains(where: field.hasPrefix) }) {
            throw PeerFailure("Windows 正在更新 MiTVCast，请稍后重试。")
        }
        // Parse only the leading version. The rest may mention an available
        // update whose version is newer than the installed host.
        let version = String(fields[0].dropFirst("Windows ".count))
        guard version.split(separator: ".").count == 3, PeerRelease.numbers(version) != nil else { return nil }
        return version
    }

    /// Only an explicit local selection can open a session. A signed reply
    /// pins one TLS certificate and can never redirect the client to another IP.
    public func openDesktop(_ selection: PeerComputer) async throws -> DesktopInvitation {
        try await openDesktop(selection, networks: { .current() })
    }

    func openDesktop(_ selection: PeerComputer, networks: () -> PeerDatagram.LAN) async throws -> DesktopInvitation {
        guard let (target, offer) = try await desktopResponse(to: selection, query: .desk1, networks: networks) else {
            throw PeerFailure("Windows 未响应桌面请求。请确认对方为 1.9.0 或更高版本，且已开启桌面共享。")
        }
        guard let ticket = DesktopInvitation(address: target.address, offer: offer, identity: identity)
        else { throw PeerFailure("桌面邀请无效，或设备已离线。") }
        return ticket
    }

    private enum DesktopQuery: String { case status, desk1 }

    // Serialize both stages against other desktop requests and LAN transfers.
    // The regular status button has its own pending requests and UI messages.
    private func desktopResponse(to selection: PeerComputer, query: DesktopQuery,
                                 networks: () -> PeerDatagram.LAN) async throws -> (DesktopDestination, String)? {
        try Task.checkCancellation()
        guard transfer == nil else { throw PeerFailure("正在传输更新，请稍后重试。") }
        guard desktopRequest == nil, let target = desktopDestination(for: selection, on: networks()) else {
            throw PeerFailure("电脑离线、权限已关闭或有其他桌面正在连接。")
        }
        func validateTarget() throws {
            try Task.checkCancellation()
            if pending.values.contains(where: { $0.target == selection.id && $0.command == .update }) {
                throw PeerFailure("正在请求更新 Windows 版，请稍后重试。")
            }
            guard desktopDestination(for: selection, on: networks()) == target else {
                throw PeerFailure("电脑地址或权限已变化，请重新选择。")
            }
        }
        let nonce = PeerMessage.randomID()
        let wire = PeerMessage.encode(from: identity, to: selection.id, at: now(), nonce: nonce, op: query.rawValue, name: name)
        desktopRequest = (nonce, selection.id, target.address)
        defer {
            if desktopRequest?.nonce == nonce { desktopRequest = nil; desktopReply = nil }
        }
        let attempts = query == .status ? [0, 4] : [0, 10, 30, 60]
        let timeout = query == .status ? 8 : 80
        for index in 0...timeout {
            try Task.checkCancellation()
            guard desktopRequest?.nonce == nonce else { throw CancellationError() }
            if desktopReply == nil, attempts.contains(index) {
                try validateTarget()
                send(wire, target.address)
            }
            if let reply = desktopReply {
                guard reply.op == "ok" else { throw PeerFailure(reply.value) }
                try validateTarget()
                guard reply.name == selection.name else { throw PeerFailure("电脑名称已变化，请重新选择。") }
                return (target, reply.value)
            }
            if index == timeout { break }
            try await Task.sleep(for: .milliseconds(100))
        }
        try validateTarget()
        return nil
    }

    func desktopDestination(for selection: PeerComputer, on lan: PeerDatagram.LAN) -> DesktopDestination? {
        guard enabled, selection.canControl, let peer = active(selection.id, at: now()),
              peer.access > 0, peer.address == selection.address,
              peer.name == selection.name, peer.platform == selection.platform else { return nil }
        return DesktopDestination(platform: peer.platform, address: peer.address, on: lan)
    }

    /// Only the private, verified snapshot from LANRelease is offered. The
    /// receiver independently verifies the offline signature before downloading.
    public func transferUpdate(_ file: URL, release: LANRelease, to selection: PeerComputer,
                               progress: @MainActor (Double) -> Void) async throws -> String {
        try await transferUpdate(file, release: release, to: selection, networks: { .current() }, serve: { server, local, remote in
            try await server.start(file: file, localIP: local, tvIP: remote)
        }, progress: progress)
    }

    func transferUpdate(_ file: URL, release: LANRelease, to selection: PeerComputer, networks: () -> PeerDatagram.LAN,
                        serve: (VideoServer, String, String) async throws -> URL,
                        progress: @MainActor (Double) -> Void) async throws -> String {
        try Task.checkCancellation()
        let id = selection.id
        func route() -> PeerDatagram.LAN.Network? {
            let lan = networks()
            guard selection.canUpdate, active(id, at: now())?.access == 2,
                  let target = desktopDestination(for: selection, on: lan),
                  let host = lan.targets(for: target.address).first else { return nil }
            return lan.networks.filter { $0.index == host.index && $0.contains(host.address) }.max { $0.mask < $1.mask }
        }
        guard transfer == nil, desktopRequest == nil, !waiting(id), let address = selection.address,
              let network = route() else { throw PeerFailure("请确认 Windows 在线、允许更新且当前没有其他请求。") }
        guard file.isFileURL, file.pathExtension == "zip",
              let size = try file.resourceValues(forKeys: [.fileSizeKey]).fileSize, size == release.size
        else { throw PeerFailure("无法读取 Windows 完整版 ZIP。") }
        let local = PeerDatagram.LAN.string(in_addr(s_addr: network.local.bigEndian))
        let job = Transfer(id, address)
        transfer = job
        defer {
            job.server.stop()
            if transfer === job { transfer = nil }
        }
        let url: URL
        do { url = try await serve(job.server, local, address) }
        catch is CancellationError { throw CancellationError() }
        catch { throw PeerFailure("无法启动局域网传输，请检查 Mac 的本地网络权限。") }
        guard let port = url.port, url.lastPathComponent == "video.zip" else { throw PeerFailure("更新包地址无效。") }
        let offer = "\(port),\(url.deletingLastPathComponent().lastPathComponent),\(release.manifest)"
        let wire = PeerMessage.encode(from: identity, to: id, at: now(), nonce: job.nonce,
                                      op: "lanup1", name: name, value: offer)
        guard !wire.isEmpty else { throw PeerFailure("无法分配局域网传输端口，请重试。") }
        let start = ContinuousClock.now
        var retry = 0, nextQuery = start, nextRouteCheck = start
        var sent: Int64 = -1
        var complete: ContinuousClock.Instant?
        while ContinuousClock.now - start < .seconds(180) {
            try Task.checkCancellation()
            guard transfer === job else { throw CancellationError() }
            let instant = ContinuousClock.now
            if instant >= nextRouteCheck {
                guard route() == network else { throw PeerFailure("电脑离线、地址或更新权限已变化，已停止传输。") }
                nextRouteCheck = instant + .milliseconds(500)
            }
            if job.reply == nil {
                let delays = [0, 1, 3, 6]
                if retry < delays.count, instant - start >= .seconds(delays[retry]) {
                    send(wire, address)
                    retry += 1
                }
                if instant - start >= .seconds(10) {
                    throw PeerFailure("未收到响应。Windows 需要 1.9.1 或更高版本，旧版请先用「更新对方」。")
                }
            }
            if let reply = job.reply {
                guard reply.op == "ok", reply.value == "LAN1" else { throw PeerFailure(reply.value) }
                let count = job.server.bytesSent
                if count != sent {
                    sent = count
                    progress(min(1, Double(count) / Double(size)))
                }
                if count >= size && complete == nil {
                    complete = instant
                    nextQuery = instant + .milliseconds(300)
                }
                // Status uses a separate nonce so a previous update cannot
                // acknowledge this offer or end the current transfer.
                if let status = job.status {
                    job.status = nil
                    let text = status.value
                    if status.op == "err" || text.contains("局域网更新失败") || text.contains("局域网更新已取消") {
                        throw PeerFailure(text)
                    }
                    if text.hasSuffix("当前版本无需升级") || text.contains("正在准备重启至 MiTVCast") { return text }
                }
                if let complete, instant - complete >= .seconds(2) {
                    return "更新包已发出。请在 Windows 重启 MiTVCast 后点「查询状态」确认版本。"
                }
                if instant >= nextQuery {
                    let nonce = PeerMessage.randomID()
                    job.query = nonce
                    send(PeerMessage.encode(from: identity, to: id, at: now(), nonce: nonce,
                                            op: "status", name: name), address)
                    nextQuery = instant + .seconds(2)
                }
            }
            try await Task.sleep(for: .milliseconds(100))
        }
        throw PeerFailure("局域网传输超时，请检查 Windows 的更新状态和 Mac 防火墙。")
    }

    public func setControl(_ allowed: Bool, for id: String) {
        guard (access(id) > 0) != allowed else { return }
        setAccess(allowed ? 1 : 0, for: id)
    }

    public func setUpdates(_ allowed: Bool, for id: String) {
        guard access(id) != 0, (access(id) == 2) != allowed else { return }
        setAccess(allowed ? 2 : 1, for: id)
    }

    private func setAccess(_ level: Int, for id: String) {
        guard enabled, let peer = computers.first(where: { $0.id == id }) else { return }
        if level > access(id), active(id, at: now()) == nil { return }
        var next = state
        if level == 2 {
            next.restrictions[id] = nil
        } else {
            guard next.restrictions[id] != nil || next.restrictions.count < 64 else {
                error = "已达到设备限制数量上限，请关闭局域网互控。"
                return
            }
            next.restrictions[id] = Restriction(name: peer.name, platform: peer.platform, control: level == 1)
        }
        if save(next) {
            replies = replies.filter { !$0.key.hasPrefix(id) }
            libraryAccessChanged?()
        }
    }

    public func waiting(_ id: String) -> Bool { pending.values.contains { $0.target == id } }

    public func request(_ command: PeerCommand, from id: String) {
        guard enabled, transfer?.id != id, !waiting(id), let peer = active(id, at: now()), peer.access >= (command == .update ? 2 : 1) else { return }
        let nonce = PeerMessage.randomID(), time = now()
        let data = PeerMessage.encode(from: identity, to: id, at: time, nonce: nonce, op: command.rawValue, name: name)
        pending[nonce] = Request(target: id, address: peer.address, command: command, wire: data, created: time)
        messages[id] = "正在等待对方响应…"
        send(data, peer.address)
    }

    private func send(_ data: Data, _ ip: String?) {
        guard !data.isEmpty else { return }
        if let transmit { transmit(data, ip) } else { network?.send(data, to: ip) }
    }

    func tick() {
        let time = now()
        searches = searches.filter { time >= $0.value.time && time - $0.value.time <= 8 }
        challenges = challenges.filter { (0...3).contains(time - $0.value) }
        replies = replies.filter { $0.value.expires >= time }
        readReceipts = readReceipts.filter { $0.value >= time }
        libraryReceipts = libraryReceipts.filter { $0.value >= time }
        for (id, peer) in nearby where time - peer.lastSeen > 15 || peer.lastSeen > time {
            nearby[id] = nil
            messages[id] = nil
        }
        for (nonce, req) in pending {
            let age = time - req.created
            if age >= req.timeout || age < 0 {
                pending[nonce] = nil
                messages[req.target] = "未收到确认，请检查对方的连接和授权。"
            } else if [1, 3, 6].contains(age) { send(req.wire, req.address) }
        }
        if time >= nextDiscovery || time < nextDiscovery - 4 { discover() }
    }

    func receive(_ data: Data, from ip: String) {
        let time = now()
        guard enabled, let msg = PeerMessage(data, now: time), msg.sender != localID else { return }
        let id = msg.sender
        if msg.op == "find" {
            let grant = String(access(id))
            send(PeerMessage.encode(from: identity, to: id, at: time, nonce: msg.nonce, op: "here", name: name, value: "Mac," + grant), ip)
            // Confirm reachability in the other direction too. Limit probes even
            // if the same device broadcasts repeatedly before its first response.
            if active(id, at: time)?.address != ip, challenges[ip] == nil, challenges.count < 12 {
                challenges[ip] = time
                probe(ip)
            }
            return
        }
        guard msg.recipient == localID else { return }
        if msg.op == "here" {
            guard let search = searches[msg.nonce], time >= search.time, time - search.time <= 8,
                  search.number > (nearby[id]?.searchNumber ?? 0),
                  nearby.count < 64 || nearby[id] != nil || state.restrictions[id] != nil else { return }
            let parts = msg.value.split(separator: ",")
            guard parts.count == 2, let access = Int(parts[1]), (0...2).contains(access) else { return }
            let changedIP = nearby[id].map { $0.address != ip } ?? false
            if let old = nearby[id], old.access != access { messages[id] = nil }
            nearby[id] = Nearby(name: msg.name, address: ip, platform: String(parts[0]),
                                access: access, lastSeen: time, searchNumber: search.number)
            if changedIP { libraryAccessChanged?() }
            return
        }
        if msg.op == "ok" || msg.op == "err" {
            if let query = libraryQueries[msg.nonce], query.id == id, query.address == ip {
                if query.reply == nil { libraryQueries[msg.nonce]?.reply = msg }
                return
            }
            if let job = transfer, job.id == id, job.address == ip {
                if job.nonce == msg.nonce {
                    if job.reply == nil { job.reply = msg }
                    return
                }
                if job.query == msg.nonce {
                    job.query = nil
                    job.status = msg
                    return
                }
            }
            if let request = desktopRequest, request.nonce == msg.nonce, request.id == id, request.address == ip {
                if desktopReply == nil { desktopReply = msg }
                return
            }
            guard let req = pending[msg.nonce], req.target == id, req.address == ip,
                  time >= req.created, time - req.created < req.timeout else { return }
            pending[msg.nonce] = nil
            messages[id] = msg.value
            return
        }
        let command = PeerCommand(rawValue: msg.op)
        guard command != nil || msg.op == "lib1",
              active(id, at: time)?.address == ip else { return }
        let permission = access(id)
        if permission == 0 || (command == .update && permission < 2) {
            let reason = permission == 0 ? "对方已停用本机控制。" : "对方已停用本机更新权限。"
            send(PeerMessage.encode(from: identity, to: id, at: time, nonce: msg.nonce, op: "err",
                                    name: name, value: reason), ip)
            return
        }
        let receipt = id + msg.nonce
        if let cached = replies[receipt], cached.expires >= time {
            send(cached.data, ip)
            return
        }
        guard (state.seen[receipt] ?? 0) < time, (readReceipts[receipt] ?? 0) < time,
              (libraryReceipts[receipt] ?? 0) < time else { return }
        if msg.transientLibraryRequest {
            // Keep preview traffic out of the regular status/command quota.
            guard libraryReceipts.count < 4096 else { return }
            libraryReceipts[receipt] = time + 250
        } else if command == .status || command == .check {
            guard readReceipts.count < 512 else { return }
            readReceipts[receipt] = time + 250
        } else {
            var next = state
            next.seen = next.seen.filter { $0.value >= time }
            guard next.seen.count < 512 else { return }
            next.seen[receipt] = time + 250
            guard save(next) else { return }
        }
        let epoch = generation
        Task { [weak self] in
            guard let self, self.enabled, self.generation == epoch, self.access(id) > 0 else { return }
            let success: Bool, text: String
            do {
                guard command != .update || self.allowsUpdate(from: id)
                else { throw PeerFailure("对方未授权远程更新。") }
                if let command {
                    guard let handler = self.handler else { throw PeerFailure("暂时无法控制。") }
                    text = try await handler(command, id)
                } else {
                    guard self.allowsLibrary(from: id, address: ip), let handler = self.libraryHandler
                    else { throw PeerFailure("对方尚未共享视频。") }
                    let result = try await handler(id, ip, msg.value)
                    guard result.utf8.count <= 480, PeerMessage.clean(result, limit: 480) == result
                    else { throw PeerFailure("共享视频响应无效。") }
                    text = result
                }
                success = true
            } catch {
                success = false
                text = (error as? PeerFailure)?.errorDescription ?? "请求未完成，请查看对方电脑的提示。"
            }
            guard self.enabled, self.generation == epoch, self.access(id) > 0 else { return }
            if msg.op == "lib1", !self.allowsLibrary(from: id, address: ip) { return }
            let response = PeerMessage.encode(from: self.identity, to: id, at: self.now(), nonce: msg.nonce,
                                              op: success ? "ok" : "err", name: self.name, value: text)
            self.replies[receipt] = Reply(data: response, expires: time + 250)
            self.send(response, ip)
        }
    }
}
