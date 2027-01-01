import CastCore
import Foundation

enum OnlineHealth: Sendable, Equatable {
    case available, unavailable, unknown
}

/// A manual availability check reads at most two small HLS manifests. Media
/// URLs (including individual HLS segments) are never opened with GET.
enum OnlineProbe {
    private static let manifestLimit = 256 * 1024
    typealias Fetch = @Sendable (URLRequest) async throws -> Reply

    struct Reply: Sendable {
        let status: Int
        let mime: String?
        let data: Data
        let length: Int64?

        init(_ status: Int, mime: String? = nil, data: Data = Data(), length: Int64? = nil) {
            self.status = status
            self.mime = mime?.lowercased()
            self.data = data
            self.length = length
        }
    }

    static func check(_ url: URL) async -> OnlineHealth {
        await evaluate(url, verify: { try await OnlineAddress.checkHost($0) }, fetch: { try await load($0) })
    }

    static func evaluate(_ url: URL, budget: Duration = .seconds(5),
                         verify: @escaping OnlineRoutes.CheckHost, fetch: @escaping Fetch) async -> OnlineHealth {
        guard !Task.isCancelled else { return .unknown }
        guard OnlineAddress.isMedia(url, kind: .vod), let source = OnlineAddress.resolve(url.absoluteString)
        else { return .unavailable }

        // A system DNS lookup may outlive cancellation. Stop waiting at the
        // deadline and always recheck cancellation before any network access.
        let (results, output) = AsyncStream<OnlineHealth>.makeStream(bufferingPolicy: .bufferingOldest(1))
        let timeout = Task {
            try await Task.sleep(for: budget)
            output.finish()
        }
        let worker = Task {
            let kind: OnlineRoutes.Resource.Kind = source.pathExtension.lowercased() == "m3u8" ? .playlist : .video
            let result = await inspect(.init(url: source, kind: kind), followVariant: true, verify: verify, fetch: fetch)
            output.yield(result)
            output.finish()
        }
        defer { timeout.cancel(); worker.cancel(); output.finish() }
        var iterator = results.makeAsyncIterator()
        let result = await iterator.next()
        return Task.isCancelled ? .unknown : result ?? .unknown
    }

    private static func inspect(_ resource: OnlineRoutes.Resource, followVariant: Bool, liveSegment: Bool = false,
                                verify: @escaping OnlineRoutes.CheckHost, fetch: @escaping Fetch) async -> OnlineHealth {
        do {
            try Task.checkCancellation()
            let url = resource.url
            let manifest = resource.kind == .playlist
            guard !manifest || url.pathExtension.lowercased() == "m3u8" else { return .unknown }
            // A public-looking name can temporarily resolve to a blocked
            // address. Never connect in this case, but allow a later retry.
            do { try await verify(url) } catch { return .unknown }
            try Task.checkCancellation()
            var request = URLRequest(url: url, cachePolicy: .reloadIgnoringLocalCacheData, timeoutInterval: 3)
            request.httpMethod = manifest ? "GET" : "HEAD"
            request.setValue("identity", forHTTPHeaderField: "Accept-Encoding")
            let reply = try await fetch(request)
            try Task.checkCancellation()
            switch reply.status {
            case 301, 302, 303, 307, 308, 204, 205: return .unavailable
            case 404, 410: return liveSegment ? .unknown : .unavailable
            case 401, 403: return manifest ? .unavailable : .unknown
            case 200: break
            case 206 where !manifest: break
            default: return .unknown
            }
            guard manifest else {
                guard resource.contentType(reply.mime) != nil else { return .unavailable }
                return reply.length == 0 || reply.mime == nil ? .unknown : .available
            }
            guard usableManifestType(reply.mime) else { return .unavailable }
            let size = max(Int64(reply.data.count), reply.length ?? 0)
            guard size <= manifestLimit else {
                return size > OnlineRoutes.playlistLimit ? .unavailable : .unknown
            }
            // Reuse the player's exact parser and address policy, including
            // quoted key/init URLs. Only plain lines are variants or media.
            let routes = OnlineRoutes(url, resolve: { OnlineAddress.resolve($0, relativeTo: $1) }, checkHost: verify)
            let rewritten = try routes.rewrite(reply.data, from: url)
            let lines = String(decoding: rewritten, as: UTF8.self).split(separator: "\n")
            let entries = lines.compactMap { $0.first == "#" ? nil : routes.lookup(String($0)) }
            guard let first = entries.first else { return .unknown }
            if first.kind == .playlist {
                guard followVariant, first.url != url else { return .unknown }
                let result = await inspect(first, followVariant: false, verify: verify, fetch: fetch)
                // Another rendition may work even if this variant is gone.
                return entries.count > 1 && result == .unavailable ? .unknown : result
            }
            let live = !lines.contains("#EXT-X-ENDLIST")
            let segment = live ? entries.last ?? first : first
            guard segment.kind == .segment else { return .unknown }
            // A live segment can expire between reading the list and probing it.
            return await inspect(segment, followVariant: false, liveSegment: live, verify: verify, fetch: fetch)
        } catch OnlineError.empty {
            return .unknown
        } catch OnlineError.invalidURL, OnlineError.unsupported, OnlineError.tooLarge {
            return .unavailable
        } catch {
            return .unknown
        }
    }

    private static func usableManifestType(_ mime: String?) -> Bool {
        guard let mime else { return true }
        return mime.contains("mpegurl") || ["text/plain", "application/octet-stream", "binary/octet-stream"].contains(mime)
    }

    private static func load(_ request: URLRequest) async throws -> Reply {
        let config = URLSessionConfiguration.ephemeral
        config.urlCache = nil
        config.httpCookieStorage = nil
        config.httpShouldSetCookies = false
        config.urlCredentialStorage = nil
        config.timeoutIntervalForRequest = 3
        config.timeoutIntervalForResource = 5
        config.connectionProxyDictionary = ["HTTPEnable": false, "HTTPSEnable": false, "SOCKSEnable": false,
                                             "ProxyAutoConfigEnable": false, "ProxyAutoDiscoveryEnable": false]
        let policy = Policy()
        let session = URLSession(configuration: config, delegate: policy, delegateQueue: nil)
        defer { session.invalidateAndCancel() }
        let bytes: URLSession.AsyncBytes, response: URLResponse
        do { (bytes, response) = try await session.bytes(for: request) }
        catch {
            // An authentication challenge can terminate the task before
            // bytes(for:) returns its original HTTP response.
            if let status = policy.denial { return Reply(status) }
            throw error
        }
        defer { bytes.task.cancel() }
        guard let http = response as? HTTPURLResponse, http.url == request.url else { throw OnlineError.network }
        let length = http.expectedContentLength
        var data = Data()
        if request.httpMethod == "GET", http.statusCode == 200, usableManifestType(http.mimeType),
           length <= manifestLimit {
            for try await byte in bytes {
                if data.count == manifestLimit {
                    return Reply(200, mime: http.mimeType, length: Int64(manifestLimit + 1))
                }
                data.append(byte)
            }
        }
        return Reply(http.statusCode, mime: http.mimeType, data: data, length: length)
    }

    private final class Policy: NSObject, URLSessionTaskDelegate, @unchecked Sendable {
        private let lock = NSLock()
        private var deniedStatus: Int?
        var denial: Int? { lock.withLock { deniedStatus } }

        func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
                        newRequest request: URLRequest) async -> URLRequest? { nil }

        func urlSession(_ session: URLSession, task: URLSessionTask, didReceive challenge: URLAuthenticationChallenge,
                        completionHandler: @escaping (URLSession.AuthChallengeDisposition, URLCredential?) -> Void) {
            let trust = challenge.protectionSpace.authenticationMethod == NSURLAuthenticationMethodServerTrust
            if !trust, let status = (challenge.failureResponse as? HTTPURLResponse)?.statusCode,
               [401, 403].contains(status) {
                lock.withLock { deniedStatus = status }
            }
            completionHandler(trust ? .performDefaultHandling : .cancelAuthenticationChallenge, nil)
        }
    }
}
