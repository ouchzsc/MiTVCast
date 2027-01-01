import CastCore
import Foundation
import Network
@testable import MiTVCast

/// Offline origin for relay and AVPlayer tests. No requests can leave this
/// loopback listener, including URLs supplied by a synthetic child playlist.
final class RelayTestOrigin: @unchecked Sendable {
    private let listener: NWListener
    private let queue = DispatchQueue(label: "Test.OnlineRelay.Origin")
    private let files: [String: Data]
    private var clients = [UUID: NWConnection]()
    private var requests = [String]()
    var received: [String] { queue.sync { requests } }

    init(files: [String: Data]) throws {
        self.files = files
        let parameters = NWParameters.tcp
        parameters.requiredLocalEndpoint = .hostPort(host: .ipv4(.loopback), port: .any)
        listener = try NWListener(using: parameters)
    }

    func start() async throws -> URL {
        listener.newConnectionHandler = { [weak self] connection in
            guard let self, case .hostPort(.ipv4(.loopback), _) = connection.endpoint else {
                connection.cancel()
                return
            }
            let id = UUID()
            self.clients[id] = connection
            connection.start(queue: self.queue)
            self.read(id, Data())
        }
        listener.start(queue: queue)
        for _ in 0..<200 {
            if listener.state == .ready, let port = listener.port, port.rawValue > 0,
               let base = URL(string: "http://127.0.0.1:\(port.rawValue)/") {
                return base
            }
            try await Task.sleep(for: .milliseconds(10))
        }
        throw OnlineError.network
    }

    func relay(_ url: URL) throws -> OnlineRelay {
        guard let port = listener.port?.rawValue else { throw OnlineError.network }
        let resolve: OnlineRoutes.Resolve = { raw, base in
            guard let address = URL(string: raw, relativeTo: base)?.absoluteURL,
                  address.scheme == "http", address.host == "127.0.0.1", address.port == Int(port),
                  address.user == nil, address.password == nil, address.fragment == nil else { return nil }
            return address
        }
        return try OnlineRelay(url, resolve: resolve, checkHost: { address in
            guard resolve(address.absoluteString, nil) == address else { throw OnlineError.invalidURL }
        })
    }

    func stop() {
        queue.sync {
            listener.cancel()
            clients.values.forEach { $0.cancel() }
            clients.removeAll()
        }
    }

    private func read(_ id: UUID, _ prefix: Data) {
        clients[id]?.receive(minimumIncompleteLength: 1, maximumLength: 8192) { [weak self] data, _, _, error in
            guard let self, let connection = self.clients[id] else { return }
            guard error == nil, let data, !data.isEmpty, prefix.count + data.count <= 16384 else {
                self.clients.removeValue(forKey: id)?.cancel()
                return
            }
            let buffer = prefix + data
            guard let end = buffer.range(of: Data("\r\n\r\n".utf8)) else { self.read(id, buffer); return }
            let request = String(decoding: buffer[..<end.lowerBound], as: UTF8.self)
            self.requests.append(request)
            connection.send(content: self.response(request), contentContext: .finalMessage, isComplete: true,
                            completion: .contentProcessed { [weak self] _ in self?.clients.removeValue(forKey: id)?.cancel() })
        }
    }

    private func response(_ raw: String) -> Data {
        let lines = raw.components(separatedBy: "\r\n")
        let fields = lines[0].split(separator: " ")
        guard fields.count == 3 else { return Data() }
        let path = String(fields[1].prefix { $0 != "?" })
        if path == "/redirect.mp4" {
            return Data("HTTP/1.1 302 Found\r\nLocation: /video.mp4\r\nContent-Length: 0\r\nConnection: close\r\n\r\n".utf8)
        }
        guard let file = files[path] else {
            return Data("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n".utf8)
        }
        let mime = [".mp4": "video/mp4", ".ts": "video/mp2t", ".m3u8": "application/vnd.apple.mpegurl"]
            .first(where: { path.hasSuffix($0.key) })?.value ?? "application/octet-stream"
        var status = "200 OK", rangeHeader = ""
        var range = 0..<file.count
        if let line = lines.first(where: { $0.lowercased().hasPrefix("range: bytes=") }) {
            let parts = line.dropFirst("range: bytes=".count).split(separator: "-", omittingEmptySubsequences: false)
            if parts.count == 2, let start = Int(parts[0]), start >= 0, start < file.count {
                let end = min(Int(parts[1]) ?? file.count - 1, file.count - 1)
                if end >= start {
                    status = "206 Partial Content"
                    range = start..<(end + 1)
                    rangeHeader = "Content-Range: bytes \(start)-\(end)/\(file.count)\r\n"
                }
            }
        }
        let headers = "HTTP/1.1 \(status)\r\nContent-Type: \(mime)\r\nContent-Length: \(range.count)\r\n" +
            rangeHeader + "Set-Cookie: demo=origin\r\nAccept-Ranges: bytes\r\nConnection: close\r\n\r\n"
        return Data(headers.utf8) + (fields[0] == "HEAD" ? Data() : file.subdata(in: range))
    }
}
