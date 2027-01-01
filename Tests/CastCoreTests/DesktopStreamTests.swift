import CryptoKit
import Foundation
import Network
import Testing
@testable import CastCore

@MainActor @Suite struct DesktopStreamTests {
    @Test func fragmentedVideoDoesNotConsumeFollowingHeaderOrAcceptTruncation() async throws {
        let params = NWParameters.tcp
        params.requiredLocalEndpoint = .hostPort(host: "127.0.0.1", port: .any)
        let listener = try NWListener(using: params)
        defer { listener.cancel() }
        let pixels = Data(repeating: 0x35, count: 180_231) + Data([0x7f])
        let resize = Data([255, 255, 255, 255, 7, 128, 4, 56])
        let header = Data([0, 0, 0, 5])
        listener.newConnectionHandler = { peer in
            peer.start(queue: .main)
            peer.send(content: pixels.prefix(11), completion: .idempotent)
            peer.send(content: pixels.dropFirst(11) + resize.prefix(1), completion: .idempotent)
            peer.send(content: resize[1..<5], completion: .idempotent)
            peer.send(content: resize.dropFirst(5) + header + Data([1, 2, 3]),
                      contentContext: .finalMessage, completion: .contentProcessed { _ in peer.cancel() })
        }
        listener.start(queue: .main)
        let deadline = ContinuousClock.now + .seconds(3)
        while (listener.port?.rawValue ?? 0) == 0, ContinuousClock.now < deadline {
            try await Task.sleep(for: .milliseconds(10))
        }
        let port = try #require(listener.port)
        try #require(port.rawValue != 0)
        let client = NWConnection(host: "127.0.0.1", port: port, using: .tcp)
        client.start(queue: .main)
        let timeout = Task {
            do { try await Task.sleep(for: .seconds(4)) } catch { return }
            client.cancel()
        }
        defer { timeout.cancel(); client.cancel() }
        #expect(await DesktopStream.readExactly(0, from: client) == nil)
        #expect(await DesktopStream.readExactly(8_388_609, from: client) == nil)
        let body = await DesktopStream.readExactly(pixels.count, from: client)
        #expect(body == pixels)
        #expect(await DesktopStream.readExactly(4, from: client) == resize.prefix(4))
        #expect(await DesktopStream.readExactly(4, from: client) == resize.suffix(4))
        #expect(await DesktopStream.readExactly(4, from: client) == header)
        #expect(await DesktopStream.readExactly(5, from: client) == nil)
    }

    @Test func encoderLabelIsOptionalAndRestrictedToKnownPipelines() {
        let aud = Data([0,0,0,1,9,0x10])
        let sei = Data([0,0,0,1,6,5,18]) + Data("MiTVCastEncoder1".utf8)
        let picture = Data([0,0,1,0x67,0x42,0,0x1f])
        for (id, label) in ["NVENC", "QSV", "AMF", "x264"].enumerated() {
            let marker = sei + Data([1, UInt8(id + 1), 0x80])
            #expect(DesktopStream.encoderName(in: aud + marker + picture) == "DXGI · " + label)
        }
        #expect(DesktopStream.encoderName(in: aud.dropFirst() + sei + Data([2, 4, 128])) == "GDI · x264")
        #expect(DesktopStream.encoderName(in: aud + picture) == nil)
        #expect(DesktopStream.encoderName(in: aud + sei + Data([1, 2])) == nil)
        #expect(DesktopStream.encoderName(in: aud + sei + Data([1, 9, 128])) == nil)
        #expect(DesktopStream.encoderName(in: aud + sei + Data([3, 1, 128])) == nil)
    }

    @Test func offerBindsTheSelectedIdentityAddressAndFreshRequest() async throws {
        let lab = try DesktopLab()
        defer { lab.close() }
        let pc = try #require(lab.link.computers.first)
        var oldReply = Data()
        lab.onRequest = { request in
            #expect(request.sender == lab.link.localID)
            #expect(request.recipient == pc.id)
            #expect(request.value.isEmpty)
            oldReply = lab.reply(request, certificate: "old")
            lab.link.receive(oldReply, from: lab.ip)
        }
        let first = try await lab.open(pc)
        #expect(first.matches(Data("old".utf8)))
        lab.onRequest = { request in
            // A stale response, another installation at the same address, the
            // same identity on another route, and a reply for a different Mac.
            lab.link.receive(oldReply, from: lab.ip)
            lab.link.receive(lab.reply(request, sender: PeerIdentity()), from: lab.ip)
            lab.link.receive(lab.reply(request), from: "192.168.1.40")
            lab.link.receive(lab.reply(request, recipient: PeerIdentity().id), from: lab.ip)
            lab.link.receive(lab.reply(request, age: 121), from: lab.ip)
            lab.link.receive(lab.reply(request, certificate: "current"), from: lab.ip)
        }
        let second = try await lab.open(pc)
        #expect(second.address == pc.address)
        #expect(second.matches(Data("current".utf8)))
        #expect(!second.matches(Data("old".utf8)))
        #expect(lab.link.messages[pc.id] == nil)
    }

    @Test func discoveryChangesInvalidateAnInFlightInvitation() async throws {
        let lab = try DesktopLab()
        defer { lab.close() }
        let first = try #require(lab.link.computers.first)
        lab.onRequest = { request in
            let previous = lab.ip
            lab.ip = "192.168.1.67"
            lab.link.discover()
            lab.link.receive(lab.reply(request), from: previous)
        }
        await #expect(throws: PeerFailure.self) { try await lab.open(first) }
        let current = try #require(lab.link.computers.first)
        #expect(current.address == "192.168.1.67")
        lab.onRequest = { request in
            lab.access = 0
            lab.link.discover()
            lab.link.receive(lab.reply(request), from: lab.ip)
        }
        await #expect(throws: PeerFailure.self) { try await lab.open(current) }
        lab.onRequest = { _ in Issue.record("A revoked desktop request left the client") }
        await #expect(throws: PeerFailure.self) { try await lab.open(current) }
    }

    @Test func refusalCannotBeReplacedByAnotherReplyAndRetryIsIndependent() async throws {
        let lab = try DesktopLab()
        defer { lab.close() }
        let pc = try #require(lab.link.computers.first)
        lab.onRequest = { request in
            lab.link.receive(lab.reply(request, op: "err"), from: lab.ip)
            lab.link.receive(lab.reply(request), from: lab.ip)
        }
        await #expect(throws: PeerFailure.self) { try await lab.open(pc) }
        lab.onRequest = { request in lab.link.receive(lab.reply(request), from: lab.ip) }
        let fresh = try await lab.open(pc)
        #expect(fresh.matches(Data("test".utf8)))
    }

    @Test func aDesktopOfferCanOnlyContainTheCertificateDigest() {
        let id = PeerIdentity()
        let hash = String(repeating: "bc", count: 32)
        let valid = "MCD1:" + hash
        for offer in ["", "MCD2:" + hash, "MCD1:" + hash.uppercased(), String(valid.dropLast()),
                      valid + "0", valid + ":18769", valid + "|192.168.1.50", valid + "\n", "MCD1:https://example.org"] {
            #expect(DesktopInvitation(address: "192.168.1.18", offer: offer, identity: id) == nil)
        }
        for value in ["1", "fullscreen", "192.168.1.18", "port=18769", "width=1920"] {
            let packet = PeerMessage.encode(from: id, to: PeerIdentity().id, at: 1,
                                            nonce: PeerMessage.randomID(), op: "desk1", name: "Mac", value: value)
            #expect(packet.isEmpty)
        }
    }

    @Test func proofCoversTheHostChallengeCertificateAndRequestedMode() throws {
        let id = PeerIdentity()
        let expected = try P256.Signing.PrivateKey(rawRepresentation: id.raw).publicKey.x963Representation
        let hash = String(repeating: "cb", count: 32)
        let ticket = try #require(DesktopInvitation(address: "192.168.1.18", offer: "MCD1:" + hash, identity: id))
        let nonce = PeerMessage.randomID()
        let challenge = Data(nonce.utf8)
        let viewport = try #require(DesktopViewport(width: 2560, height: 1440))
        for mode: UInt8 in 0...9 {
            let quality = try #require(DesktopQuality(rawValue: mode))
            let wire = try DesktopWire(quality: quality, viewport: mode == 9 ? viewport : nil)
            let response = try wire.answer(challenge, using: ticket)
            #expect(response.first == mode)
            let suffix = mode == 9 ? Data([5, 10, 0, 5, 160]) : Data()
            #expect(response.suffix(suffix.count) == suffix)
            let proof = response.dropFirst().dropLast(suffix.count)
            let fields = String(decoding: proof, as: UTF8.self).split(separator: ".")
            try #require(fields.count == 2)
            let bytes = try #require(Data(base64Encoded: String(fields[0])))
            let key = try P256.Signing.PublicKey(x963Representation: bytes)
            #expect(bytes == expected)
            let raw = try #require(Data(base64Encoded: String(fields[1])))
            let signature = try P256.Signing.ECDSASignature(rawRepresentation: raw)
            let header = "MCD1|\(hash)|\(nonce)|\(mode)"
            #expect(key.isValidSignature(signature, for: Data(header.utf8)))
            #expect(!key.isValidSignature(signature, for: Data("MCD1|\(hash)|\(nonce)|\((mode + 1) % 10)".utf8)))
        }
        for malformed in [Data(), Data(nonce.dropFirst().utf8), challenge + Data([0]), Data(repeating: 255, count: 32),
                          Data(repeating: 65, count: 32)] {
            #expect(throws: PeerFailure.self) { try ticket.answer(malformed, mode: 0) }
        }
        for mode: UInt8 in [10, 127, 255] {
            #expect(throws: PeerFailure.self) { try ticket.answer(challenge, mode: mode) }
        }
    }
}

/// Intercept every datagram, including the discovery sent by start(). No
/// UDP socket, DNS resolution or desktop connection is used in these tests.
@MainActor private final class DesktopLab {
    let link: PeerControl
    let host = PeerIdentity()
    let network: PeerDatagram.LAN
    let root = FileManager.default.temporaryDirectory.appending(path: UUID().uuidString)
    var ip = "192.168.1.18"
    var access = 1
    var onRequest: ((PeerMessage) -> Void)?

    init() throws {
        let route = try #require(PeerDatagram.LAN.Network(index: 1, local: 0xc0a80113, mask: 0xffffff00))
        network = PeerDatagram.LAN([route])
        link = PeerControl(file: root.appending(path: "devices.json"), name: "Mac", now: { 1_800_000_000 })
        link.transmit = { [weak self] wire, target in
            guard let self, let request = PeerMessage(wire, now: 1_800_000_000) else {
                Issue.record("Malformed request")
                return
            }
            if request.op == "find" {
                let found = PeerMessage.encode(from: host, to: link.localID, at: request.time, nonce: request.nonce,
                                               op: "here", name: "Windows", value: "Windows,\(access)")
                link.receive(found, from: ip)
            } else {
                #expect(request.op == "desk1")
                #expect(target == ip)
                onRequest?(request)
            }
        }
        link.start()
    }

    func open(_ device: PeerComputer) async throws -> DesktopInvitation {
        try await link.openDesktop(device, networks: { network })
    }

    func reply(_ request: PeerMessage, certificate: String = "test", sender: PeerIdentity? = nil,
               recipient: String? = nil, age: Int64 = 0, op: String = "ok") -> Data {
        let hash = SHA256.hash(data: Data(certificate.utf8)).map { String(format: "%02x", $0) }.joined()
        return PeerMessage.encode(from: sender ?? host, to: recipient ?? link.localID, at: request.time - age,
                                  nonce: request.nonce, op: op, name: "Windows", value: "MCD1:" + hash)
    }

    func close() {
        onRequest = nil
        link.stop()
        try? FileManager.default.removeItem(at: root)
    }
}
