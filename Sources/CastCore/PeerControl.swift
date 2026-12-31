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
    private struct Reply {
        let data: Data
        let expires: Int64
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
    @ObservationIgnored private var challenges = [String: Int64]()
    @ObservationIgnored private var nextDiscovery: Int64 = 0
    @ObservationIgnored private var desktopRequest: (nonce: String, id: String, address: String)?
    @ObservationIgnored private var desktopReply: PeerMessage?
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
        desktopRequest = nil
        desktopReply = nil
        enabled = false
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

    /// Only a local click can hand off to a desktop client. Do not let a new
    /// discovery silently change the destination while a sheet is open.
    public func desktopDestination(for selection: PeerComputer) -> DesktopDestination? {
        desktopDestination(for: selection, on: .current())
    }

    /// Only an explicit local selection can open a session. A signed reply
    /// pins one TLS certificate and can never redirect the client to another IP.
    public func openDesktop(_ selection: PeerComputer) async throws -> DesktopInvitation {
        try await openDesktop(selection, networks: { .current() })
    }

    func openDesktop(_ selection: PeerComputer, networks: () -> PeerDatagram.LAN) async throws -> DesktopInvitation {
        guard desktopRequest == nil, let target = desktopDestination(for: selection, on: networks()) else {
            throw PeerFailure("电脑离线、权限已关闭或有其他桌面正在连接。")
        }
        let nonce = PeerMessage.randomID()
        let wire = PeerMessage.encode(from: identity, to: selection.id, at: now(), nonce: nonce, op: "desk1", name: name)
        desktopRequest = (nonce, selection.id, target.address)
        defer {
            if desktopRequest?.nonce == nonce { desktopRequest = nil; desktopReply = nil }
        }
        for index in 0..<80 {
            try Task.checkCancellation()
            guard desktopRequest?.nonce == nonce else { throw CancellationError() }
            if [0, 10, 30, 60].contains(index) {
                guard desktopDestination(for: selection, on: networks()) == target else {
                    throw PeerFailure("电脑地址或权限已变化，请重新选择。")
                }
                send(wire, target.address)
            }
            if let reply = desktopReply {
                guard reply.op == "ok" else { throw PeerFailure(reply.value) }
                guard desktopDestination(for: selection, on: networks()) == target,
                      let ticket = DesktopInvitation(address: target.address, offer: reply.value, identity: identity)
                else { throw PeerFailure("桌面邀请无效，或设备已离线。") }
                return ticket
            }
            try await Task.sleep(for: .milliseconds(100))
        }
        throw PeerFailure("Windows 未响应桌面请求。请确认对方为 1.9.0 或更高版本，且已开启桌面共享。")
    }

    func desktopDestination(for selection: PeerComputer, on lan: PeerDatagram.LAN) -> DesktopDestination? {
        guard enabled, selection.canControl, let peer = active(selection.id, at: now()),
              peer.access > 0, peer.address == selection.address,
              peer.name == selection.name, peer.platform == selection.platform else { return nil }
        return DesktopDestination(platform: peer.platform, address: peer.address, on: lan)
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
        if save(next) { replies = replies.filter { !$0.key.hasPrefix(id) } }
    }

    public func waiting(_ id: String) -> Bool { pending.values.contains { $0.target == id } }

    public func request(_ command: PeerCommand, from id: String) {
        guard enabled, !waiting(id), let peer = active(id, at: now()), peer.access >= (command == .update ? 2 : 1) else { return }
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
            if let old = nearby[id], old.access != access { messages[id] = nil }
            nearby[id] = Nearby(name: msg.name, address: ip, platform: String(parts[0]),
                                access: access, lastSeen: time, searchNumber: search.number)
            return
        }
        if msg.op == "ok" || msg.op == "err" {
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
        guard let command = PeerCommand(rawValue: msg.op),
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
        guard (state.seen[receipt] ?? 0) < time, (readReceipts[receipt] ?? 0) < time else { return }
        if command == .status || command == .check {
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
                guard let handler = self.handler else { throw PeerFailure("暂时无法控制。") }
                text = try await handler(command, id)
                success = true
            } catch {
                success = false
                text = (error as? PeerFailure)?.errorDescription ?? "请求未完成，请查看对方电脑的提示。"
            }
            guard self.enabled, self.generation == epoch, self.access(id) > 0 else { return }
            let response = PeerMessage.encode(from: self.identity, to: id, at: self.now(), nonce: msg.nonce,
                                              op: success ? "ok" : "err", name: self.name, value: text)
            self.replies[receipt] = Reply(data: response, expires: time + 250)
            self.send(response, ip)
        }
    }
}
