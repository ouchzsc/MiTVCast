import Foundation
import Testing
@testable import CastCore

struct OnlineAddressTests {
    @Test func rejectsNonHTTPSAndAmbiguousAuthorities() {
        for value in ["http://video.example.com/live.m3u8", "rtsp://video.example.com/live",
                      "javascript:noop()", "file:///tmp/film.mp4", "data:text/plain,example",
                      "ftp://video.example.com/a", "https://name:password@video.example.com/live",
                      "https://video.example.com/a#b", "https://video.example.com:65536/a",
                      "https://video.example.com:0/a", "https://video.example.com\\@invalid.example/a",
                      "https://a..example.com/a", "https://video.example.com./a", "https://invalid\n.example/a"] {
            #expect(OnlineAddress.resolve(value) == nil, "Unexpectedly accepted \(value)")
        }
        #expect(OnlineAddress.resolve("https://video.example.com/" + String(repeating: "a", count: 4096)) == nil)
    }

    @Test func blocksLocalAndReservedAddressesIncludingAlternateSpellings() {
        let base = URL(string: "https://media.example.com/folder/list.m3u")!
        for host in ["localhost", "printer", "camera.local", "tv.LAN", "app.localhost", "intranet.internal",
                     "home.arpa", "server.home.arpa", "server.home", "localhost.localdomain", "hidden.onion",
                     "0.0.0.0", "10.10.1.2", "100.64.0.1", "127.0.0.1", "169.254.169.254", "172.31.255.1",
                     "192.168.1.250", "192.0.2.9", "198.19.1.1", "198.51.100.2", "203.0.113.3",
                     "224.0.0.1", "255.255.255.255", "[::1]", "[fc00::1]", "[::ffff:127.0.0.1]",
                     "127.1", "2130706433", "0177.0.0.1", "0x7f000001", "0x7f.0.0.1",
                     "%31%32%37.0.0.1", "127。0。0。1"] {
            #expect(OnlineAddress.resolve("https://\(host)/video.mp4") == nil, "Unexpectedly accepted \(host)")
            #expect(OnlineAddress.resolve("//\(host)/video.mp4", relativeTo: base) == nil)
        }
    }

    @Test func resolvesPublicNamesAndAppliesPerKindMediaPolicy() throws {
        let base = try #require(OnlineAddress.resolve(" https://video.example.com:8443/lists/channels.m3u \n"))
        let hls = try #require(OnlineAddress.resolve("../live/stream.M3U8?lang=zh", relativeTo: base))
        #expect(hls.absoluteString == "https://video.example.com:8443/live/stream.M3U8?lang=zh")
        #expect(OnlineAddress.isMedia(hls, kind: .live))
        #expect(OnlineAddress.isMedia(hls, kind: .vod))
        let movie = try #require(OnlineAddress.resolve("//other.example.org/movies/one.mp4", relativeTo: base))
        #expect(OnlineAddress.isMedia(movie, kind: .vod))
        #expect(!OnlineAddress.isMedia(movie, kind: .live))
        #expect(!OnlineAddress.isMedia(base, kind: .live))
        #expect(!OnlineAddress.isMedia(URL(string: "https://127.0.0.1/a.m3u8")!, kind: .live))
    }
}

struct OnlineRequestTests {
    /// The fixture has no global registration, mutable static handlers, or DNS.
    /// Each request gets its own isolated session and simulated host validator.
    private func fetch(_ path: String, checks: HostChecks = HostChecks()) async throws -> OnlinePage {
        let config = URLSessionConfiguration.ephemeral
        config.protocolClasses = [CatalogProtocol.self]
        config.urlCache = nil
        config.httpCookieStorage = nil
        config.urlCredentialStorage = nil
        config.timeoutIntervalForResource = 10
        let session = URLSession(configuration: config, delegate: RejectAutomaticRedirects(), delegateQueue: nil)
        defer { session.invalidateAndCancel() }
        let url = URL(string: "https://catalog.example.com" + path)!
        return try await OnlineRequest.fetch(url, kind: .live, session: session) { try await checks.validate($0) }
    }

    @Test(arguments: [301, 302, 303, 307, 308])
    func redirectsCheckEachHopAndResolveChannelsAtFinalURL(_ code: Int) async throws {
        let checks = HostChecks()
        let page = try await fetch("/start/\(code)", checks: checks)
        let visited = await checks.visited
        #expect(visited == ["https://catalog.example.com/start/\(code)", "https://catalog.example.com/next",
                            "https://cdn.example.org/live/final.m3u"])
        #expect(page.items.count == 1)
        #expect(page.items.first?.url?.absoluteString == "https://cdn.example.org/live/one.m3u8")
    }

    @Test func redirectsRejectPrivateTargetsDowngradesAndDeniedHosts() async {
        for path in ["/local", "/downgrade", "/missing-location"] {
            let checks = HostChecks()
            await #expect(throws: OnlineError.invalidURL) { try await fetch(path, checks: checks) }
            let visited = await checks.visited
            #expect(visited.count == 1)
        }
        let checks = HostChecks()
        await #expect(throws: OnlineError.invalidURL) { try await fetch("/blocked", checks: checks) }
        let visited = await checks.visited
        #expect(visited == ["https://catalog.example.com/blocked", "https://denied.example.org/list.m3u"])
    }

    @Test func redirectLoopStopsAfterFourRequests() async {
        let checks = HostChecks()
        await #expect(throws: OnlineError.network) { try await fetch("/loop", checks: checks) }
        let visited = await checks.visited
        #expect(visited.count == 4)
    }

    @Test func rejectsUnexpectedStatusesAndChangedResponseURL() async {
        for path in ["/partial", "/not-found", "/failure", "/url-mismatch"] {
            await #expect(throws: OnlineError.network) { try await fetch(path) }
        }
    }

    @Test func rejectsOversizedLengthAndActualBytes() async throws {
        await #expect(throws: OnlineError.tooLarge) { try await fetch("/oversized-length") }
        await #expect(throws: OnlineError.tooLarge) { try await fetch("/oversized-body") }
        let page = try await fetch("/exact-limit")
        #expect(page.items.first?.title == "测试")
    }
}

private actor HostChecks {
    private(set) var visited = [String]()

    func validate(_ url: URL) throws {
        visited.append(url.absoluteString)
        guard OnlineAddress.resolve(url.absoluteString) != nil, url.host != "denied.example.org" else {
            throw OnlineError.invalidURL
        }
    }
}

private final class RejectAutomaticRedirects: NSObject, URLSessionTaskDelegate {
    func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
                    newRequest request: URLRequest) async -> URLRequest? { nil }
}

private final class CatalogProtocol: URLProtocol, @unchecked Sendable {
    override class func canInit(with request: URLRequest) -> Bool { true }
    override class func canonicalRequest(for request: URLRequest) -> URLRequest { request }
    override func stopLoading() {}

    override func startLoading() {
        guard let client, let url = request.url else { return }
        let limit = 4 * 1024 * 1024
        var status = 200
        var responseURL = url
        var headers = [String: String]()
        var body = Data("#EXTM3U\n#EXTINF:-1,测试\none.m3u8\n".utf8)
        switch url.path {
        case "/start/301", "/start/302", "/start/303", "/start/307", "/start/308":
            status = Int(url.lastPathComponent)!
            headers["Location"] = "../next"
        case "/next":
            status = 302
            headers["Location"] = "https://cdn.example.org/live/final.m3u"
        case "/local":
            status = 307
            headers["Location"] = "//127.0.0.1/local.m3u"
        case "/downgrade":
            status = 301
            headers["Location"] = "http://cdn.example.org/list.m3u"
        case "/missing-location": status = 302
        case "/blocked":
            status = 308
            headers["Location"] = "https://denied.example.org/list.m3u"
        case "/loop":
            status = 303
            headers["Location"] = "/loop"
        case "/partial": status = 206
        case "/not-found": status = 404
        case "/failure": status = 500
        case "/url-mismatch": responseURL = URL(string: "https://other.example.org/list.m3u")!
        case "/oversized-length": headers["Content-Length"] = String(limit + 1)
        case "/oversized-body", "/exact-limit":
            // Valid comment padding, no Content-Length. Cross the limit in a
            // separate callback to exercise cumulative body accounting.
            let comment = Data(("#" + String(repeating: "a", count: 1022) + "\n").utf8)
            while body.count + comment.count <= limit { body.append(comment) }
            body.append(Data(repeating: 35, count: limit - body.count))
        case "/live/final.m3u": break
        default: status = 400
        }
        let response = HTTPURLResponse(url: responseURL, statusCode: status, httpVersion: "HTTP/1.1", headerFields: headers)!
        client.urlProtocol(self, didReceive: response, cacheStoragePolicy: .notAllowed)
        if status == 200 {
            client.urlProtocol(self, didLoad: body)
            if url.path == "/oversized-body" { client.urlProtocol(self, didLoad: Data([10])) }
        }
        client.urlProtocolDidFinishLoading(self)
    }
}
