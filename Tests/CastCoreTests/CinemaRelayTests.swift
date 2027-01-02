import CryptoKit
import Foundation
import Testing
@testable import CastCore

@Suite struct CinemaRelayTests {
    @Test func limitsRequestsToOfferedSitesAndPreviouslyListedResources() async throws {
        let api = URL(string: "https://test.example/api.php/provide/vod/?ac=list&pg=3&local=private")!
        let site = try #require(VodSite(name: "片库", url: api))
        let poster = "https://test.example/art.jpg"
        let hash = SHA256.hash(data: Data(poster.utf8)).map { String(format: "%02x", $0) }.joined()
        let image = Data([0xff, 0xd8] + Array(repeating: 0, count: 14))
        let relay = CinemaRelay([site]) { url, picture in
            if picture {
                #expect(url.absoluteString == poster)
                return image
            }
            #expect(url.host == "test.example")
            #expect(url.query?.contains("local=private") == true)
            if url.query?.contains("ids=42") == true {
                return Data(#"{"list":[{"vod_id":"42","vod_name":"测试","vod_play_url":"正片$https://media.example/a.mp4#忽略$https://media.example/b.mp4?password=private"},{"vod_id":"99","vod_play_url":"https://media.example/other.mp4"}]}"#.utf8)
            }
            #expect(url.query?.contains("wd=a%26pg%3D77") == true)
            #expect(url.query?.contains("pg=3") == false)
            return Data(#"{"list":[{"vod_id":42,"vod_name":"测试","vod_pic":"/art.jpg","vod_play_url":"https://media.example/private.mp4","unused":"private"}]}"#.utf8)
        }
        let detail = #"{"ac":"detail","ids":"42"}"#
        let picture = #"{"poster":"\#(hash)"}"#
        let page = #"{"ac":"detail","pg":"1","wd":"a&pg=77"}"#
        for query in [detail, picture, #"{"ac":"list","host":"invalid"}"#, #"{"ac":"detail","pg":"0"}"#] {
            await #expect(throws: OnlineError.self) { try await relay.read(source: site.source, query: query) }
        }
        await #expect(throws: OnlineError.self) { try await relay.read(source: "unknown", query: page) }
        let listing = try await relay.read(source: site.source, query: page)
        let text = String(decoding: listing, as: UTF8.self)
        #expect(text.contains(poster) && !text.contains("private") && !text.contains("vod_play"))
        let data = try await relay.read(source: site.source, query: detail)
        let result = String(decoding: data, as: UTF8.self)
        #expect(result.contains("a.mp4") && !result.contains("private") && !result.contains("other.mp4"))
        let bytes = try await relay.read(source: site.source, query: picture)
        #expect(bytes == image)
    }

    @Test func chunksHaveContiguousBase64OffsetsAndEmptyFailureFrame() throws {
        let token = UUID().uuidString
        for original in [Data(), Data(repeating: 255, count: 49153)] {
            let frames = try CinemaRelay.frames(original, requestID: token)
            #expect(frames.count == (original.isEmpty ? 1 : 3))
            var payload = ""
            for frame in frames {
                let body = try #require(JSONSerialization.jsonObject(with: Data(frame.utf8)) as? [String: Any])
                #expect(body["requestId"] as? String == token)
                #expect(body["offset"] as? Int == payload.count)
                #expect(body["total"] as? Int == original.base64EncodedString().count)
                #expect(frame.utf8.count <= 65536)
                payload += try #require(body["data"] as? String)
            }
            #expect(Data(base64Encoded: payload) == original)
        }
    }
}
