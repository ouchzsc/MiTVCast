import CastCore
import Foundation
import Network

/// Give the demuxer a seekable URL without passing a peer's private stream URL
/// to a child process. Library mode permits only one fixed resource. Online
/// mode additionally resolves opaque paths issued from validated playlists.
final class LibraryPlayerRelay: @unchecked Sendable {
    private let queue = DispatchQueue(label: "MiTVCast.Player.Ranges")
    private let listener: NWListener
    private let target: URL
    private let path: String
    private let online: OnlineRoutes?
    private var clients = [UUID: Request]()
    private var pending: CheckedContinuation<URL, Error>?
    private var stopped = false

    convenience init(_ url: URL) throws {
        guard url.scheme == "http", let host = url.host, IPv4Address(host) != nil,
              let port = url.port, (1...65535).contains(port),
              url.user == nil, url.password == nil, url.fragment == nil,
              VideoServer.mimeType(for: url).hasPrefix("video/") else { throw URLError(.badURL) }
        try self.init(target: url, online: nil)
    }

    convenience init(online: OnlineRoutes) throws {
        try self.init(target: online.source, online: online)
    }

    private init(target: URL, online: OnlineRoutes?) throws {
        self.target = target
        self.online = online
        path = online?.root ?? "/\(UUID().uuidString)/media.\(target.pathExtension.lowercased())"
        let config = NWParameters.tcp
        config.requiredLocalEndpoint = .hostPort(host: .ipv4(.loopback), port: .any)
        listener = try NWListener(using: config)
    }

    func start() async throws -> URL {
        try await withCheckedThrowingContinuation { continuation in
            queue.async { [self] in
                guard !stopped, pending == nil, listener.state == .setup else {
                    continuation.resume(throwing: CancellationError()); return
                }
                pending = continuation
                listener.stateUpdateHandler = { [weak self] state in
                    guard let self, !self.stopped else { return }
                    switch state {
                    case .ready:
                        guard let port = self.listener.port,
                              let url = URL(string: "http://127.0.0.1:\(port.rawValue)\(self.path)")
                        else { self.finish(); return }
                        self.pending?.resume(returning: url)
                        self.pending = nil
                    case .failed, .cancelled, .waiting: self.finish()
                    default: break
                    }
                }
                listener.newConnectionHandler = { [weak self] connection in
                    guard let self, !self.stopped, self.clients.count < 8,
                          case .hostPort(.ipv4(.loopback), _) = connection.endpoint else {
                        connection.cancel(); return
                    }
                    let id = UUID()
                    let request = Request(connection, target: self.target, path: self.path, queue: self.queue,
                                          online: self.online) {
                        [weak self] in self?.clients[id] = nil
                    }
                    self.clients[id] = request
                    request.start()
                }
                listener.start(queue: queue)
            }
        }
    }

    func stop() {
        queue.sync { finish() }
    }

    private func finish() {
        guard !stopped else { return }
        stopped = true
        pending?.resume(throwing: CancellationError())
        pending = nil
        listener.cancel()
        for request in Array(clients.values) { request.cancel() }
    }

    // All delegate and network callbacks use the same serial queue.
    private final class Request: NSObject, URLSessionDataDelegate, @unchecked Sendable {
        let connection: NWConnection
        var target: URL
        let path: String
        let queue: DispatchQueue
        let online: OnlineRoutes?
        var resource: OnlineRoutes.Resource?
        var checking: Task<Void, Never>?
        var playlist = Data()
        let done: () -> Void
        var session: URLSession?
        var cancelled = false
        var method = ""
        var requested: String?

        init(_ connection: NWConnection, target: URL, path: String, queue: DispatchQueue,
             online: OnlineRoutes?, done: @escaping () -> Void) {
            self.connection = connection
            self.target = target
            self.path = path
            self.queue = queue
            self.online = online
            self.done = done
        }

        func start() {
            connection.stateUpdateHandler = { [weak self] state in
                if case .failed = state { self?.cancel() }
            }
            connection.start(queue: queue)
            queue.asyncAfter(deadline: .now() + 5) { [weak self] in
                if self?.session == nil { self?.cancel() }
            }
            read(Data())
        }

        func cancel() {
            guard !cancelled else { return }
            cancelled = true
            checking?.cancel()
            session?.invalidateAndCancel()
            session = nil
            connection.cancel()
            done()
        }

        private func read(_ prefix: Data) {
            connection.receive(minimumIncompleteLength: 1, maximumLength: 8192) { [weak self] data, _, _, error in
                guard let self, !self.cancelled else { return }
                guard error == nil, let data, !data.isEmpty, data.count + prefix.count <= 8192 else {
                    self.cancel(); return
                }
                let buffer = prefix + data
                guard let end = buffer.range(of: Data("\r\n\r\n".utf8)) else { self.read(buffer); return }
                let lines = String(decoding: buffer[..<end.lowerBound], as: UTF8.self).components(separatedBy: "\r\n")
                let request = lines[0].split(separator: " ")
                guard request.count == 3, ["GET", "HEAD"].contains(request[0]) else {
                    self.cancel(); return
                }
                self.method = String(request[0])
                let ranges = lines.filter { $0.lowercased().hasPrefix("range:") }
                guard ranges.count < 2 else { self.cancel(); return }
                if let range = ranges.first {
                    let value = range.dropFirst(6).trimmingCharacters(in: .whitespaces)
                    guard value != "bytes=-", value.range(of: #"^bytes=[0-9]{0,19}-[0-9]{0,19}\z"#, options: .regularExpression) != nil
                    else { self.cancel(); return }
                    self.requested = value
                }
                guard let online = self.online else {
                    guard request[1] == self.path else { self.cancel(); return }
                    self.fetch()
                    return
                }
                guard let resource = online.lookup(String(request[1])) else { self.cancel(); return }
                self.resource = resource
                self.target = resource.url
                let verify = online.checkHost, queue = self.queue
                self.checking = Task { [weak self] in
                    do {
                        try await verify(resource.url)
                        try Task.checkCancellation()
                        queue.async { [weak self] in self?.fetch() }
                    } catch {
                        queue.async { [weak self] in self?.cancel() }
                    }
                }
            }
        }

        private func fetch() {
            guard !cancelled else { return }
            var source = URLRequest(url: target)
            // A partial upstream playlist could contain unrewritten URLs. Always
            // obtain and validate the entire manifest, even for a local HEAD.
            if resource?.kind != .playlist {
                source.httpMethod = method
                source.setValue(requested, forHTTPHeaderField: "Range")
            }
            source.setValue("identity", forHTTPHeaderField: "Accept-Encoding")
            let config = URLSessionConfiguration.ephemeral
            config.urlCredentialStorage = nil
            config.httpCookieStorage = nil
            config.httpShouldSetCookies = false
            config.urlCache = nil
            config.connectionProxyDictionary = ["HTTPEnable": false, "HTTPSEnable": false, "SOCKSEnable": false,
                                                 "ProxyAutoConfigEnable": false, "ProxyAutoDiscoveryEnable": false]
            config.timeoutIntervalForRequest = 15
            if resource?.kind == .playlist { config.timeoutIntervalForResource = 20 }
            let callbacks = OperationQueue()
            callbacks.maxConcurrentOperationCount = 1
            callbacks.underlyingQueue = queue
            session = URLSession(configuration: config, delegate: self, delegateQueue: callbacks)
            session?.dataTask(with: source).resume()
        }

        func urlSession(_ session: URLSession, task: URLSessionTask, didReceive challenge: URLAuthenticationChallenge,
                        completionHandler: @escaping (URLSession.AuthChallengeDisposition, URLCredential?) -> Void) {
            let trust = challenge.protectionSpace.authenticationMethod == NSURLAuthenticationMethodServerTrust
            completionHandler(trust ? .performDefaultHandling : .cancelAuthenticationChallenge, nil)
        }

        func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
                        newRequest request: URLRequest, completionHandler: @escaping (URLRequest?) -> Void) {
            completionHandler(nil)
        }

        func urlSession(_ session: URLSession, dataTask: URLSessionDataTask, didReceive response: URLResponse,
                        completionHandler: @escaping (URLSession.ResponseDisposition) -> Void) {
            guard !cancelled, let http = response as? HTTPURLResponse, http.url == target,
                  [200, 206].contains(http.statusCode),
                  (http.value(forHTTPHeaderField: "Content-Encoding") ?? "identity").lowercased() == "identity" else {
                completionHandler(.cancel); cancel(); return
            }
            let length = http.value(forHTTPHeaderField: "Content-Length").flatMap(Int64.init)
            let type: String
            if let resource {
                guard let safeType = resource.contentType(http.mimeType) else {
                    completionHandler(.cancel); cancel(); return
                }
                type = safeType
                if resource.kind == .playlist {
                    guard http.statusCode == 200, length ?? 0 <= OnlineRoutes.playlistLimit else {
                        completionHandler(.cancel); cancel(); return
                    }
                    completionHandler(.allow)
                    return
                }
            } else {
                if let mime = http.mimeType?.lowercased(), !mime.hasPrefix("video/"),
                   mime != "application/octet-stream", mime != "application/x-matroska" {
                    completionHandler(.cancel); cancel(); return
                }
                type = VideoServer.mimeType(for: target)
            }
            guard length.map({ $0 > 0 }) ?? (resource != nil && http.statusCode == 200) else {
                completionHandler(.cancel); cancel(); return
            }
            let partial = http.statusCode == 206
            var header = partial ? "HTTP/1.1 206 Partial Content\r\n" : "HTTP/1.1 200 OK\r\n"
            if partial {
                guard let range = http.value(forHTTPHeaderField: "Content-Range"),
                      let requested, let length, Self.validRange(range, requested: requested, length: length)
                else { completionHandler(.cancel); cancel(); return }
                header += "Content-Range: \(range)\r\n"
            }
            header += "Content-Type: \(type)\r\n"
            if let length { header += "Content-Length: \(length)\r\n" }
            if online != nil { header += "Cache-Control: no-store\r\n" }
            header += "Accept-Ranges: bytes\r\nConnection: close\r\n\r\n"
            connection.send(content: Data(header.utf8), completion: .contentProcessed { [weak self] error in
                completionHandler(error == nil && self?.cancelled == false ? .allow : .cancel)
            })
        }

        static func validRange(_ response: String, requested: String, length: Int64) -> Bool {
            guard response.hasPrefix("bytes "), requested.hasPrefix("bytes=") else { return false }
            let range = response.dropFirst(6).split(omittingEmptySubsequences: false) { $0 == "-" || $0 == "/" }
            let request = requested.dropFirst(6).split(separator: "-", omittingEmptySubsequences: false)
            guard range.count == 3, request.count == 2, let start = Int64(range[0]), let end = Int64(range[1]),
                  let size = Int64(range[2]), start >= 0, end >= start, end < size, end - start + 1 == length
            else { return false }
            if request[0].isEmpty {
                guard let suffix = Int64(request[1]), suffix > 0 else { return false }
                return end == size - 1 && length == min(suffix, size)
            }
            return Int64(request[0]) == start && (request[1].isEmpty || end <= (Int64(request[1]) ?? -1))
        }

        func urlSession(_ session: URLSession, dataTask: URLSessionDataTask, didReceive data: Data) {
            guard !cancelled else { return }
            if resource?.kind == .playlist {
                guard playlist.count + data.count <= OnlineRoutes.playlistLimit else { cancel(); return }
                playlist.append(data)
                return
            }
            guard method != "HEAD" else { return }
            // Apply back pressure as the player buffers or pauses.
            dataTask.suspend()
            connection.send(content: data, completion: .contentProcessed { [weak self] error in
                guard let self, !self.cancelled else { return }
                if error != nil { self.cancel() } else { dataTask.resume() }
            })
        }

        func urlSession(_ session: URLSession, task: URLSessionTask, didCompleteWithError error: Error?) {
            guard !cancelled else { return }
            var content: Data?
            if let online, resource?.kind == .playlist {
                guard error == nil, let body = try? online.rewrite(playlist, from: target) else { cancel(); return }
                let header = "HTTP/1.1 200 OK\r\nContent-Type: application/vnd.apple.mpegurl\r\n" +
                    "Content-Length: \(body.count)\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n"
                content = Data(header.utf8)
                if method == "GET" { content?.append(body) }
            }
            connection.send(content: content, contentContext: .finalMessage, isComplete: true,
                            completion: .contentProcessed { [weak self] _ in self?.cancel() })
        }
    }
}
