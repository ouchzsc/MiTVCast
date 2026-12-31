import Foundation
import CryptoKit

/// A release can only originate from this project's public GitHub metadata.
/// Peers never specify a version, a path, an archive, or a download URL.
public struct PeerRelease: Sendable {
    public static let endpoint = URL(string: "https://api.github.com/repos/ouchzsc/MiTVCast/releases/latest")!
    public let version: String
    public let url: URL
    let digest: String
    let size: Int

    private struct Metadata: Decodable {
        let draft, prerelease: Bool
        let tag_name: String
        let assets: [Asset]
        struct Asset: Decodable {
            let name, browser_download_url: String
            let digest: String?
            let size: Int
        }
    }

    private static func numbers(_ text: String) -> [UInt16]? {
        let parts = text.split(separator: ".", omittingEmptySubsequences: false)
        guard (2...3).contains(parts.count) else { return nil }
        var result = [UInt16]()
        for part in parts {
            guard let value = UInt16(part), String(value) == part else { return nil }
            result.append(value)
        }
        if result.count == 2 { result.append(0) }
        return result
    }

    public static func select(_ data: Data, current: String) throws -> PeerRelease? {
        guard data.count <= 1024 * 1024, let release = try? JSONDecoder().decode(Metadata.self, from: data),
              !release.draft, !release.prerelease, release.tag_name.first == "v",
              let latest = numbers(String(release.tag_name.dropFirst())), let installed = numbers(current) else {
            throw Invalid("无法识别 MiTVCast 正式版信息。")
        }
        guard installed.lexicographicallyPrecedes(latest) else { return nil }
        let candidates = release.assets.filter { $0.name.hasPrefix("MiTVCast-Mac-") && $0.name.hasSuffix(".zip") }
        guard candidates.count == 1, let asset = candidates.first else { throw Invalid("未找到唯一的 Mac 版安装包。") }
        let number = String(asset.name.dropFirst("MiTVCast-Mac-".count).dropLast(4))
        let expected = "https://github.com/ouchzsc/MiTVCast/releases/download/\(release.tag_name)/\(asset.name)"
        guard numbers(number) == latest, asset.browser_download_url == expected, let url = URL(string: expected),
              (1...134_217_728).contains(asset.size), let sha = asset.digest, sha.hasPrefix("sha256:"),
              sha.count == 71, sha.dropFirst(7).utf8.allSatisfy({ (48...57).contains($0) || (97...102).contains($0) })
        else { throw Invalid("Mac 版的版本号、下载地址或 SHA-256 信息无效。") }
        return PeerRelease(version: number, url: url, digest: String(sha.dropFirst(7)), size: asset.size)
    }

    private init(version: String, url: URL, digest: String, size: Int) {
        self.version = version
        self.url = url
        self.digest = digest
        self.size = size
    }

    func verify(_ package: URL) throws {
        let values = try package.resourceValues(forKeys: [.fileSizeKey, .isRegularFileKey])
        guard values.isRegularFile == true, values.fileSize == size,
              SHA256.hash(data: try Data(contentsOf: package, options: .mappedIfSafe))
                .map({ String(format: "%02x", $0) }).joined() == digest
        else { throw Invalid("更新包的长度或 SHA-256 校验失败，原程序未改动。") }
    }

    /// Create only the fixed files our bundle contains. No paths, links, modes or
    /// extended attributes from the archive are passed to the filesystem.
    public func stage(package: URL, in directory: URL) throws -> URL {
        try verify(package)
        let manager = FileManager.default
        let bundle = directory.appendingPathComponent("MiTVCast.app", isDirectory: true)
        try manager.createDirectory(at: bundle, withIntermediateDirectories: false)
        let files = [
            ("Info.plist", 64 * 1024, false), ("_CodeSignature/CodeResources", 1024 * 1024, false),
            ("MacOS/MiTVCast", 64 * 1024 * 1024, true), ("Helpers/ffmpeg", 192 * 1024 * 1024, true),
            ("Resources/MiTVCast.icns", 8 * 1024 * 1024, false),
            ("Resources/FFmpeg-license.txt", 1024 * 1024, false)
        ]
        for (file, limit, executable) in files {
            let entry = "MiTVCast.app/Contents/" + file
            let target = directory.appendingPathComponent(entry)
            try manager.createDirectory(at: target.deletingLastPathComponent(), withIntermediateDirectories: true)
            let bytes = try Self.readEntry(entry, from: package, limit: limit)
            try bytes.write(to: target, options: .withoutOverwriting)
            try manager.setAttributes([.posixPermissions: executable ? 0o755 : 0o644], ofItemAtPath: target.path)
        }
        let info = try Data(contentsOf: bundle.appendingPathComponent("Contents/Info.plist"))
        guard let plist = try PropertyListSerialization.propertyList(from: info, format: nil) as? [String: Any],
              plist["CFBundleIdentifier"] as? String == "local.mitvcast.MiTVCast",
              plist["CFBundleExecutable"] as? String == "MiTVCast",
              let short = plist["CFBundleShortVersionString"] as? String, Self.numbers(short) == Self.numbers(version)
        else { throw Invalid("更新包的应用标识或版本与发布信息不符。") }
        let check = Process()
        check.executableURL = URL(fileURLWithPath: "/usr/bin/codesign")
        check.arguments = ["--verify", "--deep", "--strict", "-a", "arm64", bundle.path]
        check.standardError = FileHandle.nullDevice
        try check.run()
        check.waitUntilExit()
        guard check.terminationStatus == 0 else { throw Invalid("更新包签名或处理器架构验证失败。") }
        return bundle
    }

    private static func readEntry(_ name: String, from archive: URL, limit: Int) throws -> Data {
        let pipe = Pipe()
        let child = Process()
        child.executableURL = URL(fileURLWithPath: "/usr/bin/unzip")
        child.environment = ["LC_ALL": "C"]
        child.arguments = ["-p", archive.path, name]
        child.standardInput = FileHandle.nullDevice
        child.standardOutput = pipe
        child.standardError = FileHandle.nullDevice
        try child.run()
        defer {
            try? pipe.fileHandleForReading.close()
            if child.isRunning { child.terminate() }
        }
        var data = Data()
        while let part = try pipe.fileHandleForReading.read(upToCount: 128 * 1024), !part.isEmpty {
            guard data.count + part.count <= limit else { throw Invalid("更新包解压后文件过大。") }
            data.append(part)
        }
        child.waitUntilExit()
        guard child.terminationStatus == 0, !data.isEmpty else { throw Invalid("更新包缺少必要文件或格式不完整。") }
        return data
    }

    private struct Invalid: LocalizedError {
        let errorDescription: String?
        init(_ text: String) { errorDescription = text }
    }
}
