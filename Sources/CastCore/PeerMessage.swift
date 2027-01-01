import Foundation
import CryptoKit

public enum PeerCommand: String, CaseIterable, Sendable {
    case status, show, play, pause, resume, stop, check, update
}

/// The identity belongs to the installation, independent of host name or DHCP lease.
struct PeerIdentity {
    fileprivate let key: P256.Signing.PrivateKey
    let id: String
    var raw: Data { key.rawRepresentation }

    init() { self.init(key: P256.Signing.PrivateKey()) }

    init(raw: Data) throws {
        self.init(key: try P256.Signing.PrivateKey(rawRepresentation: raw))
    }

    private init(key: P256.Signing.PrivateKey) {
        self.key = key
        id = Self.fingerprint(key.publicKey.x963Representation)
    }

    fileprivate static func fingerprint(_ publicKey: Data) -> String {
        PeerMessage.hex(SHA256.hash(data: publicKey).prefix(16))
    }
}

// MC2 signs all messages, including discovery. A valid signature identifies a
// sender, but only the local PeerControl policy can authorize a command.
struct PeerMessage {
    let sender: String
    let recipient: String
    let time: Int64
    let nonce: String
    let op: String
    let name: String
    let value: String

    static func randomID() -> String {
        SymmetricKey(size: .bits128).withUnsafeBytes { hex($0) }
    }

    fileprivate static func hex<S: Sequence>(_ bytes: S) -> String where S.Element == UInt8 {
        let digits = Array("0123456789abcdef".utf8)
        return String(decoding: bytes.flatMap { [digits[Int($0 >> 4)], digits[Int($0 & 15)]] }, as: UTF8.self)
    }

    static func isID(_ value: String) -> Bool {
        value.utf8.count == 32 && value.utf8.allSatisfy { (48...57).contains($0) || (97...102).contains($0) }
    }

    private static func isControl(_ scalar: Unicode.Scalar) -> Bool {
        switch scalar.properties.generalCategory {
        case .control, .format, .lineSeparator, .paragraphSeparator: return true
        default: return false
        }
    }

    static func clean(_ text: String, limit: Int) -> String {
        var value = ""
        for scalar in text.unicodeScalars {
            if value.utf8.count + scalar.utf8.count > limit { break }
            value.unicodeScalars.append(isControl(scalar) ? " " : scalar)
        }
        return value.trimmingCharacters(in: .whitespacesAndNewlines)
    }

    // The wire carries opaque item IDs. The library owns their meaning and
    // must independently match any cast destination to a discovered TV.
    static func validLibraryRequest(_ value: String) -> Bool {
        guard value.utf8.count <= 64, value.utf8.allSatisfy({ $0 < 128 }) else { return false }
        let fields = value.split(separator: ",", omittingEmptySubsequences: false).map(String.init)
        guard fields.count == 2 || fields.count == 3 else { return false }
        let id = fields[1]
        if id == "-" {
            guard fields[0] == "list" else { return false }
        } else {
            guard id.utf8.count == 36, id != "00000000-0000-0000-0000-000000000000", let uuid = UUID(uuidString: id),
                  uuid.uuidString == id.uppercased() else { return false }
        }
        switch fields[0] {
        case "art", "backdrop", "open", "close", "state", "pause", "resume", "stop":
            return fields.count == 2
        case "list", "seek":
            guard fields.count == 3, let n = Int(fields[2]), n >= 0, String(n) == fields[2] else { return false }
            return fields[0] == "list" ? n <= 10_000_000 && n.isMultiple(of: 32) : n <= 8_640_000
        case "cast":
            var ip = in_addr()
            guard fields.count == 3, inet_pton(AF_INET, fields[2], &ip) == 1,
                  PeerDatagram.LAN.string(ip) == fields[2] else { return false }
            switch UInt32(bigEndian: ip.s_addr) {
            case 0x0a000000...0x0affffff, 0xac100000...0xac1fffff, 0xc0a80000...0xc0a8ffff: return true
            default: return false
            }
        default: return false
        }
    }

    // These requests touch only in-memory state. Playback commands must
    // still reserve a nonce on disk before dispatch, even during an update.
    var transientLibraryRequest: Bool {
        guard op == "lib1" else { return false }
        switch value.prefix(while: { $0 != "," }) {
        case "list", "art", "backdrop", "open", "close", "state": return true
        default: return false
        }
    }

    private static func valid(_ op: String, to: String, value: String) -> Bool {
        if op == "find" { return to == "*" && value.isEmpty }
        guard isID(to) else { return false }
        switch op {
        case "here": return ["Mac,0", "Mac,1", "Mac,2", "Windows,0", "Windows,1", "Windows,2"].contains(value)
        case "desk1": return value.isEmpty
        case "lib1": return validLibraryRequest(value)
        case "lanup1":
            let parts = value.split(separator: ",", maxSplits: 2, omittingEmptySubsequences: false)
            guard parts.count == 3, let port = UInt16(parts[0]), port >= 49152, String(port) == parts[0],
                  let token = UUID(uuidString: String(parts[1])) else { return false }
            return token.uuidString == parts[1] && parts[1] != "00000000-0000-0000-0000-000000000000" &&
                   (try? LANRelease.fields(String(parts[2]))) != nil
        case "ok", "err": return true
        default: return PeerCommand(rawValue: op) != nil && value.isEmpty
        }
    }

    static func encode(from: PeerIdentity, to: String, at time: Int64, nonce: String, op: String,
                       name: String, value: String = "") -> Data {
        let label = clean(name, limit: 96)
        guard time >= 0, !label.isEmpty, from.id != to, isID(nonce), valid(op, to: to, value: value) else { return Data() }
        let fields = ["MC2", from.id, to, String(time), nonce, op, Data(label.utf8).base64EncodedString(),
                      Data(clean(value, limit: 480).utf8).base64EncodedString()]
        let prefix = fields.joined(separator: "|")
        guard let signature = try? from.key.signature(for: Data(prefix.utf8)) else { return Data() }
        let publicKey = from.key.publicKey.x963Representation.base64EncodedString()
        // CryptoKit's raw signature is exactly the 64-byte IEEE P1363 representation used on Windows.
        let proof = publicKey + "." + signature.rawRepresentation.base64EncodedString()
        let packet = Data((prefix + "|" + proof).utf8)
        return packet.count <= 1200 ? packet : Data()
    }

    private static func decode(_ field: String) -> Data? {
        guard let bytes = Data(base64Encoded: field), bytes.base64EncodedString() == field else { return nil }
        return bytes
    }

    private static func text(_ field: String, limit: Int) -> String? {
        guard let bytes = decode(field), bytes.count <= limit, let text = String(data: bytes, encoding: .utf8),
              !text.unicodeScalars.contains(where: isControl) else { return nil }
        return text
    }

    init?(_ data: Data, now: Int64) {
        guard data.count <= 1200, data.allSatisfy({ $0 >= 33 && $0 <= 126 }),
              let line = String(data: data, encoding: .ascii) else { return nil }
        let parts = line.split(separator: "|", omittingEmptySubsequences: false).map(String.init)
        guard parts.count == 9, parts[0] == "MC2", Self.isID(parts[1]), Self.isID(parts[4]),
              let time = Int64(parts[3]), time >= 0, String(time) == parts[3], parts[1] != parts[2] else { return nil }
        let (age, overflow) = now.subtractingReportingOverflow(time)
        guard !overflow, (-120...120).contains(age),
              let name = Self.text(parts[6], limit: 96), !name.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty,
              let value = Self.text(parts[7], limit: 480),
              Self.valid(parts[5], to: parts[2], value: value) else { return nil }
        let proof = parts[8].split(separator: ".", omittingEmptySubsequences: false)
        guard proof.count == 2,
              let rawKey = Self.decode(String(proof[0])), rawKey.count == 65, rawKey.first == 0x04,
              PeerIdentity.fingerprint(rawKey) == parts[1],
              let rawSignature = Self.decode(String(proof[1])), rawSignature.count == 64,
              let key = try? P256.Signing.PublicKey(x963Representation: rawKey),
              let signature = try? P256.Signing.ECDSASignature(rawRepresentation: rawSignature),
              key.isValidSignature(signature, for: Data(parts.prefix(8).joined(separator: "|").utf8)) else { return nil }
        self.time = time
        sender = parts[1]
        recipient = parts[2]
        nonce = parts[4]
        op = parts[5]
        self.name = name.trimmingCharacters(in: .whitespacesAndNewlines)
        self.value = value.trimmingCharacters(in: .whitespacesAndNewlines)
    }
}

/// Created only for a matching, fresh signed desktop offer. The peer key
/// never leaves CastCore. A handshake signs a dedicated domain, never MC2.
public struct DesktopInvitation: Sendable {
    let address: String
    let fingerprint: String
    private let identity: PeerIdentity

    init?(address: String, offer: String, identity: PeerIdentity) {
        let hash = String(offer.dropFirst(5))
        guard offer.hasPrefix("MCD1:"), hash.utf8.count == 64,
              hash.utf8.allSatisfy({ (48...57).contains($0) || (97...102).contains($0) }) else { return nil }
        self.address = address
        fingerprint = hash
        self.identity = identity
    }

    func answer(_ challenge: Data, mode: UInt8) throws -> Data {
        guard let nonce = String(data: challenge, encoding: .ascii), PeerMessage.isID(nonce),
              DesktopQuality(rawValue: mode) != nil
        else { throw PeerFailure("远程桌面握手无效。") }
        let header = "MCD1|\(fingerprint)|\(nonce)|\(mode)"
        let signature = try identity.key.signature(for: Data(header.utf8))
        let proof = identity.key.publicKey.x963Representation.base64EncodedString()
            + "." + signature.rawRepresentation.base64EncodedString()
        return Data([mode]) + Data(proof.utf8)
    }

    func matches(_ certificate: Data) -> Bool {
        fingerprint == PeerMessage.hex(SHA256.hash(data: certificate))
    }
}
