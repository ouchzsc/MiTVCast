import CryptoKit
import Foundation
import Testing
@testable import CastCore

struct PeerMessageTests {
    private let now: Int64 = 1_800_000_000
    private let recipient = String(repeating: "2", count: 32)
    private let nonce = String(repeating: "3", count: 32)

    // Generated independently with .NET ECDsa.SignData(SHA256) on NIST P-256.
    private let windows = "MC2|0bf6a50666659fa10ede356de5598174|22222222222222222222222222222222|" +
        "1800000000|33333333333333333333333333333333|status|55S16ISR||" +
        "BPYW2H+5xLiHNPZMvapVRcXFOynLLOr5nnCxDNRIiBvrscBOrNle6+3WZLwf1tjaoCH+ojmz7znW3tMoYWOLV/w=." +
        "wMIbPxry7cTpQzpLsRYZjGoVqCMiZroIXFMEhaXxPT95vpmCqmrC556PuraUcxd9Jjv3ei6bg9hf53p/L45Lvg=="

    @Test func acceptsWindowsSignatureAndChecksFreshness() throws {
        let data = Data(windows.utf8)
        let packet = try #require(PeerMessage(data, now: now))
        #expect(packet.sender == "0bf6a50666659fa10ede356de5598174")
        #expect(packet.recipient == recipient)
        #expect(packet.time == now)
        #expect(packet.nonce == nonce)
        #expect(packet.name == "电脑")
        #expect(packet.op == "status")
        #expect(packet.value.isEmpty)
        for delta: Int64 in [-120, 120] { #expect(PeerMessage(data, now: now + delta) != nil) }
        for time in [now - 121, now + 121, .min, .max] { #expect(PeerMessage(data, now: time) == nil) }
    }

    @Test func restoredIdentitySignsTheExactEightFieldsWithP1363() throws {
        let original = PeerIdentity()
        let peer = try PeerIdentity(raw: original.raw)
        #expect(peer.id == original.id)
        #expect(PeerMessage.isID(peer.id))
        #expect(PeerIdentity().id != peer.id)
        #expect(PeerMessage.isID(PeerMessage.randomID()))
        #expect(throws: (any Error).self) { try PeerIdentity(raw: Data([1, 2, 3])) }

        let data = PeerMessage.encode(from: peer, to: recipient, at: now, nonce: nonce, op: "status", name: "电脑")
        let header = "MC2|\(original.id)|\(recipient)|\(now)|\(nonce)|status|55S16ISR|"
        let line = String(decoding: data, as: UTF8.self)
        try #require(line.hasPrefix(header + "|"))
        let proof = line.dropFirst(header.count + 1).split(separator: ".")
        try #require(proof.count == 2)
        let point = try #require(Data(base64Encoded: String(proof[0])))
        let raw = try #require(Data(base64Encoded: String(proof[1])))
        #expect(point.count == 65 && point.first == 4)
        #expect(raw.count == 64)
        #expect(SHA256.hash(data: point).prefix(16).map { String(format: "%02x", $0) }.joined() == peer.id)
        let verifier = try P256.Signing.PublicKey(x963Representation: point)
        let signature = try P256.Signing.ECDSASignature(rawRepresentation: raw)
        #expect(verifier.isValidSignature(signature, for: Data(header.utf8)))
    }

    @Test func signsDiscoveryCommandsAndResponses() throws {
        let peer = PeerIdentity()
        func roundTrip(_ op: String, value: String = "") throws -> PeerMessage {
            let to = op == "find" ? "*" : recipient
            let data = PeerMessage.encode(from: peer, to: to, at: now, nonce: nonce, op: op,
                                          name: "家\n庭\u{202E}电脑", value: value)
            #expect(data.count <= 1200)
            let msg = try #require(PeerMessage(data, now: now))
            #expect(msg.sender == peer.id && msg.recipient == to)
            #expect(msg.op == op && msg.name == "家 庭 电脑")
            return msg
        }
        #expect(try roundTrip("find").value.isEmpty)
        for platform in ["Mac", "Windows"] {
            for level in 0...2 {
                let value = "\(platform),\(level)"
                #expect(try roundTrip("here", value: value).value == value)
            }
        }
        for command in PeerCommand.allCases { #expect(try roundTrip(command.rawValue).value.isEmpty) }
        for op in ["ok", "err"] {
            let response = try roundTrip(op, value: String(repeating: "🎬", count: 200))
            #expect(response.value == String(repeating: "🎬", count: 120))
        }
    }

    @Test func rejectsTamperingAndMalformedProofs() {
        let parts = windows.components(separatedBy: "|")
        let proof = parts[8].components(separatedBy: ".")
        for (field, replacement) in [(0, "MC1"), (1, PeerMessage.randomID()), (2, PeerMessage.randomID()),
                                     (3, String(now + 1)), (4, PeerMessage.randomID()), (5, "update"),
                                     (6, "TWFj"), (8, "-"), (8, ""), (8, proof[0]), (8, parts[8] + "."),
                                     (8, String(parts[8].dropLast())), (8, proof[0] + "." + proof[0]),
                                     (8, proof[0] + ".A" + proof[1].dropFirst())] {
            var altered = parts
            altered[field] = replacement
            #expect(PeerMessage(Data(altered.joined(separator: "|").utf8), now: now) == nil)
        }
        for bytes in [Data(), Data(repeating: 65, count: 1201), Data(windows.utf8) + Data([0]),
                      Data(windows.utf8) + Data([0xff]), Data((windows + "|").utf8)] {
            #expect(PeerMessage(bytes, now: now) == nil)
        }
    }

    @Test func encoderRejectsUnknownOperationsAndUnaddressedCommands() {
        let sender = PeerIdentity()
        func invalid(_ op: String, to: String? = nil, value: String = "", name: String = "电脑") -> Bool {
            PeerMessage.encode(from: sender, to: to ?? recipient, at: now, nonce: nonce,
                               op: op, name: name, value: value).isEmpty
        }
        #expect(invalid("pair"))
        #expect(invalid("exec"))
        #expect(invalid("find"))
        #expect(invalid("show", to: "*"))
        #expect(invalid("pause", to: sender.id))
        #expect(invalid("status", name: "\n "))
        #expect(invalid("status", to: "host.local"))
        #expect(invalid("update", value: "https://example.org/other.zip"))
        for value in ["Windows", "Windows,3", "Mac,01", "mac,0", "Mac,1,2", "Mac,0\n"] {
            #expect(invalid("here", value: value))
        }
    }

    @Test func evenSignedInputMustRespectTheProtocol() throws {
        // Build packets independently so encoder-side checks cannot conceal decoder regressions.
        let sender = PeerIdentity()
        let key = try P256.Signing.PrivateKey(rawRepresentation: sender.raw)
        let publicKey = key.publicKey.x963Representation.base64EncodedString()
        func sign(_ fields: [String]) throws -> Data {
            let header = fields.joined(separator: "|")
            let raw = try key.signature(for: Data(header.utf8)).rawRepresentation
            return Data((header + "|" + publicKey + "." + raw.base64EncodedString()).utf8)
        }
        let valid = ["MC2", sender.id, recipient, String(now), nonce, "status", "TWFj", ""]
        #expect(try PeerMessage(sign(valid), now: now) != nil)
        for (field, bad) in [(0, "MC1"), (1, PeerMessage.randomID()), (2, sender.id), (2, "*"),
                             (3, "0" + String(now)), (3, String(Int64.min)), (4, "123"), (5, "pair"),
                             (5, "find"), (5, "here"), (5, "exec"), (6, "/w=="), (6, "Cg=="),
                             (6, Data("Mac\u{202E}".utf8).base64EncodedString()),
                             (6, Data(repeating: 65, count: 97).base64EncodedString()), (7, "YQ==")] {
            var altered = valid
            altered[field] = bad
            #expect(try PeerMessage(sign(altered), now: now) == nil)
        }
        let oversized = Data(repeating: 65, count: 481).base64EncodedString()
        let reply = ["MC2", sender.id, recipient, String(now), nonce, "ok", "TWFj", oversized]
        #expect(try PeerMessage(sign(reply), now: now) == nil)
    }
}
