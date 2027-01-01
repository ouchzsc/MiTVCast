import CastCore
import Foundation
import Testing
@testable import MiTVCast

@Suite struct OnlineRelayTests {
    private func request(_ url: URL, method: String = "GET", range: String? = nil) async throws -> (Data, HTTPURLResponse) {
        let config = URLSessionConfiguration.ephemeral
        config.urlCache = nil
        config.httpCookieStorage = nil
        config.connectionProxyDictionary = ["HTTPEnable": false, "HTTPSEnable": false, "SOCKSEnable": false,
                                            "ProxyAutoConfigEnable": false, "ProxyAutoDiscoveryEnable": false]
        config.timeoutIntervalForRequest = 3
        let session = URLSession(configuration: config)
        defer { session.invalidateAndCancel() }
        var req = URLRequest(url: url)
        req.httpMethod = method
        req.setValue("client-only", forHTTPHeaderField: "X-Private")
        req.setValue("Bearer synthetic", forHTTPHeaderField: "Authorization")
        req.setValue("demo=local", forHTTPHeaderField: "Cookie")
        req.setValue(range, forHTTPHeaderField: "Range")
        let (data, response) = try await session.data(for: req)
        return (data, try #require(response as? HTTPURLResponse))
    }

    @Test func mp4SupportsHeadAndSingleRangesWithoutForwardingClientHeaders() async throws {
        let bytes = Data((0..<131072).map { UInt8(truncatingIfNeeded: $0) })
        let origin = try RelayTestOrigin(files: ["/video.mp4": bytes])
        defer { origin.stop() }
        let base = try await origin.start()
        let relay = try origin.relay(base.appendingPathComponent("video.mp4"))
        defer { relay.stop() }
        let url = try await relay.start()
        #expect(url.host == "127.0.0.1" && url.lastPathComponent == "media.mp4")
        let (empty, head) = try await request(url, method: "HEAD")
        #expect(empty.isEmpty && head.statusCode == 200)
        #expect(head.value(forHTTPHeaderField: "Content-Length") == String(bytes.count))
        let (result, response) = try await request(url, range: "bytes=128-102400")
        #expect(response.statusCode == 206)
        #expect(response.value(forHTTPHeaderField: "Content-Range") == "bytes 128-102400/131072")
        #expect(response.value(forHTTPHeaderField: "Set-Cookie") == nil)
        #expect(result == bytes.subdata(in: 128..<102401))
        for header in origin.received {
            #expect(!header.lowercased().contains("x-private:"))
            #expect(!header.lowercased().contains("cookie:"))
            #expect(!header.lowercased().contains("authorization:"))
        }
        await #expect(throws: Error.self) { try await request(url.appendingPathComponent("other")) }
        await #expect(throws: Error.self) { try await request(url, method: "POST") }
        #expect(origin.received.count == 2)
        relay.stop()
        await #expect(throws: Error.self) { try await request(url) }
    }

    @Test func rewritesVariantKeyInitAndSegmentsAcrossLiveRefreshes() async throws {
        let master = """
        #EXTM3U
        #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="a",NAME="Main, stereo",URI="child.m3u8?token=test"
        #EXT-X-STREAM-INF:BANDWIDTH=90000,CODECS="avc1.42e01e,mp4a.40.2",AUDIO="a"
        folder/stream?auth=secret
        """
        let media = """
        #EXTM3U
        #EXT-X-VERSION:6
        #EXT-X-TARGETDURATION:6
        #EXT-X-MEDIA-SEQUENCE:42
        #EXT-X-KEY:METHOD=AES-128,URI="../key.bin?auth=private,token"
        #EXT-X-MAP:URI="init.mp4"
        #EXTINF:6.0,private title
        a.ts?signature=private
        """
        let origin = try RelayTestOrigin(files: [
            "/main.m3u8": Data(master.utf8), "/child.m3u8": Data(media.utf8), "/folder/stream": Data(media.utf8),
            "/folder/a.ts": Data([0x47, 0x02, 0x03]), "/folder/init.mp4": Data("init".utf8),
            "/key.bin": Data(repeating: 0x10, count: 16)
        ])
        defer { origin.stop() }
        let base = try await origin.start()
        let relay = try origin.relay(base.appendingPathComponent("main.m3u8"))
        defer { relay.stop() }
        let root = try await relay.start()
        let (data, response) = try await request(root, range: "bytes=0-1")
        #expect(response.statusCode == 200 && response.mimeType == "application/vnd.apple.mpegurl")
        let first = String(decoding: data, as: UTF8.self)
        #expect(!first.contains("secret") && !first.contains("token") && !first.contains("child.m3u8"))
        #expect(first.contains(#"CODECS="avc1.42e01e,mp4a.40.2""#))
        let path = try #require(first.split(separator: "\n").last)
        let child = try #require(URL(string: String(path), relativeTo: root)?.absoluteURL)
        #expect(child.host == root.host && child.port == root.port && child.pathExtension == "m3u8")
        let (live, _) = try await request(child)
        let (again, _) = try await request(child)
        #expect(live == again)
        let text = String(decoding: live, as: UTF8.self)
        #expect(!text.contains("private") && !text.contains("..") && !text.contains("://"))
        #expect(text.contains("#EXT-X-MEDIA-SEQUENCE:42"))
        let resources = text.split(separator: "\n").compactMap { line -> URL? in
            let path = line.hasPrefix("#") ? line.split(separator: "\"").dropFirst().first : line
            return path.flatMap { URL(string: String($0), relativeTo: child)?.absoluteURL }
        }
        try #require(resources.count == 3)
        for (resource, expected) in zip(resources, [Data(repeating: 0x10, count: 16), Data("init".utf8), Data([0x47, 2, 3])]) {
            try #require(resource.host == root.host && resource.port == root.port && resource.query == nil)
            let (result, _) = try await request(resource)
            #expect(result == expected)
        }
        #expect(origin.received.filter { $0.hasPrefix("GET /folder/stream?auth=secret ") }.count == 2)
    }

    @Test func blocksUnexpectedPathsRedirectsAndOversizePlaylists() async throws {
        let origin = try RelayTestOrigin(files: ["/big.m3u8": Data(repeating: 0x41, count: OnlineRoutes.playlistLimit + 1)])
        defer { origin.stop() }
        let base = try await origin.start()
        for file in ["redirect.mp4", "big.m3u8"] {
            let relay = try origin.relay(base.appendingPathComponent(file))
            defer { relay.stop() }
            let local = try await relay.start()
            await #expect(throws: Error.self) { try await request(local) }
        }
        #expect(!origin.received.contains { $0.hasPrefix("GET /video.mp4") })
        let blocked = try OnlineRelay(base.appendingPathComponent("video.mp4"),
                                      resolve: { URL(string: $0, relativeTo: $1)?.absoluteURL },
                                      checkHost: { _ in throw OnlineError.invalidURL })
        defer { blocked.stop() }
        let local = try await blocked.start()
        await #expect(throws: Error.self) { try await request(local) }
        #expect(!origin.received.contains { $0.hasPrefix("GET /video.mp4") })
    }

    @Test func rejectsUnapprovedAndAmbiguousReferencesWithoutOpeningTheNetwork() throws {
        let root = try #require(URL(string: "https://video.example/main.m3u8"))
        let routes = OnlineRoutes(root, resolve: { OnlineAddress.resolve($0, relativeTo: $1) },
                                  checkHost: { _ in throw OnlineError.invalidURL })
        for path in ["file:///tmp/a.ts", "http://example.com/a.ts", "https://localhost/a.ts",
                     "https://127.0.0.1/a.ts", "https://10.0.0.3/a.ts", "//user@video.example/a.ts",
                     "data:text/plain,invalid", "skd://private/key", "{$server}/a.ts"] {
            for value in ["#EXTINF:1,\n\(path)", "#EXT-X-KEY:METHOD=AES-128,URI=\"\(path)\"\na.ts"] {
                let text = Data(("#EXTM3U\n" + value).utf8)
                #expect(throws: Error.self) { try routes.rewrite(text, from: root) }
            }
        }
        for malformed in [#"URI="a",URI="b""#, "URI=a", "URI=\"bad", "URI=\"ok\"garbage", "uri=\"a\""] {
            let text = Data("#EXTM3U\n#EXT-X-MAP:\(malformed)\na.ts".utf8)
            #expect(throws: Error.self) { try routes.rewrite(text, from: root) }
        }
        let steering = "#EXTM3U\n#EXT-X-CONTENT-STEERING:SERVER-URI=\"https://untrusted.example/steer\"\na.ts"
        let output = String(decoding: try routes.rewrite(Data(steering.utf8), from: root), as: UTF8.self)
        #expect(!output.contains("untrusted"))
    }
}
