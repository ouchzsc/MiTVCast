import Foundation
import CryptoKit
import Testing
@testable import CastCore

struct PeerReleaseTests {
    private let sha = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"
    private func metadata(tag: String = "v1.10.0", number: String = "1.10", host: String = "github.com",
                          digest: String? = nil, size: Int = 3, duplicate: Bool = false, preview: Bool = false) -> Data {
        let file = "MiTVCast-Mac-\(number).zip"
        let asset = """
        {"name":"\(file)", "size":\(size), "digest":"sha256:\(digest ?? sha)",
         "browser_download_url":"https://\(host)/ouchzsc/MiTVCast/releases/download/\(tag)/\(file)"}
        """
        return Data("""
        {"tag_name":"\(tag)", "draft":false, "prerelease":\(preview), "assets":[\(asset)\(duplicate ? "," + asset : "")]}
        """.utf8)
    }

    @Test func onlyNewerNumericVersions() throws {
        let result = try #require(try PeerRelease.select(metadata(), current: "1.9"))
        #expect(result.version == "1.10")
        #expect(result.url.lastPathComponent == "MiTVCast-Mac-1.10.zip")
        #expect(try PeerRelease.select(metadata(), current: "1.10") == nil)
        #expect(try PeerRelease.select(metadata(), current: "1.10.1") == nil)
        #expect(try PeerRelease.select(metadata(), current: "2.0.0") == nil)
    }

    @Test func rejectsUnexpectedReleaseOrAsset() {
        for bad in [metadata(tag: "v1.10-beta"), metadata(tag: "v01.10"), metadata(number: "1.9"),
                    metadata(host: "github.com.example.org"), metadata(digest: String(repeating: "z", count: 64)),
                    metadata(size: 135_000_000), metadata(duplicate: true), metadata(preview: true)] {
            #expect(throws: (any Error).self) { try PeerRelease.select(bad, current: "1.9") }
        }
    }

    @Test func verifiesBytesBeforeExtraction() throws {
        let url = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        let release = try #require(try PeerRelease.select(metadata(), current: "1.0"))
        defer { try? FileManager.default.removeItem(at: url) }
        try Data("abc".utf8).write(to: url)
        try release.verify(url)
        try Data("abd".utf8).write(to: url)
        #expect(throws: (any Error).self) { try release.verify(url) }
        try Data("ab".utf8).write(to: url)
        #expect(throws: (any Error).self) { try release.verify(url) }
    }

    @Test func localUpdateUsesOnlyTheSiblingSignatureAndAPrivateSnapshot() async throws {
        let files = try LocalArchive()
        defer { files.remove() }
        let release = try files.release()
        let copy = try await release.copyVerifiedPackage(from: files.zip, in: files.folder)
        #expect(copy.lastPathComponent == files.zip.lastPathComponent)
        #expect(copy.deletingLastPathComponent().path == files.folder.path)
        let attributes = try FileManager.default.attributesOfItem(atPath: copy.path)
        #expect((attributes[.posixPermissions] as? NSNumber)?.intValue == 0o600)
        try Data("new".utf8).write(to: files.zip)
        #expect(try Data(contentsOf: copy) == files.bytes)
        try files.bytes.write(to: files.zip)
        await #expect(throws: PeerFailure.self) { try await release.copyVerifiedPackage(from: files.zip, in: files.folder) }
        #expect(try Data(contentsOf: copy) == files.bytes)
    }

    @Test func localUpdateRejectsChangedBytesSizeNameAndSymlinks() async throws {
        let files = try LocalArchive()
        defer { files.remove() }
        let release = try files.release()
        let other = files.zip.deletingLastPathComponent().appending(path: "MiTVCast-Windows-1.9.2-FFmpeg.zip")
        try files.bytes.write(to: other)
        await #expect(throws: PeerFailure.self) { try await release.copyVerifiedPackage(from: other, in: files.folder) }
        for bad in [Data([0]), files.bytes + Data([0]), Data(repeating: 1, count: files.bytes.count)] {
            try bad.write(to: files.zip)
            await #expect(throws: PeerFailure.self) { try await release.copyVerifiedPackage(from: files.zip, in: files.folder) }
            #expect(try FileManager.default.contentsOfDirectory(atPath: files.folder.path).isEmpty)
        }
        try FileManager.default.removeItem(at: files.zip)
        try FileManager.default.createSymbolicLink(at: files.zip, withDestinationURL: other)
        await #expect(throws: PeerFailure.self) { try await release.copyVerifiedPackage(from: files.zip, in: files.folder) }
    }

    @Test func localUpdateRequiresABoundedSingleLineUTF8Signature() async throws {
        let files = try LocalArchive()
        defer { files.remove() }
        // A valid test key is still not a production release.
        await #expect(throws: PeerFailure.self) { try await LANRelease.snapshotWindowsPackage(files.zip, in: files.folder) }
        let sidecar = files.zip.appendingPathExtension("sig")
        for invalid in [Data(), Data(repeating: 65, count: 513), Data([255]), Data("a\nb".utf8), Data("a\r\n".utf8)] {
            try invalid.write(to: sidecar)
            #expect(throws: PeerFailure.self) { try LANRelease.signatureManifest(for: files.zip) }
        }
        try FileManager.default.removeItem(at: sidecar)
        #expect(throws: PeerFailure.self) { try LANRelease.signatureManifest(for: files.zip) }
        let other = files.zip.appendingPathExtension("txt")
        try Data("other".utf8).write(to: other)
        try FileManager.default.createSymbolicLink(at: sidecar, withDestinationURL: other)
        #expect(throws: PeerFailure.self) { try LANRelease.signatureManifest(for: files.zip) }
        #expect(try FileManager.default.contentsOfDirectory(atPath: files.folder.path).isEmpty)
    }
}

private struct LocalArchive {
    let zip, folder: URL
    let bytes = Data(repeating: 42, count: 256 * 1024 + 7)
    let key = P256.Signing.PrivateKey()

    init() throws {
        let root = FileManager.default.temporaryDirectory.appending(path: UUID().uuidString)
        folder = root.appending(path: "transfer")
        zip = root.appending(path: "MiTVCast-Windows-1.9.1-FFmpeg.zip")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        let digest = SHA256.hash(data: bytes).map { String(format: "%02x", $0) }.joined()
        let header = "MiTVCast-Windows-FFmpeg-v1|1.9.1|\(bytes.count)|\(digest)"
        let proof = try key.signature(for: Data(header.utf8)).rawRepresentation.base64EncodedString()
        try bytes.write(to: zip)
        try Data("1.9.1,\(bytes.count),\(digest),\(proof)".utf8).write(to: zip.appendingPathExtension("sig"))
    }

    func release() throws -> LANRelease {
        try LANRelease(LANRelease.signatureManifest(for: zip), publicKey: key.publicKey.x963Representation)
    }

    func remove() { try? FileManager.default.removeItem(at: zip.deletingLastPathComponent()) }
}
