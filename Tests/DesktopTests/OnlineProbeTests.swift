import CastCore
import Foundation
import Testing
@testable import MiTVCast

/// All addresses are fixtures. DNS and the request transport are both mocked.
struct OnlineProbeTests {
    private static let movie = URL(string: "https://video.example/clip.mp4")!
    private static let list = URL(string: "https://video.example/main.m3u8")!
    private static let master = "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=100000\ntracks/main.m3u8"
    private static let media = """
    #EXTM3U
    #EXT-X-TARGETDURATION:8
    #EXT-X-KEY:METHOD=AES-128,URI="example.key"
    #EXT-X-MAP:URI="init.mp4"
    #EXTINF:8,
    first.ts
    #EXTINF:8,
    latest.ts
    """

    private static func manifest(_ text: String) -> OnlineProbe.Reply {
        .init(200, mime: "application/vnd.apple.mpegurl", data: Data(text.utf8))
    }

    private actor Fixture {
        private(set) var calls = [String]()
        let replies: [String: OnlineProbe.Reply]
        let blocked: String?
        init(_ replies: [String: OnlineProbe.Reply], blocked: String? = nil) {
            self.replies = replies
            self.blocked = blocked
        }

        func verify(_ url: URL) throws {
            calls.append("verify " + url.path)
            guard url.host == "video.example", url.path != blocked else { throw OnlineError.invalidURL }
        }

        func fetch(_ request: URLRequest) throws -> OnlineProbe.Reply {
            let name = (request.httpMethod ?? "") + " " + (request.url?.path ?? "")
            calls.append(name)
            #expect(request.value(forHTTPHeaderField: "Cookie") == nil)
            #expect(request.value(forHTTPHeaderField: "Authorization") == nil)
            #expect(request.value(forHTTPHeaderField: "Accept-Encoding") == "identity")
            guard let reply = replies[name] else {
                Issue.record("Unexpected method or path for the fixture")
                throw OnlineError.network
            }
            return reply
        }

        func check(_ url: URL) async -> OnlineHealth {
            await OnlineProbe.evaluate(url, verify: { try await self.verify($0) }, fetch: { try await self.fetch($0) })
        }
    }

    @Test func distinguishesHeadRefusalsFromGetFailuresAndTransientResponses() async {
        for status in [401, 403, 405, 408, 429, 500, 503, 504] {
            let response = OnlineProbe.Reply(status, mime: "text/html")
            let fixture = Fixture(["HEAD /clip.mp4": response, "GET /main.m3u8": response])
            #expect(await fixture.check(Self.movie) == .unknown)
            #expect(await fixture.check(Self.list) == ([401, 403].contains(status) ? .unavailable : .unknown))
        }
        for status in [301, 302, 303, 307, 308, 404, 410] {
            let fixture = Fixture(["HEAD /clip.mp4": .init(status), "GET /main.m3u8": .init(status)])
            #expect(await fixture.check(Self.movie) == .unavailable)
            #expect(await fixture.check(Self.list) == .unavailable)
        }
    }

    @Test func checksMp4HeadersOnlyAndRejectsDefiniteErrors() async {
        let good = Fixture(["HEAD /clip.mp4": .init(200, mime: "video/mp4", length: 10_000_000)])
        #expect(await good.check(Self.movie) == .available)
        #expect(await good.calls == ["verify /clip.mp4", "HEAD /clip.mp4"])
        for mime in ["text/html", "application/json", "video/x-msvideo"] {
            let bad = Fixture(["HEAD /clip.mp4": .init(200, mime: mime)])
            #expect(await bad.check(Self.movie) == .unavailable)
        }
        let oversized = Fixture(["GET /main.m3u8": .init(200, length: 500_000)])
        #expect(await oversized.check(Self.list) == .unknown)
        for bad in ["<html>not a stream</html>", "#EXTM3U\n#EXT-X-KEY:URI=\"file:///key\"\nfirst.ts",
                    "#EXTM3U\n#EXTINF:8,\nhttps://127.0.0.1/private.ts"] {
            let fixture = Fixture(["GET /main.m3u8": Self.manifest(bad)])
            #expect(await fixture.check(Self.list) == .unavailable)
            #expect(await fixture.calls == ["verify /main.m3u8", "GET /main.m3u8"])
        }
    }

    @Test func checksOnlyOneVariantAndOneMediaHeader() async {
        let good = Fixture([
            "GET /main.m3u8": Self.manifest(Self.master),
            "GET /tracks/main.m3u8": Self.manifest(Self.media),
            "HEAD /tracks/latest.ts": .init(200, mime: "video/mp2t")
        ])
        #expect(await good.check(Self.list) == .available)
        #expect(await good.calls == ["verify /main.m3u8", "GET /main.m3u8",
                                     "verify /tracks/main.m3u8", "GET /tracks/main.m3u8",
                                     "verify /tracks/latest.ts", "HEAD /tracks/latest.ts"])
        let variants = Self.master + "\n#EXT-X-STREAM-INF:BANDWIDTH=200000\nbackup.m3u8"
        let fallback = Fixture(["GET /main.m3u8": Self.manifest(variants), "GET /tracks/main.m3u8": .init(404)])
        #expect(await fallback.check(Self.list) == .unknown)
        let disguised = Fixture(["GET /main.m3u8": Self.manifest(Self.master.replacingOccurrences(
            of: "tracks/main.m3u8", with: "tracks/video.mp4"))])
        #expect(await disguised.check(Self.list) == .unknown)
    }

    @Test func staleLiveSegmentDoesNotHideAChannel() async {
        for status in [404, 410] {
            let live = Fixture(["GET /main.m3u8": Self.manifest(Self.media), "HEAD /latest.ts": .init(status)])
            #expect(await live.check(Self.list) == .unknown)
            let vod = Fixture(["GET /main.m3u8": Self.manifest(Self.media + "\n#EXT-X-ENDLIST"),
                               "HEAD /first.ts": .init(status)])
            #expect(await vod.check(Self.list) == .unavailable)
        }
    }

    @Test func blocksUnsafeTargetsAndRechecksEachHost() async throws {
        for raw in ["http://video.example/clip.mp4", "https://localhost/list.m3u8",
                    "https://viewer@video.example/live.m3u8", "https://video.example/api.php"] {
            let fixture = Fixture([:])
            let url = try #require(URL(string: raw))
            #expect(await fixture.check(url) == .unavailable)
            #expect(await fixture.calls.isEmpty)
        }
        let blocked = Fixture(["GET /main.m3u8": Self.manifest(Self.master)], blocked: "/tracks/main.m3u8")
        #expect(await blocked.check(Self.list) == .unknown)
        #expect(await blocked.calls == ["verify /main.m3u8", "GET /main.m3u8", "verify /tracks/main.m3u8"])
    }

    @Test func cancellationAndDeadlineDoNotStartLaterRequests() async {
        let fixture = Fixture([:])
        let delayed: OnlineRoutes.CheckHost = { _ in try? await Task.sleep(for: .seconds(10)) }
        let short = await OnlineProbe.evaluate(Self.movie, budget: .milliseconds(25),
                                               verify: delayed, fetch: { try await fixture.fetch($0) })
        #expect(short == .unknown)
        let cancelled = Task {
            await OnlineProbe.evaluate(Self.movie, verify: delayed, fetch: { try await fixture.fetch($0) })
        }
        cancelled.cancel()
        #expect(await cancelled.value == .unknown)
        #expect(await fixture.calls.isEmpty)
        let offline = await OnlineProbe.evaluate(Self.list, verify: { _ in }, fetch: { _ in throw URLError(.timedOut) })
        #expect(offline == .unknown)
    }
}
