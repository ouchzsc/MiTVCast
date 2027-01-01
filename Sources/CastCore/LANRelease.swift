import CryptoKit
import Foundation

/// A release signing key is separate from MC2 device identities. A nearby
/// computer with update permission cannot authorize its own executable.
public struct LANRelease: Sendable {
    private static let signingKey = "BE6SgtjZ18Sw3qzsvnZBT1RmXySqDsNnqj0qBjP3tqqUcss7wPacsBqeaudYD0l3Dk6z0C9NZLG2PqYGPserOTg="
    public let version: String
    public let size: Int
    public let digest: String
    public let manifest: String

    public init(_ manifest: String) throws {
        guard let key = Data(base64Encoded: Self.signingKey) else { throw PeerFailure("缺少发布公钥。") }
        try self.init(manifest, publicKey: key)
    }

    static func fields(_ manifest: String) throws -> (version: String, size: Int, digest: String, signature: Data) {
        let invalid = PeerFailure("Windows 发布签名无效，请使用本机签名生成的完整更新包。")
        guard manifest.utf8.count <= 512 else { throw invalid }
        let fields = manifest.split(separator: ",", omittingEmptySubsequences: false).map(String.init)
        guard fields.count == 4 else { throw invalid }
        let parts = fields[0].split(separator: ".", omittingEmptySubsequences: false)
        guard parts.count == 3, parts.allSatisfy({ part in UInt16(part).map { String($0) == part } == true }),
              let length = Int(fields[1]), (1...134_217_728).contains(length), String(length) == fields[1],
              fields[2].utf8.count == 64, fields[2].utf8.allSatisfy({ (48...57).contains($0) || (97...102).contains($0) }),
              let bytes = Data(base64Encoded: fields[3]), bytes.count == 64, bytes.base64EncodedString() == fields[3] else { throw invalid }
        return (fields[0], length, fields[2], bytes)
    }

    init(_ manifest: String, publicKey: Data) throws {
        let (version, length, digest, bytes) = try Self.fields(manifest)
        let invalid = PeerFailure("Windows 发布签名与本机内置公钥不匹配。")
        guard let signature = try? P256.Signing.ECDSASignature(rawRepresentation: bytes),
              let key = try? P256.Signing.PublicKey(x963Representation: publicKey) else { throw invalid }
        let header = "MiTVCast-Windows-FFmpeg-v1|" + [version, String(length), digest].joined(separator: "|")
        guard key.isValidSignature(signature, for: Data(header.utf8)) else { throw invalid }
        self.manifest = manifest
        self.version = version
        size = length
        self.digest = digest
    }
}
