import Foundation
#if canImport(PinnedCatalog)
import PinnedCatalog
#endif

/// Fetch only the small user-selected catalog. Media is streamed separately
/// through OnlineRelay, never buffered here or started by an imported entry.
public enum OnlineRequest {
    private static let limit = 4 * 1024 * 1024

    public static func load(_ url: URL, kind: OnlineKind) async throws -> OnlinePage {
        let (data, source) = try await catalogData(url, vod: kind == .vod)
        return try OnlineCatalog.parse(data, source: source, kind: kind)
    }

    /// Catalog clients that need additional provider metadata share the same
    /// validation, redirect limits and size limit as the playlist parser.
    public static func catalogData(_ url: URL, vod: Bool = false) async throws -> (data: Data, source: URL) {
        let config = URLSessionConfiguration.ephemeral
        config.urlCache = nil
        config.httpCookieStorage = nil
        config.urlCredentialStorage = nil
        config.httpShouldSetCookies = false
        config.timeoutIntervalForRequest = 12
        config.timeoutIntervalForResource = 25
        config.connectionProxyDictionary = ["HTTPEnable": false, "HTTPSEnable": false, "SOCKSEnable": false,
                                             "ProxyAutoConfigEnable": false, "ProxyAutoDiscoveryEnable": false]
        let session = URLSession(configuration: config, delegate: NoRedirect(), delegateQueue: nil)
        defer { session.invalidateAndCancel() }
        return try await download(url, session: session) { current, initial in
            #if canImport(PinnedCatalog)
            // Redirects, artwork and other requests retain the strict all-address policy.
            if vod, initial, canPinCatalog(current) {
                if let ip = try await OnlineAddress.checkedHost(current, allowCatalogPin: true) {
                    return try await pinnedData(current, ip: ip)
                }
                return nil
            }
            #endif
            try await OnlineAddress.checkHost(current)
            return nil
        }
    }

    static func canPinCatalog(_ url: URL) -> Bool {
        guard OnlineAddress.resolve(url.absoluteString) != nil, (url.port ?? 443) == 443,
              let parts = URLComponents(url: url, resolvingAgainstBaseURL: false),
              parts.percentEncodedPath == "/api.php/provide/vod/" else { return false }
        let operations = (parts.queryItems ?? []).filter { $0.name.lowercased() == "ac" }
        return operations.isEmpty || (operations.count == 1 && ["list", "detail"].contains(operations[0].value ?? ""))
    }

    #if canImport(PinnedCatalog)
    private static func pinnedData(_ url: URL, ip: UInt32) async throws -> Data {
        guard let host = url.host(percentEncoded: true) else { throw OnlineError.invalidURL }
        let task = Task.detached(priority: .utility) {
            try Task.checkCancellation()
            var data = Data(count: limit)
            let count = data.withUnsafeMutableBytes { buffer in
                mitv_fetch_catalog(url.absoluteString, host, ip, buffer.baseAddress, buffer.count,
                                   { Task.isCancelled ? 1 : 0 })
            }
            try Task.checkCancellation()
            guard count > 0 else { throw count < 0 ? OnlineError.tooLarge : OnlineError.network }
            data.count = Int(count)
            return data
        }
        return try await withTaskCancellationHandler { try await task.value } onCancel: { task.cancel() }
    }
    #endif

    static func fetch(_ url: URL, kind: OnlineKind, session: URLSession,
                      check: @Sendable (URL) async throws -> Void) async throws -> OnlinePage {
        let (data, source) = try await download(url, session: session) { current, _ in
            try await check(current)
            return nil
        }
        return try OnlineCatalog.parse(data, source: source, kind: kind)
    }

    private static func download(_ url: URL, session: URLSession,
                                 check: @Sendable (URL, Bool) async throws -> Data?) async throws -> (Data, URL) {
        var current = url
        for hop in 0..<4 {
            try Task.checkCancellation()
            if let data = try await check(current, hop == 0) { return (data, current) }
            let (bytes, raw) = try await session.bytes(from: current)
            guard let response = raw as? HTTPURLResponse, response.url == current else { throw OnlineError.network }
            if [301, 302, 303, 307, 308].contains(response.statusCode) {
                bytes.task.cancel()
                guard let location = response.value(forHTTPHeaderField: "Location"),
                      let next = OnlineAddress.resolve(location, relativeTo: current) else { throw OnlineError.invalidURL }
                current = next
                continue
            }
            guard response.statusCode == 200 else { throw OnlineError.network }
            guard response.expectedContentLength <= limit else { throw OnlineError.tooLarge }
            var data = Data()
            for try await byte in bytes {
                guard data.count < limit else { throw OnlineError.tooLarge }
                data.append(byte)
            }
            try Task.checkCancellation()
            return (data, current)
        }
        throw OnlineError.network
    }

    private final class NoRedirect: NSObject, URLSessionTaskDelegate {
        func urlSession(_ session: URLSession, task: URLSessionTask,
                        willPerformHTTPRedirection response: HTTPURLResponse,
                        newRequest request: URLRequest) async -> URLRequest? { nil }
    }
}
