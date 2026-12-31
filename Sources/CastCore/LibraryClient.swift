import Foundation

/// Keep browsing separate from playback. The caller owns reconnection and
/// cancels run() to stop sharing, including during the initial handshake.
@MainActor public final class LibraryClient {
    private static let limit = 64 * 1024

    public init() {}

    public func run(tv: Renderer, name: String,
                    onConnected: @escaping @MainActor (String) throws -> Void,
                    browse: @escaping @MainActor (String, Int) async throws -> LibraryPage,
                    select: @escaping @MainActor (String) async throws -> Void) async throws {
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
        defer {
            socket.cancel(with: .goingAway, reason: nil)
            session.invalidateAndCancel()
        }
        do {
            try await withTaskCancellationHandler {
                try await announce(socket, name: name, onConnected: onConnected)
                let pinger = Self.keepAlive(socket)
                defer { pinger.cancel() }
                while true {
                    let request = try await receive(socket)
                    try Task.checkCancellation()
                    let reply: URLSessionWebSocketTask.Message
                    do {
                        guard let id = request.id else { throw Failure("电视端请求无效。") }
                        switch request.op {
                        case "browse":
                            guard id.isEmpty || Self.validID(id), let offset = request.offset,
                                  (0...Int(Int32.max)).contains(offset) else {
                                throw Failure("文件夹或页码无效。")
                            }
                            let page = try await browse(id, offset)
                            reply = try encodePage(page, id: id)
                        case "select":
                            guard Self.validID(id) else { throw Failure("视频编号无效。") }
                            try await select(id)
                            continue // Playback opens on its own connection.
                        default:
                            throw Failure("电视端请求无效。")
                        }
                    } catch {
                        try Task.checkCancellation()
                        // A system error can contain a full local path or URL.
                        let reason = (error as? LibraryError)?.errorDescription ?? (error as? Failure)?.message ?? ""
                        let safe = Self.clean(reason, fallback: "无法打开此项目，请在 Mac 上检查共享文件夹。")
                        reply = try encode(["op": "libraryError", "error": safe])
                    }
                    try Task.checkCancellation()
                    try await socket.send(reply)
                }
            } onCancel: { socket.cancel() }
        } catch {
            try Task.checkCancellation()
            throw error
        }
    }

    private func announce(_ socket: URLSessionWebSocketTask, name: String,
                          onConnected: @MainActor (String) throws -> Void) async throws {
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
        try await socket.send(try encode(["op": "library", "name": title]))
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
        let version, library: Int?
        let receiverID, id: String?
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

    private func encodePage(_ page: LibraryPage, id: String) throws -> URLSessionWebSocketTask.Message {
        // A directory may have shrunk. Send the actual page returned by the index.
        let offset = page.offset
        guard page.id == id, offset >= 0, page.total <= Int(Int32.max), page.total >= offset,
              page.items.count <= VideoLibrary.pageSize, page.items.count <= page.total - offset,
              !page.items.isEmpty || offset == page.total else {
            throw Failure("文件夹内容有变化，请重新打开。")
        }
        let items: [[String: Any]] = try page.items.map { item in
            guard Self.validID(item.id), item.size >= 0 else { throw Failure("文件信息无效。") }
            return ["id": item.id, "name": Self.clean(item.name, fallback: "未命名"),
                    "folder": item.folder, "size": item.size]
        }
        return try encode(["op": "page", "id": id, "offset": offset, "total": page.total, "items": items])
    }

    private func encode(_ fields: [String: Any]) throws -> URLSessionWebSocketTask.Message {
        let data = try JSONSerialization.data(withJSONObject: fields)
        guard data.count <= Self.limit else { throw Failure("本页文件信息过长。") }
        return .string(String(decoding: data, as: UTF8.self))
    }

    private static func validID(_ id: String) -> Bool {
        id.utf8.count == 36 && UUID(uuidString: id) != nil
    }

    private static func clean(_ value: String, fallback: String) -> String {
        let clean = value.components(separatedBy: .controlCharacters).joined(separator: " ")
            .trimmingCharacters(in: .whitespacesAndNewlines)
        guard !clean.isEmpty, !clean.contains("/") else { return fallback }
        return String(decoding: clean.utf16.prefix(512), as: UTF16.self)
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
