import Darwin
import Foundation

private struct ReceiverError: LocalizedError {
    let message: String
    init(_ message: String) { self.message = message }
    var errorDescription: String? { message }
}

/// The TV advertises while its player is visible. Keep browsing so opening and
/// closing the app on the TV updates the Mac without another SSDP search.
@MainActor public final class ReceiverBrowser: NSObject, @preconcurrency NetServiceBrowserDelegate,
                                              @preconcurrency NetServiceDelegate {
    private var browser: NetServiceBrowser?
    private var services = [String: NetService]()
    private var devices = [String: Renderer]()
    private var onChange: (([Renderer]) -> Void)?

    public override init() { super.init() }

    public func start(_ onChange: @escaping ([Renderer]) -> Void) {
        stop()
        self.onChange = onChange
        let browser = NetServiceBrowser()
        self.browser = browser
        browser.delegate = self
        browser.searchForServices(ofType: "_mitvcast._tcp.", inDomain: "local.")
    }

    public func stop() {
        onChange = nil
        browser?.delegate = nil
        browser?.stop()
        browser = nil
        for service in services.values {
            service.delegate = nil
            service.stop()
        }
        services.removeAll()
        devices.removeAll()
    }

    public func netServiceBrowser(_ browser: NetServiceBrowser, didFind service: NetService,
                                  moreComing: Bool) {
        guard browser === self.browser, services[service.name] == nil else { return }
        services[service.name] = service
        service.delegate = self
        service.resolve(withTimeout: 5)
    }

    public func netServiceBrowser(_ browser: NetServiceBrowser, didRemove service: NetService,
                                  moreComing: Bool) {
        guard browser === self.browser else { return }
        let removed = services.removeValue(forKey: service.name)
        removed?.delegate = nil
        removed?.stop()
        devices.removeValue(forKey: service.name)
        publish()
    }

    public func netServiceDidResolveAddress(_ service: NetService) {
        guard services[service.name] === service else { return }
        let receiverID = service.txtRecordData().flatMap { NetService.dictionary(fromTXTRecord: $0)["receiverID"] }
            .flatMap { String(data: $0, encoding: .utf8) }
        for data in service.addresses ?? [] where data.count >= MemoryLayout<sockaddr_in>.size {
            let address = data.withUnsafeBytes { $0.loadUnaligned(as: sockaddr_in.self) }
            guard address.sin_family == AF_INET,
                  let device = try? Self.renderer(ip: Self.string(address.sin_addr), port: service.port,
                                                  name: service.name, receiverID: receiverID) else { continue }
            devices[service.name] = device
            publish()
            return
        }
    }

    public func netService(_ service: NetService, didNotResolve errorDict: [String: NSNumber]) {
        // A failed resolution doesn't trigger another didFind while the TV stays visible.
        Task { [weak self, weak service] in
            try await Task.sleep(for: .seconds(5))
            guard let service, self?.services[service.name] === service else { return }
            service.resolve(withTimeout: 5)
        }
    }

    private func publish() {
        var seen = Set<String>()
        let sorted = devices.values.sorted { ($0.name, $0.id) < ($1.name, $1.id) }
        onChange?(sorted.filter { seen.insert($0.id).inserted })
    }

    public static func manual(ip: String, port: Int = 18765) throws -> Renderer {
        try renderer(ip: ip.trimmingCharacters(in: .whitespacesAndNewlines), port: port, name: "MiTVCast TV")
    }

    private static func renderer(ip: String, port: Int, name: String, receiverID: String? = nil) throws -> Renderer {
        var address = in_addr()
        guard (1...65535).contains(port), inet_pton(AF_INET, ip, &address) == 1, string(address) == ip,
              let localIP = localAddress(for: address),
              let url = URL(string: "ws://\(ip):\(port)/player") else {
            throw ReceiverError("请输入与 Mac 同一局域网内的电视 IPv4 地址，并检查端口。")
        }
        return Renderer(name: name, manufacturer: "MiTVCast", model: "MiTVCast TV",
                        ip: ip, localIP: localIP, controlURL: url, serviceType: "MiTVCast/1", receiverID: receiverID)
    }

    // The video server must listen on the interface the TV can reach. Exclude
    // VPNs, public addresses and non-host addresses even for mDNS results.
    static func isLANHost(_ ip: UInt32, local: UInt32, mask: UInt32) -> Bool {
        let isPrivate = ip >> 24 == 10 || ip >> 20 == 0xac1 || ip >> 16 == 0xc0a8
        return isPrivate && ip != local && mask != 0 && ip & mask == local & mask
            && ip & ~mask != 0 && ip & ~mask != ~mask
    }

    private static func localAddress(for address: in_addr) -> String? {
        var head: UnsafeMutablePointer<ifaddrs>?
        guard getifaddrs(&head) == 0 else { return nil }
        defer { freeifaddrs(head) }
        var cursor = head
        while let interface = cursor?.pointee {
            cursor = interface.ifa_next
            let flags = Int32(bitPattern: interface.ifa_flags)
            let name = String(cString: interface.ifa_name)
            guard flags & (IFF_UP | IFF_RUNNING) == (IFF_UP | IFF_RUNNING),
                  flags & (IFF_LOOPBACK | IFF_POINTOPOINT) == 0,
                  ["en", "bridge", "bond", "vlan"].contains(where: name.hasPrefix),
                  let addr = interface.ifa_addr, addr.pointee.sa_family == AF_INET,
                  let mask = interface.ifa_netmask else { continue }
            let local = addr.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { $0.pointee.sin_addr }
            let netmask = mask.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { $0.pointee.sin_addr }
            if isLANHost(address.s_addr.bigEndian, local: local.s_addr.bigEndian, mask: netmask.s_addr.bigEndian) {
                return string(local)
            }
        }
        return nil
    }

    private static func string(_ address: in_addr) -> String {
        var address = address
        var buffer = [CChar](repeating: 0, count: Int(INET_ADDRSTRLEN))
        inet_ntop(AF_INET, &address, &buffer, socklen_t(INET_ADDRSTRLEN))
        return String(cString: buffer)
    }
}

/// One WebSocket remains open across stream restarts. The TV sends a state
/// immediately after changes and once a second, so polling doesn't need an RPC.
@MainActor public final class ReceiverClient {
    public typealias Snapshot = (state: String, elapsed: Int, duration: Int, uri: String)
    private let renderer: Renderer
    private let mediaID: String?
    private var supportsResume = false
    private var supportsLibraries = false
    public private(set) var supportsSubtitleMKV = false
    /// Called only for an active seekable live load on this playback socket.
    public var onLiveSeek: ((Int) -> Void)?
    private var supportsLiveSeek = false
    private var liveTarget: (uri: String, length: Int)?
    private let session: URLSession
    private var socket: URLSessionWebSocketTask?
    private var reader: Task<Void, Never>?
    private var playback: Playback?
    private var online: OnlinePlayback?
    private var failure: ReceiverError?

    private final class NoRedirect: NSObject, URLSessionTaskDelegate {
        func urlSession(_ session: URLSession, task: URLSessionTask,
                        willPerformHTTPRedirection response: HTTPURLResponse,
                        newRequest request: URLRequest) async -> URLRequest? { nil }
    }

    public init(_ renderer: Renderer, mediaID: String? = nil) {
        self.renderer = renderer
        self.mediaID = mediaID
        let config = URLSessionConfiguration.ephemeral
        config.connectionProxyDictionary = ["HTTPEnable": false, "HTTPSEnable": false, "SOCKSEnable": false,
                                            "ProxyAutoConfigEnable": false, "ProxyAutoDiscoveryEnable": false]
        config.urlCredentialStorage = nil
        config.httpShouldSetCookies = false
        session = URLSession(configuration: config, delegate: NoRedirect(), delegateQueue: nil)
    }

    deinit {
        reader?.cancel()
        session.invalidateAndCancel()
    }

    public func disconnect() {
        reader?.cancel()
        reader = nil
        socket?.cancel(with: .goingAway, reason: nil)
        socket = nil
        supportsResume = false
        supportsLibraries = false
        supportsSubtitleMKV = false
        supportsLiveSeek = false
        liveTarget = nil
        playback = nil
        online = nil
        failure = nil
    }

    /// A live stream must start at the desired time. Only its first load asks the
    /// TV for a saved position. An explicit seek, including zero, takes priority.
    public func liveOffset(seek: Int? = nil) async throws -> Int {
        if let seek {
            // Even a first load with an explicit offset needs the receiver's formats.
            if socket == nil { _ = try await connect() }
            return max(0, seek)
        }
        guard socket == nil else { return 0 }
        return try await connect(resuming: true)
    }

    public func cast(url: URL, title: String, duration: Int, live: Bool, offset: Int,
                     requestID: String? = nil) async throws {
        try Task.checkCancellation()
        guard online == nil else { throw ReceiverError("请先断开在线投屏。") }
        if let failure { throw failure }
        if socket == nil || reader == nil { _ = try await connect() }
        let clean = title.components(separatedBy: .controlCharacters).joined(separator: " ")
        let displayTitle = String(decoding: clean.utf16.prefix(512), as: UTF16.self)
        var command: [String: Any] = ["op": "load", "url": url.absoluteString, "title": displayTitle,
                                      "duration": max(0, duration), "live": live, "offset": max(0, offset)]
        liveTarget = nil
        if live, supportsLiveSeek, onLiveSeek != nil, let mediaID,
           mediaID.utf8.count == 64, mediaID.utf8.allSatisfy({ (48...57).contains($0) || (97...102).contains($0) }),
           duration > 0, duration <= Int(Int32.max), offset >= 0, offset <= Int(Int32.max) - duration {
            command["liveSeek"] = 1
            liveTarget = (url.absoluteString, offset + duration)
        }
        if supportsResume || liveTarget != nil, let mediaID { command["mediaId"] = mediaID }
        if supportsLibraries, playback == nil, let requestID { command["requestId"] = requestID }
        playback = Playback(uri: url.absoluteString, duration: duration)
        try await send(command)
    }

    /// Use a dedicated player socket. Only the selected direct media URL can
    /// cross it, after the receiver has confirmed its identity and capability.
    public func castOnline(item: OnlineItem, kind: OnlineKind, series: String? = nil) async throws {
        guard renderer.isReceiver, socket == nil, let url = item.url, item.detailID == nil,
              OnlineAddress.isMedia(url, kind: kind) else { throw OnlineError.unsupported }
        // Never forward explicit account credentials over the LAN socket.
        // Preserve ordinary signed media queries byte for byte.
        let query = URLComponents(url: url, resolvingAgainstBaseURL: true)?.queryItems ?? []
        if query.contains(where: { ["username", "password", "passwd", "pwd"].contains($0.name.lowercased()) }) {
            throw ReceiverError("播放地址含有账号或密码，请在本机播放。")
        }
        try await OnlineAddress.checkHost(url)
        try Task.checkCancellation()
        guard socket == nil else { throw ReceiverError("电视正在连接，请稍后重试。") }
        _ = try await connect(forOnline: true)
        let session = OnlinePlayback(live: kind == .live)
        online = session
        try await send(["op": "loadOnline", "id": session.id, "url": url.absoluteString,
                        "title": item.castTitle(kind: kind, series: series),
                        "live": session.live, "hls": url.pathExtension.lowercased() == "m3u8"])
    }

    public typealias OnlineSnapshot = (state: String, elapsed: Int, duration: Int)

    /// nil means the TV has not acknowledged this request yet.
    public func onlineSnapshot() throws -> OnlineSnapshot? {
        if let failure { throw failure }
        guard let online else { throw ReceiverError("未连接电视。") }
        return try online.snapshot()
    }

    public func play() async throws { try await send(["op": "play"]) }
    public func pause() async throws { try await send(["op": "pause"]) }
    public func stop() async throws { try await send(["op": "stop"]) }
    public func seek(to seconds: Int) async throws {
        guard online?.live != true else { throw ReceiverError("直播不支持跳转。") }
        try await send(["op": "seek", "seconds": max(0, seconds)])
    }

    public func snapshot() throws -> Snapshot {
        if let failure { throw failure }
        guard let playback else { throw ReceiverError("电视端未连接，请在电视上打开 MiTVCast。") }
        return try playback.snapshot()
    }

    private func connect(resuming: Bool = false, forOnline: Bool = false) async throws -> Int {
        disconnect()
        let task = session.webSocketTask(with: renderer.controlURL)
        task.maximumMessageSize = 16 * 1024
        socket = task
        task.resume()
        let deadline = ContinuousClock.now + .seconds(6)
        let timeout = Task {
            try await Task.sleep(until: deadline, clock: .continuous)
            task.cancel()
        }
        defer { timeout.cancel() }
        let offset: Int
        do {
            // Complete the optional exchange under the same deadline as the
            // greeting, before starting the asynchronous state reader.
            offset = try await withTaskCancellationHandler {
                let hello = try await Self.receive(task)
                guard socket === task else { throw CancellationError() }
                guard hello.op == "hello", hello.version == 1 else {
                    throw ReceiverError("电视端协议不兼容，请更新 MiTVCast TV。")
                }
                if forOnline {
                    guard hello.onlineCast == 1 else {
                        throw ReceiverError("这台电视还不支持在线投屏，请将 MiTVCast TV 升级到 1.21 或更高版本。")
                    }
                    if let expected = renderer.receiverID, expected != hello.receiverID {
                        throw ReceiverError("电视的设备标识已变化，请重新选择电视。")
                    }
                    return 0
                }
                supportsResume = hello.resume == 1
                supportsLibraries = hello.libraries == 1
                supportsSubtitleMKV = hello.subtitleMkv == 1
                supportsLiveSeek = hello.liveSeek == 1
                guard resuming, supportsResume, let mediaID else { return 0 }
                try await task.send(Self.encode(["op": "resume", "mediaId": mediaID]))
                while true {
                    try Task.checkCancellation()
                    let reply = try await Self.receive(task)
                    guard socket === task else { throw CancellationError() }
                    if reply.op == "state" { continue }
                    guard reply.op == "resume", reply.mediaId == mediaID, let seconds = reply.seconds,
                          (0...604800).contains(seconds) else {
                        throw ReceiverError("电视端返回了无效的播放进度。")
                    }
                    return seconds
                }
            } onCancel: { task.cancel() }
            try Task.checkCancellation()
        } catch {
            guard socket === task else { throw CancellationError() }
            disconnect()
            try Task.checkCancellation()
            if let error = error as? ReceiverError { throw error }
            let reason = ContinuousClock.now >= deadline ? "连接超时" : "连接失败"
            throw ReceiverError("电视端\(reason)，请确认电视已打开 MiTVCast 并与 Mac 在同一局域网。")
        }
        reader = Task { [weak self] in
            do {
                while !Task.isCancelled {
                    let message = try await Self.receive(task)
                    guard self?.socket === task else { return }
                    if self?.online != nil {
                        try self?.online?.update(message)
                        if self?.online?.stopped == true { return }
                    } else if message.op == "liveSeek" {
                        self?.acceptSeek(message)
                    } else {
                        try self?.playback?.update(message)
                        if let target = self?.liveTarget, let state = try self?.playback?.snapshot(),
                           state.state == "STOPPED" || state.uri != target.uri {
                            self?.liveTarget = nil
                        }
                    }
                }
            } catch {
                guard self?.socket === task else { return }
                self?.disconnect()
                self?.failure = error as? ReceiverError ?? ReceiverError("电视端已断开，请重新投屏。")
            }
        }
        return offset
    }

    private func acceptSeek(_ message: Message) {
        guard let target = liveTarget, message.url == target.uri, playback?.pending == false,
              let state = try? playback?.snapshot(), state.uri == target.uri, state.state != "STOPPED",
              let seconds = message.seconds, (0..<target.length).contains(seconds) else { return }
        // This is an absolute position in the original movie, not an offset
        // relative to the current live segment. Never open the supplied URL.
        onLiveSeek?(seconds)
    }

    private static func encode(_ command: [String: Any]) throws -> URLSessionWebSocketTask.Message {
        let data = try JSONSerialization.data(withJSONObject: command, options: .withoutEscapingSlashes)
        return .string(String(decoding: data, as: UTF8.self))
    }

    private func send(_ command: [String: Any]) async throws {
        try Task.checkCancellation()
        guard let socket, reader != nil else { throw failure ?? ReceiverError("电视端未连接，请重新投屏。") }
        do {
            try await socket.send(Self.encode(command))
        } catch {
            guard self.socket === socket else { throw failure ?? CancellationError() }
            disconnect()
            throw ReceiverError("发送播放指令失败，请检查电视端连接。")
        }
        guard self.socket === socket else { throw failure ?? CancellationError() }
    }

    private static func receive(_ socket: URLSessionWebSocketTask) async throws -> Message {
        guard case .string(let text) = try await socket.receive() else {
            throw ReceiverError("未能识别电视端的回复。")
        }
        let data = Data(text.utf8)
        if let message = try? JSONDecoder().decode(Message.self, from: data) { return message }
        // Ignore malformed optional seek requests without dropping a valid cast.
        struct Envelope: Decodable { let op: String }
        if (try? JSONDecoder().decode(Envelope.self, from: data).op) == "liveSeek" {
            return Message(op: "liveSeek", version: nil, state: nil, url: nil,
                           error: nil, elapsed: nil, duration: nil)
        }
        throw ReceiverError("未能识别电视端的回复。")
    }

    struct Message: Decodable {
        let op: String
        let version: Int?
        let state, url, error: String?
        let elapsed, duration: Int?
        var resume, seconds, libraries, subtitleMkv, liveSeek: Int?
        var mediaId, id, receiverID: String?
        var onlineCast: Int?
    }

    struct OnlinePlayback {
        let id = UUID().uuidString.lowercased()
        let live: Bool
        private var current: OnlineSnapshot?
        private var updated = ContinuousClock.now
        var stopped: Bool { current?.state == "STOPPED" }

        init(live: Bool) { self.live = live }

        mutating func update(_ message: Message) throws {
            guard !stopped, message.op == "onlineState", message.id == id else { return }
            // A receiver error may contain the media URL or query parameters.
            guard message.state != "ERROR" else {
                throw ReceiverError("电视播放失败，请检查电视网络或换一个片源。")
            }
            guard let state = message.state,
                  ["TRANSITIONING", "PLAYING", "PAUSED_PLAYBACK", "STOPPED"].contains(state),
                  let elapsed = message.elapsed, let duration = message.duration,
                  (0...Int(Int32.max)).contains(elapsed), (0...Int(Int32.max)).contains(duration) else {
                throw ReceiverError("电视端返回了无效的播放状态。")
            }
            current = (state, elapsed, duration)
            updated = .now
        }

        func snapshot(at now: ContinuousClock.Instant = .now) throws -> OnlineSnapshot? {
            guard stopped || now - updated < .seconds(6) else {
                throw ReceiverError("未收到电视播放状态，请检查电视或重新投屏。")
            }
            return current
        }
    }

    struct Playback {
        private var current: Snapshot
        private(set) var pending = true
        private var updated = ContinuousClock.now

        init(uri: String, duration: Int) {
            current = ("TRANSITIONING", 0, max(0, duration), uri)
        }

        mutating func update(_ message: Message) throws {
            guard message.op == "state", let state = message.state, let uri = message.url,
                  let elapsed = message.elapsed, let duration = message.duration,
                  (0...Int(Int32.max)).contains(elapsed), (0...Int(Int32.max)).contains(duration),
                  ["PLAYING", "PAUSED_PLAYBACK", "STOPPED", "TRANSITIONING", "ERROR"].contains(state) else {
                throw ReceiverError("电视端返回了无效的播放状态。")
            }
            // An idle or old stream heartbeat can already be queued when load is sent.
            if pending && uri != current.uri && !(state == "ERROR" && uri.isEmpty) { return }
            if state == "ERROR" {
                let reason = message.error.flatMap { $0.isEmpty ? nil : $0 } ?? "请检查视频格式和网络连接"
                throw ReceiverError("电视端播放失败：\(reason)")
            }
            pending = false
            current = (state, elapsed, duration, uri)
            updated = .now
        }

        func snapshot(at now: ContinuousClock.Instant = .now) throws -> Snapshot {
            guard now - updated < .seconds(6) else {
                throw ReceiverError("电视端播放状态超时，请检查连接或重新投屏。")
            }
            return current
        }
    }
}
