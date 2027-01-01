import CryptoKit
import Foundation
import Testing
@testable import CastCore

@MainActor @Suite struct LANUpdateTests {
    @Test func releaseIsCanonicalAndBoundToPublisher() throws {
        let key = P256.Signing.PrivateKey()
        let sha = String(repeating: "ac", count: 32)
        let manifest = try signed("1.9.1,42," + sha, with: key)
        let verified = try LANRelease(manifest, publicKey: key.publicKey.x963Representation)
        #expect(verified.size == 42 && verified.version == "1.9.1" && verified.digest == sha)
        #expect(throws: PeerFailure.self) { try LANRelease(manifest) }
        for replacement in ["1.9.2,42," + sha, "1.9.1,43," + sha, "1.9.1,42," + String(repeating: "bc", count: 32)] {
            let changed = manifest.replacingOccurrences(of: "1.9.1,42," + sha, with: replacement)
            #expect(throws: PeerFailure.self) { try LANRelease(changed, publicKey: key.publicKey.x963Representation) }
        }
        for invalid in ["1.9,42,", "1.9.01,42,", "65536.0.0,1,", "1.9.1,042,", "1.9.1,0,", "1.9.1,134217729,"] {
            let malformed = try signed(invalid + sha, with: key)
            #expect(throws: PeerFailure.self) { try LANRelease(malformed, publicKey: key.publicKey.x963Representation) }
        }
        let from = PeerIdentity(), to = PeerIdentity().id
        func wire(_ offer: String) -> Data {
            PeerMessage.encode(from: from, to: to, at: 33, nonce: PeerMessage.randomID(),
                               op: "lanup1", name: "Mac", value: offer + "," + manifest)
        }
        let uuid = "5D593BDF-AF31-41AC-94E3-3DF276ADB801"
        #expect(PeerMessage(wire("49152," + uuid), now: 33)?.op == "lanup1")
        for invalid in ["49151," + uuid, "049152," + uuid, "65536," + uuid, "https://host", "51000,../a.zip",
                        "49152," + uuid.lowercased(), "49152,00000000-0000-0000-0000-000000000000"] {
            #expect(wire(invalid).isEmpty)
        }
    }

    private func signed(_ fields: String, with key: P256.Signing.PrivateKey) throws -> String {
        let header = "MiTVCast-Windows-FFmpeg-v1|" + fields.replacingOccurrences(of: ",", with: "|")
        let signature = try key.signature(for: Data(header.utf8)).rawRepresentation
        return fields + "," + signature.base64EncodedString()
    }

    @Test func transferChecksDiscoveryAndRepliesAndServesOnlyTheSnapshot() async throws {
        let root = URL.temporaryDirectory.appending(path: UUID().uuidString)
        let link = PeerControl(file: root.appending(path: "identity.json"), name: "Mac", now: { 33 })
        defer { link.stop(); link.transmit = nil; try? FileManager.default.removeItem(at: root) }
        let host = PeerIdentity(), other = PeerIdentity()
        let network = try #require(PeerDatagram.LAN.Network(index: 1, local: 0xc0a80113, mask: 0xffffff00))
        let ip = "192.168.1.18"
        var permission = 2, requests = 0
        let payload = Data(repeating: 45, count: 262147)
        let source = root.appending(path: "MiTVCast-Windows-1.9.1-FFmpeg.zip")
        let key = P256.Signing.PrivateKey()
        let hash = SHA256.hash(data: payload).map { String(format: "%02x", $0) }.joined()
        let text = try signed("1.9.1,\(payload.count),\(hash)", with: key)
        let release = try LANRelease(text, publicKey: key.publicKey.x963Representation)
        var fetch: Task<Data, Error>?
        var actual: URL?
        var status = "当前版本无需升级"
        link.transmit = { bytes, target in
            guard let message = PeerMessage(bytes, now: 33) else { Issue.record("bad packet"); return }
            @MainActor func reply(_ op: String, _ value: String, sender: PeerIdentity = host, address: String = ip) {
                let wire = PeerMessage.encode(from: sender, to: link.localID, at: 33, nonce: message.nonce,
                                              op: op, name: "PC", value: value)
                link.receive(wire, from: address)
            }
            if message.op == "find" { return reply("here", "Windows,\(permission)") }
            #expect(target == ip && message.recipient == host.id)
            if message.op == "status" { return reply("ok", "Windows 1.9.1 · 未投屏 · " + status) }
            #expect(message.op == "lanup1")
            requests += 1
            let fields = message.value.split(separator: ",")
            #expect(message.value.hasSuffix("," + text))
            let url = URL(string: "http://127.0.0.1:\(fields[0])/\(fields[1])/video.zip")!
            #expect(url == actual)
            reply("err", "wrong sender", sender: other)
            reply("err", "wrong address", address: "192.168.1.17")
            reply("ok", "LAN1")
            if requests == 2 {
                fetch = Task { try await URLSession.shared.data(from: url).0 }
            }
        }
        link.start()
        let selected = try #require(link.computers.first)
        try payload.write(to: source)
        var progress = 0.0
        func send() async throws -> String {
            try await link.transferUpdate(source, release: release, to: selected, networks: { .init([network]) },
                                          serve: { server, local, remote in
                #expect(local == "192.168.1.19" && remote == ip)
                let url = try await server.start(file: source, localIP: "127.0.0.1", tvIP: "127.0.0.1")
                actual = url
                return url
            }, progress: { progress = $0 })
        }
        let unchanged = try await send()
        #expect(unchanged.hasSuffix("当前版本无需升级") && requests == 1 && progress == 0)
        status = "正在校验局域网更新"
        let result = try await send()
        #expect(result.contains("已发出") && progress == 1)
        let received = try await fetch?.value
        #expect(received == payload)
        let stopped = try #require(actual)
        await #expect(throws: (any Error).self) { try await URLSession.shared.data(from: stopped) }
        status = "局域网更新失败 · 测试"
        await #expect(throws: PeerFailure.self) { try await send() }
        permission = 1
        link.discover()
        await #expect(throws: PeerFailure.self) { try await send() }
        #expect(requests == 3)
    }
}
