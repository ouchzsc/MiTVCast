import CryptoKit
import Foundation
import Security

// Build-time only. Do not put the signing key in either application's bundle
// or reuse a peer identity. The public point is pinned in both applications.
private let item: [String: Any] = [
    kSecClass as String: kSecClassGenericPassword,
    kSecAttrService as String: "local.mitvcast.windows-release-signing",
    kSecAttrAccount as String: "windows-ffmpeg-v1"
]

private func fail(_ text: String) -> Never {
    FileHandle.standardError.write(Data((text + "\n").utf8))
    exit(1)
}

private func signingKey(create: Bool) throws -> P256.Signing.PrivateKey {
    var request = item
    request[kSecReturnData as String] = true
    var result: CFTypeRef?
    let status = SecItemCopyMatching(request as CFDictionary, &result)
    if status == errSecSuccess, let raw = result as? Data {
        return try P256.Signing.PrivateKey(rawRepresentation: raw)
    }
    guard status == errSecItemNotFound, create else {
        fail("无法读取本机登录钥匙串中的 Windows 发布密钥，未签名。错误码 \(status)")
    }
    let key = P256.Signing.PrivateKey()
    var entry = item
    entry[kSecAttrLabel as String] = "MiTVCast Windows Release Signing"
    entry[kSecAttrAccessible as String] = kSecAttrAccessibleWhenUnlockedThisDeviceOnly
    entry[kSecValueData as String] = key.rawRepresentation
    let added = SecItemAdd(entry as CFDictionary, nil)
    guard added == errSecSuccess else { fail("无法在登录钥匙串中创建发布密钥。错误码 \(added)") }
    return key
}

do {
    guard CommandLine.arguments.count == 2 else { fail("请指定 Windows 完整版 ZIP，或用 --init 初始化发布密钥。") }
    let argument = CommandLine.arguments[1]
    let key = try signingKey(create: argument == "--init")
    let point = key.publicKey.x963Representation.base64EncodedString()
    if argument == "--init" {
        print(point)
        exit(0)
    }
    guard point == "BE6SgtjZ18Sw3qzsvnZBT1RmXySqDsNnqj0qBjP3tqqUcss7wPacsBqeaudYD0l3Dk6z0C9NZLG2PqYGPserOTg=" else { fail("本机发布密钥与接收端不匹配。") }
    let file = URL(fileURLWithPath: argument)
    let name = file.lastPathComponent, prefix = "MiTVCast-Windows-", suffix = "-FFmpeg.zip"
    let version = String(name.dropFirst(prefix.count).dropLast(suffix.count))
    let parts = version.split(separator: ".", omittingEmptySubsequences: false)
    guard name == prefix + version + suffix, parts.count == 3,
          parts.allSatisfy({ part in UInt16(part).map { String($0) == part } == true }),
          let length = try file.resourceValues(forKeys: [.fileSizeKey]).fileSize,
          (1...134_217_728).contains(length) else { fail("需要含三段版本号的 Windows 完整版 ZIP。") }
    let bytes = try Data(contentsOf: file)
    guard bytes.count == length, bytes.starts(with: [80, 75, 3, 4]) else { fail("压缩包格式或长度错误。") }
    let sha = SHA256.hash(data: bytes).map { String(format: "%02x", $0) }.joined()
    let fields = [version, String(length), sha]
    let message = Data(("MiTVCast-Windows-FFmpeg-v1|" + fields.joined(separator: "|")).utf8)
    let signature = try key.signature(for: message).rawRepresentation.base64EncodedString()
    let manifest = (fields + [signature]).joined(separator: ",")
    let output = file.appendingPathExtension("sig")
    try Data(manifest.utf8).write(to: output, options: .atomic)
    print(output.path)
} catch { fail(error.localizedDescription) }
