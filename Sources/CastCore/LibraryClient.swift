import Foundation
import SystemConfiguration

/// Keep browsing separate from playback. The caller owns reconnection and
/// cancels run() to stop sharing, including during the initial handshake.
@MainActor public final class LibraryClient {
    private static let limit = 64 * 1024
    private let defaults: UserDefaults
    private let deviceName: String?

    public init(defaults: UserDefaults = .standard, deviceName: String? = nil) {
        self.defaults = defaults
        self.deviceName = deviceName
    }

    private func channel(_ tv: Renderer) throws -> (URLSession, URLSessionWebSocketTask) {
        try Task.checkCancellation()
        guard tv.isReceiver, tv.controlURL.scheme == "ws", tv.controlURL.host == tv.ip,
              tv.controlURL.path == "/player" else { throw Failure("请选择 MiTVCast TV 接收端。") }
        let config = URLSessionConfiguration.ephemeral
        config.connectionProxyDictionary = ["HTTPEnable": false, "HTTPSEnable": false, "SOCKSEnable": false,
                                            "ProxyAutoConfigEnable": false, "ProxyAutoDiscoveryEnable": false]
        config.urlCredentialStorage = nil
        config.httpShouldSetCookies = false
        let session = URLSession(configuration: config, delegate: NoRedirect(), delegateQueue: nil)
        let socket = session.webSocketTask(with: tv.controlURL)
        socket.maximumMessageSize = Self.limit
        return (session, socket)
    }

    // Remains independent of the folder bookmark, TV address, and hardware.
    private var deviceID: String {
        let key = "MiTVCast.libraryDeviceID"
        if let id = defaults.string(forKey: key), Self.validID(id) { return id }
        let id = UUID().uuidString.lowercased()
        defaults.set(id, forKey: key)
        return id
    }

    public func run(tv: Renderer, name: String,
                    onConnected: @escaping @MainActor (String) throws -> Void,
                    browse: @escaping @MainActor (String, Int, Bool) async throws -> LibraryPage,
                    torrent: @escaping @MainActor (String) async throws -> Data = { _ in throw LibraryError.invalid },
                    select: @escaping @MainActor (String) async throws -> Void) async throws {
        try await run(tv: tv, name: name, onConnected: onConnected, browse: browse, torrent: torrent,
                      select: { id, _ in try await select(id) })
    }

    public func run(tv: Renderer, name: String,
                    onConnected: @escaping @MainActor (String) throws -> Void,
                    browse: @escaping @MainActor (String, Int, Bool) async throws -> LibraryPage,
                    torrent: @escaping @MainActor (String) async throws -> Data = { _ in throw LibraryError.invalid },
                    thumbnail: @escaping @MainActor (String) async -> Data? = { _ in nil },
                    select: @escaping @MainActor (String, String?) async throws -> Void) async throws {
        try await run(tv: tv, name: name, onConnected: onConnected, browse: browse, torrent: torrent,
                      thumbnail: { id, _ in await thumbnail(id) }, select: select)
    }

    public func run(tv: Renderer, name: String,
                    onConnected: @escaping @MainActor (String) throws -> Void,
                    browse: @escaping @MainActor (String, Int, Bool) async throws -> LibraryPage,
                    torrent: @escaping @MainActor (String) async throws -> Data = { _ in throw LibraryError.invalid },
                    thumbnail: @escaping @MainActor (String, LibraryThumbnailProfile) async -> Data?,
                    select: @escaping @MainActor (String, String?) async throws -> Void) async throws {
        let (session, socket) = try channel(tv)
        defer {
            socket.cancel(with: .goingAway, reason: nil)
            session.invalidateAndCancel()
        }
        do {
            try await withTaskCancellationHandler {
                let hello = try await announce(socket, name: name, onConnected: onConnected)
                let supportsTorrents = hello.torrent == 1
                let supportsThumbnails = hello.libraries == 1 && hello.thumbnail == 1
                // Receivers up to 1.11 reject unknown keys in a page entry.
                let supportsEpisodes = hello.episodes == 1
                var listedTorrents = Set<String>()
                var currentFiles = Set<String>()
                let pictures = ThumbnailQueue()
                var backdrop: Task<Void, Never>?
                let pinger = Self.keepAlive(socket)
                defer { pinger.cancel(); pictures.cancel(); backdrop?.cancel() }
                while true {
                    let request = try await receive(socket)
                    try Task.checkCancellation()
                    // A second read of the same folder or torrent reuses its file ID.
                    // Preserve the per-request token on every response, including errors.
                    let requestID = hello.libraries == 1 ? request.requestId.flatMap {
                        Self.validID($0) ? $0 : nil
                    } : nil
                    let reply: URLSessionWebSocketTask.Message
                    var nextFiles: Set<String>?
                    // The newest focused item supersedes the previous background,
                    // but neither image channel invalidates the other.
                    if request.op != "thumbnail" {
                        backdrop?.cancel()
                        if request.op != "backdrop" { pictures.cancel() }
                    }
                    do {
                        guard let id = request.id else { throw Failure("电视端请求无效。") }
                        switch request.op {
                        case "browse":
                            currentFiles.removeAll()
                            guard id.isEmpty || Self.validID(id), let offset = request.offset,
                                  (0...Int(Int32.max)).contains(offset) else {
                                throw Failure("文件夹或页码无效。")
                            }
                            let page = try await browse(id, offset, supportsTorrents)
                            reply = try encodePage(page, id: id, requestID: requestID, episodes: supportsEpisodes)
                            if supportsThumbnails {
                                nextFiles = Set(page.items.filter {
                                    !$0.folder || (supportsEpisodes && $0.episodes != nil)
                                }.map(\.id))
                            }
                            if supportsTorrents {
                                for item in page.items where !item.folder && item.name.lowercased().hasSuffix(".torrent") {
                                    listedTorrents.insert(item.id)
                                }
                            }
                        case "thumbnail":
                            guard supportsThumbnails, Self.validID(id), let requestID else {
                                throw Failure("缩略图请求无效。")
                            }
                            if currentFiles.contains(id), pictures.enqueue({
                                let data = await thumbnail(id, supportsEpisodes ? .television : .legacyTV)
                                guard !Task.isCancelled else { return }
                                try? await socket.send(self.picture(id, requestID, data))
                            }) { continue }
                            reply = try picture(id, requestID, nil)
                        case "backdrop":
                            guard supportsThumbnails, hello.backdrop == 1, Self.validID(id), let requestID else {
                                throw Failure("背景图请求无效。")
                            }
                            let granted = currentFiles.contains(id)
                            backdrop = Task {
                                guard !Task.isCancelled else { return }
                                let image = granted ? await thumbnail(id, .backdrop) : nil
                                let bytes = image.flatMap { $0.count <= LibraryThumbnailProfile.backdrop.byteLimit ? $0 : nil }
                                try? await self.sendChunks(bytes ?? Data(), op: "backdrop", id: id, requestID: requestID, to: socket)
                            }
                            continue
                        case "torrent":
                            guard supportsTorrents, listedTorrents.contains(id) else { throw LibraryError.invalid }
                            let bytes = try await torrent(id)
                            guard (1...VideoLibrary.torrentLimit).contains(bytes.count) else { throw LibraryError.invalid }
                            try await sendChunks(bytes, op: "torrent", id: id, requestID: requestID, to: socket)
                            continue
                        case "select":
                            guard Self.validID(id), !listedTorrents.contains(id) else { throw Failure("视频编号无效。") }
                            guard hello.libraries != 1 || requestID != nil else { throw Failure("选片请求编号无效。") }
                            try await select(id, requestID)
                            continue // Playback opens on its own connection.
                        default:
                            throw Failure("电视端请求无效。")
                        }
                    } catch {
                        try Task.checkCancellation()
                        // A system error can contain a full local path or URL.
                        let reason = (error as? LibraryError)?.errorDescription ?? (error as? Failure)?.message ?? ""
                        let safe = Self.clean(reason, fallback: "无法打开此项目，请在 Mac 上检查共享文件夹。")
                        reply = try encode(["op": "libraryError", "error": safe], requestID: requestID)
                    }
                    try Task.checkCancellation()
                    try await socket.send(reply)
                    if let nextFiles { currentFiles = nextFiles }
                }
            } onCancel: { socket.cancel() }
        } catch {
            try Task.checkCancellation()
            throw error
        }
    }

    /// A VOD connection cannot be used to browse files or control playback.
    public func runVod(tv: Renderer, sites: [VodSite], expectedID: String?,
                       onConnected: @escaping @MainActor (String) throws -> Void,
                       load: @escaping (URL, OnlineKind) async throws -> OnlinePage = OnlineRequest.load) async throws {
        guard (1...64).contains(sites.count) else { throw OnlineError.sourceLimit }
        let (session, socket) = try channel(tv)
        defer {
            socket.cancel(with: .goingAway, reason: nil)
            session.invalidateAndCancel()
        }
        try await withTaskCancellationHandler {
            let deadline = Self.timeout(socket)
            defer { deadline.cancel() }
            socket.resume()
            let hello = try await receive(socket)
            guard hello.op == "hello", hello.version == 1, hello.vodCatalog == 1,
                  let id = hello.receiverID, Self.validID(id) else {
                throw Failure("请将电视端 MiTVCast 更新到支持共享影视订阅的版本。")
            }
            if let expected = expectedID ?? tv.receiverID, expected.lowercased() != id.lowercased() {
                throw Failure("电视的设备标识已变化，请重新选择共享电视。")
            }
            try Task.checkCancellation()
            try onConnected(id)
            for site in sites {
                try Task.checkCancellation()
                var offer: [String: Any] = ["op": "vodOffer", "deviceId": deviceID,
                                            "source": site.source, "name": site.name]
                if hello.cinema == 1 { offer["cinema"] = 1 }
                try await socket.send(encode(offer))
            }
            deadline.cancel()
            let pinger = Self.keepAlive(socket)
            defer { pinger.cancel() }
            let catalog = VodCatalog(sites: sites, load: load)
            let relay = CinemaRelay(sites)
            var active = [String: Task<Void, Never>]()
            defer { active.values.forEach { $0.cancel() } }
            while true {
                let request = try await receive(socket)
                guard let token = request.requestId, Self.validID(token),
                      let source = request.source else { throw OnlineError.unsupported }
                if request.op == "cinema", hello.cinema == 1, let query = request.query {
                    guard active[token] == nil, active.count < 12 else { throw OnlineError.sourceLimit }
                    active[token] = Task { @MainActor in
                        defer { active[token] = nil }
                        let data = (try? await relay.read(source: source, query: query)) ?? Data()
                        do {
                            for frame in try CinemaRelay.frames(data, requestID: token) {
                                try Task.checkCancellation()
                                try await socket.send(.string(frame))
                            }
                        } catch { socket.cancel() }
                    }
                    continue
                }
                guard request.op == "vodBrowse", let id = request.id else { throw OnlineError.unsupported }
                let chunks = try await catalog.page(source: source, id: id, requestID: token)
                for chunk in chunks {
                    try Task.checkCancellation()
                    try await socket.send(.string(String(decoding: chunk, as: UTF8.self)))
                }
            }
        } onCancel: { socket.cancel() }
    }

    private func announce(_ socket: URLSessionWebSocketTask, name: String,
                          onConnected: @MainActor (String) throws -> Void) async throws -> Request {
        let deadline = Self.timeout(socket)
        defer { deadline.cancel() }
        socket.resume()
        let hello = try await receive(socket)
        guard hello.op == "hello", hello.version == 1, hello.library == 1,
              let device = hello.receiverID, Self.validID(device) else {
            throw Failure("该电视端不支持浏览共享文件夹，请更新 MiTVCast TV。")
        }
        // DHCP can reassign the TV's IP. Check the receiver before disclosing
        // even the display name of the shared directory.
        try Task.checkCancellation()
        try onConnected(device)
        try Task.checkCancellation()
        let title = Self.clean(name, fallback: "Mac 视频")
        var fields: [String: Any] = ["op": "library", "name": title]
        if hello.libraries == 1 {
            let computer = deviceName ?? (SCDynamicStoreCopyComputerName(nil, nil) as String?) ?? "Mac"
            fields["deviceId"] = deviceID
            fields["device"] = Self.clean(computer, fallback: "Mac", maxLength: 96)
            fields["platform"] = "macOS"
            if hello.thumbnail == 1 {
                fields["thumbnail"] = 1
                if hello.backdrop == 1 { fields["backdrop"] = 1 }
            }
        }
        try await socket.send(try encode(fields))
        return hello
    }

    private func picture(_ id: String, _ requestID: String, _ data: Data?) throws -> URLSessionWebSocketTask.Message {
        let jpeg = data.flatMap { $0.count <= LibraryThumbnailProfile.television.byteLimit ? $0.base64EncodedString() : nil }
        return try encode(["op": "thumbnail", "id": id, "data": jpeg ?? ""], requestID: requestID)
    }

    // Keep the WebSocket read loop free to cancel generation immediately on
    // navigation or playback. Never queue more work than a single page.
    @MainActor private final class ThumbnailQueue {
        private var pending = [@MainActor () async -> Void]()
        private var worker: Task<Void, Never>?

        func enqueue(_ work: @escaping @MainActor () async -> Void) -> Bool {
            guard pending.count < VideoLibrary.pageSize else { return false }
            pending.append(work)
            if worker == nil {
                worker = Task {
                    while !Task.isCancelled, !pending.isEmpty {
                        let next = pending.removeFirst()
                        await next()
                    }
                    if !Task.isCancelled { worker = nil }
                }
            }
            return true
        }

        func cancel() {
            pending.removeAll()
            worker?.cancel()
            worker = nil
        }
    }

    private func sendChunks(_ bytes: Data, op: String, id: String, requestID: String?,
                            to socket: URLSessionWebSocketTask) async throws {
        let chunkSize = 24 * 1024
        // Missing backgrounds still complete the request with one empty chunk.
        for offset in stride(from: 0, to: max(1, bytes.count), by: chunkSize) {
            try Task.checkCancellation()
            let start = bytes.startIndex + offset
            let chunk = bytes[start..<min(start + chunkSize, bytes.endIndex)]
            let message = try encode(["op": op, "id": id, "offset": offset,
                                      "total": bytes.count, "data": chunk.base64EncodedString()], requestID: requestID)
            try await socket.send(message)
        }
    }

    private static func keepAlive(_ socket: URLSessionWebSocketTask) -> Task<Void, Error> {
        Task {
            while !Task.isCancelled {
                try await Task.sleep(for: .seconds(15))
                let deadline = timeout(socket)
                socket.sendPing { error in
                    deadline.cancel()
                    if error != nil { socket.cancel() }
                }
            }
        }
    }

    private static func timeout(_ socket: URLSessionWebSocketTask) -> Task<Void, Error> {
        Task {
            try await Task.sleep(for: .seconds(6))
            socket.cancel()
        }
    }

    private struct Request: Decodable {
        let op: String
        let version, library, libraries, torrent, thumbnail, episodes, backdrop, vodCatalog: Int?
        let receiverID, id, requestId, source, query: String?
        let cinema: Int?
        let offset: Int?
    }

    private func receive(_ socket: URLSessionWebSocketTask) async throws -> Request {
        while true {
            try Task.checkCancellation()
            guard case .string(let text) = try await socket.receive(),
                  let request = try? JSONDecoder().decode(Request.self, from: Data(text.utf8)) else {
                throw Failure("无法识别电视端的共享请求。")
            }
            if request.op != "state", request.op != "heartbeat" { return request }
        }
    }

    private func encodePage(_ page: LibraryPage, id: String, requestID: String?,
                            episodes: Bool) throws -> URLSessionWebSocketTask.Message {
        // A directory may have shrunk. Send the actual page returned by the index.
        let offset = page.offset
        guard page.id == id, offset >= 0, page.total <= Int(Int32.max), page.total >= offset,
              page.items.count <= VideoLibrary.pageSize, page.items.count <= page.total - offset,
              !page.items.isEmpty || offset == page.total else {
            throw Failure("文件夹内容有变化，请重新打开。")
        }
        let items: [[String: Any]] = try page.items.map { item in
            guard Self.validID(item.id), item.size >= 0 else { throw Failure("文件信息无效。") }
            var fields: [String: Any] = ["id": item.id, "name": Self.clean(item.name, fallback: "未命名"),
                                         "folder": item.folder, "size": item.size]
            if episodes, item.folder, let count = item.episodes, (0...Int(Int32.max)).contains(count) {
                fields["episodes"] = count
            }
            return fields
        }
        return try encode(["op": "page", "id": id, "offset": offset, "total": page.total, "items": items],
                          requestID: requestID)
    }

    private func encode(_ fields: [String: Any], requestID: String? = nil) throws -> URLSessionWebSocketTask.Message {
        var message = fields
        if let requestID { message["requestId"] = requestID }
        let data = try JSONSerialization.data(withJSONObject: message, options: .withoutEscapingSlashes)
        guard data.count <= Self.limit else { throw Failure("本页文件信息过长。") }
        return .string(String(decoding: data, as: UTF8.self))
    }

    private static func validID(_ id: String) -> Bool {
        id.utf8.count == 36 && UUID(uuidString: id) != nil
    }

    private static func clean(_ value: String, fallback: String, maxLength: Int = 512) -> String {
        let clean = value.components(separatedBy: .controlCharacters).joined(separator: " ")
            .trimmingCharacters(in: .whitespacesAndNewlines)
        guard !clean.isEmpty, !clean.contains("/") else { return fallback }
        var units = clean.utf16.prefix(maxLength)
        if let last = units.last, UTF16.isLeadSurrogate(last) { units = units.dropLast() }
        return String(decoding: units, as: UTF16.self)
    }

    private struct Failure: LocalizedError {
        let message: String
        init(_ message: String) { self.message = message }
        var errorDescription: String? { message }
    }

    private final class NoRedirect: NSObject, URLSessionTaskDelegate {
        func urlSession(_ session: URLSession, task: URLSessionTask,
                        willPerformHTTPRedirection response: HTTPURLResponse,
                        newRequest request: URLRequest) async -> URLRequest? { nil }
    }
}
