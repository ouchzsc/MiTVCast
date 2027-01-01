import Foundation

/// Fetch only the small user-selected catalog. Media is streamed separately
/// through OnlineRelay, never buffered here or started by an imported entry.
public enum OnlineRequest {
    public static func load(_ url: URL, kind: OnlineKind) async throws -> OnlinePage {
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
        return try await fetch(url, kind: kind, session: session) { try await OnlineAddress.checkHost($0) }
    }

    static func fetch(_ url: URL, kind: OnlineKind, session: URLSession,
                      check: @Sendable (URL) async throws -> Void) async throws -> OnlinePage {
        let limit = 4 * 1024 * 1024
        var current = url
        for _ in 0..<4 {
            try Task.checkCancellation()
            try await check(current)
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
            return try OnlineCatalog.parse(data, source: current, kind: kind)
        }
        throw OnlineError.network
    }

    private final class NoRedirect: NSObject, URLSessionTaskDelegate {
        func urlSession(_ session: URLSession, task: URLSessionTask,
                        willPerformHTTPRedirection response: HTTPURLResponse,
                        newRequest request: URLRequest) async -> URLRequest? { nil }
    }
}
