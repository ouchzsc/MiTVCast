import Foundation
import Testing
@testable import CastCore

@Suite struct LibraryBlobTests {
    private let loopback = "127.0.0.1"
    private let token = "B21FBAF7-B8A3-483A-92E5-EAACD632B963"

    @Test func oneShotAndIntegrity() async throws {
        #expect(try LibraryBlob.localIP(for: loopback) == loopback)
        let data = Data(repeating: 0xa3, count: 512 * 1024)
        let service = try LibraryBlob(data: data, localIP: loopback, peerIP: loopback)
        defer { service.stop() }
        var parts = service.offer.components(separatedBy: ",")
        #expect(parts.count == 4)
        #expect(parts[0] == "blob")
        parts[2] = String(repeating: "0", count: 32)
        let wrong = parts.joined(separator: ",")
        await #expect(throws: PeerFailure.self) { try await LibraryBlob.fetch(wrong, from: loopback) }
        let actual = try await LibraryBlob.fetch(service.offer, from: loopback)
        #expect(actual == data)
        await #expect(throws: PeerFailure.self) { try await LibraryBlob.fetch(service.offer, from: loopback) }

        let second = try LibraryBlob(data: data, localIP: loopback, peerIP: loopback)
        defer { second.stop() }
        let tampered = String(second.offer.dropLast()) + (second.offer.last == "0" ? "1" : "0")
        await #expect(throws: PeerFailure.self) { try await LibraryBlob.fetch(tampered, from: loopback) }
    }

    @Test func rejectOversizeAndExpired() async throws {
        #expect(throws: PeerFailure.self) {
            try LibraryBlob(data: Data(count: 512 * 1024 + 1), localIP: loopback, peerIP: loopback)
        }
        let service = try LibraryBlob(data: Data([1]), localIP: loopback, peerIP: loopback)
        service.stop()
        service.stop()
        await #expect(throws: PeerFailure.self) { try await LibraryBlob.fetch(service.offer, from: loopback) }
    }

    @Test func streamDescriptorsPreserveCaseAndBindToPeer() throws {
        for id in [token, token.lowercased()] {
            let stream = try #require(URL(string: "http://127.0.0.1:52190/\(id)/video.m4v"))
            let offer = try LibraryBlob.streamOffer(stream)
            #expect(offer == "stream,52190,\(id),m4v")
            #expect(try LibraryBlob.streamURL(offer, from: loopback) == stream)
            #expect(try LibraryBlob.streamURL(offer, from: "192.168.0.2").host == "192.168.0.2")
        }
        for invalid in [
            "stream,80,\(token),mp4", "stream,052190,\(token),mp4", "stream,52190,\(token),zip",
            "stream,52190,../file,mp4", "stream,52190,\(token),mp4?x=2", "stream,52190,\(token),mp4,other"
        ] {
            #expect(throws: PeerFailure.self) { try LibraryBlob.streamURL(invalid, from: loopback) }
        }
        let query = try #require(URL(string: "http://127.0.0.1:52190/\(token)/video.mp4#other"))
        #expect(throws: PeerFailure.self) { try LibraryBlob.streamOffer(query) }
    }
}
